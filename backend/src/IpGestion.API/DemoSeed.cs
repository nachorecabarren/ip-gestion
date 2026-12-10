using System.Reflection;
using IpGestion.Application.Common.DTOs;
using IpGestion.Application.Interfaces;
using IpGestion.Domain.Entities;
using IpGestion.Domain.Enums;
using IpGestion.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace IpGestion.API;

/// <summary>
/// Tienda de demostración para prospectos: "Tienda Demo" con el usuario demo@ipgestion.ar.
/// Se puede volver a correr cuando se quiera: borra todo lo de la tienda demo (y solo eso)
/// y la recrea desde cero, en una sola transacción.
///
/// Uso en producción:  fly ssh console -a ipgestion-api -C "dotnet /app/IpGestion.API.dll seed-demo"
/// Uso local:          dotnet run --project src/IpGestion.API -- seed-demo
///
/// Ventas, canje, service y movimientos de caja pasan por los mismos servicios que usa la
/// app, así stock, caja y cuentas corrientes quedan coherentes entre sí. No envía emails
/// (desde la tienda demo nunca se envían: ver DemoTenant).
/// El usuario es OWNER para mostrar todo; invitar, desactivar usuarios y cambiar roles
/// están bloqueados para esta tienda (ver TenantBaseController.IsDemoTenant).
/// </summary>
public static class DemoSeed
{
    public static readonly Guid TenantId = Domain.DemoTenant.Id;
    public const string Email = "demo@ipgestion.ar";
    private const string Password = "Test123!";

    public static async Task RunAsync(IServiceProvider sp, ILogger logger, CancellationToken ct = default)
    {
        var db = sp.GetRequiredService<AppDbContext>();

        // El email es único en toda la base (el login es solo por email): si ya lo usa otra
        // tienda, no se toca nada.
        if (await db.TenantUsers.AnyAsync(u => u.Email == Email && u.TenantId != TenantId, ct))
            throw new InvalidOperationException($"{Email} ya pertenece a otra tienda; no se creó la demo.");

        var strategy = db.Database.CreateExecutionStrategy();
        await strategy.ExecuteAsync(async () =>
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            var removed = await WipeAsync(db, ct);
            logger.LogInformation("Demo: {Count} registros anteriores borrados.", removed);
            await CreateAsync(sp, db, ct);
            await tx.CommitAsync(ct);
        });

        logger.LogInformation("Demo lista: tienda {TenantId}, usuario {Email}.", TenantId, Email);
    }

    // ─── BORRADO ─────────────────────────────────────────────
    // Todas las tablas con TenantId se recorren por reflexión, así una tabla nueva no queda
    // con datos huérfanos de la demo. EF ordena los DELETE según las claves foráneas.
    private static async Task<int> WipeAsync(AppDbContext db, CancellationToken ct)
    {
        var load = typeof(DemoSeed).GetMethod(nameof(LoadTenantRowsAsync), BindingFlags.NonPublic | BindingFlags.Static)!;
        var rows = new List<object>();
        foreach (var type in db.Model.GetEntityTypes().Select(t => t.ClrType).Where(t => typeof(TenantEntity).IsAssignableFrom(t)))
            rows.AddRange(await (Task<List<object>>)load.MakeGenericMethod(type).Invoke(null, [db, ct])!);

        var entityIds = rows.OfType<Entity>().Select(e => e.Id).ToList();
        rows.AddRange(await db.EntityBalances.Where(b => entityIds.Contains(b.EntityId)).ToListAsync(ct));
        var tenant = await db.Tenants.FirstOrDefaultAsync(t => t.Id == TenantId, ct);
        if (tenant != null) rows.Add(tenant);

        db.RemoveRange(rows);
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return rows.Count;
    }

    private static async Task<List<object>> LoadTenantRowsAsync<T>(AppDbContext db, CancellationToken ct) where T : TenantEntity =>
        (await db.Set<T>().Where(e => e.TenantId == TenantId).ToListAsync(ct)).Cast<object>().ToList();

    // ─── CREACIÓN ────────────────────────────────────────────
    private static async Task CreateAsync(IServiceProvider sp, AppDbContext db, CancellationToken ct)
    {
        var t = TenantId;
        var now = DateTime.UtcNow;

        db.Tenants.Add(new Tenant
        {
            Id = t, Name = "Tienda Demo", City = "Buenos Aires", Country = "AR",
            Plan = TenantPlan.PRO, WholesalePriceEnabled = true, UsedWarrantyDays = 30,
        });

        var demoUser = new TenantUser
        {
            TenantId = t,
            UserId = Guid.NewGuid(),
            Email = Email,
            InvitedEmail = Email,
            PasswordHash = BCrypt.Net.BCrypt.HashPassword(Password),
            DisplayName = "Dueño Demo",
            Role = UserRole.OWNER,
            IsActive = true,
        };
        db.TenantUsers.Add(demoUser);

        var caja = new Caja { TenantId = t, Name = "Caja Principal", IsDefault = true, IsActive = true };
        db.Cajas.Add(caja);
        var catAlquiler = new MovementCategory { TenantId = t, Name = "Alquiler" };
        var catPublicidad = new MovementCategory { TenantId = t, Name = "Publicidad" };
        var catOperativo = new MovementCategory { TenantId = t, Name = "Gasto Operativo" };
        db.MovementCategories.AddRange(catAlquiler, catPublicidad, catOperativo);

        // Catálogo
        CatalogModel Model(string name) => new() { TenantId = t, Name = name, IdType = "IMEI", RequiresStorage = true, RequiresColor = true };
        var m16PM = Model("iPhone 16 Pro Max");
        var m16P = Model("iPhone 16 Pro");
        var m16 = Model("iPhone 16");
        var m15PM = Model("iPhone 15 Pro Max");
        var m15P = Model("iPhone 15 Pro");
        var m15 = Model("iPhone 15");
        var m14PM = Model("iPhone 14 Pro Max");
        var m14P = Model("iPhone 14 Pro");
        var m13 = Model("iPhone 13");
        db.CatalogModels.AddRange(m16PM, m16P, m16, m15PM, m15P, m15, m14PM, m14P, m13);

        var accFunda = new CatalogAccessory { TenantId = t, Name = "Funda MagSafe", RequiresModel = true, RequiresColor = true };
        var accVidrio = new CatalogAccessory { TenantId = t, Name = "Vidrio Templado", RequiresModel = true };
        var accCargador = new CatalogAccessory { TenantId = t, Name = "Cargador 20W USB-C" };
        db.CatalogAccessories.AddRange(accFunda, accVidrio, accCargador);

        var locVitrina = new CatalogLocation { TenantId = t, Name = "Vitrina" };
        var locDeposito = new CatalogLocation { TenantId = t, Name = "Depósito" };
        db.CatalogLocations.AddRange(locVitrina, locDeposito);

        db.StockBulks.AddRange(
            new StockBulk { TenantId = t, AccessoryId = accFunda.Id, Color = "Negro", Quantity = 15, LowStockThreshold = 4, CostUsd = 9, SuggestedPriceUsd = 22, LocationId = locVitrina.Id },
            new StockBulk { TenantId = t, AccessoryId = accVidrio.Id, Quantity = 40, LowStockThreshold = 10, CostUsd = 2, SuggestedPriceUsd = 8, LocationId = locDeposito.Id },
            new StockBulk { TenantId = t, AccessoryId = accCargador.Id, Quantity = 3, LowStockThreshold = 5, CostUsd = 12, SuggestedPriceUsd = 28, LocationId = locDeposito.Id });

        // Clientes, proveedor y técnico
        Entity Ent(EntityType type, string name, string? phone, string? city = null, string? ig = null) =>
            new() { TenantId = t, Type = type, Name = name, Phone = phone, AddressCity = city, Instagram = ig, IsActive = true };
        var cliMartin = Ent(EntityType.CLIENT, "Martín González", "+54 9 11 4523-7890", "CABA", "@martin.gz");
        var cliLaura = Ent(EntityType.CLIENT, "Laura Fernández", "+54 9 11 6712-4321", "Vicente López", "@laufernandez");
        var cliDiego = Ent(EntityType.CLIENT, "Diego Pereyra", "+54 9 351 445-2233", "Córdoba");
        var provMiami = Ent(EntityType.PROVIDER, "Mayorista Miami (demo)", "+1 305 555-0100", "Miami");
        var tecnico = Ent(EntityType.TECHNICIAN, "Carlos Méndez", "+54 9 11 5234-9900", "CABA");
        db.Entities.AddRange(cliMartin, cliLaura, cliDiego, provMiami, tecnico);
        db.EntityBalances.AddRange(
            new[] { cliMartin, cliLaura, cliDiego, provMiami, tecnico }.Select(e => new EntityBalance { EntityId = e.Id, BalanceUsd = 0 }));

        // Stock: 12 equipos (sellados y usados). Dos se venden abajo y entra uno por canje:
        // quedan 11 disponibles.
        var n = 0;
        StockItem Phone(CatalogModel m, string color, int gb, bool sealed_, decimal cost, decimal price, int battery = 100, string? grade = null, CatalogLocation? loc = null)
        {
            n++;
            return new StockItem
            {
                TenantId = t, ModelId = m.Id, InternalCode = $"DEMO-{n:000}", ImeiSerial = DemoImei(n),
                Color = color, StorageGb = gb,
                Condition = sealed_ ? StockCondition.NEW : StockCondition.USED, ConditionGrade = grade,
                BatteryPct = battery, CostUsd = cost, SuggestedPriceUsd = price,
                WholesalePriceUsd = Math.Round(price * 0.95m), Status = StockStatus.AVAILABLE,
                LocationId = (loc ?? locVitrina).Id,
                CreatedAt = now.AddDays(-20 + n),
            };
        }
        var sold1 = Phone(m16PM, "Titanio Negro", 256, true, 1050, 1290);
        var sold2 = Phone(m16P, "Titanio Natural", 256, true, 920, 1150);
        db.StockItems.AddRange(
            sold1, sold2,
            Phone(m16PM, "Titanio Desierto", 512, true, 1190, 1450),
            Phone(m16P, "Titanio Blanco", 128, true, 830, 1040),
            Phone(m16, "Ultramarino", 128, true, 690, 870),
            Phone(m16, "Negro", 256, true, 780, 960, loc: locDeposito),
            Phone(m15, "Rosa", 128, true, 560, 720, loc: locDeposito),
            Phone(m15PM, "Titanio Azul", 256, false, 640, 820, 91, "A+"),
            Phone(m15P, "Titanio Natural", 128, false, 540, 690, 88, "A"),
            Phone(m14PM, "Morado Oscuro", 256, false, 470, 610, 86, "A"),
            Phone(m14P, "Negro Espacial", 128, false, 400, 530, 83, "B", locDeposito),
            Phone(m13, "Medianoche", 128, false, 280, 390, 85, "A"));

        await db.SaveChangesAsync(ct);

        // Tipo de cambio para los pagos en pesos (si el servicio externo falla, uno fijo).
        decimal rate;
        try { rate = await sp.GetRequiredService<ITcBlueService>().GetCurrentRateAsync(ct); }
        catch { rate = 0; }
        if (rate <= 1) rate = 1450;
        rate = Math.Round(rate);

        // Venta 1: iPhone 16 Pro Max sellado, contado en dólares.
        var sales = sp.GetRequiredService<ISaleService>();
        var venta1 = await sales.CreateAsync(t, new CreateSaleDto(
            SaleDate: now.AddDays(-6), EntityId: cliMartin.Id, RetailClientName: null, RetailClientPhone: null, RetailClientInstagram: null,
            SaleCategory: SaleCategory.RETAIL, Origin: SaleOrigin.DIRECT, TotalUsd: 1290, WarrantyDays: 365,
            Notes: "Venta de ejemplo: contado en dólares.",
            Items: [new CreateSaleItemDto(ItemKind.EQUIPMENT, sold1.Id, null, 1, 1290)],
            Payments: [new PaymentDto(PaymentMethod.USD_CASH, Currency.USD, 1290, 1)],
            SoldByUserIds: [demoUser.Id], TradeIn: null), ct);

        // Venta 2: iPhone 16 Pro sellado con canje de un iPhone 13 usado. Paga la diferencia
        // parte en dólares y parte por transferencia en pesos.
        const decimal canjeUsd = 330, usdCash = 520;
        var arsUsd = 1150 - canjeUsd - usdCash;
        var venta2 = await sales.CreateAsync(t, new CreateSaleDto(
            SaleDate: now.AddDays(-2), EntityId: cliLaura.Id, RetailClientName: null, RetailClientPhone: null, RetailClientInstagram: null,
            SaleCategory: SaleCategory.RETAIL, Origin: SaleOrigin.DIRECT, TotalUsd: 1150 - canjeUsd, WarrantyDays: 365,
            Notes: "Venta de ejemplo con canje: entregó su iPhone 13.",
            Items: [new CreateSaleItemDto(ItemKind.EQUIPMENT, sold2.Id, null, 1, 1150)],
            Payments:
            [
                new PaymentDto(PaymentMethod.USD_CASH, Currency.USD, usdCash, 1),
                new PaymentDto(PaymentMethod.ARS_TR, Currency.ARS, arsUsd * rate, rate),
            ],
            SoldByUserIds: [demoUser.Id],
            TradeIn: new TradeInDto(m13.Id, DemoImei(99), "Azul", 128, 84, StockCondition.USED, canjeUsd, 430)), ct);

        // Orden de servicio técnico: cambio de batería, con seña, en reparación.
        var service = sp.GetRequiredService<IServiceTechService>();
        var job = await service.CreateClientJobAsync(t, new CreateServiceClientJobDto(
            RetailClientName: "Sofía Romero", RetailClientPhone: "+54 9 11 3344-5566", RetailClientEmail: null,
            DeviceModel: "iPhone 14 Pro", ImeiSerial: DemoImei(98),
            IssueDescription: "Batería al 71%, se apaga con frío. Cambio de batería original.",
            TechnicianId: tecnico.Id, PriceToClientUsd: 95, TechnicianCostUsd: 55,
            DepositMethod: PaymentMethod.USD_CASH, DepositAmount: 30,
            LimitDate: DateOnly.FromDateTime(now.AddDays(3))), ct);
        await service.UpdateJobStatusAsync(t, job.Id, new UpdateServiceJobStatusDto(ServiceJobStatus.IN_REPAIR), ct);

        // Movimientos manuales de caja.
        var cajaSvc = sp.GetRequiredService<ICajaService>();
        await cajaSvc.RegisterMovementAsync(t, new CreateCashMovementDto(caja.Id, CashMovementType.INCOME, PaymentMethod.USD_CASH, Currency.USD, 3000, 1, null, "Fondo inicial de caja"), ct);
        await cajaSvc.RegisterMovementAsync(t, new CreateCashMovementDto(caja.Id, CashMovementType.EXPENSE, PaymentMethod.ARS_TR, Currency.ARS, 650000, rate, catAlquiler.Id, "Alquiler del local"), ct);
        await cajaSvc.RegisterMovementAsync(t, new CreateCashMovementDto(caja.Id, CashMovementType.EXPENSE, PaymentMethod.MERCADOPAGO, Currency.ARS, 85000, rate, catPublicidad.Id, "Publicidad en Instagram"), ct);
        await cajaSvc.RegisterMovementAsync(t, new CreateCashMovementDto(caja.Id, CashMovementType.EXPENSE, PaymentMethod.ARS_CASH, Currency.ARS, 18000, rate, catOperativo.Id, "Librería y limpieza"), ct);

        // Los servicios fechan los movimientos "ahora": se reparten en los últimos días para
        // que la caja se vea como una tienda con uso real.
        var movements = await db.CashMovements.Where(m => m.TenantId == t).ToListAsync(ct);
        foreach (var mov in movements)
        {
            mov.CreatedAt = mov.ReferenceId == venta1.Id ? now.AddDays(-6)
                : mov.ReferenceId == venta2.Id ? now.AddDays(-2)
                : mov.Detail switch
                {
                    "Fondo inicial de caja" => now.AddDays(-15),
                    "Alquiler del local" => now.AddDays(-9),
                    "Publicidad en Instagram" => now.AddDays(-4),
                    "Librería y limpieza" => now.AddDays(-1),
                    _ => mov.CreatedAt,
                };
        }
        await db.SaveChangesAsync(ct);
    }

    // IMEI de 15 dígitos con dígito verificador (Luhn) válido. El prefijo 35-000000 no
    // corresponde a ningún fabricante real, así que no choca con equipos de verdad.
    private static string DemoImei(int seq)
    {
        var body = $"35000000{seq:000000}"; // 14 dígitos
        var sum = 0;
        for (var i = 0; i < body.Length; i++)
        {
            var d = body[i] - '0';
            if (i % 2 == 1) { d *= 2; if (d > 9) d -= 9; }
            sum += d;
        }
        return body + ((10 - sum % 10) % 10);
    }
}
