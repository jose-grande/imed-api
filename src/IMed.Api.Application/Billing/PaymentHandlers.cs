using IMed.Api.Application.Authorization;
using IMed.Api.Application.Abstractions;
using IMed.Api.Domain.Billing.Cash;
using IMed.Api.Domain.Billing.Invoicing;

namespace IMed.Api.Application.Billing;

public sealed record PaymentAllocationDto(Guid InvoiceId, decimal Amount);

public sealed record PaymentDto(
    Guid Id,
    Guid PartyId,
    string Method,
    decimal Amount,
    string? Reference,
    Guid CashSessionId,
    DateTimeOffset ReceivedAt,
    string Status,
    decimal AllocatedAmount,
    decimal ChangeDue,
    IReadOnlyList<PaymentAllocationDto> Allocations,
    Guid? TerminalId = null);

/// <summary>Una porción del cobro: qué método y cuánto. Es lo que permite el pago mixto.</summary>
/// <param name="TerminalId">POS (tarjeta) o cuenta bancaria (transferencia) que recibió el pago.
/// Obligatorio si la sede de la caja tiene alguno activo de ese tipo: ver <see cref="PaymentTerminalRule"/>.</param>
public sealed record TenderLine(string Method, decimal Amount, string? Reference, Guid? TerminalId = null);

public sealed record ReceivePaymentCommand(
    Guid OrganizationId,
    Guid SessionId,
    Guid PartyId,
    Guid ReceivedBy,
    IReadOnlyList<Guid> InvoiceIds,
    IReadOnlyList<TenderLine> Tenders);

public sealed record ReceivePaymentResult(
    IReadOnlyList<PaymentDto> Payments,
    decimal Applied,
    decimal ChangeDue,
    string? Code,
    string? Message)
{
    public bool Succeeded => Code is null;

    public static ReceivePaymentResult Reject(string code, string message) =>
        new([], 0m, 0m, code, message);
}

/// <summary>
/// Cobra una o varias facturas con uno o varios métodos (FAC-6).
///
/// <para><b>Multi-método es requisito, no lujo.</b> "Parte en efectivo, parte con tarjeta" es lo
/// normal cuando el paciente no llega al total con lo que trae. Cada porción es un
/// <see cref="Payment"/> propio —tienen referencias distintas y concilian por separado— y todas
/// se aplican al mismo conjunto de facturas.</para>
///
/// <para><b>El vuelto sale solo del efectivo.</b> De una tarjeta no se devuelve dinero: si el
/// total tendido supera lo aplicado y no hubo efectivo, es un error de captura y se rechaza en
/// vez de generar un vuelto que la caja no puede dar.</para>
/// </summary>
public sealed class ReceivePaymentHandler(
    ICashRepository cash,
    IInvoiceRepository invoices,
    IFiscalRepository fiscal,
    ILocationRepository locations,
    ILegalEntityRepository legalEntities,
    IPaymentTerminalRepository terminals)
{
    /// <summary>
    /// Razón social de una factura anterior a FAC-9, que no la guarda: la de la sede de su
    /// documento fiscal.
    /// </summary>
    private async Task<Guid?> RazonDeLaFacturaAsync(Guid orgId, Invoice factura, CancellationToken ct)
    {
        var documento = await invoices.GetFiscalDocumentAsync(orgId, factura.Id, ct);
        if (documento?.LegalEntityId is { } congelada)
        {
            return congelada;
        }
        return documento is null ? null : (await locations.GetAsync(orgId, documento.LocationId, ct))?.LegalEntityId;
    }

    public async Task<ReceivePaymentResult> HandleAsync(
        ReceivePaymentCommand cmd, CancellationToken ct = default)
    {
        var turno = await cash.GetSessionAsync(cmd.OrganizationId, cmd.SessionId, ct);
        if (turno is null)
        {
            return ReceivePaymentResult.Reject("turno_inexistente", "El turno no existe.");
        }
        if (!turno.IsOpen)
        {
            return ReceivePaymentResult.Reject(
                "turno_cerrado", "El turno está cerrado: abrí uno nuevo para cobrar.");
        }
        if (cmd.Tenders.Count == 0)
        {
            return ReceivePaymentResult.Reject("sin_pago", "No se recibió ningún pago.");
        }

        // ── Facturas a cobrar, leídas para modificar el saldo ──
        var facturas = new List<Invoice>();
        foreach (var id in cmd.InvoiceIds.Distinct())
        {
            var (f, _) = await invoices.GetForUpdateAsync(cmd.OrganizationId, id, ct);
            if (f is null)
            {
                return ReceivePaymentResult.Reject("factura_inexistente", $"La factura {id} no existe.");
            }
            if (f.Status is InvoiceStatus.Voided or InvoiceStatus.Draft)
            {
                return ReceivePaymentResult.Reject(
                    "factura_no_cobrable", $"Una factura en estado '{f.Status}' no se cobra.");
            }
            if (f.Balance <= 0)
            {
                return ReceivePaymentResult.Reject(
                    "factura_saldada", "Esa factura ya está pagada.");
            }
            facturas.Add(f);
        }

        if (facturas.Count == 0)
        {
            return ReceivePaymentResult.Reject("sin_facturas", "No se indicó qué cobrar.");
        }

        // ── La caja cobra solo lo de su razón social (FAC-9, D5) ──
        // El dinero entra al arqueo de esta caja y a los libros de su razón social. Cobrar acá
        // una factura de otra persona jurídica dejaría a las dos descuadradas. Dentro de la misma
        // razón social sí se cobra lo emitido en otra sucursal: es el mismo contribuyente.
        var caja = await fiscal.GetCashPointAsync(cmd.OrganizationId, turno.CashPointId, ct);
        var sedeCaja = caja is null ? null : await locations.GetAsync(cmd.OrganizationId, caja.LocationId, ct);
        if (sedeCaja is not null)
        {
            foreach (var f in facturas)
            {
                var emisora = f.LegalEntityId ?? await RazonDeLaFacturaAsync(cmd.OrganizationId, f, ct);
                if (emisora is { } razonFactura && razonFactura != sedeCaja.LegalEntityId)
                {
                    var nombre = (await legalEntities.GetAsync(cmd.OrganizationId, razonFactura, ct))?.LegalName
                        ?? "otra razón social";
                    return ReceivePaymentResult.Reject(
                        "factura_de_otro_emisor",
                        $"La factura es de {nombre}: se cobra en una caja de esa razón social.");
                }
            }
        }

        // ── POS o cuenta de cada pago que no es efectivo (cierre por banco) ──
        var terminalesDeLaSede = caja is null
            ? []
            : (await terminals.ListAsync(cmd.OrganizationId, caja.LocationId, ct)).Where(t => t.Active).ToList();
        foreach (var t in cmd.Tenders)
        {
            if (PaymentTerminalRule.Check(ParseMethod(t.Method), t.TerminalId, terminalesDeLaSede) is { } rechazo)
            {
                return ReceivePaymentResult.Reject(rechazo.Code, rechazo.Message);
            }
        }

        var porCobrar = facturas.Sum(f => f.Balance);
        var tendido = cmd.Tenders.Sum(t => t.Amount);

        if (tendido <= 0)
        {
            return ReceivePaymentResult.Reject("sin_pago", "El monto recibido tiene que ser positivo.");
        }

        var efectivoTendido = cmd.Tenders
            .Where(t => ParseMethod(t.Method) == PaymentMethod.Cash)
            .Sum(t => t.Amount);

        var vuelto = Math.Round(Math.Max(0, tendido - porCobrar), 2, MidpointRounding.AwayFromZero);

        // De una tarjeta no se devuelve efectivo. Si sobra y no hubo efectivo, alguien tecleó mal
        // el monto — y confirmarlo dejaría a la caja debiendo un vuelto que no puede dar.
        if (vuelto > efectivoTendido)
        {
            return ReceivePaymentResult.Reject(
                "vuelto_sin_efectivo",
                $"Sobran L {vuelto:N2} y no hay efectivo suficiente para devolverlos. "
                + "Revisá los montos: de una tarjeta no se da vuelto.");
        }

        // ── Repartir lo tendido entre las facturas, en orden ──
        // El efectivo se aplica último para que el vuelto salga de él: si se aplicara primero,
        // el sobrante quedaría en la tarjeta y no se podría devolver.
        var ordenados = cmd.Tenders
            .OrderBy(t => ParseMethod(t.Method) == PaymentMethod.Cash ? 1 : 0)
            .ToList();

        var pendientes = facturas.ToDictionary(f => f.Id, f => f.Balance);
        var resultado = new List<PaymentDto>();
        var aplicadoTotal = 0m;
        var vueltoTotal = 0m;

        foreach (var tender in ordenados)
        {
            var metodo = ParseMethod(tender.Method);
            Payment pago;
            try
            {
                pago = Payment.Receive(
                    cmd.OrganizationId, cmd.PartyId, cmd.SessionId, metodo,
                    tender.Amount, cmd.ReceivedBy, tender.Reference, terminalId: tender.TerminalId);
            }
            catch (ArgumentException ex)
            {
                return ReceivePaymentResult.Reject("solicitud_invalida", ex.Message);
            }

            var disponible = tender.Amount;
            foreach (var f in facturas)
            {
                if (disponible <= 0)
                {
                    break;
                }
                var falta = pendientes[f.Id];
                if (falta <= 0)
                {
                    continue;
                }

                var aplicar = Math.Min(disponible, falta);
                pago.Allocate(PaymentAllocation.Create(
                    cmd.OrganizationId, pago.Id, f.Id, aplicar));
                f.ApplyPayment(aplicar);

                pendientes[f.Id] = falta - aplicar;
                disponible -= aplicar;
                aplicadoTotal += aplicar;
            }

            vueltoTotal += pago.ChangeDue;
            await cash.SavePaymentAsync(pago, facturas, ct);
            resultado.Add(ToDto(pago));
        }

        return new ReceivePaymentResult(
            resultado,
            Math.Round(aplicadoTotal, 2, MidpointRounding.AwayFromZero),
            Math.Round(vueltoTotal, 2, MidpointRounding.AwayFromZero),
            null, null);
    }

    private static PaymentMethod ParseMethod(string? method) =>
        Enum.TryParse<PaymentMethod>(method, ignoreCase: true, out var m) ? m : PaymentMethod.Cash;

    internal static PaymentDto ToDto(Payment p) =>
        new(p.Id, p.PartyId, p.Method.ToString(), p.Amount, p.Reference, p.CashSessionId,
            p.ReceivedAt, p.Status.ToString(), p.AllocatedAmount, p.ChangeDue,
            p.Allocations.Select(a => new PaymentAllocationDto(a.InvoiceId, a.Amount)).ToList(), p.TerminalId);
}

/// <summary>Cobros de un turno, o por qué no se pueden ver.</summary>
public sealed record SessionPaymentsResult(IReadOnlyList<PaymentDto>? Payments, bool NotFound, bool Forbidden)
{
    public static SessionPaymentsResult Ok(IReadOnlyList<PaymentDto> pagos) => new(pagos, false, false);
    public static readonly SessionPaymentsResult Missing = new(null, true, false);
    public static readonly SessionPaymentsResult Denied = new(null, false, true);
}

/// <summary>
/// Cobros de un turno, uno por uno.
///
/// <para><b>Con el turno abierto solo los ve quien supervisa la facturación.</b> La lista incluye
/// el efectivo: sumarla da el esperado, y el arqueo es a ciegas. El cajero ve lo que necesita para
/// cerrar en <see cref="GetSessionTenderSummaryHandler"/>, que oculta el efectivo hasta el cierre.
/// Con el turno cerrado ya no hay nada que proteger.</para>
/// </summary>
public sealed class ListSessionPaymentsHandler(ICashRepository cash, IFiscalRepository fiscal)
{
    /// <param name="supervision">
    /// Dónde supervisa quien pregunta (<c>billing.supervise</c>): ve los cobros de un turno abierto
    /// solo si la caja es de una de esas sedes.
    /// </param>
    public async Task<SessionPaymentsResult> HandleAsync(
        Guid orgId, Guid sessionId, LocationScope supervision, CancellationToken ct = default)
    {
        var turno = await cash.GetSessionAsync(orgId, sessionId, ct);
        if (turno is null)
        {
            return SessionPaymentsResult.Missing;
        }
        if (turno.IsOpen)
        {
            var caja = await fiscal.GetCashPointAsync(orgId, turno.CashPointId, ct);
            if (!supervision.Allows(caja?.LocationId))
            {
                return SessionPaymentsResult.Denied;
            }
        }
        var pagos = await cash.ListPaymentsAsync(orgId, sessionId, ct);
        return SessionPaymentsResult.Ok(pagos.Select(ReceivePaymentHandler.ToDto).ToList());
    }
}
