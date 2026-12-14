using IMed.Api.Domain.Billing.Discounts;

namespace IMed.Api.Application.Abstractions;

/// <summary>
/// Catálogo de descuentos y descuentos aplicados. Comparte la unidad de trabajo con
/// <see cref="IBillingAccountRepository"/>: aplicar un descuento y actualizar el cargo se guardan
/// juntos con <see cref="SaveChangesAsync"/>.
/// </summary>
public interface IDiscountRepository
{
    Task<IReadOnlyList<Discount>> ListAsync(Guid organizationId, bool activeOnly, CancellationToken ct = default);

    /// <summary>Lee un descuento del catálogo, rastreado para modificarlo.</summary>
    Task<Discount?> GetForUpdateAsync(Guid organizationId, Guid discountId, CancellationToken ct = default);

    Task<bool> CodeExistsAsync(Guid organizationId, string code, CancellationToken ct = default);

    void Add(Discount discount);

    void Add(ChargeDiscount applied);

    /// <summary>Descuentos aplicados o por autorizar de esos cargos, rastreados.</summary>
    Task<IReadOnlyList<ChargeDiscount>> ListLiveForChargesForUpdateAsync(
        Guid organizationId, IReadOnlyCollection<Guid> chargeIds, CancellationToken ct = default);

    Task<ChargeDiscount?> GetAppliedForUpdateAsync(Guid organizationId, Guid id, CancellationToken ct = default);

    /// <summary>Las líneas de un descuento a la factura, rastreadas.</summary>
    Task<IReadOnlyList<ChargeDiscount>> ListGroupForUpdateAsync(
        Guid organizationId, Guid groupId, CancellationToken ct = default);

    /// <summary>Todo lo aplicado en una cuenta, en cualquier estado, del más reciente al más viejo.</summary>
    Task<IReadOnlyList<ChargeDiscount>> ListByAccountAsync(
        Guid organizationId, Guid accountId, CancellationToken ct = default);

    Task<IReadOnlyList<ChargeDiscount>> ListPendingAsync(Guid organizationId, CancellationToken ct = default);

    Task SaveChangesAsync(CancellationToken ct = default);
}
