using IMed.Api.WebApi.Http;
using System.Security.Claims;
using IMed.Api.Application.Practitioners;
using IMed.Api.Domain.Practitioners;

namespace IMed.Api.WebApi.Endpoints;

public static class MePractitionerProfileEndpoints
{
    public static IEndpointRouteBuilder MapMePractitionerProfileEndpoints(this IEndpointRouteBuilder app)
    {
        var group = app.MapGroup("/api/me/practitioner-profile")
            .WithTags("Me — Practitioner profile")
            .RequireAuthorization();

        group.MapGet("/", GetAsync)
            .WithName("GetMyPractitionerProfile")
            .WithSummary("Devuelve el perfil profesional del user logueado en su org actual.");

        group.MapPut("/", UpsertAsync)
            .WithName("UpsertMyPractitionerProfile")
            .WithSummary("Crea o actualiza el Practitioner FHIR del user en su org actual.");

        // ── Firma y sello (pedido de médicos y microbiólogos) ──
        // Solo la propia: las rutas no reciben de quién, lo toman del token. Mismo patrón
        // multipart que el logo de la organización (tope de cuerpo, sin antiforgery por bearer).
        group.MapGet("/signature", GetSignatureAsync)
            .WithName("GetMySignature")
            .WithSummary("La imagen de firma y sello del usuario, para la vista previa.");
        group.MapGet("/signature/info", GetSignatureInfoAsync)
            .WithName("GetMySignatureInfo")
            .WithSummary("Si el usuario cargó firma y sello, sin los bytes.");
        group.MapPut("/signature", SetSignatureAsync)
            .WithName("SetMySignature")
            .WithSummary("Carga o reemplaza la firma y sello que se imprime en recetas e informes.")
            .DisableAntiforgery()
            .WithMetadata(new Microsoft.AspNetCore.Mvc.RequestSizeLimitAttribute(PractitionerSignature.MaxBytes + (64 * 1024)));
        group.MapDelete("/signature", RemoveSignatureAsync)
            .WithName("RemoveMySignature")
            .WithSummary("Quita la firma y sello. Los documentos vuelven a salir con la línea para firmar.");

        return app;
    }

    private static async Task<IResult> GetSignatureAsync(
        ClaimsPrincipal principal, MySignatureHandler handler, CancellationToken ct)
    {
        var (userId, orgId, error) = ExtractIds(principal);
        if (error is not null)
        {
            return error;
        }
        var firma = await handler.GetContentAsync(userId!.Value, orgId!.Value, ct);
        return firma is null
            ? Results.NotFound()
            : Results.File(firma.Bytes, firma.ContentType, lastModified: firma.UpdatedAt);
    }

    private static async Task<IResult> GetSignatureInfoAsync(
        ClaimsPrincipal principal, MySignatureHandler handler, CancellationToken ct)
    {
        var (userId, orgId, error) = ExtractIds(principal);
        if (error is not null)
        {
            return error;
        }
        return Results.Ok(SignatureResponse(await handler.GetInfoAsync(userId!.Value, orgId!.Value, ct)));
    }

    private static async Task<IResult> SetSignatureAsync(
        IFormFile? file, ClaimsPrincipal principal, MySignatureHandler handler, CancellationToken ct)
    {
        var (userId, orgId, error) = ExtractIds(principal);
        if (error is not null)
        {
            return error;
        }
        if (file is null || file.Length == 0)
        {
            return Results.Problem(title: "Archivo obligatorio",
                detail: "Envíe la imagen en el campo `file` de un formulario multipart.",
                statusCode: StatusCodes.Status400BadRequest);
        }
        if (file.Length > PractitionerSignature.MaxBytes)
        {
            return Results.Problem(title: "Imagen demasiado grande",
                detail: $"El archivo pesa {file.Length / 1024} KB y el máximo es {PractitionerSignature.MaxBytes / 1024} KB.",
                statusCode: StatusCodes.Status400BadRequest);
        }

        using var buffer = new MemoryStream((int)file.Length);
        await file.CopyToAsync(buffer, ct);
        var result = await handler.SetAsync(userId!.Value, orgId!.Value, buffer.ToArray(), file.FileName, ct);
        return result.Success
            ? Results.Ok(SignatureResponse(result.Signature))
            : Results.Problem(title: "Firma rechazada", detail: result.Error, statusCode: StatusCodes.Status400BadRequest);
    }

    private static async Task<IResult> RemoveSignatureAsync(
        ClaimsPrincipal principal, MySignatureHandler handler, CancellationToken ct)
    {
        var (userId, orgId, error) = ExtractIds(principal);
        if (error is not null)
        {
            return error;
        }
        return await handler.RemoveAsync(userId!.Value, orgId!.Value, ct) ? Results.NoContent() : Results.NotFound();
    }

    private static MySignatureResponse SignatureResponse(PractitionerSignatureInfo? info) => new(
        HasSignature: info is not null,
        ContentType: info?.ContentType,
        FileName: info?.FileName,
        SizeBytes: info?.SizeBytes,
        UpdatedAt: info?.UpdatedAt,
        MaxSizeBytes: PractitionerSignature.MaxBytes,
        AllowedContentTypes: PractitionerSignature.AllowedContentTypes);

    private static async Task<IResult> GetAsync(
        ClaimsPrincipal principal,
        GetMyPractitionerProfileHandler handler,
        CancellationToken cancellationToken)
    {
        var (userId, orgId, error) = ExtractIds(principal);
        if (error is not null)
        {
            return error;
        }

        // Email + nombres del JWT alimentan el lazy provision (Épica F3) — el
        // handler solo los usa si detecta una invitation pending para este user.
        var email = principal.FindFirstValue(ClaimTypes.Email)
            ?? principal.FindFirstValue("email");
        var given = principal.FindFirstValue(ClaimTypes.GivenName)
            ?? principal.FindFirstValue("given_name");
        var family = principal.FindFirstValue(ClaimTypes.Surname)
            ?? principal.FindFirstValue("family_name");

        var result = await handler.HandleAsync(
            new GetMyPractitionerProfileQuery(
                KeycloakUserId: userId!.Value,
                OrganizationId: orgId!.Value,
                Email: email,
                GivenName: given,
                FamilyName: family),
            cancellationToken);
        return Results.Ok(result);
    }

    private static async Task<IResult> UpsertAsync(
        UpsertMyPractitionerProfileRequest request,
        ClaimsPrincipal principal,
        UpsertMyPractitionerProfileHandler handler,
        CancellationToken cancellationToken)
    {
        var (userId, orgId, error) = ExtractIds(principal);
        if (error is not null)
        {
            return error;
        }

        try
        {
            var result = await handler.HandleAsync(
                new UpsertMyPractitionerProfileCommand(
                    KeycloakUserId: userId!.Value,
                    OrganizationId: orgId!.Value,
                    Family: request.Family,
                    Given: request.Given,
                    Prefix: request.Prefix,
                    LicenseNumber: request.LicenseNumber,
                    Email: request.Email,
                    Phone: request.Phone,
                    Gender: request.Gender,
                    SpecialtyCode: request.SpecialtyCode,
                    SpecialtyDisplay: request.SpecialtyDisplay),
                cancellationToken);
            return Results.Ok(result);
        }
        catch (ArgumentException ex)
        {
            return Results.Problem(title: "Solicitud inválida", detail: ex.ParaUsuario(), statusCode: StatusCodes.Status400BadRequest);
        }
        catch (InvalidOperationException ex)
        {
            return Results.Problem(title: "Estado inválido", detail: ex.Message, statusCode: StatusCodes.Status409Conflict);
        }
    }

    private static (Guid? userId, Guid? orgId, IResult? error) ExtractIds(ClaimsPrincipal principal)
    {
        var sub = principal.FindFirstValue(ClaimTypes.NameIdentifier) ?? principal.FindFirstValue("sub");
        if (!Guid.TryParse(sub, out var userId))
        {
            return (null, null, Results.Problem(
                title: "Token inválido",
                detail: "El JWT no contiene un claim `sub` parseable como UUID.",
                statusCode: StatusCodes.Status401Unauthorized));
        }

        var orgRaw = principal.FindFirstValue("organization_id");
        if (!Guid.TryParse(orgRaw, out var orgId))
        {
            return (null, null, Results.Problem(
                title: "Sin organización",
                detail: "El JWT no trae organization_id. Bootstrap pendiente.",
                statusCode: StatusCodes.Status403Forbidden));
        }

        return (userId, orgId, null);
    }
}

public sealed record UpsertMyPractitionerProfileRequest(
    string Family,
    IReadOnlyList<string> Given,
    string? Prefix,
    string? LicenseNumber,
    string? Email,
    string? Phone,
    string? Gender,
    string? SpecialtyCode,
    string? SpecialtyDisplay);

/// <summary>Estado de la firma y sello del usuario. Los límites los dicta el servidor.</summary>
public sealed record MySignatureResponse(
    bool HasSignature,
    string? ContentType,
    string? FileName,
    int? SizeBytes,
    DateTimeOffset? UpdatedAt,
    int MaxSizeBytes,
    IReadOnlyList<string> AllowedContentTypes);
