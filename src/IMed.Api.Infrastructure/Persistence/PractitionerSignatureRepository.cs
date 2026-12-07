using IMed.Api.Application.Practitioners;
using IMed.Api.Domain.Practitioners;
using Microsoft.EntityFrameworkCore;

namespace IMed.Api.Infrastructure.Persistence;

public sealed class PractitionerSignatureRepository(AppDbContext db, TimeProvider timeProvider)
    : IPractitionerSignatureRepository
{
    public async Task<PractitionerSignatureContent?> GetAsync(
        Guid organizationId, string practitionerFhirId, CancellationToken ct = default)
    {
        var row = await db.PractitionerSignatures.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.PractitionerFhirId == practitionerFhirId)
            .Select(x => new { x.ImageBytes, x.ContentType, x.UpdatedAt })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new PractitionerSignatureContent(row.ImageBytes, row.ContentType, row.UpdatedAt);
    }

    public async Task<PractitionerSignatureInfo?> GetInfoAsync(
        Guid organizationId, string practitionerFhirId, CancellationToken ct = default)
    {
        var row = await db.PractitionerSignatures.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.PractitionerFhirId == practitionerFhirId)
            .Select(x => new { x.ContentType, x.FileName, Size = x.ImageBytes.Length, x.UpdatedAt })
            .FirstOrDefaultAsync(ct);
        return row is null ? null : new PractitionerSignatureInfo(row.ContentType, row.FileName, row.Size, row.UpdatedAt);
    }

    public async Task SaveAsync(
        Guid organizationId,
        string practitionerFhirId,
        Guid keycloakUserId,
        byte[] bytes,
        string contentType,
        string? fileName,
        CancellationToken ct = default)
    {
        var firma = await db.PractitionerSignatures
            .FirstOrDefaultAsync(x => x.OrganizationId == organizationId && x.PractitionerFhirId == practitionerFhirId, ct);
        if (firma is null)
        {
            firma = PractitionerSignature.Create(organizationId, practitionerFhirId, keycloakUserId, timeProvider);
            db.PractitionerSignatures.Add(firma);
        }
        firma.SetImage(bytes, contentType, fileName, timeProvider);
        await db.SaveChangesAsync(ct);
    }

    public async Task<bool> RemoveAsync(Guid organizationId, string practitionerFhirId, CancellationToken ct = default)
    {
        // Se borra la fila: a diferencia del logo, una firma quitada no debe quedar guardada.
        var borradas = await db.PractitionerSignatures
            .Where(x => x.OrganizationId == organizationId && x.PractitionerFhirId == practitionerFhirId)
            .ExecuteDeleteAsync(ct);
        return borradas > 0;
    }
}
