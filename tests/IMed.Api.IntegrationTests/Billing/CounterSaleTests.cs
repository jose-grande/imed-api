using FluentAssertions;
using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Billing;
using IMed.Api.Application.LabOrders;
using IMed.Api.Application.LabReception;
using IMed.Api.Application.Patients;
using IMed.Api.Domain.Billing.Accounts;
using IMed.Api.Infrastructure.Persistence;
using IMed.Api.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IMed.Api.IntegrationTests.Billing;

/// <summary>
/// Vender en la Caja (UX-Cobro-Anticipado F2): el cajero cobra exámenes y procedimientos antes del
/// servicio, sin ir al módulo de laboratorio. La venta crea la orden externa por el mismo camino que
/// la recepción, así que el laboratorio la recibe y nada se cobra dos veces.
/// </summary>
[Collection(ImedApiCollection.Name)]
public sealed class CounterSaleTests(ImedApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record Escenario(Guid OrgId, Guid UserId, ExternalOrderExam Hemograma, Guid Curacion, Guid ExamenComoCobrable);

    /// <summary>Hemograma a L 350 (panel del catálogo) y curación a L 150 (procedimiento), con caja abierta.</summary>
    private async Task<Escenario> ArrangeAsync()
    {
        var orgId = Guid.NewGuid();
        var userId = Guid.NewGuid();
        await fixture.ProvisionLabCatalogAsync(orgId);

        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();
        var sede = TestSedes.Create(db, orgId, "CENTRAL", "Sede central", isDefault: true);
        sede.SetFiscalEstablishmentCode("001");
        db.OrganizationLocations.Add(sede);
        await db.SaveChangesAsync();

        var setup = await sp.GetRequiredService<ProvisionFiscalRegimeHandler>()
            .HandleAsync(orgId, "HN_SAR_CAI", "08019999123456", "Clínica de Prueba");
        var exento = setup.TaxCodes.First(t => t.Code == "EXENTO").Id;
        var factura = setup.DocumentTypes.First(t => t.Code == "factura").Id;
        await sp.GetRequiredService<RegisterFiscalAuthorizationHandler>().HandleAsync(
            new RegisterFiscalAuthorizationCommand(orgId, sede.Id, factura, "CAI-VTA", "002", 1, 500, new DateOnly(2027, 12, 31)));
        var caja = await sp.GetRequiredService<CreateCashPointHandler>().HandleAsync(
            new CreateCashPointCommand(orgId, sede.Id, "CAJA1", "Caja 1", "002", "Services", false, null));
        (await sp.GetRequiredService<OpenCashSessionHandler>().HandleAsync(orgId, caja.Id, userId, 0m, anyLocation: true))
            .Succeeded.Should().BeTrue();

        var panel = (await sp.GetRequiredService<ILabCatalogRepository>().ListPanelsAsync(orgId)).First(x => x.Code == "CBC");
        var cobrableCbc = await sp.GetRequiredService<IBillingCatalogRepository>().FindAnyByLabAsync(orgId, null, panel.Id);
        await sp.GetRequiredService<UpdateBillableItemHandler>().HandleAsync(new UpdateBillableItemCommand(
            orgId, cobrableCbc!.Id, "Hemograma completo", exento, 350m, "Prepaid", Active: true));

        var curacion = await sp.GetRequiredService<CreateBillableItemHandler>().HandleAsync(new CreateBillableItemCommand(
            orgId, "CUR", "Curación simple", "Service", exento, 150m, "Either", "Global", null, null, null));

        var hemograma = new ExternalOrderExam(panel.LoincCode, panel.Code, LabOrderCodeSystems.Panel, panel.Name, panel.Name);
        return new Escenario(orgId, userId, hemograma, curacion.Id, cobrableCbc.Id);
    }

    private async Task<T> ConAsync<T>(Func<CounterSaleHandler, Task<T>> f)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await f(scope.ServiceProvider.GetRequiredService<CounterSaleHandler>());
    }

    [Fact]
    public async Task ElBuscador_traeExamenesPanelesYProcedimientos_conSuPrecio_yNoLasConsultas()
    {
        // El cajero no tiene permisos de laboratorio: el buscador de la venta es propio.
        var e = await ArrangeAsync();

        var hemo = await ConAsync(h => h.SearchAsync(e.OrgId, "hemograma"));
        var panel = hemo.Should().ContainSingle(x => x.Kind == "panel").Subject;
        panel.UnitPrice.Should().Be(350m);
        panel.Exam!.LocalSystem.Should().Be(LabOrderCodeSystems.Panel);

        var cur = await ConAsync(h => h.SearchAsync(e.OrgId, "curaci"));
        cur.Should().ContainSingle(x => x.Kind == "procedure").Which.UnitPrice.Should().Be(150m);

        (await ConAsync(h => h.SearchAsync(e.OrgId, "h"))).Should().BeEmpty("con menos de dos letras no se busca");
    }

    [Fact]
    public async Task LaCotizacion_daElPrecioDeCadaLinea_sinCrearNada()
    {
        var e = await ArrangeAsync();
        var ordenesAntes = fixture.Hapi.ServiceRequestCount;

        var q = await ConAsync(h => h.QuoteAsync(e.OrgId, [e.Hemograma], [new CounterSaleProcedure(e.Curacion, 2)]));

        q.Lines.Select(l => (l.Kind, l.Total)).Should().Equal(("panel", 350m), ("procedure", 300m));
        q.Total.Should().Be(650m);
        q.CanSell.Should().BeTrue();
        q.AnyPricePending.Should().BeFalse();
        fixture.Hapi.ServiceRequestCount.Should().Be(ordenesAntes, "cotizar no crea la orden");
    }

    [Fact]
    public async Task Vender_creaLaOrdenAdmitida_cargaTodoEnSuCuenta_yLaCajaLaCobra()
    {
        var e = await ArrangeAsync();

        var venta = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-vta-1", "María Zelaya", [e.Hemograma], [new CounterSaleProcedure(e.Curacion)])));

        venta.Requisition.Should().NotBeNullOrEmpty("los exámenes van por una orden de laboratorio");
        venta.ServiceRequestIds.Should().ContainSingle();

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var cuenta = await sp.GetRequiredService<IBillingAccountRepository>().GetAccountAsync(e.OrgId, venta.AccountId);
            cuenta!.Origin.Should().Be(BillingAccountOrigin.LabOrder, "es la cuenta de la orden, como en la recepción");
            cuenta.OriginRef.Should().Be(venta.Requisition);
            var cargos = await sp.GetRequiredService<IBillingAccountRepository>().ListChargesAsync(e.OrgId, venta.AccountId);
            cargos.Should().HaveCount(2, "el hemograma (al admitir) y la curación");
            cargos.Where(c => c.SourceKind == ChargeSourceKind.LabOrder).Should().ContainSingle(
                "el examen lo cobra la admisión de la orden, una sola vez");
        }

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var cobro = await scope.ServiceProvider.GetRequiredService<AccountCheckoutHandler>().CheckoutAsync(
                e.OrgId, e.UserId, venta.AccountId, new AccountCheckoutInput(null, null, [new TenderLine("Cash", 500m, null)]));
            cobro!.Invoice!.GrandTotal.Should().Be(500m);
            cobro.Payment!.Succeeded.Should().BeTrue(cobro.Payment.Message);
        }

        // El laboratorio la recibe pagada: la puerta de prepago la autoriza.
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var orden = (await sp.GetRequiredService<IHapiFhirClient>()
                .SearchLabOrdersByRequisitionAsync(venta.Requisition!, $"org-{e.OrgId}")).Single();
            (await sp.GetRequiredService<IServiceGate>().EvaluateAsync(e.OrgId, orden.Id, "routine"))
                .Verdict.Should().Be("Authorized");
        }
    }

    [Fact]
    public async Task AgregarAUnCobro_cargaElExamenEnEsaCuenta_ySaleEnUnaSolaFactura()
    {
        // El paciente debía una curación y, ya en caja, decide hacerse el hemograma opcional. El
        // examen va al laboratorio como orden, pero su cargo entra en la cuenta que se está
        // cobrando: una cuenta, un cobro, una factura.
        var e = await ArrangeAsync();
        var debia = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-junto", "Rosa Funes", null, [new CounterSaleProcedure(e.Curacion)])));
        var agregado = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-junto", "Rosa Funes", [e.Hemograma], null, IntoAccountId: debia.AccountId)));

        agregado.AccountId.Should().Be(debia.AccountId);
        agregado.Requisition.Should().NotBeNullOrEmpty("el laboratorio igual recibe su orden");

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var repo = sp.GetRequiredService<IBillingAccountRepository>();
            (await repo.ListChargesAsync(e.OrgId, debia.AccountId)).Should().HaveCount(2);
            (await repo.FindByOriginAsync(e.OrgId, BillingAccountOrigin.LabOrder, agregado.Requisition!))
                .Should().BeNull("la orden no abrió una cuenta propia");

            // La recepción del laboratorio no la cobra aparte: dice que va en caja.
            var recepcion = await sp.GetRequiredService<LabOrderCheckoutHandler>()
                .GetAsync(e.OrgId, e.UserId, agregado.Requisition!);
            recepcion!.FromConsultation.Should().BeTrue();
            recepcion.InvoiceBlocker.Should().Contain("se agregó en caja");

            var cobro = await sp.GetRequiredService<AccountCheckoutHandler>().CheckoutAsync(
                e.OrgId, e.UserId, debia.AccountId, new AccountCheckoutInput(null, null, [new TenderLine("Cash", 500m, null)]));
            cobro!.Invoice!.Lines.Should().HaveCount(2, "una sola factura con la curación y el hemograma");
            cobro.Payment!.Succeeded.Should().BeTrue(cobro.Payment.Message);
        }

        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var orden = (await sp.GetRequiredService<IHapiFhirClient>()
                .SearchLabOrdersByRequisitionAsync(agregado.Requisition!, $"org-{e.OrgId}")).Single();
            (await sp.GetRequiredService<IServiceGate>().EvaluateAsync(e.OrgId, orden.Id, "routine"))
                .Verdict.Should().Be("Authorized", "el laboratorio la ve pagada");
        }
    }

    [Fact]
    public async Task AgregarALaCuentaDeOtroPaciente_seRechaza_sinCrearLaOrden()
    {
        var e = await ArrangeAsync();
        var ajena = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-b", "Beto", null, [new CounterSaleProcedure(e.Curacion)])));
        var ordenesAntes = fixture.Hapi.ServiceRequestCount;

        var agregar = () => ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-a", "Ana", [e.Hemograma], null, IntoAccountId: ajena.AccountId)));

        await agregar.Should().ThrowAsync<ArgumentException>().WithMessage("*otro paciente*");
        fixture.Hapi.ServiceRequestCount.Should().Be(ordenesAntes, "no queda una orden suelta en el laboratorio");
    }

    [Fact]
    public async Task SoloProcedimientos_vanALaCuentaCorrienteDelPaciente()
    {
        var e = await ArrangeAsync();
        var ordenesAntes = fixture.Hapi.ServiceRequestCount;

        var venta = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-vta-2", "José Martínez", null, [new CounterSaleProcedure(e.Curacion)])));

        venta.Requisition.Should().BeNull();
        using var scope = fixture.Factory.Services.CreateScope();
        var cuenta = await scope.ServiceProvider.GetRequiredService<IBillingAccountRepository>().GetAccountAsync(e.OrgId, venta.AccountId);
        cuenta!.Kind.Should().Be(BillingAccountKind.Running);
        fixture.Hapi.ServiceRequestCount.Should().Be(ordenesAntes, "sin exámenes no hay orden de laboratorio");
    }

    [Fact]
    public async Task DosVentasDelMismoPaciente_usanLaMismaCuentaCorriente()
    {
        // Queja de un cliente: cada venta u orden de servicio abría otra cuenta corriente y el
        // paciente terminaba con varias, repetido en la cola de la Caja.
        var e = await ArrangeAsync();
        var procedimiento = new CounterSaleProcedure(e.Curacion);

        var primera = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-vta-3", "Ana López", null, [procedimiento])));
        var segunda = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-vta-3", "Ana López", null, [procedimiento])));
        var deOtro = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-vta-4", "Luis Mejía", null, [procedimiento])));

        segunda.AccountId.Should().Be(primera.AccountId);
        deOtro.AccountId.Should().NotBe(primera.AccountId, "cada paciente tiene la suya");
    }

    [Fact]
    public async Task CerradaLaCuentaCorriente_laSiguienteVentaAbreOtra()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var abrir = sp.GetRequiredService<OpenAccountHandler>();

        var corriente = await abrir.HandleAsync(new OpenAccountCommand(e.OrgId, null, "pat-vta-5", "Rosa Díaz", null, "Running"));
        (await abrir.HandleAsync(new OpenAccountCommand(e.OrgId, null, "pat-vta-5", "Rosa Díaz", null, "Running")))
            .Id.Should().Be(corriente.Id, "\"Nueva cuenta → Corriente\" y la Orden de servicio usan la que ya tiene");
        (await abrir.HandleAsync(new OpenAccountCommand(e.OrgId, null, "pat-vta-5", "Rosa Díaz", null, "Episode")))
            .Id.Should().NotBe(corriente.Id, "una cuenta de episodio sigue siendo aparte");

        using (var cierre = fixture.Factory.Services.CreateScope())
        {
            await cierre.ServiceProvider.GetRequiredService<CloseAccountHandler>().HandleAsync(e.OrgId, corriente.Id);
        }
        using var despues = fixture.Factory.Services.CreateScope();
        (await despues.ServiceProvider.GetRequiredService<OpenAccountHandler>().HandleAsync(new OpenAccountCommand(e.OrgId, null, "pat-vta-5", "Rosa Díaz", null, "Running")))
            .Id.Should().NotBe(corriente.Id, "una cuenta cerrada no recibe cargos nuevos");
    }

    [Fact]
    public async Task UnExamenComoProcedimiento_seRechaza_antesDeCrearLaOrden()
    {
        // Cargarlo como procedimiento lo cobraría sin que el laboratorio se entere.
        var e = await ArrangeAsync();
        var ordenesAntes = fixture.Hapi.ServiceRequestCount;

        var vender = () => ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(
            "pat-vta-3", "Ana", [e.Hemograma], [new CounterSaleProcedure(e.ExamenComoCobrable)])));

        await vender.Should().ThrowAsync<ArgumentException>().WithMessage("*es un examen*");
        fixture.Hapi.ServiceRequestCount.Should().Be(ordenesAntes, "se valida antes de crear nada en el laboratorio");
    }

    [Fact]
    public async Task SinPacienteOSinNada_noSeVende()
    {
        var e = await ArrangeAsync();

        await FluentActions.Invoking(() => ConAsync(h => h.CreateAsync(e.OrgId, e.UserId,
                new CounterSaleInput(" ", null, [e.Hemograma], null))))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*paciente*");
        await FluentActions.Invoking(() => ConAsync(h => h.CreateAsync(e.OrgId, e.UserId,
                new CounterSaleInput("pat-vta-4", "Ana", [], []))))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*al menos*");
    }

    [Fact]
    public async Task ElAltaRapida_creaElPaciente_yNoLoDuplica()
    {
        // D6: identidad, nombre y fecha de nacimiento obligatorios; la misma identidad devuelve al mismo paciente.
        var orgId = Guid.NewGuid();
        using var scope = fixture.Factory.Services.CreateScope();
        var alta = scope.ServiceProvider.GetRequiredService<QuickRegisterPatientHandler>();
        QuickRegisterPatientCommand Comando(string identidad, string nombres = "María José", DateOnly? nacimiento = null) =>
            new(orgId, "HN", "IdentidadNacional", identidad, nombres, "Zelaya Pérez", nacimiento ?? new DateOnly(1990, 5, 12));

        var primera = await alta.HandleAsync(Comando("0801-1990-12345"));
        primera.Created.Should().BeTrue();
        primera.DisplayName.Should().Be("María José Zelaya Pérez");

        var otraVez = await alta.HandleAsync(Comando("0801199012345", nombres: "Otra Persona"));
        otraVez.Created.Should().BeFalse("la misma identidad, escrita sin guiones, es el mismo paciente");
        otraVez.PatientFhirId.Should().Be(primera.PatientFhirId);
        otraVez.DisplayName.Should().Be("María José Zelaya Pérez", "se devuelve el nombre registrado, no el escrito");

        await FluentActions.Invoking(() => alta.HandleAsync(Comando("123")))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*Identidad*");
        await FluentActions.Invoking(() => alta.HandleAsync(Comando("0801-1990-54321", nombres: " ")))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*nombres*");
        await FluentActions.Invoking(() => alta.HandleAsync(Comando("0801-1990-54321", nacimiento: new DateOnly(2999, 1, 1))))
            .Should().ThrowAsync<ArgumentException>().WithMessage("*nacimiento*");
    }

    // ── Anular órdenes de laboratorio ───────────────────────────────────────────

    private async Task<(CounterSaleResult Venta, string Orden)> VentaDeHemogramaAsync(Escenario e, string paciente)
    {
        var venta = await ConAsync(h => h.CreateAsync(e.OrgId, e.UserId, new CounterSaleInput(paciente, "Paciente", [e.Hemograma], null)));
        return (venta, venta.ServiceRequestIds.Single());
    }

    private async Task<IReadOnlyList<CancelLabOrderOutcome>> AnularAsync(Escenario e, string orden, string motivo = "El paciente ya no se lo hace")
    {
        using var scope = fixture.Factory.Services.CreateScope();
        return await scope.ServiceProvider.GetRequiredService<LabOrderCancellation>()
            .HandleAsync(new CancelLabOrdersCommand(e.OrgId, e.UserId, [orden], motivo));
    }

    private async Task<(string Estado, ChargeStatus Cargo)> EstadoAsync(Escenario e, CounterSaleResult venta, string orden)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var sr = await sp.GetRequiredService<IHapiFhirClient>().GetLabOrderAsync(orden, $"org-{e.OrgId}");
        var cargo = (await sp.GetRequiredService<IBillingAccountRepository>().ListChargesAsync(e.OrgId, venta.AccountId)).Single();
        return (sr!.Status, cargo.Status);
    }

    [Fact]
    public async Task AnularUnaOrdenSinMuestra_laRevoca_yReversaSuCargo()
    {
        var e = await ArrangeAsync();
        var (venta, orden) = await VentaDeHemogramaAsync(e, "pat-anula-1");

        var r = (await AnularAsync(e, orden)).Single();

        r.Cancelled.Should().BeTrue(r.Blocker);
        (await EstadoAsync(e, venta, orden)).Should().Be(("revoked", ChargeStatus.Reversed));
        (await AnularAsync(e, orden)).Single().Cancelled.Should().BeTrue("anular dos veces no es un error");
    }

    [Fact]
    public async Task ConLaTomaIniciada_noSeAnula_yElCargoSigue()
    {
        var e = await ArrangeAsync();
        var (venta, orden) = await VentaDeHemogramaAsync(e, "pat-anula-2");
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            await sp.GetRequiredService<ComputeCollectionPlanHandler>().HandleAsync(e.OrgId, venta.Requisition!, e.UserId);
            var plan = await sp.GetRequiredService<GenerateLabelsHandler>().HandleAsync(e.OrgId, venta.Requisition!, e.UserId);
            await sp.GetRequiredService<AdvanceContainerHandler>().HandleAsync(e.OrgId, plan!.Containers[0].Id, "start", null, e.UserId);
        }

        var r = (await AnularAsync(e, orden)).Single();

        r.Cancelled.Should().BeFalse();
        r.Blocker.Should().Contain("tomó la muestra");
        (await EstadoAsync(e, venta, orden)).Should().Be(("active", ChargeStatus.Captured));
    }

    [Fact]
    public async Task UnaOrdenPagada_seAnula_peroElCargoQueda_yLaDevolucionSaleEnExcepciones()
    {
        var e = await ArrangeAsync();
        var (venta, orden) = await VentaDeHemogramaAsync(e, "pat-anula-3");
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            (await scope.ServiceProvider.GetRequiredService<AccountCheckoutHandler>().CheckoutAsync(
                e.OrgId, e.UserId, venta.AccountId, new AccountCheckoutInput(null, null, [new TenderLine("Cash", 350m, null)])))!
                .Payment!.Succeeded.Should().BeTrue();
        }

        // Con cobro antes del servicio esto es lo normal: pagó y decidió no hacérselo.
        var r = (await AnularAsync(e, orden)).Single();

        r.Cancelled.Should().BeTrue(r.Blocker);
        r.Notice.Should().Contain("nota de crédito");
        (await EstadoAsync(e, venta, orden)).Should().Be(("revoked", ChargeStatus.Invoiced), "el laboratorio no devuelve dinero");

        using var scope2 = fixture.Factory.Services.CreateScope();
        var reporte = await scope2.ServiceProvider.GetRequiredService<GetExceptionReportHandler>().HandleAsync(e.OrgId, null, null);
        reporte.CancelledPaidLabOrders.Should().Be(1);
        reporte.Rows.Should().ContainSingle(x => x.Kind == "CancelledPaidLabOrder")
            .Which.Reason.Should().Contain("El paciente ya no se lo hace");
    }

    [Fact]
    public async Task ReversarEnCajaElCargoDeUnExamenSinMuestra_anulaTambienLaOrden()
    {
        var e = await ArrangeAsync();
        var (venta, orden) = await VentaDeHemogramaAsync(e, "pat-anula-4");
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var cargo = (await sp.GetRequiredService<IBillingAccountRepository>().ListChargesAsync(e.OrgId, venta.AccountId)).Single();
            var reversa = sp.GetRequiredService<ReverseChargeHandler>();

            var aviso = await reversa.PreviewAsync(e.OrgId, cargo.Id);
            aviso!.CancelsLabOrder.Should().BeTrue();
            aviso.Message.Should().Contain("también se anula la orden");

            (await reversa.HandleAsync(e.OrgId, cargo.Id, "Se registró por error", userId: e.UserId))!
                .Status.Should().Be(nameof(ChargeStatus.Reversed));
        }

        (await EstadoAsync(e, venta, orden)).Should().Be(("revoked", ChargeStatus.Reversed));
    }

    [Fact]
    public async Task ReversarConLaTomaIniciada_soloReversaElCargo()
    {
        var e = await ArrangeAsync();
        var (venta, orden) = await VentaDeHemogramaAsync(e, "pat-anula-5");
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            await sp.GetRequiredService<ComputeCollectionPlanHandler>().HandleAsync(e.OrgId, venta.Requisition!, e.UserId);
            var plan = await sp.GetRequiredService<GenerateLabelsHandler>().HandleAsync(e.OrgId, venta.Requisition!, e.UserId);
            await sp.GetRequiredService<AdvanceContainerHandler>().HandleAsync(e.OrgId, plan!.Containers[0].Id, "start", null, e.UserId);
        }
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            var cargo = (await sp.GetRequiredService<IBillingAccountRepository>().ListChargesAsync(e.OrgId, venta.AccountId)).Single();
            var reversa = sp.GetRequiredService<ReverseChargeHandler>();
            (await reversa.PreviewAsync(e.OrgId, cargo.Id))!.CancelsLabOrder.Should().BeFalse();
            await reversa.HandleAsync(e.OrgId, cargo.Id, "Cortesía", userId: e.UserId);
        }

        (await EstadoAsync(e, venta, orden)).Should().Be(("active", ChargeStatus.Reversed));
    }
}
