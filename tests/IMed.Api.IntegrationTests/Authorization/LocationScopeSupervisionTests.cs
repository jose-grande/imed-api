using System.Net;
using System.Net.Http.Json;
using FluentAssertions;
using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Billing;
using IMed.Api.Domain.Authorization;
using IMed.Api.Domain.Billing.Accounts;
using IMed.Api.Infrastructure.Persistence;
using IMed.Api.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace IMed.Api.IntegrationTests.Authorization;

/// <summary>
/// Alcance por sede, fase 2: supervisar la facturación y administrar el inventario limitados a
/// las sedes del usuario. Y la regla del dueño: el administrador puede todo en todas las sedes,
/// esté asignado o no en Mi equipo.
/// </summary>
[Collection(ImedApiCollection.Name)]
public sealed class LocationScopeSupervisionTests(ImedApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private sealed record Red(
        Guid OrgId, HttpClient Admin, Guid Ceiba, Guid Tegucigalpa,
        Guid CajaCeiba, Guid CajaTegucigalpa, Guid ItemId, Guid CargoCeiba, Guid CargoTegucigalpa);

    private async Task<Red> ArrangeAsync()
    {
        var (admin, orgId) = await AdminOrgAsync();
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        var db = sp.GetRequiredService<AppDbContext>();

        var ceiba = TestSedes.Create(db, orgId, "LCE", "La Ceiba");
        ceiba.SetFiscalEstablishmentCode("003");
        db.OrganizationLocations.Add(ceiba);
        await db.SaveChangesAsync();
        var tegus = TestSedes.Create(db, orgId, "TGU2", "Tegucigalpa Norte");
        tegus.SetFiscalEstablishmentCode("004");
        db.OrganizationLocations.Add(tegus);
        await db.SaveChangesAsync();

        var setup = await sp.GetRequiredService<ProvisionFiscalRegimeHandler>()
            .HandleAsync(orgId, "HN_SAR_CAI", "08019999123456", "Clínica de Prueba");
        var exento = setup.TaxCodes.First(t => t.Code == "EXENTO").Id;
        var item = await sp.GetRequiredService<CreateBillableItemHandler>().HandleAsync(new CreateBillableItemCommand(
            orgId, "CONS_GEN", "Consulta general", "Service", exento, 600m, "Prepaid", "Global", null, null, null));

        var crearCaja = sp.GetRequiredService<CreateCashPointHandler>();
        var cajaCeiba = await crearCaja.HandleAsync(
            new CreateCashPointCommand(orgId, ceiba.Id, "CAJA-LCE", "Caja La Ceiba", "001", "Services", false, null));
        var cajaTegus = await crearCaja.HandleAsync(
            new CreateCashPointCommand(orgId, tegus.Id, "CAJA-TGU", "Caja Tegucigalpa", "001", "Services", false, null));

        var cuenta = await sp.GetRequiredService<OpenAccountHandler>().HandleAsync(
            new OpenAccountCommand(orgId, null, "pat-1", "Juan Pérez", $"enc-{Guid.NewGuid():N}", "Episode"));
        var capturar = sp.GetRequiredService<CaptureChargeHandler>();
        var enCeiba = await capturar.HandleAsync(new CaptureChargeCommand(
            orgId, cuenta.Id, item.Id, ChargeSourceKind.Encounter, "enc-lce", LocationId: ceiba.Id));
        var enTegus = await capturar.HandleAsync(new CaptureChargeCommand(
            orgId, cuenta.Id, item.Id, ChargeSourceKind.Encounter, "enc-tgu", LocationId: tegus.Id));

        return new Red(orgId, admin, ceiba.Id, tegus.Id, cajaCeiba.Id, cajaTegus.Id, item.Id,
            enCeiba.Charge!.Id, enTegus.Charge!.Id);
    }

    /// <summary>El administrador limita un permiso del rol a las sedes asignadas.</summary>
    private static async Task LimitarASedeAsync(Red red, string rol, string permiso)
    {
        (await red.Admin.PutAsJsonAsync($"/api/authorization/roles/{rol}/permissions", new
        {
            changes = new[] { new { permissionCode = permiso, enabled = true, scope = "Location" } },
        })).StatusCode.Should().Be(HttpStatusCode.NoContent);
    }

    /// <summary>Usuario con ese rol, asignado solo a La Ceiba.</summary>
    private async Task<HttpClient> DeCeibaAsync(Red red, string rol)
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

    [Fact]
    public async Task SupervisorDeSede_soloVeYAdministraLasCajasDeSuSede()
    {
        var red = await ArrangeAsync();
        await LimitarASedeAsync(red, "billing_supervisor", PermissionCatalog.BillingSupervise);
        var jefe = await DeCeibaAsync(red, "billing_supervisor");

        var cajas = await jefe.GetFromJsonAsync<List<CajaProbe>>("/api/billing/fiscal/cash-points");
        cajas!.Select(c => c.Id).Should().Equal(red.CajaCeiba);

        (await jefe.PostAsJsonAsync("/api/billing/fiscal/cash-points", new
        {
            locationId = red.Tegucigalpa, code = "CAJA-TGU-2", name = "Otra", emissionPointCode = "002", profile = "Services",
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await jefe.PostAsJsonAsync("/api/billing/fiscal/cash-points", new
        {
            locationId = red.Ceiba, code = "CAJA-LCE-2", name = "Caja 2 La Ceiba", emissionPointCode = "002", profile = "Services",
        })).StatusCode.Should().Be(HttpStatusCode.OK);

        var ajena = await jefe.PatchAsJsonAsync($"/api/billing/fiscal/cash-points/{red.CajaTegucigalpa}", new { active = false });
        ajena.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ajena.Content.ReadAsStringAsync()).Should().Contain("sede que no tiene asignada");
    }

    [Fact]
    public async Task SupervisorDeSede_reversaSoloLosCargosDeSuSede()
    {
        var red = await ArrangeAsync();
        await LimitarASedeAsync(red, "billing_supervisor", PermissionCatalog.BillingSupervise);
        var jefe = await DeCeibaAsync(red, "billing_supervisor");

        (await jefe.PostAsJsonAsync($"/api/billing/accounts/charges/{red.CargoTegucigalpa}/reverse", new { reason = "Error" }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await jefe.PostAsJsonAsync($"/api/billing/accounts/charges/{red.CargoCeiba}/reverse", new { reason = "Error" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task SupervisorDeSede_noTocaLoQueValeParaTodasLasSedes()
    {
        var red = await ArrangeAsync();
        await LimitarASedeAsync(red, "billing_supervisor", PermissionCatalog.BillingSupervise);
        var jefe = await DeCeibaAsync(red, "billing_supervisor");

        var ajustes = await jefe.PutAsJsonAsync("/api/billing/settings", new { followUpWindowDays = 10 });
        ajustes.StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await ajustes.Content.ReadAsStringAsync()).Should().Contain("todas las sedes");

        (await jefe.PatchAsJsonAsync($"/api/billing/catalog/items/{red.ItemId}", new
        {
            name = "Consulta", taxCodeId = Guid.NewGuid(), defaultPrice = 1m,
        })).StatusCode.Should().Be(HttpStatusCode.Forbidden, "el precio base vale para todas las sedes");

        (await jefe.GetAsync("/api/billing/reports/exceptions")).StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await jefe.GetAsync($"/api/billing/reports/cash?locationId={red.Tegucigalpa}")).StatusCode
            .Should().Be(HttpStatusCode.Forbidden);
        (await jefe.GetAsync("/api/billing/reports/cash")).StatusCode.Should().Be(HttpStatusCode.OK,
            "sin sede pedida, el reporte trae solo las suyas");
    }

    [Fact]
    public async Task ConAlcanceDeOrganizacion_elJefeSigueSupervisandoTodo()
    {
        // La clínica que no toca la matriz no nota nada.
        var red = await ArrangeAsync();
        var jefe = await DeCeibaAsync(red, "billing_supervisor");

        var cajas = await jefe.GetFromJsonAsync<List<CajaProbe>>("/api/billing/fiscal/cash-points");
        cajas!.Select(c => c.Id).Should().BeEquivalentTo([red.CajaCeiba, red.CajaTegucigalpa]);
        (await jefe.PostAsJsonAsync($"/api/billing/accounts/charges/{red.CargoTegucigalpa}/reverse", new { reason = "Error" }))
            .StatusCode.Should().Be(HttpStatusCode.OK);
        (await jefe.GetAsync("/api/billing/reports/exceptions")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task ElAdministrador_operaEnCualquierSede_aunqueNoEsteAsignado()
    {
        var red = await ArrangeAsync();

        var mias = await red.Admin.GetFromJsonAsync<List<SedeProbe>>("/api/locations/mine");
        mias!.Select(s => s.Id).Should().Contain([red.Ceiba, red.Tegucigalpa],
            "el selector de sede activa le ofrece todas");
        mias.Count(s => s.IsPrimary).Should().Be(1, "su sede principal sigue siendo la de Mi equipo");

        red.Admin.DefaultRequestHeaders.Add("X-IMed-Location", red.Tegucigalpa.ToString());
        (await red.Admin.GetAsync($"/api/billing/catalog/items/{red.ItemId}/price")).StatusCode
            .Should().Be(HttpStatusCode.OK, "puede elegir como sede activa una donde no está asignado");

        var cajero = await DeCeibaAsync(red, "cashier");
        (await cajero.GetFromJsonAsync<List<SedeProbe>>("/api/locations/mine"))!.Select(s => s.Id)
            .Should().Equal(red.Ceiba);
        cajero.DefaultRequestHeaders.Add("X-IMed-Location", red.Tegucigalpa.ToString());
        (await cajero.GetAsync($"/api/billing/catalog/items/{red.ItemId}/price")).StatusCode
            .Should().Be(HttpStatusCode.BadRequest, "los demás siguen limitados a sus sedes asignadas");
    }

    [Fact]
    public async Task GerenteDeInventarioDeSede_noVeTodasLasSedes_niCambiaLoGeneral()
    {
        var red = await ArrangeAsync();
        await LimitarASedeAsync(red, "inventory_manager", PermissionCatalog.InventoryManage);
        var gerente = await DeCeibaAsync(red, "inventory_manager");

        (await gerente.GetAsync("/api/inventory/stock?all=true")).StatusCode.Should().Be(HttpStatusCode.Forbidden);
        (await gerente.GetAsync("/api/inventory/stock")).StatusCode.Should().Be(HttpStatusCode.OK, "su sede sí");
        (await gerente.PutAsJsonAsync("/api/inventory/settings", new { adjustmentApprovalThreshold = 100m, expiryAlertDays = 30 }))
            .StatusCode.Should().Be(HttpStatusCode.Forbidden);

        (await red.Admin.GetAsync("/api/inventory/stock?all=true")).StatusCode.Should().Be(HttpStatusCode.OK);
    }

    [Fact]
    public async Task LaMatriz_soloLimitaASedeLosPermisosQueSeAplicanPorSede()
    {
        var red = await ArrangeAsync();
        (await red.Admin.PutAsJsonAsync("/api/authorization/roles/cashier/permissions", new
        {
            changes = new[] { new { permissionCode = PermissionCatalog.BillingCollect, enabled = true, scope = "Location" } },
        })).StatusCode.Should().Be(HttpStatusCode.BadRequest);

        await LimitarASedeAsync(red, "billing_supervisor", PermissionCatalog.BillingSupervise);
        await LimitarASedeAsync(red, "inventory_manager", PermissionCatalog.InventoryManage);
    }

    private sealed record CajaProbe(Guid Id, Guid LocationId);

    private sealed record SedeProbe(Guid Id, string Name, bool IsPrimary);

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
            name = "Clínica Supervisión",
            nationalTaxId = "0801-1990-55555",
        })).Content.ReadFromJsonAsync<BootstrapProbe>();

        var token = fixture.Keycloak.IssueUserToken(
            userId, organizationId: bootstrap!.OrganizationId.ToString(), realmRoles: ["org_admin"]);
        return (fixture.CreateClientWithToken(token), bootstrap.OrganizationId);
    }
}
