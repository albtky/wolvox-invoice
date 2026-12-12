using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Cards;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Text;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Kolay Fatura "Cari ekle" / "Stok ekle": WOLVOX'ta yeni kart (kullanıcı kararı 2026-10-06). Önizleme salt okunur;
/// kayıt <see cref="WriteGuard"/> + ayrıca <c>WOLVOX_ALLOW_CARD_WRITE=true</c> ister (fatura yazımından bağımsız açılıp kapanır).
/// Yazımlar tek tek (kilitle): çift tıklamada ikinci istek ilk kartı görür (aynı VKN / barkod / ad kontrolü).
/// </summary>
/// <summary>Cari pasife alma (active=false) / geri alma (active=true) isteği.</summary>
public sealed class CustomerStatusRequest
{
    public bool? Active { get; set; }
}

/// <summary>Cari kartı düzenleme isteği (form değerleri; boş metin = alanı boşalt). Firma kartında yalnızca ünvan, kişi kartında ad + soyad dikkate alınır.</summary>
public sealed class CustomerEditRequest
{
    public string? TradeName { get; set; }
    public string? FirstName { get; set; }
    public string? LastName { get; set; }
    public string? TaxOffice { get; set; }
    public string? Address { get; set; }
    public string? City { get; set; }
    public string? District { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
}

public sealed class WebCardService(
    CardWriteService cards, WolvoxDirectory directory, WebUserStore users, IntegrationOptions options,
    IReadOnlyDictionary<string, string> env, WolvoxReadOnlyDb db, DefaultValueProfile? profile, SubmissionStore store, ILogger<WebCardService> log)
{
    public const string CardWriteFlag = "WOLVOX_ALLOW_CARD_WRITE";
    /// <summary>Mevcut stok kartını düzenleme (kart ekleme izninden ayrı; varsayılan kapalı).</summary>
    public const string StockUpdateFlag = "WOLVOX_ALLOW_STOCK_UPDATE";
    /// <summary>Mevcut cari kartını sınırlı düzenleme (ünvan/ad, vergi dairesi, adres, il, ilçe, telefon, e-posta; kart ekleme izninden ayrı; varsayılan kapalı).</summary>
    public const string CustomerUpdateFlag = "WOLVOX_ALLOW_CUSTOMER_UPDATE";
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly StockCardUpdater _stockUpdater = new(db);
    private readonly CustomerCardUpdater _customerUpdater = new(db);
    private readonly CustomerStatusUpdater _customerStatus = new(db);

    /// <summary>Cari listesinden pasife alma / geri alma (varsayılan kapalı; diğer kart izinlerinden ayrı).</summary>
    public const string CustomerPassiveFlag = "WOLVOX_ALLOW_CUSTOMER_PASSIVE";
    public bool CustomerPassiveFlagOn => bool.TryParse(env.GetValueOrDefault(CustomerPassiveFlag), out var v) && v;

    public bool CardWriteFlagOn => bool.TryParse(env.GetValueOrDefault(CardWriteFlag), out var v) && v;
    public bool StockUpdateFlagOn => bool.TryParse(env.GetValueOrDefault(StockUpdateFlag), out var v) && v;

    /// <summary>Stok kartı düzenleme gerçekten yazılır mı (DRY_RUN kapalı, yazma izni ve stok güncelleme izni açık).</summary>
    public bool StockUpdateEnabled => options.AllowDirectDbWrite && !options.DryRun && StockUpdateFlagOn;

    public bool CustomerUpdateFlagOn => bool.TryParse(env.GetValueOrDefault(CustomerUpdateFlag), out var v) && v;

    /// <summary>Cari kartı düzenleme gerçekten yazılır mı (DRY_RUN kapalı, yazma izni ve cari güncelleme izni açık).</summary>
    public bool CustomerUpdateEnabled => options.AllowDirectDbWrite && !options.DryRun && CustomerUpdateFlagOn;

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

    /// <summary>Düzenleme penceresi için stok kartının güncel hali (salt okunur). Fiyat yalnızca tek "SATIŞ FİYATI -1" satırı varsa düzenlenebilir.</summary>
    public async Task<object> GetStockAsync(long id, CancellationToken ct)
    {
        var s = await _stockUpdater.ReadAsync(id, ct);
        if (s is null) return Fail("NOT_FOUND", new() { "Stok kartı bulunamadı." });
        return new
        {
            ErrorCode = (string?)null, Errors = Array.Empty<string>(),
            Item = new
            {
                s.Id, s.Code, s.Name, s.Barcode, VatRate = s.Vat, s.WebVisible,
                Price = s.Sale?.Price, PriceCurrency = s.Sale?.Account == "$" ? "USD" : "TRY", PriceEditable = s.Sale is { RowCount: 1 },
            },
            Editable = StockUpdateEnabled, EditFlag = StockUpdateFlagOn,
        };
    }

    /// <summary>
    /// Mevcut stok kartını düzenler (Stok sayımı ekranındaki ürün adına tıklama; kullanıcı kararı 2026-10-29). Düzenlenenler: ad, barkod, KDV,
    /// web görünürlüğü, satış fiyatı (<see cref="StockCardUpdater"/>). Kod ve resim değişmez. Yazım <see cref="WriteGuard"/> + <c>WOLVOX_ALLOW_STOCK_UPDATE=true</c>
    /// ister; DRY_RUN'da yalnızca fark gösterilir. Açık sayım oturumlarındaki ad / barkod kopyası güncellenir.
    /// </summary>
    public async Task<CardResult> UpdateStockAsync(long id, StockCardRequest r, string user, string? ip, CancellationToken ct)
    {
        const string action = "card_stock_update";
        var (card, errors) = CardValidator.Stock(r, options.AllowedVatRates);
        if (card is null) return Fail("VALIDATION_ERROR", errors);
        if (card.ImageBytes is not null) return Fail("IMAGE_NOT_SUPPORTED", new() { "Kart düzenlemede resim değiştirilemez." });

        await _writeLock.WaitAsync(ct);
        try
        {
            directory.Invalidate();   // başka bir yerde değişen kart eski önbellekten okunmasın
            var before = await _stockUpdater.ReadAsync(id, ct);
            if (before is null) return Fail("NOT_FOUND", new() { "Stok kartı bulunamadı." });
            var owners = card.Barcode is not null && card.Barcode != before.Barcode
                ? await _stockUpdater.BarcodeOwnersAsync(card.Barcode, id, ct) : new List<string>();
            var plan = StockCardUpdater.Plan(before, card, owners);
            var summary = new { before.Code, Name = card.Name, card.Barcode, card.VatRate, Changes = plan.Changes.Select(c => c.Describe()).ToList() };
            if (plan.Errors.Count > 0)
            {
                users.Audit(user, action, "REJECTED", ip: ip, detail: $"{before.Code}: {plan.Errors[0]}");
                return new CardResult(plan.Errors.Any(e => e.Contains("başka stokta", StringComparison.Ordinal)) ? "DUPLICATE" : "VALIDATION_ERROR",
                    plan.Errors, plan.Warnings, before.Code, before.Id, Card: summary);
            }
            if (!plan.HasChanges)
                return new CardResult("NOTHING_TO_CHANGE", new() { "Değişiklik yok." }, plan.Warnings, before.Code, before.Id, Card: summary);

            if (options.DryRun || !options.AllowDirectDbWrite)
            {
                users.Audit(user, action, "DRY_RUN", ip: ip, detail: before.Code);
                plan.Warnings.Add("Prova: DRY_RUN açık ya da yazma izni kapalı; kart WOLVOX'ta değiştirilmedi.");
                return new CardResult(null, new(), plan.Warnings, before.Code, before.Id, DryRun: true, Card: summary);
            }
            if (!StockUpdateFlagOn)
            {
                users.Audit(user, action, "STOCK_UPDATE_DISABLED", ip: ip, detail: before.Code);
                return Fail("STOCK_UPDATE_DISABLED",
                    new() { $"WOLVOX'ta stok kartı düzenleme kapalı ({StockUpdateFlag}=true değil). Sunucu yöneticisi açabilir." }, plan.Warnings);
            }
            try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
            catch (InvalidOperationException ex)
            {
                users.Audit(user, action, "WRITE_DENIED", ip: ip, detail: ex.Message);
                return Fail("WRITE_DENIED", new() { ex.Message }, plan.Warnings);
            }

            StockUpdateOutcome outcome;
            try { outcome = await _stockUpdater.ApplyAsync(plan, WriteUser, DateTime.Now, ct); }
            catch (StockChangedException ex)
            {
                users.Audit(user, action, "CONFLICT", ip: ip, detail: before.Code);
                return Fail("CARD_CHANGED", new() { ex.Message }, plan.Warnings);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Stok kartı güncellenemedi ({Code})", before.Code);
                users.Audit(user, action, "WOLVOX_ERROR", ip: ip, detail: $"{before.Code}: {ex.GetType().Name}");
                return Fail("WOLVOX_ERROR", new() { "Stok kartı WOLVOX'ta güncellenemedi (işlem geri alındı): " + ex.Message.Split('\n')[0] }, plan.Warnings);
            }
            finally { directory.Invalidate(); }

            var refreshed = store.RefreshStockCountItemCard(id, card.Name, card.Barcode);
            if (!outcome.VerifiedClean)
            {
                log.LogWarning("Stok kartı güncellendi ama doğrulama farkı var: {Code} {Error} {Issues}", before.Code, outcome.VerificationError, string.Join("; ", outcome.Issues));
                plan.Warnings.Add("Kart güncellendi; geri okuma kontrolünde fark var, WOLVOX'ta kartı kontrol edin.");
            }
            users.Audit(user, action, "UPDATED", ip: ip, detail: $"{before.Code} (BLKODU {id}): {string.Join("; ", outcome.Applied)}; sayım satırı {refreshed}");
            log.LogInformation("Stok kartı güncellendi: {User} {Code} ({Id}) {Changes}", user, before.Code, id, string.Join("; ", outcome.Applied));
            return new CardResult(null, new(), plan.Warnings, before.Code, id, Written: true, Card: summary,
                Verification: new { Clean = outcome.VerifiedClean, outcome.Issues, outcome.VerificationError });
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>Belge çıktısı (teklif / sipariş PDF'i) için cari kartından adres, vergi dairesi, telefon, e-posta (salt okunur).</summary>
    /// <summary>Cari kartı (salt okunur): e-İrsaliye alıcı adresi ve iletişim bilgisi.</summary>
    public Task<ExistingCustomer?> ReadCustomerAsync(long id, CancellationToken ct) => _customerUpdater.ReadAsync(id, ct);

    public async Task<CustomerContact?> ReadContactAsync(long id, CancellationToken ct)
    {
        var c = await _customerUpdater.ReadAsync(id, ct);
        if (c is null) return null;
        var place = string.Join(" / ", new[] { c.District, c.City }.Where(x => !string.IsNullOrWhiteSpace(x)));
        var address = string.Join("\n", new[] { c.Address, place }.Where(x => !string.IsNullOrWhiteSpace(x)));
        return new CustomerContact(address.Length > 0 ? address : null, c.TaxOffice, c.Phone, c.Email);
    }

    private bool PreviewOnly => options.DryRun || !options.AllowDirectDbWrite;

    private CardResult Unreadable(Exception ex, long id)
    {
        log.LogWarning("Cari durumu okunamadı ({Id}, {Error})", id, ex.GetType().Name);
        return Fail("WOLVOX_UNAVAILABLE", new() { "WOLVOX'tan cari kartı okunamadı; biraz sonra yeniden deneyin. Kartta değişiklik yapılmadı." });
    }

    /// <summary>Pasife alma onayı için kartın durumu ve bakiyesi (salt okunur).</summary>
    public async Task<object> GetCustomerStatusAsync(long id, CancellationToken ct)
    {
        CustomerStatus? s;
        try { s = await _customerStatus.ReadAsync(id, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException) { return Unreadable(ex, id); }
        if (s is null) return Fail("NOT_FOUND", new() { "Cari kartı bulunamadı." });
        return new
        {
            ErrorCode = (string?)null, Errors = Array.Empty<string>(),
            Item = new { s.Id, s.Code, s.Name, Active = s.Active is null or 1, Passive = s.Active == 0, s.PassiveSince, s.Debit, s.Credit, s.Balance },
            DryRun = PreviewOnly,
            CanWrite = !PreviewOnly && CustomerPassiveFlagOn,
            Blocked = !PreviewOnly && !CustomerPassiveFlagOn
                ? $"Sunucuda cari pasife alma izni kapalı ({CustomerPassiveFlag}=true değil)." : null,
        };
    }

    /// <summary>
    /// Cari kartını pasife alır ya da geri aktife alır (<see cref="CustomerStatusUpdater"/>; kart silinmez). Yazım <see cref="WriteGuard"/> +
    /// <c>WOLVOX_ALLOW_CUSTOMER_PASSIVE=true</c> ister (şirket başına <c>COMPANY_&lt;kod&gt;_</c> önekiyle); DRY_RUN'da yazılmaz.
    /// </summary>
    public async Task<CardResult> SetCustomerActiveAsync(long id, bool active, string user, string? ip, CancellationToken ct)
    {
        var action = active ? "card_customer_activate" : "card_customer_passive";
        await _writeLock.WaitAsync(ct);
        try
        {
            CustomerStatus? before;
            try { before = await _customerStatus.ReadAsync(id, ct); }
            catch (Exception ex) when (ex is not OperationCanceledException) { return Unreadable(ex, id); }
            if (before is null) return Fail("NOT_FOUND", new() { "Cari kartı bulunamadı." });
            if (CustomerStatusUpdater.Refusal(before.Active, active) is { } refusal)
            {
                directory.Invalidate();   // liste eski durumu gösteriyor olabilir
                users.Audit(user, action, "CONFLICT", ip: ip, detail: before.Code);
                return Fail("CARD_CHANGED", new() { refusal });
            }
            var warnings = new List<string>();
            if (PreviewOnly)
            {
                users.Audit(user, action, "DRY_RUN", ip: ip, detail: before.Code);
                warnings.Add("Prova: DRY_RUN açık ya da yazma izni kapalı; kart WOLVOX'ta değiştirilmedi.");
                return new CardResult(null, new(), warnings, before.Code, id, DryRun: true);
            }
            if (!CustomerPassiveFlagOn)
            {
                users.Audit(user, action, "CUSTOMER_PASSIVE_DISABLED", ip: ip, detail: before.Code);
                return Fail("CUSTOMER_PASSIVE_DISABLED",
                    new() { $"WOLVOX'ta cari pasife alma kapalı ({CustomerPassiveFlag}=true değil). Sunucu yöneticisi açabilir." });
            }
            try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
            catch (InvalidOperationException ex)
            {
                users.Audit(user, action, "WRITE_DENIED", ip: ip, detail: ex.Message);
                return Fail("WRITE_DENIED", new() { ex.Message });
            }
            try { await _customerStatus.ApplyAsync(id, active, WriteUser, DateTime.Now, ct); }
            catch (CustomerChangedException ex)
            {
                users.Audit(user, action, "CONFLICT", ip: ip, detail: before.Code);
                return Fail("CARD_CHANGED", new() { ex.Message });
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Cari durumu değiştirilemedi ({Code})", before.Code);
                users.Audit(user, action, "WOLVOX_ERROR", ip: ip, detail: $"{before.Code}: {ex.GetType().Name}");
                return Fail("WOLVOX_ERROR", new() { "Cari kartı WOLVOX'ta değiştirilemedi (işlem geri alındı): " + ex.Message.Split('\n')[0] });
            }
            finally { directory.Invalidate(); }

            // Yazım tamamlandı: geri okuma hatası işlemi başarısız göstermez
            CustomerStatus? after = null;
            try { after = await _customerStatus.ReadAsync(id, CancellationToken.None); }
            catch (Exception ex) when (ex is not OperationCanceledException) { log.LogWarning("Cari durumu geri okunamadı ({Error})", ex.GetType().Name); }
            if (after?.Active != (active ? 1 : 0))
            {
                log.LogWarning("Cari durumu yazıldı ama geri okumada farklı: {Code}", before.Code);
                warnings.Add("Yazıldı; geri okuma kontrolünde fark var, WOLVOX'ta kartı kontrol edin.");
            }
            users.Audit(user, action, "UPDATED", ip: ip, detail: $"{before.Code} (BLKODU {id}): AKTIF {before.Active?.ToString() ?? "boş"} → {(active ? 1 : 0)}");
            log.LogInformation("Cari durumu değişti: {User} {Code} ({Id}) aktif={Active}", user, before.Code, id, active);
            return new CardResult(null, new(), warnings, before.Code, id, Written: true);
        }
        finally { _writeLock.Release(); }
    }

    /// <summary>Düzenleme penceresi için cari kartının güncel hali (salt okunur).</summary>
    public async Task<object> GetCustomerAsync(long id, CancellationToken ct)
    {
        var c = await _customerUpdater.ReadAsync(id, ct);
        if (c is null) return Fail("NOT_FOUND", new() { "Cari kartı bulunamadı." });
        return new
        {
            ErrorCode = (string?)null, Errors = Array.Empty<string>(),
            Item = new { c.Id, c.Code, c.TradeName, c.FirstName, c.LastName, c.IsCompany, c.TaxOffice, c.Address, c.City, c.District, c.Phone, c.Email },
            Editable = CustomerUpdateEnabled, EditFlag = CustomerUpdateFlagOn,
        };
    }

    /// <summary>
    /// Mevcut cari kartını düzenler (Cari listesi → Düzenle; kullanıcı kararı 2026-11-05, her şirkette). Düzenlenenler: ünvan (firma) / ad + soyad (kişi),
    /// vergi dairesi, adres, il, ilçe, telefon, e-posta (<see cref="CustomerCardUpdater"/>). Kod, VKN/TCKN, döviz, e-belge türü, bakiye değişmez.
    /// Yazım <see cref="WriteGuard"/> + <c>WOLVOX_ALLOW_CUSTOMER_UPDATE=true</c> ister (şirket başına <c>COMPANY_&lt;kod&gt;_</c> önekiyle); DRY_RUN'da yalnızca fark gösterilir.
    /// </summary>
    public async Task<CardResult> UpdateCustomerAsync(long id, CustomerEditRequest r, string user, string? ip, CancellationToken ct)
    {
        const string action = "card_customer_update";
        await _writeLock.WaitAsync(ct);
        try
        {
            directory.Invalidate();   // başka bir yerde değişen kart eski önbellekten okunmasın
            var before = await _customerUpdater.ReadAsync(id, ct);
            if (before is null) return Fail("NOT_FOUND", new() { "Cari kartı bulunamadı." });
            var plan = CustomerCardUpdater.Plan(before, new CustomerEdit(r.TradeName, r.FirstName, r.LastName, r.TaxOffice, r.Address, r.City, r.District, r.Phone, r.Email));
            var summary = new { before.Code, Changes = plan.Changes.Select(c => c.Describe()).ToList() };
            if (plan.Errors.Count > 0)
            {
                users.Audit(user, action, "REJECTED", ip: ip, detail: $"{before.Code}: {plan.Errors[0]}");
                return new CardResult("VALIDATION_ERROR", plan.Errors, plan.Warnings, before.Code, before.Id, Card: summary);
            }
            if (!plan.HasChanges)
                return new CardResult("NOTHING_TO_CHANGE", new() { "Değişiklik yok." }, plan.Warnings, before.Code, before.Id, Card: summary);

            if (options.DryRun || !options.AllowDirectDbWrite)
            {
                users.Audit(user, action, "DRY_RUN", ip: ip, detail: before.Code);
                plan.Warnings.Add("Prova: DRY_RUN açık ya da yazma izni kapalı; kart WOLVOX'ta değiştirilmedi.");
                return new CardResult(null, new(), plan.Warnings, before.Code, before.Id, DryRun: true, Card: summary);
            }
            if (!CustomerUpdateFlagOn)
            {
                users.Audit(user, action, "CUSTOMER_UPDATE_DISABLED", ip: ip, detail: before.Code);
                return Fail("CUSTOMER_UPDATE_DISABLED",
                    new() { $"WOLVOX'ta cari kartı düzenleme kapalı ({CustomerUpdateFlag}=true değil). Sunucu yöneticisi açabilir." }, plan.Warnings);
            }
            try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
            catch (InvalidOperationException ex)
            {
                users.Audit(user, action, "WRITE_DENIED", ip: ip, detail: ex.Message);
                return Fail("WRITE_DENIED", new() { ex.Message }, plan.Warnings);
            }

            CustomerUpdateOutcome outcome;
            try { outcome = await _customerUpdater.ApplyAsync(plan, WriteUser, DateTime.Now, ct); }
            catch (CustomerChangedException ex)
            {
                users.Audit(user, action, "CONFLICT", ip: ip, detail: before.Code);
                return Fail("CARD_CHANGED", new() { ex.Message }, plan.Warnings);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogError(ex, "Cari kartı güncellenemedi ({Code})", before.Code);
                users.Audit(user, action, "WOLVOX_ERROR", ip: ip, detail: $"{before.Code}: {ex.GetType().Name}");
                return Fail("WOLVOX_ERROR", new() { "Cari kartı WOLVOX'ta güncellenemedi (işlem geri alındı): " + ex.Message.Split('\n')[0] }, plan.Warnings);
            }
            finally { directory.Invalidate(); }

            if (!outcome.VerifiedClean)
            {
                log.LogWarning("Cari kartı güncellendi ama doğrulama farkı var: {Code} {Error} {Issues}", before.Code, outcome.VerificationError, string.Join("; ", outcome.Issues));
                plan.Warnings.Add("Kart güncellendi; geri okuma kontrolünde fark var, WOLVOX'ta kartı kontrol edin.");
            }
            users.Audit(user, action, "UPDATED", ip: ip, detail: $"{before.Code} (BLKODU {id}): {string.Join("; ", outcome.Applied)}");
            log.LogInformation("Cari kartı güncellendi: {User} {Code} ({Id}) {Changes}", user, before.Code, id, string.Join("; ", outcome.Applied));
            return new CardResult(null, new(), plan.Warnings, before.Code, id, Written: true, Card: summary,
                Verification: new { Clean = outcome.VerifiedClean, outcome.Issues, outcome.VerificationError });
        }
        finally { _writeLock.Release(); }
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
