using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Billing;
using IMed.Api.Domain.Authorization;
using IMed.Api.Infrastructure.Persistence;
using IMed.Api.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IMed.Api.IntegrationTests.Billing;

/// <summary>
/// Tarifarios delegados por sede (fase 1 del alcance por sede). Pedido de un cliente: que cada
/// sede mantenga sus precios sin poder tocar los de las demás. El administrador sigue pudiendo
/// todo en todas las sedes, esté asignado o no.
/// </summary>
[Collection(ImedApiCollection.Name)]
public sealed class PricingByLocationTests(ImedApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record Red(
        Guid OrgId, HttpClient Admin, Guid Ceiba, Guid Tegucigalpa,
        Guid ListaGeneral, Guid ListaCeiba, Guid ListaTegucigalpa, Guid ConsultaId);

    /// <summary>
    /// Organización con dos sedes, una lista general y una por sede. El jefe administrativo tiene
    /// <c>billing.pricing</c> limitado a sus sedes, puesto por el administrador en la matriz.
    /// </summary>
    private async Task<Red> ArrangeAsync()
    {
        var (admin, orgId) = await AdminOrgAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        var ceiba = TestSedes.Create(db, orgId, "LCE", "La Ceiba");
        db.OrganizationLocations.Add(ceiba);
        await db.SaveChangesAsync();
        var tegus = TestSedes.Create(db, orgId, "TGU2", "Tegucigalpa Norte");
        db.OrganizationLocations.Add(tegus);
        await db.SaveChangesAsync();

        var setup = await sp.GetRequiredService<ProvisionFiscalRegimeHandler>().HandleAsync(orgId, "HN_SAR_CAI");
        var exento = setup.TaxCodes.First(t => t.Code == "EXENTO").Id;
        var consulta = await sp.GetRequiredService<CreateBillableItemHandler>().HandleAsync(new CreateBillableItemCommand(
            orgId, "CONS_GEN", "Consulta general", "Service", exento, 600m, "Prepaid", "Global", null, null, null));

        var crear = sp.GetRequiredService<CreatePriceListHandler>();
        var desde = TestClinicClocks.Honduras.Today().AddDays(-30);
        var general = await crear.HandleAsync(new CreatePriceListCommand(orgId, "PUB", "Pública", "Public", desde, null, 0, "HNL"));
        var deCeiba = await crear.HandleAsync(new CreatePriceListCommand(
            orgId, "PUB-LCE", "Pública La Ceiba", "Public", desde, null, 0, "HNL", ceiba.Id));
        var deTegus = await crear.HandleAsync(new CreatePriceListCommand(
            orgId, "PUB-TGU", "Pública Tegucigalpa", "Public", desde, null, 0, "HNL", tegus.Id));

        (await admin.PutAsJsonAsync("/api/authorization/roles/billing_supervisor/permissions", new
        {
            changes = new[] { new { permissionCode = PermissionCatalog.BillingPricing, enabled = true, scope = "Location" } },
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);

        return new Red(orgId, admin, ceiba.Id, tegus.Id, general.Id, deCeiba.Id, deTegus.Id, consulta.Id);
    }

    /// <summary>Jefe administrativo asignado solo a La Ceiba.</summary>
    private async Task<HttpClient> JefeDeCeibaAsync(Red red, string rol = "billing_supervisor")
    {
        var usuario = Guid.NewGuid();
        using (var scope = fixture.Factory.Services.CreateScope())
        {
            await scope.ServiceProvider.GetRequiredService<ILocationRepository>()
                .ReplaceAssignmentsAsync(red.OrgId, usuario, [red.Ceiba], red.Ceiba, null);
        }
        return fixture.CreateClientWithToken(fixture.Keycloak.IssueUserToken(
            usuario, organizationId: red.OrgId.ToString(), realmRoles: [rol]));
    }

    private static Task<HttpResponseMessage> FijarAsync(HttpClient c, Guid lista, Guid item, decimal precio) =>
        c.PutAsJsonAsync($"/api/billing/catalog/price-lists/{lista}/items/{item}", new { price = precio });

    [Fact]
    public async Task ConAlcanceDeSede_soloModificaLasListasDeSuSede()
    {
        var red = await ArrangeAsync();
        var jefe = await JefeDeCeibaAsync(red);

        (await FijarAsync(jefe, red.ListaCeiba, red.ConsultaId, 500m)).StatusCode
            .Should().Be(HttpStatusCode.OK, "es la lista de su sede");

        var ajena = await FijarAsync(jefe, red.ListaTegucigalpa, red.ConsultaId, 1m);
        ajena.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ajena.Content.ReadAsStringAsync()).Should().Contain("otra sede");

        var general = await FijarAsync(jefe, red.ListaGeneral, red.ConsultaId, 1m);
        general.StatusCode.Should().Be(HttpStatusCode.Forbidden, "la lista general cambia el precio en todas las sedes");
        (await general.Content.ReadAsStringAsync()).Should().Contain("todas las sedes");

        (await jefe.DeleteAsync($"/api/billing/catalog/price-lists/{red.ListaTegucigalpa}/items/{red.ConsultaId}"))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await jefe.PatchAsJsonAsync($"/api/billing/catalog/price-lists/{red.ListaTegucigalpa}", new
        {
            name = "Renombrada", priority = 0, validTo = (DateOnly?)null,
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await jefe.PostAsJsonAsync($"/api/billing/catalog/price-lists/{red.ListaGeneral}/items", new
        {
            billableItemId = red.ConsultaId, price = 1m,
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "la ruta vieja de fijar precio respeta lo mismo");
    }

    [Fact]
    public async Task ConAlcanceDeSede_creaListasSoloParaSuSede()
    {
        var red = await ArrangeAsync();
        var jefe = await JefeDeCeibaAsync(red);
        var desde = TestClinicClocks.Honduras.Today();

        (await jefe.PostAsJsonAsync("/api/billing/catalog/price-lists", new
        {
            code = "GEN-2", name = "General 2", kind = "Public", validFrom = desde,
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "sin sede sería una lista para todas");

        (await jefe.PostAsJsonAsync("/api/billing/catalog/price-lists", new
        {
            code = "TGU-2", name = "Tegucigalpa 2", kind = "Public", validFrom = desde, locationId = red.Tegucigalpa,
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        var propia = await jefe.PostAsJsonAsync("/api/billing/catalog/price-lists", new
        {
            code = "LCE-PROMO", name = "Promoción La Ceiba", kind = "Promotional", validFrom = desde, locationId = red.Ceiba,
        });
        propia.StatusCode.Should().Be(HttpStatusCode.OK);
        (await propia.Content.ReadFromJsonAsync<PriceListDto>())!.Editable.Should().BeTrue();
    }

    [Fact]
    public async Task ElListado_muestraTodas_yDiceCualesPuedeEditar()
    {
        var red = await ArrangeAsync();
        var jefe = await JefeDeCeibaAsync(red);

        var listas = await jefe.GetFromJsonAsync<List<PriceListDto>>("/api/billing/catalog/price-lists");
        listas!.Select(l => l.Id).Should().BeEquivalentTo([red.ListaGeneral, red.ListaCeiba, red.ListaTegucigalpa],
            "para saber qué precio rige tiene que ver también la general y las otras");
        listas.Single(l => l.Id == red.ListaCeiba).Editable.Should().BeTrue();
        listas.Single(l => l.Id == red.ListaTegucigalpa).Editable.Should().BeFalse();
        listas.Single(l => l.Id == red.ListaGeneral).Editable.Should().BeFalse();

        var editor = await jefe.GetFromJsonAsync<PriceListEditorDto>(
            $"/api/billing/catalog/price-lists/{red.ListaTegucigalpa}/editor");
        editor!.List.Editable.Should().BeFalse();

        var mios = await jefe.GetFromJsonAsync<MyPermissionsProbe>("/api/authorization/me");
        mios!.Permissions.Should().Contain(PermissionCatalog.BillingPricing);
        mios.LocationScoped.Should().Equal(PermissionCatalog.BillingPricing);
    }

    [Fact]
    public async Task ElAdministrador_modificaTodo_aunqueNoEsteAsignadoALaSede()
    {
        var red = await ArrangeAsync();

        (await FijarAsync(red.Admin, red.ListaTegucigalpa, red.ConsultaId, 550m)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await FijarAsync(red.Admin, red.ListaCeiba, red.ConsultaId, 500m)).StatusCode.Should().Be(HttpStatusCode.OK);
        (await FijarAsync(red.Admin, red.ListaGeneral, red.ConsultaId, 600m)).StatusCode.Should().Be(HttpStatusCode.OK);

        var listas = await red.Admin.GetFromJsonAsync<List<PriceListDto>>("/api/billing/catalog/price-lists");
        listas!.Should().OnlyContain(l => l.Editable);
        (await red.Admin.GetFromJsonAsync<MyPermissionsProbe>("/api/authorization/me"))!
            .LocationScoped.Should().BeEmpty("el administrador no tiene nada limitado a sede");
    }

    [Fact]
    public async Task SinElPermiso_noModificaNinguna_yNoVeNadaEditable()
    {
        var red = await ArrangeAsync();
        var cajero = await JefeDeCeibaAsync(red, rol: "cashier");

        (await FijarAsync(cajero, red.ListaCeiba, red.ConsultaId, 1m)).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        var listas = await cajero.GetFromJsonAsync<List<PriceListDto>>("/api/billing/catalog/price-lists");
        listas!.Should().OnlyContain(l => !l.Editable);
    }

    [Fact]
    public async Task ElOtroJefe_conAlcanceDeOrganizacion_sigueModificandoTodo()
    {
        // La clínica que no toca nada no nota el cambio: billing.pricing nace para toda la
        // organización en el jefe administrativo, igual que billing.supervise.
        var (admin, orgId) = await AdminOrgAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var resolver = scope.ServiceProvider.GetRequiredService<IPermissionResolver>();

        var jefe = await resolver.ResolveAsync(orgId, ["billing_supervisor"]);
        jefe.ScopeOf(PermissionCatalog.BillingPricing).Should().Be(PermissionScope.Organization);
        (await resolver.ResolveAsync(orgId, ["org_admin"])).ScopeOf(PermissionCatalog.BillingPricing)
            .Should().Be(PermissionScope.Organization);
        (await resolver.ResolveAsync(orgId, ["cashier"])).Has(PermissionCatalog.BillingPricing).Should().BeFalse();
        admin.Dispose();
    }

    private sealed record MyPermissionsProbe(IReadOnlyList<string> Permissions, IReadOnlyList<string> LocationScoped);

    private sealed record BootstrapProbe(Guid OrganizationId);

    private async Task<(HttpClient Client, Guid OrgId)> AdminOrgAsync()
    {
        await Task.Delay(800);
        var userId = Guid.NewGuid();
        fixture.Keycloak.RegisterUser(userId, "duenio", "duenio@imed.test");
        var bootstrapClient = fixture.CreateClientWithToken(
            fixture.Keycloak.IssueUserToken(userId, preferredUsername: "duenio"));
        var bootstrap = await (await bootstrapClient.PostAsJsonAsync("/api/organizations/bootstrap", new
        {
            name = "Clínica Sedes",
            nationalTaxId = "0801-1990-44444",
        })).Content.ReadFromJsonAsync<BootstrapProbe>();

        var token = fixture.Keycloak.IssueUserToken(
            userId, organizationId: bootstrap!.OrganizationId.ToString(), realmRoles: ["org_admin"]);
        return (fixture.CreateClientWithToken(token), bootstrap.OrganizationId);
    }
}
