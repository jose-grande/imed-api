using IMed.Api.Application.Authorization;
using System.Security.Claims;
using IMed.Api.Application.Billing;
using IMed.Api.Domain.Authorization;
using IMed.Api.WebApi.Http;

namespace IMed.Api.WebApi.Endpoints;

/// <summary>
/// Reportes de cierre fiscal (FAC-8). Bajo <c>/api/billing/reports</c>.
///
/// <para>No son analítica —eso es U4— sino <b>obligación</b>: el contador no puede declarar sin el
/// reporte de ISV, y una auditoría pregunta por los huecos de correlativo. Por eso salen con la
/// ola y no después.</para>
///
/// <para>Leer los reportes exige <c>billing.read</c>; el de excepciones exige supervisar, porque
/// nombra a quién autorizó qué.</para>
/// </summary>
public static class BillingReportEndpoints
{
    public static IEndpointRouteBuilder MapBillingReportEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/billing/reports")
            .WithTags("Billing · Reportes")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingRead));

        group.MapGet("/cash-cut", CashCutAsync)
            .WithName("GetDailyCashCut")
            .WithSummary("Corte de caja del día, por caja y por cajero.");

        group.MapGet("/cash", CashReportAsync)
            .WithName("GetCashReport")
            .WithSummary("Cajas por sede y cajero en un rango de días, con totales por método. Incluye lo cobrado de turnos abiertos: solo para quien supervisa.")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingSupervise));

        group.MapGet("/tax", TaxAsync)
            .WithName("GetTaxReport")
            .WithSummary("ISV por tratamiento tributario, para declarar.");

        group.MapGet("/ledger/{authorizationId:guid}", LedgerAsync)
            .WithName("GetDocumentLedger")
            .WithSummary("Libro de documentos de una autorización, con los huecos identificados.");

        group.MapGet("/exceptions", ExceptionsAsync)
            .WithName("GetExceptionReport")
            .WithSummary("Cargos manuales, descuentos autorizados, servicios liberados y descuadres.")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.BillingSupervise));

        return app;
    }

    private static async Task<IResult> CashCutAsync(
        DateOnly? day, Guid? cashPointId, Guid? legalEntityId, ClaimsPrincipal principal,
        GetDailyCashCutHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrganizationId(principal);
        if (orgId is null)
        {
            return Forbidden();
        }
        try
        {
            return Results.Ok(await handler.HandleAsync(orgId.Value, day, cashPointId, legalEntityId, ct));
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Falta la razón social", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> CashReportAsync(
        DateOnly? from, DateOnly? to, Guid? locationId, Guid? cashierId, ClaimsPrincipal principal,
        GetCashReportHandler handler, LocationScopeResolver scopes, CancellationToken ct)
    {
        var orgId = ParseOrganizationId(principal);
        if (orgId is null)
        {
            return Forbidden();
        }
        try
        {
            // Quien supervisa solo sus sedes ve solo esas sedes en el reporte.
            var alcance = await ScopeRun.ForAsync(principal, scopes, orgId.Value, PermissionCatalog.BillingSupervise, ct);
            return Results.Ok(await handler.HandleAsync(orgId.Value, from, to, locationId, cashierId, alcance, ct));
        }
        catch (OutOfLocationScopeException ex)
        {
            return ScopeRun.OutOfScope(ex);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Rango inválido", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> TaxAsync(
        DateOnly? since, DateOnly? until, Guid? legalEntityId, ClaimsPrincipal principal,
        GetTaxReportHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrganizationId(principal);
        if (orgId is null)
        {
            return Forbidden();
        }
        // Un reporte de ISV por razón social (FAC-9): cada RTN declara por separado.
        try
        {
            return Results.Ok(await handler.HandleAsync(orgId.Value, since, until, legalEntityId, ct));
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Falta la razón social", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> LedgerAsync(
        Guid authorizationId, ClaimsPrincipal principal,
        GetDocumentLedgerHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrganizationId(principal);
        if (orgId is null)
        {
            return Forbidden();
        }
        var libro = await handler.HandleAsync(orgId.Value, authorizationId, ct);
        return libro is null ? Results.NotFound() : Results.Ok(libro);
    }

    private static async Task<IResult> ExceptionsAsync(
        DateOnly? since, DateOnly? until, ClaimsPrincipal principal,
        GetExceptionReportHandler handler, LocationScopeResolver scopes, CancellationToken ct)
    {
        var orgId = ParseOrganizationId(principal);
        if (orgId is null)
        {
            return Forbidden();
        }
        // Mezcla datos que no tienen sede (servicios liberados, citas pagadas y canceladas): por
        // ahora es de quien supervisa toda la organización.
        return await ScopeRun.Guard(async () =>
        {
            (await ScopeRun.ForAsync(principal, scopes, orgId.Value, PermissionCatalog.BillingSupervise, ct))
                .EnsureOrganization("ver el reporte de excepciones");
            return Results.Ok(await handler.HandleAsync(orgId.Value, since, until, ct));
        });
    }

    private static IResult Forbidden() =>
        Results.Problem(
            title: "Sin organización",
            detail: "El token no trae organization_id.",
            statusCode: StatusCodes.Status403Forbidden);

    private static Guid? ParseOrganizationId(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue("organization_id"), out var id) ? id : null;
}
