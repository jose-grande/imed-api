namespace IMed.Api.Application.Abstractions;

/// <summary>
/// Sede que el cliente declara para este request (ADR-008).
///
/// <para>Existe para que el selector de sede activa signifique algo: sin esto el backend siempre
/// inferiría la sede, y cambiarla en pantalla no cambiaría nada de lo que el usuario opera.</para>
///
/// <para>Es una <b>declaración, no una autorización</b>: <c>ResolveActiveLocationHandler</c>
/// verifica que el usuario tenga acceso a la sede pedida antes de usarla. Un header no puede
/// habilitar a nadie a operar donde no le corresponde.</para>
/// </summary>
public interface IRequestLocationContext
{
    /// <summary>Sede declarada en el request, o null si el cliente no indicó ninguna.</summary>
    Guid? RequestedLocationId { get; }

    /// <summary>Usuario que hace el request (claim <c>sub</c>), o null fuera de un request.</summary>
    Guid? UserId => null;

    /// <summary>
    /// Quien hace el request es administrador de la organización (<c>org_admin</c>). Regla del
    /// producto: el administrador puede todo en todas las sedes, esté asignado o no en Mi equipo.
    /// </summary>
    bool IsOrganizationAdmin => false;
}
