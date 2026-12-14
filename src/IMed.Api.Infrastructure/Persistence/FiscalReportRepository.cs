using IMed.Api.Application.Abstractions;
using IMed.Api.Domain.Billing.Accounts;
using IMed.Api.Domain.Billing.Discounts;
using IMed.Api.Domain.Billing.Invoicing;
using Microsoft.EntityFrameworkCore;

namespace IMed.Api.Infrastructure.Persistence;

/// <summary>Lecturas de reporte sobre EF Core (FAC-8). Todas estrictas por organización.</summary>
public sealed class FiscalReportRepository(AppDbContext db, IClinicClock clock) : IFiscalReportRepository
{
    public async Task<IReadOnlyList<FiscalDocument>> ListDocumentsAsync(
        Guid organizationId, DateOnly since, DateOnly until, CancellationToken ct = default)
    {
        var (desde, hasta) = Rango(since, until);
        return await db.FiscalDocuments.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId
                        && x.IssuedAt >= desde && x.IssuedAt < hasta)
            .OrderBy(x => x.IssuedAt)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<FiscalDocument>> ListByAuthorizationAsync(
        Guid organizationId, Guid authorizationId, CancellationToken ct = default) =>
        await db.FiscalDocuments.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId
                        && x.FiscalAuthorizationId == authorizationId)
            .OrderBy(x => x.Sequence)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<BillingCharge>> ListManualChargesAsync(
        Guid organizationId, DateOnly since, DateOnly until, CancellationToken ct = default)
    {
        var (desde, hasta) = Rango(since, until);
        return await db.BillingCharges.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId
                        && x.SourceKind == ChargeSourceKind.Manual
                        && x.Status != ChargeStatus.Reversed
                        && x.CreatedAt >= desde && x.CreatedAt < hasta)
            .OrderByDescending(x => x.CreatedAt)
            .Take(1000)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<GrantedDiscountRow>> ListGrantedDiscountsAsync(
        Guid organizationId, DateOnly since, DateOnly until, CancellationToken ct = default)
    {
        var (desde, hasta) = Rango(since, until);
        var delCatalogo = await (
                from d in db.ChargeDiscounts.AsNoTracking()
                join c in db.BillingCharges.AsNoTracking() on d.ChargeId equals c.Id
                where d.OrganizationId == organizationId
                      && d.Status == ChargeDiscountStatus.Applied
                      && c.Status != ChargeStatus.Reversed
                      && d.AppliedAt >= desde && d.AppliedAt < hasta
                orderby d.AppliedAt descending
                select new GrantedDiscountRow(
                    d.Id, d.GroupId, d.AppliedAt, d.DiscountName, c.DescriptionSnapshot, d.Amount,
                    d.AppliedBy, d.AuthorizedBy, d.Reference, d.Note))
            .Take(2000)
            .ToListAsync(ct);

        // Los descontados antes del catálogo: el monto vivía solo en el cargo.
        var anteriores = await db.BillingCharges.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId
                        && x.DiscountAmount > 0
                        && x.Status != ChargeStatus.Reversed
                        && x.CreatedAt >= desde && x.CreatedAt < hasta
                        && !db.ChargeDiscounts.Any(d => d.ChargeId == x.Id))
            .OrderByDescending(x => x.CreatedAt)
            .Take(1000)
            .Select(x => new GrantedDiscountRow(
                x.Id, null, x.CreatedAt, null, x.DescriptionSnapshot, x.DiscountAmount,
                null, x.DiscountAuthorizedBy, null, x.Reason))
            .ToListAsync(ct);

        return [.. delCatalogo, .. anteriores];
    }

    public async Task<IReadOnlyList<BillingCharge>> ListLivePrepaidConsultationsAsync(
        Guid organizationId, DateOnly since, DateOnly until, CancellationToken ct = default)
    {
        var (desde, hasta) = Rango(since, until);
        // La cita se cancela antes de su fecha (o se marca "no se presentó" ese día): con 90 días
        // hacia atrás alcanza, y evita leer de HAPI cada consulta precobrada de la historia.
        var citasDesde = clock.StartOf(since.AddDays(-90));
        return await db.BillingCharges.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId
                        && x.SourceKind == ChargeSourceKind.Appointment
                        && x.Status != ChargeStatus.Reversed
                        && x.CreatedAt < hasta
                        && x.PerformedAt >= citasDesde
                        && !db.CreditNoteLines.Any(l => l.OrganizationId == organizationId && l.ChargeId == x.Id))
            .OrderByDescending(x => x.CreatedAt)
            .Take(1000)
            .ToListAsync(ct);
    }

    public async Task<IReadOnlyList<PaidCancelledLabOrderRow>> ListPaidCancelledLabOrdersAsync(
        Guid organizationId, DateOnly until, CancellationToken ct = default)
    {
        var hasta = clock.StartOf(until.AddDays(1));
        var anulaciones = await db.AppAuditLog.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId
                        && x.Action == IMed.Api.Application.LabOrders.LabOrderCancellation.PaidCancelledAction
                        && x.OccurredAt < hasta)
            .OrderByDescending(x => x.OccurredAt)
            .Take(1000)
            .ToListAsync(ct);
        var porCargo = new Dictionary<Guid, AppAuditLogEntryView>();
        foreach (var a in anulaciones)
        {
            if (a.Target is { } t && t.StartsWith("BillingCharge:", StringComparison.Ordinal)
                && Guid.TryParse(t["BillingCharge:".Length..], out var id))
            {
                porCargo.TryAdd(id, new AppAuditLogEntryView(a.OccurredAt, a.ActorUserId, MotivoDe(a.Payload)));
            }
        }
        if (porCargo.Count == 0)
        {
            return [];
        }
        var ids = porCargo.Keys.ToList();
        var pendientes = await db.BillingCharges.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && ids.Contains(x.Id)
                        && x.Status == ChargeStatus.Invoiced
                        && !db.CreditNoteLines.Any(l => l.OrganizationId == organizationId && l.ChargeId == x.Id))
            .ToListAsync(ct);
        return pendientes
            .Select(c => new PaidCancelledLabOrderRow(
                c.Id, c.DescriptionSnapshot, c.Total, porCargo[c.Id].At, porCargo[c.Id].By, porCargo[c.Id].Reason))
            .ToList();
    }

    private sealed record AppAuditLogEntryView(DateTimeOffset At, Guid? By, string? Reason);

    private static string? MotivoDe(string payload)
    {
        try
        {
            using var doc = System.Text.Json.JsonDocument.Parse(payload);
            return doc.RootElement.TryGetProperty("reason", out var r) ? r.GetString() : null;
        }
        catch (System.Text.Json.JsonException)
        {
            return null;
        }
    }

    /// <summary>
    /// Rango medio abierto <c>[desde, hasta)</c>, con el día final incluido: quien pide "del 1 al
    /// 25" espera que lo del 25 a las 18:00 aparezca.
    /// </summary>
    /// <summary>Días de la clínica, no de UTC: ver <see cref="IClinicClock.StartOf"/>.</summary>
    private (DateTimeOffset Desde, DateTimeOffset Hasta) Rango(DateOnly since, DateOnly until) =>
        (clock.StartOf(since), clock.StartOf(until.AddDays(1)));
}
