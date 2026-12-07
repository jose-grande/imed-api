using System.Security.Claims;
using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Authorization;
using IMed.Api.Domain.Authorization;

namespace IMed.Api.WebApi.Http;

/// <summary>
/// Alcance por sede en los endpoints: calcula dónde puede ejercer un permiso quien llama y traduce
/// la violación a 403 con el mensaje que el usuario ve.
/// </summary>
internal static class ScopeRun
{
    public static Task<LocationScope> ForAsync(
        ClaimsPrincipal principal, LocationScopeResolver scopes, Guid orgId, string permission, CancellationToken ct)
    {
        var raw = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        Guid? user = Guid.TryParse(raw, out var sub) ? sub : null;
        return scopes.ResolveAsync(orgId, principal.FindAll("roles").Select(c => c.Value), user, permission, ct);
    }

    public static IResult OutOfScope(OutOfLocationScopeException ex) =>
        Results.Problem(title: "Fuera de sus sedes", detail: ex.Message, statusCode: StatusCodes.Status403Forbidden);

    /// <summary>
    /// Exige que el permiso de la política alcance a toda la organización. Para lo que no tiene
    /// sede —la configuración general, el catálogo— y por eso no puede tocar quien tiene el permiso
    /// limitado a sus sedes. El permiso en sí lo sigue exigiendo <c>RequireAuthorization</c>.
    /// </summary>
    /// <param name="what">Lo que se intenta, para el mensaje: "cambiar los ajustes de cobro".</param>
    public static RouteHandlerBuilder RequireOrganizationScope(
        this RouteHandlerBuilder builder, string permission, string what) =>
        builder.AddEndpointFilter(async (context, next) =>
        {
            var http = context.HttpContext;
            var roles = http.User.FindAll("roles").Select(c => c.Value).ToList();
            if (Guid.TryParse(http.User.FindFirstValue("organization_id"), out var org) && roles.Count > 0)
            {
                var resolver = http.RequestServices.GetRequiredService<IPermissionResolver>();
                var alcance = (await resolver.ResolveAsync(org, roles, http.RequestAborted)).ScopeOf(permission);
                // Sin el permiso decide la política; acá solo se frena el alcance de sede.
                if (alcance is { } a && a < PermissionScope.Organization)
                {
                    return OutOfScope(new OutOfLocationScopeException(
                        $"No puede {what}: vale para todas las sedes y lo hace un administrador. Usted tiene este permiso solo en sus sedes."));
                }
            }
            return await next(context);
        });

    /// <summary>Corre la acción y convierte <see cref="OutOfLocationScopeException"/> en 403.</summary>
    public static async Task<IResult> Guard(Func<Task<IResult>> action)
    {
        try
        {
            return await action();
        }
        catch (OutOfLocationScopeException ex)
        {
            return OutOfScope(ex);
        }
    }
}
