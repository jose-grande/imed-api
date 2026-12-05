using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Billing;
using IMed.Api.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IMed.Api.IntegrationTests.Billing;

/// <summary>
/// Edición de tarifarios (fase 1 del rediseño de la pantalla). Lo que importa no es que se pueda
/// editar sino que corregir no deje dos precios vigentes: antes, fijar dos veces el mismo cobrable
/// en una lista dejaba ambos y se cobraba cualquiera.
/// </summary>
[Collection(ImedApiCollection.Name)]
public sealed class PriceListEditingTests(ImedApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record Escenario(Guid OrgId, Guid ConsultaId, Guid HemogramaId, Guid ListaId);

    private static readonly DateOnly Hoy = TestClinicClocks.Honduras.Today();

    private async Task<Escenario> ArrangeAsync()
    {
        var orgId = Guid.NewGuid();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;

        var setup = await sp.GetRequiredService<ProvisionFiscalRegimeHandler>().HandleAsync(orgId, "HN_SAR_CAI");
        var exento = setup.TaxCodes.First(t => t.Code == "EXENTO").Id;
        var crear = sp.GetRequiredService<CreateBillableItemHandler>();
        var consulta = await crear.HandleAsync(new CreateBillableItemCommand(
            orgId, "CONS_GEN", "Consulta general", "Service", exento, 600m, "Prepaid", "Global", null, null, null));
        var hemograma = await crear.HandleAsync(new CreateBillableItemCommand(
            orgId, "HEMO", "Hemograma", "Service", exento, 250m, "Prepaid", "Global", null, null, null));

        var lista = await sp.GetRequiredService<CreatePriceListHandler>().HandleAsync(new CreatePriceListCommand(
            orgId, "PUB-LCE", "Pública La Ceiba", "Public", Hoy.AddDays(-30), null, 0, "HNL"));

        return new Escenario(orgId, consulta.Id, hemograma.Id, lista.Id);
    }

    private async Task<decimal> PrecioDeHoyAsync(IServiceProvider sp, Guid orgId, Guid itemId)
    {
        var repo = sp.GetRequiredService<IBillingCatalogRepository>();
        var item = await repo.GetItemAsync(orgId, itemId);
        return (await repo.ResolvePriceAsync(item!, Hoy, null)).Price;
    }

    [Fact]
    public async Task CambiarUnPrecio_reemplazaAlAnterior_yNoQuedanDosVigentes()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fijar = sp.GetRequiredService<SetPriceHandler>();

        await fijar.HandleAsync(new SetPriceCommand(e.OrgId, e.ListaId, e.ConsultaId, 500m, Hoy.AddDays(-10), null, null, null));
        // Sin fecha: rige desde hoy.
        var nuevo = await fijar.HandleAsync(new SetPriceCommand(e.OrgId, e.ListaId, e.ConsultaId, 450m, null, null, null, null));

        nuevo.ValidFrom.Should().Be(Hoy);
        (await PrecioDeHoyAsync(sp, e.OrgId, e.ConsultaId)).Should().Be(450m);

        var precios = await sp.GetRequiredService<ListPriceListItemsHandler>().HandleAsync(e.OrgId, e.ListaId);
        precios.Where(p => p.InEffect).Should().ContainSingle()
            .Which.Price.Should().Be(450m, "el anterior dejó de regir ayer");
        precios.Single(p => p.Price == 500m).ValidTo.Should().Be(Hoy.AddDays(-1),
            "se conserva cerrado: explica lo que se cobró con él");
    }

    [Fact]
    public async Task CorregirElMismoDia_anulaElPrecioEquivocado()
    {
        // El error de captura típico: lo fijó hace un minuto con un cero de más.
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fijar = sp.GetRequiredService<SetPriceHandler>();

        await fijar.HandleAsync(new SetPriceCommand(e.OrgId, e.ListaId, e.ConsultaId, 5000m, null, null, null, null));
        await fijar.HandleAsync(new SetPriceCommand(e.OrgId, e.ListaId, e.ConsultaId, 500m, null, null, null, null));

        (await PrecioDeHoyAsync(sp, e.OrgId, e.ConsultaId)).Should().Be(500m);
        var precios = await sp.GetRequiredService<ListPriceListItemsHandler>().HandleAsync(e.OrgId, e.ListaId);
        precios.Should().ContainSingle("el equivocado no rigió nunca y no se muestra")
            .Which.Price.Should().Be(500m);
    }

    [Fact]
    public async Task QuitarUnPrecio_devuelveElCobrableALaReglaGeneral()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;

        await sp.GetRequiredService<SetPriceHandler>().HandleAsync(
            new SetPriceCommand(e.OrgId, e.ListaId, e.ConsultaId, 500m, Hoy.AddDays(-10), null, null, null));
        (await PrecioDeHoyAsync(sp, e.OrgId, e.ConsultaId)).Should().Be(500m);

        var quitar = sp.GetRequiredService<RemovePriceHandler>();
        (await quitar.HandleAsync(e.OrgId, e.ListaId, e.ConsultaId)).Should().BeTrue();
        (await PrecioDeHoyAsync(sp, e.OrgId, e.ConsultaId)).Should().Be(600m, "vuelve al precio base");

        (await quitar.HandleAsync(e.OrgId, e.ListaId, e.ConsultaId)).Should().BeFalse("ya no estaba en la lista");
    }

    [Fact]
    public async Task ElEditor_traeTodosLosCobrables_conYSinPrecioEnLaLista()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var fijar = sp.GetRequiredService<SetPriceHandler>();
        await fijar.HandleAsync(new SetPriceCommand(e.OrgId, e.ListaId, e.ConsultaId, 500m, Hoy.AddDays(-10), null, 450m, null));
        await fijar.HandleAsync(new SetPriceCommand(e.OrgId, e.ListaId, e.HemogramaId, 230m, Hoy.AddDays(5), null, null, null));

        var editor = await sp.GetRequiredService<GetPriceListEditorHandler>().HandleAsync(e.OrgId, e.ListaId);

        editor!.List.Name.Should().Be("Pública La Ceiba");
        var consulta = editor.Rows.Single(r => r.Item.Id == e.ConsultaId);
        consulta.Item.DefaultPrice.Should().Be(600m);
        consulta.Price.Should().Be(500m);
        consulta.MinPrice.Should().Be(450m);

        var hemograma = editor.Rows.Single(r => r.Item.Id == e.HemogramaId);
        hemograma.Price.Should().BeNull("todavía no rige: el editor lo muestra como próximo, no como vigente");
        hemograma.NextPrice.Should().Be(230m);
        hemograma.NextFrom.Should().Be(Hoy.AddDays(5));
    }

    [Fact]
    public async Task EditarLaLista_corrigeNombrePrioridadYFin_peroNoTerminaAntesDeEmpezar()
    {
        var e = await ArrangeAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var editar = scope.ServiceProvider.GetRequiredService<UpdatePriceListHandler>();

        var lista = await editar.HandleAsync(new UpdatePriceListCommand(
            e.OrgId, e.ListaId, "Pública Ceiba 2026", 5, Hoy.AddDays(-1)));
        lista!.Name.Should().Be("Pública Ceiba 2026");
        lista.Priority.Should().Be(5);
        lista.InEffect.Should().BeFalse("terminó ayer");

        var reabierta = await editar.HandleAsync(new UpdatePriceListCommand(e.OrgId, e.ListaId, "Pública Ceiba 2026", 5, null));
        reabierta!.InEffect.Should().BeTrue();

        var invalida = () => editar.HandleAsync(new UpdatePriceListCommand(
            e.OrgId, e.ListaId, "X", 0, Hoy.AddDays(-60)));
        await invalida.Should().ThrowAsync<ArgumentException>();
    }

    [Fact]
    public async Task PorHttp_elJefeEditaYElCajeroNo()
    {
        var e = await ArrangeAsync();
        await Task.Delay(800);

        var jefe = Guid.NewGuid();
        fixture.Keycloak.RegisterUser(jefe);
        var cliente = fixture.CreateClientWithToken(fixture.Keycloak.IssueUserToken(
            jefe, organizationId: e.OrgId.ToString(), realmRoles: ["billing_supervisor"]));
        var url = $"/api/billing/catalog/price-lists/{e.ListaId}";

        var put = await cliente.PutAsJsonAsync($"{url}/items/{e.ConsultaId}", new { price = 520m });
        put.StatusCode.Should().Be(HttpStatusCode.OK, await put.Content.ReadAsStringAsync());

        var editor = await cliente.GetFromJsonAsync<PriceListEditorDto>($"{url}/editor");
        editor!.Rows.Single(r => r.Item.Id == e.ConsultaId).Price.Should().Be(520m);

        var patch = await cliente.PatchAsJsonAsync(url, new { name = "Pública La Ceiba", priority = 1, validTo = (DateOnly?)null });
        patch.StatusCode.Should().Be(HttpStatusCode.OK, await patch.Content.ReadAsStringAsync());

        (await cliente.DeleteAsync($"{url}/items/{e.ConsultaId}")).StatusCode.Should().Be(HttpStatusCode.NoContent);
        (await cliente.DeleteAsync($"{url}/items/{e.ConsultaId}")).StatusCode.Should().Be(HttpStatusCode.NotFound);

        var cajero = Guid.NewGuid();
        fixture.Keycloak.RegisterUser(cajero);
        var caja = fixture.CreateClientWithToken(fixture.Keycloak.IssueUserToken(
            cajero, organizationId: e.OrgId.ToString(), realmRoles: ["cashier"]));
        (await caja.PutAsJsonAsync($"{url}/items/{e.ConsultaId}", new { price = 1m }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await caja.GetAsync($"{url}/editor")).StatusCode.Should().Be(HttpStatusCode.OK, "consultar precios sí puede");
    }
}
