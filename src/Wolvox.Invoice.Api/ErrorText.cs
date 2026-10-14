namespace Wolvox.Invoice.Api;

/// <summary>
/// Hata zincirini günlük için tek satıra çevirir: "Tür: ilk satır ← İç tür: ilk satır …" (en fazla 5 halka). WCF'nin üst düzey
/// "anlamlı bir yanıt sağlamadı" iletisi tek başına nedeni söylemez; asıl neden (soket sıfırlandı, TLS, HTTP durumu) iç hatalardadır.
/// Gizli değer içermez: yalnızca özel durum türleri, iletiler ve HTTP durum kodu.
/// </summary>
public static class ErrorText
{
    public static string Chain(Exception ex)
    {
        var parts = new List<string>();
        for (var e = ex; e is not null && parts.Count < 5; e = e.InnerException!)
        {
            var msg = (e.Message ?? "").Split('\n')[0].Trim();
            var status = e is HttpRequestException { StatusCode: { } code } ? $" [HTTP {(int)code}]" : "";
            parts.Add($"{e.GetType().Name}: {msg}{status}");
            if (e.InnerException is null) break;
        }
        return string.Join(" ← ", parts);
    }
}
