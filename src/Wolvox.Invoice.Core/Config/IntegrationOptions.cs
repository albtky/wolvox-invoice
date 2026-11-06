namespace Wolvox.Invoice.Core.Config;

public sealed class IntegrationOptions
{
    public string AppMode { get; init; } = "discovery";

    /// <summary>false iken hazır faturalar APPROVAL_REQUIRED durumunda bekler. İlk aşamada false olmalı.</summary>
    public bool AutoInvoice { get; init; }

    /// <summary>WOLVOX DB'ye doğrudan yazım izni. Bu fazda yazma kodu yok; true olsa da yazım yapılmaz.</summary>
    public bool AllowDirectDbWrite { get; init; }

    public bool DryRun { get; init; } = true;

    public IReadOnlySet<decimal> AllowedVatRates { get; init; } = new HashSet<decimal> { 0m, 1m, 10m, 20m };

    public IReadOnlySet<string> AllowedCurrencies { get; init; } = new HashSet<string>(StringComparer.Ordinal) { "TRY" };

    public string SubmissionDbPath { get; init; } = "data/submissions.db";

    /// <summary>
    /// Faturalar e-belge (e-Arşiv/e-Fatura kutusu işaretli) olarak yazılır: sayaç cariye göre 23/43, WOLVOX'un e-belge
    /// yuvarlaması (16041). EDM doğrudan gönderim akışı için true; false = A seri, kutu işaretsiz (eski test akışı).
    /// </summary>
    public bool EBelge { get; init; }

    /// <summary>
    /// Alış faturası (PURCHASE, gelen e-faturadan) WOLVOX'a yazılabilir. Satış yazımından ayrı bayrak (WOLVOX_ALLOW_PURCHASE_WRITE,
    /// varsayılan false); ayrıca ALLOW_DIRECT_DB_WRITE / DRY_RUN / WriteGuard koşulları geçerli.
    /// </summary>
    public bool AllowPurchaseWrite { get; init; }

    /// <summary>
    /// Geriye tarihli faturada EDM'den istenen yan seri (EDM_EARSIV_BACKDATE_SERIES / EDM_EFATURA_BACKDATE_SERIES; şirket başına). Burada YALNIZCA önizleme uyarısının
    /// metni içindir (hoşgörülü okunur: boş / geçersiz → null); asıl uygulama ve doğrulama <c>EdmOptions</c>'ta (geçersiz değer orada açık hata verir).
    /// </summary>
    public string? EdmBackdateSeriesEArchive { get; init; }
    public string? EdmBackdateSeriesEInvoice { get; init; }

    public static IntegrationOptions FromEnv(IReadOnlyDictionary<string, string> env) => new()
    {
        EdmBackdateSeriesEArchive = LenientSeries(env, "EDM_EARSIV_BACKDATE_SERIES"),
        EdmBackdateSeriesEInvoice = LenientSeries(env, "EDM_EFATURA_BACKDATE_SERIES"),
        EBelge = ParseBool(env, "WOLVOX_EBELGE", false),
        AllowPurchaseWrite = ParseBool(env, "WOLVOX_ALLOW_PURCHASE_WRITE", false),
        AppMode = env.GetValueOrDefault("APP_MODE", "discovery"),
        AutoInvoice = ParseBool(env, "AUTO_INVOICE", false),
        AllowDirectDbWrite = ParseBool(env, "ALLOW_DIRECT_DB_WRITE", false),
        DryRun = ParseBool(env, "DRY_RUN", true),
        SubmissionDbPath = env.GetValueOrDefault("SUBMISSION_DB_PATH", "data/submissions.db"),
    };

    private static string? LenientSeries(IReadOnlyDictionary<string, string> env, string key) =>
        env.TryGetValue(key, out var v) && v.Trim().ToUpperInvariant() is { Length: 3 } s && s.All(char.IsAsciiLetterOrDigit) ? s : null;

    private static bool ParseBool(IReadOnlyDictionary<string, string> env, string key, bool fallback) =>
        env.TryGetValue(key, out var v) && bool.TryParse(v, out var b) ? b : fallback;
}
