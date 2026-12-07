using IMed.Api.Application.Abstractions;
using IMed.Api.Domain.Practitioners;

namespace IMed.Api.Application.Practitioners;

/// <summary>
/// Persistencia de la firma y sello de los profesionales (<see cref="PractitionerSignature"/>).
/// Separada del perfil por lo mismo que el logo: los bytes solo viajan cuando se emite un
/// documento.
/// </summary>
public interface IPractitionerSignatureRepository
{
    /// <summary>La imagen, para incrustarla en un documento. Null si el profesional no cargó una.</summary>
    Task<PractitionerSignatureContent?> GetAsync(
        Guid organizationId, string practitionerFhirId, CancellationToken ct = default);

    /// <summary>Datos sin los bytes, para la pantalla del perfil.</summary>
    Task<PractitionerSignatureInfo?> GetInfoAsync(
        Guid organizationId, string practitionerFhirId, CancellationToken ct = default);

    Task SaveAsync(
        Guid organizationId,
        string practitionerFhirId,
        Guid keycloakUserId,
        byte[] bytes,
        string contentType,
        string? fileName,
        CancellationToken ct = default);

    /// <summary>Borra la firma. <c>false</c> si no había.</summary>
    Task<bool> RemoveAsync(Guid organizationId, string practitionerFhirId, CancellationToken ct = default);
}

public sealed record PractitionerSignatureContent(byte[] Bytes, string ContentType, DateTimeOffset UpdatedAt)
{
    /// <summary>
    /// Lista para el renderizador. La clave de caché lleva el profesional y la versión, por la
    /// misma razón que el logo: MigraDoc cachea por nombre en todo el proceso.
    /// </summary>
    public PdfLogo ToPdfImage(Guid organizationId, string practitionerFhirId) =>
        new(Bytes, ContentType, $"signature-{organizationId:N}-{practitionerFhirId}-{UpdatedAt.UtcTicks}");
}

public sealed record PractitionerSignatureInfo(string ContentType, string? FileName, int SizeBytes, DateTimeOffset UpdatedAt);

/// <summary>Resultado de la carga. <see cref="Error"/> va tal cual a la pantalla.</summary>
public sealed record SetMySignatureResult(bool Success, string? Error, PractitionerSignatureInfo? Signature);

/// <summary>
/// Firma y sello del usuario que llama. Todo pasa por su propio Practitioner en la organización
/// actual: no hay forma de leer, cargar ni quitar la firma de otro.
/// </summary>
public sealed class MySignatureHandler(
    IPractitionerSignatureRepository repository,
    IUserPractitionerAssignmentRepository assignments,
    IImageInspector inspector,
    TimeProvider timeProvider)
{
    /// <summary>Mínimo por lado: más chica que esto, la firma sale ilegible.</summary>
    public const int MinSidePixels = 64;

    /// <summary>Máximo por lado: a 5 cm impresos, más píxeles solo engordan el PDF.</summary>
    public const int MaxSidePixels = 4000;

    /// <summary>Mensaje para quien no tiene perfil profesional: no hay a quién atarle la firma.</summary>
    public const string NoPractitionerMessage =
        "Complete y guarde su perfil profesional antes de cargar la firma: la firma se imprime con su nombre y colegiación.";

    public async Task<PractitionerSignatureInfo?> GetInfoAsync(Guid userId, Guid organizationId, CancellationToken ct = default) =>
        await PractitionerOfAsync(userId, organizationId, ct) is { } practitioner
            ? await repository.GetInfoAsync(organizationId, practitioner, ct)
            : null;

    public async Task<PractitionerSignatureContent?> GetContentAsync(Guid userId, Guid organizationId, CancellationToken ct = default) =>
        await PractitionerOfAsync(userId, organizationId, ct) is { } practitioner
            ? await repository.GetAsync(organizationId, practitioner, ct)
            : null;

    public async Task<SetMySignatureResult> SetAsync(
        Guid userId, Guid organizationId, byte[] bytes, string? fileName, CancellationToken ct = default)
    {
        if (await PractitionerOfAsync(userId, organizationId, ct) is not { } practitioner)
        {
            return Fail(NoPractitionerMessage);
        }
        if (bytes.Length == 0)
        {
            return Fail("El archivo llegó vacío.");
        }
        if (bytes.Length > PractitionerSignature.MaxBytes)
        {
            return Fail($"La imagen pesa {bytes.Length / 1024} KB y el máximo es {PractitionerSignature.MaxBytes / 1024} KB.");
        }

        // El tipo sale de los bytes, no de lo que declaró el navegador (igual que el logo).
        var inspection = inspector.Inspect(bytes);
        if (inspection is null)
        {
            return Fail("El archivo no es una imagen reconocible.");
        }
        if (!PractitionerSignature.AllowedContentTypes.Contains(inspection.ContentType, StringComparer.OrdinalIgnoreCase))
        {
            return Fail($"El archivo es {inspection.ContentType} y solo se admite PNG o JPEG.");
        }
        if (inspection.Width < MinSidePixels || inspection.Height < MinSidePixels)
        {
            return Fail($"La imagen mide {inspection.Width}×{inspection.Height} px. El mínimo es {MinSidePixels} px por lado: más chica sale ilegible.");
        }
        if (inspection.Width > MaxSidePixels || inspection.Height > MaxSidePixels)
        {
            return Fail($"La imagen mide {inspection.Width}×{inspection.Height} px y el máximo es {MaxSidePixels} px por lado. Redúzcala antes de subirla.");
        }

        await repository.SaveAsync(organizationId, practitioner, userId, bytes, inspection.ContentType, fileName, ct);
        return new SetMySignatureResult(true, null,
            new PractitionerSignatureInfo(inspection.ContentType, fileName, bytes.Length, timeProvider.GetUtcNow()));
    }

    public async Task<bool> RemoveAsync(Guid userId, Guid organizationId, CancellationToken ct = default) =>
        await PractitionerOfAsync(userId, organizationId, ct) is { } practitioner
        && await repository.RemoveAsync(organizationId, practitioner, ct);

    private async Task<string?> PractitionerOfAsync(Guid userId, Guid organizationId, CancellationToken ct) =>
        (await assignments.GetAsync(userId, organizationId, ct))?.PractitionerFhirId;

    private static SetMySignatureResult Fail(string error) => new(false, error, null);
}
