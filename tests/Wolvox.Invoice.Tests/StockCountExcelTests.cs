using System.IO.Compression;
using System.Text;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.StockCount;

namespace Wolvox.Invoice.Tests;

/// <summary>Sayım Excel dökümü (dışa aktarma) ve Excel'den içeri alma (xlsx okuyucu). Veriler sentetik; WOLVOX'a dokunmaz.</summary>
public class StockCountExcelTests
{
    private static StockCountItem Item(string code, string? name, string? barcode, decimal counted, int scans = 1) =>
        new("s1", code.GetHashCode(), code, name, barcode, counted, scans, DateTimeOffset.Now, "u");

    /// <summary>Elle xlsx: satırlar → hücre listesi; metin paylaşımlı dizgede, sayı ham değer (Excel'in kaydettiği gibi).</summary>
    private static byte[] Workbook(string[][] rows, bool sharedStrings = true, bool noRefAttr = false)
    {
        var shared = new List<string>();
        var sb = new StringBuilder("<?xml version=\"1.0\"?><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData>");
        for (var r = 0; r < rows.Length; r++)
        {
            sb.Append($"<row r=\"{r + 1}\">");
            for (var c = 0; c < rows[r].Length; c++)
            {
                var v = rows[r][c];
                if (v is null) continue;
                var cellRef = noRefAttr ? "" : $" r=\"{SimpleXlsx.Col(c)}{r + 1}\"";
                if (v.StartsWith('#')) sb.Append($"<c{cellRef}><v>{v[1..]}</v></c>");   // '#' ile başlayan: sayı hücresi
                else if (sharedStrings) { shared.Add(v); sb.Append($"<c{cellRef} t=\"s\"><v>{shared.Count - 1}</v></c>"); }
                else sb.Append($"<c{cellRef} t=\"inlineStr\"><is><t>{System.Security.SecurityElement.Escape(v)}</t></is></c>");
            }
            sb.Append("</row>");
        }
        sb.Append("</sheetData></worksheet>");
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string name, string text) { using var w = new StreamWriter(zip.CreateEntry(name).Open(), new UTF8Encoding(false)); w.Write(text); }
            Add("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\" xmlns:r=\"http://schemas.openxmlformats.org/officeDocument/2006/relationships\"><sheets><sheet name=\"Liste\" sheetId=\"1\" r:id=\"rId7\"/></sheets></workbook>");
            Add("xl/_rels/workbook.xml.rels", "<Relationships xmlns=\"http://schemas.openxmlformats.org/package/2006/relationships\"><Relationship Id=\"rId7\" Type=\"x\" Target=\"worksheets/sheet3.xml\"/></Relationships>");
            Add("xl/worksheets/sheet3.xml", sb.ToString());
            if (sharedStrings)
                Add("xl/sharedStrings.xml", "<sst xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\">"
                    + string.Concat(shared.Select(s => $"<si><t>{System.Security.SecurityElement.Escape(s)}</t></si>")) + "</sst>");
        }
        return ms.ToArray();
    }

    [Fact]
    public void Disari_Aktarilan_Dosya_Ayni_Haliyle_Geri_Okunur()
    {
        var items = new[]
        {
            Item("ST00002", "ÇİFT BARKODLU ÜRÜN", "8690000000024", 3.5m, 2),
            Item("ST00001", "Birinci ürün", null, 12m),
            Item("ST00003", "Ondalık", "8690000000031", 0.0125m),
        };
        var parse = StockCountImport.Parse(StockCountExport.Build(items));
        Assert.Null(parse.Error);
        Assert.Empty(parse.Problems);
        Assert.Equal(["ST00001", "ST00002", "ST00003"], parse.Rows.Select(r => r.Code).ToArray());   // kod sırasıyla
        Assert.Equal([12m, 3.5m, 0.0125m], parse.Rows.Select(r => r.Quantity).ToArray());
        Assert.Equal([null, "8690000000024", "8690000000031"], parse.Rows.Select(r => r.Barcode).ToArray());
    }

    [Fact]
    public void Disari_Aktarma_Bos_Sayimda_Yalnizca_Baslik_Yazar_Ve_Geri_Okuma_Satir_Yok_Der()
    {
        var parse = StockCountImport.Parse(StockCountExport.Build([]));
        Assert.Equal("Dosyada sayım satırı yok.", parse.Error);
    }

    [Fact]
    public void Dosya_Adi_Basliktan_Turetilir_Turkce_Karakter_Atilir()
    {
        var s = new StockCountSession("s1", "Ana Depo – Şubat 2026", "ANA", StockCountStatus.Open, "u", DateTimeOffset.Now, DateTimeOffset.Now);
        Assert.Matches(@"^sayim-anadepoubat2026-\d{8}-\d{4}\.xlsx$", StockCountExport.FileName(s, DateTimeOffset.Now).Replace("ş", "u"));
        Assert.StartsWith("sayim-liste-", StockCountExport.FileName(s with { Title = "–––" }, DateTimeOffset.Now));
    }

    [Fact]
    public void Baslik_Turkce_Ve_Buyuk_Harf_Farkini_Gozetmez_Ve_Sutun_Sirasi_Serbesttir()
    {
        var file = Workbook([["MİKTAR", "BARKOD", "STOK KODU"], ["#5", "8690000000017", "ST1"], ["#2", "8690000000024", "ST2"]]);
        var parse = StockCountImport.Parse(file);
        Assert.Null(parse.Error);
        Assert.Equal([("ST1", "8690000000017", 5m), ("ST2", "8690000000024", 2m)], parse.Rows.Select(r => (r.Code, r.Barcode, r.Quantity)).ToArray());
    }

    [Fact]
    public void Yalniz_Barkod_Ve_Adet_Yeterli_Satir_Numaralari_Dosyadaki_Gibi()
    {
        var parse = StockCountImport.Parse(Workbook([["Barkod", "Adet"], ["8690000000017", "#1"], [null!, null!], ["8690000000024", "#4"]]));
        Assert.Equal([2, 4], parse.Rows.Select(r => r.Row).ToArray());   // boş 3. satır atlanır, numaralar dosyadaki
        Assert.All(parse.Rows, r => Assert.Null(r.Code));
    }

    [Fact]
    public void Excel_Bilimsel_Gosterimli_Barkodu_Tam_Sayiya_Cevirir()
    {
        var parse = StockCountImport.Parse(Workbook([["Barkod", "Adet"], ["#8.690000000017E+12", "#1"]]));
        Assert.Equal("8690000000017", Assert.Single(parse.Rows).Barcode);
    }

    [Theory]
    [InlineData("1,5", 1.5)]
    [InlineData("1.5", 1.5)]
    [InlineData("1.234,5", 1234.5)]
    [InlineData("1,234.5", 1234.5)]
    [InlineData("12", 12)]
    [InlineData("0", 0)]
    public void Adet_Turkce_Ve_Ingilizce_Bicimde_Okunur(string text, double expected)
    {
        Assert.True(StockCountImport.TryQuantity(text, out var q));
        Assert.Equal((decimal)expected, q);
    }

    [Fact]
    public void Gecersiz_Satirlar_Nedeniyle_Listelenir_Gecerliler_Alinir()
    {
        var parse = StockCountImport.Parse(Workbook([
            ["Stok kodu", "Sayılan adet"],
            ["ST1", "#2"],
            ["ST2", "abc"],        // sayı değil
            ["ST3", "#-1"],        // eksi
            ["ST4", "#1.00001"],   // 5 ondalık
            ["ST5", "#9999999"],   // sınır üstü
            ["", "#4"],            // kod yok
            ["ST7", ""],           // adet boş
        ], sharedStrings: false));
        Assert.Equal(["ST1"], parse.Rows.Select(r => r.Code).ToArray());
        Assert.Equal([3, 4, 5, 6, 7, 8], parse.Problems.Select(p => p.Row).ToArray());
        Assert.Contains("sayı değil", parse.Problems[0].Reason);
    }

    [Fact]
    public void Hucrede_Referans_Yoksa_Satir_Sirasiyla_Okunmaz_Dosya_Hatasi_Degil_Bos_Sonuc()
    {
        // r özniteliği olmayan hücreler geçersiz sayılır (yanlış sütuna yazmak yerine atlanır)
        var parse = StockCountImport.Parse(Workbook([["Stok kodu", "Adet"], ["ST1", "#1"]], noRefAttr: true));
        Assert.NotNull(parse.Error);
        Assert.Empty(parse.Rows);
    }

    [Fact]
    public void Baslik_Yoksa_Acik_Hata_Verir()
    {
        var parse = StockCountImport.Parse(Workbook([["Ürün", "Tutar"], ["x", "#1"]]));
        Assert.Contains("Gerekli sütunlar", parse.Error);
    }

    [Fact]
    public void Xlsx_Olmayan_Bos_Ve_Bozuk_Dosyalar_Reddedilir()
    {
        Assert.Equal("Dosya boş.", StockCountImport.Parse([]).Error);
        Assert.Contains(".xlsx dosyası değil", StockCountImport.Parse(Encoding.UTF8.GetBytes("Stok kodu;Adet\nST1;2")).Error);
        Assert.Contains("okunamadı", StockCountImport.Parse([(byte)'P', (byte)'K', 3, 4, 1, 2, 3, 4, 5]).Error);
        Assert.Contains("çok büyük", StockCountImport.Parse(new byte[StockCountImport.MaxFileBytes + 1]).Error);
    }

    [Fact]
    public void Satir_Siniri_Asilirsa_Dosya_Reddedilir()
    {
        var rows = new List<string[]> { new[] { "Stok kodu", "Adet" } };
        for (var i = 0; i < StockCountImport.MaxRows + 1; i++) rows.Add([$"ST{i}", "#1"]);
        Assert.Contains("En fazla", StockCountImport.Parse(Workbook(rows.ToArray(), sharedStrings: false)).Error);
    }

    [Fact]
    public void Xml_Dis_Varlik_Saldirisi_Calistirilmaz()
    {
        // DOCTYPE içeren sayfa: DTD yasak → okuma hatası (dosya okunamadı), dışarıdan dosya/adres okunmaz
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, true))
        {
            void Add(string n, string t) { using var w = new StreamWriter(zip.CreateEntry(n).Open(), new UTF8Encoding(false)); w.Write(t); }
            Add("xl/workbook.xml", "<workbook xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheets><sheet name=\"a\" sheetId=\"1\"/></sheets></workbook>");
            Add("xl/worksheets/sheet1.xml", "<!DOCTYPE x [<!ENTITY e SYSTEM \"file:///C:/Windows/win.ini\">]><worksheet xmlns=\"http://schemas.openxmlformats.org/spreadsheetml/2006/main\"><sheetData><row r=\"1\"><c r=\"A1\" t=\"inlineStr\"><is><t>&e;</t></is></c></row></sheetData></worksheet>");
        }
        Assert.Contains("okunamadı", StockCountImport.Parse(ms.ToArray()).Error);
    }
}
