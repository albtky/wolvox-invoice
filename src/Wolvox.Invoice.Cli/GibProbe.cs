using System.Net;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

/// <summary>
/// GİB e-Arşiv Portal'ında "Adıma Düzenlenen Belgeler" (alıcı olarak gelen e-Arşiv) listesinin kullanıcı kodu/parolayla çekilip çekilemediğini
/// SALT OKUNUR denemek için (Faz 2'nin ön koşulu: resmi API belgesi yok, protokol kullanıcının kendi bilgisayarında doğrulanır).
/// Ne yapar: giriş (assos-login) → oturumdaki mükellefi tanı → belge listesini sorgula → çıkış. Hiçbir belge oluşturmaz/değiştirmez.
/// Ne YAZMAZ: parola, token, çerez, belge içeriği/değerleri. Yalnızca HTTP durumu, JSON alan adları/tipleri ve satır sayısı (başarısızlıkta
/// maskelenmiş kısa hata iletisi). Parola komut satırından alınmaz: GIB_PASSWORD ortam değişkeni ya da ekrandan gizli girilir.
/// </summary>
internal static class GibProbe
{
    private const string DefaultBase = "https://earsivportal.efatura.gov.tr";

    public static async Task<int> RunAsync(string[] args)
    {
        string? Opt(string name) => Array.IndexOf(args, name) is var i and >= 0 && i + 1 < args.Length ? args[i + 1] : null;
        var user = Opt("--user");
        if (string.IsNullOrWhiteSpace(user))
        {
            Console.Error.WriteLine("Kullanım: gib-probe --user <GİB kullanıcı kodu> [--expect-vkn <şirket VKN/TCKN>] [--days 7 (en çok 7)]\n" +
                                    "Parola: GIB_PASSWORD ortam değişkeni ya da çalışırken ekrandan (görünmez) girilir; komut satırına yazılmaz.");
            return 2;
        }
        // GİB "Adıma Düzenlenen Belgeler" bir sorguda en çok 7 gün kabul eder ("Seçilen tarih aralığı 7 günden fazla olamaz!"); uzun aralık 7'şer günlük parçalarla çekilmelidir
        var days = int.TryParse(Opt("--days"), out var d) && d is > 0 and <= 7 ? d : 7;
        var expect = Opt("--expect-vkn")?.Trim();
        var baseUrl = (Opt("--base") ?? DefaultBase).TrimEnd('/');
        if (baseUrl != DefaultBase && !(Uri.TryCreate(baseUrl, UriKind.Absolute, out var bu) && bu.IsLoopback))
        {
            Console.Error.WriteLine("--base yalnızca yerel deneme (localhost) içindir.");
            return 2;
        }

        var password = ReadPassword();
        if (password.Length == 0) { Console.Error.WriteLine("Parola boş."); return 2; }

        using var handler = new HttpClientHandler { UseCookies = true, CookieContainer = new CookieContainer(), AllowAutoRedirect = true };
        using var http = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(40) };
        http.DefaultRequestHeaders.UserAgent.ParseAdd("Mozilla/5.0 (Windows NT 10.0; Win64; x64) Kolay-Fatura-gib-probe");
        http.DefaultRequestHeaders.Accept.ParseAdd("application/json, text/plain, */*");

        Console.WriteLine($"GİB deneme: {baseUrl} · kullanıcı kodu uzunluğu {user.Trim().Length} · son {days} gün");

        // 1) Giriş: TEK deneme (yanlış bilgiyle tekrarlanan girişler hesabı kilitleyebilir). Varsayılan assoscmd=anologin; farklıysa --assoscmd login
        string? token = null;
        foreach (var cmd in new[] { Opt("--assoscmd") is { Length: > 0 and <= 20 } ac && Regex.IsMatch(ac, "^[a-z]+$") ? ac : "anologin" })
        {
            var (status, root, raw) = await PostAsync(http, baseUrl + "/earsiv-services/assos-login", new Dictionary<string, string>
            {
                ["assoscmd"] = cmd, ["rtype"] = "json", ["userid"] = user.Trim(), ["sifre"] = password, ["sifre2"] = password, ["parola"] = "1",
            });
            token = root is { ValueKind: JsonValueKind.Object } r && r.TryGetProperty("token", out var t) && t.ValueKind == JsonValueKind.String ? t.GetString() : null;
            Console.WriteLine($"[1] Giriş ({cmd}): HTTP {status} · token: {(string.IsNullOrEmpty(token) ? "YOK" : "alındı")} · yanıt: {Describe(root, raw)}");
            // Girişten sonra portalın yönlendirdiği sayfa: yalnızca yol (sorgu/token yok) — hangi arayüze (mükellef/mali müşavir) düşüldüğünü gösterir
            if (root is { ValueKind: JsonValueKind.Object } rr && rr.TryGetProperty("redirectUrl", out var ru) && ru.ValueKind == JsonValueKind.String
                && ru.GetString() is { } rus)
                Console.WriteLine("    Yönlendirme yolu: " + Mask(rus.Split('?', '#')[0]));
            if (!string.IsNullOrEmpty(token)) break;
        }
        if (string.IsNullOrEmpty(token))
        {
            Console.WriteLine("Sonuç: giriş yapılamadı (kullanıcı kodu/parola hatalı, hesap kilitli ya da portal bu girişi reddediyor). Daha ileri gidilmedi.\n" +
                              "Not: yalnızca 1 deneme yapıldı (kilit riski). Bilgilerden eminseniz ve yanıt 'komut tanınmadı' türündeyse --assoscmd login ile bir kez daha deneyin.");
            return 1;
        }

        try
        {
            // 2) Oturumdaki mükellefi tanı (değer yazılmaz; yalnızca beklenen VKN yanıtta geçiyor mu)
            var me = await DispatchAsync(http, baseUrl, token, "EARSIV_PORTAL_KULLANICI_BILGILERI_GETIR", "RG_KULLANICI", "{}");
            Console.WriteLine($"[2] Oturum bilgisi: HTTP {me.Status} · yanıt: {Describe(me.Root, me.Raw)}");
            if (!string.IsNullOrEmpty(expect))
                Console.WriteLine($"    Beklenen VKN/TCKN ({expect.Length} hane) oturum yanıtında: {(me.Root is { } mr && ContainsValue(mr, expect) ? "EVET (oturum bu şirket adına)" : "HAYIR (oturum başka mükellef/kimlik; mali müşavir oturumu şirketi göstermiyor olabilir)")}");

            // 3) Alıcı olarak gelen belgeler
            var to = DateTime.Today; var from = to.AddDays(-days);
            var jp = JsonSerializer.Serialize(new { baslangic = from.ToString("dd/MM/yyyy"), bitis = to.ToString("dd/MM/yyyy") });
            // Sayfa adı (pageName) belgelenmemiş: sunucu tanımadığı adda "Genel Sistem Hatası: NullPointerException" verir → olası adlar sırayla denenir (salt okunur sorgular)
            var pages = Opt("--page") is { Length: > 0 and <= 40 } pg && Regex.IsMatch(pg, "^[A-Z_]+$")
                ? new[] { pg } : new[] { "RG_ALICI_TASLAKLAR", "RG_TASLAKLAR", "RG_BASITTASLAKLAR" };
            // İstek gövdesi (jp) da belgelenmemiş: NullPointerException eksik parametre belirtisi olabilir → sade ve "table/hangiTip" eklenmiş varyantlar
            var fromS = from.ToString("dd/MM/yyyy"); var toS = to.ToString("dd/MM/yyyy");
            var bodies = new (string Name, string Jp)[]
            {
                // Açık kaynak istemcilerde (SERDAR-AKIN/gib-earsiv-mcp-server) "adıma kesilen belgeler": RG_ALICI_TASLAKLAR + bu gövde
                ("hourlySearchInterval+table", JsonSerializer.Serialize(new { baslangic = fromS, bitis = toS, hourlySearchInterval = "NONE", table = Array.Empty<object>() })),
                ("sade", jp),
                ("table", JsonSerializer.Serialize(new { baslangic = fromS, bitis = toS, table = Array.Empty<object>() })),
                ("hangiTip+table", JsonSerializer.Serialize(new { baslangic = fromS, bitis = toS, hangiTip = "5000/30000", table = Array.Empty<object>() })),
            };
            var found = false;
            foreach (var page in pages)
            {
                foreach (var (bodyName, bodyJp) in bodies)
                {
                    var list = await DispatchAsync(http, baseUrl, token, "EARSIV_PORTAL_ADIMA_KESILEN_BELGELERI_GETIR", page, bodyJp);
                    var failed = list.Root is { ValueKind: JsonValueKind.Object } er && er.TryGetProperty("error", out _);
                    Console.WriteLine($"[3] Adıma düzenlenen belgeler (sayfa {page}, gövde {bodyName}): HTTP {list.Status} · {(failed ? "HATA" : "yanıt")}: {Describe(list.Root, list.Raw)}");
                    var rows = list.Root is { } lr && !failed ? FindRows(lr) : null;
                    if (rows is null) continue;
                    Console.WriteLine($"    Satır sayısı: {rows.Value.GetArrayLength()}");
                    if (rows.Value.GetArrayLength() > 0)
                    {
                        Console.WriteLine("    İlk satırın alanları (ad:tip:dolu mu — değerler yazılmaz): " + FieldSummary(rows.Value[0]));
                        // Satır belge değil, GİB'in mesaj kaydıysa ("error" alanı) metnini göster (teşhis; 6+ haneli sayılar maskelenir)
                        if (rows.Value[0].ValueKind == JsonValueKind.Object && rows.Value[0].TryGetProperty("error", out var msg) && msg.ValueKind == JsonValueKind.String)
                            Console.WriteLine("    GİB mesajı: " + Mask(msg.GetString() ?? ""));
                    }
                    found = true;
                    break;
                }
                if (found) break;   // çalışan sayfa + gövde bulundu
            }
        }
        finally
        {
            // 4) Çıkış (en iyi çaba)
            try { await PostAsync(http, baseUrl + "/earsiv-services/assos-login", new Dictionary<string, string> { ["assoscmd"] = "logout", ["rtype"] = "json", ["token"] = token }); }
            catch { /* oturum zaman aşımıyla kapanır */ }
            Console.WriteLine("[4] Çıkış istendi.");
        }
        Console.WriteLine("Bitti. Bu çıktıda parola/token/belge değeri yok; paylaşabilirsiniz.");
        return 0;
    }

    private static async Task<(int Status, JsonElement? Root, string Raw)> DispatchAsync(HttpClient http, string baseUrl, string token, string cmd, string page, string jp) =>
        await PostAsync(http, baseUrl + "/earsiv-services/dispatch", new Dictionary<string, string>
        {
            ["cmd"] = cmd, ["callid"] = Guid.NewGuid().ToString(), ["pageName"] = page, ["token"] = token, ["jp"] = jp,
        });

    private static async Task<(int Status, JsonElement? Root, string Raw)> PostAsync(HttpClient http, string url, Dictionary<string, string> form)
    {
        try
        {
            using var resp = await http.PostAsync(url, new FormUrlEncodedContent(form));
            var raw = await resp.Content.ReadAsStringAsync();
            JsonElement? root = null;
            try { root = JsonDocument.Parse(raw).RootElement.Clone(); } catch (JsonException) { /* JSON değil (HTML hata sayfası vb.) */ }
            return ((int)resp.StatusCode, root, raw);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
        {
            return (0, null, "bağlantı hatası: " + ex.GetType().Name);
        }
    }

    /// <summary>Parola: ortam değişkeni, yönlendirilmiş girdi ya da ekrandan görünmez giriş (komut satırına/geçmişe yazılmaz).</summary>
    private static string ReadPassword()
    {
        if (Environment.GetEnvironmentVariable("GIB_PASSWORD") is { Length: > 0 } fromEnv) return fromEnv;
        if (Console.IsInputRedirected) return Console.ReadLine() ?? "";
        Console.Error.Write("GİB parola (görünmez): ");
        var sb = new StringBuilder();
        while (true)
        {
            var k = Console.ReadKey(intercept: true);
            if (k.Key == ConsoleKey.Enter) break;
            if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
            if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
        }
        Console.Error.WriteLine();
        return sb.ToString();
    }

    /// <summary>Yanıtın şekli: nesne alanları ad:tip biçiminde; JSON değilse maskelenmiş kısa metin. Değer yazılmaz (hata iletisi hariç, maskeli).</summary>
    internal static string Describe(JsonElement? root, string raw)
    {
        if (root is not { } e) return "JSON değil: " + Mask(raw);
        var sb = new StringBuilder();
        Walk(e, sb, 0);
        // Hata iletileri alan değeri değil, teşhis içindir: yalnızca bilinen mesaj alanları, maskelenmiş
        foreach (var key in new[] { "error", "hata", "messages", "mesaj", "message" })
            if (e.ValueKind == JsonValueKind.Object && e.TryGetProperty(key, out var m))
                sb.Append($" | {key}=").Append(Mask(m.ValueKind == JsonValueKind.String ? m.GetString() ?? "" : m.ToString()));
        return sb.ToString();
    }

    private static void Walk(JsonElement e, StringBuilder sb, int depth)
    {
        switch (e.ValueKind)
        {
            case JsonValueKind.Object:
                sb.Append('{');
                var n = 0;
                foreach (var p in e.EnumerateObject())
                {
                    if (n++ > 0) sb.Append(", ");
                    if (n > 30) { sb.Append('…'); break; }
                    sb.Append(p.Name).Append(':');
                    if (depth < 1 && p.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array) Walk(p.Value, sb, depth + 1);
                    else sb.Append(TypeName(p.Value));
                }
                sb.Append('}');
                break;
            case JsonValueKind.Array:
                sb.Append($"dizi[{e.GetArrayLength()}]");
                break;
            default:
                sb.Append(TypeName(e));
                break;
        }
    }

    private static string TypeName(JsonElement e) => e.ValueKind switch
    {
        JsonValueKind.String => "metin", JsonValueKind.Number => "sayı", JsonValueKind.True or JsonValueKind.False => "mantıksal",
        JsonValueKind.Null => "boş", JsonValueKind.Array => $"dizi[{e.GetArrayLength()}]", JsonValueKind.Object => "nesne", _ => "?",
    };

    /// <summary>Belge satırlarının dizisi: kökte dizi ya da "data"/"liste"/"belgeler" gibi ilk dizi alanı.</summary>
    internal static JsonElement? FindRows(JsonElement root)
    {
        if (root.ValueKind == JsonValueKind.Array) return root;
        if (root.ValueKind != JsonValueKind.Object) return null;
        foreach (var key in new[] { "data", "liste", "belgeler", "rows", "items" })
            if (root.TryGetProperty(key, out var v))
            {
                if (v.ValueKind == JsonValueKind.Array) return v;
                if (v.ValueKind == JsonValueKind.Object && FindRows(v) is { } inner) return inner;
            }
        foreach (var p in root.EnumerateObject())
            if (p.Value.ValueKind == JsonValueKind.Array) return p.Value;
        return null;
    }

    private static string FieldSummary(JsonElement row)
    {
        if (row.ValueKind != JsonValueKind.Object) return TypeName(row);
        return string.Join(", ", row.EnumerateObject().Take(40).Select(p =>
            $"{p.Name}:{TypeName(p.Value)}:{(p.Value.ValueKind == JsonValueKind.Null || (p.Value.ValueKind == JsonValueKind.String && string.IsNullOrWhiteSpace(p.Value.GetString())) ? "boş" : "dolu")}"));
    }

    private static bool ContainsValue(JsonElement e, string needle) => e.ValueKind switch
    {
        JsonValueKind.String => string.Equals(e.GetString(), needle, StringComparison.Ordinal),
        JsonValueKind.Number => e.GetRawText() == needle,
        JsonValueKind.Object => e.EnumerateObject().Any(p => ContainsValue(p.Value, needle)),
        JsonValueKind.Array => e.EnumerateArray().Any(x => ContainsValue(x, needle)),
        _ => false,
    };

    /// <summary>Kısa, tek satır; 6+ haneli sayı dizileri (VKN/TCKN/telefon/numara) maskelenir.</summary>
    internal static string Mask(string s)
    {
        var one = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        one = Regex.Replace(one, @"\d{6,}", "***");
        return one.Length > 140 ? one[..140] + "…" : one;
    }
}
