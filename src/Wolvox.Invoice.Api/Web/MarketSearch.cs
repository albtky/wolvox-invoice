using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Cards;

namespace Wolvox.Invoice.Api.Web;

public sealed class MarketSearchRequest
{
    public string? Name { get; set; }
    public string? Market { get; set; }
}

public sealed record MarketSite(string Key, string Name, string Host, string SearchBase, Regex ProductPath)
{
    public string SearchUrl(string query) => SearchBase + Uri.EscapeDataString(query.Trim());
}

/// <summary>Bulunan aday: <see cref="PriceTry"/> sayfada görünen liste fiyatı, <see cref="CartPriceTry"/> daha düşük güncel (sepet) fiyat varsa o.</summary>
public sealed record MarketCandidate(string Title, string Url, decimal? PriceTry, decimal? CartPriceTry, string? Stock, bool? Exact, double Score, List<string> Notes);

/// <summary>
/// Sanal pazar fiyatı — otomatik arama. Pazar yerinin arama sayfasını (yalnızca kendi alan adı, https, yönlendirmeler doğrulanır) dürüst bir kullanıcı-aracısıyla okur;
/// adayları sayfadaki JSON-LD Product/Offer verisinden (yoksa ürün bağlantılarından + ürün sayfası JSON-LD'sinden) alır. Erişim engeli (403, 511, robot kontrolü)
/// "ürün yok" değil AÇIK HATA olarak döner; engel aşma yoktur. Yaklaşım "Pazar Mercek" projesinden (lib/research.mjs, lib/pricing.mjs) uyarlandı.
/// Fiyat yalnızca tekil Offer + açık TRY + geçerli tarihten okunur; teknik çelişkili adaylar elenir (<see cref="MarketHardware"/>).
/// </summary>
public static class MarketSearch
{
    public static readonly IReadOnlyList<MarketSite> Sites =
    [
        new("n11", "n11", "n11.com", "https://www.n11.com/arama?q=", new Regex(@"^/urun/.+", RegexOptions.CultureInvariant)),
        new("trendyol", "Trendyol", "trendyol.com", "https://www.trendyol.com/sr?q=", new Regex(@"-p-\d+/?$", RegexOptions.CultureInvariant)),
        new("hepsiburada", "Hepsiburada", "hepsiburada.com", "https://www.hepsiburada.com/ara?q=", new Regex(@"-p[m]?-[-a-zA-Z0-9]+/?$", RegexOptions.CultureInvariant)),
        new("idefix", "İdefix", "idefix.com", "https://www.idefix.com/arama?q=", new Regex(@"-p-\d+/?$|/p/[^/]+/?$|/urun/.+", RegexOptions.CultureInvariant)),
    ];

    private const string UserAgent = "KolayFatura-FiyatArastirma/1.0 (urun-fiyat-arastirmasi)";
    private const int MaxBytes = 4_000_000;
    private const int MaxPriceChecks = 2;

    private static readonly HttpClient Http = new(new SocketsHttpHandler { AllowAutoRedirect = false, AutomaticDecompression = System.Net.DecompressionMethods.All })
    { Timeout = TimeSpan.FromSeconds(15) };

    public sealed class FetchException(string message) : Exception(message);

    /// <summary>Pazar yerine ait https adresi (kimlik bilgisi/port yok); aksi halde istisna. Sunucu tarafı istek sahteciliğine (SSRF) karşı tek kapı.</summary>
    public static Uri ValidUrl(string value, MarketSite site)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out var u) || u.Scheme != Uri.UriSchemeHttps || !string.IsNullOrEmpty(u.UserInfo) || !u.IsDefaultPort
            || (u.Host != site.Host && u.Host != "www." + site.Host))
            throw new FetchException("Adres bu pazar yerine ait bir https bağlantısı değil.");
        return u;
    }

    public static async Task<string> FetchHtmlAsync(string url, MarketSite site, CancellationToken ct)
    {
        var target = ValidUrl(url, site);
        HttpResponseMessage? resp = null;
        try
        {
            for (var i = 0; i < 4; i++)
            {
                resp?.Dispose();
                using var req = new HttpRequestMessage(HttpMethod.Get, target);
                req.Headers.TryAddWithoutValidation("User-Agent", UserAgent);
                req.Headers.TryAddWithoutValidation("Accept", "text/html");
                try { resp = await Http.SendAsync(req, HttpCompletionOption.ResponseHeadersRead, ct); }
                catch (Exception e) when (e is HttpRequestException or TaskCanceledException or OperationCanceledException && !ct.IsCancellationRequested)
                { throw new FetchException("Pazar yerine bağlanılamadı (zaman aşımı/ağ hatası). Bu durum ürün bulunmadığı anlamına gelmez."); }
                if ((int)resp.StatusCode is >= 300 and < 400)
                {
                    var next = resp.Headers.Location ?? throw new FetchException("Pazar yeri geçersiz yönlendirme döndürdü.");
                    target = ValidUrl(new Uri(target, next).AbsoluteUri, site);
                    continue;
                }
                break;
            }
            if (resp is null || !resp.IsSuccessStatusCode)
                throw new FetchException($"Pazar yerine erişilemedi (HTTP {(int?)resp?.StatusCode}); otomatik erişim engellenmiş olabilir. Bu durum ürün bulunmadığı anlamına gelmez; sayfayı kendiniz açıp yapıştırın.");
            if (resp.Content.Headers.ContentType?.MediaType?.Contains("html", StringComparison.OrdinalIgnoreCase) != true)
                throw new FetchException("Pazar yeri bir HTML sayfası döndürmedi.");
            await using var stream = await resp.Content.ReadAsStreamAsync(ct);
            using var ms = new MemoryStream();
            var buf = new byte[81920]; int n;
            while ((n = await stream.ReadAsync(buf, ct)) > 0) { ms.Write(buf, 0, n); if (ms.Length > MaxBytes) throw new FetchException("Pazar yeri yanıtı okuma sınırını aştı."); }
            var html = Encoding.UTF8.GetString(ms.GetBuffer(), 0, (int)ms.Length);
            if (Regex.IsMatch(html, @"<title[^>]*>\s*(?:Attention Required|Just a moment|Access Denied|Robot Check)", RegexOptions.IgnoreCase) || Regex.IsMatch(html.AsSpan(0, Math.Min(html.Length, 15000)), "cf-chl-"))
                throw new FetchException("Pazar yeri otomatik erişimi sınırlandırdı (robot kontrolü); sayfayı kendiniz açıp yapıştırın.");
            return html;
        }
        finally { resp?.Dispose(); }
    }

    // ---------- JSON-LD ----------

    private static IEnumerable<JsonElement> Walk(JsonElement e)
    {
        yield return e;
        if (e.ValueKind == JsonValueKind.Object) foreach (var p in e.EnumerateObject()) foreach (var c in Walk(p.Value)) yield return c;
        else if (e.ValueKind == JsonValueKind.Array) foreach (var x in e.EnumerateArray()) foreach (var c in Walk(x)) yield return c;
    }

    private static List<JsonElement> JsonLdNodes(string html)
    {
        var nodes = new List<JsonElement>();
        foreach (Match m in Regex.Matches(html, @"<script\b[^>]*type\s*=\s*[""']application/ld\+json[""'][^>]*>([\s\S]*?)</script\s*>", RegexOptions.IgnoreCase))
        {
            try { nodes.AddRange(Walk(JsonDocument.Parse(m.Groups[1].Value).RootElement.Clone())); } catch (JsonException) { }
        }
        return nodes;
    }

    private static bool IsType(JsonElement n, string type)
    {
        if (n.ValueKind != JsonValueKind.Object || !n.TryGetProperty("@type", out var t)) return false;
        return t.ValueKind == JsonValueKind.String ? t.GetString() == type : t.ValueKind == JsonValueKind.Array && t.EnumerateArray().Any(x => x.ValueKind == JsonValueKind.String && x.GetString() == type);
    }

    private static string? Str(JsonElement n, string prop) => n.ValueKind == JsonValueKind.Object && n.TryGetProperty(prop, out var v) ? (v.ValueKind == JsonValueKind.String ? v.GetString() : v.ValueKind == JsonValueKind.Number ? v.GetRawText() : null) : null;

    private static decimal? Num(string? s) => decimal.TryParse(s, NumberStyles.Number, CultureInfo.InvariantCulture, out var d) && d is > 0 and < 10_000_000m ? d : null;

    /// <summary>Tekil Offer'dan fiyat: açık TRY, geçerlilik tarihi geçmemiş. Birden çok teklif/aralık (AggregateOffer) ya da eksik fiyat → null.</summary>
    private static (decimal? Price, decimal? List, string? Stock) ReadOffer(JsonElement product, DateTime now)
    {
        if (!product.TryGetProperty("offers", out var offers)) return (null, null, null);
        var list = offers.ValueKind == JsonValueKind.Array ? offers.EnumerateArray().ToList() : [offers];
        if (list.Count != 1 || !IsType(list[0], "Offer")) return (null, null, null);
        var o = list[0];
        var price = Num(Str(o, "price"));
        if (price is null || Str(o, "priceCurrency") != "TRY") return (null, null, null);
        if (Str(o, "priceValidUntil") is { Length: > 0 } until && !(DateTime.TryParse(until, CultureInfo.InvariantCulture, DateTimeStyles.AdjustToUniversal | DateTimeStyles.AssumeUniversal, out var d) && d.AddDays(until.Length == 10 ? 1 : 0) >= now))
            return (null, null, null);
        decimal? listPrice = null;
        if (o.TryGetProperty("priceSpecification", out var ps) && ps.ValueKind == JsonValueKind.Object && Str(ps, "priceCurrency") == "TRY" && Str(ps, "priceType") is { } pt && pt.EndsWith("ListPrice", StringComparison.Ordinal)) listPrice = Num(Str(ps, "price"));
        var stock = (Str(o, "availability") ?? "").Split('/').Last() switch { "InStock" => "Stokta", "OutOfStock" => "Tükendi", _ => null };
        return (price, listPrice, stock);
    }

    public sealed record Raw(string Title, string Url, decimal? Price, decimal? List, string? Stock);

    /// <summary>Arama sayfasındaki Product'lar (ItemList/JSON-LD); fiyatı olmayanlar için ürün bağlantısı anahtardır, fiyat sonra ürün sayfasından okunur.</summary>
    public static List<Raw> ParseCandidates(string html, MarketSite site, DateTime now)
    {
        var found = new Dictionary<string, Raw>();
        void Add(string href, string title, decimal? price, decimal? list, string? stock)
        {
            try
            {
                var u = ValidUrl(new Uri(new Uri("https://www." + site.Host), WebDecode(href)).AbsoluteUri, site);
                if (!site.ProductPath.IsMatch(u.AbsolutePath)) return;
                var key = u.GetLeftPart(UriPartial.Path);
                title = Regex.Replace(Regex.Replace(WebDecode(title), "<[^>]*>", " "), @"\s+", " ").Trim();
                if (title.Length < 5) return;
                if (title.Length > 350) title = title[..350];
                if (!found.TryGetValue(key, out var old) || (old.Price is null && price is not null) || title.Length > old.Title.Length) found[key] = new Raw(title, key, price ?? old?.Price, list ?? old?.List, stock ?? old?.Stock);
            }
            catch (Exception e) when (e is FetchException or UriFormatException) { }
        }
        foreach (var n in JsonLdNodes(html).Where(n => IsType(n, "Product")))
            if (Str(n, "url") is { } url && Str(n, "name") is { } name) { var (p, l, s) = ReadOffer(n, now); Add(url, name, p, l, s); }
        foreach (Match a in Regex.Matches(html, @"<a\b([^>]*?)>([\s\S]*?)</a\s*>", RegexOptions.IgnoreCase))
        {
            var href = Regex.Match(a.Groups[1].Value, @"\bhref\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            if (!href.Success) continue;
            var title = Regex.Match(a.Groups[1].Value, @"\btitle\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            var alt = Regex.Match(a.Groups[2].Value, @"\balt\s*=\s*[""']([^""']+)[""']", RegexOptions.IgnoreCase);
            Add(href.Groups[1].Value, title.Success ? title.Groups[1].Value : alt.Success ? alt.Groups[1].Value : a.Groups[2].Value, null, null, null);
        }
        return [.. found.Values];
    }

    private static string WebDecode(string s) => System.Net.WebUtility.HtmlDecode(s);

    /// <summary>Ürün sayfasının tek Product + tekil Offer verisi; yoksa/belirsizse null.</summary>
    public static (decimal Price, decimal? List, string? Stock)? ParseProductPage(string html, DateTime now)
    {
        var products = JsonLdNodes(html).Where(n => IsType(n, "Product")).ToList();
        if (products.Count != 1) return null;
        var (p, l, s) = ReadOffer(products[0], now);
        return p is null ? null : (p.Value, l, s);
    }

    // ---------- sıralama ----------

    public sealed record SearchOutcome(List<MarketCandidate> Items, List<object> Rejected, int Total);

    public static MarketCandidate ToCandidate(Raw r, string query, MarketHardware.Assessment a, string? code)
    {
        var norm = Regex.Replace(r.Title + " " + r.Url, @"[^A-Za-z0-9]", "").ToUpperInvariant();
        bool? exact = code is null ? null : norm.Contains(code, StringComparison.Ordinal);
        decimal? price = r.List is { } l && r.Price is { } p && l > p ? l : r.Price;
        decimal? cart = r.List is { } l2 && r.Price is { } p2 && l2 > p2 ? p2 : null;
        return new MarketCandidate(r.Title, r.Url, price, cart, r.Stock, exact, a.Score, [.. a.Conflicts, .. a.Missing]);
    }

    /// <summary>Adayları değerlendirir: çelişkililer elenir, kalanlar model kodu eşleşmesi + puan + düşük fiyata göre sıralanır (en fazla 5).</summary>
    public static SearchOutcome Rank(IEnumerable<Raw> raws, string query)
    {
        var code = MarketPasteParser.ModelCode(query);
        var kept = new List<MarketCandidate>(); var rejected = new List<object>(); var total = 0;
        foreach (var r in raws)
        {
            total++;
            var a = MarketHardware.Assess(query, r.Title);
            if (a.Rejected) { if (rejected.Count < 5) rejected.Add(new { title = r.Title, reasons = a.Conflicts }); continue; }
            if (a.Score < 0.6) { if (rejected.Count < 5) rejected.Add(new { title = r.Title, reasons = new[] { "Aranan ifadeyle yeterince örtüşmüyor." } }); continue; }
            kept.Add(ToCandidate(r, query, a, code));
        }
        var ordered = kept.OrderByDescending(c => c.Exact == true).ThenByDescending(c => c.Score).ThenBy(c => c.PriceTry ?? decimal.MaxValue).Take(5).ToList();
        return new SearchOutcome(ordered, rejected, total);
    }

    // ---------- uç ----------

    public static async Task<IResult> HandleAsync(MarketSearchRequest r, WebUserStore users, string user, string? ip, CancellationToken ct)
    {
        var name = CardValidator.Clean(r.Name);
        var site = Sites.FirstOrDefault(s => s.Key == r.Market);
        if (site is null) return Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { "Geçersiz pazar yeri." } }, statusCode: 400);
        if (name.Length is < 3 or > 200)
            return Results.Json(new { error_code = "VALIDATION_ERROR", errors = new[] { "Önce ürün adını yazın (3-200 karakter)." } }, statusCode: 400);
        var searchUrl = site.SearchUrl(name);
        try
        {
            var now = DateTime.UtcNow;
            var raws = ParseCandidates(await FetchHtmlAsync(searchUrl, site, ct), site, now);
            if (raws.Count == 0) throw new FetchException("Arama sayfasında ürün okunamadı (sayfa biçimi değişmiş ya da sonuç yok). Sayfayı kendiniz açıp yapıştırın.");
            var ranked = Rank(raws, name);
            // Fiyatı arama sayfasında olmayan en iyi adaylar için ürün sayfası (en fazla 2 istek)
            var items = new List<MarketCandidate>(); var checks = 0;
            foreach (var c0 in ranked.Items)
            {
                var cur = c0;
                if (cur.PriceTry is null && checks < MaxPriceChecks)
                {
                    checks++;
                    try
                    {
                        if (ParseProductPage(await FetchHtmlAsync(cur.Url, site, ct), now) is { } pp)
                            cur = cur with { PriceTry = pp.List is { } l && l > pp.Price ? l : pp.Price, CartPriceTry = pp.List is { } l2 && l2 > pp.Price ? pp.Price : null, Stock = pp.Stock };
                        else cur.Notes.Add("Ürün sayfasında tekil/açık TRY fiyatı doğrulanamadı.");
                    }
                    catch (FetchException e) { cur.Notes.Add(e.Message); }
                }
                items.Add(cur);
            }
            users.Audit(user, "market_search", items.Any(i => i.PriceTry is not null) ? "OK" : "EMPTY", null, ip, null);
            return Results.Json(new { market = site.Key, search_url = searchUrl, model_code = MarketPasteParser.ModelCode(name), items, rejected = ranked.Rejected, total = ranked.Total });
        }
        catch (FetchException e)
        {
            users.Audit(user, "market_search", "UNAVAILABLE", null, ip, null);
            return Results.Json(new { market = site.Key, search_url = searchUrl, error = e.Message, items = Array.Empty<object>() });
        }
    }
}
