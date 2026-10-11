using System.Globalization;
using System.Net;
using System.Text.RegularExpressions;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// İş Bankası döviz kurları sayfasındaki USD "Banka Alış / Banka Satış" (https://www.isbank.com.tr/doviz-kurlari; kullanıcı isteği
/// 2026-10-07: kur kutusunda TCMB'nin altında bilgi + seçilebilir kur). Resmî bir API değil, sayfanın HTML tablosu okunur: sayfa
/// değişirse null döner (arayüz satırı göstermez), fatura akışı etkilenmez. Sayfa kur saatini yazmıyor → okuma zamanı gösterilir.
/// 5 dk önbellek; hata olursa son başarılı değer.
/// </summary>
public sealed partial class IsbankRates(IHttpClientFactory http, ILogger<IsbankRates> log)
{
    public const string ClientName = "isbank";
    public const string Url = "https://www.isbank.com.tr/doviz-kurlari";
    private static readonly TimeSpan CacheFor = TimeSpan.FromMinutes(5);
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>1 $ = ? ₺ (banka alış / satış) ve sayfanın okunduğu an.</summary>
    public sealed record Rate(decimal Buy, decimal Sell, DateTime FetchedAt);

    private readonly SemaphoreSlim _gate = new(1, 1);
    private Rate? _cache;

    public async Task<Rate?> UsdAsync(CancellationToken ct)
    {
        if (_cache is { } c && DateTime.Now - c.FetchedAt < CacheFor) return c;
        await _gate.WaitAsync(ct);
        try
        {
            if (_cache is { } c2 && DateTime.Now - c2.FetchedAt < CacheFor) return c2;
            var html = await http.CreateClient(ClientName).GetStringAsync(Url, ct);
            var parsed = ParseUsd(html) ?? throw new InvalidOperationException("Sayfada USD satırı bulunamadı (sayfa yapısı değişmiş olabilir).");
            _cache = new Rate(parsed.Buy, parsed.Sell, DateTime.Now);
            return _cache;
        }
        catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            log.LogWarning("İş Bankası kuru okunamadı ({Error}: {Message})", ex.GetType().Name, ex.GetBaseException().Message.Split('\n')[0]);
            return _cache;
        }
        finally { _gate.Release(); }
    }

    // <tr …FxRatesRepeater_ctlNN_fxItem…><td><img …/icons/USD.png" /> USD <span>…</span></td><td> 47,8903 </td><td> 50,5406 </td></tr>
    [GeneratedRegex(@"/icons/USD\.png""[^>]*>\s*USD\b.*?</td>\s*<td[^>]*>\s*([0-9.,]+)\s*</td>\s*<td[^>]*>\s*([0-9.,]+)\s*</td>",
        RegexOptions.Singleline | RegexOptions.CultureInvariant, matchTimeoutMilliseconds: 2000)]
    private static partial Regex UsdRow();

    /// <summary>Sayfadan USD banka alış / satış (Türkçe sayı biçimi "50,5406"). Bulunamaz ya da makul değilse null.</summary>
    public static (decimal Buy, decimal Sell)? ParseUsd(string html)
    {
        var m = UsdRow().Match(html);
        if (!m.Success) return null;
        if (!decimal.TryParse(WebUtility.HtmlDecode(m.Groups[1].Value), NumberStyles.Number, Tr, out var buy)
            || !decimal.TryParse(WebUtility.HtmlDecode(m.Groups[2].Value), NumberStyles.Number, Tr, out var sell))
            return null;
        // Akıl kontrolü: alış ≤ satış, ikisi de pozitif ve aralarında %15'ten az fark (yanlış hücre okunmasın)
        if (buy <= 0 || sell <= 0 || buy > sell || sell > buy * 1.15m) return null;
        return (buy, sell);
    }
}
