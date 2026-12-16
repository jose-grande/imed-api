using System.Security.Claims;
using IMed.Api.Domain.Authorization;
using IMed.Api.WebApi.Http;
using IMed.Api.Application.LabResults;

namespace IMed.Api.WebApi.Endpoints;

/// <summary>
/// Captura de resultados de laboratorio (Épica LIS-4, F2).
///
/// <para><b>Quién.</b> Capturar y corregir lo no liberado: el técnico (<c>lab.operate</c>) o el
/// bioanalista (<c>lab.validate</c>). Liberar y devolver: solo quien valida. Antes la captura
/// pedía <c>lab.validate</c> y el técnico no podía cargar ni corregir, aunque el catálogo de
/// permisos describe <c>lab.operate</c> como "capturar resultados" (observación de staging).</para>
/// </summary>
public static class LabResultsEndpoints
{
    /// <summary>Capturar, corregir y enmendar lo no liberado.</summary>
    private static readonly string CapturePolicy =
        PermissionPolicy.ForAny(PermissionCatalog.LabOperate, PermissionCatalog.LabValidate);

    public static IEndpointRouteBuilder MapLabResultsEndpoints(this IEndpointRouteBuilder app)
    {
        app.MapPost("/api/lab/results", EnterAsync)
            .WithTags("LabResults")
            .WithName("EnterLabResults")
            .WithSummary("Captura resultados → Observations (con flags) + DiagnosticReport (preliminary).")
            .RequireAuthorization(CapturePolicy);

        app.MapPut("/api/lab/results/{reportId}", AmendAsync)
            .WithTags("LabResults")
            .WithName("AmendLabResults")
            .WithSummary("Reabre la captura de un informe no liberado: cambia los valores que difieren y agrega los que faltaban, con un motivo.")
            .RequireAuthorization(CapturePolicy);

        app.MapGet("/api/lab/results/entry-sheet/{serviceRequestId}", EntrySheetAsync)
            .WithTags("LabResults")
            .WithName("GetResultEntrySheet")
            .WithSummary("Contexto de captura de una orden: paciente, analitos del panel expandidos, unidad, rango del paciente y valor previo (LIS-4b).")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabRead));

        app.MapPost("/api/lab/results/observations/{observationId}/correct", CorrectAsync)
            .WithTags("LabResults")
            .WithName("CorrectLabResult")
            .WithSummary("Corrige un resultado aún no liberado, con motivo. Recalcula el flag y versiona el recurso (LIS-4b).")
            .RequireAuthorization(CapturePolicy);

        app.MapGet("/api/lab/results/by-patient/{patientId}", ByPatientAsync)
            .WithTags("LabResults")
            .WithName("GetLabResultsByPatient")
            .WithSummary("Lista los informes (DiagnosticReport) de un paciente.")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabRead));

        app.MapGet("/api/lab/results/pending", PendingAsync)
            .WithTags("LabResults")
            .WithName("GetPendingValidation")
            .WithSummary("Informes preliminary pendientes de validación (LIS-6).")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabRead));

        app.MapGet("/api/lab/results/{reportId}/history", HistoryAsync)
            .WithTags("LabResults")
            .WithName("GetReportHistory")
            .WithSummary("Tendencia (valores previos) del LOINC del informe.")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabRead));

        app.MapGet("/api/lab/results/{reportId}", DetailAsync)
            .WithTags("LabResults")
            .WithName("GetLabResultDetail")
            .WithSummary("Detalle de un informe con sus observaciones.")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabRead));

        app.MapPost("/api/lab/results/{reportId}/release", ReleaseAsync)
            .WithTags("LabResults")
            .WithName("ReleaseLabResult")
            .WithSummary("Valida y libera un informe → final + Provenance, con comentario opcional (LIS-6).")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabValidate));

        app.MapPost("/api/lab/results/{reportId}/reject", RejectAsync)
            .WithTags("LabResults")
            .WithName("RejectLabResult")
            .WithSummary("Devuelve el informe al técnico con motivo catalogado, en vez de liberarlo (LIS-6).")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabValidate));

        app.MapGet("/api/lab/results/{reportId}/pdf", ReportPdfAsync)
            .WithTags("LabResults")
            .WithName("GetLabReportPdf")
            .WithSummary("Informe de resultados de la orden a la que pertenece el informe: solo lo validado, por área y subárea. 409 si no hay nada validado.")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabRead));

        app.MapGet("/api/lab/results/validation-rejection-reasons", RejectionReasonsAsync)
            .WithTags("LabResults")
            .WithName("GetValidationRejectionReasons")
            .WithSummary("Catálogo de motivos de devolución desde Validación.")
            .RequireAuthorization(PermissionPolicy.For(PermissionCatalog.LabRead));

        return app;
    }

    private static async Task<IResult> PendingAsync(
        ClaimsPrincipal principal, GetPendingValidationHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        if (orgId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        return Results.Ok(await handler.HandleAsync(new GetPendingValidationQuery(orgId.Value), ct));
    }

    private static async Task<IResult> HistoryAsync(
        string reportId, ClaimsPrincipal principal, GetReportHistoryHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        if (orgId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        return Results.Ok(await handler.HandleAsync(new GetReportHistoryQuery(orgId.Value, reportId), ct));
    }

    /// <summary>Cuerpo opcional de la liberación: el comentario del validador.</summary>
    public sealed record ReleaseBody(string? Comment);

    private static async Task<IResult> ReleaseAsync(
        string reportId, ReleaseBody? body, ClaimsPrincipal principal,
        ReleaseReportHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        var userRaw = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        var userId = Guid.TryParse(userRaw, out var uid) ? uid : (Guid?)null;
        if (orgId is null || userId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            return Results.Ok(await handler.HandleAsync(
                new ReleaseReportCommand(orgId.Value, userId.Value, reportId, body?.Comment), ct));
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
    }

    /// <summary>Cuerpo de la devolución al técnico.</summary>
    public sealed record RejectBody(string ReasonCode, string? Note);

    private static async Task<IResult> RejectAsync(
        string reportId, RejectBody body, ClaimsPrincipal principal,
        RejectReportHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        var userRaw = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        var userId = Guid.TryParse(userRaw, out var uid) ? uid : (Guid?)null;
        if (orgId is null || userId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            return Results.Ok(await handler.HandleAsync(
                new RejectReportCommand(orgId.Value, userId.Value, reportId, body.ReasonCode, body.Note), ct));
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(title: "Conflicto", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Solicitud inválida", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> ReportPdfAsync(
        string reportId, ClaimsPrincipal principal, GetLabReportPdfHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        if (orgId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            var result = await handler.HandleAsync(new GetLabReportPdfQuery(orgId.Value, reportId), ct);
            return result is null
                ? Results.NotFound()
                : Results.File(result.Bytes, "application/pdf", fileDownloadName: result.FileName);
        }
        catch (InvalidOperationException ex)
        {
            // Nada validado en la orden: el informe solo imprime lo liberado.
            return Results.Problem(title: "Sin resultados validados", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static async Task<IResult> RejectionReasonsAsync(
        ClaimsPrincipal principal, GetValidationRejectionReasonsHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        if (orgId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        return Results.Ok(await handler.HandleAsync(orgId.Value, ct));
    }

    private static async Task<IResult> ByPatientAsync(
        string patientId, ClaimsPrincipal principal, GetResultsByPatientHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        if (orgId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        var result = await handler.HandleAsync(new GetResultsByPatientQuery(orgId.Value, patientId), ct);
        return Results.Ok(result);
    }

    private static async Task<IResult> DetailAsync(
        string reportId, ClaimsPrincipal principal, GetResultDetailHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        if (orgId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        var result = await handler.HandleAsync(new GetResultDetailQuery(orgId.Value, reportId), ct);
        return result is null ? Results.NotFound() : Results.Ok(result);
    }

    private static async Task<IResult> EntrySheetAsync(
        string serviceRequestId, ClaimsPrincipal principal,
        GetResultEntrySheetHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        if (orgId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        var sheet = await handler.HandleAsync(orgId.Value, serviceRequestId, ct);
        return sheet is null ? Results.NotFound() : Results.Ok(sheet);
    }

    private static async Task<IResult> AmendAsync(
        string reportId, AmendResultsRequest request, ClaimsPrincipal principal,
        AmendResultsHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        var userRaw = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        var userId = Guid.TryParse(userRaw, out var uid) ? uid : (Guid?)null;
        if (orgId is null || userId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            var result = await handler.HandleAsync(new AmendResultsCommand(
                orgId.Value, userId.Value, reportId, request.Reason ?? string.Empty,
                request.Results ?? [], request.Conclusion), ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (HttpRequestException ex) { return FhirRejected(ex, "corregir"); }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(title: "Conflicto", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Solicitud inválida", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
    }

    private static async Task<IResult> CorrectAsync(
        string observationId, CorrectResultRequest request, ClaimsPrincipal principal,
        CorrectResultHandler handler, CancellationToken ct)
    {
        var orgId = ParseOrg(principal);
        var userRaw = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        var userId = Guid.TryParse(userRaw, out var uid) ? uid : (Guid?)null;
        if (orgId is null || userId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            var result = await handler.HandleAsync(new CorrectResultCommand(
                orgId.Value, userId.Value, observationId,
                request.ValueNumeric, request.ValueString, request.Unit, request.Reason), ct);
            return result is null ? Results.NotFound() : Results.Ok(result);
        }
        catch (HttpRequestException ex) { return FhirRejected(ex, "corregir"); }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(title: "Conflicto", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Solicitud inválida", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
    }

    /// <summary>
    /// El servidor clínico (HAPI) rechazó o no respondió. Antes llegaba al portal como un 500 sin
    /// detalle; ahora el técnico ve qué pasó y el motivo exacto queda en el registro de la API.
    /// </summary>
    private static IResult FhirRejected(HttpRequestException ex, string accion) =>
        Results.Problem(
            title: "El expediente clínico rechazó el resultado",
            detail: ex.StatusCode is { } code && (int)code is >= 400 and < 500
                ? $"No se pudo {accion} el resultado: el expediente clínico rechazó los datos (código {(int)code}). "
                  + "Revisá la unidad y el valor de la prueba en el catálogo; el detalle quedó en el registro del servidor."
                : $"No se pudo {accion} el resultado: el expediente clínico no respondió. Intentá de nuevo en unos minutos.",
            statusCode: StatusCodes.Status502BadGateway);

    private static Guid? ParseOrg(ClaimsPrincipal principal) =>
        Guid.TryParse(principal.FindFirstValue("organization_id"), out var id) ? id : null;

    private static async Task<IResult> EnterAsync(
        EnterResultsRequest request, ClaimsPrincipal principal, EnterResultsHandler handler, CancellationToken ct)
    {
        var orgId = Guid.TryParse(principal.FindFirstValue("organization_id"), out var oid) ? oid : (Guid?)null;
        var userRaw = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        var userId = Guid.TryParse(userRaw, out var uid) ? uid : (Guid?)null;
        if (orgId is null || userId is null)
        {
            return Results.Problem(title: "Sin organización", statusCode: StatusCodes.Status403Forbidden);
        }
        try
        {
            var result = await handler.HandleAsync(new EnterResultsCommand(
                orgId.Value, userId.Value, request.ServiceRequestId, request.ExternalLabName,
                request.Results, request.Conclusion), ct);
            return Results.Ok(result);
        }
        catch (KeyNotFoundException) { return Results.NotFound(); }
        catch (HttpRequestException ex) { return FhirRejected(ex, "guardar"); }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(title: "Conflicto", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Solicitud inválida", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
    }
}

public sealed record EnterResultsRequest(
    string ServiceRequestId,
    string? ExternalLabName,
    IReadOnlyList<ResultLine> Results,
    string? Conclusion);

/// <summary>Corrección de un resultado no liberado. El motivo es obligatorio (LIS-4b).</summary>
/// <summary>La captura completa reabierta, con un motivo para todo el cambio.</summary>
public sealed record AmendResultsRequest(
    string? Reason,
    IReadOnlyList<AmendResultLine>? Results,
    string? Conclusion);

public sealed record CorrectResultRequest(
    decimal? ValueNumeric,
    string? ValueString,
    string? Unit,
    string Reason);
