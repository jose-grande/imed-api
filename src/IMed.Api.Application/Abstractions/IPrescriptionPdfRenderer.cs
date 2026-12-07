namespace IMed.Api.Application.Abstractions;

/// <summary>
/// Renderer de PDF de receta médica (Épica K5). El handler arma el
/// <see cref="PrescriptionPdfModel"/> a partir del MedicationRequest + Patient +
/// Practitioner + Organization y delega al renderer. El endpoint devuelve los
/// bytes con <c>Content-Type: application/pdf</c>.
///
/// <para>El renderer es un puerto sin estado — la implementación con
/// PdfSharpCore + MigraDoc vive en Infrastructure.</para>
/// </summary>
public interface IPrescriptionPdfRenderer
{
    byte[] Render(PrescriptionPdfModel model);
}

/// <summary>
/// Modelo de presentación para el PDF. Aplana todo lo que la plantilla necesita
/// — la receta es un documento snapshot, no consulta nada en runtime.
/// </summary>
/// <param name="IssuedAt">
/// Emisión <b>en la hora de la clínica</b> (<see cref="IClinicClock.ToClinicTime"/>). El renderer la
/// imprime tal cual: convertirla con <c>ToLocalTime()</c> usaría la zona del servidor.
/// </param>
/// <param name="Location">Sede donde se atendió: nombre, dirección y teléfono en el encabezado.</param>
public sealed record PrescriptionPdfModel(
    PdfOrgInfo Organization,
    PdfPractitionerInfo Practitioner,
    PdfPatientInfo Patient,
    IReadOnlyList<PdfMedicationItem> Items,
    DateTimeOffset IssuedAt,
    // Indicaciones generales de la receta (a nivel de receta, no por medicamento).
    string? GeneralIndications = null,
    PdfLocationInfo? Location = null);

/// <summary>Sede de atención tal como va en el encabezado de un documento.</summary>
public sealed record PdfLocationInfo(string Name, string? Address, string? Phone);

public sealed record PdfOrgInfo(string Name, string? TaxId, PdfLogo? Logo = null);

/// <summary>
/// Logo de la organización, listo para incrustar en un documento.
/// </summary>
/// <remarks>
/// <para>Observación de QA (ronda 1, staging): «necesitamos agregarle el formato con logo de la
/// clínica». Va en el encabezado del informe de laboratorio, la orden de exámenes, la receta y la
/// factura. <b>No</b> en las etiquetas de muestra: las hay de 33×13 mm, donde el logo competiría
/// con el código de barras.</para>
///
/// <para><see cref="CacheKey"/> existe porque MigraDoc identifica las imágenes por nombre y
/// mantiene una caché por proceso. Con un nombre fijo, la segunda organización que emitiera un
/// documento recibiría el logo de la primera.</para>
/// </remarks>
/// <param name="Bytes">La imagen. PNG o JPEG — el renderizador no sabe incrustar otra cosa.</param>
/// <param name="ContentType">Tipo de la imagen, tal como se cargó.</param>
/// <param name="CacheKey">
/// Identificador estable y único por imagen. El handler usa <c>{organizationId}-{updatedAt}</c>:
/// único entre organizaciones, y cambia cuando se reemplaza el logo.
/// </param>
public sealed record PdfLogo(byte[] Bytes, string ContentType, string CacheKey);

/// <param name="Signature">
/// Imagen de firma y sello que cargó el profesional en su perfil. Se imprime sobre su línea de
/// firma (receta, informe de laboratorio). Null = la línea queda para firmar a mano.
/// </param>
public sealed record PdfPractitionerInfo(
    string DisplayName,
    string? Prefix,
    string? LicenseNumber,
    string? Specialty,
    PdfLogo? Signature = null);

/// <param name="Age">Edad legible a la fecha del documento ("35 años", "8 meses"). Null si no se sabe.</param>
public sealed record PdfPatientInfo(
    string DisplayName,
    string? BirthDate,
    string? Gender,
    string? IdentifierLabel,
    string? IdentifierValue,
    string? Age = null);

public sealed record PdfMedicationItem(
    string Medication,
    string? Dosage,
    string? Route,
    string? Quantity,
    string? Indications);
