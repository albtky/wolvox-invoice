using System.Collections.Concurrent;
using System.Globalization;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Text;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Api.Web;

/// <summary>Gelen e-faturayı alış faturası olarak işleme ekranının isteği (kullanıcının seçimleri; ilk açılışta boş).</summary>
public sealed class IncomingPurchaseDraft
{
    public string? Uuid { get; set; }

    /// <summary>Aynı VKN'de birden çok cari varsa kullanıcının seçtiği tedarikçi carisi.</summary>
    public string? CustomerCode { get; set; }

    /// <summary>TL e-faturada dolar takipli tedarikçi: TCMB satış yerine kullanıcının girdiği kur (1 $ = ? ₺).</summary>
    public decimal? ExchangeRate { get; set; }

    public List<IncomingPurchaseChoice> Lines { get; set; } = new();

    /// <summary>Önizleme hatasızsa kullanıcının seçtiği satır eşlemeleri hatırlansın (tedarikçi VKN + ürün anahtarı → stok).</summary>
    public bool Remember { get; set; }

    /// <summary>İşle: aynı tedarikçi + gün + tutarda alış faturası uyarısını kullanıcı gördü ve onayladı.</summary>
    public bool AcceptDuplicate { get; set; }

    /// <summary>İşle: kullanıcının önizlemede gördüğü TL genel toplam (yazımda yeniden hesaplananla kuruşu kuruşuna eşleşmeli).</summary>
    public decimal? ExpectedTotal { get; set; }
}

public sealed class IncomingPurchaseChoice
{
    /// <summary>e-faturadaki satır sırası (1'den).</summary>
    public int No { get; set; }
    public string? StockCode { get; set; }
}

/// <summary>
/// Gelen e-fatura → alış faturası isteği (saf; test edilir). Kararlar (kullanıcı, 2026-10-08/09, docs/wolvox-invoice-write-model.md §16):
/// fatura no = tedarikçinin e-fatura numarası; dövizli e-faturada kur = e-faturadaki kur (alış = satış = kur), TL e-faturada dolar
/// takipli tedarikçide TCMB satış (ya da kullanıcının kuru); satır KDV'si e-faturadan; birim stok kartından.
/// </summary>
public static class IncomingPurchaseMapper
{
    public const string ExternalPrefix = "GELEN-";

    /// <summary>Alış faturasının entegrasyon kimliği: ETTN'den (aynı e-fatura ikinci kez işlenemez).</summary>
    public static string ExternalId(Guid uuid) => ExternalPrefix + uuid.ToString("N");

    /// <summary>Satırın hatırlama anahtarı: satıcı ürün kodu, yoksa ürün adı (arama normalleştirmesi: büyük harf, Türkçe harfsiz, tek boşluk). İkisi de yoksa null.</summary>
    public static string? ItemKey(IncomingLine l) =>
        !string.IsNullOrWhiteSpace(l.SellerCode) ? "KOD:" + l.SellerCode.Trim()
        : TurkishSearch.Normalize(l.Name) is { Length: > 0 } n ? "AD:" + n
        : null;

    private static readonly System.Text.RegularExpressions.Regex SerialRx = new(
        @"(?<![\p{L}\d])(?:S/N|SN|S\.N\.?|Seri\s*No)\s*(?<sep>[:：]?)\s*(?<v>[\p{L}\d][\p{L}\d\-_/.]*(?:\s*[,;]\s*[\p{L}\d][\p{L}\d\-_/.]*)*)",
        System.Text.RegularExpressions.RegexOptions.IgnoreCase | System.Text.RegularExpressions.RegexOptions.CultureInvariant);

    /// <summary>
    /// Ürün adındaki "SN: CF6T016300730" gibi seri numaralarını çıkarır ("SN:", "S/N", "Seri No"; iki nokta yoksa değer en az bir rakam içermeli).
    /// Kaynak adlar e-faturadaki satır adlarıdır; her seri numarası "SN: …" satırı olarak, yinelenenler atlanarak, alt alta döner. Yoksa null.
    /// </summary>
    public static string? SerialNumberNote(IEnumerable<string?> names)
    {
        var found = new List<string>();
        foreach (var name in names)
        {
            if (string.IsNullOrWhiteSpace(name)) continue;
            foreach (System.Text.RegularExpressions.Match m in SerialRx.Matches(name))
            {
                foreach (var part in m.Groups["v"].Value.Split(',', ';').Select(p => p.Trim().TrimEnd('.', '-', '/')))
                {
                    if (part.Length == 0 || found.Contains(part, StringComparer.OrdinalIgnoreCase)) continue;
                    if (m.Groups["sep"].Value.Length == 0 && !part.Any(char.IsDigit)) continue;   // "SN kasa" gibi sözcük
                    found.Add(part);
                }
            }
        }
        return found.Count == 0 ? null : string.Join("\n", found.Select(s => "SN: " + s));
    }

    /// <summary>Satır ↔ seçilen stok kartı.</summary>
    public sealed record LineChoice(IncomingLine Line, WolvoxDirectory.StockEntry Stock);

    /// <summary>
    /// Alış faturası isteği. Hatalar: doğrulanmamış döviz durumu, kur yok, WOLVOX hassasiyetini aşan miktar/fiyat.
    /// <paramref name="rate"/>: USD e-faturada e-faturanın kuru, TL e-faturada dolar takipli tedarikçide TCMB/elle kur.
    /// </summary>
    public static (InvoiceRequest? Request, List<string> Errors, List<string> Warnings) ToRequest(
        IncomingInvoice inv, WolvoxDirectory.CustomerEntry supplier, IReadOnlyList<LineChoice> lines, decimal? rate, string externalId)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var usd = inv.Currency == "USD";
        var dollarSupplier = supplier.CurrencySymbol == "$";
        if (supplier.CurrencySymbol is { } sym && sym != "$")
            errors.Add($"Tedarikçi carisi {sym} takipli; yalnızca TL ve $ takipli cariye alış doğrulandı.");
        if ((usd || dollarSupplier) && rate is not > 0)
            errors.Add(usd ? "e-faturada kur yok." : "Tedarikçi dolar takipli: kur gerekli (TCMB okunamadı; kuru elle girin).");
        if (rate is { } r0 && decimal.Round(r0, 4) != r0)
            errors.Add($"Kur {r0.ToString(CultureInfo.InvariantCulture)} 4 haneden fazla ondalıklı (WOLVOX'a 4 hane yazılır; doğrulanmadı).");
        if (usd && !dollarSupplier && supplier.CurrencySymbol is null)
            warnings.Add("Tedarikçi carisi dolar takipli değil: dolar fiyatlar e-faturanın kuruyla TL'ye çevrilir, dolar karşılığı tutulmaz.");

        var items = new List<InvoiceItem>();
        foreach (var (l, s) in lines)
        {
            var qty = decimal.Round(l.Quantity, 3);
            if (qty != l.Quantity) errors.Add($"{l.No}. satır: miktar en fazla 3 ondalık olabilir ({l.Quantity.ToString(CultureInfo.InvariantCulture)}).");
            if (l.Quantity <= 0) errors.Add($"{l.No}. satır: miktar 0'dan büyük olmalı.");
            decimal? fx = null;
            decimal tl;
            // e-faturada KDV dahilden geri hesaplanan fiyat devirli kesir olabilir (HFT…296: 3.500 ₺ / 1,20 = 2.916,6666666666…):
            // fiyat WOLVOX hassasiyetine yuvarlanır (TL 8, $ 6 hane); tutarlar aşağıda e-faturanın toplamıyla kuruş düzeyinde karşılaştırılır
            if (usd)
            {
                var price = decimal.Round(l.Price, 6, MidpointRounding.AwayFromZero);
                tl = decimal.Round(price * (rate ?? 0m), 8, MidpointRounding.AwayFromZero);
                if (dollarSupplier) fx = price;   // fiyat dövizden girilmiş (KPBDVZ 0, 15660)
            }
            else
                tl = decimal.Round(l.Price, 8, MidpointRounding.AwayFromZero);
            items.Add(new InvoiceItem
            {
                StockCode = s.Code,
                Quantity = qty,
                Unit = string.IsNullOrWhiteSpace(s.Unit) ? "ADET" : s.Unit.Trim(),
                UnitPrice = tl,
                UnitPriceFx = fx,
                VatRate = l.VatPercent,
                DiscountRate = l.DiscountRate,
            });
        }
        if (errors.Count > 0) return (null, errors, warnings);
        // Satır adında "SN: …" varsa seri numaraları fatura notuna (FATURA.ACIKLAMA_2) satır satır yazılır
        // Kaynaklar: UBL seri alanı (ItemInstance/SerialID), satır notu ("SeriNo: …"), satır adı ve açıklaması
        var serialNote = SerialNumberNote(lines.SelectMany(x => new[]
            { x.Line.Serial is { } sn ? "SN: " + sn : null, x.Line.Name, x.Line.Description, x.Line.Note }));
        var (whNum, whDen) = WithholdingFraction(inv.WithholdingPercent);
        return (new InvoiceRequest
        {
            ExternalId = externalId,
            Customer = new CustomerInfo { Code = supplier.Code },
            Invoice = new InvoiceHeader
            {
                Type = "PURCHASE",
                Currency = "TRY",
                SupplierInvoiceNo = inv.InvoiceNo,
                InvoiceDate = inv.IssueDate,
                ExchangeRate = dollarSupplier ? rate : null,
                DiscountRate = inv.InvoiceDiscountRate,
                WithholdingNumerator = whNum,
                WithholdingDenominator = whDen,
                Description = serialNote,
            },
            Items = items,
        }, errors, warnings);
    }

    private static (int Num, int Den) WithholdingFraction(decimal percent)
    {
        if (percent <= 0) return (0, 0);
        var p = decimal.Round(percent, 2);
        var by10 = p / 10m;
        if (by10 == decimal.Truncate(by10) && by10 is >= 1 and <= 10) return ((int)by10, 10);
        return ((int)decimal.Round(p, 0), 100);
    }

    /// <summary>
    /// WOLVOX'taki alış faturalarına göre mükerrer kontrolü. Engel: aynı ETTN ya da aynı tedarikçide aynı fatura no.
    /// Onay gerektiren uyarı: aynı cari + aynı gün + aynı tutar (e-fatura WOLVOX'a elle girilmiş olabilir, 16013). Diğerleri bilgi.
    /// </summary>
    public static (List<string> Blocks, List<string> Confirm, List<string> Info) Duplicates(
        IncomingInvoice inv, Guid uuid, long supplierId, decimal? payableTl, IReadOnlyList<WolvoxWriteContextReader.PurchaseInvoice> found)
    {
        var blocks = new List<string>();
        var confirm = new List<string>();
        var info = new List<string>();
        var tr = CultureInfo.GetCultureInfo("tr-TR");
        foreach (var f in found)
        {
            var tag = $"WOLVOX alış faturası {f.InvoiceNo ?? "?"} ({f.Date.ToString("dd.MM.yyyy", tr)}, {f.TotalTl.ToString("N2", tr)} TL{(f.Cancelled ? ", iptal" : "")})";
            var sameGuid = Guid.TryParse(f.EInvoiceGuid?.Trim('{', '}'), out var g) && g == uuid;
            var sameNo = string.Equals(f.InvoiceNo?.Trim(), inv.InvoiceNo?.Trim(), StringComparison.OrdinalIgnoreCase);
            if (sameGuid) blocks.Add($"Bu e-fatura WOLVOX'a zaten aktarılmış (aynı ETTN): {tag}.");
            else if (sameNo && f.CustomerId == supplierId) blocks.Add($"Bu tedarikçinin aynı numaralı faturası WOLVOX'ta var: {tag}.");
            else if (sameNo) info.Add($"Aynı numara başka bir carinin alış faturasında var: {tag}.");
            else if (f.CustomerId == supplierId && inv.IssueDate is { } d && DateOnly.FromDateTime(f.Date) == d)
            {
                var sameAmount = payableTl is { } p && Math.Abs(f.TotalTl - p) < 0.01m
                                 || inv.Currency != "TRY" && f.TotalFx is { } fx && Math.Abs(fx - inv.Payable) < 0.01m;
                if (sameAmount) confirm.Add($"Aynı tedarikçinin aynı gün ve aynı tutarda alış faturası var (elle girilmiş olabilir): {tag}.");
                else info.Add($"Aynı tedarikçinin aynı gün başka bir alış faturası var: {tag}.");
            }
        }
        return (blocks, confirm, info);
    }

    /// <summary>e-fatura toplamı ile WOLVOX'un hesapladığı toplamın farkı (e-fatura para biriminde). 1 kuruştan büyükse uyarı, 1 birimden büyükse hata.</summary>
    public const decimal TotalsErrorThreshold = 1m;
}

/// <summary>
/// Gelen e-fatura → alış faturası (kullanıcı isteği 2026-10-08; yazım kararı 2026-10-09). Önizleme yalnızca okur:
/// EDM'den UBL (okundu bilgisi değişmez) → <see cref="IncomingInvoiceParser"/> → tedarikçi VKN/TCKN ile cari → satır eşleme
/// (hatırlanan eşleme, alıcı kodu = stok kodu, satıcı kodu = barkod; ad önerileri asla otomatik seçilmez) → mükerrer kontrolü →
/// PURCHASE isteği → DRY_RUN plan (<see cref="InvoiceApiService.PreviewAsync"/>; geçici depo). "İşle" aynı değerlendirmeyi
/// tekrarlar ve API'nin kaydet → onayla akışıyla yazar (WriteGuard + WOLVOX_ALLOW_PURCHASE_WRITE; e-belge adımı yok).
/// </summary>
public sealed class IncomingPurchaseService(
    InvoiceApiService api, WolvoxDirectory directory, WolvoxReadOnlyDb db, SubmissionStore store, WebUserStore users,
    IntegrationOptions options, IReadOnlyDictionary<string, string> env, TcmbRates tcmb, ILogger<IncomingPurchaseService> log)
{
    /// <summary>
    /// "İşle" açık mı: .env WOLVOX_ALLOW_PURCHASE_WRITE=true. DRY_RUN ya da ALLOW_DIRECT_DB_WRITE=false iken İşle kayıt + onay
    /// akışını çalıştırır ama onay yazımdan önce döner (prova); production'da ayrıca WriteGuard koşulları.
    /// </summary>
    public bool ProcessEnabled => options.AllowPurchaseWrite;

    private bool WritesForReal => options.AllowPurchaseWrite && options.AllowDirectDbWrite && !options.DryRun;

    // Aynı faturada eşleme değiştikçe EDM'ye yeniden gidilmesin: ayrıştırılmış UBL kısa süre bellekte (en fazla 50 fatura)
    private static readonly ConcurrentDictionary<Guid, (DateTime At, IncomingInvoice Invoice)> Cache = new();
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>Bir gelen e-faturanın o anki değerlendirmesi (önizleme ve kesim ortak).</summary>
    private sealed class Evaluation
    {
        public Guid Uuid;
        public IncomingInvoice Invoice = null!;
        public string ExternalId = "";
        public SubmissionRecord? Existing;
        public List<string> Errors = new(), Warnings = new(), Blocks = new(), Confirm = new(), Info = new();
        public IReadOnlyList<WolvoxDirectory.CustomerEntry> SupplierCandidates = [];
        public WolvoxDirectory.CustomerEntry? Supplier;
        public decimal? Rate;
        public string? RateSource;
        public DateOnly? RateDate;
        public List<object> Lines = new();
        public int Mapped;
        public List<(string Key, string StockCode)> UserPicked = new();
        public InvoiceRequest? Request;
        public object? Totals;
        public object? Preview;
        public decimal? GrandTotalTl;
        public bool Ready => Request is not null && Preview is not null && Errors.Count == 0;
    }

    public async Task<object> PreviewAsync(IncomingPurchaseDraft d, string user, string? ip, CancellationToken ct)
    {
        if (!Guid.TryParse(d.Uuid, out var uuid))
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { "Geçersiz fatura kimliği." } };
        var (inv, edmError) = await LoadAsync(uuid, ct);
        if (inv is null)
        {
            users.Audit(user, "incoming_purchase", "EDM_ERROR", ip: ip);
            return edmError!;
        }
        var e = await EvaluateAsync(d, uuid, inv, ct);

        // Hatırlama: yalnızca hatasız önizlemede ve kullanıcının değiştirdiği/ilk kez seçtiği satırlar
        var saved = d.Remember && e.Ready ? Remember(e, user) : 0;
        users.Audit(user, "incoming_purchase", e.Errors.Count == 0 ? "PREVIEW" : "PREVIEW_ERROR", inv.InvoiceNo, ip,
            $"satır={inv.Lines.Count} eşlenen={e.Mapped} hatırlanan_kayıt={saved}");
        return Dto(e, saved);
    }

    /// <summary>
    /// "İşle": değerlendirme yeniden yapılır (ana veri ve WOLVOX değişmiş olabilir); hatasızsa, onay gerektiren mükerrer uyarısı
    /// kullanıcıca onaylandıysa ve toplam önizlemedekiyle aynıysa → kaydet (GELEN-&lt;ETTN&gt;) → onayla (WOLVOX'a yazım).
    /// Aynı e-fatura ikinci kez yazılmaz (depo esas kaynak).
    /// </summary>
    public async Task<object> ProcessAsync(IncomingPurchaseDraft d, string user, string? ip, CancellationToken ct)
    {
        if (!Guid.TryParse(d.Uuid, out var uuid))
            return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { "Geçersiz fatura kimliği." } };
        if (!ProcessEnabled)
            return new InvoiceResponse
            {
                ErrorCode = ErrorCodes.PurchaseWriteDisabled,
                Errors = { "Alış faturası yazımı sunucuda kapalı (.env WOLVOX_ALLOW_PURCHASE_WRITE)." },
            };
        var (inv, edmError) = await LoadAsync(uuid, ct);
        if (inv is null)
        {
            users.Audit(user, "incoming_purchase_write", "EDM_ERROR", ip: ip);
            return edmError!;
        }
        var e = await EvaluateAsync(d, uuid, inv, ct);
        if (e.Existing?.WolvoxInvoiceId is not null)
            return new InvoiceResponse
            {
                ExternalId = e.ExternalId, Status = e.Existing.Status, Replayed = true,
                Wolvox = new { InvoiceId = e.Existing.WolvoxInvoiceId, InvoiceNo = e.Existing.WolvoxInvoiceNo },
                Warnings = { "Bu e-fatura zaten alış faturası olarak işlendi." },
            };
        if (!e.Ready)
            return new InvoiceResponse
            {
                ExternalId = e.ExternalId, ErrorCode = "VALIDATION_ERROR",
                Errors = e.Errors.Count > 0 ? e.Errors.Distinct().ToList() : new List<string> { "Tedarikçi ve tüm satırlar eşlenmeden işlenemez." },
            };
        if (e.Confirm.Count > 0 && !d.AcceptDuplicate)
            return new InvoiceResponse { ExternalId = e.ExternalId, ErrorCode = "DUPLICATE_CONFIRM", Errors = e.Confirm.ToList() };
        if (d.ExpectedTotal is not { } expected || expected != e.GrandTotalTl)
            return new InvoiceResponse
            {
                ExternalId = e.ExternalId, ErrorCode = "PREVIEW_CHANGED",
                Errors = { $"Önizlemeden sonra tutar değişti ({e.GrandTotalTl?.ToString("N2", Tr)} TL); önizlemeyi yenileyip tekrar deneyin." },
            };

        var request = e.Request!;
        request.Totals = new SourceTotals { GrandTotal = expected };   // kaynak toplamı = kullanıcının onayladığı (kuruş kontrolü)
        var sub = e.Existing is null ? await api.SubmitAsync(request, ct) : await api.ReviseAsync(request, ct);
        if (sub.ErrorCode is not null)
        {
            users.Audit(user, "incoming_purchase_write", sub.ErrorCode, e.ExternalId, ip, inv.InvoiceNo);
            return InvoiceResponse.From(sub);
        }
        var approved = await api.ApproveAsync(e.ExternalId, ct, uploadEInvoice: false);
        var rec = api.Get(e.ExternalId);
        var saved = rec?.WolvoxInvoiceId is not null ? Remember(e, user) : 0;
        users.Audit(user, "incoming_purchase_write", approved.ErrorCode ?? (approved.DryRun ? "DRY_RUN" : approved.Status?.ToString() ?? "?"),
            e.ExternalId, ip, $"efatura={inv.InvoiceNo} wolvox={rec?.WolvoxInvoiceId?.ToString(CultureInfo.InvariantCulture) ?? "-"} hatırlanan_kayıt={saved}");
        log.LogInformation("Alış faturası: {User} {ExternalId} {Status} {Error}", user, e.ExternalId, approved.Status, approved.ErrorCode);
        return approved;
    }

    private int Remember(Evaluation e, string user)
    {
        if (e.Invoice.SupplierTaxId is not { } tax) return 0;
        foreach (var (key, code) in e.UserPicked) store.SaveItemMapping(tax, key, code, user);
        return e.UserPicked.Count;
    }

    private async Task<Evaluation> EvaluateAsync(IncomingPurchaseDraft d, Guid uuid, IncomingInvoice inv, CancellationToken ct)
    {
        var e = new Evaluation { Uuid = uuid, Invoice = inv, ExternalId = IncomingPurchaseMapper.ExternalId(uuid) };
        e.Errors.AddRange(inv.Unsupported);

        // Daha önce Kolay Fatura'dan işlendi mi (depo esas kaynak)
        e.Existing = api.Get(e.ExternalId);
        if (e.Existing?.WolvoxInvoiceId is not null)
            e.Errors.Add($"Bu e-fatura Kolay Fatura'dan alış faturası olarak işlendi (WOLVOX {e.Existing.WolvoxInvoiceNo}).");

        // Tedarikçi: VKN/TCKN ile (isimle eşleştirme yok)
        if (inv.SupplierTaxId is null) e.Errors.Add("e-faturada satıcı VKN/TCKN yok.");
        else
        {
            e.SupplierCandidates = await directory.CustomersByTaxIdAsync(inv.SupplierTaxId, ct);
            // Cari yoksa "Cari ekle" formu e-faturadan dolacak: UBL'de boş kalan alanlar EDM'nin HTML (PDF) görünümünden tamamlanır
            if (e.SupplierCandidates.Count == 0) { inv = await SupplementSupplierAsync(uuid, inv, ct); e.Invoice = inv; }
            e.Supplier = !string.IsNullOrWhiteSpace(d.CustomerCode) ? e.SupplierCandidates.FirstOrDefault(c => c.Code == d.CustomerCode.Trim())
                : e.SupplierCandidates.Count == 1 ? e.SupplierCandidates[0] : null;
            if (e.SupplierCandidates.Count == 0)
                e.Errors.Add($"Tedarikçi WOLVOX'ta yok ({inv.SupplierScheme} {inv.SupplierTaxId}); önce \"Cari ekle\" ile açın.");
            else if (e.Supplier is null && !string.IsNullOrWhiteSpace(d.CustomerCode))
                e.Errors.Add($"Seçilen cari ({d.CustomerCode.Trim()}) bu {inv.SupplierScheme}'ye ait değil.");
            else if (e.Supplier is null)
                e.Errors.Add($"Bu {inv.SupplierScheme}'de {e.SupplierCandidates.Count} cari var; tedarikçi carisini seçin.");
        }

        // Kur: USD e-faturada e-faturanın kuru; TL e-faturada dolar takipli tedarikçide kullanıcının kuru, yoksa TCMB satış
        if (inv.Currency == "USD") { e.Rate = inv.ExchangeRate; e.RateSource = "EFATURA"; }
        else if (e.Supplier?.CurrencySymbol == "$")
        {
            if (d.ExchangeRate is > 0) { e.Rate = d.ExchangeRate; e.RateSource = "ELLE"; }
            // fatura tarihinin TCMB döviz satış kuru (geçmiş günde arşiv bülteni)
            else if (await (inv.IssueDate is { } day ? tcmb.UsdOnAsync(day, ct) : tcmb.UsdAsync(ct)) is { } t)
            { e.Rate = t.ForexSelling; e.RateSource = "TCMB"; e.RateDate = t.Date; }
        }

        // Satırlar: kullanıcı seçimi → hatırlanan → alıcı kodu = stok kodu → satıcı kodu = barkod; yoksa aday listesi
        var remembered = inv.SupplierTaxId is null ? new Dictionary<string, string>() : store.GetItemMappings(inv.SupplierTaxId);
        var choices = new List<IncomingPurchaseMapper.LineChoice>();
        foreach (var l in inv.Lines)
        {
            var key = IncomingPurchaseMapper.ItemKey(l);
            var pick = d.Lines.FirstOrDefault(c => c.No == l.No)?.StockCode?.Trim();
            WolvoxDirectory.StockEntry? stock = null;
            string? source = null;
            var flags = new List<string>();
            var rememberedCode = key is null ? null : remembered.GetValueOrDefault(key);
            if (!string.IsNullOrEmpty(pick))
            {
                stock = await directory.StockByCodeAsync(pick, ct);
                if (stock is null) flags.Add($"Seçilen stok bulunamadı: {pick}");
                else
                {
                    source = pick == rememberedCode ? "HATIRLANAN" : "KULLANICI";
                    if (key is not null && pick != rememberedCode) e.UserPicked.Add((key, stock.Code));
                }
            }
            else
            {
                if (rememberedCode is not null)
                {
                    stock = await directory.StockByCodeAsync(rememberedCode, ct);
                    if (stock is null) flags.Add($"Hatırlanan stok ({rememberedCode}) WOLVOX'ta artık yok; yeniden seçin.");
                    else source = "HATIRLANAN";
                }
                if (stock is null && l.BuyerCode is { } bc && await directory.StockByCodeAsync(bc, ct) is { } byCode)
                { stock = byCode; source = "ALICI_KODU"; }
                if (stock is null && l.SellerCode is { Length: >= 8 } sc && await directory.StocksByBarcodeAsync(sc, ct) is { Count: 1 } byBarcode)
                { stock = byBarcode[0]; source = "BARKOD"; }
            }
            var candidates = new List<object>();
            if (stock is null)
            {
                // Önce ürün adıyla (Item/Name yalnızca kod olabilir), sonra satıcı koduyla; aynı stok bir kez
                var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
                var queries = new[] { l.DisplayName, l.SellerCode }.Where(x => !string.IsNullOrWhiteSpace(x)).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
                for (var qi = 0; qi < queries.Count; qi++)
                    foreach (var h in await directory.SearchStocksAsync(queries[qi]!, 5, ct))
                    {
                        if (qi > 0 && h.Suggested) continue;   // ikinci aramada (kod) benzerlik önerisi alakasız çıkar
                        if (candidates.Count < 6 && seen.Add(h.Entry.Code)) candidates.Add(WebInvoiceService.StockDto(h.Entry, h.Suggested));
                    }
                flags.Add("Stok seçilmedi");
            }
            else
            {
                if (stock.VatRate is { } sv && sv != l.VatPercent)
                    flags.Add($"KDV e-faturada %{l.VatPercent.ToString("0.##", Tr)}, stok kartında %{sv.ToString("0.##", Tr)} (e-faturadaki yazılır)");
                var unitName = IncomingInvoiceParser.UnitName(l.UnitCode);
                if (!string.IsNullOrWhiteSpace(stock.Unit) && !string.Equals(TurkishSearch.Normalize(stock.Unit), TurkishSearch.Normalize(unitName), StringComparison.Ordinal))
                    flags.Add($"Birim e-faturada {unitName}, stok kartında {stock.Unit!.Trim()} (stok kartındaki yazılır)");
                choices.Add(new IncomingPurchaseMapper.LineChoice(l, stock));
            }
            e.Lines.Add(new
            {
                l.No, l.SellerCode, l.BuyerCode, Name = l.DisplayName, l.Quantity, l.UnitCode, UnitName = IncomingInvoiceParser.UnitName(l.UnitCode),
                l.Price, l.LineAmount, l.VatPercent, l.VatAmount,
                Selected = stock is null ? null : WebInvoiceService.StockDto(stock), Source = source, Candidates = candidates, Flags = flags,
                Rememberable = key is not null,
            });
        }
        e.Mapped = choices.Count;

        // Mükerrer kontrolü (WOLVOX alış faturaları, salt okunur)
        decimal? payableTl = inv.Currency == "TRY" ? inv.Payable : e.Rate is { } rr ? Math.Round(inv.Payable * rr, 2, MidpointRounding.AwayFromZero) : null;
        if (e.Supplier is not null && inv.InvoiceNo is not null && inv.IssueDate is { } issue)
        {
            try
            {
                var found = await new WolvoxWriteContextReader(db).ReadPurchaseCandidatesAsync(inv.InvoiceNo, uuid, e.Supplier.Id, issue, ct);
                (e.Blocks, e.Confirm, e.Info) = IncomingPurchaseMapper.Duplicates(inv, uuid, e.Supplier.Id, payableTl, found);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Alış: mükerrer kontrolü okunamadı ({Error})", ex.GetType().Name);
                e.Errors.Add("WOLVOX'a ulaşılamadı; mükerrer kontrolü yapılamadı.");
            }
        }
        e.Errors.AddRange(e.Blocks);

        // İstek + DRY_RUN plan (tüm satırlar eşlendiyse)
        if (e.Supplier is not null && choices.Count == inv.Lines.Count && inv.Lines.Count > 0 && inv.Unsupported.Count == 0)
        {
            var (request, mapErrors, mapWarnings) = IncomingPurchaseMapper.ToRequest(inv, e.Supplier, choices, e.Rate, e.ExternalId);
            e.Errors.AddRange(mapErrors);
            e.Warnings.AddRange(mapWarnings);
            if (request is not null)
            {
                var (r, grand, dvz) = await api.PreviewAsync(request, ct);
                var calc = InvoiceCalculator.Calculate(request, await api.MoneyPrecisionAsync(ct));
                decimal R2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);
                // Karşılaştırma e-faturanın para biriminde: TL → WOLVOX TL toplamı; USD → WOLVOX dolar karşılığı (dolar takipli cari)
                decimal? oursNet = null, oursVat = null, oursTotal = null;
                if (inv.Currency == "TRY") (oursNet, oursVat, oursTotal) = (R2(calc.NetTotal), R2(calc.VatTotal), R2(calc.GrandTotal));
                else if (dvz is not null) (oursNet, oursVat, oursTotal) = (R2(dvz.Subtotal), R2(dvz.Vat), R2(dvz.Total));
                var diff = oursTotal is { } ot ? ot - inv.Payable : (decimal?)null;
                if (diff is { } df && df != 0)
                {
                    var msg = $"Genel toplam e-faturada {inv.Payable.ToString("N2", Tr)} {inv.Currency}, WOLVOX hesabında {oursTotal!.Value.ToString("N2", Tr)} " +
                              $"{inv.Currency} (fark {df.ToString("N2", Tr)}).";
                    if (Math.Abs(df) >= IncomingPurchaseMapper.TotalsErrorThreshold) e.Errors.Add(msg); else e.Warnings.Add(msg);
                }
                e.Totals = new
                {
                    inv.Currency,
                    EInvoice = new { Net = inv.TaxExclusive, Discount = inv.Allowance, Vat = inv.VatTotal, Withholding = inv.WithholdingAmount, WithholdingPercent = inv.WithholdingPercent, Total = inv.Payable },
                    Wolvox = oursTotal is null ? null : new { Net = oursNet, Discount = inv.Currency == "TRY" ? R2(calc.DiscountTotal) : (decimal?)null, Vat = oursVat, Withholding = inv.Currency == "TRY" ? R2(calc.WithholdingTotal) : (decimal?)null, Total = oursTotal },
                    WolvoxTl = new { Net = R2(calc.NetTotal), Discount = R2(calc.DiscountTotal), Vat = R2(calc.VatTotal), Withholding = R2(calc.WithholdingTotal), Total = R2(calc.GrandTotal) },
                    Difference = diff,
                };
                e.GrandTotalTl = R2(calc.GrandTotal);
                // Kaynak toplamı istekte yok: karşılaştırmayı bu ekran e-faturanın toplamıyla yapıyor (yukarıda)
                var planWarnings = r.Warnings.Where(w => !w.StartsWith("Kaynak toplamı", StringComparison.Ordinal)).ToList();
                e.Preview = new { r.ErrorCode, r.Errors, Warnings = planWarnings, r.Plan, GrandTotal = grand is { } g ? R2(g) : (decimal?)null };
                if (r.ErrorCode is not null) e.Errors.AddRange(r.Errors.Select(x => "Plan: " + x));
                e.Request = request;
            }
        }
        return e;
    }

    /// <summary>Boş → null; fazlası kırpılır (cari kartı alan uzunlukları: ünvan/vergi dairesi/adres 250, il/ilçe 25).</summary>
    public static string? Clip(string? s, int max) =>
        string.IsNullOrWhiteSpace(s) ? null : s.Trim() is var t && t.Length > max ? t[..max].TrimEnd() : s.Trim();

    private object Dto(Evaluation e, int saved)
    {
        var inv = e.Invoice;
        return new
        {
            Invoice = new
            {
                Uuid = e.Uuid, inv.InvoiceNo, inv.IssueDate, inv.Profile, inv.TypeCode, inv.Currency, inv.ExchangeRate,
                inv.SupplierTaxId, inv.SupplierScheme, inv.SupplierName,
                // WOLVOX'ta tedarikçi cari yoksa "Cari ekle" formunu doldurmak için (cari kartı alan uzunluklarına kırpılır)
                SupplierTaxOffice = Clip(inv.Supplier?.TaxOffice, 250), SupplierAddress = Clip(inv.Supplier?.Address, 250),
                SupplierCity = Clip(inv.Supplier?.City, 25), SupplierDistrict = Clip(inv.Supplier?.District, 25),
                SupplierPhone = Wolvox.Invoice.Core.Cards.CardValidator.PhoneOrNull(inv.Supplier?.Phone),      // biçimi geçersizse boş (form geçersiz kalmasın)
                SupplierEmail = Wolvox.Invoice.Core.Cards.CardValidator.EmailOrNull(inv.Supplier?.Email),
                Totals = new { Net = inv.TaxExclusive, Vat = inv.VatTotal, Total = inv.Payable },
            },
            Supplier = new
            {
                Selected = e.Supplier is null ? null : WebInvoiceService.CustomerDto(e.Supplier),
                Candidates = e.SupplierCandidates.Select(c => WebInvoiceService.CustomerDto(c)).ToList(),
            },
            Rate = e.Rate is null ? null : new { Value = e.Rate, Source = e.RateSource, Date = e.RateDate },
            Lines = e.Lines,
            Duplicates = new { e.Blocks, e.Confirm, e.Info },
            Already = e.Existing?.WolvoxInvoiceId is null ? null
                : new { e.Existing.ExternalId, e.Existing.WolvoxInvoiceId, e.Existing.WolvoxInvoiceNo },
            e.Totals,
            e.Preview,
            ExpectedTotal = e.GrandTotalTl,
            Errors = e.Errors.Distinct().ToList(),
            Warnings = e.Warnings.Distinct().ToList(),
            RememberedSaved = saved,
            ProcessEnabled,
            CanProcess = ProcessEnabled && e.Ready,
            WritesForReal,
            ProcessNote = !ProcessEnabled ? "Alış faturası yazımı sunucuda kapalı (WOLVOX_ALLOW_PURCHASE_WRITE); bu ekran yalnızca önizleme yapar."
                : WritesForReal ? "İşle: WOLVOX'a alış faturası yazılır (fatura no = tedarikçinin numarası; EDM'ye bir şey gönderilmez)."
                : "Prova modu (DRY_RUN / yazma izni kapalı): İşle akışı çalışır ama WOLVOX'a yazılmaz.",
        };
    }

    /// <summary>EDM'den gelen faturanın UBL'i (önbellekten ya da GetInvoice IN, XML; okundu bilgisi değişmez).</summary>
    private async Task<(IncomingInvoice? Invoice, InvoiceResponse? Error)> LoadAsync(Guid uuid, CancellationToken ct)
    {
        var now = DateTime.UtcNow;
        if (Cache.TryGetValue(uuid, out var c) && now - c.At < CacheTtl) return (c.Invoice, null);
        Wolvox.Invoice.Edm.EdmOptions o;
        try { o = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env); }
        catch (InvalidOperationException) { return (null, new InvoiceResponse { ErrorCode = "EDM_NOT_CONFIGURED", Errors = { "EDM bağlantısı yapılandırılmamış." } }); }
        byte[]? xml;
        try
        {
            await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(o);
            var inv = (await edm.GetIncomingInvoiceAsync(null, uuid.ToString().ToUpperInvariant(), Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.XML)).FirstOrDefault();
            xml = ExtractXml(inv?.CONTENT?.Value);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Gelen fatura UBL'i okunamadı ({Error}: {Message})", ex.GetType().Name, ex.GetBaseException().Message.Split('\n')[0]);
            return (null, new InvoiceResponse { ErrorCode = "EDM_ERROR", Errors = { "EDM'ye ulaşılamadı ya da e-fatura okunamadı; biraz sonra tekrar deneyin." } });
        }
        if (xml is null) return (null, new InvoiceResponse { ErrorCode = "NOT_FOUND", Errors = { "EDM'de bu gelen faturanın UBL'i bulunamadı." } });
        IncomingInvoice parsed;
        try { parsed = IncomingInvoiceParser.Parse(xml); }
        catch (Exception ex) when (ex is System.Xml.XmlException or InvalidOperationException)
        {
            log.LogWarning("Gelen fatura UBL'i ayrıştırılamadı ({Error})", ex.GetType().Name);
            return (null, new InvoiceResponse { ErrorCode = "UBL_ERROR", Errors = { "e-faturanın UBL'i okunamadı." } });
        }
        foreach (var old in Cache.Where(x => now - x.Value.At >= CacheTtl).Select(x => x.Key).ToList()) Cache.TryRemove(old, out _);
        if (Cache.Count < 50) Cache[uuid] = (now, parsed);
        return (parsed, null);
    }

    /// <summary>EDM içeriği doğrudan XML ya da içinde XML olan ZIP olabilir.</summary>
    // HTML tamamlaması bir fatura için en çok bir kez denenir (önbellek süresince); EDM'ye boşuna oturum açılmasın
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<Guid, bool> HtmlTried = new();

    /// <summary>
    /// UBL'den okunamayan satıcı alanlarını (vergi dairesi, adres, il, ilçe, telefon, e-posta) EDM'nin HTML görünümünden (PDF ile aynı şablon)
    /// tamamlar. Yalnızca cari yokken ve eksik alan varken çağrılır; UBL'deki dolu değer asla ezilmez. Hata olursa UBL'dekiyle devam edilir.
    /// </summary>
    private async Task<IncomingInvoice> SupplementSupplierAsync(Guid uuid, IncomingInvoice inv, CancellationToken ct)
    {
        if (!IncomingHtmlSupplierParser.HasGaps(inv.Supplier) || !HtmlTried.TryAdd(uuid, true)) return inv;
        if (HtmlTried.Count > 200) HtmlTried.Clear();
        try
        {
            var o = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env);
            await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(o);
            var doc = (await edm.GetIncomingInvoiceAsync(null, uuid.ToString().ToUpperInvariant(), Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.HTML)).FirstOrDefault();
            if (ExtractHtml(doc?.CONTENT?.Value) is not { } html) return inv;
            var merged = IncomingHtmlSupplierParser.Fill(inv.Supplier, IncomingHtmlSupplierParser.Parse(html));
            var result = inv with { Supplier = merged };
            if (Cache.ContainsKey(uuid)) Cache[uuid] = (DateTime.UtcNow, result);   // sonraki açılışta yeniden sorulmasın
            return result;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Gelen fatura HTML görünümünden satıcı bilgisi tamamlanamadı zincir: {Chain}", ErrorText.Chain(ex));
            return inv;
        }
    }

    /// <summary>GetInvoice HTML içeriği: düz HTML ya da ZIP içindeki ilk .html/.htm; UTF-8.</summary>
    public static string? ExtractHtml(byte[]? content)
    {
        if (content is not { Length: > 4 }) return null;
        if (content[0] == (byte)'P' && content[1] == (byte)'K')
        {
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(content));
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".html", StringComparison.OrdinalIgnoreCase) || e.FullName.EndsWith(".htm", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            using var s = new StreamReader(entry.Open(), System.Text.Encoding.UTF8);
            return s.ReadToEnd();
        }
        return System.Text.Encoding.UTF8.GetString(content);
    }

    public static byte[]? ExtractXml(byte[]? content)
    {
        if (content is not { Length: > 4 }) return null;
        if (content[0] == (byte)'P' && content[1] == (byte)'K')
        {
            using var zip = new System.IO.Compression.ZipArchive(new MemoryStream(content));
            var entry = zip.Entries.FirstOrDefault(e => e.FullName.EndsWith(".xml", StringComparison.OrdinalIgnoreCase));
            if (entry is null) return null;
            using var s = entry.Open();
            using var ms = new MemoryStream();
            s.CopyTo(ms);
            return ms.ToArray();
        }
        return content;
    }
}
