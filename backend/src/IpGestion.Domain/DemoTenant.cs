namespace IpGestion.Domain;

/// <summary>
/// La tienda demo para prospectos (ver DemoSeed en la API). Su contraseña es pública,
/// así que desde ella no se envían emails ni se gestiona el equipo.
/// </summary>
public static class DemoTenant
{
    public static readonly Guid Id = Guid.Parse("00000000-0000-0000-0000-00000000de00");

    public static bool Is(Guid tenantId) => tenantId == Id;
}
