using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Billing;
using IMed.Api.Domain.Authorization;

namespace IMed.Api.Application.Authorization;

/// <summary>
/// Dónde puede ejercer un permiso el usuario: en toda la organización (<see cref="Locations"/>
/// nulo) o solo en estas sedes.
///
/// <para>El permiso contesta "qué"; esto contesta "dónde". Lo calcula
/// <see cref="LocationScopeResolver"/> a partir del alcance que la matriz le da al permiso y de
/// las sedes asignadas al usuario en Mi equipo.</para>
/// </summary>
public sealed record LocationScope(IReadOnlySet<Guid>? Locations)
{
    /// <summary>Toda la organización: el administrador, o un rol sin límite de sede.</summary>
    public static LocationScope Organization { get; } = new((IReadOnlySet<Guid>?)null);

    /// <summary>Ninguna sede: el usuario no tiene el permiso.</summary>
    public static LocationScope None { get; } = new(new HashSet<Guid>());

    public bool IsOrganization => Locations is null;

    /// <summary>
    /// Si puede actuar sobre algo de esa sede. <c>null</c> = algo de toda la organización (una
    /// lista general, por ejemplo): solo lo toca quien tiene alcance de organización.
    /// </summary>
    public bool Allows(Guid? locationId) =>
        Locations is null || (locationId is { } id && Locations.Contains(id));

    /// <summary>Lanza <see cref="OutOfLocationScopeException"/> si la sede queda fuera.</summary>
    /// <param name="what">Lo que se intenta, para el mensaje: "anular esta factura".</param>
    public void EnsureAllows(Guid? locationId, string what)
    {
        if (Allows(locationId))
        {
            return;
        }
        throw new OutOfLocationScopeException(locationId is null
            ? $"No puede {what}: vale para todas las sedes y lo hace un administrador."
            : $"No puede {what}: es de una sede que no tiene asignada. Solo puede hacerlo en sus sedes.");
    }

    /// <summary>
    /// Lanza si el alcance no es de toda la organización. Para lo que no tiene sede: la
    /// configuración general, el catálogo, un reporte que mezcla todas las sedes.
    /// </summary>
    public void EnsureOrganization(string what)
    {
        if (!IsOrganization)
        {
            throw new OutOfLocationScopeException(
                $"No puede {what}: vale para todas las sedes y lo hace un administrador. Usted tiene este permiso solo en sus sedes.");
        }
    }
}

/// <summary>
/// La acción cae fuera de las sedes del usuario. Los endpoints la traducen a 403 con el mensaje,
/// que está escrito para quien lo lee en pantalla.
/// </summary>
public sealed class OutOfLocationScopeException(string message) : Exception(message);

/// <summary>Calcula el <see cref="LocationScope"/> de un permiso para el usuario que llama.</summary>
public sealed class LocationScopeResolver(
    IPermissionResolver permissions,
    ILocationRepository locations,
    ILocationProvisioning provisioning)
{
    public async Task<LocationScope> ResolveAsync(
        Guid organizationId, IEnumerable<string> roles, Guid? userId, string permission, CancellationToken ct = default)
    {
        var efectivos = await permissions.ResolveAsync(organizationId, roles, ct);
        var alcance = efectivos.ScopeOf(permission);
        if (alcance is null)
        {
            return LocationScope.None;
        }
        if (alcance >= PermissionScope.Organization)
        {
            return LocationScope.Organization;
        }
        if (userId is not { } usuario)
        {
            return LocationScope.None;
        }
        return new LocationScope(await ListCashPointsHandler.AssignedLocationsAsync(
            locations, provisioning, organizationId, usuario, ct));
    }
}
