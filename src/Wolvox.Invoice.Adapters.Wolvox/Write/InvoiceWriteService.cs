using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>Plan parametreleri (yapılandırmadan veya referans faturadan gelir).</summary>
public sealed record PlanParameters(
    long CounterId,          // FATURAFISSAYAC.BLKODU
    DateTime At,             // fatura zamanı (TARIHI; kur bu ana göre)
    string User,             // KAYDEDEN
    bool CurrencyTracking,   // false → dövizsiz
    string? CashName,        // kapalı fatura kasası
    DateTime? RecordedAt = null, // kayıt anı (KAYIT_TARIHI); null = At
    bool EBelge = false,         // e-belge: kutu işaretli + yuvarlama; sayaç cariye göre (aşağıdaki iki sayaç)
    long EFaturaCounterId = 23,  // e-Fatura carisi (CARI.EFATURA_KULLAN=1) → WOLVOX_ESF
    long EArsivCounterId = 43,   // e-Arşiv carisi (2) → WOLVOX_EASF (16040/16041: WOLVOX kutu işaretlenince 43'e geçiyor)
    long PurchaseCounterId = 25); // alış faturası → WOLVOX_AF (FATURAFISSAYAC 25; numara tedarikçinin, sayaç tüketilmez)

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
        var customer = await reader.ReadCustomerAsync(customerId, ct);
        var isPurchase = request.Invoice.Type == "PURCHASE";
        var counterId = isPurchase ? p.PurchaseCounterId
            : p.EBelge ? (customer.EInvoiceUsage == EInvoiceTypeCheck.EFatura ? p.EFaturaCounterId : p.EArsivCounterId) : p.CounterId;
        var counter = await reader.ReadCounterAsync(counterId, ct);

        // e-belge türü: cari kartı x GİB listesi; tutarsızsa DocumentTypeException (plan kurulmaz). Alışta cari tedarikçi: kontrol yok.
        var typeWarnings = new List<string>();
        if (!isPurchase)
        {
            var gibListed = await reader.IsInEInvoiceRegistryAsync(new[] { customer.TaxNumber, customer.TcNumber }, ct);
            typeWarnings = EInvoiceTypeCheck.Check(customer.EInvoiceUsage, gibListed).ToList();
            EInvoiceTypeCheck.CheckCounter(counter, customer.EInvoiceUsage);
            EInvoiceTypeCheck.CheckPublicInstitution(customer.PublicInstitution, customer.EInvoiceUsage,
                InvoicePlanBuilder.Scenario(request, customer), customer.TaxNumber, request.Invoice.SpendingUnitTaxNumber);
        }

        var stocks = await reader.ReadStocksAsync(request.Items.Select(i => i.StockCode.Trim()).ToList(), ct);
        if (isPurchase) CheckPurchaseLineCurrency(customer, stocks.Values);
        var tracked = p.CurrencyTracking && customer.CurrencyTracking && !string.IsNullOrEmpty(customer.CurrencySymbol);
        // Kur: istekte verildiyse alış = satış = verilen (WOLVOX'ta elle girilen kur; USD belgelerin 313/337'si), yoksa DOVIZ_HAREKET
        var rate = !customer.CurrencyTracking || string.IsNullOrEmpty(customer.CurrencySymbol) ? null
            : request.Invoice.ExchangeRate is { } fx ? new ExchangeRate(customer.CurrencySymbol!, fx, fx, p.At)
            : await reader.ReadRateAsync(customer.CurrencySymbol!, p.At, ct);

        var documentCurrency = DocumentCurrency(request, customer);
        if (documentCurrency == "USD" && (!tracked || customer.CurrencySymbol != "$"))
            throw new DocumentTypeException(
                "Dolar (USD) belge yalnızca dolar ($) takipli caride kesilebilir; cari kartında döviz takibi yok ya da para birimi $ değil.");

        var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
            request, calc, customer, stocks, settings, counter, rate, p.At, p.User, p.CurrencyTracking, p.CashName, p.RecordedAt,
            p.EBelge && !isPurchase, documentCurrency));
        plan.Warnings.AddRange(typeWarnings);
        if (request.Invoice.ExchangeRate is not null && !tracked)
            plan.Warnings.Add("Kur verildi ama fatura döviz takipli değil; WOLVOX'a kur yazılmadı.");
        return new PlanBuildResult(plan, counter, rate);
    }

    /// <summary>
    /// Alışta satır dövizi doğrulaması: WOLVOX satırın dövizini stok kartından alıyor (001 alış satırları: € takipli stok $ caride
    /// satıra €, 15475; satışta da 33/33). Plan carinin dövizini yazar → stok kartının dövizi carininkinden farklıysa açık hata.
    /// Stok dövizsiz ya da carininkiyle aynıysa (2025+ alış satırlarının 1345/1362'si) desteklenir.
    /// </summary>
    public static void CheckPurchaseLineCurrency(CustomerDetails customer, IEnumerable<StockDetails> stocks)
    {
        var cari = customer.CurrencyTracking ? customer.CurrencySymbol?.Trim() ?? "" : "";   // planın satıra yazacağı döviz
        var bad = stocks.Where(s => !string.IsNullOrWhiteSpace(s.CurrencySymbol) && s.CurrencySymbol!.Trim() != cari)
            .Select(s => $"{s.Code} ({s.CurrencySymbol!.Trim()})").ToList();
        if (bad.Count > 0)
            throw new DocumentTypeException(
                $"Stok kartının dövizi tedarikçi carisininkinden ({(cari.Length == 0 ? "TL" : cari)}) farklı: " +
                $"{string.Join(", ", bad)}. WOLVOX bu satırı stok kartının dövizine göre yazıyor; bu durum doğrulanmadı.");
    }

    /// <summary>e-belge para birimi: istek → cari kartı (CARI.EFATURA_HESAP 2 = USD), WOLVOX gibi.</summary>
    public static string DocumentCurrency(InvoiceRequest request, CustomerDetails customer) =>
        request.Invoice.Type == "PURCHASE" ? "TRY"   // alış: e-belge alıcı tarafında, EFATURA_HESAP 1 (001'deki alışlar)
        : request.Invoice.DocumentCurrency ?? (customer.EInvoiceAccount == 2 ? "USD" : "TRY");

    /// <summary>
    /// Fatura zamanı: <c>invoice_date</c> verilmemiş veya bugünse kayıt anı; geçmiş bir günse o gün + kayıt anının saati
    /// (WOLVOX arayüzü geriye tarihli faturada böyle yazıyor). Geriye gün sınırı InvoiceValidator'da.
    /// </summary>
    public static DateTime InvoiceTime(InvoiceRequest request, DateTime now) =>
        request.Invoice.InvoiceDate is { } d && d.ToDateTime(TimeOnly.MinValue) < now.Date
            ? d.ToDateTime(TimeOnly.MinValue) + now.TimeOfDay
            : now;

    /// <summary>İsteğe özgü döviz tercihi → yapılandırma varsayılanı.</summary>
    public static bool ResolveCurrencyTracking(InvoiceRequest request, IReadOnlyDictionary<string, string> env) =>
        request.Invoice.CurrencyTracking
        ?? !string.Equals(env.GetValueOrDefault("WOLVOX_CURRENCY_TRACKING", "cari"), "off", StringComparison.OrdinalIgnoreCase);

    /// <summary>Yapılandırmadan (.env) plan parametreleri; <paramref name="now"/> = kayıt (onay) anı.</summary>
    public static PlanParameters ParametersFromEnv(InvoiceRequest request, IReadOnlyDictionary<string, string> env, DateTime now) =>
        new(
            env.TryGetValue("WOLVOX_COUNTER_ID", out var c) && long.TryParse(c, out var cid) ? cid
                : throw new InvalidOperationException(".env WOLVOX_COUNTER_ID tanımlı değil."),
            InvoiceTime(request, now),
            env.GetValueOrDefault("WOLVOX_WRITE_USER", "ENTEGRASYON"),
            ResolveCurrencyTracking(request, env),
            env.GetValueOrDefault("WOLVOX_CASH_NAME"),
            now,
            env.TryGetValue("WOLVOX_EBELGE", out var eb) && bool.TryParse(eb, out var ebv) && ebv,
            env.TryGetValue("WOLVOX_COUNTER_EFATURA", out var ef) && long.TryParse(ef, out var efv) ? efv : 23,
            env.TryGetValue("WOLVOX_COUNTER_EARSIV", out var ea) && long.TryParse(ea, out var eav) ? eav : 43,
            env.TryGetValue("WOLVOX_COUNTER_PURCHASE", out var pc) && long.TryParse(pc, out var pcv) ? pcv : 25);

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
