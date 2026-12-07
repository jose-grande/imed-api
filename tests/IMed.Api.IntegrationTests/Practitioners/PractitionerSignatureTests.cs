using System.Text;
using FluentAssertions;
using IMed.Api.Application.Abstractions;
using IMed.Api.Application.Practitioners;
using IMed.Api.Domain.Practitioners;
using IMed.Api.Infrastructure.Pdf;
using IMed.Api.Infrastructure.Persistence;
using IMed.Api.IntegrationTests.Infrastructure;
using Microsoft.Extensions.DependencyInjection;
using SixLabors.ImageSharp;
using SixLabors.ImageSharp.PixelFormats;
using Xunit;

namespace IMed.Api.IntegrationTests.Practitioners;

/// <summary>
/// Firma y sello del profesional en la receta y en el informe de laboratorio. Pedido de los
/// médicos y de los microbiólogos. La regla que importa: cada quien carga la suya, y nadie la de otro.
/// </summary>
[Collection(ImedApiCollection.Name)]
public sealed class PractitionerSignatureTests(ImedApiFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetStateAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<(Guid Org, Guid Medico, Guid Otro)> ArrangeAsync()
    {
        var org = Guid.NewGuid();
        var medico = Guid.NewGuid();
        var otro = Guid.NewGuid();
        using var scope = fixture.Factory.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.UserPractitionerAssignments.Add(UserPractitionerAssignment.Create(medico, org, "pract-medico"));
        db.UserPractitionerAssignments.Add(UserPractitionerAssignment.Create(otro, org, "pract-otro"));
        await db.SaveChangesAsync();
        return (org, medico, otro);
    }

    private async Task<T> ConAsync<T>(Func<MySignatureHandler, IPractitionerSignatureRepository, Task<T>> f)
    {
        using var scope = fixture.Factory.Services.CreateScope();
        var sp = scope.ServiceProvider;
        return await f(sp.GetRequiredService<MySignatureHandler>(), sp.GetRequiredService<IPractitionerSignatureRepository>());
    }

    [Fact]
    public async Task ElMedico_cargaSuFirma_yQuedaAtadaASuPractitioner_noAlDeOtro()
    {
        var (org, medico, otro) = await ArrangeAsync();

        var r = await ConAsync((h, _) => h.SetAsync(medico, org, Png(300, 120), "firma.png"));
        r.Success.Should().BeTrue(r.Error);

        (await ConAsync((_, repo) => repo.GetAsync(org, "pract-medico"))).Should().NotBeNull();
        (await ConAsync((_, repo) => repo.GetAsync(org, "pract-otro"))).Should().BeNull();
        (await ConAsync((h, _) => h.GetInfoAsync(otro, org))).Should().BeNull("otro usuario no ve ni usa la firma ajena");
        (await ConAsync((h, _) => h.GetInfoAsync(medico, org)))!.FileName.Should().Be("firma.png");
    }

    [Fact]
    public async Task Reemplazar_yQuitar()
    {
        var (org, medico, _) = await ArrangeAsync();
        await ConAsync((h, _) => h.SetAsync(medico, org, Png(300, 120), "vieja.png"));
        await ConAsync((h, _) => h.SetAsync(medico, org, Jpeg(400, 160), "nueva.jpg"));

        var info = await ConAsync((h, _) => h.GetInfoAsync(medico, org));
        info!.ContentType.Should().Be("image/jpeg");
        info.FileName.Should().Be("nueva.jpg");

        (await ConAsync((h, _) => h.RemoveAsync(medico, org))).Should().BeTrue();
        (await ConAsync((_, repo) => repo.GetAsync(org, "pract-medico"))).Should().BeNull();
        (await ConAsync((h, _) => h.RemoveAsync(medico, org))).Should().BeFalse();
    }

    [Fact]
    public async Task SinPerfilProfesional_noHayAQuienAtarLaFirma()
    {
        var (org, _, _) = await ArrangeAsync();
        var r = await ConAsync((h, _) => h.SetAsync(Guid.NewGuid(), org, Png(300, 120), "firma.png"));
        r.Success.Should().BeFalse();
        r.Error.Should().Be(MySignatureHandler.NoPractitionerMessage);
    }

    [Fact]
    public async Task Rechaza_loQueNoEsImagen_yLaImagenDiminuta()
    {
        var (org, medico, _) = await ArrangeAsync();
        (await ConAsync((h, _) => h.SetAsync(medico, org, Encoding.UTF8.GetBytes("no soy imagen"), "firma.png")))
            .Success.Should().BeFalse();
        (await ConAsync((h, _) => h.SetAsync(medico, org, Png(20, 20), "firma.png")))
            .Success.Should().BeFalse();
    }

    // ── Documentos ──────────────────────────────────────────────────────────

    private static readonly PdfLogo Firma = new(Png(300, 120), "image/png", "firma-test-1");

    [Fact]
    public void LaReceta_conFirma_incrustaLaImagen_ySinFirmaNo()
    {
        var renderer = new PrescriptionPdfRenderer();
        PrescriptionPdfModel Modelo(PdfLogo? firma) => new(
            new PdfOrgInfo("Clínica", null),
            new PdfPractitionerInfo("Nelson Pérez", "Dr.", "12345", null, firma),
            new PdfPatientInfo("Juan Pérez", "1990-01-01", "male", "DNI", "0801"),
            [new PdfMedicationItem("Amoxicilina 500 mg", "1 cápsula cada 8 horas", "Oral", "21", null)],
            DateTimeOffset.UtcNow);

        Imagenes(renderer.Render(Modelo(Firma))).Should().Be(1);
        Imagenes(renderer.Render(Modelo(null))).Should().Be(0);
    }

    [Fact]
    public void ElInforme_llevaLaFirmaDeCadaValidador_yUnaImagenRotaNoTumbaElDocumento()
    {
        var rota = new PdfLogo(Encoding.UTF8.GetBytes("rota"), "image/png", "firma-rota");
        var modelo = new LabReportPdfModel(
            new PdfOrgInfo("Laboratorio", null),
            new PdfPatientInfo("Juan Pérez", "1990-01-01", "male", "DNI", "0801"),
            [new PdfReportArea("Hematología", [new PdfReportBlock("Hemograma", "Lic. Ana", [
                new PdfReportSubsection(null, [new PdfReportLine("Hemoglobina", "14", "g/dL", "13 – 17", "", false)])])])],
            PrintedAt: DateTimeOffset.UtcNow,
            Validators: [
                new PdfPractitionerInfo("Ana López", "Lic.", "MB-1", null, Firma),
                new PdfPractitionerInfo("Luis Castro", "Lic.", "MB-2", null, rota),
            ]);

        var pdf = new LabReportPdfRenderer(new RecordingClinicClock()).Render(modelo);

        Imagenes(pdf).Should().Be(1);
    }

    /// <summary>Imágenes incrustadas en el PDF (objetos /Subtype /Image).</summary>
    private static int Imagenes(byte[] pdf)
    {
        var texto = Encoding.Latin1.GetString(pdf);
        var n = 0;
        for (var i = texto.IndexOf("/Subtype /Image", StringComparison.Ordinal); i >= 0;
             i = texto.IndexOf("/Subtype /Image", i + 1, StringComparison.Ordinal))
        {
            n++;
        }
        return n;
    }

    private static byte[] Png(int w, int h)
    {
        using var img = new Image<Rgba32>(w, h, new Rgba32(255, 255, 255, 255));
        using var ms = new MemoryStream();
        img.SaveAsPng(ms);
        return ms.ToArray();
    }

    private static byte[] Jpeg(int w, int h)
    {
        using var img = new Image<Rgba32>(w, h, new Rgba32(255, 255, 255, 255));
        using var ms = new MemoryStream();
        img.SaveAsJpeg(ms);
        return ms.ToArray();
    }
}
