namespace Wolvox.Invoice.Core.Modules;

/// <summary>Modüle erişim yetkisi: <see cref="User"/> = oturum açmış herkes, <see cref="Admin"/> = yalnızca yönetici (PHP Ayarlar yönetimi).</summary>
public static class ModulePermission
{
    public const string User = "user", Admin = "admin";
}

/// <summary>
/// Bir modülün MERKEZİ tanımı (menü, Modül Ayarları sayfası, sunucu koruması ve bağımlılık denetimi hep buradan beslenir).
/// <para><see cref="Key"/> kalıcıdır (veritabanında <c>module_settings.module_key</c>): değiştirilmez. Yeni modül eklemek için <see cref="ModuleRegistry.All"/>'a
/// bir satır eklenir; <b>kayıtsız modül aktif sayılır</b> (varsayılan AÇIK). Menü bağlantısı <c>index.html</c>'de <c>data-module="&lt;Key&gt;"</c> taşır
/// (tutarlılık testi: her menü bağlantısı kayıtlı bir modüle, her modül rotası bir menü bağlantısına denk gelmeli).</para>
/// </summary>
/// <param name="Key">Kalıcı anahtar (küçük harf, tire).</param>
/// <param name="Name">Menü / ayar sayfasındaki ad.</param>
/// <param name="Description">Kısa açıklama (Modül Ayarları listesi).</param>
/// <param name="Icon">Arayüz simgesi (<c>index.html</c> sembolü <c>#i-&lt;Icon&gt;</c>).</param>
/// <param name="Routes">Arayüz rotaları (hash). Boş dize = ana sayfa (fatura sihirbazı).</param>
/// <param name="ApiPrefixes">Sunucu uçları: <c>/web/api</c> ve <c>/gateway/v1</c> sonrası yol önekleri (parça sınırında eşleşir).</param>
/// <param name="Permission"><see cref="ModulePermission"/>.</param>
/// <param name="DependsOn">Bu modül AKTİFKEN pasife alınamayacak ana modüller (etkinleştirmek için de önce onlar aktif olmalı).</param>
/// <param name="Core">Çekirdek: pasife alınamaz (Ayarlar, Modül Ayarları).</param>
public sealed record ModuleDefinition(
    string Key, string Name, string Description, string Icon,
    IReadOnlyList<string> Routes, IReadOnlyList<string> ApiPrefixes,
    string Permission = ModulePermission.User, IReadOnlyList<string>? DependsOn = null, bool Core = false)
{
    public IReadOnlyList<string> Dependencies => DependsOn ?? [];
}

/// <summary>
/// Projedeki tüm modüller (2026-11-05 taraması: menü + ayarlar). Bağımlılık = modülün olağan akışında doğrudan kullandığı başka modül
/// (örn. Teklif → Sipariş → Fatura; Üretim teklif + sipariş belgelerini kullanır; Sayım stok kartı düzenleme uçlarını kullanır).
/// </summary>
public static class ModuleRegistry
{
    public const string Fatura = "fatura", GelenFaturalar = "gelen-faturalar", Periyodik = "periyodik", Teklifler = "teklifler", Siparisler = "siparisler",
        Uretim = "uretim", Cari = "cari", Stok = "stok", Fiyat = "fiyat", Sayim = "sayim", Tahsilat = "tahsilat", Banka = "banka", Rapor = "rapor",
        UzaktanDestek = "uzaktan-destek", SatisKapisi = "satis-kapisi", Irsaliye = "irsaliye", Ayarlar = "ayarlar", ModulAyarlari = "modul-ayarlari";

    public static readonly IReadOnlyList<ModuleDefinition> All =
    [
        new(Fatura, "Fatura", "Yeni fatura sihirbazı (4 adım), mesajdan doldurma ve kesilen faturalar listesi.", "doc",
            [ "", "#faturalar", "#hizli-satis" ], [ "/preview", "/parse", "/invoices" ]),
        new(GelenFaturalar, "Gelen Faturalar", "EDM'ye gelen e-faturalar; alışa işleme.", "arrow-down",
            [ "#gelen-faturalar" ], [ "/incoming" ]),
        new(Periyodik, "Periyodik Faturalar", "Aylık bakım, yıllık hosting gibi tekrarlayan faturaların planı ve hatırlatması.", "calendar",
            [ "#periyodik" ], [ "/recurring" ], DependsOn: [ Fatura ]),
        new(Teklifler, "Teklifler", "Cari ve stok kartlarıyla teklif hazırlama, PDF/yazdırma, siparişe ve faturaya aktarma.", "quote",
            [ "#teklifler" ], [ "/documents" ], DependsOn: [ Siparisler ]),
        new(Siparisler, "Siparişler", "Cari ve stok kartlarıyla sipariş girme, PDF/yazdırma, faturaya aktarma.", "cart",
            [ "#siparisler" ], [ "/documents" ], DependsOn: [ Fatura ]),
        new(Uretim, "Üretim", "Müşteri talebinden iş emri, malzeme, kalite, sevkiyat, fatura ve tahsilata üretim akışı.", "factory",
            [ "#uretim" ], [ "/production" ], DependsOn: [ Teklifler, Siparisler ]),
        new(Cari, "Cari", "Yeni cari kartı açma ve cari listesi (düzenleme).", "users",
            [ "#cari-ekle", "#cari-listesi" ], [ "/customers/list", "/cards/customers" ]),
        new(Stok, "Stok", "Yeni stok kartı açma ve stok listesi (düzenleme).", "boxes",
            [ "#stok-ekle", "#stok-listesi" ], [ "/stocks/list", "/cards/stocks" ]),
        new(Fiyat, "Fiyat Gör", "Barkod okutarak satış fiyatı sorgulama.", "tag",
            [ "#fiyat" ], [ "/prices" ]),
        new(Sayim, "Stok Sayımı", "Barkodla depo sayımı, stok arama ve sayım kayıtları (WOLVOX'a yazmaz).", "barcode",
            [ "#sayim", "#sayim-silinenler" ], [ "/stockcount" ], DependsOn: [ Stok ]),
        new(Tahsilat, "Tahsilat / Tediye", "Kasa üzerinden cari tahsilat ve tediye (TL ve döviz).", "coins",
            [ "#tahsilat" ], [ "/collections" ]),
        new(Banka, "Banka", "Hesap hareketleri Excel'ini içeri alma ve cariye eşleme.", "bank",
            [ "#banka" ], [ "/bank" ]),
        new(Rapor, "Rapor", "Satış/alış raporu ve muhasebe (Zirve) dökümü.", "chart",
            [ "#rapor" ], [ "/reports" ]),
        new(UzaktanDestek, "Uzaktan Destek", "Destek panelinden gelen fatura taslaklarını inceleme, onaylama ve reddetme.", "headset",
            [ "#uzaktan-destek" ], [ "/uzd" ], DependsOn: [ Fatura ]),
        new(SatisKapisi, "Satış Kapısı", "Prodos ürünlerinden (ör. Mila yönetim paneli) gelen satış kayıtlarını inceleme, onaylama ve ürün eşlemesi.", "cart",
            [ "#satis-kapisi" ], [ "/sales" ], DependsOn: [ Fatura ]),
        new(Irsaliye, "e-İrsaliye", "Sevk irsaliyesi kesme, EDM'ye taslak yükleme, gelen / giden irsaliyeler ve faturaya aktarma.", "truck",
            [ "#irsaliye", "#irsaliyeler" ], [ "/despatches" ]),
        // Çekirdek: pasife alınamaz
        new(Ayarlar, "Ayarlar", "Hesabım, görünüm ve yönetim ayarları.", "sparkles",
            [ "#ayarlar" ], [ "/settings" ], Core: true),
        new(ModulAyarlari, "Modül Ayarları", "Modülleri aktif / pasif yapma (yalnızca yönetici). Kendi kendini pasife alamaz.", "shield",
            [], [ "/settings/modules" ], ModulePermission.Admin, Core: true),
    ];

    /// <summary>Şirketten ve modülden bağımsız ortak uçlar (arama, kur, oturum…): hiçbir modül kapatılınca da çalışmalıdır.</summary>
    private static readonly string[] SharedPaths =
    [
        "/me", "/config", "/csrf", "/login", "/logout", "/companies", "/customers", "/stocks", "/rate", "/stockcount/depots", "/settings", "/modules", "/pos",
    ];

    public static ModuleDefinition? Find(string? key) => All.FirstOrDefault(m => string.Equals(m.Key, key, StringComparison.Ordinal));

    /// <summary>Verilen modüle bağlı (onu <see cref="ModuleDefinition.DependsOn"/>'unda sayan) modüller.</summary>
    public static IEnumerable<ModuleDefinition> DependentsOf(string key) => All.Where(m => m.Dependencies.Contains(key));

    /// <summary>
    /// Sunucu yolunun (<c>/web/api</c> ya da <c>/gateway/v1</c> öneki atılmış) ait olduğu modül(ler). Ortak uçlar (<see cref="SharedPaths"/>) ve bilinmeyen yollar → boş
    /// (kapatılabilir bir modüle ait değil). En uzun önek kazanır; <c>/documents</c> gibi iki modülün paylaştığı önek ikisini de döner (çağıran belge türüne bakar).
    /// </summary>
    public static IReadOnlyList<ModuleDefinition> ModulesFor(string path)
    {
        var p = Normalize(path);
        if (p.Length == 0) return [];
        // /settings/modules gibi çekirdek uçlar kapatılabilir modüle ait değildir (Core modüller zaten hep açık)
        var best = 0;
        var hits = new List<ModuleDefinition>();
        foreach (var m in All)
            foreach (var prefix in m.ApiPrefixes)
            {
                if (!Matches(p, prefix)) continue;
                if (prefix.Length > best) { best = prefix.Length; hits.Clear(); }
                if (prefix.Length == best && !hits.Contains(m)) hits.Add(m);
            }
        if (hits.Count == 0) return [];
        // ortak yol, eşleşen önekten DAHA ÖZGÜL ya da eşitse modül dışıdır (örn. /stockcount/depots → ortak; /stockcount → sayım)
        foreach (var s in SharedPaths)
            if (Matches(p, s) && s.Length >= best) return [];
        return hits.Where(m => !m.Core).ToList();
    }

    /// <summary>Yolu küçük harfe çevirir, sorgu / sondaki eğik çizgiyi atar.</summary>
    public static string Normalize(string path)
    {
        var p = (path ?? "").Split('?')[0].Trim().ToLowerInvariant();
        while (p.Length > 1 && p.EndsWith('/')) p = p[..^1];
        return p == "/" ? "" : p;
    }

    private static bool Matches(string path, string prefix) =>
        path.Equals(prefix, StringComparison.Ordinal) || path.StartsWith(prefix + "/", StringComparison.Ordinal);

    /// <summary>Arayüz rotası (hash; ana sayfa için boş) hangi modüle ait. Bilinmeyen rota → null (ana sayfa gibi davranılmaz; çağıran karar verir).</summary>
    public static ModuleDefinition? ForRoute(string? hash)
    {
        var h = (hash ?? "").Trim();
        if (h == "#") h = "";
        return All.FirstOrDefault(m => m.Routes.Contains(h, StringComparer.Ordinal));
    }

    /// <summary>Kayıt tutarlılığı: anahtarlar benzersiz, bağımlılıklar tanımlı ve çevrimsiz, çekirdek modüller bağımlı olmaz. Hata metinleri (boşsa tutarlı).</summary>
    public static IReadOnlyList<string> Validate()
    {
        var errors = new List<string>();
        foreach (var g in All.GroupBy(m => m.Key).Where(g => g.Count() > 1)) errors.Add($"Yinelenen modül anahtarı: {g.Key}");
        foreach (var m in All)
        {
            if (m.Key.Length == 0 || m.Key != m.Key.ToLowerInvariant() || m.Key.Any(c => !(char.IsAsciiLetterLower(c) || char.IsAsciiDigit(c) || c == '-')))
                errors.Add($"Modül anahtarı küçük harf/rakam/tire olmalı: {m.Key}");
            foreach (var d in m.Dependencies)
            {
                if (Find(d) is not { } dep) errors.Add($"{m.Key}: tanımsız bağımlılık {d}");
                else if (dep.Core) errors.Add($"{m.Key}: çekirdek modüle ({d}) bağımlılık gereksiz");
            }
            if (m.Core && m.Dependencies.Count > 0) errors.Add($"{m.Key}: çekirdek modül bağımlı olamaz");
        }
        // çevrim: her modülün bağımlılık kapanışı kendini içermemeli
        foreach (var m in All)
        {
            var seen = new HashSet<string>();
            var stack = new Stack<string>(m.Dependencies);
            while (stack.Count > 0)
            {
                var k = stack.Pop();
                if (k == m.Key) { errors.Add($"{m.Key}: bağımlılık çevrimi"); break; }
                if (seen.Add(k) && Find(k) is { } d) foreach (var x in d.Dependencies) stack.Push(x);
            }
        }
        return errors;
    }
}
