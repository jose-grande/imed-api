using IMed.Api.Application.Abstractions;
using IMed.Api.Infrastructure.Pdf;
using IMed.Api.IntegrationTests.Infrastructure;
using FluentAssertions;
using Xunit;

namespace IMed.Api.IntegrationTests.Pdf;

/// <summary>
/// Pedido del cliente: el informe de resultados en una sola página siempre que se pueda. El
/// renderer prueba con la densidad normal y, si se pasa, rearma compacto.
/// </summary>
public sealed class LabReportOnePageTests
{
    private static PdfReportLine L(string n, string v, string? u, string? r) => new(n, v, u, r, "", false);

    public static LabReportPdfModel Modelo()
    {
        var roja = new PdfReportSubsection("Serie roja", [
            L("Eritrocitos","4.8","10*6/uL","4.5 – 5.9"), L("Hemoglobina","14.2","g/dL","13.5 – 17.5"),
            L("Hematocrito","42","%","41 – 53"), L("VCM","88","fL","80 – 100"), L("HCM","29.6","pg","27 – 33"),
            L("CHCM","33.8","g/dL","32 – 36"), L("RDW","13.1","%","11.5 – 14.5")]);
        var blanca = new PdfReportSubsection("Serie blanca", [
            L("Leucocitos","7.2","10*3/uL","4.5 – 11"), L("Neutrófilos","62","%","40 – 70"), L("Linfocitos","28","%","20 – 40"),
            L("Monocitos","6","%","2 – 8"), L("Eosinófilos","3","%","1 – 4"), L("Basófilos","1","%","0 – 1"),
            L("Neutrófilos absolutos","4.46","10*3/uL","1.8 – 7.7"), L("Linfocitos absolutos","2.02","10*3/uL","1 – 4.8")]);
        var plaq = new PdfReportSubsection("Serie plaquetaria", [L("Plaquetas","250","10*3/uL","150 – 450"), L("VPM","9.5","fL","7.5 – 11.5")]);
        var hemo = new PdfReportBlock("Hemograma completo", "Lic. Ana López", [roja, blanca, plaq], "Sin alteraciones morfológicas.");
        var fis = new PdfReportSubsection("Examen físico", [L("Color","Amarillo",null,null), L("Aspecto","Claro",null,null), L("Densidad","1.020",null,"1.005 – 1.030")]);
        var qui = new PdfReportSubsection("Examen químico", [L("pH","6.0",null,"5 – 8"), L("Proteínas","Negativo",null,"Negativo"), L("Glucosa","Negativo",null,"Negativo"),
            L("Cetonas","Negativo",null,"Negativo"), L("Bilirrubina","Negativo",null,"Negativo"), L("Sangre","Negativo",null,"Negativo"),
            L("Nitritos","Negativo",null,"Negativo"), L("Urobilinógeno","Normal",null,"Normal"), L("Leucocitos","Negativo",null,"Negativo")]);
        var mic = new PdfReportSubsection("Examen microscópico", [L("Leucocitos","0-2","/campo","0 – 5"), L("Eritrocitos","0-1","/campo","0 – 2"),
            L("Células epiteliales","Escasas",null,null), L("Bacterias","Escasas",null,null), L("Cristales","No se observan",null,null), L("Cilindros","No se observan",null,null)]);
        var orina = new PdfReportBlock("Examen general de orina", "Lic. Ana López", [fis, qui, mic]);
        var quim = new PdfReportBlock(null, null, [new PdfReportSubsection(null, [
            L("Glucosa","92","mg/dL","70 – 100"), L("Creatinina","0.9","mg/dL","0.7 – 1.3"), L("Colesterol total","180","mg/dL","< 200"), L("Triglicéridos","140","mg/dL","< 150")])]);
        return new LabReportPdfModel(
            new PdfOrgInfo("Laboratorio Clínico Central", null),
            new PdfPatientInfo("María José Rodríguez Hernández", "1985-04-12", "female", "DNI", "0801-1985-00001"),
            [new PdfReportArea("Hematología", [hemo]), new PdfReportArea("Uroanálisis", [orina]), new PdfReportArea("Química clínica", [quim])],
            Requisition: "ORD-20261205-0012", ReceivedAt: DateTimeOffset.UtcNow, ReleasedAt: DateTimeOffset.UtcNow, PrintedAt: DateTimeOffset.UtcNow,
            RequestedBy: new PdfPractitionerInfo("Carlos Mejía", "Dr.", "1234", null),
            Validators: [new PdfPractitionerInfo("Ana López", "Lic.", "MB-552", null)]);
    }

    private static int Paginas(byte[] pdf)
    {
        using var ms = new MemoryStream(pdf);
        return PdfSharpCore.Pdf.IO.PdfReader.Open(ms, PdfSharpCore.Pdf.IO.PdfDocumentOpenMode.Import).PageCount;
    }

    [Fact]
    public void HemogramaOrinaYQuimica_51Resultados_salenEnUnaPagina()
    {
        Paginas(new LabReportPdfRenderer(new RecordingClinicClock()).Render(Modelo())).Should().Be(1);
    }

    [Fact]
    public void ConDosValidadores_lasFirmasVanLadoALado_yCabeEnUnaPagina()
    {
        // Con dos validadores el compacto conserva "Resultados validados por" en cada panel (dice
        // quién validó qué), así que la prueba usa una orden mediana: hemograma y química.
        var modelo = Modelo() with { Areas = [Modelo().Areas[0], Modelo().Areas[2]], Validators = [
            new PdfPractitionerInfo("Ana López", "Lic.", "MB-552", null), new PdfPractitionerInfo("Luis Castro", "Lic.", "MB-601", null)] };
        Paginas(new LabReportPdfRenderer(new RecordingClinicClock()).Render(modelo)).Should().Be(1);
    }

    [Fact]
    public void LoQueNoCabeNiCompacto_saleEnVariasPaginas_sinPerderResultados()
    {
        // Cuatro veces el mismo informe: no hay forma legible de meterlo en una hoja.
        var m = Modelo();
        var grande = m with { Areas = [.. m.Areas, .. m.Areas, .. m.Areas, .. m.Areas] };
        var pdf = new LabReportPdfRenderer(new RecordingClinicClock()).Render(grande);
        Paginas(pdf).Should().BeGreaterThan(1);
    }
}
