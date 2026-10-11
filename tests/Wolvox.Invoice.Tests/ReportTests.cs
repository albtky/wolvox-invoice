using System.IO.Compression;
using System.Xml.Linq;
using Wolvox.Invoice.Adapters.Wolvox.Reports;
using Wolvox.Invoice.Api.Web;

namespace Wolvox.Invoice.Tests;

/// <summary>Rapor satırı (sınıflama, KDV kovaları, numara) ve Zirve Excel'i. Veriler sentetik.</summary>
public class ReportTests
{
    private static InvoiceReportReader.Header H(int kind, string? no = "PBE2026000000433", string? eNo = null, int? eUse = 1, int? eType = 1,
        int? eStatus = 2, decimal net = 1000m, decimal vat = 200m, decimal total = 1200m, bool fx = false, decimal? totalFx = null, bool cancelled = false) =>
        new(16045, kind, no, eNo, "{0F4E1C52-3A8B-4D77-9E21-6B0C5D8A1F93}", eStatus, eUse, eType, "SATIS",
            new DateTime(2026, 10, 5, 14, 3, 0), "CR00413", "MÜŞTERİ A.Ş.", "1234567890", "KOCAELİ", null, null,
            net, vat, total, fx, fx ? "$" : null, totalFx, fx ? 1 : null, cancelled, "ENTEGRASYON");

    [Theory]
    [InlineData(1, "SATIS", "GIDEN", "Satış Faturası")]
    [InlineData(3, "SATIS", "GIDEN", "Satış Faturası")]
    [InlineData(6, "ALIS_IADE", "GIDEN", "Alıştan İade Faturası")]
    [InlineData(5, "ALIS", "GELEN", "Alış Faturası")]
    [InlineData(2, "SATIS_IADE", "GELEN", "Satıştan İade Faturası")]
    public void Turler_YonVeZirveEvrakTuru(int kind, string type, string dir, string label) =>
        Assert.Equal((type, dir, label), InvoiceReportBuilder.Classify(kind));

    [Fact]
    public void Satis_KdvKovalari_EBelge_Doviz()
    {
        var vat = new List<InvoiceReportReader.VatLine>
        {
            new(16045, 20m, 900m, 180m, 0m), new(16045, 10m, 100m, 10m, 0m), new(16045, 18m, 0m, 0m, 0m),
        };
        var r = InvoiceReportBuilder.Build(H(1, fx: true, totalFx: 24.4444m, vat: 190m, total: 1190m), vat,
            new[] { new InvoiceReportReader.Rate(16045, "$", 49.0912m) }, "Kolay Fatura");
        Assert.Equal(("SATIS", "e-Fatura", "Gönderildi"), (r.Type, r.DocumentKind, r.EInvoiceState));
        Assert.Equal((900m, 180m, 100m, 10m), (r.Base20, r.Vat20, r.Base10, r.Vat10));
        Assert.Equal("0F4E1C52-3A8B-4D77-9E21-6B0C5D8A1F93", r.Ettn);
        Assert.Equal(("USD", 24.44m, 49.0912m), (r.Currency, r.TotalFx, r.Rate));
        Assert.Null(r.Note);
    }

    [Fact]
    public void Alis_AfNumarasi_Not_KdvSatiriYoksaBaslik()
    {
        var r = InvoiceReportBuilder.Build(H(5, no: "AF01537", eUse: null, eType: 1, eStatus: 1, vat: 0m, total: 1000m), [], [], "WOLVOX");
        Assert.Equal(("ALIS", "GELEN", "Kağıt / iç no"), (r.Type, r.Direction, r.DocumentKind));
        Assert.Equal(1000m, r.Base0);
        Assert.Contains("iç numarası", r.Note);
        var e = InvoiceReportBuilder.Build(H(5, no: "KBE2026000001056", eUse: null), [new(16045, 20m, 1000m, 200m, 0m)], [], "Kolay Fatura (alış)");
        Assert.Equal("e-Belge", e.DocumentKind);
        Assert.Null(e.Note);
    }

    [Fact]
    public void KdvDokumuTutmazsaNot()
    {
        var r = InvoiceReportBuilder.Build(H(1), [new(16045, 20m, 500m, 100m, 0m)], [], "WOLVOX");
        Assert.Contains("tutmuyor", r.Note);
    }

    [Fact]
    public void ZirveExcel_SayfaAdi_Baslik_TarihNoktali_SayiHucre()
    {
        var row = InvoiceReportBuilder.Build(H(1), [new(16045, 20m, 1000m, 200m, 0m)], [], "Kolay Fatura");
        var bytes = SimpleXlsx.Write("Sayfa1", InvoiceReportBuilder.ZirveHeaders, new[] { InvoiceReportBuilder.ZirveRow(row) }, InvoiceReportBuilder.ZirveWidths);
        using var zip = new ZipArchive(new MemoryStream(bytes));
        XNamespace ns = "http://schemas.openxmlformats.org/spreadsheetml/2006/main";
        var wb = XDocument.Load(zip.GetEntry("xl/workbook.xml")!.Open());
        Assert.Equal("Sayfa1", wb.Descendants(ns + "sheet").Single().Attribute("name")!.Value);
        var sheet = XDocument.Load(zip.GetEntry("xl/worksheets/sheet1.xml")!.Open());
        var rows = sheet.Descendants(ns + "row").ToList();
        Assert.Equal(2, rows.Count);
        string Cell(int r, string col) => rows[r].Elements(ns + "c").Single(c => c.Attribute("r")!.Value == col + (r + 1)).Value;
        Assert.Equal("Tarih", Cell(0, "A"));
        Assert.Equal("05.10.2026", Cell(1, "A"));
        Assert.Equal("Satış Faturası", Cell(1, "B"));
        Assert.Equal("1000", Cell(1, "N"));      // Matrah %20 sayı hücresi
        Assert.Equal("1200", Cell(1, "U"));      // Genel toplam
        Assert.Equal(InvoiceReportBuilder.ZirveHeaders.Length, rows[0].Elements(ns + "c").Count());
        Assert.Equal("AB", SimpleXlsx.Col(27));
    }
}
