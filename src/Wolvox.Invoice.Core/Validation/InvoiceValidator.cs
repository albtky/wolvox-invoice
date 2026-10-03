using System.Text.RegularExpressions;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Core.Validation;

public sealed record ValidationIssue(string Field, string Message);

/// <summary>İsteğin yapısal doğrulaması. WOLVOX'a (cari/stok) bakmaz.</summary>
public sealed partial class InvoiceValidator
{
    public const int MaxExternalIdLength = 64;
    public const int MaxItems = 500;

    /// <summary>En fazla kaç gün geriye tarihli fatura (kullanıcı kararı, 2026-10-01; GİB 7 gün kuralı).</summary>
    public const int MaxBackdateDays = 7;

    private readonly IntegrationOptions _options;
    private readonly Func<DateOnly> _today;

    public InvoiceValidator(IntegrationOptions options, Func<DateOnly>? today = null)
    {
        _options = options;
        _today = today ?? (() => DateOnly.FromDateTime(DateTime.Now));
    }

    [GeneratedRegex("^[A-Za-z0-9._:-]+$")]
    private static partial Regex ExternalIdPattern();

    public IReadOnlyList<ValidationIssue> Validate(InvoiceRequest request)
    {
        var issues = new List<ValidationIssue>();
        void Add(string field, string message) => issues.Add(new ValidationIssue(field, message));

        // external_id
        if (string.IsNullOrWhiteSpace(request.ExternalId))
            Add("external_id", "zorunlu");
        else if (request.ExternalId.Length > MaxExternalIdLength)
            Add("external_id", $"en fazla {MaxExternalIdLength} karakter");
        else if (!ExternalIdPattern().IsMatch(request.ExternalId))
            Add("external_id", "yalnızca harf, rakam ve . _ : - kullanılabilir");

        // customer
        var c = request.Customer;
        if (c is null)
        {
            Add("customer", "zorunlu");
        }
        else
        {
            if (string.IsNullOrWhiteSpace(c.Code) && string.IsNullOrWhiteSpace(c.TaxNumber) && string.IsNullOrWhiteSpace(c.TcNumber))
                Add("customer", "tax_number, tc_number veya code alanlarından en az biri zorunlu (isimle eşleştirme yapılmaz)");
            if (!string.IsNullOrWhiteSpace(c.TaxNumber) && !TaxIdValidator.IsValidVkn(c.TaxNumber))
                Add("customer.tax_number", "geçerli bir 10 haneli VKN değil");
            if (!string.IsNullOrWhiteSpace(c.TcNumber) && !TaxIdValidator.IsValidTckn(c.TcNumber))
                Add("customer.tc_number", "geçerli bir 11 haneli TCKN değil");
        }

        // invoice header
        var h = request.Invoice;
        if (h is null)
        {
            Add("invoice", "zorunlu");
        }
        else
        {
            if (h.Type is not ("SALE" or "PURCHASE_RETURN"))
                Add("invoice.type", "SALE veya PURCHASE_RETURN olmalı");
            if (h.Type == "PURCHASE_RETURN")
            {
                if (h.ReturnOf is not { } rf || string.IsNullOrWhiteSpace(rf.InvoiceNo) || rf.InvoiceDate is null)
                    Add("invoice.return_of", "iade faturasında iadeye konu fatura no ve tarihi zorunlu");
                else if (rf.InvoiceNo.Trim().Length > 30)
                    Add("invoice.return_of.invoice_no", "en fazla 30 karakter");
                else if (rf.InvoiceDate > (h.InvoiceDate ?? _today()))
                    Add("invoice.return_of.invoice_date", "iade faturası tarihinden sonra olamaz");
                if (h.InternetSale is not null) Add("invoice.internet_sale", "iade faturasında kullanılamaz");
                if (h.Closed) Add("invoice.closed", "kapalı iade faturası doğrulanmadı");
            }
            else if (h.ReturnOf is not null)
                Add("invoice.return_of", "yalnızca PURCHASE_RETURN faturasında");
            if (!_options.AllowedCurrencies.Contains(h.Currency))
                Add("invoice.currency", $"desteklenen: {string.Join(", ", _options.AllowedCurrencies)}");
            if (h.InvoiceDate is { } date && date > _today())
                Add("invoice.invoice_date", "ileri tarihli fatura kabul edilmiyor");
            else if (h.InvoiceDate is { } past && past < _today().AddDays(-MaxBackdateDays))
                Add("invoice.invoice_date", $"en fazla {MaxBackdateDays} gün geriye tarihli fatura kesilebilir (onay günü esas alınır)");
            if (h.DiscountRate is < 0 or >= 100)
                Add("invoice.discount_rate", "0 ile 100 arasında olmalı");
            else if (h.DiscountRate != 0 && request.Items?.Any(i => i.DiscountRate != 0) == true)
                Add("invoice.discount_rate", "fatura iskontosu ile satır iskontosu birlikte kullanılamaz (WOLVOX'taki uygulama sırası doğrulanmadı)");
            if (h.Scenario is not null && h.Scenario is not ("TEMEL" or "TICARI"))
                Add("invoice.scenario", "TEMEL veya TICARI olmalı");
            if (h.DocumentCurrency is not null && h.DocumentCurrency is not ("TRY" or "USD"))
                Add("invoice.document_currency", "TRY veya USD olmalı");
            if (h.DocumentCurrency == "USD" && h.CurrencyTracking == false)
                Add("invoice.document_currency", "USD belge dövizsiz (currency_tracking:false) faturada kesilemez");
            if (h.DocumentCurrency == "USD" && h.Type == "PURCHASE_RETURN")
                Add("invoice.document_currency", "USD iade faturası doğrulanmadı");
            if (h.DocumentCurrency == "USD" && h.InternetSale is not null)
                Add("invoice.document_currency", "USD internet satışı doğrulanmadı");
            if (h.ExchangeRate is { } fx && (fx <= 0 || fx >= 10000 || fx.Scale > 4 && decimal.Round(fx, 4) != fx))
                Add("invoice.exchange_rate", "0'dan büyük, en fazla 4 ondalık olmalı");
            if (h.InternetSale is { } s) ValidateInternetSale(s, h.InvoiceDate ?? _today(), Add);
            if (!string.IsNullOrWhiteSpace(h.SpendingUnitTaxNumber)
                && !TaxIdValidator.IsValidVkn(h.SpendingUnitTaxNumber) && !TaxIdValidator.IsValidTckn(h.SpendingUnitTaxNumber))
                Add("invoice.spending_unit_tax_number", "geçerli bir VKN (10) veya TCKN (11) değil");
        }

        // items
        if (request.Items is null || request.Items.Count == 0)
        {
            Add("items", "en az bir satır zorunlu");
        }
        else
        {
            if (request.Items.Count > MaxItems)
                Add("items", $"en fazla {MaxItems} satır");

            for (var i = 0; i < request.Items.Count; i++)
            {
                var it = request.Items[i];
                var p = $"items[{i}]";
                if (string.IsNullOrWhiteSpace(it.StockCode)) Add($"{p}.stock_code", "zorunlu");
                if (it.Quantity <= 0) Add($"{p}.quantity", "0'dan büyük olmalı");
                if (it.Quantity.Scale > 3) Add($"{p}.quantity", "en fazla 3 ondalık hane");
                if (it.UnitPrice < 0) Add($"{p}.unit_price", "negatif olamaz");
                if (it.UnitPrice.Scale > 4) Add($"{p}.unit_price", "en fazla 4 ondalık hane");
                if (!_options.AllowedVatRates.Contains(it.VatRate))
                    Add($"{p}.vat_rate", $"desteklenen oranlar: {string.Join(", ", _options.AllowedVatRates)}");
                if (it.DiscountRate is < 0 or > 100) Add($"{p}.discount_rate", "0 ile 100 arasında olmalı");
                if (string.IsNullOrWhiteSpace(it.Unit)) Add($"{p}.unit", "zorunlu");
            }
        }

        if (request.Totals is { GrandTotal: < 0 })
            Add("totals.grand_total", "negatif olamaz");

        return issues;
    }

    /// <summary>GİB e-Arşiv internet satışı zorunlu alanları (ödeme kodları: 1, 10, 30, 48, 97).</summary>
    public static readonly IReadOnlyDictionary<string, string> PaymentMeansCodes = new Dictionary<string, string>(StringComparer.Ordinal)
    {
        ["KREDIKARTI/BANKAKARTI"] = "48", ["EFT/HAVALE"] = "30", ["KAPIDAODEME"] = "10", ["ODEMEARACISI"] = "1", ["DIGER"] = "97",
    };

    private static void ValidateInternetSale(InternetSaleInfo s, DateOnly invoiceDate, Action<string, string> add)
    {
        const string p = "invoice.internet_sale";
        if (string.IsNullOrWhiteSpace(s.WebAddress) || !Uri.TryCreate(s.WebAddress, UriKind.Absolute, out var u) || u.Scheme is not ("http" or "https"))
            add($"{p}.web_address", "zorunlu, http(s) adresi olmalı");
        if (s.PaymentMethod is null || !PaymentMeansCodes.ContainsKey(s.PaymentMethod))
            add($"{p}.payment_method", $"şunlardan biri: {string.Join(", ", PaymentMeansCodes.Keys)}");
        else if (s.PaymentMethod == "ODEMEARACISI" && string.IsNullOrWhiteSpace(s.PaymentIntermediary))
            add($"{p}.payment_intermediary", "ODEMEARACISI için zorunlu");
        else if (s.PaymentMethod == "DIGER" && string.IsNullOrWhiteSpace(s.PaymentNote))
            add($"{p}.payment_note", "DIGER için zorunlu");
        if (s.PaymentDate is null) add($"{p}.payment_date", "zorunlu");
        else if (s.PaymentDate > invoiceDate) add($"{p}.payment_date", "fatura tarihinden sonra olamaz");
        if (s.ShipmentDate is null) add($"{p}.shipment_date", "zorunlu");
        if (s.Carrier is not { } c || string.IsNullOrWhiteSpace(c.Name))
            add($"{p}.carrier", "taşıyıcı adı/unvanı zorunlu");
        else if (string.IsNullOrWhiteSpace(c.TaxNumber) == string.IsNullOrWhiteSpace(c.TcNumber))
            add($"{p}.carrier", "tax_number (tüzel kişi) veya tc_number (gerçek kişi) alanlarından yalnızca biri");
        else if (!string.IsNullOrWhiteSpace(c.TaxNumber) && !TaxIdValidator.IsValidVkn(c.TaxNumber))
            add($"{p}.carrier.tax_number", "geçerli bir 10 haneli VKN değil");
        else if (!string.IsNullOrWhiteSpace(c.TcNumber) && !TaxIdValidator.IsValidTckn(c.TcNumber))
            add($"{p}.carrier.tc_number", "geçerli bir 11 haneli TCKN değil");
    }
}
