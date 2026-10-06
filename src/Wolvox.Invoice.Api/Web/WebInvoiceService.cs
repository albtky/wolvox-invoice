using System.Globalization;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Api.Web;

/// <summary>4 adımlı arayüzün gönderdiği fatura taslağı (cari ve stok kullanıcının seçtiği kodlarla).</summary>
public sealed class WebInvoiceDraft
{
    /// <summary>Sihirbaz oturumu kimliği (32 hex); external_id = WEB-&lt;client_id&gt;. Çift tıklamada ikinci fatura oluşmaz.</summary>
    public string? ClientId { get; set; }
    public string CustomerCode { get; set; } = "";
    public DateOnly? InvoiceDate { get; set; }
    public string? Note { get; set; }
    public bool Closed { get; set; }
    public List<WebInvoiceLine> Lines { get; set; } = new();

    /// <summary>Kullanıcının 4. adımda gördüğü genel toplam: yazımda yeniden hesaplananla kuruşu kuruşuna eşleşmeli.</summary>
    public decimal? ExpectedGrandTotal { get; set; }

    /// <summary>Girilen fiyatların para birimi: TRY ya da USD (USD fiyat kurla TL'ye çevrilir; WOLVOX'ta ana para birimi TL).</summary>
    public string PriceCurrency { get; set; } = "TRY";

    /// <summary>e-belge para birimi: TRY / USD (USD yalnızca dolar takipli caride). Boşsa cari kartı.</summary>
    public string? DocumentCurrency { get; set; }

    /// <summary>Kur (1 $ = ? ₺, en fazla 4 ondalık). Dolar fiyat ya da USD belgede zorunlu; dolar takipli caride TL faturada da verilebilir.</summary>
    public decimal? ExchangeRate { get; set; }

    /// <summary>Kur uyarısına rağmen WOLVOX kuruyla kesmeyi kullanıcı onayladı (kur verilmediğinde).</summary>
    public bool AcceptRate { get; set; }

    /// <summary>e-belge EDM portalına taslak olarak yüklensin (varsayılan). false: yalnızca WOLVOX'a yazılır, WOLVOX'tan gönderilir.</summary>
    public bool SendToEdm { get; set; } = true;
}

/// <summary>
/// WOLVOX kur denetimi (2026-10-05, production): WOLVOX döviz kartındaki eski kuru (45,2714) fatura kaydında DOVIZ_HAREKET'e
/// yeniden yazıyor; gerçek kur 49,02 iken son kayıt 45,27 oldu, ayrıca 2027 tarihli kayıtlar var. Uyarılar kullanıcıya gösterilir;
/// kur uyarılıyken fatura ancak elle kur ya da açık onayla kesilir.
/// </summary>
public static class RateCheck
{
    /// <summary>Son kur, son 14 günün en yüksek kurundan bu orandan fazla düşükse şüpheli (TL'de 2 haftada %3 değer kazanımı olağan dışı).</summary>
    public const decimal MaxDropFromRecentPeak = 0.03m;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public static List<string> Warnings(ExchangeRate? latest, IReadOnlyList<ExchangeRate> history, int futureCount, DateTime? firstFuture, DateTime now)
    {
        var w = new List<string>();
        if (latest is null || latest.Sell <= 0)
        {
            w.Add("WOLVOX'ta dolar kuru kaydı yok; kuru elle girin.");
            return w;
        }
        var age = now - latest.Date;
        if (age > TimeSpan.FromDays(1))
            w.Add($"WOLVOX kur kaydı {(int)age.TotalDays} gün önceye ait ({latest.Date.ToString("dd.MM.yyyy HH:mm", Tr)}).");
        var recent = history.Where(h => h.Sell > 0 && h.Date >= now.AddDays(-14)).Select(h => h.Sell).ToList();
        if (recent.Count > 0 && recent.Max() is var peak && latest.Sell < peak * (1 - MaxDropFromRecentPeak))
            w.Add($"WOLVOX son kuru ({latest.Sell.ToString("N4", Tr)}) son 14 günün en yüksek kurundan ({peak.ToString("N4", Tr)}) " +
                  $"%{((1 - latest.Sell / peak) * 100).ToString("N1", Tr)} düşük; WOLVOX döviz kartındaki eski kur olabilir.");
        if (futureCount > 0)
            w.Add($"WOLVOX'ta ileri tarihli {futureCount} dolar kuru kaydı var (ilki {firstFuture?.ToString("dd.MM.yyyy", Tr)}); WOLVOX'ta düzeltilmeli.");
        return w;
    }
}

public sealed class WebInvoiceLine
{
    public string StockCode { get; set; } = "";
    public decimal Quantity { get; set; }
    public decimal Price { get; set; }
    public bool PriceIncludesVat { get; set; }
    public decimal VatRate { get; set; }
}

public sealed class WebMessage
{
    public string? Message { get; set; }
}

/// <summary>Web taslağı ↔ entegrasyon isteği dönüşümü (saf; test edilir).</summary>
public static class WebInvoiceMapper
{
    /// <summary>InvoiceValidator: unit_price en fazla 4 ondalık.</summary>
    public const int PricePrecision = 4;

    /// <summary>Dolar fiyat hassasiyeti: WOLVOX döviz birim fiyatını 3 haneye yuvarlıyor (AYAR.STOK_FIYAT_HASSASIYETI; 16016: 184.388).</summary>
    public const int UsdPricePrecision = 3;

    public static decimal ExclusivePrice(decimal price, bool includesVat, decimal vatRate, int precision = PricePrecision) =>
        includesVat ? Math.Round(price / (1 + vatRate / 100m), precision, MidpointRounding.AwayFromZero) : price;

    public static bool UsesUsd(WebInvoiceDraft d) => d.PriceCurrency == "USD" || d.DocumentCurrency == "USD";

    /// <summary>
    /// WOLVOX'a giden TL birim fiyat (KDV hariç). Dolar fiyat: KDV hariç $ (3 hane) × kur, 4 haneye. Böylece WOLVOX'un türettiği
    /// döviz fiyatı (TL / kur, 3 hane) girilen $ fiyata geri döner: 184.388 × 48.878 = 9012.5167 → 9012.5167 / 48.878 = 184.388.
    /// </summary>
    public static decimal TlUnitPrice(WebInvoiceLine l, string priceCurrency, decimal? rate) =>
        priceCurrency == "USD"
            ? Math.Round(ExclusivePrice(l.Price, l.PriceIncludesVat, l.VatRate, UsdPricePrecision) * (rate ?? throw new InvalidOperationException("Kur yok.")),
                PricePrecision, MidpointRounding.AwayFromZero)
            : ExclusivePrice(l.Price, l.PriceIncludesVat, l.VatRate);

    /// <summary>Kullanıcının girdiği fiyatlarla beklenen KDV dahil toplam (kuruş). KDV dahil satır yoksa null.</summary>
    public static decimal? IntendedGrandTotal(WebInvoiceDraft d) =>
        d.Lines.Any(l => l.PriceIncludesVat)
            ? Math.Round(d.Lines.Sum(l => l.Quantity * (l.PriceIncludesVat ? l.Price : l.Price * (1 + l.VatRate / 100m))), 2, MidpointRounding.AwayFromZero)
            : null;

    public static bool IsValidClientId(string? id) =>
        id is { Length: 32 } && id.All(c => char.IsAsciiHexDigitLower(c) || char.IsAsciiDigit(c));

    public static string ExternalId(string clientId) => "WEB-" + clientId;

    public static InvoiceRequest ToRequest(WebInvoiceDraft d, string externalId, WolvoxDirectory.CustomerEntry customer,
        IReadOnlyDictionary<string, WolvoxDirectory.StockEntry> stocks) => new()
    {
        ExternalId = externalId,
        Customer = new CustomerInfo { Code = customer.Code },
        Invoice = new InvoiceHeader
        {
            Type = "SALE",
            Currency = "TRY",
            Description = string.IsNullOrWhiteSpace(d.Note) ? null : d.Note.Trim(),
            InvoiceDate = d.InvoiceDate,
            Closed = d.Closed,
            // KAMU: harcama birimi = carinin VKN'si (WOLVOX'taki 342 KAMU faturasının 341'i); kullanıcı 4. adımda görür
            SpendingUnitTaxNumber = customer.PublicInstitution ? customer.TaxNumber : null,
            DocumentCurrency = d.DocumentCurrency,
            // Kur yalnızca dolar takipli caride WOLVOX'a yazılır (alış = satış = kur; TL faturada da: WOLVOX kuru eski olduğunda
            // kullanıcı düzeltir, 2026-10-05). TL caride $ fiyat burada TL'ye çevrilir, kur yazılmaz.
            ExchangeRate = customer.CurrencySymbol == "$" ? d.ExchangeRate : null,
        },
        Items = d.Lines.Select(l => new InvoiceItem
        {
            StockCode = l.StockCode.Trim(),
            Quantity = l.Quantity,
            Unit = stocks.TryGetValue(l.StockCode.Trim(), out var s) && !string.IsNullOrWhiteSpace(s.Unit) ? s.Unit!.Trim() : "ADET",
            UnitPrice = TlUnitPrice(l, d.PriceCurrency, d.ExchangeRate),
            VatRate = l.VatRate,
        }).ToList(),
        Totals = d.ExpectedGrandTotal is { } g ? new SourceTotals { GrandTotal = g } : null,
    };
}

/// <summary>Web sihirbazının iş mantığı: arama, mesajdan doldurma, önizleme, kesme. WOLVOX'a yazım mevcut onay akışından.</summary>
public sealed class WebInvoiceService(
    InvoiceApiService api, WolvoxDirectory directory, WebUserStore users, AiInvoiceParser ai, AiOptions aiOptions,
    IntegrationOptions options, WolvoxReadOnlyDb db, IReadOnlyDictionary<string, string> env, ILogger<WebInvoiceService> log)
{
    /// <summary>EDM'den okunan fatura PDF'i ya da hata (kod + kullanıcıya gösterilecek metin).</summary>
    public sealed record PdfResult(byte[]? Content, string FileName, string? ErrorCode = null, string? Error = null, int Status = 200);

    /// <summary>
    /// Siteden kesilen faturanın PDF görüntüsü EDM'den (GetInvoice, PDF; yalnızca okuma — taslak için de çalışır, 16042/PBS…130).
    /// Fatura kayıttaki EDM UUID'siyle aranır; kayıt dışı/başka kaynaklı faturalar verilmez.
    /// </summary>
    public async Task<PdfResult> PdfAsync(string externalId, string user, string? ip, CancellationToken ct)
    {
        if (!externalId.StartsWith("WEB-", StringComparison.Ordinal) || !WebInvoiceMapper.IsValidClientId(externalId[4..]))
            return new PdfResult(null, "", "VALIDATION_ERROR", "Geçersiz fatura kimliği.", 400);
        var rec = api.Get(externalId);
        if (rec is null || rec.WolvoxInvoiceId is null) return new PdfResult(null, "", "NOT_FOUND", "Fatura bulunamadı.", 404);

        // EDM'ye entegrasyon yüklemediyse (ör. "EDM'ye taslak gönder" kapalı) fatura WOLVOX'tan gönderilmiş olabilir: ETTN WOLVOX'ta
        WolvoxWriteContextReader.InvoiceState? state = null;
        if (string.IsNullOrEmpty(rec.EdmUuid))
        {
            try { state = (await new WolvoxWriteContextReader(db).ReadInvoiceStatesAsync(new[] { rec.WolvoxInvoiceId.Value }, ct)).GetValueOrDefault(rec.WolvoxInvoiceId.Value); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("PDF: WOLVOX durumu okunamadı ({Error})", ex.GetType().Name);
                return new PdfResult(null, "", "WOLVOX_UNAVAILABLE", "WOLVOX'a ulaşılamadı; faturanın e-belge bilgisi okunamadı.", 503);
            }
            if (state is null) return new PdfResult(null, "", "NOT_FOUND", "Fatura WOLVOX'ta bulunamadı (silinmiş olabilir).", 404);
        }
        var (edmId, edmUuid) = PdfKey(rec, state);
        if (edmId is null && edmUuid is null)
            return new PdfResult(null, "", "NO_EDOCUMENT",
                "Bu fatura EDM'ye yüklenmedi ve WOLVOX'tan da henüz gönderilmedi; PDF, e-belge gönderildikten sonra açılır.", 409);
        Wolvox.Invoice.Edm.EdmOptions edmOptions;
        try { edmOptions = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env); }
        catch (InvalidOperationException) { return new PdfResult(null, "", "EDM_NOT_CONFIGURED", "EDM bağlantısı yapılandırılmamış.", 503); }
        try
        {
            await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(edmOptions);
            var inv = (await edm.GetOutgoingInvoiceAsync(edmUuid is null ? edmId : null, edmUuid, Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.PDF)).FirstOrDefault();
            var pdf = ExtractPdf(inv?.CONTENT?.Value);
            if (pdf is null)
                return new PdfResult(null, "", "EDM_PDF_NOT_FOUND", "EDM'de bu faturanın PDF'i bulunamadı (taslak portalda silinmiş olabilir).", 404);
            users.Audit(user, "pdf", "OK", externalId, ip);
            return new PdfResult(pdf, $"{rec.EdmInvoiceNo ?? edmId ?? inv?.ID ?? edmUuid}.pdf");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "EDM PDF okunamadı: {ExternalId}", externalId);
            return new PdfResult(null, "", "EDM_ERROR", "EDM'ye ulaşılamadı ya da PDF okunamadı; biraz sonra tekrar deneyin.", 502);
        }
    }

    private static readonly System.Text.RegularExpressions.Regex GibNo = new(@"^[A-Z0-9]{3}\d{13}$", System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// EDM'de PDF'i aranacak anahtar: entegrasyonun yüklediği ETTN; yoksa WOLVOX'tan gönderilmiş faturanın (EFATURA_DURUM 2)
    /// EFATURA_GUID'i, o da yoksa GİB numarası (EFATURA_FATURANO / FATURA_NO, ör. PBE2026000000433). Hiçbiri yoksa (null, null).
    /// </summary>
    public static (string? Id, string? Uuid) PdfKey(Wolvox.Invoice.Core.Idempotency.SubmissionRecord rec, WolvoxWriteContextReader.InvoiceState? wolvox)
    {
        if (!string.IsNullOrEmpty(rec.EdmUuid)) return (rec.EdmInvoiceNo, rec.EdmUuid);
        if (wolvox is not { EInvoiceStatus: 2 }) return (null, null);
        var guid = wolvox.EInvoiceGuid?.Trim().Trim('{', '}');
        if (Guid.TryParse(guid, out var g)) return (wolvox.EInvoiceNo ?? wolvox.InvoiceNo, g.ToString().ToUpperInvariant());
        var no = new[] { wolvox.EInvoiceNo, wolvox.InvoiceNo }.Select(n => n?.Trim()).FirstOrDefault(n => n is not null && GibNo.IsMatch(n));
        return (no, null);
    }

    /// <summary>EDM içeriği doğrudan PDF ya da içinde PDF olan ZIP olabilir.</summary>
    public static byte[]? ExtractPdf(byte[]? content)
    {
        if (content is not { Length: > 4 }) return null;
        if (content[0] == (byte)'%' && content[1] == (byte)'P' && content[2] == (byte)'D' && content[3] == (byte)'F') return content;
        if (content[0] == (byte)'P' && content[1] == (byte)'K')
        {
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(content));
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".pdf", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ExtractPdf(ms.ToArray());
        }
        return null;
    }

    /// <summary>
    /// Önerilen dolar kuru: şu anki son DOVIZ_HAREKET kaydı (satış), tarihiyle. WOLVOX'ta bu tablo bazen eski kur kaydıyla
    /// güncelleniyor (2 Eylül'de 48,19'dan sonra 45,27 kaydı) → arayüz tarihi gösterir, kullanıcı kuru düzeltebilir.
    /// </summary>
    public async Task<object?> RateAsync(CancellationToken ct)
    {
        var (latest, warnings) = await RateStatusAsync(ct);
        return new { Symbol = "$", latest?.Buy, latest?.Sell, latest?.Date, Warnings = warnings };
    }

    /// <summary>Şu anki WOLVOX dolar kuru ve denetim uyarıları (bkz. <see cref="RateCheck"/>).</summary>
    private async Task<(ExchangeRate? Latest, List<string> Warnings)> RateStatusAsync(CancellationToken ct)
    {
        var now = DateTime.Now;
        var (history, futureCount, firstFuture) = await new WolvoxWriteContextReader(db).ReadRateHistoryAsync("$", now, 30, ct);
        var latest = history.FirstOrDefault();
        return (latest, RateCheck.Warnings(latest, history, futureCount, firstFuture, now));
    }

    public const int MaxBackdateDays = 7;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");
    public bool AiConfigured => aiOptions.Configured;

    public static object CustomerDto(WolvoxDirectory.CustomerEntry c, bool suggested = false) => new
    {
        c.Code, c.Name, c.TaxNumber, c.TcNumber, c.City,
        EInvoice = c.EInvoiceUsage switch { 1 => "e-Fatura", 2 => "e-Arşiv", _ => null },
        c.PublicInstitution,
        Currency = c.CurrencySymbol,                                                    // "$" = dolar takipli
        DefaultDocumentCurrency = c.EInvoiceAccount == 2 && c.CurrencySymbol == "$" ? "USD" : "TRY",
        Suggested = suggested,                                                          // "Bunu mu demek istediniz?"
    };

    public static object StockDto(WolvoxDirectory.StockEntry s, bool suggested = false) =>
        new { s.Code, s.Name, s.Barcode, s.Unit, s.VatRate, Suggested = suggested };

    public async Task<object> SearchCustomersAsync(string? q, CancellationToken ct) =>
        (await directory.SearchCustomersAsync(q, 20, ct)).Select(h => CustomerDto(h.Entry, h.Suggested)).ToList();

    public async Task<object> SearchStocksAsync(string? q, CancellationToken ct) =>
        (await directory.SearchStocksAsync(q, 20, ct)).Select(h => StockDto(h.Entry, h.Suggested)).ToList();

    /// <summary>
    /// Tek aday, kod/VKN/barkod tam eşleşmesi ya da adın birebir aynısı tek ise seçili gelir; yoksa kullanıcı seçer.
    /// Benzerlik önerileri (yazım hatası vb.) asla otomatik seçilmez.
    /// </summary>
    public static T? Confident<T>(IReadOnlyList<WolvoxDirectory.Hit<T>> hits) where T : class =>
        hits.Count > 0 && hits[0].Suggested ? null
        : hits.Count == 1 ? hits[0].Entry
        : hits.Count > 1 && (hits[0].Exact || hits[0].Score >= 600) && !(hits[1].Exact || hits[1].Score >= 600) ? hits[0].Entry
        : null;

    /// <summary>Mesaj → yapay zekâ alanları → WOLVOX'ta aday arama → sihirbaz ön doldurma (yazım yok).</summary>
    public async Task<object> ParseAsync(string message, string user, string? ip, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var parsed = await ai.ParseAsync(message, today, ct);
        var warnings = new List<string>();

        var customerQuery = parsed.CustomerTaxNumber ?? parsed.CustomerName;
        var customerHits = await directory.SearchCustomersAsync(customerQuery, 5, ct);
        if (customerHits.Count == 0 && parsed.CustomerTaxNumber is not null && parsed.CustomerName is not null)
            customerHits = await directory.SearchCustomersAsync(customerQuery = parsed.CustomerName, 5, ct);
        var customer = Confident(customerHits);
        if (customerQuery is null) warnings.Add("Mesajda cari adı bulunamadı.");
        else if (customerHits.Count == 0) warnings.Add($"\"{customerQuery}\" için cari bulunamadı; 1. adımda arayın.");
        else if (customerHits[0].Suggested) warnings.Add($"\"{customerQuery}\" adında cari yok; benzer cariler listelendi, doğru olanı seçin.");
        else if (customer is null) warnings.Add($"\"{customerQuery}\" için birden çok cari var; 1. adımda seçin.");

        DateOnly? date = null;
        if (parsed.InvoiceDate is { } ds)
        {
            if (DateOnly.TryParseExact(ds, "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d)) date = d;
            else warnings.Add($"Fatura tarihi anlaşılamadı ({ds}).");
            if (date > today) { warnings.Add("Fatura tarihi ileri tarihli olamaz; bugün alındı."); date = null; }
            else if (date < today.AddDays(-MaxBackdateDays)) warnings.Add($"Fatura tarihi en fazla {MaxBackdateDays} gün geriye olabilir.");
        }

        var items = new List<object>();
        foreach (var it in parsed.Items)
        {
            var query = it.ProductCode ?? it.ProductName;
            var hits = await directory.SearchStocksAsync(query, 5, ct);
            if (hits.Count == 0 && it.ProductCode is not null && it.ProductName is not null)
                hits = await directory.SearchStocksAsync(query = it.ProductName, 5, ct);
            var stock = Confident(hits);
            var flags = new List<string>();
            if (hits.Count == 0) flags.Add("Ürün bulunamadı");
            else if (hits[0].Suggested) flags.Add("Tam eşleşme yok, benzer ürünü seçin");
            else if (stock is null) flags.Add("Birden çok ürün eşleşti, seçin");
            if (it.Quantity is null or <= 0) flags.Add("Adet yok");
            if (it.UnitPrice is null or < 0) flags.Add("Fiyat yok");
            if (it.PriceIncludesVat is null) flags.Add("KDV dahil/hariç belirtilmedi");
            var vat = it.VatRate ?? stock?.VatRate;
            if (it.VatRate is { } mv && stock?.VatRate is { } sv && mv != sv) flags.Add($"Mesajdaki KDV %{mv}, stok kartında %{sv}");
            items.Add(new
            {
                Query = query,
                Candidates = hits.Select(h => StockDto(h.Entry, h.Suggested)).ToList(),
                Selected = stock is null ? null : StockDto(stock),
                it.Quantity, Price = it.UnitPrice, it.PriceIncludesVat, VatRate = vat, it.Unit, Flags = flags,
            });
        }
        if (parsed.Items.Count == 0) warnings.Add("Mesajda ürün bulunamadı.");

        users.Audit(user, "ai_parse", "OK", ip: ip, detail: $"mesaj={message.Length} karakter, satır={parsed.Items.Count}");
        return new
        {
            Customer = new
            {
                Query = customerQuery,
                Candidates = customerHits.Select(h => CustomerDto(h.Entry, h.Suggested)).ToList(),
                Selected = customer is null ? null : CustomerDto(customer),
            },
            InvoiceDate = date, parsed.Note, parsed.Closed, Items = items, Warnings = warnings,
            PriceCurrency = parsed.PriceCurrency?.Trim().ToUpperInvariant() is "USD" or "$" ? "USD" : parsed.PriceCurrency is null ? null : "TRY",
        };
    }

    private async Task<(InvoiceRequest? Request, InvoiceResponse? Error, WolvoxDirectory.CustomerEntry? Customer)> BuildAsync(
        WebInvoiceDraft d, string externalId, CancellationToken ct)
    {
        var errors = new List<string>();
        var customer = string.IsNullOrWhiteSpace(d.CustomerCode) ? null : await directory.CustomerByCodeAsync(d.CustomerCode, ct);
        if (customer is null) errors.Add("Cari seçilmedi ya da bulunamadı.");
        if (d.Lines.Count == 0) errors.Add("En az bir ürün satırı gerekli.");
        if (d.PriceCurrency is not ("TRY" or "USD")) errors.Add("Fiyat para birimi TL ya da USD olmalı.");
        if (d.DocumentCurrency is not (null or "TRY" or "USD")) errors.Add("Belge para birimi TL ya da USD olmalı.");
        if (WebInvoiceMapper.UsesUsd(d) && d.ExchangeRate is not > 0) errors.Add("Dolar kullanılan faturada kur girin (1 $ = ? ₺).");
        if (d.DocumentCurrency == "USD" && customer is not null && customer.CurrencySymbol != "$")
            errors.Add("USD belge yalnızca dolar takipli caride kesilebilir.");
        if (d.PriceCurrency == "USD" && d.Lines.Any(l => !l.PriceIncludesVat && decimal.Round(l.Price, WebInvoiceMapper.UsdPricePrecision) != l.Price))
            errors.Add("Dolar fiyat en fazla 3 ondalık olabilir (WOLVOX döviz fiyat hassasiyeti).");
        var stocks = new Dictionary<string, WolvoxDirectory.StockEntry>(StringComparer.Ordinal);
        foreach (var l in d.Lines)
        {
            if (await directory.StockByCodeAsync(l.StockCode, ct) is { } s) stocks[s.Code] = s;
            else errors.Add($"Stok bulunamadı: {l.StockCode}");
            if (l.PriceIncludesVat && l.VatRate < 0) errors.Add("KDV oranı geçersiz.");
        }
        if (errors.Count > 0)
            return (null, new InvoiceResponse { ExternalId = externalId, ErrorCode = "VALIDATION_ERROR", Errors = errors }, customer);
        return (WebInvoiceMapper.ToRequest(d, externalId, customer!, stocks), null, customer);
    }

    /// <summary>4. adım: doğrulama + eşleştirme + hesap + plan (DRY_RUN; yazım ve depo kaydı yok).</summary>
    public async Task<object> PreviewAsync(WebInvoiceDraft d, CancellationToken ct)
    {
        var (request, error, customer) = await BuildAsync(d, "WEB-PREVIEW", ct);
        if (error is not null) return error;
        request!.Totals = null;   // önizleme toplamı kendisi hesaplar
        var (r, calcTotal, dvz) = await api.PreviewAsync(request, ct);
        var warnings = r.Warnings.Where(w => !w.StartsWith("Kaynak toplamı", StringComparison.Ordinal)).ToList();
        // Geriye tarih uyarısı hem doğrulamada hem planda üretiliyor: plandaki (gün sayılı) kalsın
        if (warnings.Any(w => w.Contains("geriye tarihli (", StringComparison.Ordinal)))
            warnings.RemoveAll(w => w.StartsWith("Geriye tarihli fatura (", StringComparison.Ordinal));
        decimal? grand = calcTotal is { } t ? Math.Round(t, 2, MidpointRounding.AwayFromZero) : null;
        decimal R2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
        // KDV dahil girilen fiyatın yuvarlama farkı, fiyatın girildiği para biriminde
        var intended = WebInvoiceMapper.IntendedGrandTotal(d);
        if (d.PriceCurrency == "USD")
        {
            if (intended is { } i && dvz is not null && i != R2(dvz.Total))
                warnings.Add($"KDV dahil girdiğiniz fiyatlarla toplam {i.ToString("N2", Tr)} $ olurdu; KDV hariç dolar fiyat 3 haneye " +
                             $"yuvarlandığı için fatura toplamı {R2(dvz.Total).ToString("N2", Tr)} $.");
        }
        else if (intended is { } i && grand is { } g && i != g)
            warnings.Add($"KDV dahil girdiğiniz fiyatlarla toplam {i.ToString("N2", Tr)} TL olurdu; KDV hariç birim fiyat 4 haneye " +
                         $"yuvarlandığı için fatura toplamı {g.ToString("N2", Tr)} TL.");
        if (d.PriceCurrency == "USD" && customer!.CurrencySymbol != "$")
            warnings.Add($"Cari dolar takipli değil: dolar fiyatlar {d.ExchangeRate?.ToString("N4", Tr)} kuruyla TL'ye çevrildi; fatura TL, dolar karşılığı tutulmaz.");
        if (customer!.PublicInstitution)
            warnings.Add($"Kamu kurumu: KAMU faturası olarak kesilir, harcama birimi VKN'si = carinin VKN'si ({customer.TaxNumber}).");
        // Dolar takipli caride kur girilmediyse WOLVOX kuru kullanılır: şüpheliyse uyar (kesmede elle kur ya da onay istenir)
        var rateWarnings = customer.CurrencySymbol == "$" && d.ExchangeRate is null ? (await RateStatusAsync(ct)).Warnings : new List<string>();
        warnings.AddRange(rateWarnings.Select(x => "Kur: " + x));
        return new
        {
            r.ErrorCode, r.Errors, Warnings = warnings, r.Totals, GrandTotal = grand,
            Customer = CustomerDto(customer),
            Lines = request.Items.Select((i, n) => new
            {
                i.StockCode, i.Quantity, i.Unit, UnitPriceExclVat = i.UnitPrice, i.VatRate,
                UsdPrice = dvz is not null && n < dvz.LinePrices.Count ? dvz.LinePrices[n] : (decimal?)null,
                UsdTotal = dvz is not null && n < dvz.LineTotals.Count ? R2(dvz.LineTotals[n]) : (decimal?)null,
            }),
            // Dolar takipli faturada $ karşılıkları; USD belgede e-belgeye giden tutarlar
            Usd = dvz is null ? null : new { dvz.Rate, dvz.DocumentCurrency, Subtotal = R2(dvz.Subtotal), Vat = R2(dvz.Vat), Total = R2(dvz.Total) },
            DocumentCurrency = dvz?.DocumentCurrency ?? "TRY",
            d.PriceCurrency,
            RateWarnings = rateWarnings,
            r.Plan,
            Write = new { options.DryRun, options.AllowDirectDbWrite, options.EBelge },
        };
    }

    /// <summary>"Faturayı kes": kayıt (aynı client_id → aynı kayıt) + onay (WOLVOX yazımı, e-belge taslağı).</summary>
    public async Task<object> SubmitAsync(WebInvoiceDraft d, string user, string? ip, CancellationToken ct)
    {
        if (!WebInvoiceMapper.IsValidClientId(d.ClientId))
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { "client_id geçersiz." } };
        var externalId = WebInvoiceMapper.ExternalId(d.ClientId!);
        if (d.ExpectedGrandTotal is null)
            return new InvoiceResponse { ExternalId = externalId, ErrorCode = "VALIDATION_ERROR", Errors = { "Önce 4. adımda önizleme yapılmalı." } };
        var (request, error, customer) = await BuildAsync(d, externalId, ct);
        if (error is not null) return error;
        if (customer!.CurrencySymbol == "$" && d.ExchangeRate is null && !d.AcceptRate
            && (await RateStatusAsync(ct)).Warnings is { Count: > 0 } rw)
            return new InvoiceResponse
            {
                ExternalId = externalId, ErrorCode = "RATE_CHECK",
                Errors = rw.Append("3. adımda güncel kuru girin ya da WOLVOX kuruyla devam etmeyi onaylayın.").ToList(),
            };

        // Aynı sihirbaz: WOLVOX'a yazılmamışsa (ör. DRY_RUN) içerik güncellenir; yazılmışsa ikinci fatura oluşmaz
        var existing = api.Get(externalId);
        if (existing?.WolvoxInvoiceId is not null)
            return new InvoiceResponse
            {
                ExternalId = externalId, Status = existing.Status, Replayed = true,
                Wolvox = new { InvoiceId = existing.WolvoxInvoiceId, InvoiceNo = existing.WolvoxInvoiceNo },
                EInvoice = existing.EdmUuid is null ? null : new { Uuid = existing.EdmUuid, InvoiceNo = existing.EdmInvoiceNo },
                Warnings = { "Bu fatura zaten kesildi." },
            };
        var sub = existing is null ? await api.SubmitAsync(request!, ct) : await api.ReviseAsync(request!, ct);
        if (sub.ErrorCode is not null)
        {
            users.Audit(user, "invoice", sub.ErrorCode, externalId, ip);
            return InvoiceResponse.From(sub);
        }

        var approved = await api.ApproveAsync(externalId, ct, uploadEInvoice: d.SendToEdm);
        var rec = api.Get(externalId);
        users.Audit(user, "invoice", approved.ErrorCode ?? (approved.DryRun ? "DRY_RUN" : approved.Status?.ToString() ?? "?"), externalId, ip,
            $"wolvox={rec?.WolvoxInvoiceNo ?? "-"} edm={rec?.EdmInvoiceNo ?? "-"}");
        log.LogInformation("Web faturası: {User} {ExternalId} {Status} {Error}", user, externalId, approved.Status, approved.ErrorCode);
        return approved;
    }

    // ---------- kesilen faturalar ----------

    public const string WebPrefix = "WEB-";
    public const int MaxListDays = 366;
    public const int MaxListItems = 2000;
    public const int RecentCount = 5;   // yan paneldeki "Son kesilenler"

    /// <summary>Faturayı kesen web denetim satırının sonuçları (InvoiceStatus adları; hata/DRY_RUN değil).</summary>
    private static readonly string[] CutResults =
        { nameof(InvoiceStatus.Created), nameof(InvoiceStatus.Completed), nameof(InvoiceStatus.EInvoicePending) };

    /// <summary>Kolay Fatura'dan kesilmiş (WOLVOX'a yazılmış) bir fatura. Tutar TL, KDV dahil (kullanıcının 4. adımda onayladığı).</summary>
    public sealed record InvoiceListItem(
        string ExternalId, DateOnly InvoiceDate, DateTimeOffset CutAt, string? Username,
        string? CustomerCode, string? CustomerName, decimal? Total, string DocumentCurrency,
        InvoiceStatus Status, string? InvoiceNo, string? WolvoxNo, string? EdmNo, bool HasPdf,
        bool? InWolvox, int? WolvoxEInvoiceStatus);

    /// <summary>Son kesilen faturalar (yan panel): en yeni <paramref name="limit"/> fatura.</summary>
    public async Task<object> RecentAsync(int limit, CancellationToken ct) =>
        (await RowsAsync(api.ListWritten(WebPrefix, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, limit), ct)).Items;

    /// <summary>
    /// Faturalar sayfası: fatura tarihi [from, to] aralığındaki faturalar, yeniden eskiye (varsayılan son 30 gün).
    /// Kaynak entegrasyonun deposu (yalnızca WOLVOX'a yazılmış WEB-… kayıtları); WOLVOX'taki güncel numara/durum salt okunur eklenir.
    /// </summary>
    public async Task<object> ListAsync(DateOnly? from, DateOnly? to, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var t = to ?? today;
        var f = from ?? t.AddDays(-29);
        if (f > t)
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { "Başlangıç tarihi bitiş tarihinden sonra olamaz." } };
        if (t.DayNumber - f.DayNumber >= MaxListDays)
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { $"En fazla {MaxListDays} günlük aralık listelenir." } };

        // Fatura tarihi kesim gününden en fazla 7 gün geride: kesim zamanı [f − 1 gün, t + 7 + 2 gün) aralığında aranır (saat dilimi payı)
        var createdFrom = new DateTimeOffset(f.AddDays(-1).ToDateTime(TimeOnly.MinValue));
        var createdTo = new DateTimeOffset(t.AddDays(MaxBackdateDays + 2).ToDateTime(TimeOnly.MinValue));
        var records = api.ListWritten(WebPrefix, createdFrom, createdTo, MaxListItems + 1);
        var (items, warnings) = await RowsAsync(records.Take(MaxListItems).ToList(), ct);
        items = items.Where(i => i.InvoiceDate >= f && i.InvoiceDate <= t)
            .OrderByDescending(i => i.InvoiceDate).ThenByDescending(i => i.CutAt).ToList();
        if (records.Count > MaxListItems) warnings.Add($"İlk {MaxListItems} kayıt gösteriliyor; aralığı daraltın.");
        return new
        {
            From = f, To = t, Count = items.Count,
            TotalTl = items.Where(i => i.InWolvox != false).Sum(i => i.Total ?? 0m),   // WOLVOX'ta silinenler toplama girmez
            Items = items, Warnings = warnings,
        };
    }

    private async Task<(List<InvoiceListItem> Items, List<string> Warnings)> RowsAsync(
        IReadOnlyList<(Wolvox.Invoice.Core.Idempotency.SubmissionRecord Record, string? RequestJson)> records, CancellationToken ct)
    {
        var warnings = new List<string>();
        var items = new List<InvoiceListItem>();
        if (records.Count == 0) return (items, warnings);
        var authors = users.LatestByExternalId("invoice", records.Select(r => r.Record.ExternalId).ToList(), CutResults);
        Dictionary<long, WolvoxWriteContextReader.InvoiceState>? states = null;
        try
        {
            states = await new WolvoxWriteContextReader(db).ReadInvoiceStatesAsync(records.Select(r => r.Record.WolvoxInvoiceId!.Value).ToList(), ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Fatura listesi: WOLVOX durumu okunamadı ({Error})", ex.GetType().Name);
            warnings.Add("WOLVOX'a ulaşılamadı; faturaların WOLVOX'taki güncel numarası ve durumu gösterilemiyor.");
        }

        foreach (var (rec, json) in records)
        {
            InvoiceRequest? req = null;
            try { if (json is not null) req = InvoiceJson.Deserialize(json); }
            catch (Exception ex) when (ex is not OperationCanceledException) { /* eski/bozuk kayıt: cari ve tutar boş görünür */ }
            var author = authors.GetValueOrDefault(rec.ExternalId);
            var cutAt = author?.At ?? rec.CreatedAt;
            var code = req?.Customer?.Code;
            var customer = string.IsNullOrWhiteSpace(code) ? null : await directory.CustomerByCodeAsync(code, ct);
            var st = states is null ? null : states.GetValueOrDefault(rec.WolvoxInvoiceId!.Value);
            items.Add(new InvoiceListItem(
                rec.ExternalId,
                req?.Invoice?.InvoiceDate ?? DateOnly.FromDateTime(cutAt.LocalDateTime),   // boş = kesim günü
                cutAt, author?.Username, code, customer?.Name,
                req?.Totals?.GrandTotal,
                req?.Invoice?.DocumentCurrency == "USD" ? "USD" : "TRY",
                rec.Status,
                rec.EdmInvoiceNo ?? st?.InvoiceNo ?? rec.WolvoxInvoiceNo,   // WOLVOX'tan gönderilince FATURA_NO = EDM no
                rec.WolvoxInvoiceNo, rec.EdmInvoiceNo, PdfKey(rec, st) is not (null, null),   // WOLVOX'tan gönderilmişse de PDF var
                states is null ? null : st is not null, st?.EInvoiceStatus));
        }
        return (items, warnings);
    }
}
