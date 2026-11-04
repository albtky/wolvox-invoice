using System.Globalization;
using System.IO.Compression;
using System.Text;
using System.Xml;

namespace Wolvox.Invoice.Api.Web;

/// <summary>Excel'den okunan bir sayım satırı: <see cref="Row"/> = dosyadaki satır numarası (hata mesajları için).</summary>
public sealed record ImportRow(int Row, string? Code, string? Barcode, decimal Quantity);

/// <summary>Dosyada okunamayan satır ve nedeni.</summary>
public sealed record ImportProblem(int Row, string Reason);

public sealed record ImportParse(IReadOnlyList<ImportRow> Rows, IReadOnlyList<ImportProblem> Problems, string? Error);

/// <summary>
/// Sayım içeri alma: .xlsx dosyasının ilk sayfasını okur (ek kütüphane gerekmez; yalnızca System.IO.Compression + XML).
/// İlk dolu satır başlık sayılır; sütunlar başlık adından bulunur (büyük/küçük harf ve Türkçe karakter farkı gözetilmez):
/// "Stok kodu" (kod, stok no) · "Barkod" · "Sayılan adet" (adet, miktar). Kod ya da barkoddan en az biri + adet sütunu gerekir.
/// Excel'in sayı hücresine çevirdiği barkod (8,69E+12) tam sayıya geri çevrilir. Dosya yalnızca okunur; hiçbir şey çalıştırılmaz.
/// </summary>
public static class StockCountImport
{
    public const int MaxFileBytes = 5 * 1024 * 1024, MaxRows = 5000, MaxUncompressedBytes = 40 * 1024 * 1024;

    public static ImportParse Parse(byte[] file)
    {
        if (file.Length == 0) return Fail("Dosya boş.");
        if (file.Length > MaxFileBytes) return Fail("Dosya çok büyük (en fazla 5 MB).");
        if (file.Length < 4 || file[0] != (byte)'P' || file[1] != (byte)'K')
            return Fail("Bu bir .xlsx dosyası değil (eski .xls ya da CSV desteklenmez; Excel'de \"Farklı kaydet → Excel Çalışma Kitabı (.xlsx)\" yapın).");
        try
        {
            using var zip = new ZipArchive(new MemoryStream(file), ZipArchiveMode.Read);
            if (zip.Entries.Sum(e => e.Length) > MaxUncompressedBytes) return Fail("Dosya içeriği beklenenden büyük.");
            var sheetPath = FirstSheetPath(zip);
            if (sheetPath is null) return Fail("Dosyada sayfa bulunamadı.");
            var grid = ReadSheet(zip, sheetPath, ReadSharedStrings(zip));
            return Interpret(grid);
        }
        catch (Exception ex) when (ex is InvalidDataException or XmlException or IOException)
        {
            return Fail("Dosya okunamadı (bozuk ya da şifreli .xlsx).");
        }
    }

    private static ImportParse Fail(string message) => new([], [], message);

    // ---- Başlık + satır yorumlama ----

    private static ImportParse Interpret(SortedDictionary<int, Dictionary<int, string>> grid)
    {
        int codeCol = -1, barcodeCol = -1, qtyCol = -1, headerRow = -1;
        foreach (var (rowNo, cells) in grid)
        {
            if (cells.Count == 0) continue;
            foreach (var (col, text) in cells.OrderBy(c => c.Key))
            {
                var h = Norm(text);
                if (codeCol < 0 && h is "stokkodu" or "stokno" or "kod" or "urunkodu") codeCol = col;
                else if (barcodeCol < 0 && h is "barkod" or "barkodu" or "barkodno") barcodeCol = col;
                else if (qtyCol < 0 && h is "sayilanadet" or "adet" or "miktar" or "sayilan") qtyCol = col;
            }
            headerRow = rowNo;
            break;
        }
        if (headerRow < 0) return Fail("Dosyada veri yok.");
        if (qtyCol < 0 || (codeCol < 0 && barcodeCol < 0))
            return Fail("İlk satırda başlık bulunamadı. Gerekli sütunlar: \"Stok kodu\" ve/veya \"Barkod\" + \"Sayılan adet\" (indirdiğiniz sayım dosyasındaki gibi).");

        var rows = new List<ImportRow>();
        var problems = new List<ImportProblem>();
        foreach (var (rowNo, cells) in grid)
        {
            if (rowNo <= headerRow) continue;
            var code = Clean(codeCol < 0 ? null : cells.GetValueOrDefault(codeCol));
            var barcode = Clean(barcodeCol < 0 ? null : cells.GetValueOrDefault(barcodeCol));
            var qtyText = cells.GetValueOrDefault(qtyCol)?.Trim();
            if (code is null && barcode is null && string.IsNullOrEmpty(qtyText)) continue;   // boş satır
            if (code is null && barcode is null) { problems.Add(new(rowNo, "Stok kodu ya da barkod yok.")); continue; }
            if (string.IsNullOrEmpty(qtyText)) { problems.Add(new(rowNo, "Adet boş.")); continue; }
            if (!TryQuantity(qtyText, out var qty)) { problems.Add(new(rowNo, $"Adet sayı değil: {Short(qtyText)}")); continue; }
            if (qty < 0 || qty > StockCountService.MaxQuantity || decimal.Round(qty, 4) != qty)
            { problems.Add(new(rowNo, "Adet 0 ile 1.000.000 arasında, en çok 4 ondalık olmalı.")); continue; }
            if (rows.Count >= MaxRows) return Fail($"En fazla {MaxRows} satır içeri alınır; dosyayı bölün.");
            rows.Add(new ImportRow(rowNo, code, barcode, qty));
        }
        return new ImportParse(rows, problems, rows.Count == 0 && problems.Count == 0 ? "Dosyada sayım satırı yok." : null);
    }

    private static string Short(string s) => s.Length > 30 ? s[..30] + "…" : s;

    private static string? Clean(string? s)
    {
        s = s?.Trim();
        if (string.IsNullOrEmpty(s)) return null;
        // Excel sayı hücresi bilimsel gösterimle gelmiş olabilir (8.69E+12): tam sayıysa düz yaz
        if ((s.Contains('E') || s.Contains('e')) && decimal.TryParse(s, NumberStyles.Float, CultureInfo.InvariantCulture, out var d) && d == decimal.Truncate(d))
            return decimal.Truncate(d).ToString(CultureInfo.InvariantCulture);
        return s.Length > 100 ? s[..100] : s;
    }

    /// <summary>"1.5", "1,5", "1.234,5" (Türkçe), "1,234.5" (İngilizce) ve Excel'in ham sayısı.</summary>
    public static bool TryQuantity(string text, out decimal value)
    {
        text = text.Trim().Replace(" ", "").Replace(" ", "");
        var lastComma = text.LastIndexOf(','); var lastDot = text.LastIndexOf('.');
        if (lastComma >= 0 && lastDot >= 0) text = lastComma > lastDot ? text.Replace(".", "").Replace(',', '.') : text.Replace(",", "");
        else if (lastComma >= 0) text = text.Replace(',', '.');
        return decimal.TryParse(text, NumberStyles.AllowLeadingSign | NumberStyles.AllowDecimalPoint | NumberStyles.AllowExponent, CultureInfo.InvariantCulture, out value);
    }

    private static string Norm(string s)
    {
        var sb = new StringBuilder();
        foreach (var ch in s.Trim())
            sb.Append(ch switch
            {
                'İ' or 'I' or 'ı' => 'i', 'Ş' or 'ş' => 's', 'Ğ' or 'ğ' => 'g', 'Ü' or 'ü' => 'u', 'Ö' or 'ö' => 'o', 'Ç' or 'ç' => 'c',
                _ => char.ToLowerInvariant(ch),
            });
        return new string(sb.ToString().Where(char.IsAsciiLetterOrDigit).ToArray());
    }

    // ---- .xlsx okuma ----

    private static XmlReaderSettings Safe => new() { DtdProcessing = DtdProcessing.Prohibit, XmlResolver = null };

    /// <summary>İlk sayfanın zip içindeki yolu: workbook.xml'deki ilk sheet → ilişkiler dosyasındaki hedef.</summary>
    private static string? FirstSheetPath(ZipArchive zip)
    {
        var wb = zip.GetEntry("xl/workbook.xml");
        if (wb is null) return null;
        string? rid = null;
        using (var r = XmlReader.Create(wb.Open(), Safe))
            while (r.Read())
                if (r.NodeType == XmlNodeType.Element && r.LocalName == "sheet")
                {
                    rid = r.GetAttribute("id", "http://schemas.openxmlformats.org/officeDocument/2006/relationships");
                    break;
                }
        var rels = zip.GetEntry("xl/_rels/workbook.xml.rels");
        if (rid is not null && rels is not null)
            using (var r = XmlReader.Create(rels.Open(), Safe))
                while (r.Read())
                    if (r.NodeType == XmlNodeType.Element && r.LocalName == "Relationship" && r.GetAttribute("Id") == rid && r.GetAttribute("Target") is { } t)
                    {
                        var path = t.StartsWith('/') ? t.TrimStart('/') : "xl/" + t;
                        if (zip.GetEntry(path) is not null) return path;
                    }
        return zip.GetEntry("xl/worksheets/sheet1.xml") is not null ? "xl/worksheets/sheet1.xml" : null;
    }

    private static List<string> ReadSharedStrings(ZipArchive zip)
    {
        var list = new List<string>();
        var e = zip.GetEntry("xl/sharedStrings.xml");
        if (e is null) return list;
        using var r = XmlReader.Create(e.Open(), Safe);
        while (r.Read())
        {
            if (r.NodeType != XmlNodeType.Element || r.LocalName != "si") continue;
            list.Add(ReadText(r.ReadSubtree()));
        }
        return list;
    }

    /// <summary>Bir si/is öğesindeki t metinlerini birleştirir (zengin metinde parçalar halindedir).</summary>
    private static string ReadText(XmlReader sub)
    {
        using (sub)
        {
            var sb = new StringBuilder();
            while (sub.Read())
                if (sub.NodeType == XmlNodeType.Element && sub.LocalName == "t") sb.Append(sub.ReadElementContentAsString());
            return sb.ToString();
        }
    }

    private static SortedDictionary<int, Dictionary<int, string>> ReadSheet(ZipArchive zip, string path, List<string> shared)
    {
        var grid = new SortedDictionary<int, Dictionary<int, string>>();
        using var r = XmlReader.Create(zip.GetEntry(path)!.Open(), Safe);
        var lastRow = 0;
        while (r.Read())
        {
            if (r.NodeType != XmlNodeType.Element || r.LocalName != "c") continue;
            var type = r.GetAttribute("t");
            var (col, row) = SplitRef(r.GetAttribute("r") ?? "", ref lastRow);
            string? text = null;
            using (var c = r.ReadSubtree())
            {
                c.Read();
                while (c.Read())
                {
                    if (c.NodeType != XmlNodeType.Element) continue;
                    if (c.LocalName == "v") text = c.ReadElementContentAsString();
                    else if (c.LocalName == "is") text = ReadText(c.ReadSubtree());
                }
            }
            if (text is null || col < 0 || row > 1_000_000) continue;
            if (type == "s") text = int.TryParse(text, out var idx) && idx >= 0 && idx < shared.Count ? shared[idx] : "";
            else if (type == "b") text = text == "1" ? "1" : "0";
            if (!grid.TryGetValue(row, out var cells)) grid[row] = cells = new Dictionary<int, string>();
            cells[col] = text;
        }
        return grid;
    }

    /// <summary>"B12" → (1, 12). Geçersiz başvuruda sütun -1 döner.</summary>
    private static (int Col, int Row) SplitRef(string name, ref int lastRow)
    {
        int i = 0, col = 0;
        while (i < name.Length && char.IsAsciiLetter(name[i])) col = col * 26 + (char.ToUpperInvariant(name[i++]) - 'A' + 1);
        if (i == 0 || !int.TryParse(name.AsSpan(i), out var row) || row <= 0) return (-1, lastRow);
        lastRow = row;
        return (col - 1, row);
    }
}
