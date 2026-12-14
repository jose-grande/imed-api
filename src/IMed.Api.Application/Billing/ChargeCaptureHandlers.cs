using IMed.Api.Application.Authorization;
using IMed.Api.Application.Abstractions;
using IMed.Api.Domain.Billing;
using IMed.Api.Domain.Billing.Accounts;
using IMed.Api.Domain.Billing.Catalog;
using IMed.Api.Application.Locations;

namespace IMed.Api.Application.Billing;

public sealed record ChargeDto(
    Guid Id,
    Guid AccountId,
    Guid BillableItemId,
    string Description,
    decimal Quantity,
    decimal UnitPrice,
    string PriceSource,
    string? PriceListName,
    decimal DiscountAmount,
    Guid? DiscountAuthorizedBy,
    decimal TaxRate,
    decimal NetAmount,
    decimal TaxAmount,
    decimal Total,
    string Status,
    string SourceKind,
    string SourceId,
    string? SourceFhirRef,
    string? Reason,
    DateTimeOffset PerformedAt,
    Guid LocationId,
    bool PricePending = false,
    bool DiscountPending = false,
    decimal? MinUnitPrice = null);

/// <summary>
/// Qué pasó al intentar capturar un cargo.
/// </summary>
/// <param name="Charge">El cargo, nuevo o el que ya existía.</param>
/// <param name="AlreadyCharged">
/// <c>true</c> si el acto ya estaba cobrado. <b>No es un error</b>: es el resultado correcto de
/// reprocesar algo, y el llamador —el laboratorio admitiendo una orden, el cierre de un
/// encuentro— tiene que poder seguir adelante sin ruido.
/// </param>
public sealed record ChargeCaptureResult(ChargeDto? Charge, bool AlreadyCharged, string? Rejected)
{
    public bool Succeeded => Charge is not null;

    public static ChargeCaptureResult Captured(ChargeDto c) => new(c, false, null);
    public static ChargeCaptureResult Duplicate(ChargeDto c) => new(c, true, null);
    public static ChargeCaptureResult Reject(string reason) => new(null, false, reason);
}

public static class ChargeMapper
{
    public static ChargeDto ToDto(BillingCharge c, string? priceListName = null) =>
        new(c.Id, c.AccountId, c.BillableItemId, c.DescriptionSnapshot, c.Quantity, c.UnitPrice,
            c.PriceSource.ToString(), priceListName, c.DiscountAmount, c.DiscountAuthorizedBy,
            c.TaxRate, c.NetAmount, c.TaxAmount, c.Total, c.Status.ToString(),
            c.SourceKind.ToString(), c.SourceId, c.SourceFhirRef, c.Reason, c.PerformedAt, c.LocationId,
            c.PricePending, c.DiscountPending, c.MinUnitPrice);
}

public sealed record CaptureChargeCommand(
    Guid OrganizationId,
    Guid AccountId,
    Guid BillableItemId,
    ChargeSourceKind SourceKind,
    string SourceId,
    decimal Quantity = 1m,
    Guid? RequestedByUserId = null,
    DateTimeOffset? PerformedAt = null,
    string? PerformerPractitionerId = null,
    string? SourceFhirRef = null,
    string? Reason = null,
    Guid? PayerContractId = null,
    Guid? LocationId = null);

/// <summary>
/// Captura un cargo en una cuenta (FAC-4).
///
/// <para><b>El precio se resuelve una vez y se congela.</b> A partir de acá el cargo no vuelve a
/// mirar el catálogo: subir el precio en el tarifario no puede cambiar lo que ya se le cobró a
/// alguien.</para>
///
/// <para><b>La idempotencia se resuelve en dos capas.</b> Primero una lectura —barata y suficiente
/// para el 99% de los casos— y después el índice único de la base, que es el que decide cuando dos
/// caminos llegan a la vez. Solo la primera capa sería una condición de carrera; solo la segunda
/// haría que un reproceso normal se viera como un error.</para>
/// </summary>
public sealed class CaptureChargeHandler(
    IBillingAccountRepository accounts,
    IBillingCatalogRepository catalog,
    IFiscalRepository fiscal,
    IClinicClock clock,
    ResolveActiveLocationHandler activeLocation)
{
    public async Task<ChargeCaptureResult> HandleAsync(
        CaptureChargeCommand cmd, CancellationToken ct = default)
    {
        var cuenta = await accounts.GetAccountAsync(cmd.OrganizationId, cmd.AccountId, ct);
        if (cuenta is null)
        {
            return ChargeCaptureResult.Reject("La cuenta no existe.");
        }
        if (!cuenta.AcceptsCharges)
        {
            return ChargeCaptureResult.Reject(
                $"La cuenta está en estado '{cuenta.Status}' y no acepta cargos.");
        }

        var item = await catalog.GetItemAsync(cmd.OrganizationId, cmd.BillableItemId, ct);
        if (item is null)
        {
            return ChargeCaptureResult.Reject("El cobrable no existe.");
        }

        // Primera capa: ¿ya se cobró este acto?
        var existente = await accounts.FindLiveChargeBySourceAsync(
            cmd.OrganizationId, cmd.SourceKind, cmd.SourceId, cmd.BillableItemId, ct);
        if (existente is not null)
        {
            return ChargeCaptureResult.Duplicate(ChargeMapper.ToDto(existente));
        }

        // Sede del servicio (FAC-9): la que diga el origen —la orden de laboratorio sabe dónde se
        // admitió— o la sede activa de quien registra el cargo, que es donde está atendiendo. Se
        // resuelve antes del precio porque cada sede puede tener su tarifario.
        var sede = cmd.LocationId
            ?? await activeLocation.HandleAsync(cmd.OrganizationId, cmd.RequestedByUserId, null, ct);

        var today = clock.Today();
        var precio = await catalog.ResolvePriceAsync(item, today, sede, cmd.PayerContractId, ct);

        var tributo = await fiscal.GetTaxCodeAsync(cmd.OrganizationId, item.TaxCodeId, ct);
        if (tributo is null)
        {
            return ChargeCaptureResult.Reject(
                "El tributo del cobrable no existe: no se puede saber si la línea paga impuesto.");
        }

        // Sin precio (D1): el cargo entra —el servicio se prestó— y espera a que alguien fije el
        // precio. No se resuelve contra tarifarios: el precio base es la decisión que falta.
        // Los descuentos no entran acá: se aplican después, desde el catálogo de descuentos, con
        // sus reglas y su autorización (ApplyLineDiscountHandler).
        if (item.PricePending)
        {
            precio = new ResolvedPrice(0m, PriceSource.ItemDefault, null, null, null);
        }

        var cargo = BillingCharge.Capture(
            cmd.OrganizationId, cuenta.Id, item.Id, item.Name,
            cmd.Quantity, precio.Price, precio.Source, tributo.Id, tributo.Rate,
            cmd.SourceKind, cmd.SourceId,
            priceListId: precio.PriceListId,
            component: item.Component,
            performedAt: cmd.PerformedAt,
            performerPractitionerId: cmd.PerformerPractitionerId,
            sourceFhirRef: cmd.SourceFhirRef,
            reason: cmd.Reason,
            locationId: sede,
            pricePending: item.PricePending,
            minUnitPrice: precio.MinPrice);

        // Segunda capa: la base decide si dos caminos llegaron a la vez.
        if (await accounts.TryAddChargeAsync(cargo, ct))
        {
            return ChargeCaptureResult.Captured(ChargeMapper.ToDto(cargo, precio.PriceListName));
        }

        var ganador = await accounts.FindLiveChargeBySourceAsync(
            cmd.OrganizationId, cmd.SourceKind, cmd.SourceId, cmd.BillableItemId, ct);
        return ganador is not null
            ? ChargeCaptureResult.Duplicate(ChargeMapper.ToDto(ganador))
            : ChargeCaptureResult.Reject("No se pudo capturar el cargo.");
    }
}

/// <summary>Qué hace reversar este cargo, para avisarlo antes de confirmar.</summary>
/// <param name="CancelsLabOrder">Es un examen sin muestra: su orden de laboratorio se anula con él.</param>
/// <param name="Message">Lo que se le dice al cajero; null si es un cargo cualquiera.</param>
public sealed record ReversePreviewDto(bool CancelsLabOrder, string? Message);

/// <summary>
/// Reversa un cargo capturado (no facturado).
///
/// <para><b>Si es un examen de laboratorio</b>, la orden va con el cargo: mientras no tenga
/// muestra, reversar el cargo anula también la orden, con el mismo motivo, para que no quede en
/// las colas del laboratorio un examen que nadie va a pagar. Con muestra tomada o resultados solo
/// se reversa el cargo (una cortesía, por ejemplo) y la orden sigue su curso.</para>
/// </summary>
public sealed class ReverseChargeHandler(
    IBillingAccountRepository accounts, IHapiFhirClient hapi, LabOrders.LabOrderCancellation labCancel)
{
    /// <param name="userId">Quién reversa: queda como autor de la anulación de la orden, si la hay.</param>
    public async Task<ChargeDto?> HandleAsync(
        Guid orgId, Guid chargeId, string reason, LocationScope? scope = null,
        Guid? userId = null, CancellationToken ct = default)
    {
        var cargo = await accounts.GetChargeForUpdateAsync(orgId, chargeId, ct);
        if (cargo is null)
        {
            return null;
        }
        scope?.EnsureAllows(cargo.LocationId, "reversar este cargo");

        if (cargo.Status == ChargeStatus.Captured && userId is { } user
            && await OrdenAnulableAsync(orgId, cargo, ct) is { } orden)
        {
            // Anular la orden reversa sus cargos, este incluido.
            await labCancel.CancelOneAsync(orgId, user, orden.Id, reason.Trim(), LabOrders.LabOrderCancellation.FromCashier, ct);
            return ChargeMapper.ToDto(await accounts.GetChargeForUpdateAsync(orgId, chargeId, ct) ?? cargo);
        }

        cargo.Reverse(reason);
        await accounts.UpdateChargeAsync(cargo, ct);
        return ChargeMapper.ToDto(cargo);
    }

    /// <summary>Lo que va a pasar al reversar: el portal lo muestra antes de pedir el motivo.</summary>
    public async Task<ReversePreviewDto?> PreviewAsync(Guid orgId, Guid chargeId, CancellationToken ct = default)
    {
        var cargo = await accounts.GetChargeForUpdateAsync(orgId, chargeId, ct);
        if (cargo is null)
        {
            return null;
        }
        if (cargo.SourceKind != ChargeSourceKind.LabOrder)
        {
            return new ReversePreviewDto(false, null);
        }
        var orden = await hapi.GetLabOrderAsync(cargo.SourceId, $"org-{orgId}", ct);
        if (orden is null || orden.Status is "revoked" or "entered-in-error")
        {
            return new ReversePreviewDto(false, null);
        }
        return await labCancel.BlockerAsync(orgId, orden, ct) is { } bloqueo
            ? new ReversePreviewDto(false, $"{bloqueo} Solo se reversa el cargo: la orden sigue en el laboratorio.")
            : new ReversePreviewDto(true, "Todavía no tiene muestra: al reversar el cargo también se anula la orden de laboratorio.");
    }

    private async Task<LabOrderSnapshot?> OrdenAnulableAsync(Guid orgId, BillingCharge cargo, CancellationToken ct)
    {
        if (cargo.SourceKind != ChargeSourceKind.LabOrder)
        {
            return null;
        }
        var orden = await hapi.GetLabOrderAsync(cargo.SourceId, $"org-{orgId}", ct);
        if (orden is null || orden.Status is "revoked" or "entered-in-error")
        {
            return null;
        }
        return await labCancel.BlockerAsync(orgId, orden, ct) is null ? orden : null;
    }
}
