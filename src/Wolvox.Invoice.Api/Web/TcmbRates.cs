using System.Globalization;
using System.Xml.Linq;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// TCMB gösterge kurları (https://www.tcmb.gov.tr/kurlar/today.xml; kullanıcı kararı 2026-10-06: TL → $ çevirmede ve faturada
/// önerilen kur TCMB döviz satış). Yalnızca okuma; 15 dk önbellek, hata olursa son başarılı değer döner. TCMB kuru iş günü 15:30'da
/// yayımlar, hafta sonu son iş gününün bülteni geçerlidir (tarih kullanıcıya gösterilir).
/// </summary>
public sealed class TcmbRates(IHttpClientFactory http, ILogger<TcmbRates> log)
{
    public const string ClientName = "tcmb";
    public const string Url = "https://www.tcmb.gov.tr/kurlar/today.xml";
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(15);

    /// <summary>1 birim döviz = ? ₺ (döviz alış / satış) ve bülten tarihi.</summary>
    public sealed record Rate(string Code, decimal ForexBuying, decimal ForexSelling, DateOnly Date);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTime At, Rate Usd)? _cache;

    public async Task<Rate?> UsdAsync(CancellationToken ct)
    {
        if (_cache is { } c && DateTime.UtcNow - c.At < CacheFor) return c.Usd;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache is { } c2 && DateTime.UtcNow - c2.At < CacheFor) return c2.Usd;
            var xml = await http.CreateClient(ClientName).GetStringAsync(Url, ct);
            var usd = Parse(xml, "USD") ?? throw new InvalidOperationException("TCMB bülteninde USD yok.");
            _cache = (DateTime.UtcNow, usd);
            return usd;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning("TCMB kuru okunamadı ({Error}: {Message})", ex.GetType().Name, ex.GetBaseException().Message.Split('\n')[0]);
            return _cache?.Usd;   // son başarılı değer (yoksa null: arayüz "TCMB kuru alınamadı" der, kur elle girilir)
        }
        finally { _gate.Release(); }
    }

    private readonly System.Collections.Concurrent.ConcurrentDictionary<DateOnly, Rate> _byDate = new();

    /// <summary>
    /// Belirli bir günün TCMB USD kuru (alış faturası: TL e-faturada dolar takipli tedarikçinin dolar karşılığı fatura tarihinin kuruyla).
    /// Bugün ve sonrası → <see cref="UsdAsync"/>; geçmiş gün → arşiv bülteni kurlar/yyyyMM/ddMMyyyy.xml, o gün bülten yoksa (hafta sonu,
    /// tatil, 15:30 öncesi) önceki günler (en fazla 10). Geçmiş bülten değişmez: süresiz önbellek.
    /// </summary>
    public async Task<Rate?> UsdOnAsync(DateOnly date, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        if (date >= today) return await UsdAsync(ct);
        if (_byDate.TryGetValue(date, out var hit)) return hit;
        var client = http.CreateClient(ClientName);
        for (var d = date; d > date.AddDays(-10); d = d.AddDays(-1))
        {
            try
            {
                using var resp = await client.GetAsync(ArchiveUrl(d), ct);
                if (resp.StatusCode == System.Net.HttpStatusCode.NotFound) continue;   // o gün bülten yok
                resp.EnsureSuccessStatusCode();
                var usd = Parse(await resp.Content.ReadAsStringAsync(ct), "USD");
                if (usd is null) continue;
                if (_byDate.Count < 400) _byDate[date] = usd;
                return usd;
            }
            catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
            {
                log.LogWarning("TCMB arşiv kuru okunamadı ({Date}: {Error}: {Message})", d, ex.GetType().Name, ex.GetBaseException().Message.Split('\n')[0]);
                return null;
            }
        }
        return null;
    }

    public static string ArchiveUrl(DateOnly d) =>
        $"https://www.tcmb.gov.tr/kurlar/{d.ToString("yyyyMM", CultureInfo.InvariantCulture)}/{d.ToString("ddMMyyyy", CultureInfo.InvariantCulture)}.xml";

    /// <summary>today.xml: &lt;Tarih_Date Tarih="06.10.2026"&gt;&lt;Currency Kod="USD"&gt;&lt;ForexBuying&gt;49.0918 … (nokta ondalık, Unit = 1).</summary>
    public static Rate? Parse(string xml, string code)
    {
        var root = XDocument.Parse(xml).Root;
        if (root is null || !DateOnly.TryParseExact((string?)root.Attribute("Tarih"), "dd.MM.yyyy", CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            return null;
        var cur = root.Elements("Currency").FirstOrDefault(e => (string?)e.Attribute("Kod") == code);
        if (cur is null) return null;
        static decimal? D(XElement c, string name) =>
            decimal.TryParse((string?)c.Element(name), NumberStyles.Number, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;
        var unit = D(cur, "Unit") ?? 1m;
        if (D(cur, "ForexBuying") is not { } buy || D(cur, "ForexSelling") is not { } sell) return null;
        return new Rate(code, buy / unit, sell / unit, date);
    }
}
