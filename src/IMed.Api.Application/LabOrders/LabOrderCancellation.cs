using System.Text.Json;
using IMed.Api.Application.Abstractions;
using IMed.Api.Application.LabReception;
using IMed.Api.Domain.Auditing;
using IMed.Api.Domain.Billing.Accounts;
using IMed.Api.Domain.Lab;

namespace IMed.Api.Application.LabOrders;

/// <summary>Anular exámenes de laboratorio que todavía no tienen muestra.</summary>
/// <param name="ServiceRequestIds">Los exámenes (ServiceRequest) a anular; pueden ser de una misma orden.</param>
/// <param name="Reason">Por qué: queda en la orden, en el cargo reversado y en la bitácora.</param>
/// <param name="Origin">Desde dónde: <c>laboratorio</c> o <c>caja</c> (al reversar el cargo).</param>
public sealed record CancelLabOrdersCommand(
    Guid OrganizationId,
    Guid UserId,
    IReadOnlyList<string> ServiceRequestIds,
    string Reason,
    string Origin = LabOrderCancellation.FromLab);

/// <summary>Qué pasó con cada examen.</summary>
/// <param name="Cancelled">Quedó anulado (también si ya lo estaba).</param>
/// <param name="Blocker">Por qué no se anuló: ya tiene muestra o resultados.</param>
/// <param name="Notice">
/// Anulado, pero estaba pagado: la devolución se hace en caja con nota de crédito y queda pendiente
/// en el reporte de excepciones.
/// </param>
public sealed record CancelLabOrderOutcome(
    string ServiceRequestId, string? Display, bool Cancelled, string? Blocker, string? Notice = null);

/// <summary>
/// Anula una orden de laboratorio que el paciente ya no se va a hacer.
///
/// <para><b>Solo sin muestra.</b> Una orden con muestra tomada o recibida, o con resultados, es
/// trabajo hecho: se rechaza la muestra o se corrige el resultado, no se anula.</para>
///
/// <para><b>Pagada o no, se anula.</b> Con cobro antes del servicio el examen casi siempre está
/// pagado cuando el paciente decide no hacérselo, y el laboratorio tiene que poder sacarlo de sus
/// colas. Lo que no hace el laboratorio es devolver el dinero: el cargo facturado queda como está
/// y la devolución (nota de crédito) aparece como pendiente en el reporte de excepciones hasta que
/// la caja la emita.</para>
///
/// <para><b>Nada se borra.</b> La orden queda <c>revoked</c> en FHIR con el motivo en su nota, su
/// admisión (si la tenía) pasa a <see cref="OrderIntakeStatus.Cancelled"/>, su cargo se reversa con el
/// mismo motivo y la bitácora guarda quién lo hizo. Revocada, sale de todas las colas: todas leen
/// solo órdenes activas.</para>
///
/// <para>La orden y su cargo van juntos: anular la orden reversa el cargo, y reversar el cargo en
/// caja anula la orden cuando todavía se puede (<see cref="Billing.ReverseChargeHandler"/>).</para>
/// </summary>
public sealed class LabOrderCancellation(
    IHapiFhirClient hapi,
    ILabOperationsRepository ops,
    IBillingAccountRepository accounts,
    IAppAuditLog audit,
    IClinicClock clock,
    TimeProvider timeProvider)
{
    public const string FromLab = "laboratorio";
    public const string FromCashier = "caja";

    /// <summary>Bitácora de un examen pagado que se anuló: lo lee el reporte de excepciones.</summary>
    public const string PaidCancelledAction = "lab_order_cancelled_paid";

    private static readonly HashSet<string> Anuladas = new(StringComparer.OrdinalIgnoreCase) { "revoked", "entered-in-error" };

    /// <summary>Contenedores cuya muestra ya se empezó a tomar: de ahí en adelante hay muestra.</summary>
    private static readonly HashSet<ContainerStatus> ConMuestra =
    [
        ContainerStatus.CollectionStarted, ContainerStatus.Collected, ContainerStatus.Received,
        ContainerStatus.Rejected, ContainerStatus.Stored,
    ];

    public async Task<IReadOnlyList<CancelLabOrderOutcome>> HandleAsync(CancelLabOrdersCommand cmd, CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(cmd.Reason))
        {
            throw new ArgumentException("Indicá por qué se anula.", nameof(cmd));
        }
        var ids = cmd.ServiceRequestIds.Where(id => !string.IsNullOrWhiteSpace(id)).Select(id => id.Trim()).Distinct().ToList();
        if (ids.Count == 0)
        {
            throw new ArgumentException("Elegí al menos un examen.", nameof(cmd));
        }

        var resultado = new List<CancelLabOrderOutcome>();
        foreach (var id in ids)
        {
            resultado.Add(await CancelOneAsync(cmd.OrganizationId, cmd.UserId, id, cmd.Reason.Trim(), cmd.Origin, ct));
        }
        return resultado;
    }

    /// <summary>
    /// Por qué no se puede anular esta orden, o null si se puede. Lo usa también la caja para
    /// avisar, antes de reversar, si la orden se anula con el cargo.
    /// </summary>
    public async Task<string?> BlockerAsync(Guid orgId, LabOrderSnapshot orden, CancellationToken ct = default)
    {
        if (Anuladas.Contains(orden.Status))
        {
            return null;
        }
        if (string.Equals(orden.Status, "completed", StringComparison.OrdinalIgnoreCase))
        {
            return "Ya tiene resultados.";
        }

        var admision = await ops.GetIntakeByServiceRequestAsync(orgId, orden.Id, ct);
        if (admision is not null
            && (admision.SpecimenFhirId is not null || admision.ReportFhirId is not null
                || admision.Status is OrderIntakeStatus.Received or OrderIntakeStatus.Completed or OrderIntakeStatus.Rejected))
        {
            return "Ya se recibió la muestra.";
        }

        if (orden.Requisition is { } req
            && await ops.GetCollectionPlanByRequisitionAsync(orgId, req, ct) is { } plan
            && plan.Containers.Any(c => ConMuestra.Contains(c.Status) && c.Items.Any(i => i.ServiceRequestFhirId == orden.Id)))
        {
            return "Ya se tomó la muestra.";
        }
        return null;
    }

    /// <summary>Anula un examen si se puede; si no, dice por qué.</summary>
    public async Task<CancelLabOrderOutcome> CancelOneAsync(
        Guid orgId, Guid userId, string serviceRequestId, string reason, string origin, CancellationToken ct = default)
    {
        var particion = LabRouting.PartitionOf(orgId);
        var orden = await hapi.GetLabOrderAsync(serviceRequestId, particion, ct);
        if (orden is null)
        {
            return new CancelLabOrderOutcome(serviceRequestId, null, false, "La orden no existe.");
        }
        var nombre = orden.CodeText ?? orden.CodeDisplay ?? orden.LoincCode ?? orden.LocalCode;
        if (Anuladas.Contains(orden.Status))
        {
            return new CancelLabOrderOutcome(orden.Id, nombre, true, null);
        }
        if (await BlockerAsync(orgId, orden, ct) is { } bloqueo)
        {
            return new CancelLabOrderOutcome(orden.Id, nombre, false, bloqueo);
        }

        // Primero la orden: si esto falla no se tocó nada. Si lo que sigue fallara, la orden ya
        // revocada vuelve a reversar su cargo por la reconciliación del cobro.
        var nota = $"Anulada ({clock.Today():yyyy-MM-dd}, {origin}): {reason}";
        await hapi.UpdateLabOrderAsync(orden.Id, new UpsertLabOrderRequest(
            PartitionName: particion,
            PatientFhirId: orden.PatientFhirId,
            EncounterFhirId: orden.EncounterFhirId,
            RequesterPractitionerId: orden.RequesterPractitionerId,
            Status: "revoked",
            Intent: orden.Intent,
            LoincCode: orden.LoincCode,
            CodeDisplay: orden.CodeDisplay,
            CodeText: nombre ?? "Estudio de laboratorio",
            Priority: orden.Priority,
            OccurrenceDateTime: orden.OccurrenceDateTime,
            ReasonText: orden.ReasonText,
            Note: string.IsNullOrWhiteSpace(orden.Note) ? nota : $"{orden.Note}\n{nota}",
            Requisition: orden.Requisition,
            LocalCode: orden.LocalCode,
            LocalSystem: orden.LocalSystem,
            AuthoredOn: orden.AuthoredOn), ct);

        if (await ops.GetIntakeByServiceRequestAsync(orgId, orden.Id, ct) is { } admision)
        {
            admision.MarkCancelled(reason, userId, timeProvider);
            await ops.UpdateIntakeAsync(admision, ct);
        }

        var reversados = new List<Guid>();
        var pagados = new List<BillingCharge>();
        foreach (var cargo in await accounts.ListLiveChargesBySourceForUpdateAsync(orgId, ChargeSourceKind.LabOrder, orden.Id, ct))
        {
            if (cargo.Status == ChargeStatus.Invoiced)
            {
                pagados.Add(cargo);
                continue;
            }
            cargo.Reverse($"Orden de laboratorio anulada: {reason}", timeProvider);
            await accounts.UpdateChargeAsync(cargo, ct);
            reversados.Add(cargo.Id);
        }

        // Lo pagado no se toca: se devuelve con nota de crédito. Una entrada por cargo, para que el
        // reporte de excepciones lo muestre como pendiente hasta que exista la nota.
        foreach (var cargo in pagados)
        {
            await audit.RecordAsync(AppAuditLogEntry.Create(
                category: "lab",
                action: PaidCancelledAction,
                severity: AuditSeverity.Warning,
                actorUserId: userId,
                organizationId: orgId,
                target: $"BillingCharge:{cargo.Id}",
                payloadJson: JsonSerializer.Serialize(new { reason, origin, serviceRequestId = orden.Id, exam = nombre }),
                timeProvider: timeProvider), ct);
        }

        await audit.RecordAsync(AppAuditLogEntry.Create(
            category: "lab",
            action: "lab_order_cancelled",
            severity: AuditSeverity.Info,
            actorUserId: userId,
            organizationId: orgId,
            target: $"ServiceRequest:{orden.Id}",
            payloadJson: JsonSerializer.Serialize(new
            {
                reason,
                origin,
                requisition = orden.Requisition,
                exam = nombre,
                patient = orden.PatientFhirId,
                chargesReversed = reversados,
                chargesPaid = pagados.Select(c => c.Id),
            }),
            timeProvider: timeProvider), ct);

        return new CancelLabOrderOutcome(orden.Id, nombre, true, null, pagados.Count > 0
            ? "Estaba pagado: la devolución se hace en caja con nota de crédito (queda pendiente en el reporte de excepciones)."
            : null);
    }
}
