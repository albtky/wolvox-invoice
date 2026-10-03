using System.Globalization;
using Wolvox.Invoice.Adapters.Wolvox;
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

    /// <summary>Kur (1 $ = ? ₺, en fazla 4 ondalık). Dolar fiyat ya da USD belgede zorunlu.</summary>
    public decimal? ExchangeRate { get; set; }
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
            // Kur yalnızca dolar takipli caride WOLVOX'a yazılır (alış = satış = kur); TL caride $ fiyat burada TL'ye çevrilir
            ExchangeRate = customer.CurrencySymbol == "$" && UsesUsd(d) ? d.ExchangeRate : null,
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
    IntegrationOptions options, WolvoxReadOnlyDb db, ILogger<WebInvoiceService> log)
{
    /// <summary>
    /// Önerilen dolar kuru: şu anki son DOVIZ_HAREKET kaydı (satış), tarihiyle. WOLVOX'ta bu tablo bazen eski kur kaydıyla
    /// güncelleniyor (2 Eylül'de 48,19'dan sonra 45,27 kaydı) → arayüz tarihi gösterir, kullanıcı kuru düzeltebilir.
    /// </summary>
    public async Task<object?> RateAsync(CancellationToken ct) =>
        await new Wolvox.Invoice.Adapters.Wolvox.Write.WolvoxWriteContextReader(db).ReadRateAsync("$", DateTime.Now, ct) is { } r
            ? new { r.Symbol, r.Buy, r.Sell, r.Date }
            : null;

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
        var (request, error, _) = await BuildAsync(d, externalId, ct);
        if (error is not null) return error;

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

        var approved = await api.ApproveAsync(externalId, ct);
        var rec = api.Get(externalId);
        users.Audit(user, "invoice", approved.ErrorCode ?? (approved.DryRun ? "DRY_RUN" : approved.Status?.ToString() ?? "?"), externalId, ip,
            $"wolvox={rec?.WolvoxInvoiceNo ?? "-"} edm={rec?.EdmInvoiceNo ?? "-"}");
        log.LogInformation("Web faturası: {User} {ExternalId} {Status} {Error}", user, externalId, approved.Status, approved.ErrorCode);
        return approved;
    }

    public object Recent(int limit) =>
        users.Recent("invoice", limit).Select(a =>
        {
            var rec = a.ExternalId is null ? null : api.Get(a.ExternalId);
            return new
            {
                a.At, a.Username, a.ExternalId, Result = a.Result,
                Status = rec?.Status, WolvoxNo = rec?.WolvoxInvoiceNo, EdmNo = rec?.EdmInvoiceNo,
            };
        }).ToList();
}
