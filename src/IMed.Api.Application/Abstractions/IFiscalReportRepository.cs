using IMed.Api.Domain.Billing.Accounts;
using IMed.Api.Domain.Billing.Invoicing;

namespace IMed.Api.Application.Abstractions;

/// <summary>
/// Lecturas de reporte (FAC-8). Van aparte de los repositorios de escritura porque son barridos
/// por rango de fecha: mezclarlas con las consultas del camino caliente esconde que estas pueden
/// devolver miles de filas y necesitan sus propios índices.
/// </summary>
/// <summary>Un descuento dado, para el reporte de excepciones.</summary>
/// <param name="DiscountName">Null en los anteriores al catálogo.</param>
/// <param name="GroupId">Mismo valor en las líneas de un descuento a la factura.</param>
public sealed record GrantedDiscountRow(
    Guid Id,
    Guid? GroupId,
    DateTimeOffset AppliedAt,
    string? DiscountName,
    string ChargeDescription,
    decimal Amount,
    Guid? AppliedBy,
    Guid? AuthorizedBy,
    string? Reference,
    string? Note);

public interface IFiscalReportRepository
{
    /// <summary>Documentos fiscales emitidos en un rango, anulados incluidos.</summary>
    Task<IReadOnlyList<FiscalDocument>> ListDocumentsAsync(
        Guid organizationId, DateOnly since, DateOnly until, CancellationToken ct = default);

    /// <summary>Documentos de una autorización, para el libro y la detección de huecos.</summary>
    Task<IReadOnlyList<FiscalDocument>> ListByAuthorizationAsync(
        Guid organizationId, Guid authorizationId, CancellationToken ct = default);

    /// <summary>Cargos tecleados a mano: la excepción del sistema.</summary>
    Task<IReadOnlyList<BillingCharge>> ListManualChargesAsync(
        Guid organizationId, DateOnly since, DateOnly until, CancellationToken ct = default);

    /// <summary>
    /// Descuentos en firme aplicados en el rango, sobre cargos no reversados, con la descripción
    /// del cargo. Incluye los cargos con descuento anteriores al catálogo (sin <c>ChargeDiscount</c>).
    /// </summary>
    Task<IReadOnlyList<GrantedDiscountRow>> ListGrantedDiscountsAsync(
        Guid organizationId, DateOnly since, DateOnly until, CancellationToken ct = default);

    /// <summary>
    /// Consultas cobradas por adelantado (cargo con origen cita) que siguen vivas: ni reversadas ni
    /// con nota de crédito. Pagadas antes del fin del rango y con la cita desde 90 días antes de su
    /// inicio. Si la cita se canceló, ese dinero quedó en una cita que ya no se va a atender.
    /// </summary>
    Task<IReadOnlyList<BillingCharge>> ListLivePrepaidConsultationsAsync(
        Guid organizationId, DateOnly since, DateOnly until, CancellationToken ct = default);

    /// <summary>
    /// Exámenes pagados cuya orden el laboratorio anuló y que todavía no tienen nota de crédito:
    /// dinero cobrado por un servicio que no se va a dar. Anulados antes del fin del rango; no se
    /// limita el inicio porque es un pendiente, no un hecho del pasado.
    /// </summary>
    Task<IReadOnlyList<PaidCancelledLabOrderRow>> ListPaidCancelledLabOrdersAsync(
        Guid organizationId, DateOnly until, CancellationToken ct = default);
}

/// <summary>Un examen pagado cuya orden se anuló, pendiente de devolución.</summary>
public sealed record PaidCancelledLabOrderRow(
    Guid ChargeId, string Description, decimal Total, DateTimeOffset CancelledAt, Guid? CancelledBy, string? Reason);
