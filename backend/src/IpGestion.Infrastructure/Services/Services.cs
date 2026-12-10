using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.Logging;
using Microsoft.IdentityModel.Tokens;
using IpGestion.Application.Common.DTOs;
using IpGestion.Application.Common.Exceptions;
using IpGestion.Application.Interfaces;
using IpGestion.Domain.Enums;
using IpGestion.Infrastructure.Persistence;
using System.IdentityModel.Tokens.Jwt;
using System.Security.Claims;
using System.Text;
using System.Text.Json;
using System.Net.Http.Json;

namespace IpGestion.Infrastructure.Services;

internal static class DateUtils
{
    // Npgsql refuses to write DateTime.Kind=Unspecified to timestamptz columns —
    // date-only inputs (e.g. from an HTML <input type="date">) deserialize as Unspecified.
    public static DateTime NormalizeToUtc(DateTime value)
        => value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
}

// Reglas de plata compartidas por ventas, compras, reservas, service y cuentas corrientes.
internal static class Money
{
    public static bool IsArsMethod(PaymentMethod m) =>
        m is PaymentMethod.ARS_CASH or PaymentMethod.ARS_TR or PaymentMethod.MERCADOPAGO;

    // Diferencia que se acepta entre lo cobrado y el total por redondeo de pesos a dólares.
    public static decimal Tolerance(decimal totalUsd) => Math.Max(1m, Math.Round(Math.Abs(totalUsd) * 0.005m, 2));

    // Valida un pago y devuelve su equivalente en USD.
    public static decimal ToUsd(PaymentDto p)
    {
        if (p.Amount <= 0) throw new BusinessException("Cada pago tiene que tener un monto mayor a 0.");
        if (p.Currency == Currency.USD) return p.Amount;
        // Un tipo de cambio <= 1 para pesos es casi seguro un dato faltante: tomaría
        // $1.000.000 como u$d 1.000.000.
        if (p.ExchangeRateUsd <= 1)
            throw new BusinessException("Falta el tipo de cambio del pago en pesos.");
        return Math.Round(p.Amount / p.ExchangeRateUsd, 4);
    }

    // Los negocios registrados desde la app nunca recibían una caja (solo el seed la
    // creaba), así que sus ventas/compras no dejaban movimientos. Si falta, se crea.
    public static async Task<Domain.Entities.Caja> DefaultCajaAsync(AppDbContext db, Guid tenantId, CancellationToken ct)
    {
        var caja = db.Cajas.Local.FirstOrDefault(c => c.TenantId == tenantId && c.IsDefault && c.IsActive)
            ?? await db.Cajas.FirstOrDefaultAsync(c => c.TenantId == tenantId && c.IsDefault && c.IsActive, ct)
            ?? await db.Cajas.FirstOrDefaultAsync(c => c.TenantId == tenantId && c.IsActive, ct);
        if (caja != null) return caja;
        caja = NewDefaultCaja(tenantId);
        db.Cajas.Add(caja);
        return caja;
    }

    public static Domain.Entities.Caja NewDefaultCaja(Guid tenantId) =>
        new() { TenantId = tenantId, Name = "Caja Principal", IsDefault = true, IsActive = true };

    // Movimiento de caja para un pago en dólares que puede haberse hecho en pesos
    // (señas de reservas y de service se cargan en u$d aunque el método sea en pesos).
    public static (Currency Currency, decimal Amount, decimal Rate) FromUsd(PaymentMethod method, decimal amountUsd, decimal? rate)
    {
        if (!IsArsMethod(method)) return (Currency.USD, amountUsd, 1m);
        if (rate is not > 1) throw new BusinessException("Falta el tipo de cambio para la seña en pesos.");
        return (Currency.ARS, Math.Round(amountUsd * rate.Value, 2), rate.Value);
    }

    // Saldo de cuenta corriente: > 0 nos deben (cliente), < 0 les debemos (proveedor/técnico).
    public static async Task AdjustBalanceAsync(AppDbContext db, Guid tenantId, Guid entityId, decimal deltaUsd, CancellationToken ct)
    {
        if (deltaUsd == 0) return;
        if (!await db.Entities.AnyAsync(e => e.TenantId == tenantId && e.Id == entityId, ct))
            throw new NotFoundException(nameof(Domain.Entities.Entity), entityId);
        var bal = db.EntityBalances.Local.FirstOrDefault(b => b.EntityId == entityId)
                  ?? await db.EntityBalances.FirstOrDefaultAsync(b => b.EntityId == entityId, ct);
        if (bal == null)
        {
            bal = new Domain.Entities.EntityBalance { EntityId = entityId, BalanceUsd = 0 };
            db.EntityBalances.Add(bal);
        }
        bal.BalanceUsd += deltaUsd;
        bal.UpdatedAt = DateTime.UtcNow;
    }

    // Busca el acumulado de un accesorio+color, incluyendo filas agregadas en esta misma
    // operación (si no, dos renglones iguales de una compra creaban dos filas de stock).
    public static async Task<Domain.Entities.StockBulk?> FindStockBulkAsync(AppDbContext db, Guid tenantId, Guid accessoryId, string? color, CancellationToken ct)
    {
        var match = (color ?? string.Empty).Trim().ToLowerInvariant();
        var local = db.StockBulks.Local.FirstOrDefault(b =>
            b.TenantId == tenantId && b.AccessoryId == accessoryId && (b.Color ?? "").Trim().ToLowerInvariant() == match);
        if (local != null) return local;
        return await db.StockBulks.FirstOrDefaultAsync(b =>
            b.TenantId == tenantId && b.AccessoryId == accessoryId && (b.Color ?? "").Trim().ToLower() == match, ct);
    }
}

// Costo y margen de una venta. TotalUsd es lo que se cobra: ya viene descontado el
// valor del canje, y ese equipo entra a stock con ese mismo valor como costo. Por eso
// el margen suma el canje: si no, se restaría dos veces (acá y al vender el canje).
internal static class SaleMath
{
    public static decimal Cost(Domain.Entities.Sale s) => s.Items.Sum(i =>
        i.StockItem != null ? i.StockItem.CostUsd * i.Quantity
        : i.StockBulk != null ? i.StockBulk.CostUsd * i.Quantity
        : 0m);

    public static decimal Margin(Domain.Entities.Sale s) => s.TotalUsd + (s.TradeIn?.ValueUsd ?? 0m) - Cost(s);
}

// ─── DASHBOARD ─────────────────────────────────────────────
public class DashboardService(AppDbContext db) : IDashboardService
{
    public async Task<DashboardKpisDto> GetKpisAsync(Guid tenantId, string periodo, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var from = periodo switch
        {
            "week" => now.AddDays(-7),
            "month" => DateUtils.NormalizeToUtc(new DateTime(now.Year, now.Month, 1)),
            "year" => DateUtils.NormalizeToUtc(new DateTime(now.Year, 1, 1)),
            _ => DateUtils.NormalizeToUtc(new DateTime(now.Year, now.Month, 1))
        };

        var sales = await db.Sales
            .Where(s => s.TenantId == tenantId && s.SaleDate >= from && s.Status == SaleStatus.COMPLETED)
            .Include(s => s.Items).ThenInclude(i => i.StockItem)
            .Include(s => s.Items).ThenInclude(i => i.StockBulk)
            .Include(s => s.TradeIn)
            .ToListAsync(ct);

        var facturacion = sales.Sum(s => s.TotalUsd);
        var margen = sales.Sum(SaleMath.Margin);

        var ventasConCanje = sales.Count(s => s.TradeIn != null);
        var porcentajeCanje = sales.Count > 0 ? Math.Round(100m * ventasConCanje / sales.Count, 1) : 0m;

        // Solo egresos cargados a mano en Cajas (alquiler, sueldos, etc.). Los EXPENSE con
        // referencia son reversiones de ventas anuladas o pagos de cuentas corrientes,
        // que no son gastos del negocio.
        var gastoOp = await db.CashMovements
            .Where(m => m.TenantId == tenantId && m.Type == CashMovementType.EXPENSE && m.ReferenceId == null && m.CreatedAt >= from)
            .SumAsync(m => m.AmountUsd, ct);

        var stock = await db.StockItems
            .CountAsync(s => s.TenantId == tenantId && s.Status == StockStatus.AVAILABLE, ct);

        var reservas = await db.Reservations
            .CountAsync(r => r.TenantId == tenantId && r.Status == ReservationStatus.ACTIVE, ct);

        return new DashboardKpisDto(
            facturacion, margen, margen - gastoOp,
            sales.Count, stock, reservas, gastoOp, 0,
            ventasConCanje, porcentajeCanje, periodo
        );
    }

    public async Task<IEnumerable<QuickSaleDto>> GetRecentSalesAsync(Guid tenantId, int count = 10, CancellationToken ct = default)
    {
        var sales = await db.Sales
            .Where(s => s.TenantId == tenantId && s.Status == SaleStatus.COMPLETED)
            .Include(s => s.Items).ThenInclude(i => i.StockItem).ThenInclude(si => si!.Model)
            .Include(s => s.Items).ThenInclude(i => i.StockBulk).ThenInclude(sb => sb!.Accessory)
            .Include(s => s.Entity)
            .Include(s => s.TradeIn)
            .OrderByDescending(s => s.SaleDate)
            .Take(count)
            .ToListAsync(ct);

        return sales.Select(s => new QuickSaleDto(
            s.SaleDate,
            s.Items.FirstOrDefault()?.StockItem?.Model?.Name
                ?? (s.Items.FirstOrDefault()?.StockBulk != null ? s.Items.FirstOrDefault()!.StockBulk!.Accessory.Name : "Accesorio"),
            s.Entity?.Name ?? s.RetailClientName ?? "Consumidor Final",
            s.TotalUsd,
            SaleMath.Margin(s)
        ));
    }

    private static readonly string[] MonthLabels =
        ["ene", "feb", "mar", "abr", "may", "jun", "jul", "ago", "sep", "oct", "nov", "dic"];

    public async Task<IEnumerable<DashboardTrendPointDto>> GetTrendAsync(Guid tenantId, int months, CancellationToken ct = default)
    {
        var now = DateTime.UtcNow;
        var from = DateUtils.NormalizeToUtc(new DateTime(now.Year, now.Month, 1)).AddMonths(-(months - 1));

        var sales = await db.Sales
            .Where(s => s.TenantId == tenantId && s.SaleDate >= from && s.Status == SaleStatus.COMPLETED)
            .Include(s => s.TradeIn)
            .ToListAsync(ct);

        var points = new List<DashboardTrendPointDto>();
        for (var i = 0; i < months; i++)
        {
            var monthStart = from.AddMonths(i);
            var monthSales = sales.Where(s => s.SaleDate.Year == monthStart.Year && s.SaleDate.Month == monthStart.Month).ToList();
            points.Add(new DashboardTrendPointDto(
                MonthLabels[monthStart.Month - 1],
                monthSales.Sum(s => s.TotalUsd),
                monthSales.Count,
                monthSales.Count(s => s.TradeIn != null)
            ));
        }
        return points;
    }
}

// ─── ENTITY SERVICE ────────────────────────────────────────
public class EntityService(AppDbContext db) : IEntityService
{
    public async Task<PagedResult<EntityDto>> GetPagedAsync(Guid tenantId, EntityType? type, string? search, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.Entities.Where(e => e.TenantId == tenantId);
        if (type.HasValue) q = q.Where(e => e.Type == type.Value);
        if (!string.IsNullOrWhiteSpace(search))
            q = q.Where(e => e.Name.Contains(search) || (e.Phone != null && e.Phone.Contains(search)));

        var total = await q.CountAsync(ct);
        var items = await q.OrderBy(e => e.Name)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .GroupJoin(db.EntityBalances, e => e.Id, b => b.EntityId, (e, balances) => new { e, balances })
            .SelectMany(x => x.balances.DefaultIfEmpty(), (x, b) => new EntityDto(
                x.e.Id, x.e.Type, x.e.Name, x.e.Phone, x.e.Email,
                x.e.Instagram, x.e.DocumentNumber, x.e.AddressCity, x.e.IsActive,
                b == null ? 0 : b.BalanceUsd))
            .ToListAsync(ct);

        return new PagedResult<EntityDto>(items, total, page, pageSize);
    }

    public async Task<EntityDto?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var e = await db.Entities.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct);
        if (e == null) return null;
        var bal = await db.EntityBalances.FindAsync([id], ct);
        return new EntityDto(e.Id, e.Type, e.Name, e.Phone, e.Email, e.Instagram, e.DocumentNumber, e.AddressCity, e.IsActive, bal?.BalanceUsd ?? 0);
    }

    public async Task<EntityDto> CreateAsync(Guid tenantId, CreateEntityDto dto, CancellationToken ct = default)
    {
        var entity = new Domain.Entities.Entity
        {
            TenantId = tenantId,
            Type = dto.Type,
            Name = dto.Name,
            Phone = dto.Phone,
            Email = dto.Email,
            Instagram = dto.Instagram,
            DocumentNumber = dto.DocumentNumber,
            AddressCity = dto.AddressCity,
            AddressStreet = dto.AddressStreet,
            ShippingCity = dto.ShippingCity,
            ShippingProvince = dto.ShippingProvince,
            ShippingBranch = dto.ShippingBranch,
            ShippingPostalCode = dto.ShippingPostalCode,
            ShippingNotes = dto.ShippingNotes,
            PreferredTransport = dto.PreferredTransport
        };
        db.Entities.Add(entity);
        db.EntityBalances.Add(new Domain.Entities.EntityBalance { EntityId = entity.Id, BalanceUsd = 0 });
        await db.SaveChangesAsync(ct);
        return new EntityDto(entity.Id, entity.Type, entity.Name, entity.Phone, entity.Email,
            entity.Instagram, entity.DocumentNumber, entity.AddressCity, entity.IsActive, 0);
    }

    public async Task<EntityDto> UpdateAsync(Guid tenantId, Guid id, UpdateEntityDto dto, CancellationToken ct = default)
    {
        var entity = await db.Entities.FirstOrDefaultAsync(e => e.TenantId == tenantId && e.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.Entity), id);
        entity.Name = dto.Name; entity.Phone = dto.Phone; entity.Email = dto.Email;
        entity.Instagram = dto.Instagram; entity.DocumentNumber = dto.DocumentNumber;
        entity.AddressCity = dto.AddressCity; entity.AddressStreet = dto.AddressStreet;
        entity.IsActive = dto.IsActive;
        await db.SaveChangesAsync(ct);
        var bal = await db.EntityBalances.FindAsync([id], ct);
        return new EntityDto(entity.Id, entity.Type, entity.Name, entity.Phone, entity.Email,
            entity.Instagram, entity.DocumentNumber, entity.AddressCity, entity.IsActive, bal?.BalanceUsd ?? 0);
    }

    public async Task DeleteAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var entity = await db.Entities.FirstOrDefaultAsync(e => e.TenantId == tenantId && e.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.Entity), id);
        entity.IsActive = false;
        await db.SaveChangesAsync(ct);
    }
}

// ─── STOCK SERVICE ─────────────────────────────────────────
public class StockService(AppDbContext db) : IStockService
{
    private static StockItemDto Map(Domain.Entities.StockItem s) => new(
        s.Id, s.ModelId, s.Model?.Name ?? "", s.InternalCode, s.ImeiSerial, s.Color, s.StorageGb,
        s.Condition, s.ConditionGrade, s.BatteryPct, s.CostUsd, s.SuggestedPriceUsd,
        s.WholesalePriceUsd, s.Status, s.LocationId, s.Location?.Name, s.Notes, s.CreatedAt);

    public async Task<PagedResult<StockItemDto>> GetItemsPagedAsync(Guid tenantId, StockStatus? status, StockCondition? condition, string? search, string? color, int? storageGb, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.StockItems.Include(s => s.Model).Include(s => s.Location)
            .Where(s => s.TenantId == tenantId);
        if (status.HasValue) q = q.Where(s => s.Status == status.Value);
        if (condition.HasValue) q = q.Where(s => s.Condition == condition.Value);
        if (!string.IsNullOrWhiteSpace(search))
            q = q.Where(s => (s.ImeiSerial != null && EF.Functions.ILike(s.ImeiSerial, $"%{search}%")) ||
                             (s.InternalCode != null && EF.Functions.ILike(s.InternalCode, $"%{search}%")) ||
                             EF.Functions.ILike(s.Model.Name, $"%{search}%"));
        if (!string.IsNullOrWhiteSpace(color))
            q = q.Where(s => s.Color != null && EF.Functions.ILike(s.Color, $"%{color}%"));
        if (storageGb.HasValue)
            q = q.Where(s => s.StorageGb == storageGb.Value);
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(s => s.CreatedAt)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<StockItemDto>(items.Select(Map), total, page, pageSize);
    }

    public async Task<StockItemDto?> GetItemByIdAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var s = await db.StockItems.Include(x => x.Model).Include(x => x.Location)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct);
        return s == null ? null : Map(s);
    }

    public async Task<StockItemDto?> GetByBarcodeAsync(Guid tenantId, string barcode, CancellationToken ct = default)
    {
        var mapping = await db.BarcodeMappings
            .FirstOrDefaultAsync(b => b.TenantId == tenantId && b.Barcode == barcode, ct);
        if (mapping == null) return null;
        var item = await db.StockItems.Include(s => s.Model).Include(s => s.Location)
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.ModelId == mapping.ModelId && s.Status == StockStatus.AVAILABLE, ct);
        return item == null ? null : Map(item);
    }

    public async Task<StockItemDto> UpdateItemAsync(Guid tenantId, Guid id, UpdateStockItemDto dto, CancellationToken ct = default)
    {
        var item = await db.StockItems.Include(s => s.Model).Include(s => s.Location)
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.StockItem), id);
        item.Color = dto.Color; item.StorageGb = dto.StorageGb; item.Condition = dto.Condition;
        item.ConditionGrade = dto.ConditionGrade; item.BatteryPct = dto.BatteryPct;
        item.SuggestedPriceUsd = dto.SuggestedPriceUsd; item.WholesalePriceUsd = dto.WholesalePriceUsd;
        item.LocationId = dto.LocationId; item.Notes = dto.Notes;
        await db.SaveChangesAsync(ct);
        return Map(item);
    }

    public async Task VoidItemAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var item = await db.StockItems.FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.StockItem), id);
        item.Status = StockStatus.VOIDED;
        await db.SaveChangesAsync(ct);
    }

    public async Task<IEnumerable<StockBulkDto>> GetBulkItemsAsync(Guid tenantId, CancellationToken ct = default)
    {
        return await db.StockBulks.Include(b => b.Accessory).Include(b => b.Location)
            .Where(b => b.TenantId == tenantId)
            .Select(b => new StockBulkDto(b.Id, b.Accessory.Name, b.Color, b.Quantity, b.LowStockThreshold,
                b.CostUsd, b.SuggestedPriceUsd, b.Location != null ? b.Location.Name : null))
            .ToListAsync(ct);
    }

    public async Task<TradeInQuoteDto> GetTradeInQuoteAsync(Guid tenantId, TradeInQuoteRequestDto req, CancellationToken ct = default)
    {
        var val = await db.TradeInValuations
            .Where(v => v.TenantId == tenantId && v.ModelName == req.ModelName && v.StorageGb == req.StorageGb)
            .FirstOrDefaultAsync(ct);
        var baseVal = val?.BaseValueUsd ?? 0;
        var adj = req.BatteryPct < 80 ? baseVal * 0.85m : baseVal;
        return new TradeInQuoteDto(baseVal, adj, req.BatteryPct < 80 ? "Descuento por batería < 80%" : "");
    }

    public async Task<PagedResult<TradeInHistoryDto>> GetTradeInHistoryAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.TradeIns.Include(t => t.Sale).ThenInclude(s => s.Entity)
            .Include(t => t.Model)
            .Include(t => t.StockItem)
            .Where(t => t.TenantId == tenantId)
            .OrderByDescending(t => t.CreatedAt);

        var total = await q.CountAsync(ct);
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        return new PagedResult<TradeInHistoryDto>(items.Select(t => new TradeInHistoryDto(
            t.Id,
            t.Sale.SaleDate,
            t.Model.Name,
            t.ImeiSerial,
            t.StorageGb,
            t.BatteryPct,
            t.ValueUsd,
            t.Sale.Entity?.Name ?? t.Sale.RetailClientName ?? "Consumidor Final",
            t.SaleId,
            t.StockItem?.Id
        )), total, page, pageSize);
    }

    public async Task BulkUpdatePricesAsync(Guid tenantId, List<Guid> itemIds, decimal newPrice, CancellationToken ct = default)
    {
        var items = await db.StockItems.Where(s => s.TenantId == tenantId && itemIds.Contains(s.Id)).ToListAsync(ct);
        items.ForEach(i => i.SuggestedPriceUsd = newPrice);
        await db.SaveChangesAsync(ct);
    }

    public async Task TransferStockAsync(Guid tenantId, List<Guid> itemIds, Guid targetLocationId, CancellationToken ct = default)
    {
        var items = await db.StockItems.Where(s => s.TenantId == tenantId && itemIds.Contains(s.Id)).ToListAsync(ct);
        items.ForEach(i => i.LocationId = targetLocationId);
        await db.SaveChangesAsync(ct);
    }
}

// ─── SALE SERVICE ──────────────────────────────────────────
public class SaleService(AppDbContext db, IEmailService emailService) : ISaleService
{
    public async Task<PagedResult<SaleDto>> GetPagedAsync(Guid tenantId, SaleCategory? category, SaleOrigin? origin, string? search, DateTime? from, DateTime? to, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.Sales.Include(s => s.Items).ThenInclude(i => i.StockItem).ThenInclude(si => si!.Model)
            .Include(s => s.Items).ThenInclude(i => i.StockBulk).ThenInclude(sb => sb!.Accessory)
            .Include(s => s.Payments).Include(s => s.Entity).Include(s => s.TradeIn)
            .Where(s => s.TenantId == tenantId);
        if (category.HasValue) q = q.Where(s => s.SaleCategory == category.Value);
        if (origin.HasValue) q = q.Where(s => s.Origin == origin.Value);
        if (from.HasValue) q = q.Where(s => s.SaleDate >= from.Value);
        if (to.HasValue) q = q.Where(s => s.SaleDate <= to.Value.AddDays(1));
        if (!string.IsNullOrWhiteSpace(search))
            q = q.Where(s => (s.RetailClientName != null && s.RetailClientName.Contains(search)) ||
                             (s.Entity != null && s.Entity.Name.Contains(search)));
        var total = await q.CountAsync(ct);
        var sales = await q.OrderByDescending(s => s.SaleDate)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);

        var userNames = await ResolveSoldByNames(tenantId, sales, ct);
        return new PagedResult<SaleDto>(sales.Select(s => MapSale(s, userNames)), total, page, pageSize);
    }

    public async Task<SaleDto?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var s = await db.Sales.Include(x => x.Items).ThenInclude(i => i.StockItem).ThenInclude(si => si!.Model)
            .Include(x => x.Items).ThenInclude(i => i.StockBulk).ThenInclude(sb => sb!.Accessory)
            .Include(x => x.Payments).Include(x => x.Entity).Include(x => x.TradeIn)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct);
        if (s == null) return null;
        var userNames = await ResolveSoldByNames(tenantId, [s], ct);
        return MapSale(s, userNames);
    }

    private async Task<Dictionary<Guid, string>> ResolveSoldByNames(Guid tenantId, IEnumerable<Domain.Entities.Sale> sales, CancellationToken ct)
    {
        var allIds = sales.SelectMany(s => s.SoldByUserIds).Distinct().ToList();
        if (allIds.Count == 0) return [];
        return await db.TenantUsers
            .Where(u => u.TenantId == tenantId && allIds.Contains(u.Id))
            .ToDictionaryAsync(u => u.Id, u => u.DisplayName, ct);
    }


    public Task<SaleDto> CreateAsync(Guid tenantId, CreateSaleDto dto, CancellationToken ct = default)
        => CreateInternalAsync(tenantId, dto, null, ct);

    // reservation != null cuando la venta concreta una reserva: su equipo está RESERVED
    // (no AVAILABLE) y la seña ya entró a caja, así que cuenta como cobrada.
    internal async Task<SaleDto> CreateInternalAsync(Guid tenantId, CreateSaleDto dto, Domain.Entities.Reservation? reservation, CancellationToken ct)
    {
        if (dto.Items.Count == 0) throw new BusinessException("La venta no tiene ítems.");
        if (dto.EntityId.HasValue && !await db.Entities.AnyAsync(e => e.TenantId == tenantId && e.Id == dto.EntityId.Value, ct))
            throw new NotFoundException(nameof(Domain.Entities.Entity), dto.EntityId.Value);

        // El total que manda el front es ítems − canje. Se verifica acá para que un
        // error de cálculo del navegador no termine grabado como facturación.
        var itemsTotal = dto.Items.Sum(i => i.PriceUsd * i.Quantity);
        var tradeInValue = dto.TradeIn?.ValueUsd ?? 0m;
        if (tradeInValue < 0) throw new BusinessException("El valor del canje no puede ser negativo.");
        if (tradeInValue > itemsTotal) throw new BusinessException("El valor del canje no puede superar el total de la venta.");
        if (Math.Abs(itemsTotal - tradeInValue - dto.TotalUsd) > 0.01m)
            throw new BusinessException($"El total (u$d {dto.TotalUsd:0.00}) no coincide con los ítems menos el canje (u$d {itemsTotal - tradeInValue:0.00}).");

        var sale = new Domain.Entities.Sale
        {
            TenantId = tenantId,
            EntityId = dto.EntityId,
            RetailClientName = dto.RetailClientName,
            RetailClientPhone = dto.RetailClientPhone,
            RetailClientInstagram = dto.RetailClientInstagram,
            InvoiceEmail = dto.SendInvoiceEmail ? dto.InvoiceEmail : null,
            SaleCategory = dto.SaleCategory,
            Origin = dto.Origin,
            TotalUsd = dto.TotalUsd,
            WarrantyDays = dto.WarrantyDays,
            Notes = dto.Notes,
            SoldByUserIds = dto.SoldByUserIds,
            SaleDate = DateUtils.NormalizeToUtc(dto.SaleDate),
            Status = SaleStatus.COMPLETED
        };

        // Items + stock: solo se vende lo que es del negocio y está disponible.
        foreach (var item in dto.Items)
        {
            if (item.Quantity <= 0) throw new BusinessException("La cantidad de cada ítem tiene que ser mayor a 0.");
            if (item.PriceUsd < 0) throw new BusinessException("El precio de un ítem no puede ser negativo.");

            if (item.StockItemId.HasValue)
            {
                var si = await db.StockItems.FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == item.StockItemId.Value, ct)
                    ?? throw new NotFoundException(nameof(Domain.Entities.StockItem), item.StockItemId.Value);
                var reservedForThis = reservation != null && reservation.StockItemId == si.Id && si.Status == StockStatus.RESERVED;
                if (si.Status != StockStatus.AVAILABLE && !reservedForThis)
                    throw new BusinessException($"El equipo {si.ImeiSerial ?? si.InternalCode} no está disponible para vender (estado: {si.Status}).");
                if (item.Quantity != 1) throw new BusinessException("Un equipo con IMEI/serie se vende de a uno.");
                si.Status = StockStatus.SOLD;
            }
            if (item.StockBulkId.HasValue)
            {
                var sb = await db.StockBulks.Include(b => b.Accessory)
                    .FirstOrDefaultAsync(b => b.TenantId == tenantId && b.Id == item.StockBulkId.Value, ct)
                    ?? throw new NotFoundException(nameof(Domain.Entities.StockBulk), item.StockBulkId.Value);
                if (sb.Quantity < item.Quantity)
                    throw new BusinessException($"No hay stock suficiente de {sb.Accessory.Name}: quedan {sb.Quantity}.");
                sb.Quantity -= item.Quantity;
            }

            sale.Items.Add(new Domain.Entities.SaleItem
            {
                TenantId = tenantId,
                Type = item.Type,
                StockItemId = item.StockItemId,
                StockBulkId = item.StockBulkId,
                Quantity = item.Quantity,
                PriceUsd = item.PriceUsd
            });
        }

        // Payments — cada pago además genera su movimiento de caja (SALE), así el
        // saldo de Cajas refleja la venta.
        var defaultCaja = await Money.DefaultCajaAsync(db, tenantId, ct);
        var movementCode = sale.Id.ToString("N")[..8].ToUpperInvariant();
        decimal paidUsd = 0;

        foreach (var p in dto.Payments)
        {
            var amountUsd = Money.ToUsd(p);
            paidUsd += amountUsd;
            sale.Payments.Add(new Domain.Entities.TransactionPayment
            {
                TenantId = tenantId,
                ReferenceId = sale.Id,
                ReferenceType = "SALE",
                Method = p.Method,
                Currency = p.Currency,
                Amount = p.Amount,
                ExchangeRateUsd = p.ExchangeRateUsd,
                AmountUsd = amountUsd
            });

            if (defaultCaja != null)
                db.CashMovements.Add(new Domain.Entities.CashMovement
                {
                    TenantId = tenantId,
                    CajaId = defaultCaja.Id,
                    Type = CashMovementType.SALE,
                    Method = p.Method,
                    Currency = p.Currency,
                    Amount = p.Amount,
                    ExchangeRateUsd = p.ExchangeRateUsd,
                    AmountUsd = amountUsd,
                    ReferenceId = sale.Id,
                    ReferenceType = "SALE",
                    Detail = $"Venta #{movementCode}"
                });
        }

        // Lo que no se cobró: o queda en la cuenta corriente del cliente, o la venta no cierra.
        var depositUsd = reservation is { DepositMethod: not null } ? reservation.DepositAmountUsd : 0m;
        var pendingUsd = dto.TotalUsd - depositUsd - paidUsd;
        var tolerance = Money.Tolerance(dto.TotalUsd);
        if (pendingUsd < -tolerance)
            throw new BusinessException($"Los pagos (u$d {paidUsd + depositUsd:0.00}) superan el total de la venta (u$d {dto.TotalUsd:0.00}).");
        if (pendingUsd > tolerance)
        {
            if (!dto.EntityId.HasValue)
                throw new BusinessException($"Faltan u$d {pendingUsd:0.00} por cobrar. Cargá el pago completo o elegí un cliente registrado para dejar el saldo en su cuenta corriente.");
            sale.AccountDebtUsd = Math.Round(pendingUsd, 2);
            await Money.AdjustBalanceAsync(db, tenantId, dto.EntityId.Value, sale.AccountDebtUsd, ct);
        }

        // Trade-in (canje): registra el canje y da de alta el equipo recibido en stock
        if (dto.TradeIn != null)
        {
            var tradeInModelExists = await db.CatalogModels.AnyAsync(m => m.TenantId == tenantId && m.Id == dto.TradeIn.ModelId, ct);
            if (!tradeInModelExists) throw new NotFoundException(nameof(Domain.Entities.CatalogModel), dto.TradeIn.ModelId);

            var tradeIn = new Domain.Entities.TradeIn
            {
                TenantId = tenantId,
                SaleId = sale.Id,
                ModelId = dto.TradeIn.ModelId,
                ImeiSerial = dto.TradeIn.ImeiSerial,
                Color = dto.TradeIn.Color,
                StorageGb = dto.TradeIn.StorageGb,
                BatteryPct = dto.TradeIn.BatteryPct,
                Condition = dto.TradeIn.Condition,
                ValueUsd = dto.TradeIn.ValueUsd,
                SuggestedPriceUsd = dto.TradeIn.SuggestedPriceUsd
            };
            sale.TradeIn = tradeIn;
            tradeIn.StockItem = new Domain.Entities.StockItem
            {
                TenantId = tenantId,
                ModelId = dto.TradeIn.ModelId,
                ImeiSerial = dto.TradeIn.ImeiSerial,
                Color = dto.TradeIn.Color,
                StorageGb = dto.TradeIn.StorageGb,
                Condition = dto.TradeIn.Condition,
                BatteryPct = dto.TradeIn.BatteryPct,
                CostUsd = dto.TradeIn.ValueUsd,
                SuggestedPriceUsd = dto.TradeIn.SuggestedPriceUsd,
                Status = StockStatus.AVAILABLE,
                InternalCode = $"IP-{DateTime.UtcNow.Ticks % 100000}"
            };
        }

        db.Sales.Add(sale);
        await db.SaveChangesAsync(ct);
        var created = (await GetByIdAsync(tenantId, sale.Id, ct))!;

        // Desde la tienda demo no salen emails (la contraseña es pública); el front lo avisa.
        if (dto.SendInvoiceEmail && !string.IsNullOrWhiteSpace(dto.InvoiceEmail) && !Domain.DemoTenant.Is(tenantId))
        {
            var saleCode = sale.Id.ToString("N")[..8].ToUpperInvariant();
            var itemLines = created.Items.Select(i =>
                $"{i.ItemName}{(i.Quantity > 1 ? $" x{i.Quantity}" : "")} — u$d {i.PriceUsd:0.00}").ToList();
            if (created.TradeInValueUsd is > 0)
                itemLines.Add($"Canje entregado — u$d -{created.TradeInValueUsd:0.00}");
            var paymentsSummary = string.Join(" · ", created.Payments.Select(p =>
                $"{p.Method}: {(p.Currency == Currency.USD ? "u$d" : "$")} {p.Amount:0.00}"));
            await emailService.SendSaleInvoiceAsync(
                dto.InvoiceEmail, created.ClientName ?? "Cliente", saleCode, created.SaleDate,
                itemLines, created.TotalUsd, paymentsSummary, created.WarrantyDays, ct);
        }

        return created;
    }

    public async Task VoidSaleAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var sale = await db.Sales
            .Include(s => s.Items)
            .Include(s => s.Payments)
            .Include(s => s.TradeIn).ThenInclude(t => t!.StockItem)
            .FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.Sale), id);

        if (sale.Status != SaleStatus.COMPLETED)
            throw new BusinessException("La venta ya está anulada.");

        // ─── El equipo recibido en canje sale del stock ──────────
        // Si ya se vendió o está reservado, anular dejaría el stock y la caja inconsistentes.
        if (sale.TradeIn?.StockItem is { } tradeInItem && tradeInItem.Status != StockStatus.VOIDED)
        {
            if (tradeInItem.Status != StockStatus.AVAILABLE)
                throw new BusinessException("No se puede anular: el equipo recibido en canje ya se vendió, está reservado o en service. Anulá primero esa operación.");
            tradeInItem.Status = StockStatus.VOIDED;
        }

        sale.Status = SaleStatus.VOIDED;

        foreach (var item in sale.Items)
        {
            // ─── Restaurar equipo unitario ─────────────────────────
            if (item.StockItemId.HasValue)
            {
                var si = await db.StockItems.FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == item.StockItemId.Value, ct);
                if (si != null)
                {
                    // Si vino de reserva → volver a RESERVED, sino AVAILABLE
                    var reservation = await db.Reservations.FirstOrDefaultAsync(r =>
                        r.TenantId == tenantId &&
                        r.StockItemId == si.Id &&
                        r.Status == ReservationStatus.SOLD, ct);

                    if (reservation != null)
                    {
                        reservation.Status = ReservationStatus.ACTIVE;
                        si.Status = StockStatus.RESERVED;
                    }
                    else
                    {
                        si.Status = StockStatus.AVAILABLE;
                    }
                }
            }

            // ─── Restaurar accesorio bulk ──────────────────────────
            if (item.StockBulkId.HasValue)
            {
                var sb = await db.StockBulks.FirstOrDefaultAsync(b => b.TenantId == tenantId && b.Id == item.StockBulkId.Value, ct);
                if (sb != null) sb.Quantity += item.Quantity;
            }
        }

        // ─── Revertir movimientos de caja ─────────────────────────
        var cajaMovements = await db.CashMovements
            .Where(m => m.TenantId == tenantId &&
                        m.ReferenceId == sale.Id &&
                        m.ReferenceType == "SALE")
            .ToListAsync(ct);

        foreach (var mov in cajaMovements)
        {
            // Crear movimiento inverso en lugar de borrar (para mantener historial)
            db.CashMovements.Add(new Domain.Entities.CashMovement
            {
                TenantId = tenantId,
                CajaId = mov.CajaId,
                Type = CashMovementType.EXPENSE,
                Method = mov.Method,
                Currency = mov.Currency,
                Amount = mov.Amount,
                AmountUsd = mov.AmountUsd,
                ExchangeRateUsd = mov.ExchangeRateUsd,
                ReferenceId = sale.Id,
                ReferenceType = "SALE_VOID",
                Detail = $"Reversión venta anulada #{sale.Id.ToString("N")[..8].ToUpperInvariant()}"
            });
        }

        // ─── Revertir saldo de cuenta corriente ───────────────────
        // Exactamente lo que esta venta cargó a la cuenta del cliente al crearse.
        if (sale.EntityId.HasValue && sale.AccountDebtUsd != 0)
            await Money.AdjustBalanceAsync(db, tenantId, sale.EntityId.Value, -sale.AccountDebtUsd, ct);

        await db.SaveChangesAsync(ct);
    }


    private static SaleDto MapSale(Domain.Entities.Sale s, Dictionary<Guid, string> userNames)
    {
        var soldBy = s.SoldByUserIds.Count > 0 && userNames.TryGetValue(s.SoldByUserIds[0], out var name) ? name : null;
        return new SaleDto(s.Id,
            s.Entity?.Name ?? s.RetailClientName, s.Entity?.Phone ?? s.RetailClientPhone,
            s.SaleCategory, s.Origin, s.TotalUsd, SaleMath.Margin(s), s.WarrantyDays, s.Status, s.Notes, s.SaleDate,
            s.Items.Select(i => new SaleItemDto(i.Id, i.Type,
                i.StockItem?.Model?.Name
                    ?? (i.StockBulk != null ? $"{i.StockBulk.Accessory.Name}{(i.StockBulk.Color != null ? $" - {i.StockBulk.Color}" : "")}" : "Accesorio"),
                i.Quantity, i.PriceUsd, i.StockItem?.ImeiSerial)).ToList(),
            s.Payments.Select(p => new PaymentDto(p.Method, p.Currency, p.Amount, p.ExchangeRateUsd)).ToList(),
            soldBy,
            s.TradeIn != null,
            s.TradeIn?.ValueUsd
        );
    }
}

// ─── PURCHASE SERVICE ──────────────────────────────────────
public class PurchaseService(AppDbContext db) : IPurchaseService
{
    // NULL, "" y espacios en blanco deben tratarse como "sin color" — si no, un accesorio
    // cargado sin color por dos vías distintas (ej. NULL de un seed vs "" del form) termina
    // creando una fila de StockBulk duplicada en vez de sumarse a la existente.
    private static string? NormalizeColorForStorage(string? color) => string.IsNullOrWhiteSpace(color) ? null : color.Trim();

    public async Task<PagedResult<PurchaseDto>> GetPagedAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.Purchases.Include(p => p.Provider).Include(p => p.StockItems).ThenInclude(s => s.Model)
            .Include(p => p.StockItems).ThenInclude(s => s.Location)
            .Include(p => p.BulkItems).ThenInclude(b => b.Accessory)
            .Where(p => p.TenantId == tenantId);
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(p => p.PurchaseDate)
            .Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<PurchaseDto>(items.Select(Map), total, page, pageSize);
    }

    public async Task<PurchaseDto?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var p = await db.Purchases.Include(x => x.Provider).Include(x => x.StockItems).ThenInclude(s => s.Model)
            .Include(x => x.StockItems).ThenInclude(s => s.Location)
            .Include(x => x.BulkItems).ThenInclude(b => b.Accessory)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct);
        return p == null ? null : Map(p);
    }

    public async Task<PurchaseDto> CreateAsync(Guid tenantId, CreatePurchaseDto dto, CancellationToken ct = default)
    {
        if (dto.ProviderId.HasValue)
        {
            var providerExists = await db.Entities.AnyAsync(e => e.TenantId == tenantId && e.Id == dto.ProviderId.Value, ct);
            if (!providerExists) throw new NotFoundException(nameof(Domain.Entities.Entity), dto.ProviderId.Value);
        }

        var modelIds = dto.DeviceItems.Select(i => i.ModelId)
            .Concat(dto.BulkItems.Where(b => b.ModelId.HasValue).Select(b => b.ModelId!.Value))
            .Distinct().ToList();
        if (modelIds.Count > 0)
        {
            var foundModelIds = await db.CatalogModels
                .Where(m => m.TenantId == tenantId && modelIds.Contains(m.Id))
                .Select(m => m.Id).ToListAsync(ct);
            var missingModelId = modelIds.Except(foundModelIds).FirstOrDefault();
            if (missingModelId != default) throw new NotFoundException(nameof(Domain.Entities.CatalogModel), missingModelId);
        }

        var accessoryIds = dto.BulkItems.Select(b => b.AccessoryId).Distinct().ToList();
        if (accessoryIds.Count > 0)
        {
            var foundAccessoryIds = await db.CatalogAccessories
                .Where(a => a.TenantId == tenantId && accessoryIds.Contains(a.Id))
                .Select(a => a.Id).ToListAsync(ct);
            var missingAccessoryId = accessoryIds.Except(foundAccessoryIds).FirstOrDefault();
            if (missingAccessoryId != default) throw new NotFoundException(nameof(Domain.Entities.CatalogAccessory), missingAccessoryId);
        }

        var purchase = new Domain.Entities.Purchase
        {
            TenantId = tenantId,
            ProviderId = dto.ProviderId,
            PurchaseDate = DateUtils.NormalizeToUtc(dto.PurchaseDate),
            Type = dto.Type,
            Notes = dto.Notes,
            Status = PurchaseStatus.ACTIVE
        };

        if (dto.DeviceItems.Count == 0 && dto.BulkItems.Count == 0)
            throw new BusinessException("La compra no tiene ítems.");
        if (dto.DeviceItems.Any(i => i.CostUsd < 0) || dto.BulkItems.Any(b => b.CostUsd < 0))
            throw new BusinessException("El costo de un ítem no puede ser negativo.");
        if (dto.BulkItems.Any(b => b.Quantity <= 0))
            throw new BusinessException("La cantidad de cada accesorio tiene que ser mayor a 0.");

        foreach (var item in dto.DeviceItems)
        {
            var si = new Domain.Entities.StockItem
            {
                TenantId = tenantId,
                ModelId = item.ModelId,
                ImeiSerial = item.ImeiSerial,
                Color = item.Color,
                StorageGb = item.StorageGb,
                Condition = item.Condition,
                BatteryPct = item.BatteryPct,
                CostUsd = item.CostUsd,
                SuggestedPriceUsd = item.SuggestedPriceUsd,
                WholesalePriceUsd = item.WholesalePriceUsd,
                LocationId = item.LocationId,
                Notes = item.Notes,
                Status = StockStatus.AVAILABLE,
                InternalCode = $"IP-{DateTime.UtcNow.Ticks % 100000}"
            };
            purchase.StockItems.Add(si);
        }

        foreach (var bulk in dto.BulkItems)
        {
            var existing = await Money.FindStockBulkAsync(db, tenantId, bulk.AccessoryId, bulk.Color, ct);
            if (existing != null)
            {
                // Costo promedio ponderado: si no, el acumulado se quedaba para siempre
                // con el costo de la primera compra y el margen de accesorios mentía.
                var totalQty = Math.Max(existing.Quantity, 0) + bulk.Quantity;
                existing.CostUsd = totalQty > 0
                    ? Math.Round((Math.Max(existing.Quantity, 0) * existing.CostUsd + bulk.Quantity * bulk.CostUsd) / totalQty, 4)
                    : bulk.CostUsd;
                existing.SuggestedPriceUsd = bulk.SuggestedPriceUsd;
                existing.Quantity += bulk.Quantity;
            }
            else
                db.StockBulks.Add(new Domain.Entities.StockBulk
                {
                    TenantId = tenantId,
                    AccessoryId = bulk.AccessoryId,
                    ModelId = bulk.ModelId,
                    Color = NormalizeColorForStorage(bulk.Color),
                    Quantity = bulk.Quantity,
                    CostUsd = bulk.CostUsd,
                    SuggestedPriceUsd = bulk.SuggestedPriceUsd
                });

            // Foto fija de esta línea de la compra — StockBulk arriba es solo el
            // acumulado total, esto es lo que permite mostrar/editar el detalle
            // de ESTA compra puntual más adelante.
            purchase.BulkItems.Add(new Domain.Entities.PurchaseBulkItem
            {
                TenantId = tenantId,
                AccessoryId = bulk.AccessoryId,
                Color = bulk.Color,
                Quantity = bulk.Quantity,
                CostUsd = bulk.CostUsd,
                SuggestedPriceUsd = bulk.SuggestedPriceUsd
            });
        }

        purchase.TotalUsd = dto.DeviceItems.Sum(i => i.CostUsd) + dto.BulkItems.Sum(i => i.CostUsd * i.Quantity);
        db.Purchases.Add(purchase);

        // Cada pago genera su movimiento de caja (PURCHASE) en la caja por defecto,
        // igual que en Ventas, para que el saldo de Cajas refleje la compra.
        decimal paidUsd = 0;
        if (dto.Payments is { Count: > 0 })
        {
            var defaultCaja = await Money.DefaultCajaAsync(db, tenantId, ct);
            {
                var purchaseCode = purchase.Id.ToString("N")[..8].ToUpperInvariant();
                foreach (var p in dto.Payments)
                {
                    var amountUsd = Money.ToUsd(p);
                    paidUsd += amountUsd;
                    if (defaultCaja == null) continue;
                    db.CashMovements.Add(new Domain.Entities.CashMovement
                    {
                        TenantId = tenantId,
                        CajaId = defaultCaja.Id,
                        Type = CashMovementType.PURCHASE,
                        Method = p.Method,
                        Currency = p.Currency,
                        Amount = p.Amount,
                        ExchangeRateUsd = p.ExchangeRateUsd,
                        AmountUsd = amountUsd,
                        ReferenceId = purchase.Id,
                        ReferenceType = "PURCHASE",
                        Detail = $"Compra #{purchaseCode}"
                    });
                }
            }
        }

        // Lo que no se pagó queda como deuda con el proveedor (saldo negativo).
        var pendingUsd = purchase.TotalUsd - paidUsd;
        var tolerance = Money.Tolerance(purchase.TotalUsd);
        if (pendingUsd < -tolerance)
            throw new BusinessException($"Los pagos (u$d {paidUsd:0.00}) superan el total de la compra (u$d {purchase.TotalUsd:0.00}).");
        if (pendingUsd > tolerance)
        {
            if (!dto.ProviderId.HasValue)
                throw new BusinessException($"Faltan u$d {pendingUsd:0.00} por pagar. Cargá el pago completo o elegí un proveedor para dejar el saldo en su cuenta corriente.");
            purchase.AccountDebtUsd = Math.Round(pendingUsd, 2);
            await Money.AdjustBalanceAsync(db, tenantId, dto.ProviderId.Value, -purchase.AccountDebtUsd, ct);
        }

        await db.SaveChangesAsync(ct);
        return (await GetByIdAsync(tenantId, purchase.Id, ct))!;
    }

    public async Task VoidAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var p = await db.Purchases.Include(x => x.StockItems).Include(x => x.BulkItems)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.Purchase), id);
        if (p.Status == PurchaseStatus.CANCELLED)
            throw new BusinessException("La compra ya está anulada.");

        // Un equipo vendido/reservado/en service no puede "des-comprarse": quedaría una
        // venta con un equipo anulado y la caja no cerraría.
        var busy = p.StockItems.Where(i => i.Status is not (StockStatus.AVAILABLE or StockStatus.VOIDED)).ToList();
        if (busy.Count > 0)
            throw new BusinessException($"No se puede anular: {busy.Count} equipo(s) de esta compra ya se vendieron, están reservados o en service.");

        p.Status = PurchaseStatus.CANCELLED;
        p.StockItems.ToList().ForEach(i => i.Status = StockStatus.VOIDED);

        // Los equipos se marcan VOIDED (arriba) pero siguen "existiendo" para trazabilidad;
        // los accesorios no tienen ese concepto — lo único que se puede revertir es la
        // cantidad que esta compra le había sumado al acumulado de StockBulk.
        foreach (var bulk in p.BulkItems)
        {
            var stockBulk = await Money.FindStockBulkAsync(db, tenantId, bulk.AccessoryId, bulk.Color, ct);
            if (stockBulk == null || stockBulk.Quantity < bulk.Quantity)
                throw new BusinessException($"No se puede anular: ya se vendieron accesorios de esta compra (quedan {stockBulk?.Quantity ?? 0} de {bulk.Quantity}).");
            stockBulk.Quantity -= bulk.Quantity;
        }

        if (p.ProviderId.HasValue && p.AccountDebtUsd != 0)
            await Money.AdjustBalanceAsync(db, tenantId, p.ProviderId.Value, p.AccountDebtUsd, ct);

        var cajaMovements = await db.CashMovements
            .Where(m => m.TenantId == tenantId && m.ReferenceId == p.Id && m.ReferenceType == "PURCHASE")
            .ToListAsync(ct);
        foreach (var mov in cajaMovements)
            db.CashMovements.Add(new Domain.Entities.CashMovement
            {
                TenantId = tenantId,
                CajaId = mov.CajaId,
                Type = CashMovementType.INCOME,
                Method = mov.Method,
                Currency = mov.Currency,
                Amount = mov.Amount,
                AmountUsd = mov.AmountUsd,
                ExchangeRateUsd = mov.ExchangeRateUsd,
                ReferenceId = p.Id,
                ReferenceType = "PURCHASE_VOID",
                Detail = $"Reversión compra anulada #{p.Id.ToString("N")[..8].ToUpperInvariant()}"
            });

        await db.SaveChangesAsync(ct);
    }

    private static PurchaseDto Map(Domain.Entities.Purchase p) => new(
        p.Id, p.Provider?.Name, p.ProviderId, p.PurchaseDate, p.TotalUsd, p.Type, p.Status, p.Notes,
        p.StockItems.Select(s => new StockItemDto(s.Id, s.ModelId, s.Model?.Name ?? "", s.InternalCode, s.ImeiSerial,
            s.Color, s.StorageGb, s.Condition, s.ConditionGrade, s.BatteryPct, s.CostUsd, s.SuggestedPriceUsd,
            s.WholesalePriceUsd, s.Status, s.LocationId, s.Location?.Name, s.Notes, s.CreatedAt)).ToList(),
        p.BulkItems.Select(b => new PurchaseBulkItemDto(b.Id, b.AccessoryId, b.Accessory?.Name ?? "",
            b.Color, b.Quantity, b.CostUsd, b.SuggestedPriceUsd)).ToList()
    );

    public async Task<PurchaseDto> UpdateAsync(Guid tenantId, Guid id, UpdatePurchaseDto dto, CancellationToken ct = default)
    {
        var p = await db.Purchases.Include(x => x.StockItems).Include(x => x.BulkItems)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.Purchase), id);

        if (p.Status != PurchaseStatus.ACTIVE)
            throw new BusinessException("Solo se pueden editar compras activas.");

        if (dto.ProviderId.HasValue)
        {
            var providerExists = await db.Entities.AnyAsync(e => e.TenantId == tenantId && e.Id == dto.ProviderId.Value, ct);
            if (!providerExists) throw new NotFoundException(nameof(Domain.Entities.Entity), dto.ProviderId.Value);
        }

        // Lo pagado no cambia al editar: cambia el total, y con él la deuda con el proveedor.
        var oldProviderId = p.ProviderId;
        var oldDebt = p.AccountDebtUsd;
        var paidUsd = p.TotalUsd - p.AccountDebtUsd;

        p.ProviderId = dto.ProviderId;
        p.PurchaseDate = DateUtils.NormalizeToUtc(dto.PurchaseDate);
        p.Notes = dto.Notes;

        // Solo corrige valores de renglones existentes — no agrega ni quita ítems,
        // para no tener que lidiar con equipos que ya se vendieron desde que se cargó la compra.
        foreach (var itemDto in dto.DeviceItems)
        {
            var item = p.StockItems.FirstOrDefault(s => s.Id == itemDto.Id)
                ?? throw new NotFoundException(nameof(Domain.Entities.StockItem), itemDto.Id);
            item.ModelId = itemDto.ModelId;
            item.ImeiSerial = itemDto.ImeiSerial;
            item.Color = itemDto.Color;
            item.StorageGb = itemDto.StorageGb;
            item.Condition = itemDto.Condition;
            item.BatteryPct = itemDto.BatteryPct;
            item.CostUsd = itemDto.CostUsd;
            item.SuggestedPriceUsd = itemDto.SuggestedPriceUsd;
            item.WholesalePriceUsd = itemDto.WholesalePriceUsd;
        }

        foreach (var bulkDto in dto.BulkItems)
        {
            var bulkItem = p.BulkItems.FirstOrDefault(b => b.Id == bulkDto.Id)
                ?? throw new NotFoundException(nameof(Domain.Entities.PurchaseBulkItem), bulkDto.Id);

            // Si cambió de accesorio/color, hay que revertir la cantidad vieja del
            // StockBulk anterior y aplicar la nueva al StockBulk correspondiente.
            if (bulkDto.Quantity <= 0) throw new BusinessException("La cantidad de cada accesorio tiene que ser mayor a 0.");
            var oldStockBulk = await Money.FindStockBulkAsync(db, tenantId, bulkItem.AccessoryId, bulkItem.Color, ct);
            if (oldStockBulk == null || oldStockBulk.Quantity < bulkItem.Quantity)
                throw new BusinessException("No se puede cambiar ese renglón: ya se vendieron accesorios de esta compra.");
            oldStockBulk.Quantity -= bulkItem.Quantity;

            var newStockBulk = await Money.FindStockBulkAsync(db, tenantId, bulkDto.AccessoryId, bulkDto.Color, ct);
            if (newStockBulk != null)
                newStockBulk.Quantity += bulkDto.Quantity;
            else
                db.StockBulks.Add(new Domain.Entities.StockBulk
                {
                    TenantId = tenantId,
                    AccessoryId = bulkDto.AccessoryId,
                    Color = NormalizeColorForStorage(bulkDto.Color),
                    Quantity = bulkDto.Quantity,
                    CostUsd = bulkDto.CostUsd,
                    SuggestedPriceUsd = bulkDto.SuggestedPriceUsd
                });

            bulkItem.AccessoryId = bulkDto.AccessoryId;
            bulkItem.Color = bulkDto.Color;
            bulkItem.Quantity = bulkDto.Quantity;
            bulkItem.CostUsd = bulkDto.CostUsd;
            bulkItem.SuggestedPriceUsd = bulkDto.SuggestedPriceUsd;
        }

        p.TotalUsd = p.StockItems.Sum(i => i.CostUsd) + p.BulkItems.Sum(i => i.CostUsd * i.Quantity);

        if (oldProviderId.HasValue && oldDebt != 0)
            await Money.AdjustBalanceAsync(db, tenantId, oldProviderId.Value, oldDebt, ct);
        var newDebt = Math.Round(p.TotalUsd - paidUsd, 2);
        if (newDebt > Money.Tolerance(p.TotalUsd))
        {
            if (!p.ProviderId.HasValue)
                throw new BusinessException($"Con este cambio quedan u$d {newDebt:0.00} sin pagar. Elegí un proveedor para dejarlos en su cuenta corriente.");
            p.AccountDebtUsd = newDebt;
            await Money.AdjustBalanceAsync(db, tenantId, p.ProviderId.Value, -newDebt, ct);
        }
        else p.AccountDebtUsd = 0;

        await db.SaveChangesAsync(ct);
        return (await GetByIdAsync(tenantId, p.Id, ct))!;
    }
}

// ─── RESERVATION SERVICE ───────────────────────────────────
public class ReservationService(AppDbContext db, IEmailService emailService, ITcBlueService tcBlue) : IReservationService
{
    public async Task<PagedResult<ReservationDto>> GetPagedAsync(Guid tenantId, ReservationStatus? status, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.Reservations.Include(r => r.Entity).Include(r => r.StockItem).ThenInclude(s => s!.Model)
            .Where(r => r.TenantId == tenantId);
        if (status.HasValue) q = q.Where(r => r.Status == status.Value);
        var total = await q.CountAsync(ct);
        var items = await q.OrderBy(r => r.PickupDate).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<ReservationDto>(items.Select(Map), total, page, pageSize);
    }

    public async Task<ReservationDto?> GetByIdAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var r = await db.Reservations.Include(x => x.Entity).Include(x => x.StockItem).ThenInclude(s => s!.Model)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct);
        return r == null ? null : Map(r);
    }

    public async Task<ReservationDto> CreateAsync(Guid tenantId, CreateReservationDto dto, CancellationToken ct = default)
    {
        if (dto.AgreedPriceUsd <= 0) throw new BusinessException("El precio acordado tiene que ser mayor a 0.");
        if (dto.DepositAmountUsd < 0) throw new BusinessException("La seña no puede ser negativa.");
        if (dto.DepositAmountUsd > dto.AgreedPriceUsd) throw new BusinessException("La seña no puede superar el precio acordado.");
        if (dto.EntityId.HasValue && !await db.Entities.AnyAsync(e => e.TenantId == tenantId && e.Id == dto.EntityId.Value, ct))
            throw new NotFoundException(nameof(Domain.Entities.Entity), dto.EntityId.Value);

        var res = new Domain.Entities.Reservation
        {
            TenantId = tenantId,
            EntityId = dto.EntityId,
            RetailClientName = dto.RetailClientName,
            RetailClientPhone = dto.RetailClientPhone,
            StockItemId = dto.StockItemId,
            StockBulkId = dto.StockBulkId,
            SaleCategory = dto.SaleCategory,
            PickupDate = DateUtils.NormalizeToUtc(dto.PickupDate),
            AgreedPriceUsd = dto.AgreedPriceUsd,
            DepositAmountUsd = dto.DepositAmountUsd,
            DepositMethod = dto.DepositMethod,
            Notes = dto.Notes,
            Status = ReservationStatus.ACTIVE
        };
        if (dto.StockItemId.HasValue)
        {
            var si = await db.StockItems.FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == dto.StockItemId.Value, ct)
                ?? throw new NotFoundException(nameof(Domain.Entities.StockItem), dto.StockItemId.Value);
            if (si.Status != StockStatus.AVAILABLE)
                throw new BusinessException($"El equipo no está disponible para reservar (estado: {si.Status}).");
            si.Status = StockStatus.RESERVED;
        }
        db.Reservations.Add(res);

        // La seña es plata real que entra a la caja en el momento de la reserva —
        // sin esto quedaba solo como dato del formulario y nunca se veía en Cajas.
        if (dto.DepositAmountUsd > 0 && dto.DepositMethod.HasValue)
        {
            // La seña se carga en u$d; si se cobró en pesos, la caja de pesos tiene que
            // ver pesos (antes se grababan los dólares como si fueran pesos).
            var rate = dto.DepositExchangeRateUsd;
            if (Money.IsArsMethod(dto.DepositMethod.Value) && rate is not > 1) rate = await tcBlue.GetCurrentRateAsync(ct);
            var (currency, amount, appliedRate) = Money.FromUsd(dto.DepositMethod.Value, dto.DepositAmountUsd, rate);
            var defaultCaja = await Money.DefaultCajaAsync(db, tenantId, ct);
            if (defaultCaja != null)
            {
                var clientLabel = dto.RetailClientName ?? "Reserva";
                db.CashMovements.Add(new Domain.Entities.CashMovement
                {
                    TenantId = tenantId,
                    CajaId = defaultCaja.Id,
                    Type = CashMovementType.INCOME,
                    Method = dto.DepositMethod.Value,
                    Currency = currency,
                    Amount = amount,
                    ExchangeRateUsd = appliedRate,
                    AmountUsd = dto.DepositAmountUsd,
                    ReferenceId = res.Id,
                    ReferenceType = "RESERVATION_DEPOSIT",
                    Detail = $"Seña de reserva — {clientLabel}"
                });
            }
        }

        await db.SaveChangesAsync(ct);
        return (await GetByIdAsync(tenantId, res.Id, ct))!;
    }

    public async Task CancelAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var r = await db.Reservations.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.Reservation), id);
        if (r.Status != ReservationStatus.ACTIVE)
            throw new BusinessException("Solo se pueden cancelar reservas activas.");
        // La seña queda en caja (se pierde al cancelar). Si se devuelve, se registra
        // como egreso en Cajas.
        r.Status = ReservationStatus.CANCELLED;
        if (r.StockItemId.HasValue)
        {
            var si = await db.StockItems.FirstOrDefaultAsync(s => s.TenantId == tenantId && s.Id == r.StockItemId.Value, ct);
            if (si is { Status: StockStatus.RESERVED }) si.Status = StockStatus.AVAILABLE;
        }
        await db.SaveChangesAsync(ct);
    }

    public async Task<SaleDto> ConvertToSaleAsync(Guid tenantId, Guid reservationId, CreateSaleDto dto, CancellationToken ct = default)
    {
        var r = await db.Reservations.FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == reservationId, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.Reservation), reservationId);
        if (r.Status != ReservationStatus.ACTIVE)
            throw new BusinessException("La reserva ya no está activa.");
        if (r.StockItemId.HasValue && !dto.Items.Any(i => i.StockItemId == r.StockItemId))
            throw new BusinessException("La venta tiene que incluir el equipo reservado.");
        // Se marca antes de crear la venta para que quede en el mismo SaveChanges.
        r.Status = ReservationStatus.SOLD;
        var saleService = new SaleService(db, emailService);
        return await saleService.CreateInternalAsync(tenantId, dto with { Origin = SaleOrigin.RESERVATION }, r, ct);
    }

    private static ReservationDto Map(Domain.Entities.Reservation r) => new(
        r.Id, r.EntityId, r.StockItemId, r.Entity?.Name ?? r.RetailClientName, r.Entity?.Phone ?? r.RetailClientPhone,
        r.StockItem?.Model?.Name ?? "Accesorio", r.SaleCategory, r.PickupDate,
        r.Status, r.DepositAmountUsd, r.AgreedPriceUsd, r.Notes, r.CreatedAt
    );
}

// ─── CAJA SERVICE ──────────────────────────────────────────
public class CajaService(AppDbContext db) : ICajaService
{
    public async Task<IEnumerable<CajaDto>> GetCajasAsync(Guid tenantId, CancellationToken ct = default)
    {
        var cajas = await db.Cajas.Where(c => c.TenantId == tenantId && c.IsActive).ToListAsync(ct);
        if (cajas.Count == 0)
        {
            cajas.Add(await Money.DefaultCajaAsync(db, tenantId, ct));
            await db.SaveChangesAsync(ct);
        }
        var result = new List<CajaDto>();
        foreach (var caja in cajas)
        {
            var movs = await db.CashMovements.Where(m => m.CajaId == caja.Id).ToListAsync(ct);
            decimal Bal(PaymentMethod m) => movs.Where(x => x.Method == m)
                .Sum(x => x.Type == CashMovementType.INCOME || x.Type == CashMovementType.SALE ? x.Amount : -x.Amount);
            result.Add(new CajaDto(caja.Id, caja.Name, caja.IsDefault, caja.IsActive,
                Bal(PaymentMethod.USD_CASH), Bal(PaymentMethod.USDT), Bal(PaymentMethod.ARS_CASH), Bal(PaymentMethod.ARS_TR),
                Bal(PaymentMethod.MERCADOPAGO)));
        }
        return result;
    }

    public async Task<PagedResult<CashMovementDto>> GetMovementsAsync(Guid tenantId, Guid? cajaId, DateTime? from, DateTime? to, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.CashMovements.Include(m => m.Caja).Include(m => m.Category)
            .Where(m => m.TenantId == tenantId);
        if (cajaId.HasValue) q = q.Where(m => m.CajaId == cajaId.Value);
        if (from.HasValue) q = q.Where(m => m.CreatedAt >= from.Value);
        if (to.HasValue) q = q.Where(m => m.CreatedAt <= to.Value);
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(m => m.CreatedAt)
            .Skip((page - 1) * pageSize).Take(pageSize)
            .Select(m => new CashMovementDto(m.Id, m.Caja.Name, m.Type, m.Method, m.Amount,
                m.AmountUsd, m.Currency, m.Detail, m.Category != null ? m.Category.Name : null, m.CreatedAt))
            .ToListAsync(ct);
        return new PagedResult<CashMovementDto>(items, total, page, pageSize);
    }

    public async Task<CashMovementDto> RegisterMovementAsync(Guid tenantId, CreateCashMovementDto dto, CancellationToken ct = default)
    {
        if (!await db.Cajas.AnyAsync(c => c.TenantId == tenantId && c.Id == dto.CajaId, ct))
            throw new NotFoundException(nameof(Domain.Entities.Caja), dto.CajaId);
        // Ventas y compras generan sus propios movimientos; a mano solo ingresos/egresos.
        if (dto.Type is not (CashMovementType.INCOME or CashMovementType.EXPENSE))
            throw new BusinessException("Un movimiento manual solo puede ser ingreso o egreso.");
        var amountUsd = Money.ToUsd(new PaymentDto(dto.Method, dto.Currency, dto.Amount, dto.ExchangeRateUsd));

        var mov = new Domain.Entities.CashMovement
        {
            TenantId = tenantId,
            CajaId = dto.CajaId,
            Type = dto.Type,
            Method = dto.Method,
            Currency = dto.Currency,
            Amount = dto.Amount,
            ExchangeRateUsd = dto.Currency == Currency.USD ? 1 : dto.ExchangeRateUsd,
            AmountUsd = amountUsd,
            MovementCategoryId = dto.CategoryId,
            Detail = dto.Detail
        };
        db.CashMovements.Add(mov);
        await db.SaveChangesAsync(ct);
        var caja = await db.Cajas.FindAsync([dto.CajaId], ct);
        return new CashMovementDto(mov.Id, caja?.Name ?? "", mov.Type, mov.Method, mov.Amount,
            mov.AmountUsd, mov.Currency, mov.Detail, null, mov.CreatedAt);
    }

    // El período de un cierre va desde el cierre anterior de esa caja (o desde
    // siempre, si nunca se cerró) hasta ahora — así nunca se cuenta un movimiento
    // dos veces ni se depende de que el cierre coincida con un día calendario.
    // Importante: el piso NO es caja.CreatedAt — un movimiento puede tener fecha
    // anterior al alta de la fila (datos de ejemplo con fecha retroactiva, un
    // ajuste manual cargado con fecha pasada, etc.) y no por eso hay que excluirlo.
    private async Task<(DateTime From, DateTime To, List<Domain.Entities.CashMovement> Movs)> PendingPeriodAsync(Guid tenantId, Guid cajaId, CancellationToken ct)
    {
        var cajaExists = await db.Cajas.AnyAsync(c => c.TenantId == tenantId && c.Id == cajaId, ct);
        if (!cajaExists) throw new NotFoundException(nameof(Domain.Entities.Caja), cajaId);
        var lastClosing = await db.CashClosings
            .Where(c => c.TenantId == tenantId && c.CajaId == cajaId)
            .OrderByDescending(c => c.PeriodTo)
            .FirstOrDefaultAsync(ct);
        var from = lastClosing?.PeriodTo ?? DateTime.MinValue;
        var to = DateTime.UtcNow;
        var movs = await db.CashMovements
            .Where(m => m.TenantId == tenantId && m.CajaId == cajaId && m.CreatedAt > from && m.CreatedAt <= to)
            .ToListAsync(ct);
        // "from" solo se muestra como etiqueta del período — si nunca hubo cierre,
        // mostrar el movimiento más antiguo real en vez del sentinel DateTime.MinValue.
        var displayFrom = lastClosing != null ? from : (movs.Count > 0 ? movs.Min(m => m.CreatedAt) : to);
        return (displayFrom, to, movs);
    }

    public async Task<CashClosingPreviewDto> GetClosingPreviewAsync(Guid tenantId, Guid cajaId, CancellationToken ct = default)
    {
        var (from, to, movs) = await PendingPeriodAsync(tenantId, cajaId, ct);
        decimal Expected(PaymentMethod m) => movs.Where(x => x.Method == m)
            .Sum(x => x.Type == CashMovementType.INCOME || x.Type == CashMovementType.SALE ? x.Amount : -x.Amount);
        return new CashClosingPreviewDto(
            cajaId, from, to,
            Expected(PaymentMethod.USD_CASH), Expected(PaymentMethod.ARS_CASH),
            Expected(PaymentMethod.USDT), Expected(PaymentMethod.ARS_TR), Expected(PaymentMethod.MERCADOPAGO),
            movs.Where(m => m.Type is CashMovementType.INCOME or CashMovementType.SALE).Sum(m => m.AmountUsd),
            movs.Where(m => m.Type is CashMovementType.EXPENSE or CashMovementType.PURCHASE).Sum(m => m.AmountUsd)
        );
    }

    public async Task<CashClosingDto> CloseCajaAsync(Guid tenantId, Guid userId, string userName, CloseCajaDto dto, CancellationToken ct = default)
    {
        var caja = await db.Cajas.FirstOrDefaultAsync(c => c.TenantId == tenantId && c.Id == dto.CajaId, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.Caja), dto.CajaId);
        var (from, to, movs) = await PendingPeriodAsync(tenantId, dto.CajaId, ct);
        decimal Expected(PaymentMethod m) => movs.Where(x => x.Method == m)
            .Sum(x => x.Type == CashMovementType.INCOME || x.Type == CashMovementType.SALE ? x.Amount : -x.Amount);

        var closing = new Domain.Entities.CashClosing
        {
            TenantId = tenantId,
            CajaId = dto.CajaId,
            PeriodFrom = from,
            PeriodTo = to,
            UserId = userId,
            UserName = userName,
            ExpectedUsdCash = Expected(PaymentMethod.USD_CASH),
            CountedUsdCash = dto.CountedUsdCash,
            ExpectedArsCash = Expected(PaymentMethod.ARS_CASH),
            CountedArsCash = dto.CountedArsCash,
            ExpectedUsdt = Expected(PaymentMethod.USDT),
            ExpectedArsTr = Expected(PaymentMethod.ARS_TR),
            ExpectedMercadoPago = Expected(PaymentMethod.MERCADOPAGO),
            IngresosUsd = movs.Where(m => m.Type is CashMovementType.INCOME or CashMovementType.SALE).Sum(m => m.AmountUsd),
            EgresosUsd = movs.Where(m => m.Type is CashMovementType.EXPENSE or CashMovementType.PURCHASE).Sum(m => m.AmountUsd),
            Notes = dto.Notes,
        };
        db.CashClosings.Add(closing);
        await db.SaveChangesAsync(ct);
        return MapClosing(closing, caja.Name);
    }

    public async Task<PagedResult<CashClosingDto>> GetClosingsAsync(Guid tenantId, Guid cajaId, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.CashClosings.Include(c => c.Caja)
            .Where(c => c.TenantId == tenantId && c.CajaId == cajaId)
            .OrderByDescending(c => c.PeriodTo);
        var total = await q.CountAsync(ct);
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<CashClosingDto>(items.Select(c => MapClosing(c, c.Caja.Name)), total, page, pageSize);
    }

    private static CashClosingDto MapClosing(Domain.Entities.CashClosing c, string cajaName) => new(
        c.Id, c.CajaId, cajaName, c.PeriodFrom, c.PeriodTo,
        c.ExpectedUsdCash, c.CountedUsdCash, c.CountedUsdCash - c.ExpectedUsdCash,
        c.ExpectedArsCash, c.CountedArsCash, c.CountedArsCash - c.ExpectedArsCash,
        c.ExpectedUsdt, c.ExpectedArsTr, c.ExpectedMercadoPago,
        c.IngresosUsd, c.EgresosUsd, c.UserName, c.Notes, c.CreatedAt
    );
}

// ─── SERVICE TECH ──────────────────────────────────────────
public class ServiceTechService(AppDbContext db, IEmailService emailService, ITcBlueService tcBlue) : IServiceTechService
{
    private async Task<string> NextSvCodeAsync(Guid tenantId, CancellationToken ct)
    {
        var count = await db.ServiceClientJobs.CountAsync(j => j.TenantId == tenantId, ct);
        return $"SV-{(count + 1):D3}";
    }

    public async Task<PagedResult<ServiceClientJobDto>> GetClientJobsPagedAsync(Guid tenantId, ServiceJobStatus? status, string? search, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.ServiceClientJobs.Include(j => j.Technician).Where(j => j.TenantId == tenantId);
        if (status.HasValue) q = q.Where(j => j.Status == status.Value);
        if (!string.IsNullOrWhiteSpace(search))
            q = q.Where(j => j.RetailClientName.Contains(search) || j.SvCode.Contains(search) ||
                             (j.ImeiSerial != null && j.ImeiSerial.Contains(search)));
        var total = await q.CountAsync(ct);
        var items = await q.OrderByDescending(j => j.CreatedAt).Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<ServiceClientJobDto>(items.Select(Map), total, page, pageSize);
    }

    public async Task<ServiceClientJobDto?> GetClientJobByIdAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var j = await db.ServiceClientJobs.Include(x => x.Technician)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == id, ct);
        return j == null ? null : Map(j);
    }

    public async Task<ServiceClientJobDto> CreateClientJobAsync(Guid tenantId, CreateServiceClientJobDto dto, CancellationToken ct = default)
    {
        if (dto.PriceToClientUsd < 0 || dto.TechnicianCostUsd < 0 || dto.DepositAmount < 0)
            throw new BusinessException("Los montos del service no pueden ser negativos.");
        if (dto.PriceToClientUsd > 0 && dto.DepositAmount > dto.PriceToClientUsd)
            throw new BusinessException("La seña no puede superar el precio al cliente.");
        if (dto.DepositAmount > 0 && !dto.DepositMethod.HasValue)
            throw new BusinessException("Elegí el método de pago de la seña.");

        Guid? technicianId = dto.TechnicianId;
        if (dto.TechnicianId.HasValue)
        {
            var existingEntity = await db.Entities.FirstOrDefaultAsync(e => e.TenantId == tenantId && e.Id == dto.TechnicianId.Value, ct);
            if (existingEntity is not null)
            {
                technicianId = existingEntity.Id;
            }
            else
            {
                var teamUser = await db.TenantUsers.FirstOrDefaultAsync(u => u.TenantId == tenantId && u.Id == dto.TechnicianId.Value && u.IsActive, ct);
                // Reusar la ficha de técnico de este usuario: si no, cada orden creaba un
                // técnico nuevo y su cuenta corriente quedaba repartida en varias fichas.
                var existingTech = teamUser is null ? null : await db.Entities.FirstOrDefaultAsync(e =>
                    e.TenantId == tenantId && e.Type == EntityType.TECHNICIAN && e.IsActive &&
                    (e.Email == teamUser.Email || e.Name == teamUser.DisplayName), ct);
                if (existingTech is not null)
                {
                    technicianId = existingTech.Id;
                }
                else if (teamUser is not null)
                {
                    var technicianEntity = new Domain.Entities.Entity
                    {
                        TenantId = tenantId,
                        Type = EntityType.TECHNICIAN,
                        Name = teamUser.DisplayName,
                        Email = teamUser.Email,
                        IsActive = true,
                    };
                    db.Entities.Add(technicianEntity);
                    await db.SaveChangesAsync(ct);
                    technicianId = technicianEntity.Id;
                }
            }
        }

        var job = new Domain.Entities.ServiceClientJob
        {
            TenantId = tenantId,
            SvCode = await NextSvCodeAsync(tenantId, ct),
            RetailClientName = dto.RetailClientName,
            RetailClientPhone = dto.RetailClientPhone,
            RetailClientEmail = dto.RetailClientEmail,
            DeviceModel = dto.DeviceModel,
            ImeiSerial = dto.ImeiSerial,
            IssueDescription = dto.IssueDescription,
            TechnicianId = technicianId,
            PriceToClientUsd = dto.PriceToClientUsd,
            TechnicianCostUsd = dto.TechnicianCostUsd,
            DepositMethod = dto.DepositMethod,
            DepositAmount = dto.DepositAmount,
            LimitDate = dto.LimitDate,
            Status = ServiceJobStatus.OPEN
        };
        db.ServiceClientJobs.Add(job);

        // La seña del service es plata real que entra a la caja al recibir el equipo —
        // sin esto quedaba solo como dato de la orden y nunca se veía en Cajas.
        if (dto.DepositAmount > 0 && dto.DepositMethod.HasValue)
        {
            var rate = dto.DepositExchangeRateUsd;
            if (Money.IsArsMethod(dto.DepositMethod.Value) && rate is not > 1) rate = await tcBlue.GetCurrentRateAsync(ct);
            var (currency, amount, appliedRate) = Money.FromUsd(dto.DepositMethod.Value, dto.DepositAmount, rate);
            var defaultCaja = await Money.DefaultCajaAsync(db, tenantId, ct);
            if (defaultCaja != null)
            {
                db.CashMovements.Add(new Domain.Entities.CashMovement
                {
                    TenantId = tenantId,
                    CajaId = defaultCaja.Id,
                    Type = CashMovementType.INCOME,
                    Method = dto.DepositMethod.Value,
                    Currency = currency,
                    Amount = amount,
                    ExchangeRateUsd = appliedRate,
                    AmountUsd = dto.DepositAmount,
                    ReferenceId = job.Id,
                    ReferenceType = "SERVICE_DEPOSIT",
                    Detail = $"Seña de servicio técnico — {job.SvCode} {dto.RetailClientName}"
                });
            }
        }

        await db.SaveChangesAsync(ct);
        return (await GetClientJobByIdAsync(tenantId, job.Id, ct))!;
    }

    public async Task<ServiceClientJobDto> UpdateJobStatusAsync(Guid tenantId, Guid id, UpdateServiceJobStatusDto dto, CancellationToken ct = default)
    {
        var job = await db.ServiceClientJobs.Include(j => j.Technician)
            .FirstOrDefaultAsync(j => j.TenantId == tenantId && j.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.ServiceClientJob), id);
        if (job.Status == ServiceJobStatus.CANCELLED)
            throw new BusinessException("La orden está anulada.");
        if (job.Status is ServiceJobStatus.DELIVERED or ServiceJobStatus.CLOSED && dto.Status is not ServiceJobStatus.CLOSED)
            throw new BusinessException("Una orden entregada no puede volver atrás.");
        if (dto.Status == ServiceJobStatus.CANCELLED)
            throw new BusinessException("Para anular la orden usá la opción Anular.");
        if (dto.Status == ServiceJobStatus.CLOSED && job.Status is not (ServiceJobStatus.DELIVERED or ServiceJobStatus.CLOSED))
            throw new BusinessException("Solo se puede cerrar una orden ya entregada.");

        var wasReady = job.Status == ServiceJobStatus.READY_FOR_DELIVERY;
        if (dto.Status == ServiceJobStatus.DELIVERED && job.Status != ServiceJobStatus.DELIVERED)
            await SettleOnDeliveryAsync(tenantId, job, dto.Payments ?? [], ct);
        job.Status = dto.Status;
        await db.SaveChangesAsync(ct);

        if (!wasReady && dto.Status == ServiceJobStatus.READY_FOR_DELIVERY && !string.IsNullOrWhiteSpace(job.RetailClientEmail) && !Domain.DemoTenant.Is(tenantId))
        {
            await emailService.SendServiceReadyAsync(job.RetailClientEmail, job.RetailClientName, job.SvCode, job.DeviceModel, ct);
        }

        return Map(job);
    }

    // Al entregar: entra a caja el saldo (precio − seña) y el costo del técnico queda
    // como deuda en su cuenta corriente. Antes el service solo movía la seña.
    private async Task SettleOnDeliveryAsync(Guid tenantId, Domain.Entities.ServiceClientJob job, List<PaymentDto> payments, CancellationToken ct)
    {
        var depositUsd = job.DepositMethod.HasValue ? job.DepositAmount : 0m;
        var remainingUsd = Math.Max(0, job.PriceToClientUsd - depositUsd);
        var paidUsd = payments.Sum(Money.ToUsd);
        var tolerance = Money.Tolerance(job.PriceToClientUsd);
        if (Math.Abs(paidUsd - remainingUsd) > tolerance)
            throw new BusinessException($"Para entregar hay que cobrar el saldo de u$d {remainingUsd:0.00} (cargaste u$d {paidUsd:0.00}).");

        var defaultCaja = await Money.DefaultCajaAsync(db, tenantId, ct);
        if (defaultCaja != null)
            foreach (var p in payments)
                db.CashMovements.Add(new Domain.Entities.CashMovement
                {
                    TenantId = tenantId,
                    CajaId = defaultCaja.Id,
                    Type = CashMovementType.INCOME,
                    Method = p.Method,
                    Currency = p.Currency,
                    Amount = p.Amount,
                    ExchangeRateUsd = p.ExchangeRateUsd,
                    AmountUsd = Money.ToUsd(p),
                    ReferenceId = job.Id,
                    ReferenceType = "SERVICE_PAYMENT",
                    Detail = $"Cobro de servicio técnico — {job.SvCode} {job.RetailClientName}"
                });

        if (job.TechnicianId.HasValue && job.TechnicianCostUsd > 0)
            await Money.AdjustBalanceAsync(db, tenantId, job.TechnicianId.Value, -job.TechnicianCostUsd, ct);
    }

    public async Task VoidJobAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var job = await db.ServiceClientJobs.FirstOrDefaultAsync(j => j.TenantId == tenantId && j.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.ServiceClientJob), id);
        if (job.Status == ServiceJobStatus.CANCELLED)
            throw new BusinessException("La orden ya está anulada.");

        // Anular deshace la plata de la orden: seña, cobro del saldo y deuda con el técnico.
        var movs = await db.CashMovements
            .Where(m => m.TenantId == tenantId && m.ReferenceId == job.Id &&
                        (m.ReferenceType == "SERVICE_DEPOSIT" || m.ReferenceType == "SERVICE_PAYMENT"))
            .ToListAsync(ct);
        foreach (var mov in movs)
            db.CashMovements.Add(new Domain.Entities.CashMovement
            {
                TenantId = tenantId,
                CajaId = mov.CajaId,
                Type = CashMovementType.EXPENSE,
                Method = mov.Method,
                Currency = mov.Currency,
                Amount = mov.Amount,
                AmountUsd = mov.AmountUsd,
                ExchangeRateUsd = mov.ExchangeRateUsd,
                ReferenceId = job.Id,
                ReferenceType = "SERVICE_VOID",
                Detail = $"Reversión servicio técnico anulado — {job.SvCode}"
            });

        if (job.Status is ServiceJobStatus.DELIVERED or ServiceJobStatus.CLOSED &&
            job.TechnicianId.HasValue && job.TechnicianCostUsd > 0)
            await Money.AdjustBalanceAsync(db, tenantId, job.TechnicianId.Value, job.TechnicianCostUsd, ct);

        job.Status = ServiceJobStatus.CANCELLED;
        await db.SaveChangesAsync(ct);
    }

    private static ServiceClientJobDto Map(Domain.Entities.ServiceClientJob j) => new(
        j.Id, j.SvCode, j.RetailClientName, j.RetailClientPhone, j.RetailClientEmail, j.DeviceModel,
        j.ImeiSerial, j.IssueDescription, j.Technician?.Name, j.PriceToClientUsd,
        j.TechnicianCostUsd, j.DepositAmount, j.Status, j.LimitDate, j.CreatedAt,
        // Lo que falta cobrar al entregar (la seña solo cuenta si entró a caja).
        Math.Max(0, j.PriceToClientUsd - (j.DepositMethod.HasValue ? j.DepositAmount : 0m))
    );
}

// ─── CUENTAS CORRIENTES SERVICE ────────────────────────────
public class CuentasCorrientesService(AppDbContext db) : ICuentasCorrientesService
{
    public async Task<PagedResult<EntityBalanceDto>> GetBalancesAsync(Guid tenantId, EntityType? type, string? filter, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.Entities.Include(e => e.Balance)
            .Where(e => e.TenantId == tenantId && e.IsActive);
        if (type.HasValue) q = q.Where(e => e.Type == type.Value);
        if (!string.IsNullOrWhiteSpace(filter))
        {
            q = filter switch
            {
                "cobrar" => q.Where(e => e.Balance != null && e.Balance.BalanceUsd > 0),
                "pagar" => q.Where(e => e.Balance != null && e.Balance.BalanceUsd < 0),
                "cero" => q.Where(e => e.Balance == null || e.Balance.BalanceUsd == 0),
                _ => q
            };
        }
        var total = await q.CountAsync(ct);
        var items = await q.OrderBy(e => e.Name).Skip((page - 1) * pageSize).Take(pageSize)
            .Select(e => new EntityBalanceDto(e.Id, e.Name, e.Phone, e.Type, e.Balance != null ? e.Balance.BalanceUsd : 0))
            .ToListAsync(ct);
        return new PagedResult<EntityBalanceDto>(items, total, page, pageSize);
    }

    public async Task<EntityBalanceDto?> GetByEntityAsync(Guid tenantId, Guid entityId, CancellationToken ct = default)
    {
        var e = await db.Entities.Include(x => x.Balance)
            .FirstOrDefaultAsync(x => x.TenantId == tenantId && x.Id == entityId, ct);
        if (e == null) return null;
        return new EntityBalanceDto(e.Id, e.Name, e.Phone, e.Type, e.Balance?.BalanceUsd ?? 0);
    }

    public async Task RecordPaymentAsync(Guid tenantId, RecordDebtPaymentDto dto, CancellationToken ct = default)
    {
        if (dto.AmountUsd == 0) throw new BusinessException("El monto tiene que ser distinto de 0.");
        if (dto.Currency == Currency.ARS && dto.ExchangeRateUsd <= 1)
            throw new BusinessException("Falta el tipo de cambio del pago en pesos.");
        await Money.AdjustBalanceAsync(db, tenantId, dto.EntityId, dto.AmountUsd, ct);

        // La plata que entra/sale por esta pantalla es tan real como la de una venta o
        // compra — sin esto, cobrar/pagar una cuenta corriente actualiza el saldo pero
        // la plata "desaparece": nunca queda un movimiento en Cajas.
        var entity = await db.Entities.FirstOrDefaultAsync(e => e.TenantId == tenantId && e.Id == dto.EntityId, ct);
        var defaultCaja = await Money.DefaultCajaAsync(db, tenantId, ct);
        if (defaultCaja != null)
        {
            var amountUsd = Math.Abs(dto.AmountUsd);
            var amount = dto.Currency == Currency.USD ? amountUsd : amountUsd * dto.ExchangeRateUsd;
            db.CashMovements.Add(new Domain.Entities.CashMovement
            {
                TenantId = tenantId,
                CajaId = defaultCaja.Id,
                // Saldo bajaba (< 0) al ajustarlo con dto.AmountUsd < 0 significa que cobramos → entra plata.
                Type = dto.AmountUsd < 0 ? CashMovementType.INCOME : CashMovementType.EXPENSE,
                Method = dto.Method,
                Currency = dto.Currency,
                Amount = amount,
                ExchangeRateUsd = dto.Currency == Currency.USD ? 1 : dto.ExchangeRateUsd,
                AmountUsd = amountUsd,
                ReferenceId = dto.EntityId,
                ReferenceType = "DEBT_PAYMENT",
                Detail = $"{(dto.AmountUsd < 0 ? "Cobro" : "Pago")} cuenta corriente — {entity?.Name ?? "Cuenta"}{(string.IsNullOrWhiteSpace(dto.Notes) ? "" : $" ({dto.Notes})")}"
            });
        }

        await db.SaveChangesAsync(ct);
    }
}

// ─── RETENTION SERVICE ─────────────────────────────────────
public class RetentionService(AppDbContext db) : IRetentionService
{
    public async Task<IEnumerable<RetentionRuleDto>> GetRulesAsync(Guid tenantId, CancellationToken ct = default)
        => await db.RetentionRules.Where(r => r.TenantId == tenantId)
            .Select(r => new RetentionRuleDto(r.Id, r.RuleType, r.DaysAfterSale, r.MessageTemplate, r.IsActive))
            .ToListAsync(ct);

    public async Task<RetentionRuleDto> UpsertRuleAsync(Guid tenantId, RetentionRuleDto dto, CancellationToken ct = default)
    {
        var rule = await db.RetentionRules.FirstOrDefaultAsync(r => r.TenantId == tenantId && r.Id == dto.Id, ct);
        if (rule == null)
        {
            rule = new Domain.Entities.RetentionRule { TenantId = tenantId };
            db.RetentionRules.Add(rule);
        }
        rule.RuleType = dto.RuleType; rule.DaysAfterSale = dto.DaysAfterSale;
        rule.MessageTemplate = dto.MessageTemplate; rule.IsActive = dto.IsActive;
        await db.SaveChangesAsync(ct);
        return new RetentionRuleDto(rule.Id, rule.RuleType, rule.DaysAfterSale, rule.MessageTemplate, rule.IsActive);
    }

    public async Task<RetentionTouchpointsPageDto> GetTouchpointsAsync(Guid tenantId, string? status, int page, int pageSize, CancellationToken ct = default)
    {
        var rules = await db.RetentionRules.Where(r => r.TenantId == tenantId && r.IsActive).ToListAsync(ct);
        var sales = await db.Sales
            .Include(s => s.Entity)
            .Include(s => s.Items).ThenInclude(i => i.StockItem).ThenInclude(si => si!.Model)
            .Where(s => s.TenantId == tenantId && s.Status == SaleStatus.COMPLETED)
            .ToListAsync(ct);
        var now = DateTime.UtcNow;
        var touchpoints = new List<RetentionTouchpointDto>();
        foreach (var sale in sales)
            foreach (var rule in rules)
            {
                var triggerDate = sale.SaleDate.AddDays(rule.DaysAfterSale);
                var tpStatus = triggerDate.Date == now.Date ? "PARA_HOY" :
                               triggerDate < now ? "VENCIDO" : "PENDIENTE";

                var clientName = sale.Entity?.Name ?? sale.RetailClientName ?? "Cliente";
                var modelName = sale.Items
                    .Where(i => i.StockItem?.Model != null)
                    .Select(i => i.StockItem!.Model.Name)
                    .FirstOrDefault() ?? "tu equipo";
                var message = rule.MessageTemplate
                    .Replace("{cliente}", clientName)
                    .Replace("{modelo}", modelName);

                touchpoints.Add(new RetentionTouchpointDto(
                    sale.Id, clientName,
                    sale.Entity?.Phone ?? sale.RetailClientPhone,
                    rule.RuleType, message, triggerDate, tpStatus));
            }

        // Los contadores de las tarjetas de resumen (Para hoy / Vencidos / Total) son
        // siempre sobre el conjunto completo, sin importar qué pestaña de estado esté
        // filtrada en la tabla paginada de abajo.
        var totalAll = touchpoints.Count;
        var paraHoyCount = touchpoints.Count(t => t.Status == "PARA_HOY");
        var vencidoCount = touchpoints.Count(t => t.Status == "VENCIDO");
        var pendienteCount = touchpoints.Count(t => t.Status == "PENDIENTE");

        var filtered = (status != null ? touchpoints.Where(t => t.Status == status) : touchpoints)
            .OrderBy(t => t.TriggerDate).ToList();
        var pageItems = filtered.Skip((page - 1) * pageSize).Take(pageSize);

        return new RetentionTouchpointsPageDto(pageItems, filtered.Count, page, pageSize,
            totalAll, paraHoyCount, vencidoCount, pendienteCount);
    }
}

// ─── CATALOG SERVICE ───────────────────────────────────────
public class CatalogService(AppDbContext db) : ICatalogService
{
    public async Task<IEnumerable<CatalogModelDto>> GetModelsAsync(Guid tenantId, CancellationToken ct = default)
        => await db.CatalogModels.Where(m => m.TenantId == tenantId)
            .Select(m => new CatalogModelDto(m.Id, m.Name, m.IdType, m.RequiresStorage, m.RequiresColor))
            .ToListAsync(ct);

    public async Task<IEnumerable<CatalogAccessoryDto>> GetAccessoriesAsync(Guid tenantId, CancellationToken ct = default)
        => await db.CatalogAccessories.Where(a => a.TenantId == tenantId)
            .Select(a => new CatalogAccessoryDto(a.Id, a.Name, a.RequiresModel, a.RequiresColor))
            .ToListAsync(ct);

    public async Task<IEnumerable<CatalogLocationDto>> GetLocationsAsync(Guid tenantId, CancellationToken ct = default)
        => await db.CatalogLocations.Where(l => l.TenantId == tenantId)
            .Select(l => new CatalogLocationDto(l.Id, l.Name))
            .ToListAsync(ct);

    public async Task<CatalogModelDto> CreateModelAsync(Guid tenantId, string name, string idType, CancellationToken ct = default)
    {
        var m = new Domain.Entities.CatalogModel { TenantId = tenantId, Name = name, IdType = idType };
        db.CatalogModels.Add(m);
        await db.SaveChangesAsync(ct);
        return new CatalogModelDto(m.Id, m.Name, m.IdType, m.RequiresStorage, m.RequiresColor);
    }

    public async Task<CatalogAccessoryDto> CreateAccessoryAsync(Guid tenantId, string name, CancellationToken ct = default)
    {
        var a = new Domain.Entities.CatalogAccessory { TenantId = tenantId, Name = name };
        db.CatalogAccessories.Add(a);
        await db.SaveChangesAsync(ct);
        return new CatalogAccessoryDto(a.Id, a.Name, a.RequiresModel, a.RequiresColor);
    }

    public async Task<CatalogLocationDto> CreateLocationAsync(Guid tenantId, string name, CancellationToken ct = default)
    {
        var l = new Domain.Entities.CatalogLocation { TenantId = tenantId, Name = name };
        db.CatalogLocations.Add(l);
        await db.SaveChangesAsync(ct);
        return new CatalogLocationDto(l.Id, l.Name);
    }
}

// ─── TC BLUE SERVICE ───────────────────────────────────────
public class TcBlueService : ITcBlueService
{
    public async Task<decimal> GetCurrentRateAsync(CancellationToken ct = default)
    {
        try
        {
            using var client = new HttpClient();
            var json = await client.GetStringAsync("https://api.bluelytics.com.ar/v2/latest", ct);
            var doc = System.Text.Json.JsonDocument.Parse(json);
            return doc.RootElement.GetProperty("blue").GetProperty("value_sell").GetDecimal();
        }
        catch
        {
            return 1520m; // fallback si la API no responde
        }
    }
}

// ─── AUDIT SERVICE ─────────────────────────────────────────
public class AuditService(AppDbContext db) : IAuditService
{
    public async Task LogAsync(Guid tenantId, Guid userId, string userName, string action, string entityType, Guid? entityId, string? details, CancellationToken ct = default)
    {
        db.AuditLogs.Add(new Domain.Entities.AuditLog
        {
            TenantId = tenantId,
            UserId = userId,
            UserName = userName,
            Action = action,
            EntityType = entityType,
            EntityId = entityId,
            Details = details,
        });
        await db.SaveChangesAsync(ct);
    }

    public async Task<PagedResult<AuditLogDto>> GetPagedAsync(Guid tenantId, int page, int pageSize, CancellationToken ct = default)
    {
        var q = db.AuditLogs.Where(a => a.TenantId == tenantId).OrderByDescending(a => a.CreatedAt);
        var total = await q.CountAsync(ct);
        var items = await q.Skip((page - 1) * pageSize).Take(pageSize).ToListAsync(ct);
        return new PagedResult<AuditLogDto>(
            items.Select(a => new AuditLogDto(a.Id, a.UserName, a.Action, a.EntityType, a.EntityId, a.Details, a.CreatedAt)),
            total, page, pageSize);
    }
}

public class AgendaService(AppDbContext db) : IAgendaService
{
    public async Task<IEnumerable<CalendarEventDto>> GetByMonthAsync(Guid tenantId, int year, int month, CancellationToken ct = default)
    {
        var from = new DateTime(year, month, 1, 0, 0, 0, DateTimeKind.Utc);
        var to = from.AddMonths(1);
        return await db.CalendarEvents
          .Where(e => e.TenantId == tenantId && e.StartTime >= from && e.StartTime < to)
          .OrderBy(e => e.StartTime)
          .Select(e => new CalendarEventDto(e.Id, e.Title, e.Description, e.StartTime, e.EndTime, e.Type))
          .ToListAsync(ct);
    }

    public async Task<CalendarEventDto> CreateAsync(Guid tenantId, CreateCalendarEventDto dto, CancellationToken ct = default)
    {
        var ev = new Domain.Entities.CalendarEvent
        {
            TenantId = tenantId,
            Title = dto.Title,
            Description = dto.Description,
            StartTime = dto.StartTime,
            EndTime = dto.EndTime,
            Type = dto.Type
        };
        db.CalendarEvents.Add(ev);
        await db.SaveChangesAsync(ct);
        return new CalendarEventDto(ev.Id, ev.Title, ev.Description, ev.StartTime, ev.EndTime, ev.Type);
    }

    public async Task DeleteAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var ev = await db.CalendarEvents.FirstOrDefaultAsync(e => e.TenantId == tenantId && e.Id == id, ct)
          ?? throw new NotFoundException(nameof(Domain.Entities.CalendarEvent), id);
        db.CalendarEvents.Remove(ev);
        await db.SaveChangesAsync(ct);
    }
}

// ─── AUTH SERVICE ──────────────────────────────────────────
public class AuthService(AppDbContext db, IConfiguration config) : IAuthService
{
    public async Task<AuthUserDto?> ValidateAsync(string email, string password, CancellationToken ct = default)
    {
        var normalized = email.Trim().ToLowerInvariant();
        var user = await db.TenantUsers
            .FirstOrDefaultAsync(u => u.Email == normalized && u.IsActive, ct);

        if (user is null || !BCrypt.Net.BCrypt.Verify(password, user.PasswordHash))
            return null;

        return ToDto(user);
    }

    public async Task<AuthUserDto> RegisterAsync(RegisterRequestDto dto, CancellationToken ct = default)
    {
        var email = dto.OwnerEmail.Trim().ToLowerInvariant();

        if (await db.TenantUsers.AnyAsync(u => u.Email == email, ct))
            throw new ConflictException("Ya existe una cuenta con ese email.");

        var tenant = new Domain.Entities.Tenant
        {
            Name = dto.BusinessName.Trim(),
            City = string.Empty,
            Country = "AR",
            Plan = Domain.Enums.TenantPlan.STARTER,
        };
        db.Tenants.Add(tenant);

        var user = new Domain.Entities.TenantUser
        {
            TenantId = tenant.Id,
            UserId = Guid.NewGuid(),
            Email = email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.OwnerPassword),
            DisplayName = dto.OwnerDisplayName.Trim(),
            InvitedEmail = email,
            Role = Domain.Enums.UserRole.OWNER,
            IsActive = true,
        };
        db.TenantUsers.Add(user);
        db.Cajas.Add(Money.NewDefaultCaja(tenant.Id));

        await db.SaveChangesAsync(ct);
        return ToDto(user);
    }

    public async Task<AuthUserDto?> GetByIdAsync(Guid userId, CancellationToken ct = default)
    {
        var user = await db.TenantUsers.FirstOrDefaultAsync(u => u.Id == userId && u.IsActive, ct);
        return user is null ? null : ToDto(user);
    }

    public string GenerateToken(AuthUserDto user)
    {
        var secret = config["Jwt:Secret"] ?? throw new InvalidOperationException("Jwt:Secret not configured");
        var key = new SymmetricSecurityKey(Encoding.UTF8.GetBytes(secret));
        var creds = new SigningCredentials(key, SecurityAlgorithms.HmacSha256);
        var claims = new[]
        {
            new Claim("userId", user.UserId.ToString()),
            new Claim("tenantId", user.TenantId.ToString()),
            new Claim("email", user.Email),
            new Claim("role", user.Role),
            new Claim(ClaimTypes.Name, user.DisplayName),
        };
        var token = new JwtSecurityToken(
            issuer: config["Jwt:Issuer"],
            audience: config["Jwt:Audience"],
            claims: claims,
            expires: DateTime.UtcNow.AddDays(int.Parse(config["Jwt:ExpiryDays"] ?? "7")),
            signingCredentials: creds);
        return new JwtSecurityTokenHandler().WriteToken(token);
    }

    private static AuthUserDto ToDto(Domain.Entities.TenantUser u) =>
        new(u.Id, u.TenantId, u.Email, u.DisplayName, u.Role.ToString());
}

// ─── INVITATION SERVICE ────────────────────────────────────
public class InvitationService(AppDbContext db, IEmailService emailService, IConfiguration config, ILogger<InvitationService> logger) : IInvitationService
{
    public async Task<InvitationLinkDto> CreateAsync(Guid tenantId, Guid invitedByUserId, string email, string baseUrl, CancellationToken ct = default)
    {
        var normalized = email.Trim().ToLowerInvariant();

        // Email has a global unique index across tenants (active or not), so any
        // existing row — even an inactive one from another business — blocks this.
        if (await db.TenantUsers.AnyAsync(u => u.Email == normalized, ct))
            throw new ConflictException("Ese email ya está registrado y asociado a otro negocio en iP Gestión.");

        // Drop any previous pending invite for the same email in this tenant
        var stale = await db.TenantInvitations
            .Where(i => i.TenantId == tenantId && i.Email == normalized && i.Status == Domain.Enums.InvitationStatus.PENDING)
            .ToListAsync(ct);
        db.TenantInvitations.RemoveRange(stale);

        var inv = new Domain.Entities.TenantInvitation
        {
            TenantId = tenantId,
            Email = normalized,
            Token = Guid.NewGuid(),
            InvitedByUserId = invitedByUserId,
            Status = Domain.Enums.InvitationStatus.PENDING,
            ExpiresAt = DateTime.UtcNow.AddDays(7),
        };
        db.TenantInvitations.Add(inv);
        await db.SaveChangesAsync(ct);

        var acceptUrl = $"{baseUrl}/aceptar-invitacion?token={inv.Token}";

        // Best-effort notification email — never blocks or breaks invitation creation.
        try
        {
            var tenant = await db.Tenants.FindAsync([tenantId], ct);
            var emailBaseUrl = config["Frontend:BaseUrl"] ?? baseUrl;
            var invitationLink = $"{emailBaseUrl}/aceptar-invitacion?token={inv.Token}";
            await emailService.SendInvitationAsync(inv.Email, tenant?.Name ?? "iP Gestión", invitationLink, ct);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "No se pudo enviar el email de invitación a {Email}.", inv.Email);
        }

        return new InvitationLinkDto(inv.Id, inv.Email, inv.Token.ToString(), acceptUrl, inv.ExpiresAt);
    }

    public async Task<InvitationInfoDto?> ValidateTokenAsync(Guid token, CancellationToken ct = default)
    {
        var inv = await db.TenantInvitations
            .Include(i => i.Tenant)
            .FirstOrDefaultAsync(i => i.Token == token, ct);

        if (inv is null
            || inv.Status != Domain.Enums.InvitationStatus.PENDING
            || inv.ExpiresAt < DateTime.UtcNow)
            return null;

        return new InvitationInfoDto(inv.Email, inv.Tenant.Name);
    }

    public async Task<AuthUserDto> AcceptAsync(AcceptInvitationDto dto, CancellationToken ct = default)
    {
        if (!Guid.TryParse(dto.Token, out var token))
            throw new ConflictException("Token de invitación inválido.");

        var inv = await db.TenantInvitations.FirstOrDefaultAsync(i => i.Token == token, ct)
            ?? throw new ConflictException("La invitación no existe.");

        if (inv.Status != Domain.Enums.InvitationStatus.PENDING)
            throw new ConflictException("Esta invitación ya fue utilizada.");
        if (inv.ExpiresAt < DateTime.UtcNow)
        {
            inv.Status = Domain.Enums.InvitationStatus.EXPIRED;
            await db.SaveChangesAsync(ct);
            throw new ConflictException("La invitación expiró.");
        }

        // Email has a global unique index across tenants (active or not), so any
        // existing row — even an inactive one from another business — blocks this.
        if (await db.TenantUsers.AnyAsync(u => u.Email == inv.Email, ct))
            throw new ConflictException("Ese email ya está registrado y asociado a otro negocio en iP Gestión.");

        var user = new Domain.Entities.TenantUser
        {
            TenantId = inv.TenantId,
            UserId = Guid.NewGuid(),
            Email = inv.Email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(dto.Password),
            DisplayName = dto.DisplayName.Trim(),
            InvitedEmail = inv.Email,
            Role = Domain.Enums.UserRole.EMPLOYEE,
            IsActive = true,
        };
        db.TenantUsers.Add(user);
        inv.Status = Domain.Enums.InvitationStatus.ACCEPTED;
        await db.SaveChangesAsync(ct);

        return new AuthUserDto(user.Id, user.TenantId, user.Email, user.DisplayName, user.Role.ToString());
    }

    public async Task<IEnumerable<PendingInvitationDto>> GetPendingAsync(Guid tenantId, CancellationToken ct = default)
        => await db.TenantInvitations
            .Where(i => i.TenantId == tenantId && i.Status == Domain.Enums.InvitationStatus.PENDING && i.ExpiresAt >= DateTime.UtcNow)
            .OrderByDescending(i => i.CreatedAt)
            .Select(i => new PendingInvitationDto(i.Id, i.Email, i.Token.ToString(), i.CreatedAt, i.ExpiresAt))
            .ToListAsync(ct);

    public async Task CancelAsync(Guid tenantId, Guid id, CancellationToken ct = default)
    {
        var inv = await db.TenantInvitations.FirstOrDefaultAsync(i => i.TenantId == tenantId && i.Id == id, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.TenantInvitation), id);
        db.TenantInvitations.Remove(inv);
        await db.SaveChangesAsync(ct);
    }
}

// ─── USER (TEAM) SERVICE ───────────────────────────────────
public class UserService(AppDbContext db) : IUserService
{
    public async Task<IEnumerable<TenantUserDto>> GetUsersAsync(Guid tenantId, CancellationToken ct = default)
        => await db.TenantUsers
            .Where(u => u.TenantId == tenantId && u.IsActive)
            .OrderBy(u => u.Role == Domain.Enums.UserRole.OWNER ? 0 : 1)
            .ThenBy(u => u.DisplayName)
            .Select(u => new TenantUserDto(u.Id, u.Email, u.DisplayName, u.Role.ToString(), u.IsActive, u.CreatedAt))
            .ToListAsync(ct);

    public async Task DeactivateAsync(Guid tenantId, Guid userId, Guid currentUserId, CancellationToken ct = default)
    {
        if (userId == currentUserId)
            throw new ConflictException("No podés desactivarte a vos mismo.");

        var user = await db.TenantUsers.FirstOrDefaultAsync(u => u.TenantId == tenantId && u.Id == userId, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.TenantUser), userId);

        if (user.Role == Domain.Enums.UserRole.OWNER)
            throw new ConflictException("No se puede desactivar al dueño de la cuenta.");

        user.IsActive = false;
        await db.SaveChangesAsync(ct);
    }

    public async Task UpdateRoleAsync(Guid tenantId, Guid userId, Guid currentUserId, string currentUserRole, string newRole, CancellationToken ct = default)
    {
        if (currentUserRole != nameof(Domain.Enums.UserRole.OWNER) && currentUserRole != nameof(Domain.Enums.UserRole.ADMIN))
            throw new ConflictException("No tenés permisos para cambiar roles.");

        if (!Enum.TryParse<Domain.Enums.UserRole>(newRole, out var parsedRole) || parsedRole == Domain.Enums.UserRole.OWNER)
            throw new ConflictException("Rol inválido.");

        if (userId == currentUserId)
            throw new ConflictException("No podés cambiar tu propio rol.");

        var user = await db.TenantUsers.FirstOrDefaultAsync(u => u.TenantId == tenantId && u.Id == userId, ct)
            ?? throw new NotFoundException(nameof(Domain.Entities.TenantUser), userId);

        if (user.Role == Domain.Enums.UserRole.OWNER)
            throw new ConflictException("No se puede cambiar el rol del dueño de la cuenta.");

        user.Role = parsedRole;
        await db.SaveChangesAsync(ct);
    }
}
