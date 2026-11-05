using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Modules;

namespace Wolvox.Invoice.Api.Web;

public sealed class ModuleToggleDto
{
    public string? Key { get; set; }
    public bool? Active { get; set; }
}

public sealed class ModuleSaveInput
{
    /// <summary>Değişen modüller (yalnızca gönderilenler değişir). Dizi biçimi: sözlük anahtar adlandırması modül anahtarlarını bozmasın.</summary>
    public List<ModuleToggleDto>? Modules { get; set; }
}

/// <summary>
/// Modül aktif / pasif yönetimi (şirket başına): durum okuma, kaydetme (çekirdek koruması + bağımlılık denetimi, hepsi ya da hiçbiri) ve sunucu erişim koruması
/// (<see cref="ModuleGuard"/>). Pasif modülün VERİSİ silinmez; yalnızca uçları kapanır (423 <c>MODULE_INACTIVE</c>). Merkezi tanım: <see cref="ModuleRegistry"/>.
/// Değişiklik yetkisi PHP Ayarlar sayfasındaki yöneticidedir (şifre yeniden doğrulanır; geçit yalnızca PHP'yi tanır); .NET web arayüzünde yönetim yoktur.
/// </summary>
public sealed class ModuleService(SubmissionStore store, WebUserStore users, ILogger<ModuleService> log)
{
    public const string InactiveCode = "MODULE_INACTIVE";

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    /// <summary>Modül şu an aktif mi (çekirdek modüller her zaman aktif; kayıt yoksa aktif).</summary>
    public bool IsActive(string key) => ModuleRegistry.Find(key) is { Core: true } || store.IsModuleActive(key);

    /// <summary>Arayüzün açılışta bir kez yüklediği modül durumu (/me ve geçit /config içinde): anahtar, ad, rotalar, aktif mi. Çekirdek modüller listelenmez.</summary>
    public IReadOnlyList<object> Client() =>
        ModuleRegistry.All.Where(m => !m.Core).Select(m => (object)new { m.Key, m.Name, m.Routes, Active = IsActive(m.Key) }).ToList();

    private static string NameOf(string key) => ModuleRegistry.Find(key)?.Name ?? key;

    /// <summary>Modül Ayarları sayfasının listesi: tanım + durum + bağımlılıklar.</summary>
    public object List() => new { Items = ListItems() };

    private List<object> ListItems()
    {
        var saved = store.GetModuleSettings();
        return ModuleRegistry.All.Select(m =>
        {
            saved.TryGetValue(m.Key, out var s);
            return (object)new
            {
                m.Key, m.Name, m.Description, m.Icon, m.Routes, m.Core, AdminOnly = m.Permission == ModulePermission.Admin,
                DependsOn = m.Dependencies.Select(d => new { Key = d, Name = NameOf(d) }).ToList(),
                Dependents = ModuleRegistry.DependentsOf(m.Key).Select(d => new { d.Key, d.Name }).ToList(),
                Active = IsActive(m.Key), UpdatedAt = s?.UpdatedAt, UpdatedBy = s?.UpdatedBy,
            };
        }).ToList();
    }

    /// <summary>
    /// Durumları kaydeder. Kurallar: bilinmeyen anahtar → hata; çekirdek modül pasife alınamaz (Ayarlar, Modül Ayarları: kendini kapatamaz);
    /// bağımlı modül AKTİFKEN ana modül pasife alınamaz; ana modül pasifken bağımlı modül etkinleştirilemez. Hepsi ya da hiçbiri; verilere dokunulmaz.
    /// </summary>
    public object Save(ModuleSaveInput i, string user, string? ip)
    {
        if (i.Modules is not { Count: > 0 }) return Fail("VALIDATION_ERROR", "Değişiklik yok.");
        var changes = new Dictionary<string, bool>(StringComparer.Ordinal);
        var errors = new List<string>();
        foreach (var t in i.Modules)
        {
            var key = t.Key?.Trim();
            if (string.IsNullOrEmpty(key) || ModuleRegistry.Find(key) is not { } def) { errors.Add($"Bilinmeyen modül: {key ?? "(boş)"}"); continue; }
            if (t.Active is not { } active) { errors.Add($"{def.Name}: durum (aktif / pasif) gerekli."); continue; }
            if (changes.TryGetValue(key, out var prev) && prev != active) { errors.Add($"{def.Name}: aynı istekte hem aktif hem pasif."); continue; }
            if (def.Core && !active) { errors.Add($"{def.Name} çekirdek modüldür; pasife alınamaz."); continue; }
            changes[key] = active;
        }
        if (errors.Count > 0) return Fail("VALIDATION_ERROR", errors.ToArray());

        // Son durum = mevcut + değişiklikler; yalnızca DEĞİŞENE dokunan bağımlılık çatışmaları engeller (eski tutarsızlık bağlantısız kaydı bozmaz)
        var final = ModuleRegistry.All.ToDictionary(m => m.Key, m => IsActive(m.Key), StringComparer.Ordinal);
        foreach (var (k, v) in changes) final[k] = v;
        foreach (var m in ModuleRegistry.All.Where(m => final[m.Key] && !m.Core))
            foreach (var dep in m.Dependencies.Where(d => !final[d]))
            {
                if (changes.TryGetValue(dep, out var depChanged) && !depChanged)
                    errors.Add($"{NameOf(dep)} pasife alınamaz: aktif {m.Name} modülü ona bağlı. Önce {m.Name} modülünü pasife alın.");
                else if (changes.ContainsKey(m.Key))
                    errors.Add($"{m.Name} etkinleştirilemez: önce {NameOf(dep)} modülünü aktif edin.");
            }
        if (errors.Count > 0) return Fail("MODULE_DEPENDENCY", errors.Distinct().ToArray());

        var changed = store.SetModuleStates(changes, user);
        var detail = string.Join(", ", changes.Select(c => $"{c.Key}={(c.Value ? "açık" : "kapalı")}"));
        users.Audit(user, "module_settings", "OK", ip: ip, detail: detail);
        log.LogInformation("Modül ayarları değişti: {User} {Detail} ({Changed} kayıt)", user, detail, changed);
        return new { Changed = changed, Modules = Client(), Items = ListItems() };
    }

    // ---------- sunucu erişim koruması ----------

    /// <summary>
    /// İstek PASİF bir modüle mi ait? Evetse o modül, değilse null. Yol <c>/web/api</c> / <c>/gateway/v1</c> öneki atılmış verilir.
    /// <c>/documents</c> teklif ve sipariş için ortak uçtur: belge türüne (sorgu <c>type</c>, gövdedeki tür ya da kayıttaki tür) bakılır; tür bilinmiyorsa geçilir
    /// (işleyici zaten doğrulama hatası döner). Ortak uçlar (arama, kur, oturum, ayarlar…) hiçbir modüle bağlı değildir.
    /// </summary>
    public ModuleDefinition? InactiveFor(string path, string? documentType, string? documentId)
    {
        var modules = ModuleRegistry.ModulesFor(path);
        if (modules.Count == 0) return null;
        if (modules.Count > 1)   // /documents: iki modülün ortak ucu
        {
            var type = documentType;
            if (type is null && documentId is not null) type = DocumentTypeOf(documentId);
            var key = type?.Trim().ToLowerInvariant() switch { "quote" => ModuleRegistry.Teklifler, "order" => ModuleRegistry.Siparisler, _ => null };
            if (key is null) return null;
            modules = modules.Where(m => m.Key == key).ToList();
            if (modules.Count == 0) return null;
        }
        return IsActive(modules[0].Key) ? null : modules[0];
    }

    /// <summary>Kayıtlı belgenin türü (teklif / sipariş) ya da null.</summary>
    public string? DocumentTypeOf(string id) => store.GetDocument(id)?.Type;
}

/// <summary>
/// Uç filtresi (web <c>auth</c> grubu + PHP geçidi): pasif modülün uçları çağrılırsa <b>423</b> ve <c>MODULE_INACTIVE</c> döner (403 DEĞİL: PHP geçidin 403'ünü
/// "yapılandırma hatası" sayar). Şirketin kendi <see cref="ModuleService"/>'i kullanılır (şirket kapsayıcısı <c>X-Company</c> ile seçilir).
/// </summary>
public static class ModuleGuard
{
    public static async ValueTask<object?> Filter(EndpointFilterInvocationContext ctx, EndpointFilterDelegate next)
    {
        var http = ctx.HttpContext;
        if (http.RequestServices.GetService<ModuleService>() is { } modules)
        {
            var path = http.Request.Path.Value ?? "";
            foreach (var prefix in new[] { "/web/api", "/gateway/v1" })
                if (path.StartsWith(prefix, StringComparison.Ordinal)) { path = path[prefix.Length..]; break; }
            string? type = http.Request.Query["type"].FirstOrDefault();
            var id = http.Request.RouteValues.TryGetValue("id", out var rv) ? rv?.ToString() : null;
            foreach (var a in ctx.Arguments) if (a is DocumentInputDto d) type ??= d.Type;
            var blocked = modules.InactiveFor(path, type, id);
            if (blocked is not null)
                return Results.Json(new
                {
                    error_code = ModuleService.InactiveCode,
                    errors = new[] { $"Bu modül şu anda aktif değil: {blocked.Name}. Yöneticinizden Ayarlar → Modül Ayarları sayfasından açmasını isteyin." },
                    module = blocked.Key, module_name = blocked.Name,
                }, statusCode: StatusCodes.Status423Locked);
        }
        return await next(ctx);
    }
}
