using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Wolvox.Invoice.Core.Production;

/// <summary>Önizlemedeki tek satırın sonucu. Status: ok · warning (içe alınabilir, uyarılı) · review (inceleme gerekli, içe alınmaz) · duplicate · error.</summary>
public sealed record ImportRow(int Row, string Status, string LegacyKey, string? OrderNo, string? Customer, string? CustomerKey, DateOnly? OrderDate, DateOnly? DueDate, DateOnly? ShipDate,
    string? SalesOrderNo, string? Drawing, string? Description, decimal? Quantity, string? Unit, string? ParentSuggestion, List<string> Marks, List<string> Warnings, List<string> Errors);

public sealed record ImportPreview(string Sheet, int HeaderRow, int Total, int Ok, int Warning, int Review, int Duplicate, int Error, List<ImportRow> Rows, List<string> UnmappedHeaders);

/// <summary>
/// Excel (ÜRETİM 2026) içe aktarma çözümleyicisi — saf mantık, veritabanına yazmaz. Tarayıcı çalışma sayfasını ham hücre dizisi olarak gönderir; sunucu her zaman kendisi
/// yeniden çözümler (istemcinin normalize ettiğine güvenilmez). Veri uydurulmaz: çözümlenemeyen miktar / tarih boş kalır ve satır "inceleme gerekli" olur;
/// cari adı otomatik cariye bağlanmaz (yalnızca normalize anahtar üretilir); "HAM-2025-007-01" → üst iş emri yalnızca ÖNERİdir; operasyon sütunlarındaki dolu hücreler
/// yalnızca işaret olarak taşınır (boş hücre "gerçekleşti" değildir, rota / gerçekleşme oluşturulmaz).
/// </summary>
public static partial class ShopImport
{
    public const int MaxRows = 5000, MaxCols = 80;

    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Başlık eşleştirmesi için: büyük harf (tr), noktalama / boşluk yok.</summary>
    public static string Norm(string? s)
    {
        if (string.IsNullOrWhiteSpace(s)) return "";
        var t = s.Trim().ToUpper(Tr);
        var sb = new StringBuilder();
        foreach (var c in t.Normalize(NormalizationForm.FormD))
            if (char.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark && char.IsLetterOrDigit(c)) sb.Append(c);
        return sb.ToString();
    }

    private static readonly Dictionary<string, string> Fields = new()
    {
        ["ISEMRINO"] = "orderNo", ["FIRMAADI"] = "customer", ["GTARIHI"] = "orderDate", ["TTARIHI"] = "dueDate", ["SEVKNO"] = "shipNo", ["SIPARISNO"] = "salesOrderNo",
        ["RESIMNO"] = "drawing", ["ISTANIMI"] = "description", ["MIKTAR"] = "qty", ["TEYIT"] = "confirm", ["SEVKTARIHI"] = "shipDate", ["ACIKLAMAYAPYER"] = "note",
    };
    // "ISL" gibi bilinen sabit başlık olmayanlar operasyon sütunu sayılır (sütun başlığı = operasyon adı); sayısal "gün" başlıkları (1..31) ve fiyat / kontrol sütunları değil
    private static readonly HashSet<string> NotOps = new() { "HMFIYAT", "FASONFIYAT", "KONTROL", "MLZ", "URETIM", "ISIL", "LAZER" };

    private static readonly string[] CompanySuffix = { "SANAYI", "SAN", "TICARET", "TIC", "ANONIM", "SIRKETI", "AS", "LTD", "STI", "LIMITED", "VE", "A", "S" };

    /// <summary>Cari adı için normalize anahtar (eşleştirme ÖNERİSİ için; otomatik bağlama yapılmaz).</summary>
    public static string CustomerKey(string? name)
    {
        var words = Regex.Split((name ?? "").ToUpper(Tr), @"[^\p{L}\p{N}]+").Where(w => w.Length > 0)
            .Select(w => Norm(w)).Where(w => w.Length > 0 && !CompanySuffix.Contains(w)).ToList();
        return string.Join(' ', words);
    }

    /// <summary>"8 ADET" → (8, ADET); "150" → (150, null); "1,5 KG" → (1.5, KG); çözümlenemez → null.</summary>
    public static (decimal Qty, string? Unit)? ParseQty(object? cell)
    {
        switch (cell)
        {
            case null: return null;
            case double d: return Good(d) ? ((decimal)d, null) : null;
            case decimal m: return m > 0 ? (m, null) : null;
            case int i: return i > 0 ? (i, null) : null;
            case long l: return l > 0 ? (l, null) : null;
        }
        var s = (cell.ToString() ?? "").Trim();
        if (s.Length == 0) return null;
        var m2 = QtyRegex().Match(s);
        if (!m2.Success) return null;
        var num = m2.Groups[1].Value.Replace(" ", "");
        // "1.500" (binlik) ile "1,5" / "1.5" (ondalık) ayrımı: tek ayırıcı + 3 hane + diğer ayırıcı yok → binlik
        if (num.Contains(',') && num.Contains('.')) num = num.Replace(".", "").Replace(',', '.');
        else if (num.Contains(',')) num = num.Replace(',', '.');
        else if (Regex.IsMatch(num, @"^\d{1,3}(\.\d{3})+$")) num = num.Replace(".", "");
        if (!decimal.TryParse(num, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var q) || q <= 0 || q > 1_000_000_000m || decimal.Round(q, 4) != q) return null;
        var unit = m2.Groups[2].Value.Trim();
        return (q, unit.Length == 0 ? null : unit.ToUpper(Tr));
    }

    private static bool Good(double d) => d > 0 && d <= 1e9 && !double.IsNaN(d);

    [GeneratedRegex(@"^\s*(\d+(?:[.,\s]\d+)*)\s*([A-Za-zÇĞİÖŞÜçğıöşü.]*)\s*$")]
    private static partial Regex QtyRegex();

    /// <summary>Excel seri sayısı (1900 sistemi), DateTime, ISO ya da gg.aa.yyyy metni → tarih; makul aralık (2000–2100) dışı / çözümlenemez → null.</summary>
    public static DateOnly? ParseDate(object? cell)
    {
        DateOnly? d = cell switch
        {
            null => null,
            DateTime dt => DateOnly.FromDateTime(dt),
            DateOnly dd => dd,
            double n when n >= 1 && n < 2958466 => DateOnly.FromDateTime(new DateTime(1899, 12, 30).AddDays(Math.Floor(n))),
            int n2 when n2 >= 1 => DateOnly.FromDateTime(new DateTime(1899, 12, 30).AddDays(n2)),
            long n3 when n3 >= 1 => DateOnly.FromDateTime(new DateTime(1899, 12, 30).AddDays(n3)),
            string s => DateOnly.TryParseExact(s.Trim(), new[] { "dd.MM.yyyy", "d.M.yyyy", "yyyy-MM-dd", "dd/MM/yyyy" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var v) ? v : null,
            _ => null,
        };
        return d is { Year: >= 2000 and <= 2100 } ? d : null;
    }

    /// <summary>"HAM-2025-007-01" → "HAM-2025-007" (yalnızca öneri; kod anlamı varsayılmaz). Alt kalemi olmayan kod için null.</summary>
    public static string? ParentSuggestion(string? orderNo)
    {
        var m = Regex.Match(orderNo ?? "", @"^([A-Za-z]+-\d{4}-\d{2,4})-(\d{1,3})$");
        return m.Success ? m.Groups[1].Value : null;
    }

    private static string Text(object? c) => c switch { null => "", double d when d == Math.Floor(d) && Math.Abs(d) < 1e15 => ((long)d).ToString(CultureInfo.InvariantCulture), _ => (c.ToString() ?? "").Trim() };

    /// <summary>
    /// Önizleme. <paramref name="rows"/>: ham hücre satırları (metin / sayı / tarih). Başlık satırı ilk 12 satırda "FİRMA ADI" içeren satırdır; başlığı boş sütunlar bir üst satırdan tamamlanır
    /// (ISISO sayfasında "İŞ EMRİ NO" bir satır yukarıdadır). <paramref name="exists"/>: bu eski kimlik (sayfa|iş emri no) depoda var mı (mükerrer).
    /// </summary>
    public static ImportPreview Preview(string sheet, IReadOnlyList<IReadOnlyList<object?>> rows, Func<string, bool> exists)
    {
        if (rows.Count > MaxRows + 12) throw new ArgumentException($"En çok {MaxRows} satır içe aktarılabilir.");
        var hdr = -1;
        for (var r = 0; r < Math.Min(12, rows.Count); r++)
            if (rows[r].Any(c => Norm(Text(c)) == "FIRMAADI")) { hdr = r; break; }
        if (hdr < 0) return new ImportPreview(sheet, -1, 0, 0, 0, 0, 0, 0, new(), new() { "Başlık satırı bulunamadı (\"FİRMA ADI\" sütunu gerekli)." });

        var cols = Math.Min(MaxCols, rows[hdr].Count);
        var map = new Dictionary<string, int>();
        var ops = new Dictionary<int, string>();
        var unmapped = new List<string>();
        for (var c = 0; c < cols; c++)
        {
            var h = Norm(Text(rows[hdr][c]));
            if (h.Length == 0 && hdr > 0 && c < rows[hdr - 1].Count) h = Norm(Text(rows[hdr - 1][c]));
            if (h.Length == 0) continue;
            if (Fields.TryGetValue(h, out var f)) { map.TryAdd(f, c); continue; }
            if (h.All(char.IsDigit) || NotOps.Contains(h)) continue;   // gün sütunları, fiyat, grup üst başlıkları
            ops[c] = Text(rows[hdr][c]).Length > 0 ? Text(rows[hdr][c]) : Text(rows[hdr - 1][c]);
            unmapped.Add(ops[c]);
        }
        var result = new List<ImportRow>();
        var seen = new HashSet<string>();
        for (var r = hdr + 1; r < rows.Count; r++)
        {
            var row = rows[r];
            object? Cell(string f) => map.TryGetValue(f, out var c) && c < row.Count ? row[c] : null;
            var orderNo = Text(Cell("orderNo"));
            if (orderNo.Length == 0) continue;   // boş / toplam satırı
            var warnings = new List<string>(); var errors = new List<string>(); var marks = new List<string>();
            var key = $"{sheet}|{orderNo}";
            var customer = Text(Cell("customer"));
            var qtyCell = Cell("qty"); var qty = ParseQty(qtyCell);
            if (qty is null && Text(qtyCell).Length == 0 && ParseQty(Cell("confirm")) is { } confirm)
            { qty = confirm; warnings.Add("Miktar boş; TEYİT sütunundaki değer önerildi."); }
            else if (qty is null && Text(qtyCell).Length > 0) warnings.Add($"Miktar çözümlenemedi: \"{Text(qtyCell)}\".");
            DateOnly? D(string f, string label)
            {
                var raw = Cell(f);
                if (Text(raw).Length == 0) return null;
                var d = ParseDate(raw);
                if (d is null) warnings.Add($"{label} çözümlenemedi: \"{Text(raw)}\".");
                return d;
            }
            var orderDate = D("orderDate", "G.TARİHİ"); var due = D("dueDate", "T.TARİHİ"); var ship = D("shipDate", "SEVK TARİHİ");
            if (orderNo.Length > 40 || !Regex.IsMatch(orderNo, @"^[\p{L}\p{N}][\p{L}\p{N} ._/\-]*$")) errors.Add("İş emri no geçersiz.");
            if (customer.Length == 0) warnings.Add("Firma adı boş.");
            if (orderDate is { } od && due is { } du && du < od) warnings.Add("Termin tarihi sipariş tarihinden önce.");
            foreach (var (c, name) in ops) if (c < row.Count && Text(row[c]).Length > 0) marks.Add($"{name}: {Text(row[c])}");
            string status;
            if (errors.Count > 0) status = "error";
            else if (!seen.Add(key) || exists(key)) { status = "duplicate"; }
            else if (qty is null) { status = "review"; warnings.Add("Miktar bulunamadı: inceleme gerekli (içe alınmaz)."); }
            else status = warnings.Count > 0 ? "warning" : "ok";
            result.Add(new ImportRow(r + 1, status, key, orderNo, customer.Length == 0 ? null : customer, customer.Length == 0 ? null : CustomerKey(customer), orderDate, due, ship,
                Text(Cell("salesOrderNo")) is { Length: > 0 } so ? so : null, Text(Cell("drawing")) is { Length: > 0 } dr ? dr : null,
                Text(Cell("description")) is { Length: > 0 } ds ? ds : null, qty?.Qty, qty?.Unit, ParentSuggestion(orderNo), marks, warnings, errors));
        }
        int N(string s) => result.Count(x => x.Status == s);
        return new ImportPreview(sheet, hdr + 1, result.Count, N("ok"), N("warning"), N("review"), N("duplicate"), N("error"), result, unmapped);
    }
}
