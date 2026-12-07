namespace IMed.Api.Domain.Practitioners;

/// <summary>
/// Imagen de la firma y el sello de un profesional, que se imprime sobre su línea de firma: en
/// la receta del médico que la emite y en el informe de laboratorio de quien validó.
/// </summary>
/// <remarks>
/// <para>Pedido de los médicos («poder agregar la imagen de su firma y sello a las recetas») y de
/// los microbiólogos para los informes de resultados.</para>
///
/// <para><b>Una sola imagen, firma y sello juntos.</b> Así la escanean o fotografían: el sello
/// suele ir montado sobre la firma, y separarlos obligaría a recortar.</para>
///
/// <para><b>Solo la carga el propio profesional</b>, desde su perfil. Nadie más —ni el
/// administrador— puede ponerle una firma a otro: equivaldría a firmar en su nombre.</para>
///
/// <para>Clave (organización, Practitioner FHIR): los documentos conocen al profesional por su
/// Practitioner (el <c>requester</c> de la receta, el validador del informe), y el mismo usuario
/// puede ser un Practitioner distinto en otra organización. Los bytes van en la base por la misma
/// razón que el logo (<see cref="Organizations.OrganizationBranding"/>): viajan con el respaldo.</para>
/// </remarks>
public sealed class PractitionerSignature
{
    /// <summary>Tamaño máximo aceptado, en bytes.</summary>
    public const int MaxBytes = 1024 * 1024;

    /// <summary>Solo PNG y JPEG, como el logo: lo que el renderizador de PDF sabe incrustar.</summary>
    public static readonly string[] AllowedContentTypes = ["image/png", "image/jpeg"];

    public Guid OrganizationId { get; private set; }
    public string PractitionerFhirId { get; private set; } = string.Empty;

    /// <summary>Usuario de Keycloak dueño de la firma: quien la cargó.</summary>
    public Guid KeycloakUserId { get; private set; }

    public byte[] ImageBytes { get; private set; } = [];
    public string ContentType { get; private set; } = string.Empty;
    public string? FileName { get; private set; }
    public DateTimeOffset CreatedAt { get; private set; }
    public DateTimeOffset UpdatedAt { get; private set; }

    private PractitionerSignature() { }

    public static PractitionerSignature Create(
        Guid organizationId,
        string practitionerFhirId,
        Guid keycloakUserId,
        TimeProvider? timeProvider = null)
    {
        if (organizationId == Guid.Empty)
        {
            throw new ArgumentException("OrganizationId es obligatorio.", nameof(organizationId));
        }
        if (string.IsNullOrWhiteSpace(practitionerFhirId))
        {
            throw new ArgumentException("PractitionerFhirId es obligatorio.", nameof(practitionerFhirId));
        }
        var now = (timeProvider ?? TimeProvider.System).GetUtcNow();
        return new PractitionerSignature
        {
            OrganizationId = organizationId,
            PractitionerFhirId = practitionerFhirId,
            KeycloakUserId = keycloakUserId,
            CreatedAt = now,
            UpdatedAt = now,
        };
    }

    /// <summary>Reemplaza la imagen.</summary>
    /// <exception cref="ArgumentException">Vacía, demasiado grande o de un tipo no admitido.</exception>
    public void SetImage(byte[] bytes, string contentType, string? fileName, TimeProvider? timeProvider = null)
    {
        ArgumentNullException.ThrowIfNull(bytes);
        if (bytes.Length == 0)
        {
            throw new ArgumentException("El archivo está vacío.", nameof(bytes));
        }
        if (bytes.Length > MaxBytes)
        {
            throw new ArgumentException($"La imagen supera el máximo de {MaxBytes / 1024} KB.", nameof(bytes));
        }
        if (!AllowedContentTypes.Contains(contentType, StringComparer.OrdinalIgnoreCase))
        {
            throw new ArgumentException(
                $"Tipo no aceptado: '{contentType}'. Se admite {string.Join(" o ", AllowedContentTypes)}.",
                nameof(contentType));
        }
        ImageBytes = bytes;
        ContentType = contentType.ToLowerInvariant();
        FileName = string.IsNullOrWhiteSpace(fileName) ? null : fileName.Trim();
        UpdatedAt = (timeProvider ?? TimeProvider.System).GetUtcNow();
    }
}
