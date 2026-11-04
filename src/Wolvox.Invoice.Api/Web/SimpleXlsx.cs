using System.IO.Compression;
using System.Security;
using System.Text;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Tek sayfalık en küçük .xlsx (Office Open XML) yazıcısı: ek kütüphane gerekmez. Metin hücreleri satır içi metin
/// (inlineStr), sayılar sayı hücresi (#,##0.00 biçimi); ilk satır kalın başlık, donmuş. Excel, LibreOffice ve Zirve'nin
/// "Fatura Excel" aktarımı okur (Zirve sütunları kendi tanım tablosunda numarayla eşler; sayfa adı varsayılan "Sayfa1").
/// </summary>
public static class SimpleXlsx
{
    public static byte[] Write(string sheetName, IReadOnlyList<string> headers, IEnumerable<IReadOnlyList<object?>> rows, IReadOnlyList<double>? widths = null)
    {
        using var ms = new MemoryStream();
        using (var zip = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            Entry(zip, "[Content_Types].xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Types xmlns="http://schemas.openxmlformats.org/package/2006/content-types">
                <Default Extension="rels" ContentType="application/vnd.openxmlformats-package.relationships+xml"/>
                <Default Extension="xml" ContentType="application/xml"/>
                <Override PartName="/xl/workbook.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.sheet.main+xml"/>
                <Override PartName="/xl/worksheets/sheet1.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.worksheet+xml"/>
                <Override PartName="/xl/styles.xml" ContentType="application/vnd.openxmlformats-officedocument.spreadsheetml.styles+xml"/>
                </Types>
                """);
            Entry(zip, "_rels/.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/officeDocument" Target="xl/workbook.xml"/>
                </Relationships>
                """);
            Entry(zip, "xl/workbook.xml", $"""
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <workbook xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main" xmlns:r="http://schemas.openxmlformats.org/officeDocument/2006/relationships">
                <sheets><sheet name="{Esc(sheetName)}" sheetId="1" r:id="rId1"/></sheets>
                </workbook>
                """);
            Entry(zip, "xl/_rels/workbook.xml.rels", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <Relationships xmlns="http://schemas.openxmlformats.org/package/2006/relationships">
                <Relationship Id="rId1" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/worksheet" Target="worksheets/sheet1.xml"/>
                <Relationship Id="rId2" Type="http://schemas.openxmlformats.org/officeDocument/2006/relationships/styles" Target="styles.xml"/>
                </Relationships>
                """);
            // Stil 0: varsayılan · 1: kalın (başlık) · 2: #,##0.00 (format 4) · 3: 0.0000 (kur)
            Entry(zip, "xl/styles.xml", """
                <?xml version="1.0" encoding="UTF-8" standalone="yes"?>
                <styleSheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">
                <numFmts count="1"><numFmt numFmtId="164" formatCode="0.0000"/></numFmts>
                <fonts count="2"><font><sz val="11"/><name val="Calibri"/></font><font><b/><sz val="11"/><name val="Calibri"/></font></fonts>
                <fills count="2"><fill><patternFill patternType="none"/></fill><fill><patternFill patternType="gray125"/></fill></fills>
                <borders count="1"><border><left/><right/><top/><bottom/><diagonal/></border></borders>
                <cellStyleXfs count="1"><xf numFmtId="0" fontId="0" fillId="0" borderId="0"/></cellStyleXfs>
                <cellXfs count="4">
                <xf numFmtId="0" fontId="0" fillId="0" borderId="0" xfId="0"/>
                <xf numFmtId="0" fontId="1" fillId="0" borderId="0" xfId="0" applyFont="1"/>
                <xf numFmtId="4" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                <xf numFmtId="164" fontId="0" fillId="0" borderId="0" xfId="0" applyNumberFormat="1"/>
                </cellXfs>
                </styleSheet>
                """);

            var sb = new StringBuilder();
            sb.Append("""<?xml version="1.0" encoding="UTF-8" standalone="yes"?>""").Append('\n')
              .Append("""<worksheet xmlns="http://schemas.openxmlformats.org/spreadsheetml/2006/main">""")
              .Append("""<sheetViews><sheetView workbookViewId="0"><pane ySplit="1" topLeftCell="A2" activePane="bottomLeft" state="frozen"/></sheetView></sheetViews>""");
            if (widths is { Count: > 0 })
            {
                sb.Append("<cols>");
                for (var i = 0; i < widths.Count; i++)
                    sb.Append($"""<col min="{i + 1}" max="{i + 1}" width="{widths[i].ToString(System.Globalization.CultureInfo.InvariantCulture)}" customWidth="1"/>""");
                sb.Append("</cols>");
            }
            sb.Append("<sheetData>");
            var r = 1;
            AppendRow(sb, r++, headers.Cast<object?>().ToList(), header: true);
            foreach (var row in rows) AppendRow(sb, r++, row, header: false);
            sb.Append("</sheetData></worksheet>");
            Entry(zip, "xl/worksheets/sheet1.xml", sb.ToString());
        }
        return ms.ToArray();
    }

    /// <summary>Kur gibi 4 haneli gösterilecek sayı (stil 3).</summary>
    public readonly record struct Rate4(decimal Value);

    /// <summary>Biçimsiz (Genel) sayı hücresi: adet gibi 4 haneye kadar ondalığın olduğu, kuruş biçimi istenmeyen değerler (stil 0).</summary>
    public readonly record struct Plain(decimal Value);

    private static void AppendRow(StringBuilder sb, int r, IReadOnlyList<object?> cells, bool header)
    {
        sb.Append($"""<row r="{r}">""");
        for (var c = 0; c < cells.Count; c++)
        {
            var refName = Col(c) + r;
            switch (cells[c])
            {
                case null:
                    break;
                case decimal d:
                    sb.Append($"""<c r="{refName}" s="2"><v>{d.ToString(System.Globalization.CultureInfo.InvariantCulture)}</v></c>""");
                    break;
                case Plain p:
                    sb.Append($"""<c r="{refName}"><v>{p.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}</v></c>""");
                    break;
                case Rate4 k:
                    sb.Append($"""<c r="{refName}" s="3"><v>{k.Value.ToString(System.Globalization.CultureInfo.InvariantCulture)}</v></c>""");
                    break;
                case int or long:
                    sb.Append($"""<c r="{refName}"><v>{Convert.ToString(cells[c], System.Globalization.CultureInfo.InvariantCulture)}</v></c>""");
                    break;
                default:
                    var text = Convert.ToString(cells[c], System.Globalization.CultureInfo.InvariantCulture) ?? "";
                    sb.Append($"""<c r="{refName}" t="inlineStr"{(header ? " s=\"1\"" : "")}><is><t xml:space="preserve">{Esc(text)}</t></is></c>""");
                    break;
            }
        }
        sb.Append("</row>");
    }

    /// <summary>0 → A, 25 → Z, 26 → AA.</summary>
    public static string Col(int index)
    {
        var s = "";
        for (var n = index + 1; n > 0; n = (n - 1) / 26) s = (char)('A' + (n - 1) % 26) + s;
        return s;
    }

    /// <summary>XML'e uygun metin: kaçış + XML 1.0'da geçersiz kontrol karakterleri (sekme/satır sonu hariç) atılır.</summary>
    private static string Esc(string s)
    {
        var clean = new string(s.Where(ch => ch is '\t' or '\n' or '\r' || ch >= ' ').ToArray());
        return SecurityElement.Escape(clean) ?? "";
    }

    private static void Entry(ZipArchive zip, string name, string content)
    {
        var e = zip.CreateEntry(name, CompressionLevel.Optimal);
        using var w = new StreamWriter(e.Open(), new UTF8Encoding(false));
        w.Write(content);
    }
}
