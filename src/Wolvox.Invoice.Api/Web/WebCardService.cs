using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Cards;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Text;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Kolay Fatura "Cari ekle" / "Stok ekle": WOLVOX'ta yeni kart (kullanıcı kararı 2026-10-06). Önizleme salt okunur;
/// kayıt <see cref="WriteGuard"/> + ayrıca <c>WOLVOX_ALLOW_CARD_WRITE=true</c> ister (fatura yazımından bağımsız açılıp kapanır).
/// Yazımlar tek tek (kilitle): çift tıklamada ikinci istek ilk kartı görür (aynı VKN / barkod / ad kontrolü).
/// </summary>
public sealed class WebCardService(
    CardWriteService cards, WolvoxDirectory directory, WebUserStore users, IntegrationOptions options,
    IReadOnlyDictionary<string, string> env, WolvoxReadOnlyDb db, DefaultValueProfile? profile, ILogger<WebCardService> log)
{
    public const string CardWriteFlag = "WOLVOX_ALLOW_CARD_WRITE";
    private readonly SemaphoreSlim _writeLock = new(1, 1);

    public bool CardWriteFlagOn => bool.TryParse(env.GetValueOrDefault(CardWriteFlag), out var v) && v;

    /// <summary>Kart gerçekten yazılır mı (DRY_RUN kapalı, yazma izni ve kart yazma izni açık).</summary>
    public bool WriteEnabled => options.AllowDirectDbWrite && !options.DryRun && CardWriteFlagOn;

    private long CustomerCounter => long.TryParse(env.GetValueOrDefault("WOLVOX_CARI_COUNTER_ID"), out var v) ? v : CardWriteService.DefaultCustomerCounter;
    private long StockCounter => long.TryParse(env.GetValueOrDefault("WOLVOX_STOK_COUNTER_ID"), out var v) ? v : CardWriteService.DefaultStockCounter;
    private string WriteUser => env.GetValueOrDefault("WOLVOX_WRITE_USER", "ENTEGRASYON");

    /// <summary>Önizleme / kayıt yanıtı (JSON snake_case).</summary>
    public sealed record CardResult(
        string? ErrorCode, List<string> Errors, List<string> Warnings,
        string? Code = null, long? Id = null, bool Written = false, bool DryRun = false,
        string? EInvoice = null, bool? GibListed = null, object? Card = null, object? Verification = null,
        string? GibSource = null);   // GIB: EDM'nin canlı GİB sorgusuyla doğrulandı · YEREL: yalnızca WOLVOX'taki liste (EDM'ye ulaşılamadı)

    // GİB mükellef sorgusu sonucu kısa süre saklanır (önizleme + kayıt + düzeltip yeniden deneme EDM'ye art arda oturum açmasın)
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, (bool Listed, DateTime Until)> GibCache = new();
    private static readonly TimeSpan GibCacheTtl = TimeSpan.FromMinutes(10), GibTimeout = TimeSpan.FromSeconds(15);

    /// <summary>
    /// EDM'nin canlı GİB e-Fatura mükellef sorgusu (CheckUser, salt okunur). WOLVOX'taki yerel liste (EFATURA_FIRMA) eski olabilir (007'de 2023'ten kalma):
    /// yeni mükellef orada görünmez ve cari yanlışlıkla e-Arşiv açılırdı. EDM tanımsız/ulaşılamaz/yavaşsa null (yerel listeye düşülür) ve not eklenir.
    /// </summary>
    private async Task<bool?> GibLiveAsync(string? taxNumber, string? tcNumber, List<string> notes, CancellationToken ct)
    {
        var id = taxNumber ?? tcNumber;
        if (string.IsNullOrWhiteSpace(id)) return null;
        if (GibCache.TryGetValue(id, out var hit) && hit.Until > DateTime.UtcNow) return hit.Listed;
        Wolvox.Invoice.Edm.EdmOptions edm;
        try { edm = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env); }
        catch (InvalidOperationException)
        {
            notes.Add("GİB'den canlı doğrulanamadı (bu şirkette EDM bağlantısı tanımlı değil); WOLVOX'taki yerel listeye göre karar verildi (liste eski olabilir).");
            return null;
        }
        var work = Task.Run(async () =>
        {
            await using var client = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(edm);
            return Wolvox.Invoice.Edm.EdmReadClient.IsActiveInvoiceUser(await client.CheckUserAsync(id), id, DateTime.Now);
        }, ct);
        try
        {
            if (await Task.WhenAny(work, Task.Delay(GibTimeout, ct)) != work)
            {
                _ = work.ContinueWith(t => { _ = t.Exception; }, TaskContinuationOptions.OnlyOnFaulted);   // geç biten istek yutulur
                log.LogWarning("GİB canlı sorgusu {Seconds} sn içinde yanıt vermedi", GibTimeout.TotalSeconds);
                notes.Add("GİB'den canlı doğrulanamadı (EDM yanıt vermedi); WOLVOX'taki yerel listeye göre karar verildi (liste eski olabilir).");
                return null;
            }
            var listed = await work;
            GibCache[id] = (listed, DateTime.UtcNow + GibCacheTtl);
            return listed;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("GİB canlı sorgusu başarısız zincir: {Chain}", ErrorText.Chain(ex));
            notes.Add("GİB'den canlı doğrulanamadı (EDM'ye ulaşılamadı); WOLVOX'taki yerel listeye göre karar verildi (liste eski olabilir).");
            return null;
        }
    }

    private static CardResult Fail(string code, List<string> errors, List<string>? warnings = null) => new(code, errors, warnings ?? new());

    public Task<CardResult> PreviewCustomerAsync(CustomerCardRequest r, CancellationToken ct) => CustomerAsync(r, null, null, write: false, ct);
    public Task<CardResult> CreateCustomerAsync(CustomerCardRequest r, string user, string? ip, CancellationToken ct) => CustomerAsync(r, user, ip, write: true, ct);
    public Task<CardResult> PreviewStockAsync(StockCardRequest r, CancellationToken ct) => StockAsync(r, null, null, write: false, ct);
    public Task<CardResult> CreateStockAsync(StockCardRequest r, string user, string? ip, CancellationToken ct) => StockAsync(r, user, ip, write: true, ct);

    private async Task<CardResult> CustomerAsync(CustomerCardRequest r, string? user, string? ip, bool write, CancellationToken ct)
    {
        var (card, errors) = CardValidator.Customer(r);
        if (card is null) return Fail("VALIDATION_ERROR", errors);
        if (write) await _writeLock.WaitAsync(ct);
        try
        {
            if (write) directory.Invalidate();   // başka bir oturumun az önce açtığı kart da görülsün
            var gibNotes = new List<string>();
            var gibLive = await GibLiveAsync(card.TaxNumber, card.TcNumber, gibNotes, ct);
            var gibSource = gibLive is null ? "YEREL" : "GIB";
            var built = await cards.PlanCustomerAsync(card, CustomerCounter, DateTime.Now, WriteUser, ct, gibLive);
            var warnings = built.Warnings;
            warnings.AddRange(gibNotes);
            var sameName = (await directory.SearchCustomersAsync(card.Name, 20, ct))
                .Where(h => !h.Suggested && TurkishSearch.Normalize(h.Entry.Name) == TurkishSearch.Normalize(card.Name)).Select(h => h.Entry.Code).ToList();
            if (sameName.Count > 0) warnings.Add($"Aynı adda cari var ({string.Join(", ", sameName)}); vergi numarası farklı.");
            var eInvoice = built.EInvoiceUsage == 1 ? "e-Fatura" : "e-Arşiv";
            var summary = new
            {
                card.Name, TaxNumber = card.TaxNumber ?? card.TcNumber, card.TaxOffice, card.Address, card.City, card.District, card.Phone, card.Email,
                Currency = CardPlanBuilder.CurrencySymbol,
            };
            if (built.Errors.Count > 0)
            {
                if (write) users.Audit(user, "card_customer", "REJECTED", ip: ip, detail: built.Errors[0]);
                return new CardResult(built.Errors.Any(e => e.Contains("zaten var", StringComparison.Ordinal)) ? "DUPLICATE" : "DOCUMENT_TYPE_MISMATCH",
                    built.Errors, warnings, built.NextCode, EInvoice: eInvoice, GibListed: built.GibListed, Card: summary, GibSource: gibSource);
            }
            if (!write)
                return new CardResult(null, new(), warnings, built.NextCode, DryRun: !WriteEnabled, EInvoice: eInvoice, GibListed: built.GibListed, Card: summary, GibSource: gibSource);
            return (await WriteAsync(built, "card_customer", user!, ip, warnings, eInvoice, built.GibListed, summary, ct)) with { GibSource = gibSource };
        }
        finally { if (write) _writeLock.Release(); }
    }

    private async Task<CardResult> StockAsync(StockCardRequest r, string? user, string? ip, bool write, CancellationToken ct)
    {
        var (card, errors) = CardValidator.Stock(r, options.AllowedVatRates);
        if (card is null) return Fail("VALIDATION_ERROR", errors);
        // Resim: WOLVOX yalnızca dosya yolunu tutar (STOK.RESIM_YOLU); dosya sunucudaki resim klasörüne kaydedilir (.env WOLVOX_STOCK_IMAGE_DIR; yazım gerçekleşirken)
        string? imagePath = null;
        if (card.ImageBytes is not null)
        {
            var dir = env.GetValueOrDefault("WOLVOX_STOCK_IMAGE_DIR")?.Trim();
            if (string.IsNullOrEmpty(dir))
                return Fail("IMAGE_DIR_MISSING", new() { "Resim klasörü tanımlı değil (sunucu .env WOLVOX_STOCK_IMAGE_DIR). Kartı resimsiz kaydedebilirsiniz." });
            imagePath = Path.Combine(dir, $"stok-{DateTime.Now:yyyyMMdd-HHmmss}-{Guid.NewGuid().ToString("N")[..6]}.{card.ImageExtension}");
            if (imagePath.Length > 150) return Fail("IMAGE_PATH_TOO_LONG", new() { $"Resim yolu WOLVOX alanına sığmıyor (en fazla 150 karakter): {imagePath.Length}. Daha kısa bir resim klasörü tanımlayın." });
        }
        if (write) await _writeLock.WaitAsync(ct);
        try
        {
            if (write) directory.Invalidate();
            var built = await cards.PlanStockAsync(card, StockCounter, DateTime.Now, WriteUser, ct, imagePath);
            var warnings = built.Warnings;
            var sameName = (await directory.SearchStocksAsync(card.Name, 20, ct))
                .Where(h => !h.Suggested && TurkishSearch.Normalize(h.Entry.Name) == TurkishSearch.Normalize(card.Name)).Select(h => h.Entry.Code).ToList();
            var summary = new
            {
                card.Name, card.Barcode, card.VatRate, PriceExclVat = card.PriceExclVat, card.PriceCurrency,
                Unit = (await cards.ReadSettingsAsync(ct)).Unit, card.WebVisible,
                Image = imagePath is null ? null : new { Path = imagePath, Bytes = card.ImageBytes!.Length },
            };
            if (built.Errors.Count > 0)
            {
                if (write) users.Audit(user, "card_stock", "REJECTED", ip: ip, detail: built.Errors[0]);
                return new CardResult("DUPLICATE", built.Errors, warnings, built.NextCode, Card: summary);
            }
            if (sameName.Count > 0)
            {
                var msg = $"Aynı adda stok var: {string.Join(", ", sameName)}";
                if (write && !r.AllowDuplicateName)
                    return new CardResult("DUPLICATE_NAME", new() { msg + ". Yine de eklemek için onay kutusunu işaretleyin." }, warnings, built.NextCode, Card: summary);
                warnings.Add(msg + ".");
            }
            if (!write) return new CardResult(null, new(), warnings, built.NextCode, DryRun: !WriteEnabled, Card: summary);
            return await WriteAsync(built, "card_stock", user!, ip, warnings, null, null, summary, ct, card.ImageBytes, imagePath);
        }
        finally { if (write) _writeLock.Release(); }
    }

    private async Task<CardResult> WriteAsync(CardPlan built, string action, string user, string? ip, List<string> warnings,
        string? eInvoice, bool? gibListed, object summary, CancellationToken ct, byte[]? imageBytes = null, string? imagePath = null)
    {
        if (options.DryRun || !options.AllowDirectDbWrite)
        {
            users.Audit(user, action, "DRY_RUN", ip: ip);
            warnings.Add("Prova: DRY_RUN açık ya da yazma izni kapalı; kart WOLVOX'a yazılmadı.");
            return new CardResult(null, new(), warnings, built.NextCode, DryRun: true, EInvoice: eInvoice, GibListed: gibListed, Card: summary);
        }
        if (!CardWriteFlagOn)
        {
            users.Audit(user, action, "CARD_WRITE_DISABLED", ip: ip);
            return Fail("CARD_WRITE_DISABLED",
                new() { $"WOLVOX'a kart yazımı kapalı ({CardWriteFlag}=true değil). Sunucu yöneticisi açabilir." }, warnings);
        }
        try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
        catch (InvalidOperationException ex)
        {
            users.Audit(user, action, "WRITE_DENIED", ip: ip, detail: ex.Message);
            return Fail("WRITE_DENIED", new() { ex.Message }, warnings);
        }

        // Resim dosyası kartın RESIM_YOLU'ndan önce yazılır (kart yazımı başarısız olursa silinir)
        if (imageBytes is not null && imagePath is not null)
        {
            try
            {
                Directory.CreateDirectory(Path.GetDirectoryName(imagePath)!);
                await File.WriteAllBytesAsync(imagePath, imageBytes, ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Stok resmi kaydedilemedi: {Path}", imagePath);
                users.Audit(user, action, "IMAGE_WRITE_FAILED", ip: ip, detail: ex.GetType().Name);
                return Fail("IMAGE_WRITE_FAILED", new() { "Resim klasörüne yazılamadı (kart eklenmedi): " + ex.Message.Split('\n')[0] }, warnings);
            }
        }
        CardWriteOutcome outcome;
        try { outcome = await cards.WriteAsync(built, profile, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            if (imagePath is not null) { try { File.Delete(imagePath); } catch { /* yetim resim kalabilir */ } }
            log.LogError(ex, "Kart yazılamadı ({Action})", action);
            users.Audit(user, action, "WOLVOX_ERROR", ip: ip, detail: ex.GetType().Name);
            return Fail("WOLVOX_ERROR", new() { "Kart WOLVOX'a yazılamadı (işlem geri alındı): " + ex.Message.Split('\n')[0] }, warnings);
        }
        finally { directory.Invalidate(); }

        var issues = outcome.Verification
            .Where(v => v.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan)
            .Select(v => $"{v.Table}.{v.Column}: plan {v.Plan ?? "∅"}, WOLVOX {v.Golden ?? "∅"}").ToList();
        if (outcome.VerificationError is not null || issues.Count > 0)
        {
            log.LogWarning("Kart yazıldı ama doğrulama farkı var: {Code} {Error} {Issues}", outcome.Code, outcome.VerificationError, string.Join("; ", issues));
            warnings.Add("Kart yazıldı; geri okuma kontrolünde fark var, WOLVOX'ta kartı kontrol edin.");
        }
        users.Audit(user, action, "CREATED", ip: ip, detail: $"{outcome.Code} (BLKODU {outcome.Id})");
        log.LogInformation("Kart açıldı: {User} {Action} {Code} ({Id})", user, action, outcome.Code, outcome.Id);
        return new CardResult(null, new(), warnings, outcome.Code, outcome.Id, Written: true, EInvoice: eInvoice, GibListed: gibListed, Card: summary,
            Verification: new { Clean = outcome.VerifiedClean, Issues = issues, outcome.VerificationError });
    }
}
