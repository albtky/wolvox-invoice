using System.Globalization;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Cards;

namespace Wolvox.Invoice.Api.Web;

/// <summary>Stok ekle → "Sanal pazar fiyatı": kullanıcının pazar yeri arama sayfasından kopyalayıp yapıştırdığı metin.</summary>
public sealed class MarketPasteRequest
{
    public string? Name { get; set; }
    public string? Text { get; set; }
}

/// <summary>Yapıştırılan sayfa metninden okunan bir ürün. <see cref="PriceTry"/> liste (sayfada görünen) fiyat; <see cref="CartPriceTry"/> "SEPETTE" fiyatı varsa o.</summary>
public sealed record PastedOffer(string Title, decimal PriceTry, decimal? CartPriceTry, bool? Exact, string? SpecNote, int Relevance);

/// <summary>
/// Pazar yerlerinin arama sayfası, otomatik okumaya (sunucudan, Selenium'suz) kapalı; fakat KULLANICININ KENDİ TARAYICISI sayfayı sorunsuz açar. Bu yüzden
/// fiyatlar sayfadan değil, kullanıcının sayfada Ctrl+A / Ctrl+C ile kopyalayıp yapıştırdığı metinden okunur (dışarıya hiçbir istek yapılmaz, anahtar gerekmez).
/// Metin biçimi gerçek sayfalardan alındı (2026-10-25): Trendyol "başlık … 37.908 TL / Sepete Ekle"; n11 "başlık / (n) / 30.940 TL / SEPETTE / 29.393 TL";
/// Hepsiburada "başlık … Kampanya: Peşin fiyatına 6 x 7.283 TL … Premium ile / 40.199 TL / %1 / 39.899 TL" (taksit tutarları ve kupon satırları fiyat sayılmaz).
/// </summary>
public static partial class MarketPasteParser
{
    public const int MaxTextLength = 300_000;

    // ---------- model kodu / özellik (arama ve eşleştirme yardımcıları) ----------

    private static readonly Regex NotCode = new(@"^(\d+(GB|TB|MB|HZ|W|MAH|INC|CM|MM|GHZ|MHZ|IN)|[IR][3579]\d{4,5}[A-Z]{0,2}|\d+X\d+|FULLHD|WINDOWS11|WIN11|W11H?|USB\d+)$", RegexOptions.CultureInvariant);

    /// <summary>
    /// Ürün adındaki model kodu: harf + rakam içeren, en az 6 karakterlik en uzun parça (ör. "X1504VA-BQ5456" → X1504VABQ5456). Bellek/disk/işlemci/ekran
    /// ifadeleri (16GB, 1TB, i7-1355U, 1920x1080) kod sayılmaz. Bulunamazsa null.
    /// </summary>
    public static string? ModelCode(string? name)
    {
        string? best = null;
        foreach (var raw in Regex.Split(name ?? "", @"[\s,;()\[\]""]+"))
        {
            var norm = new string(raw.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();
            if (norm.Length < 6 || !norm.Any(char.IsAsciiLetter) || !norm.Any(char.IsAsciiDigit) || NotCode.IsMatch(norm)) continue;
            if (best is null || norm.Length > best.Length) best = norm;
        }
        return best;
    }

    private static string Norm(string s) => new string(s.Where(char.IsAsciiLetterOrDigit).ToArray()).ToUpperInvariant();

    private static readonly Regex SpecPattern = new(@"(?<![\dA-Za-z])(\d{1,4})\s?(GB|TB|MB)(?![A-Za-z])", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase);

    private static HashSet<string> Specs(string s) => SpecPattern.Matches(s).Select(m => m.Groups[1].Value + m.Groups[2].Value.ToUpperInvariant()).ToHashSet();

    /// <summary>Aranan ürün adı ile sonuç başlığındaki bellek/depolama (GB/TB) değerleri farklıysa kısa not ("sayfada 8GB 512GB, sizde 16GB 1TB"); ikisinde de değer yoksa ya da aynıysa null.</summary>
    public static string? SpecNote(string searched, string title)
    {
        var a = Specs(searched); var b = Specs(title);
        if (a.Count == 0 || b.Count == 0 || a.SetEquals(b)) return null;
        static string J(IEnumerable<string> x) => string.Join(" ", x.OrderBy(v => v, StringComparer.Ordinal));
        return $"Bellek/depolama farklı: sayfada {J(b)}, sizde {J(a)}";
    }

    private static HashSet<string> Tokens(string s) =>
        Regex.Split(s.ToLowerInvariant(), @"[^\p{L}\p{N}]+").Where(t => t.Length >= 3).ToHashSet();

    // ---------- metin ayrıştırma ----------

    [GeneratedRegex(@"^(?:₺\s*(?<a>\d{1,3}(?:\.\d{3})*(?:,\d{1,2})?|\d+(?:,\d{1,2})?)|(?<b>\d{1,3}(?:\.\d{3})*(?:,\d{1,2})?|\d+(?:,\d{1,2})?)\s*(?:TL|₺))$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex PriceLine();

    [GeneratedRegex(@"^\d+\s*x$", RegexOptions.CultureInvariant | RegexOptions.IgnoreCase)]
    private static partial Regex InstallmentLead();

    private static readonly string[] NoisePrefixes =
    [
        "ürün puanı", "kampanya", "teslimat", "ek ", "sepete", "kargo", "ücretsiz", "peşin", "premium", "son ", "10 günün", "30 günün", "7 günün", "14 günün",
        "görsel", "filtre", "bu ürün", "ürünü ", "satıcı", "tümünü", "iyi fiyatlı", "hızlı", "fırsat", "kupon",
    ];

    /// <summary>Başlık satırı: en az 3 sözcük, 25-250 karakter, rakam içerir (model/özellik), fiyat/gürültü satırı değil.</summary>
    private static bool IsTitle(string line)
    {
        if (line.Length is < 25 or > 250 || PriceLine().IsMatch(line)) return false;
        if (!line.Any(char.IsDigit) || line.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length < 3) return false;
        var low = line.ToLowerInvariant();
        return !NoisePrefixes.Any(p => low.StartsWith(p, StringComparison.Ordinal));
    }

    private static bool TryPrice(string line, out decimal price)
    {
        price = 0;
        var m = PriceLine().Match(line);
        if (!m.Success) return false;
        var raw = m.Groups["a"].Success ? m.Groups["a"].Value : m.Groups["b"].Value;
        return decimal.TryParse(raw.Replace(".", "").Replace(',', '.'), NumberStyles.Number, CultureInfo.InvariantCulture, out price) && price is >= 1m and <= 10_000_000m;
    }

    private sealed class Block(string title)
    {
        public string Title { get; } = title;
        public List<decimal> Prices { get; } = [];
        public decimal? Cart { get; set; }
        public bool Closed { get; set; }   // "Premium ile" gibi koşullu fiyatlardan sonrası liste fiyatı değildir
    }

    /// <summary>
    /// Metindeki ürün bloklarını (başlık + fiyatlar) çıkarır. Fiyat kuralı: "SEPETTE" işaretli fiyat sepet fiyatıdır, ondan önceki son fiyat liste fiyatıdır;
    /// işaret yoksa bloktaki SON fiyat (eski üstü çizili fiyat önce, güncel sonra gelir). Taksit tutarları ("6 x / 7.283 TL") ve "300 TL Kupon" gibi satırlar fiyat sayılmaz.
    /// </summary>
    public static List<PastedOffer> Parse(string? text, string searchedName)
    {
        var lines = (text ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        var blocks = new List<Block>();
        Block? cur = null;
        for (var i = 0; i < lines.Count; i++)
        {
            var line = lines[i];
            if (IsTitle(line)) { cur = new Block(line); blocks.Add(cur); continue; }
            if (cur is not null && line.StartsWith("Premium ile", StringComparison.OrdinalIgnoreCase)) { cur.Closed = true; continue; }
            if (cur is null || cur.Closed || !TryPrice(line, out var price)) continue;
            var prev = i > 0 ? lines[i - 1] : "";
            if (InstallmentLead().IsMatch(prev)) continue;   // "6 x" + "7.283 TL": taksit tutarı
            if (prev.Equals("SEPETTE", StringComparison.OrdinalIgnoreCase) || prev.Equals("Sepette", StringComparison.OrdinalIgnoreCase)) cur.Cart = price;
            else cur.Prices.Add(price);
        }

        var code = ModelCode(searchedName);
        var want = Tokens(searchedName);
        var list = new List<PastedOffer>();
        foreach (var b in blocks.Where(b => b.Prices.Count > 0))
        {
            var listPrice = b.Cart is not null ? b.Prices[0] : b.Prices[^1];
            var titleTokens = Tokens(b.Title);
            var relevance = want.Count == 0 ? 0 : (int)Math.Round(100.0 * want.Count(t => titleTokens.Contains(t)) / want.Count);
            list.Add(new PastedOffer(b.Title, listPrice, b.Cart, code is null ? null : Norm(b.Title).Contains(code, StringComparison.Ordinal), SpecNote(searchedName, b.Title), relevance));
        }
        // Aynı başlık+fiyat tekrarı (liste hem üstte hem altta) elenir; aynı model + konfigürasyon uyumlu olanlar önce, sonra ilgi puanı, sonra düşük fiyat
        return list.DistinctBy(o => (o.Title, o.PriceTry))
            .OrderByDescending(o => o.Exact == true && o.SpecNote is null)
            .ThenByDescending(o => o.Exact == true)
            .ThenByDescending(o => o.SpecNote is null)
            .ThenByDescending(o => o.Relevance)
            .ThenBy(o => o.PriceTry)
            .Take(8).ToList();
    }

    /// <summary>Uç mantığı: doğrula, ayrıştır, işlem kaydı (metin/ürün adı yazılmaz). Dışarıya istek yapılmaz.</summary>
    public static IResult Handle(MarketPasteRequest r, WebUserStore users, string user, string? ip)
    {
        var name = CardValidator.Clean(r.Name);
        if (name.Length is < 3 or > 200)
            return Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { "Önce ürün adını yazın (3-200 karakter); sonuçlar bu adla eşleştirilir." } }, statusCode: 400);
        if (string.IsNullOrWhiteSpace(r.Text) || r.Text.Length > MaxTextLength)
            return Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { $"Yapıştırılan sayfa metni 1-{MaxTextLength:N0} karakter olmalı." } }, statusCode: 400);
        var items = Parse(r.Text, name);
        users.Audit(user, "market_paste", items.Count > 0 ? "OK" : "EMPTY", null, ip, null);
        return Results.Json(new { model_code = ModelCode(name), items });
    }
}
