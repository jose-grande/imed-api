using IMed.Api.Application.Abstractions;
using IMed.Api.Domain.Billing.Discounts;
using Microsoft.EntityFrameworkCore;

namespace IMed.Api.Infrastructure.Persistence;

/// <summary>Catálogo de descuentos y descuentos aplicados sobre EF Core.</summary>
public sealed class DiscountRepository(AppDbContext db) : IDiscountRepository
{
    public async Task<IReadOnlyList<Discount>> ListAsync(Guid organizationId, bool activeOnly, CancellationToken ct = default) =>
        await db.Discounts.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && (!activeOnly || x.Active))
            .OrderBy(x => x.Name)
            .ToListAsync(ct);

    public Task<Discount?> GetForUpdateAsync(Guid organizationId, Guid discountId, CancellationToken ct = default) =>
        db.Discounts.FirstOrDefaultAsync(x => x.OrganizationId == organizationId && x.Id == discountId, ct);

    public Task<bool> CodeExistsAsync(Guid organizationId, string code, CancellationToken ct = default) =>
        db.Discounts.AnyAsync(x => x.OrganizationId == organizationId && x.Code == code, ct);

    public void Add(Discount discount) => db.Discounts.Add(discount);

    public void Add(ChargeDiscount applied) => db.ChargeDiscounts.Add(applied);

    public async Task<IReadOnlyList<ChargeDiscount>> ListLiveForChargesForUpdateAsync(
        Guid organizationId, IReadOnlyCollection<Guid> chargeIds, CancellationToken ct = default) =>
        await db.ChargeDiscounts
            .Where(x => x.OrganizationId == organizationId
                        && chargeIds.Contains(x.ChargeId)
                        && (x.Status == ChargeDiscountStatus.Applied || x.Status == ChargeDiscountStatus.Pending))
            .OrderBy(x => x.AppliedAt)
            .ToListAsync(ct);

    public Task<ChargeDiscount?> GetAppliedForUpdateAsync(Guid organizationId, Guid id, CancellationToken ct = default) =>
        db.ChargeDiscounts.FirstOrDefaultAsync(x => x.OrganizationId == organizationId && x.Id == id, ct);

    public async Task<IReadOnlyList<ChargeDiscount>> ListGroupForUpdateAsync(
        Guid organizationId, Guid groupId, CancellationToken ct = default) =>
        await db.ChargeDiscounts
            .Where(x => x.OrganizationId == organizationId && x.GroupId == groupId)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ChargeDiscount>> ListByAccountAsync(
        Guid organizationId, Guid accountId, CancellationToken ct = default) =>
        await db.ChargeDiscounts.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.AccountId == accountId)
            .OrderByDescending(x => x.AppliedAt)
            .ToListAsync(ct);

    public async Task<IReadOnlyList<ChargeDiscount>> ListPendingAsync(Guid organizationId, CancellationToken ct = default) =>
        await db.ChargeDiscounts.AsNoTracking()
            .Where(x => x.OrganizationId == organizationId && x.Status == ChargeDiscountStatus.Pending)
            .OrderBy(x => x.AppliedAt)
            .Take(500)
            .ToListAsync(ct);

    public Task SaveChangesAsync(CancellationToken ct = default) => db.SaveChangesAsync(ct);
}
