using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>Plan parametreleri (yapılandırmadan veya referans faturadan gelir).</summary>
public sealed record PlanParameters(
    long CounterId,          // FATURAFISSAYAC.BLKODU
    DateTime At,             // fatura zamanı
    string User,             // KAYDEDEN
    bool CurrencyTracking,   // false → dövizsiz
    string? CashName);       // kapalı fatura kasası

public sealed record PlanBuildResult(WritePlan Plan, InvoiceCounter Counter, ExchangeRate? Rate);

public sealed record WriteOutcome(
    ExecutionResult Execution,
    IReadOnlyList<ColumnResult> Verification,
    int ProfileColumnsFilled,
    string? VerificationError = null)   // yazım commit edildi ama geri okuma başarısız
{
    public bool VerifiedClean => VerificationError is null
        && !Verification.Any(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan);
}

/// <summary>
/// CLI ve API'nin ortak kullandığı plan kurma + yazma servisi.
/// Okumalar READ ONLY; yazma yalnızca <see cref="WriteAsync"/> ile ve <see cref="WriteGuard"/> çağıranın sorumluluğunda.
/// </summary>
public sealed class InvoiceWriteService(WolvoxReadOnlyDb db)
{
    public async Task<PlanBuildResult> BuildPlanAsync(InvoiceRequest request, CalculatedInvoice calc, long customerId,
        PlanParameters p, CancellationToken ct = default)
    {
        var reader = new WolvoxWriteContextReader(db);
        var settings = await reader.ReadSettingsAsync(ct);
        var counter = await reader.ReadCounterAsync(p.CounterId, ct);
        var customer = await reader.ReadCustomerAsync(customerId, ct);
        var stocks = await reader.ReadStocksAsync(request.Items.Select(i => i.StockCode.Trim()).ToList(), ct);
        var rate = customer.CurrencyTracking && !string.IsNullOrEmpty(customer.CurrencySymbol)
            ? await reader.ReadRateAsync(customer.CurrencySymbol, p.At, ct)
            : null;

        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            request, calc, customer, stocks, settings, counter, rate, p.At, p.User, p.CurrencyTracking, p.CashName));
        return new PlanBuildResult(plan, counter, rate);
    }

    /// <summary>İsteğe özgü döviz tercihi → yapılandırma varsayılanı.</summary>
    public static bool ResolveCurrencyTracking(InvoiceRequest request, IReadOnlyDictionary<string, string> env) =>
        request.Invoice.CurrencyTracking
        ?? !string.Equals(env.GetValueOrDefault("WOLVOX_CURRENCY_TRACKING", "cari"), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Yapılandırmadan (.env) plan parametreleri.</summary>
    public static PlanParameters ParametersFromEnv(InvoiceRequest request, IReadOnlyDictionary<string, string> env, DateTime at) =>
        new(
            env.TryGetValue("WOLVOX_COUNTER_ID", out var c) && long.TryParse(c, out var cid) ? cid
                : throw new InvalidOperationException(".env WOLVOX_COUNTER_ID tanımlı değil."),
            at,
            env.GetValueOrDefault("WOLVOX_WRITE_USER", "ENTEGRASYON"),
            ResolveCurrencyTracking(request, env),
            env.GetValueOrDefault("WOLVOX_CASH_NAME"));

    /// <summary>
    /// Planı uygular (tek transaction) ve yazılanı geri okuyup planla karşılaştırır.
    /// Çağıran, önce <see cref="WriteGuard.Ensure"/> ile yazma iznini doğrulamalıdır.
    /// </summary>
    public async Task<WriteOutcome> WriteAsync(PlanBuildResult built, DefaultValueProfile profile, CancellationToken ct = default)
    {
        var filled = profile.Apply(built.Plan);
        // Buradan atılan istisna = commit olmadı (rollback yapıldı)
        var exec = await new WolvoxPlanExecutor(db.Options).ExecuteAsync(built.Plan, ct);
        try
        {
            var written = await new GoldenInvoiceReader(db).ReadAsync(exec.InvoiceId, CancellationToken.None);
            return new WriteOutcome(exec, PlanComparer.Compare(built.Plan, written, built.Counter), filled);
        }
        catch (Exception ex)
        {
            // Fatura yazıldı; yalnızca doğrulama okunamadı. Çağıran CREATED olarak işaretlemeli.
            return new WriteOutcome(exec, Array.Empty<ColumnResult>(), filled, $"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
    }
}
