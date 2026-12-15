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

    /// <summary>Periyodik plandan hazırlanan fatura: plan kimliği ve kesilen dönem tarihi. Fatura kesilince dönem kapanır, plan ilerler.</summary>
    public string? RecurringPlanId { get; set; }
    public DateOnly? RecurringDue { get; set; }

    /// <summary>Sipariş / tekliften hazırlanan fatura: belge kimliği (32 hex). Fatura WOLVOX'a yazılınca belge "Faturalandı" olur; aynı belge iki kez faturalanamaz.</summary>
    public string? SourceDocumentId { get; set; }

    /// <summary>Faturaya bağlanacak irsaliyeler (aynı cari). Fatura WOLVOX'a yazılınca irsaliyeler faturaya bağlanır.</summary>
    public List<long>? DespatchIds { get; set; }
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

    /// <summary>Faturada görünecek ürün adı (isteğe bağlı; boşsa stok kartı adı). Yer tutucu stok adı kullanan şirketler (007) için.</summary>
    public string? Description { get; set; }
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
            Description = string.IsNullOrWhiteSpace(l.Description) ? null : l.Description.Trim(),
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
    IntegrationOptions options, WolvoxReadOnlyDb db, IReadOnlyDictionary<string, string> env, ILogger<WebInvoiceService> log,
    TcmbRates tcmb, IsbankRates isbank, RecurringService recurring, DocumentService documents, DespatchService? despatches = null)
{
    /// <summary>EDM'den okunan fatura PDF'i ya da hata (kod + kullanıcıya gösterilecek metin).</summary>
    public sealed record PdfResult(byte[]? Content, string FileName, string? ErrorCode = null, string? Error = null, int Status = 200);

    /// <summary>
    /// Siteden kesilen faturanın PDF görüntüsü EDM'den (GetInvoice, PDF; yalnızca okuma — taslak için de çalışır, 16042/PBS…130).
    /// Fatura kayıttaki EDM UUID'siyle aranır; kayıt dışı/başka kaynaklı faturalar verilmez.
    /// </summary>
    public async Task<PdfResult> PdfAsync(string externalId, string user, string? ip, CancellationToken ct)
    {
        string? edmId, edmUuid, knownNo;
        if (WolvoxListId(externalId) is { } wolvoxId)
        {
            // WOLVOX'tan EDM'ye gönderilmiş fatura (Faturalar sayfası "WOLVOX'tan gönderilenler"): anahtar WOLVOX kaydından
            WolvoxWriteContextReader.InvoiceState? st;
            try { st = (await new WolvoxWriteContextReader(db).ReadInvoiceStatesAsync(new[] { wolvoxId }, ct)).GetValueOrDefault(wolvoxId); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("PDF: WOLVOX durumu okunamadı ({Error})", ex.GetType().Name);
                return new PdfResult(null, "", "WOLVOX_UNAVAILABLE", "WOLVOX'a ulaşılamadı; faturanın e-belge bilgisi okunamadı.", 503);
            }
            if (st is null) return new PdfResult(null, "", "NOT_FOUND", "Fatura WOLVOX'ta bulunamadı (silinmiş olabilir).", 404);
            (edmId, edmUuid) = WolvoxPdfKey(st);
            knownNo = st.EInvoiceNo;
        }
        else
        {
            var panelId = (Wolvox.Invoice.Core.Partner.UzdContract.IsReserved(externalId) || Wolvox.Invoice.Core.Partner.SaleContract.IsReserved(externalId))
                && externalId.Length <= 64;   // Uzaktan Destek / satış kapısı
            if (!panelId && (!externalId.StartsWith("WEB-", StringComparison.Ordinal) || !WebInvoiceMapper.IsValidClientId(externalId[4..])))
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
            (edmId, edmUuid) = PdfKey(rec, state);
            knownNo = rec.EdmInvoiceNo;
        }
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
            return new PdfResult(pdf, $"{knownNo ?? edmId ?? inv?.ID ?? edmUuid}.pdf");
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
        return wolvox is null ? (null, null) : WolvoxPdfKey(wolvox);
    }

    /// <summary>WOLVOX'tan gönderilmiş faturanın (EFATURA_DURUM 2) EDM anahtarı: EFATURA_GUID, yoksa GİB numarası.</summary>
    public static (string? Id, string? Uuid) WolvoxPdfKey(WolvoxWriteContextReader.InvoiceState wolvox)
    {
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
        // TCMB döviz satış: arayüzün önerdiği kur (kullanıcı kararı 2026-10-06); seçilirse faturaya elle kur olarak gider
        // İş Bankası banka satış: TCMB'nin altında bilgi, kullanıcı seçebilir (2026-10-07). İkisi paralel okunur.
        var tTask = tcmb.UsdAsync(ct);
        var iTask = isbank.UsdAsync(ct);
        var t = await tTask;
        var i = await iTask;
        return new
        {
            Symbol = "$", latest?.Buy, latest?.Sell, latest?.Date, Warnings = warnings,
            Tcmb = t is null ? null : new { Buy = t.ForexBuying, Sell = t.ForexSelling, t.Date },
            Isbank = i is null ? null : new { i.Buy, i.Sell, At = i.FetchedAt },
        };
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
        c.Id, c.Code, c.Name, c.TaxNumber, c.TcNumber, c.City,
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

    /// <summary>
    /// Cari listesi (aktif kartlar, salt okunur): arama + sayfa (20/50/100) + temizlik süzgeçleri
    /// (<paramref name="number"/>: numara durumu; <paramref name="missing"/>: virgülle eksik alanlar).
    /// </summary>
    public async Task<object> ListCustomersAsync(string? q, int? page, int? size, string? number, string? missing, CancellationToken ct)
    {
        var r = await directory.ListCustomersAsync(q, page ?? 1, size ?? 20, Wolvox.Invoice.Core.Customer.CustomerFilter.Parse(number, missing), ct);
        var l = r.Page;
        return new
        {
            l.Total, l.Page, l.Size, l.Pages, r.Counts,
            Items = l.Items.Select(c => new
            {
                c.Id, c.Code, c.Name, c.TaxNumber, c.TcNumber, c.City, EInvoice = c.EInvoiceUsage switch { 1 => "e-Fatura", 2 => "e-Arşiv", _ => null },
                c.PublicInstitution, Currency = c.CurrencySymbol, Issues = c.Tags.OrderBy(t => t, StringComparer.Ordinal).ToList(),
            }).ToList(),
        };
    }

    /// <summary>Stok listesi (aktif kartlar, salt okunur): arama + sayfa (20/50/100). Düzenleme mevcut stok kartı düzenleme akışıyla (<c>Id</c> = BLKODU).</summary>
    public async Task<object> ListStocksAsync(string? q, int? page, int? size, CancellationToken ct)
    {
        var l = await directory.ListStocksAsync(q, page ?? 1, size ?? 20, ct);
        return new { l.Total, l.Page, l.Size, l.Pages, Items = l.Items.Select(s => new { s.Id, s.Code, s.Name, s.Barcode, s.Unit, s.VatRate }).ToList() };
    }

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
        {
            var replay = new InvoiceResponse
            {
                ExternalId = externalId, Status = existing.Status, Replayed = true,
                Wolvox = new { InvoiceId = existing.WolvoxInvoiceId, InvoiceNo = existing.WolvoxInvoiceNo },
                EInvoice = existing.EdmUuid is null ? null : new { Uuid = existing.EdmUuid, InvoiceNo = existing.EdmInvoiceNo },
                Warnings = { "Bu fatura zaten kesildi." },
            };
            // Fatura kesilmiş ama plan o sırada ilerletilememişse (ör. depo hatası) yeniden denemede dönem kapatılır; kapalıysa değişmez
            if (d.RecurringPlanId is { } rp && d.RecurringDue is { } rd) recurring.RecordInvoiced(rp, rd, externalId, existing.WolvoxInvoiceNo, user);
            if (d.SourceDocumentId is { } sdoc) documents.RecordInvoiced(sdoc, externalId, existing.WolvoxInvoiceNo, user);
            if (d.DespatchIds is { Count: > 0 } sent) despatches?.RecordInvoiced(sent, externalId, existing.WolvoxInvoiceNo, user);
            return replay;
        }
        // Periyodik plandan geliyorsa: dönem hâlâ sıradaki dönem mi (aynı dönem iki kez faturalanmasın) — WOLVOX'a yazmadan önce
        if (d.RecurringPlanId is not null || d.RecurringDue is not null)
        {
            if (d.RecurringPlanId is null || d.RecurringDue is null)
                return new InvoiceResponse { ExternalId = externalId, ErrorCode = "VALIDATION_ERROR", Errors = { "Periyodik plan kimliği ve dönem tarihi birlikte gönderilmeli." } };
            if (recurring.CheckForInvoice(d.RecurringPlanId, d.RecurringDue.Value) is { } planError)
                return new InvoiceResponse { ExternalId = externalId, ErrorCode = "RECURRING_STALE", Errors = { planError } };
        }
        // Sipariş / tekliften geliyorsa: belge hâlâ faturalanabilir mi (aynı belge iki kez faturalanmasın) — WOLVOX'a yazmadan önce
        if (d.SourceDocumentId is { } srcDoc && documents.CheckForInvoice(srcDoc) is { } docError)
            return new InvoiceResponse { ExternalId = externalId, ErrorCode = "DOCUMENT_STALE", Errors = { docError } };
        // İrsaliyeden geliyorsa: irsaliyeler hâlâ açık ve aynı cariye ait mi (aynı irsaliye iki kez faturalanmasın)
        if (d.DespatchIds is { Count: > 0 } linked && despatches?.CheckForInvoice(linked, d.CustomerCode) is { } despatchError)
            return new InvoiceResponse { ExternalId = externalId, ErrorCode = "DESPATCH_STALE", Errors = { despatchError } };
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
        // Fatura WOLVOX'a yazıldıysa (prova değil) periyodik planın dönemi kapanır. e-belge/EDM adımı hata verse bile WOLVOX'ta fatura var → dönem kapanır.
        if (d.RecurringPlanId is { } planId && d.RecurringDue is { } due && !approved.DryRun && rec?.WolvoxInvoiceId is not null
            && !recurring.RecordInvoiced(planId, due, externalId, rec.WolvoxInvoiceNo, user))
            approved.Warnings.Add("Fatura kesildi ama periyodik plan ilerletilemedi: Periyodik sayfasında planı kontrol edin (dönemi 'Atla' ile kapatın; yeniden fatura kesmeyin).");
        if (d.SourceDocumentId is { } docId && !approved.DryRun && rec?.WolvoxInvoiceId is not null
            && !documents.RecordInvoiced(docId, externalId, rec.WolvoxInvoiceNo, user))
            approved.Warnings.Add("Fatura kesildi ama sipariş / teklif 'Faturalandı' olarak işaretlenemedi: Sipariş / Teklif sayfasında belgeyi kontrol edin (yeniden fatura kesmeyin).");
        if (d.DespatchIds is { Count: > 0 } done && !approved.DryRun && rec?.WolvoxInvoiceId is not null)
            despatches?.RecordInvoiced(done, externalId, rec.WolvoxInvoiceNo, user);
        return approved;
    }

    // ---------- gelen faturalar (EDM gelen kutusu; kullanıcı isteği 2026-10-08) ----------

    public const int MaxIncomingDays = 93;
    public const int IncomingPageSize = 100;   // CLI'da 100'lük sayfa canlı EDM'den okundu; 500'lük sayfa 001'de CommunicationException verdi (2026-10-12)
    public const int MaxIncomingItems = 2000;

    /// <summary>EDM'den gelen bir e-fatura (yalnızca başlık).</summary>
    public sealed record IncomingItem(
        string? Uuid, string? InvoiceNo, DateOnly? IssueDate, DateTimeOffset? ReceivedAt,
        string? SenderTaxId, string? SenderName, decimal? Amount, string? Currency,
        string? Profile, string? InvoiceType, string? Response, string? Status, bool HasPdf,
        string? ProcessedWolvoxNo = null,          // Kolay Fatura'dan alış faturası olarak işlendiyse WOLVOX numarası
        DateTimeOffset? ProcessedAt = null,        // işlenme (WOLVOX'a yazım) zamanı
        bool InWolvox = false);                    // WOLVOX'ta aynı tedarikçinin aynı numaralı alış faturası var (elle girilmiş)

    /// <summary>EDM başlığı → liste satırı. Yanıt (ticari faturada kabul/red): ACCEPT / REJECT / boş (bekliyor ya da gerekmez).</summary>
    public static IncomingItem IncomingDto(Wolvox.Invoice.Edm.Generated.INVOICE inv)
    {
        var h = inv.HEADER;
        var uuid = inv.UUID?.Trim();
        return new IncomingItem(
            string.IsNullOrEmpty(uuid) ? null : uuid, inv.ID?.Trim(),
            h is null || h.ISSUE_DATE == default ? null : DateOnly.FromDateTime(h.ISSUE_DATE),
            h is null || h.CDATE == default ? null : new DateTimeOffset(h.CDATE),
            h?.SENDER?.Trim(), h?.SUPPLIER?.Trim(),
            h?.PAYABLE_AMOUNT?.Value, h?.PAYABLE_AMOUNT is null ? null : h.PAYABLE_AMOUNT.currencyID.ToString(),
            h?.PROFILEID?.Trim(), h?.INVOICE_TYPE?.Trim(), h?.RESPONSE_CODE?.Trim() is { Length: > 0 } rc ? rc : null,
            h?.STATUS_DESCRIPTION?.Trim() is { Length: > 0 } sd ? sd : h?.STATUS?.Trim(),
            Guid.TryParse(uuid, out _));
    }

    /// <summary>
    /// Gelen faturalar: fatura tarihi [from, to] (en fazla 93 gün, varsayılan son 30 gün). EDM'den yalnızca başlıklar okunur;
    /// okundu bilgisi değiştirilmez (MarkInvoice çağrılmaz; WOLVOX'un kendi gelen fatura alımı etkilenmez).
    /// </summary>
    public async Task<object> IncomingAsync(DateOnly? from, DateOnly? to, string user, string? ip, CancellationToken ct)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var t = to ?? today;
        var f = from ?? t.AddDays(-29);
        if (f > t)
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { "Başlangıç tarihi bitiş tarihinden sonra olamaz." } };
        if (t.DayNumber - f.DayNumber >= MaxIncomingDays)
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { $"Gelen faturalarda en fazla {MaxIncomingDays} günlük aralık listelenir." } };
        Wolvox.Invoice.Edm.EdmOptions o;
        try { o = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env); }
        catch (InvalidOperationException) { return new InvoiceResponse { ErrorCode = "EDM_NOT_CONFIGURED", Errors = { "EDM bağlantısı yapılandırılmamış." } }; }

        var all = new List<Wolvox.Invoice.Edm.Generated.INVOICE>();
        var warnings = new List<string>();
        try
        {
            await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(o);
            for (var offset = 0; offset < MaxIncomingItems; offset += IncomingPageSize)
            {
                var page = await edm.ListIncomingAsync(f.ToDateTime(TimeOnly.MinValue), t.ToDateTime(TimeOnly.MinValue), IncomingPageSize, offset);
                // Sayfalama desteklenmiyorsa aynı sayfa döner: tekrar eden UUID'de dur
                var fresh = page.Where(p => !all.Any(a => a.UUID == p.UUID)).ToList();
                all.AddRange(fresh);
                if (page.Length < IncomingPageSize || fresh.Count == 0) break;
                if (offset + IncomingPageSize >= MaxIncomingItems) warnings.Add($"İlk {MaxIncomingItems} gelen fatura gösteriliyor; aralığı daraltın.");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Gelen faturalar okunamadı ({Error}: {Message}) zincir: {Chain}", ex.GetType().Name, ex.GetBaseException().Message.Split('\n')[0], ErrorText.Chain(ex));
            users.Audit(user, "incoming", "EDM_ERROR", ip: ip);
            return new InvoiceResponse { ErrorCode = "EDM_ERROR", Errors = { "EDM'ye ulaşılamadı ya da gelen faturalar okunamadı; biraz sonra tekrar deneyin." } };
        }
        var items = all.Select(IncomingDto)
            .Where(i => i.IssueDate is null || (i.IssueDate >= f && i.IssueDate <= t))
            .Select(i => Guid.TryParse(i.Uuid, out var g) && api.Get(IncomingPurchaseMapper.ExternalId(g)) is { WolvoxInvoiceId: not null } p
                ? i with { ProcessedWolvoxNo = p.WolvoxInvoiceNo ?? "?", ProcessedAt = p.UpdatedAt } : i)
            .OrderByDescending(i => i.IssueDate).ThenByDescending(i => i.ReceivedAt).ToList();
        // WOLVOX'ta aynı numarayla girilmiş alış faturası (Kolay Fatura dışında, elle): salt okunur; cari VKN/TCKN gönderenle aynı olmalı
        try
        {
            var found = await new WolvoxWriteContextReader(db).ReadPurchasesByNumbersAsync(
                items.Where(i => i.ProcessedWolvoxNo is null && i.InvoiceNo is not null).Select(i => i.InvoiceNo!).ToList(), ct);
            if (found.Count > 0)
                items = items.Select(i => i.ProcessedWolvoxNo is null && found.Any(w =>
                        string.Equals(w.InvoiceNo, i.InvoiceNo, StringComparison.OrdinalIgnoreCase)
                        && i.SenderTaxId is { } tax && (w.TaxNumber == tax || w.TcNumber == tax))
                    ? i with { InWolvox = true } : i).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Gelen faturalar: WOLVOX alış kontrolü okunamadı ({Error})", ex.GetType().Name);
            warnings.Add("WOLVOX'a ulaşılamadı; faturaların WOLVOX'a girilip girilmediği gösterilemiyor.");
        }
        users.Audit(user, "incoming", "OK", ip: ip, detail: $"{f:yyyy-MM-dd}..{t:yyyy-MM-dd} {items.Count} fatura");
        return new
        {
            From = f, To = t, Count = items.Count,
            TotalTl = items.Where(i => i.Currency is "TRY" or null).Sum(i => i.Amount ?? 0m),
            OtherCurrencies = items.Count(i => i.Currency is not ("TRY" or null)),
            Items = items, Warnings = warnings,
        };
    }

    /// <summary>Gelen faturanın PDF görüntüsü (EDM GetInvoice IN, PDF; okundu bilgisi değişmez).</summary>
    public async Task<PdfResult> IncomingPdfAsync(string uuid, string user, string? ip, CancellationToken ct)
    {
        if (!Guid.TryParse(uuid, out var g)) return new PdfResult(null, "", "VALIDATION_ERROR", "Geçersiz fatura kimliği.", 400);
        Wolvox.Invoice.Edm.EdmOptions o;
        try { o = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env); }
        catch (InvalidOperationException) { return new PdfResult(null, "", "EDM_NOT_CONFIGURED", "EDM bağlantısı yapılandırılmamış.", 503); }
        try
        {
            await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(o);
            var inv = (await edm.GetIncomingInvoiceAsync(null, g.ToString().ToUpperInvariant(), Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.PDF)).FirstOrDefault();
            var pdf = ExtractPdf(inv?.CONTENT?.Value);
            if (pdf is null) return new PdfResult(null, "", "EDM_PDF_NOT_FOUND", "EDM'de bu gelen faturanın PDF'i bulunamadı.", 404);
            users.Audit(user, "incoming_pdf", "OK", inv?.ID, ip);
            return new PdfResult(pdf, $"{inv?.ID ?? uuid}.pdf");
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning(ex, "Gelen fatura PDF'i okunamadı");
            return new PdfResult(null, "", "EDM_ERROR", "EDM'ye ulaşılamadı ya da PDF okunamadı; biraz sonra tekrar deneyin.", 502);
        }
    }

    /// <summary>Toplu PDF isteğinde tek seferde en fazla bu kadar gelen fatura (tek EDM oturumu + PHP geçidi 120 sn zaman aşımı).</summary>
    public const int MaxIncomingPdfBatch = 10;

    public sealed record IncomingPdfBatchRequest(List<string>? Uuids);

    /// <summary>Toplu PDF yanıtında bir fatura: Pdf (base64) ya da Error. Tek faturanın hatası diğerlerini düşürmez.</summary>
    public sealed record IncomingPdfBatchItem(string Uuid, string? FileName, string? Pdf, string? Error);

    /// <summary>
    /// Gelen faturaların PDF'leri (en fazla <see cref="MaxIncomingPdfBatch"/>): tek EDM oturumu, her fatura için yalnızca okuma (GetInvoice IN, PDF;
    /// okundu bilgisi değişmez). Tarayıcı büyük seçimi parçalara bölüp sonuçları tek ZIP'te toplar.
    /// </summary>
    public async Task<object> IncomingPdfBatchAsync(IncomingPdfBatchRequest? req, string user, string? ip, CancellationToken ct)
    {
        var raw = req?.Uuids;
        if (raw is not { Count: > 0 })
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { "PDF için en az bir gelen fatura seçin." } };
        if (raw.Count > MaxIncomingPdfBatch)
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { $"Tek seferde en fazla {MaxIncomingPdfBatch} fatura istenebilir." } };
        var ids = new List<Guid>();
        foreach (var s in raw)
        {
            if (!Guid.TryParse(s, out var g))
                return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { "Geçersiz fatura kimliği." } };
            if (!ids.Contains(g)) ids.Add(g);
        }
        Wolvox.Invoice.Edm.EdmOptions o;
        try { o = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env); }
        catch (InvalidOperationException) { return new InvoiceResponse { ErrorCode = "EDM_NOT_CONFIGURED", Errors = { "EDM bağlantısı yapılandırılmamış." } }; }

        var items = new List<IncomingPdfBatchItem>();
        try
        {
            await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(o);
            foreach (var g in ids)
            {
                ct.ThrowIfCancellationRequested();
                var uuid = g.ToString().ToUpperInvariant();
                try
                {
                    var inv = (await edm.GetIncomingInvoiceAsync(null, uuid, Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.PDF)).FirstOrDefault();
                    var pdf = ExtractPdf(inv?.CONTENT?.Value);
                    items.Add(pdf is null
                        ? new IncomingPdfBatchItem(uuid, null, null, "EDM'de bu faturanın PDF'i bulunamadı.")
                        : new IncomingPdfBatchItem(uuid, $"{inv?.ID ?? uuid}.pdf", Convert.ToBase64String(pdf), null));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    log.LogWarning("Gelen fatura PDF'i okunamadı (toplu; {Error}: {Message})", ex.GetType().Name, ex.GetBaseException().Message.Split('\n')[0]);
                    items.Add(new IncomingPdfBatchItem(uuid, null, null, "PDF EDM'den okunamadı."));
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Gelen fatura PDF'leri okunamadı (toplu; {Error}: {Message}) zincir: {Chain}", ex.GetType().Name, ex.GetBaseException().Message.Split('\n')[0], ErrorText.Chain(ex));
            users.Audit(user, "incoming_pdf_batch", "EDM_ERROR", ip: ip);
            return new InvoiceResponse { ErrorCode = "EDM_ERROR", Errors = { "EDM'ye ulaşılamadı; biraz sonra tekrar deneyin." } };
        }
        users.Audit(user, "incoming_pdf_batch", "OK", ip: ip, detail: $"{items.Count(i => i.Pdf is not null)}/{items.Count} PDF");
        return new { Items = items };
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
        bool? InWolvox, int? WolvoxEInvoiceStatus,
        string Source = SourceKolayFatura,   // KOLAY_FATURA: Kolay Fatura'dan kesildi · WOLVOX: WOLVOX'tan kesilip EDM'ye gönderildi
        bool Cancelled = false,              // WOLVOX'ta iptal (FATURA.IPTAL)
        decimal? TotalUsd = null,            // USD belgede dolar toplamı (WOLVOX kayıtları)
        string? SourceLabel = null);         // UZAKTAN_DESTEK: "Uzaktan Destek · Kasım 2026" (rozet metni)

    public const string SourceKolayFatura = "KOLAY_FATURA";
    /// <summary>Uzaktan Destek panelinden gelip Mila'da onaylanmış fatura (kaynak, panel anahtarıyla açılan kayıttan).</summary>
    public const string SourceUzaktanDestek = "UZAKTAN_DESTEK";
    public const string SourceSatisKapisi = "SATIS_KAPISI";
    public const string SourceWolvox = "WOLVOX";

    /// <summary>WOLVOX'ta elle kesilmiş, EDM'ye HENÜZ gönderilmemiş fatura ("EDM'ye taslak gönder" düğmesi çıkar).</summary>
    public const string SourceWolvoxUnsent = "WOLVOX_UNSENT";
    public const string WolvoxPrefix = "WX-";

    /// <summary>WOLVOX'tan gönderilen faturanın liste kimliği "WX-&lt;FATURA.BLKODU&gt;" → BLKODU; değilse null.</summary>
    public static long? WolvoxListId(string id) =>
        id.StartsWith(WolvoxPrefix, StringComparison.Ordinal) && id.Length is > 3 and <= 15 && id[3..].All(char.IsAsciiDigit)
        && long.TryParse(id[3..], NumberStyles.None, CultureInfo.InvariantCulture, out var v) && v > 0 ? v : null;

    /// <summary>WOLVOX'tan EDM'ye gönderilmiş fatura → liste satırı (kesen = WOLVOX'ta kaydeden, zaman = gönderim anı).</summary>
    public static InvoiceListItem FromWolvox(WolvoxWriteContextReader.SentInvoice w)
    {
        var state = new WolvoxWriteContextReader.InvoiceState(w.InvoiceNo, 2, w.EInvoiceGuid, w.EInvoiceNo);
        return new InvoiceListItem(
            WolvoxPrefix + w.Id.ToString(CultureInfo.InvariantCulture), DateOnly.FromDateTime(w.Date),
            new DateTimeOffset(w.SentAt ?? w.Date), w.RecordedBy, w.CustomerCode, w.CustomerName, w.TotalTl,
            w.EInvoiceAccount == 2 ? "USD" : "TRY", InvoiceStatus.Created,
            w.EInvoiceNo ?? w.InvoiceNo, w.InvoiceNo, w.EInvoiceNo, WolvoxPdfKey(state) is not (null, null),
            true, 2, SourceWolvox, w.Cancelled, w.EInvoiceAccount == 2 ? w.TotalUsd : null);
    }

    /// <summary>WOLVOX'ta kesilmiş, gönderilmemiş fatura → liste satırı (kesen = WOLVOX'ta kaydeden, PDF yok: EDM'de belge henüz yok).</summary>
    public static InvoiceListItem FromWolvoxUnsent(WolvoxWriteContextReader.SentInvoice w) =>
        new(WolvoxPrefix + w.Id.ToString(CultureInfo.InvariantCulture), DateOnly.FromDateTime(w.Date),
            new DateTimeOffset(w.Date), w.RecordedBy, w.CustomerCode, w.CustomerName, w.TotalTl,
            w.EInvoiceAccount == 2 ? "USD" : "TRY", InvoiceStatus.Created,
            w.InvoiceNo, w.InvoiceNo, null, false,
            true, 1, SourceWolvoxUnsent, false, w.EInvoiceAccount == 2 ? w.TotalUsd : null);

    /// <summary>
    /// "EDM'ye taslak gönder": WOLVOX'ta kesilmiş gönderilmemiş faturayı şirketin EDM'sine taslak yükler (WOLVOX'a numara yazılır).
    /// Kimlik "WX-&lt;BLKODU&gt;". Sonuç JSON: ok, error_code, errors, uuid, edm_no, written_back, warnings.
    /// </summary>
    public async Task<object> SendWolvoxToEdmAsync(string externalId, string user, string? ip, CancellationToken ct)
    {
        if (WolvoxListId(externalId) is not { } id)
            return new { ok = false, error_code = "VALIDATION_ERROR", errors = new[] { "Geçersiz fatura kimliği." } };
        var r = await api.SendWolvoxInvoiceToEdmAsync(id, ct);
        users.Audit(user, "wolvox_edm_draft", r.Ok ? (r.WrittenBack ? "OK" : "NO_WRITEBACK") : (r.ErrorCode ?? "FAILED"), externalId, ip,
            r.Uuid is { } u ? $"uuid={u} no={r.EdmNo}" : null);
        return new
        {
            ok = r.Ok, error_code = r.ErrorCode, errors = r.Error is null ? Array.Empty<string>() : new[] { r.Error },
            uuid = r.Uuid, edm_no = r.EdmNo, written_back = r.WrittenBack, warnings = r.Warnings,
        };
    }

    /// <summary>
    /// "EDM'ye yeniden dene": Kolay Fatura'dan kesilip e-belge (EDM) adımı başarısız kalmış fatura (E_INVOICE_PENDING). Aynı UUID ile yüklenir;
    /// EDM'de bu UUID varsa yeniden yüklenmez. Yalnızca entegrasyonun kendi kayıtları (WEB-… / API-…).
    /// </summary>
    public async Task<InvoiceResponse> RetryEdmAsync(string externalId, string user, string? ip, CancellationToken ct)
    {
        var okId = externalId.StartsWith(WebPrefix, StringComparison.Ordinal) ? WebInvoiceMapper.IsValidClientId(externalId[WebPrefix.Length..])
            : externalId.StartsWith("API-", StringComparison.Ordinal) && externalId.Length <= 64;
        if (!okId) return new InvoiceResponse { ExternalId = externalId, ErrorCode = "VALIDATION_ERROR", Errors = { "Geçersiz fatura kimliği." } };
        InvoiceResponse r;
        try { r = await api.RetryEInvoiceAsync(externalId, ct); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("EDM yeniden deneme başarısız: {ExternalId} zincir: {Chain}", externalId, ErrorText.Chain(ex));
            r = new InvoiceResponse { ExternalId = externalId, ErrorCode = "EDM_ERROR", Errors = { "EDM'ye ulaşılamadı; biraz sonra yeniden deneyin." } };
        }
        PromoteEdmFailure(r);
        users.Audit(user, "edm_retry", r.ErrorCode ?? (r.Status?.ToString() ?? "?"), externalId, ip);
        return r;
    }

    /// <summary>
    /// EDM yanıt verip yüklemeyi reddettiyse (hata kodu yok, durum E_INVOICE_PENDING) ret gerekçesi HATA olarak döner. Arayüz hata listesi boşken
    /// "EDM'ye ulaşılamıyor olabilir" der; oysa EDM'ye ulaşıldı ve gerekçe (seri tanısı dahil) uyarılarda duruyor.
    /// </summary>
    public static void PromoteEdmFailure(InvoiceResponse r)
    {
        if (r.ErrorCode is null && r.Status == InvoiceStatus.EInvoicePending && r.Errors.Count == 0
            && r.Warnings.FirstOrDefault(w => w.StartsWith("e-belge EDM adımı başarısız", StringComparison.Ordinal)) is { } failure)
        {
            r.Warnings.Remove(failure);
            r.Errors.Add(failure);
        }
    }

    /// <summary>
    /// Çöp kutusu: WOLVOX'ta silinmiş (kayıt yok ya da SILINDI=1) ya da iptal edilmiş (IPTAL=1) faturanın Kolay Fatura kaydını listelerden kaldırır.
    /// Tarayıcının söylediğine güvenilmez: WOLVOX'taki durum burada salt okunur yeniden doğrulanır; faturası WOLVOX'ta duran kayıt kaldırılamaz.
    /// WOLVOX'a ve EDM'ye dokunulmaz; kayıt silinmez, gizlenir (idempotency + iz). EDM'de taslak varsa portaldan ayrıca silinmesi gerekir.
    /// </summary>
    public async Task<object> DeleteRecordAsync(string externalId, string user, string? ip, CancellationToken ct)
    {
        var okId = externalId.StartsWith(WebPrefix, StringComparison.Ordinal) ? WebInvoiceMapper.IsValidClientId(externalId[WebPrefix.Length..])
            : externalId.StartsWith("API-", StringComparison.Ordinal) && externalId.Length <= 64;
        if (!okId) return new { ok = false, error_code = "VALIDATION_ERROR", errors = new[] { "Geçersiz fatura kimliği." } };
        var rec = api.Get(externalId);
        if (rec?.WolvoxInvoiceId is not { } wolvoxId)
            return new { ok = false, error_code = "NOT_FOUND", errors = new[] { "Kayıt bulunamadı ya da WOLVOX'a yazılmamış." } };

        WolvoxWriteContextReader.InvoiceState? st;
        try { st = (await new WolvoxWriteContextReader(db).ReadInvoiceStatesAsync(new[] { wolvoxId }, ct)).GetValueOrDefault(wolvoxId); }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Fatura kaydı kaldırılamadı: WOLVOX durumu okunamadı ({Error})", ex.GetType().Name);
            return new { ok = false, error_code = "WOLVOX_UNAVAILABLE", errors = new[] { "WOLVOX'a ulaşılamadı; faturanın WOLVOX'ta silinip silinmediği doğrulanamadı." } };
        }
        if (st is { Deleted: false, Cancelled: false })
        {
            users.Audit(user, "invoice_hide", "STILL_IN_WOLVOX", externalId, ip);
            return new { ok = false, error_code = "STILL_IN_WOLVOX", errors = new[] { "Bu fatura WOLVOX'ta hâlâ duruyor. Önce WOLVOX'ta silin ya da iptal edin; sonra buradan kaldırın." } };
        }
        // EDM'ye taslak yüklenmişse taslak da silinmiş olmalı (EDM'de duran taslak sonradan gönderilebilir): UUID ile EDM'ye salt okunur sorulur
        string edmState = "EDM'ye yüklenmemişti";
        if (rec.EdmUuid is { } uuid)
        {
            string? status;
            try
            {
                var edm = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env);
                await using var client = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(edm);
                var found = await client.GetOutgoingInvoiceAsync(null, uuid, Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.XML, headerOnly: true);
                status = found.Length == 0 ? null : string.Join("; ", found.Select(f => f.HEADER?.STATUS ?? ""));
                if (found.Length > 0 && !found.All(f => EdmDraftGone(f.HEADER?.STATUS)))
                {
                    users.Audit(user, "invoice_hide", "EDM_DRAFT_EXISTS", externalId, ip, $"uuid={uuid} durum={status}");
                    return new
                    {
                        ok = false, error_code = "EDM_DRAFT_EXISTS",
                        errors = new[] { $"EDM'de bu faturanın taslağı duruyor (durum: {status}{(rec.EdmInvoiceNo is null ? "" : ", no " + rec.EdmInvoiceNo)}). Önce EDM portalından taslağı silin, sonra buradan kaldırın." },
                    };
                }
                edmState = found.Length == 0 ? "EDM'de kayıt yok" : "EDM taslağı silinmiş (" + status + ")";
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Fatura kaydı kaldırılamadı: EDM durumu okunamadı zincir: {Chain}", ErrorText.Chain(ex));
                return new { ok = false, error_code = "EDM_UNAVAILABLE", errors = new[] { "EDM'ye ulaşılamadı; taslağın EDM'de silinip silinmediği doğrulanamadı. Biraz sonra yeniden deneyin." } };
            }
        }

        if (!api.HideRecord(externalId, user))
            return new { ok = false, error_code = "ALREADY_REMOVED", errors = new[] { "Kayıt zaten kaldırılmış." } };
        users.Audit(user, "invoice_hide", "OK", externalId, ip,
            $"wolvox={rec.WolvoxInvoiceNo ?? "-"} edm={rec.EdmInvoiceNo ?? "-"} wolvox_durum={(st is null ? "yok" : st.Deleted ? "silinmiş" : "iptal")} edm_durum={edmState}");
        log.LogInformation("Fatura kaydı Kolay Fatura listesinden kaldırıldı: {User} {ExternalId}", user, externalId);
        return new { ok = true, error_code = (string?)null, errors = Array.Empty<string>(), edm_note = (string?)null };
    }

    /// <summary>
    /// EDM'deki faturanın taslağı silinmiş mi: portalda silinen taslak EDM'de "CANCELLED - SUCCEED" durumuyla kalır (2026-10-01, PBA…009).
    /// Durum bilinmiyorsa/başka bir durumsa (taslak duruyor, GİB'e gönderilmiş) silinmiş sayılmaz.
    /// </summary>
    public static bool EdmDraftGone(string? status) =>
        !string.IsNullOrWhiteSpace(status)
        && (status.Contains("CANCEL", StringComparison.OrdinalIgnoreCase) || status.Contains("DELETE", StringComparison.OrdinalIgnoreCase));

    /// <summary>Son kesilen faturalar (yan panel): en yeni <paramref name="limit"/> fatura.</summary>
    public async Task<object> RecentAsync(int limit, CancellationToken ct) =>
        (await RowsAsync(ListOwn(DateTimeOffset.MinValue, DateTimeOffset.MinValue, DateTimeOffset.MaxValue, limit).Take(limit).ToList(), ct)).Items;

    /// <summary>
    /// Arayüzde listelenen kayıtlar: Kolay Fatura (WEB-…), Uzaktan Destek paneli (API-UZD-…) ve satış kapısı (API-SAT-…), yeniden eskiye. Panel kaydı onaydan
    /// günler önce açılmış olabildiği (fatura tarihi = onay günü) için alt sınırı ayrıdır. En fazla limit + limit kayıt döner.
    /// </summary>
    private IReadOnlyList<(Wolvox.Invoice.Core.Idempotency.SubmissionRecord Record, string? RequestJson)> ListOwn(
        DateTimeOffset from, DateTimeOffset panelFrom, DateTimeOffset to, int limit) =>
        api.ListWritten(WebPrefix, from, to, limit)
            .Concat(api.ListWritten(Wolvox.Invoice.Core.Partner.UzdContract.Prefix, panelFrom, to, limit))
            .Concat(api.ListWritten(Wolvox.Invoice.Core.Partner.SaleContract.Prefix, panelFrom, to, limit))
            .OrderByDescending(r => r.Record.CreatedAt).ToList();

    /// <summary>
    /// Faturalar sayfası: fatura tarihi [from, to] aralığındaki faturalar, yeniden eskiye (varsayılan son 30 gün).
    /// Kaynak entegrasyonun deposu (yalnızca WOLVOX'a yazılmış WEB-… kayıtları); WOLVOX'taki güncel numara/durum salt okunur eklenir.
    /// </summary>
    public async Task<object> ListAsync(DateOnly? from, DateOnly? to, CancellationToken ct, bool includeWolvox = false)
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
        var records = ListOwn(createdFrom, createdFrom.AddDays(-MaxListDays), createdTo, MaxListItems + 1);
        var (items, warnings) = await RowsAsync(records.Take(MaxListItems).ToList(), ct);
        items = items.Where(i => i.InvoiceDate >= f && i.InvoiceDate <= t).ToList();
        if (records.Count > MaxListItems) warnings.Add($"İlk {MaxListItems} kayıt gösteriliyor; aralığı daraltın.");

        // WOLVOX'tan EDM'ye gönderilenler (kullanıcı isteği 2026-10-07): salt okunur, Kolay Fatura kayıtlarıyla çakışanlar hariç
        var wolvoxCount = 0;
        if (includeWolvox)
        {
            // Entegrasyonun yazdığı tüm faturalar (WEB-… ve API-…): EDM'ye entegrasyon yükleyince WOLVOX'ta da EFATURA_DURUM 2 olur
            // Alt sınır geniş: panel kaydı faturasından günler önce açılmış olabilir (aksi halde aynı fatura iki kez listelenir)
            var ours = api.ListWritten("", createdFrom.AddDays(-MaxListDays), createdTo, 50_000, includeHidden: true)
                .Select(r => r.Record.WolvoxInvoiceId).OfType<long>().ToHashSet();
            try
            {
                var sent = await new WolvoxWriteContextReader(db).ReadSentEInvoicesAsync(f, t, MaxListItems + 1, ct);
                if (sent.Count > MaxListItems) warnings.Add($"WOLVOX'tan gönderilenlerin ilk {MaxListItems} kaydı gösteriliyor; aralığı daraltın.");
                var extra = sent.Take(MaxListItems).Where(w => !ours.Contains(w.Id)).Select(FromWolvox).ToList();
                wolvoxCount = extra.Count;
                items.AddRange(extra);

                // WOLVOX'ta kesilmiş ama gönderilmemiş faturalar: "EDM'ye taslak gönder" ile EDM'ye taslak yüklenebilir
                var unsent = await new WolvoxWriteContextReader(db).ReadUnsentEInvoicesAsync(f, t, MaxListItems + 1, ct);
                if (unsent.Count > MaxListItems) warnings.Add($"WOLVOX'ta gönderilmemiş faturaların ilk {MaxListItems} kaydı gösteriliyor; aralığı daraltın.");
                var pending = unsent.Take(MaxListItems).Where(w => !ours.Contains(w.Id)).Select(FromWolvoxUnsent).ToList();
                wolvoxCount += pending.Count;
                items.AddRange(pending);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Fatura listesi: WOLVOX'tan gönderilenler okunamadı ({Error})", ex.GetType().Name);
                warnings.Add("WOLVOX'a ulaşılamadı; WOLVOX'tan gönderilen faturalar eklenemedi.");
            }
        }
        items = items.OrderByDescending(i => i.InvoiceDate).ThenByDescending(i => i.CutAt).ToList();
        return new
        {
            From = f, To = t, Count = items.Count, WolvoxCount = wolvoxCount, IncludeWolvox = includeWolvox,
            // WOLVOX'ta silinen ya da iptal edilenler toplama girmez
            TotalTl = items.Where(i => i.InWolvox != false && !i.Cancelled).Sum(i => i.Total ?? 0m),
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
            var sale = Wolvox.Invoice.Core.Partner.SaleContract.IsReserved(rec.ExternalId) ? api.SaleRecord(rec.ExternalId) : null;
            var panel = Wolvox.Invoice.Core.Partner.UzdContract.IsReserved(rec.ExternalId) ? api.PartnerRecord(rec.ExternalId) : sale?.Core;
            if (panel is not null) cutAt = author?.At ?? rec.UpdatedAt;
            items.Add(new InvoiceListItem(
                rec.ExternalId,
                req?.Invoice?.InvoiceDate ?? panel?.InvoiceDate ?? DateOnly.FromDateTime(cutAt.LocalDateTime),   // boş = kesim günü
                cutAt, author?.Username, panel?.CustomerCode ?? code, panel?.CustomerName ?? customer?.Name,
                panel?.GrossKurus is { } kurus ? Wolvox.Invoice.Core.Partner.UzdContract.Tl(kurus) : req?.Totals?.GrandTotal,
                req?.Invoice?.DocumentCurrency == "USD" ? "USD" : "TRY",
                rec.Status,
                rec.EdmInvoiceNo ?? st?.InvoiceNo ?? rec.WolvoxInvoiceNo,   // WOLVOX'tan gönderilince FATURA_NO = EDM no
                rec.WolvoxInvoiceNo, rec.EdmInvoiceNo, PdfKey(rec, st) is not (null, null),   // WOLVOX'tan gönderilmişse de PDF var
                states is null ? null : st is not null && !st.Deleted,                        // kayıt yok ya da SILINDI=1 → WOLVOX'ta silinmiş
                st?.EInvoiceStatus, sale is not null ? SourceSatisKapisi : panel is null ? SourceKolayFatura : SourceUzaktanDestek, st?.Cancelled == true,
                SourceLabel: sale is not null ? $"{Wolvox.Invoice.Core.Partner.SaleContract.Label} · {sale.Source}"
                    : panel is null ? null
                    : $"{Wolvox.Invoice.Core.Partner.UzdContract.Label} · {Wolvox.Invoice.Core.Partner.UzdContract.PeriodName(panel.Period)}"));
        }
        return (items, warnings);
    }
}
