using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using IMed.Api.Application.Authorization;
using IMed.Api.Application.Billing;
using IMed.Api.Domain.Billing.Accounts;
using IMed.Api.Domain.Billing.Discounts;
using IMed.Api.Infrastructure.Persistence;
using IMed.Api.IntegrationTests.Infrastructure;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IMed.Api.IntegrationTests.Billing;

/// <summary>
/// Descuentos desde el catálogo de la organización (fase 1). Reglas del dueño: cada organización
/// define sus descuentos; unos piden autorización y otros no; quien tiene el permiso de autorizar
/// se autoriza a sí mismo y queda registrado; el piso del tarifario no se pasa nunca.
/// </summary>
[Collection(ImedApiCollection.Name)]
public sealed class DiscountTests(ImedApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record Escenario(
        Guid OrgId, Guid AccountId, Guid LocationId, Guid FacturaTypeId, Guid ConsultaId, Guid EsteticaId);

    /// <summary>Sede con CAI, consulta exenta de 500 y estética gravada (15 %) de 4000.</summary>
    private async Task<Escenario> ArrangeAsync()
    {
        var orgId = Guid.NewGuid();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        var sede = TestSedes.Create(db, orgId, "CENTRAL", "Sede central", isDefault: true);
        sede.SetFiscalEstablishmentCode("001");
        db.OrganizationLocations.Add(sede);
        await db.SaveChangesAsync();

        var setup = await sp.GetRequiredService<ProvisionFiscalRegimeHandler>()
            .HandleAsync(orgId, "HN_SAR_CAI", "08019999123456", "Clínica de Prueba S. de R.L.");
        var exento = setup.TaxCodes.First(t => t.Code == "EXENTO").Id;
        var isv15 = setup.TaxCodes.First(t => t.Code == "ISV15").Id;
        var factura = setup.DocumentTypes.First(t => t.Code == "factura").Id;
        await sp.GetRequiredService<RegisterFiscalAuthorizationHandler>().HandleAsync(
            new RegisterFiscalAuthorizationCommand(
                orgId, sede.Id, factura, "A1B2C3-D4E5F6-A7B8C9", "002", 1, 500, new DateOnly(2027, 12, 31)));

        var items = sp.GetRequiredService<CreateBillableItemHandler>();
        var consulta = await items.HandleAsync(new CreateBillableItemCommand(
            orgId, "CONS_GEN", "Consulta general", "Service", exento, 500m, "Prepaid", "Global", null, null, null));
        var estetica = await items.HandleAsync(new CreateBillableItemCommand(
            orgId, "EST_BOTOX", "Toxina botulínica", "Service", isv15, 4000m, "Prepaid", "Global", null, null, null));

        var cuenta = await sp.GetRequiredService<OpenAccountHandler>().HandleAsync(
            new OpenAccountCommand(orgId, null, "pat-desc-1", "Ana López", $"enc-{Guid.NewGuid():N}", "Episode"));

        return new Escenario(orgId, cuenta.Id, sede.Id, factura, consulta.Id, estetica.Id);
    }

    private static async Task<Guid> CobrarAsync(IServiceProvider sp, Escenario e, Guid itemId, string sourceId)
    {
        var r = await sp.GetRequiredService<CaptureChargeHandler>().HandleAsync(
            new CaptureChargeCommand(e.OrgId, e.AccountId, itemId, ChargeSourceKind.LabOrder, sourceId, LocationId: e.LocationId));
        r.Succeeded.Should().BeTrue(r.Rejected);
        return r.Charge!.Id;
    }

    private static Task<DiscountDto> CrearAsync(
        IServiceProvider sp, Escenario e, string code, string kind = "Percent", string mode = "Fixed",
        decimal? value = 10m, bool autorizacion = false, string level = "Both", bool acumulable = false,
        string? referencia = null, IReadOnlyList<string>? clases = null, DateOnly? hasta = null) =>
        sp.GetRequiredService<SaveDiscountHandler>().HandleAsync(new SaveDiscountCommand(
            e.OrgId, null, code, $"Descuento {code}", kind, mode, value, autorizacion, level, acumulable,
            referencia, null, hasta, null, clases, null));

    private static Task<ApplyDiscountResult> AplicarAsync(
        IServiceProvider sp, Escenario e, Guid chargeId, Guid discountId, Guid usuario,
        LocationScope? autoriza = null, decimal? valor = null, string? referencia = null) =>
        sp.GetRequiredService<ApplyLineDiscountHandler>().HandleAsync(new ApplyLineDiscountCommand(
            e.OrgId, chargeId, discountId, valor, referencia, null, usuario, autoriza ?? LocationScope.None));

    private static Task<IssueInvoiceResult> FacturarAsync(IServiceProvider sp, Escenario e) =>
        sp.GetRequiredService<IssueInvoiceHandler>().HandleAsync(
            new IssueInvoiceCommand(e.OrgId, e.AccountId, e.LocationId, e.FacturaTypeId));

    [Fact]
    public async Task UnDescuentoSinAutorizacion_entraEnFirme_yLaFacturaCalculaElImpuestoSobreElNeto()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var cargo = await CobrarAsync(sp, e, e.EsteticaId, "sr-1");
        var tercera = await CrearAsync(sp, e, "TERCERA", value: 10m);

        var r = await AplicarAsync(sp, e, cargo, tercera.Id, Guid.NewGuid());

        r.PendingAuthorization.Should().BeFalse();
        r.Total.Should().Be(400m);
        r.Lines[0].AuthorizedBy.Should().BeNull("no pedía autorización: nadie tuvo que darla");

        var f = await FacturarAsync(sp, e);
        f.Succeeded.Should().BeTrue(f.Rejected?.Message);
        f.Invoice!.DiscountTotal.Should().Be(400m);
        f.Invoice.GrandTotal.Should().Be(3600m + 540m, "el 15 % se calcula sobre 3600, no sobre 4000");
    }

    [Fact]
    public async Task UnDescuentoQuePideAutorizacion_bloqueaLaFactura_hastaQueSeAutoriza()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var cargo = await CobrarAsync(sp, e, e.ConsultaId, "sr-2");
        var cortesia = await CrearAsync(sp, e, "CORT", value: 100m, autorizacion: true);
        var cajero = Guid.NewGuid();
        var supervisor = Guid.NewGuid();

        var r = await AplicarAsync(sp, e, cargo, cortesia.Id, cajero);
        r.PendingAuthorization.Should().BeTrue("el cajero no puede autorizar");

        var bloqueada = await FacturarAsync(sp, e);
        bloqueada.Succeeded.Should().BeFalse();
        bloqueada.Rejected!.Code.Should().Be("descuento_por_autorizar");

        var pendientes = await sp.GetRequiredService<ListPendingDiscountsHandler>()
            .HandleAsync(e.OrgId, LocationScope.Organization);
        pendientes.Should().ContainSingle().Which.PartyName.Should().Be("Ana López");

        var decididos = await sp.GetRequiredService<DecideChargeDiscountHandler>().HandleAsync(
            e.OrgId, r.Lines[0].Id, supervisor, approve: true, null, LocationScope.Organization);
        decididos[0].AuthorizedBy.Should().Be(supervisor);
        decididos[0].AppliedBy.Should().Be(cajero, "queda quién lo pidió y quién lo aprobó");

        var f = await FacturarAsync(sp, e);
        f.Succeeded.Should().BeTrue(f.Rejected?.Message);
        f.Invoice!.GrandTotal.Should().Be(0m);
    }

    [Fact]
    public async Task QuienPuedeAutorizar_seAutorizaASiMismo_yQuedaRegistrado()
    {
        // Las clínicas pequeñas: el cajero tiene el permiso de autorizar y decide en el momento.
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var cargo = await CobrarAsync(sp, e, e.ConsultaId, "sr-3");
        var cortesia = await CrearAsync(sp, e, "CORT", value: 50m, autorizacion: true);
        var cajero = Guid.NewGuid();

        var r = await AplicarAsync(sp, e, cargo, cortesia.Id, cajero, LocationScope.Organization);

        r.PendingAuthorization.Should().BeFalse();
        r.Lines[0].AuthorizedBy.Should().Be(cajero);
        var db = sp.GetRequiredService<AppDbContext>();
        (await db.BillingCharges.AsNoTracking().SingleAsync(c => c.Id == cargo)).DiscountAuthorizedBy.Should().Be(cajero);
    }

    [Fact]
    public async Task UnRechazo_exigeMotivo_yLaLineaQuedaSinDescuento()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var cargo = await CobrarAsync(sp, e, e.ConsultaId, "sr-4");
        var cortesia = await CrearAsync(sp, e, "CORT", value: 100m, autorizacion: true);
        var r = await AplicarAsync(sp, e, cargo, cortesia.Id, Guid.NewGuid());
        var decidir = sp.GetRequiredService<DecideChargeDiscountHandler>();

        var sinMotivo = () => decidir.HandleAsync(e.OrgId, r.Lines[0].Id, Guid.NewGuid(), false, " ", LocationScope.Organization);
        await sinMotivo.Should().ThrowAsync<ArgumentException>().WithMessage("*motivo*");

        await decidir.HandleAsync(e.OrgId, r.Lines[0].Id, Guid.NewGuid(), false, "No aplica", LocationScope.Organization);
        var f = await FacturarAsync(sp, e);
        f.Succeeded.Should().BeTrue(f.Rejected?.Message);
        f.Invoice!.GrandTotal.Should().Be(500m);
    }

    [Fact]
    public async Task ElPisoDelTarifario_noSePasa_niConAutorizacion()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var lista = await sp.GetRequiredService<CreatePriceListHandler>().HandleAsync(new CreatePriceListCommand(
            e.OrgId, "PUB", "Pública", "Public", new DateOnly(2026, 1, 1), null, 0, "HNL"));
        await sp.GetRequiredService<SetPriceHandler>().HandleAsync(new SetPriceCommand(
            e.OrgId, lista.Id, e.ConsultaId, 500m, new DateOnly(2026, 1, 1), null, MinPrice: 450m));
        var cargo = await CobrarAsync(sp, e, e.ConsultaId, "sr-5");
        var veinte = await CrearAsync(sp, e, "VEINTE", value: 20m);

        var aplicar = () => AplicarAsync(sp, e, cargo, veinte.Id, Guid.NewGuid(), LocationScope.Organization);

        await aplicar.Should().ThrowAsync<InvalidOperationException>().WithMessage("*precio mínimo*");
    }

    [Fact]
    public async Task UnDescuentoAbierto_respetaSuMaximo_yLaReferenciaEsObligatoriaSiLaPide()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var cargo = await CobrarAsync(sp, e, e.ConsultaId, "sr-6");
        var social = await CrearAsync(sp, e, "SOCIAL", mode: "Open", value: 30m, referencia: "Número de expediente social");

        var sinReferencia = () => AplicarAsync(sp, e, cargo, social.Id, Guid.NewGuid(), valor: 10m);
        await sinReferencia.Should().ThrowAsync<ArgumentException>().WithMessage("*Número de expediente social*");

        var sobreMaximo = () => AplicarAsync(sp, e, cargo, social.Id, Guid.NewGuid(), valor: 35m, referencia: "ES-1");
        await sobreMaximo.Should().ThrowAsync<ArgumentException>().WithMessage("*hasta 30*");

        var ok = await AplicarAsync(sp, e, cargo, social.Id, Guid.NewGuid(), valor: 25m, referencia: "ES-1");
        ok.Total.Should().Be(125m);
        ok.Lines[0].Reference.Should().Be("ES-1");
    }

    [Fact]
    public async Task DosDescuentos_soloSeCombinanSiAmbosSonAcumulables()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var cargo = await CobrarAsync(sp, e, e.EsteticaId, "sr-7");
        var exclusivo = await CrearAsync(sp, e, "EXCL", value: 10m);
        var a = await CrearAsync(sp, e, "ACUM1", value: 5m, acumulable: true);
        var b = await CrearAsync(sp, e, "ACUM2", kind: "Amount", value: 100m, acumulable: true);

        await AplicarAsync(sp, e, cargo, exclusivo.Id, Guid.NewGuid());
        var segundo = () => AplicarAsync(sp, e, cargo, a.Id, Guid.NewGuid());
        await segundo.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no se pueden combinar*");

        var lista = await sp.GetRequiredService<ListAccountDiscountsHandler>().HandleAsync(e.OrgId, e.AccountId);
        await sp.GetRequiredService<RemoveChargeDiscountHandler>().HandleAsync(e.OrgId, lista[0].Id, Guid.NewGuid());

        await AplicarAsync(sp, e, cargo, a.Id, Guid.NewGuid());
        await AplicarAsync(sp, e, cargo, b.Id, Guid.NewGuid());
        var f = await FacturarAsync(sp, e);
        f.Invoice!.DiscountTotal.Should().Be(300m, "5 % de 4000 más 100");
    }

    [Fact]
    public async Task UnMontoALaFactura_seReparteEnProporcion_ySeQuitaComoUnoSolo()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var consulta = await CobrarAsync(sp, e, e.ConsultaId, "sr-8");
        var estetica = await CobrarAsync(sp, e, e.EsteticaId, "sr-9");
        var convenio = await CrearAsync(sp, e, "CONV", kind: "Amount", mode: "Open", value: null, level: "Invoice");

        var r = await sp.GetRequiredService<ApplyInvoiceDiscountHandler>().HandleAsync(new ApplyInvoiceDiscountCommand(
            e.OrgId, e.AccountId, convenio.Id, 450m, null, null, Guid.NewGuid(), LocationScope.None));

        r.Total.Should().Be(450m);
        r.Lines.Should().HaveCount(2);
        r.Lines.Single(l => l.ChargeId == consulta).Amount.Should().Be(50m);
        r.Lines.Single(l => l.ChargeId == estetica).Amount.Should().Be(400m);
        r.Lines.Select(l => l.GroupId).Distinct().Should().ContainSingle();

        var porLinea = () => AplicarAsync(sp, e, consulta, convenio.Id, Guid.NewGuid(), valor: 10m);
        await porLinea.Should().ThrowAsync<InvalidOperationException>().WithMessage("*factura completa*");

        await sp.GetRequiredService<RemoveChargeDiscountHandler>().HandleAsync(e.OrgId, r.Lines[0].Id, Guid.NewGuid());
        var f = await FacturarAsync(sp, e);
        f.Invoice!.DiscountTotal.Should().Be(0m, "quitar una línea de un descuento a la factura lo quita entero");
    }

    [Fact]
    public async Task UnDescuentoSoloAplicaDondeLoDiceElCatalogo()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var cargo = await CobrarAsync(sp, e, e.ConsultaId, "sr-10");
        var soloProductos = await CrearAsync(sp, e, "PROD", clases: ["Product"]);
        var vencido = await CrearAsync(sp, e, "VIEJO", hasta: new DateOnly(2020, 1, 1));

        var aServicio = () => AplicarAsync(sp, e, cargo, soloProductos.Id, Guid.NewGuid());
        await aServicio.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no aplica a*");

        var fueraDeVigencia = () => AplicarAsync(sp, e, cargo, vencido.Id, Guid.NewGuid());
        await fueraDeVigencia.Should().ThrowAsync<InvalidOperationException>().WithMessage("*no está vigente*");
    }

    [Fact]
    public async Task ElReporteDeExcepciones_listaTodosLosDescuentos_conSuReferencia_yLosResumePorTipo()
    {
        // Los que no piden autorización también salen: el dueño quiere saber cuánto se descontó y
        // con qué, y la tercera edad se respalda con la referencia (el carné), no con la factura.
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var consulta = await CobrarAsync(sp, e, e.ConsultaId, "sr-12");
        await CobrarAsync(sp, e, e.EsteticaId, "sr-13");
        var tercera = await CrearAsync(sp, e, "TERCERA", value: 25m, referencia: "Número de carné", acumulable: true);
        var convenio = await CrearAsync(sp, e, "CONV", kind: "Amount", value: 100m, level: "Invoice", acumulable: true);
        var cajero = Guid.NewGuid();

        await AplicarAsync(sp, e, consulta, tercera.Id, cajero, referencia: "AM-0042");
        await sp.GetRequiredService<ApplyInvoiceDiscountHandler>().HandleAsync(new ApplyInvoiceDiscountCommand(
            e.OrgId, e.AccountId, convenio.Id, null, null, null, cajero, LocationScope.None));

        var r = await sp.GetRequiredService<GetExceptionReportHandler>().HandleAsync(e.OrgId, null, null);

        r.Discounts.Should().Be(2, "uno por línea y uno a la factura, que cuenta como uno");
        r.AuthorizedDiscounts.Should().Be(0, "ninguno pedía autorización");
        r.DiscountTotal.Should().Be(125m + 100m);
        r.Rows.Should().Contain(x => x.Kind == "Discount" && x.Description.StartsWith("Descuento TERCERA")
                                     && x.Reason == "AM-0042" && x.RequestedBy == cajero);
        r.Rows.Should().Contain(x => x.Kind == "Discount" && x.Description.Contains("la factura (2 líneas)") && x.Amount == 100m);
        r.DiscountsByType!.Select(t => t.Name).Should().BeEquivalentTo(["Descuento TERCERA", "Descuento CONV"]);
    }

    [Fact]
    public async Task PorHttp_elCajeroAplica_elSupervisorAutoriza_yElClienteNoPuedeDecirQuienAutorizo()
    {
        var e = await ArrangeAsync();
        Guid cargo, cortesia;
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            var sp = scope.ServiceProvider;
            cargo = await CobrarAsync(sp, e, e.ConsultaId, "sr-11");
            cortesia = (await CrearAsync(sp, e, "CORT", value: 100m, autorizacion: true)).Id;
        }

        await Task.Delay(800);
        var cajeroId = Guid.NewGuid();
        fixture.Keycloak.RegisterUser(cajeroId);
        var cajero = fixture.CreateClientWithToken(fixture.Keycloak.IssueUserToken(
            cajeroId, organizationId: e.OrgId.ToString(), realmRoles: ["cashier"]));
        var supervisorId = Guid.NewGuid();
        fixture.Keycloak.RegisterUser(supervisorId);
        var supervisor = fixture.CreateClientWithToken(fixture.Keycloak.IssueUserToken(
            supervisorId, organizationId: e.OrgId.ToString(), realmRoles: ["billing_supervisor"]));

        // El monto de descuento al capturar ya no existe: el cliente no lo decide.
        var viejo = await supervisor.PostAsJsonAsync($"/api/billing/accounts/{e.AccountId}/charges", new
        {
            billableItemId = e.ConsultaId, sourceKind = "Manual", reason = "a mano", discountAmount = 50m,
        });
        viejo.StatusCode.Should().Be(HttpStatusCode.BadRequest);

        // El cajero no mantiene el catálogo.
        (await cajero.PostAsJsonAsync("/api/billing/discounts", new
        {
            code = "X", name = "X", kind = "Percent", valueMode = "Fixed", value = 5m, level = "Line",
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var aplicado = await cajero.PostAsJsonAsync($"/api/billing/charges/{cargo}/discounts", new
        {
            discountId = cortesia, authorizedBy = supervisorId,
        });
        aplicado.StatusCode.Should().Be(HttpStatusCode.OK, await aplicado.Content.ReadAsStringAsync());
        var cuerpo = (await aplicado.Content.ReadFromJsonAsync<ApplyDiscountResult>())!;
        cuerpo.PendingAuthorization.Should().BeTrue("el cliente no puede declarar quién autorizó");

        (await cajero.GetAsync("/api/billing/charge-discounts/pending")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var bandeja = await supervisor.GetFromJsonAsync<List<ChargeDiscountDto>>("/api/billing/charge-discounts/pending");
        bandeja.Should().ContainSingle();

        var aprobado = await supervisor.PostAsync($"/api/billing/charge-discounts/{cuerpo.Lines[0].Id}/approve", null);
        aprobado.StatusCode.Should().Be(HttpStatusCode.OK, await aprobado.Content.ReadAsStringAsync());

        using var check = fixture.Factory.Services.CreateScope();
        var fila = await check.ServiceProvider.GetRequiredService<AppDbContext>().ChargeDiscounts.AsNoTracking()
            .SingleAsync(d => d.Id == cuerpo.Lines[0].Id);
        fila.Status.Should().Be(ChargeDiscountStatus.Applied);
        fila.AppliedBy.Should().Be(cajeroId);
        fila.AuthorizedBy.Should().Be(supervisorId);
    }

    [Fact]
    public async Task UnDescuentoDeTodasLasSedes_noLoCreaQuienLosMantieneSoloEnSuSede()
    {
        var e = await ArrangeAsync();
        await Task.Delay(800);
        var adminId = Guid.NewGuid();
        fixture.Keycloak.RegisterUser(adminId);
        var admin = fixture.CreateClientWithToken(fixture.Keycloak.IssueUserToken(
            adminId, organizationId: e.OrgId.ToString(), realmRoles: ["org_admin"]));
        (await admin.PutAsJsonAsync("/api/authorization/roles/billing_supervisor/permissions", new
        {
            changes = new[] { new { permissionCode = "billing.discounts.manage", enabled = true, scope = "Location" } },
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        var jefeId = Guid.NewGuid();
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<IMed.Api.Application.Abstractions.ILocationRepository>()
                .ReplaceAssignmentsAsync(e.OrgId, jefeId, [e.LocationId], e.LocationId, null);
        }
        var jefe = fixture.CreateClientWithToken(fixture.Keycloak.IssueUserToken(
            jefeId, organizationId: e.OrgId.ToString(), realmRoles: ["billing_supervisor"]));

        var general = await jefe.PostAsJsonAsync("/api/billing/discounts", new
        {
            code = "GEN", name = "General", kind = "Percent", valueMode = "Fixed", value = 5m, level = "Line",
        });
        general.StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var deSuSede = await jefe.PostAsJsonAsync("/api/billing/discounts", new
        {
            code = "SEDE", name = "De la sede", kind = "Percent", valueMode = "Fixed", value = 5m, level = "Line",
            locationIds = new[] { e.LocationId },
        });
        deSuSede.StatusCode.Should().Be(HttpStatusCode.Created, await deSuSede.Content.ReadAsStringAsync());
    }
}
