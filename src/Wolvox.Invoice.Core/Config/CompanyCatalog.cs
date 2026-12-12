using System.Text.RegularExpressions;

namespace Wolvox.Invoice.Core.Config;

/// <summary>Bir WOLVOX şirketinin (001, 007 …) ayarları: kendi .env görünümü ve yerel dosya klasörleri.</summary>
/// <param name="Env">Şirkete özel .env görünümü (servislerin okuduğu sözlük). Varsayılan dışı şirkette şirkete özel anahtarlar MİRAS ALINMAZ.</param>
/// <param name="ConfigRoot">config/edm-supplier.local.json, config/edm-xslt/ ... bu klasörün altındaki "config" içinde aranır (ApiPaths.Root).</param>
public sealed record CompanyDefinition(string Code, string Name, bool IsDefault, IReadOnlyDictionary<string, string> Env, string ConfigRoot);

/// <summary>
/// Çok şirketli çalışma (kullanıcı isteği 2026-10-11: 001 Prodos Bilişim + 007 Yz Robotik, aynı kullanıcılar, şirket seçimi).
/// .env:
///   COMPANIES=001,007            (yoksa yalnızca varsayılan şirket: eski tek şirket davranışı birebir)
///   DEFAULT_COMPANY=001          (varsayılan; boşsa ilk şirket). Varsayılan şirket ESKİ, önekli olmayan anahtarları kullanır.
///   COMPANY_001_NAME=Prodos Bilişim - Yaşar Yolasığmaz
///   COMPANY_007_NAME=Yz Robotik - Emrullah Yolasığmaz
///   COMPANY_007_WOLVOX_API_TARGET=prod, COMPANY_007_WOLVOX_HOST / _PORT / _DATABASE / _USER / _PASSWORD ...
///   COMPANY_007_EDM_API_USER / EDM_API_PASSWORD ...
/// Güvenlik: varsayılan olmayan şirkette <c>WOLVOX_*</c> ile başlayan her anahtar ve yazma/EDM/depo anahtarları 001'in
/// değerlerinden MİRAS ALINMAZ (yalnızca <c>COMPANY_007_…</c> ile verilir). Böylece yapılandırma eksikliği 007 işleminin
/// 001 veritabanına ya da EDM hesabına gitmesine yol açamaz; yazma bayrakları (ALLOW_DIRECT_DB_WRITE, DRY_RUN=true varsayılanı,
/// WOLVOX_ALLOW_*) şirket için ayrıca açılmadıkça kapalı kalır. EDM_API_URL / EDM_API_ENV, yapay zekâ ve web ayarları ortaktır.
/// </summary>
public sealed class CompanyCatalog
{
    public const string CodePattern = "^[A-Za-z0-9]{1,8}$";
    private static readonly Regex CodeRegex = new(CodePattern, RegexOptions.CultureInvariant | RegexOptions.Compiled);

    /// <summary>Varsayılan olmayan şirkete geçmeyen (WOLVOX_ ile başlayanlar dışındaki) anahtarlar.</summary>
    private static readonly string[] NotInherited =
    {
        "EDM_API_USER", "EDM_API_PASSWORD", "EDM_SEND_ENABLED", "EDM_DRAFT_ONLY",
        "ALLOW_DIRECT_DB_WRITE", "DRY_RUN", "AUTO_INVOICE", "SUBMISSION_DB_PATH",
        // EDM seri kodları şirkete özeldir (007: YZA/YZC …): 001'in PBA'sı 007'ye sızıp 007 faturasını yanlış seriden istemesin
        "EDM_EARSIV_BACKDATE_SERIES", "EDM_EFATURA_BACKDATE_SERIES",
        // Uzaktan Destek hizmet stok kartı ve KDV'si şirkete özeldir: aynı kod diğer şirkette başka bir kart olabilir
        "PARTNER_UZD_STOCK_CODE", "PARTNER_UZD_VAT_RATE",
        // e-İrsaliye serisi ve gönderici birim etiketi firmaya özeldir
        "EDM_SERIES_DESPATCH", "EDM_DESPATCH_SENDER_ALIAS",
    };

    public IReadOnlyList<CompanyDefinition> Companies { get; }
    public CompanyDefinition Default { get; }

    private CompanyCatalog(IReadOnlyList<CompanyDefinition> companies, CompanyDefinition def)
    {
        Companies = companies;
        Default = def;
    }

    public bool IsMulti => Companies.Count > 1;

    /// <summary>Kod büyük/küçük harf duyarsız eşleşir; geçersiz ya da bilinmeyen kod için null.</summary>
    public CompanyDefinition? Find(string? code) =>
        string.IsNullOrWhiteSpace(code) ? null
        : Companies.FirstOrDefault(c => string.Equals(c.Code, code.Trim(), StringComparison.OrdinalIgnoreCase));

    public static CompanyCatalog FromEnv(IReadOnlyDictionary<string, string> env, string root)
    {
        var codes = (env.GetValueOrDefault("COMPANIES") ?? "")
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(c => c.ToUpperInvariant()).Distinct(StringComparer.Ordinal).ToList();
        var defCode = (env.GetValueOrDefault("DEFAULT_COMPANY") ?? "").Trim().ToUpperInvariant();
        if (defCode.Length == 0) defCode = codes.FirstOrDefault() ?? "001";
        if (!codes.Contains(defCode)) codes.Insert(0, defCode);
        foreach (var c in codes)
            if (!CodeRegex.IsMatch(c)) throw new InvalidOperationException($".env COMPANIES: geçersiz şirket kodu '{c}' (1-8 harf/rakam).");

        var list = new List<CompanyDefinition>();
        foreach (var code in codes.OrderBy(c => c == defCode ? 0 : 1))
        {
            var name = env.GetValueOrDefault($"COMPANY_{code}_NAME") is { Length: > 0 } n ? n.Trim() : code;
            list.Add(code == defCode
                ? new CompanyDefinition(code, name, true, Overlay(env, code, name, isDefault: true), root)
                : new CompanyDefinition(code, name, false, Overlay(env, code, name, isDefault: false), Path.Combine(root, "companies", code)));
        }
        return new CompanyCatalog(list, list[0]);
    }

    private static IReadOnlyDictionary<string, string> Overlay(IReadOnlyDictionary<string, string> env, string code, string name, bool isDefault)
    {
        var d = new Dictionary<string, string>(StringComparer.Ordinal);
        var prefix = $"COMPANY_{code}_";
        foreach (var (k, v) in env)
        {
            if (k.StartsWith("COMPANY_", StringComparison.Ordinal)) continue;   // şirket anahtarları aşağıda uygulanır
            if (!isDefault && (k.StartsWith("WOLVOX_", StringComparison.Ordinal) || NotInherited.Contains(k, StringComparer.Ordinal))) continue;
            d[k] = v;
        }
        if (!isDefault)
        {
            foreach (var (k, v) in env)
                if (k.StartsWith(prefix, StringComparison.Ordinal) && k.Length > prefix.Length && k != prefix + "NAME")
                    d[k[prefix.Length..]] = v;
            // Depo ve yazma kilidi hiçbir zaman 001'inkine düşmesin: açıkça verilmediyse şirkete özel varsayılan
            d.TryAdd("SUBMISSION_DB_PATH", $"data/submissions-{code}.db");
        }
        d["COMPANY_CODE"] = code;
        d["COMPANY_NAME"] = name;
        return d;
    }
}
