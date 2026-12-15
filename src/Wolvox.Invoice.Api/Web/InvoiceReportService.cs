using System.Globalization;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Reports;
using Wolvox.Invoice.Core.Auth;

namespace Wolvox.Invoice.Api.Web;

/// <summary>Rapordaki bir fatura (TL tutarlar 2 haneye yuvarlanmış; KDV oranı kovaları %0 / %1 / %10 / %20 / diğer).</summary>
public sealed record ReportRow(
    long WolvoxId, int Kind, string Type, string Direction, string TypeLabel, DateOnly Date, string? InvoiceNo, string? Ettn,
    string DocumentKind, string? EInvoiceState, string? CustomerCode, string? CustomerName, string? TaxId, string? TaxOffice,
    decimal Base0, decimal Base1, decimal Vat1, decimal Base10, decimal Vat10, decimal Base20, decimal Vat20,
    decimal BaseOther, decimal VatOther, decimal Withholding, decimal Net, decimal Vat, decimal Total,
    string? Currency, decimal? TotalFx, decimal? Rate, string Source, bool Cancelled, string? Note);

/// <summary>Rapor satırlarını WOLVOX kayıtlarından kurar (saf; test edilir).</summary>
public static class InvoiceReportBuilder
{
    public const string Outgoing = "GIDEN";
    public const string Incoming = "GELEN";

    /// <summary>FATURA_DURUMU → (tür kodu, yön, Zirve evrak türü adı). Yön muhasebe açısından: giden = biz kestik.</summary>
    public static (string Type, string Direction, string Label) Classify(int kind) => kind switch
    {
        1 or 3 => ("SATIS", Outgoing, "Satış Faturası"),
        6 => ("ALIS_IADE", Outgoing, "Alıştan İade Faturası"),
        5 => ("ALIS", Incoming, "Alış Faturası"),
        2 => ("SATIS_IADE", Incoming, "Satıştan İade Faturası"),
        _ => ("DIGER", Incoming, "Diğer"),
    };

    private static readonly Regex GibNo = new(@"^[A-Z0-9]{3}20\d{2}\d{9}$", RegexOptions.CultureInvariant);

    public static string CurrencyCode(string? symbol) => symbol?.Trim() switch
    {
        null or "" => "TRY",
        "$" => "USD", "€" => "EUR", "£" => "GBP",
        var s => s!,
    };

    private static decimal R2(decimal v) => Math.Round(v, 2, MidpointRounding.AwayFromZero);

    public static ReportRow Build(InvoiceReportReader.Header h, IReadOnlyList<InvoiceReportReader.VatLine> vat,
        IReadOnlyList<InvoiceReportReader.Rate> rates, string source)
    {
        var (type, direction, label) = Classify(h.Kind);
        string? note = null;

        // Numara: giden faturada GİB numarası (gönderilmişse EFATURA_FATURANO), gelen faturada tedarikçinin numarası (FATURA_NO)
        var no = direction == Outgoing ? h.EInvoiceNo ?? h.InvoiceNo : h.InvoiceNo;
        var ettn = h.EInvoiceGuid?.Trim('{', '}');
        string docKind;
        string? state = null;
        if (direction == Outgoing)
        {
            var electronic = h.EInvoiceUse == 1 || h.EInvoiceStatus == 2 || (no is not null && GibNo.IsMatch(no));
            docKind = !electronic ? "Kağıt" : h.EInvoiceType switch { 1 => "e-Fatura", 2 => "e-Arşiv", _ => "e-Belge" };
            if (electronic) state = h.EInvoiceStatus == 2 ? "Gönderildi" : "Gönderilmedi";
        }
        else
        {
            docKind = no is not null && GibNo.IsMatch(no) ? "e-Belge" : "Kağıt / iç no";
            if (h.Kind == 5 && no is not null && no.StartsWith("AF", StringComparison.Ordinal))
                note = "WOLVOX iç numarası (tedarikçinin fatura no'su girilmemiş)";
        }

        // KDV oranı kovaları (FATURA_KDV). Satır yoksa başlık tutarlarından: KDV 0 ise %0 matrahı, değilse "diğer"
        decimal b0 = 0, b1 = 0, v1 = 0, b10 = 0, v10 = 0, b20 = 0, v20 = 0, bo = 0, vo = 0, wh = 0;
        if (vat.Count > 0)
            foreach (var k in vat)
            {
                wh += k.Withholding;
                switch (k.Rate ?? 0m)
                {
                    case 0m: b0 += k.Base; break;
                    case 1m: b1 += k.Base; v1 += k.Vat; break;
                    case 10m: b10 += k.Base; v10 += k.Vat; break;
                    case 20m: b20 += k.Base; v20 += k.Vat; break;
                    default: bo += k.Base; vo += k.Vat; break;
                }
            }
        else if (h.Vat == 0) b0 = h.Net;
        else { bo = h.Net; vo = h.Vat; }
        if (Math.Abs(b0 + b1 + b10 + b20 + bo - h.Net) >= 0.05m)
            note = (note is null ? "" : note + "; ") + "KDV dökümü matrah toplamıyla tutmuyor; WOLVOX'ta kontrol edin";

        var currency = h.CurrencyUsed && !string.IsNullOrWhiteSpace(h.Currency) ? CurrencyCode(h.Currency) : "TRY";
        decimal? fx = currency != "TRY" && h.TotalFx is > 0 ? R2(h.TotalFx.Value) : null;
        decimal? rate = currency == "TRY" ? null : rates.FirstOrDefault(r => r.Currency?.Trim() == h.Currency?.Trim())?.Sell;

        var taxId = h.TaxNumber ?? h.CardTaxNumber ?? h.CardTcNumber;
        return new ReportRow(
            h.Id, h.Kind, type, direction, label, DateOnly.FromDateTime(h.Date), no, ettn, docKind, state,
            h.CustomerCode, h.CustomerName, taxId, h.TaxOffice,
            R2(b0), R2(b1), R2(v1), R2(b10), R2(v10), R2(b20), R2(v20), R2(bo), R2(vo), R2(wh),
            R2(h.Net), R2(h.Vat), R2(h.Total), currency, fx, rate is null ? null : Math.Round(rate.Value, 4), source, h.Cancelled, note);
    }

    /// <summary>Zirve "Fatura Excel" aktarımı sütunları (sabit sıra: Zirve'nin tanım tablosunda bir kez eşlenir).</summary>
    public static readonly string[] ZirveHeaders =
    [
        "Tarih", "Evrak Türü", "Evrak No", "Cari Adı", "VKN/TCKN", "Vergi Dairesi", "Belge Türü", "ETTN",
        "Matrah %0", "Matrah %1", "KDV %1", "Matrah %10", "KDV %10", "Matrah %20", "KDV %20", "Matrah Diğer", "KDV Diğer",
        "Tevkifat", "Toplam Matrah", "Toplam KDV", "Genel Toplam", "Para Birimi", "Döviz Tutarı", "Kur",
        "Cari Kodu", "Kaynak", "WOLVOX Kayıt No", "Not",
    ];

    public static readonly double[] ZirveWidths =
        [11, 22, 18, 40, 13, 18, 11, 38, 13, 12, 12, 12, 12, 14, 13, 12, 12, 11, 14, 13, 14, 10, 13, 9, 12, 13, 12, 40];

    /// <summary>Tarih "gg.aa.yyyy" metin (Zirve: tarih ayırıcısı nokta olmalı); tutarlar sayı hücresi.</summary>
    public static IReadOnlyList<object?> ZirveRow(ReportRow r) =>
    [
        r.Date.ToString("dd.MM.yyyy", CultureInfo.InvariantCulture), r.TypeLabel, r.InvoiceNo, r.CustomerName, r.TaxId, r.TaxOffice,
        r.DocumentKind, r.Ettn,
        r.Base0, r.Base1, r.Vat1, r.Base10, r.Vat10, r.Base20, r.Vat20, r.BaseOther, r.VatOther,
        r.Withholding, r.Net, r.Vat, r.Total, r.Currency, r.TotalFx, r.Rate is { } k ? new SimpleXlsx.Rate4(k) : null,
        r.CustomerCode, r.Source, r.WolvoxId, r.Note,
    ];

    /// <summary>Yön ve türe göre özet (iptaller hariç).</summary>
    public static object Summary(IEnumerable<ReportRow> rows) =>
        rows.Where(r => !r.Cancelled).GroupBy(r => (r.Direction, r.Type, r.TypeLabel))
            .OrderBy(g => g.Key.Direction == Outgoing ? 0 : 1).ThenBy(g => g.Key.Type)
            .Select(g => new
            {
                g.Key.Direction, g.Key.Type, Label = g.Key.TypeLabel, Count = g.Count(),
                Net = g.Sum(r => r.Net), Vat = g.Sum(r => r.Vat), Total = g.Sum(r => r.Total), Withholding = g.Sum(r => r.Withholding),
                VatByRate = new
                {
                    Base0 = g.Sum(r => r.Base0), Base1 = g.Sum(r => r.Base1), Vat1 = g.Sum(r => r.Vat1),
                    Base10 = g.Sum(r => r.Base10), Vat10 = g.Sum(r => r.Vat10), Base20 = g.Sum(r => r.Base20), Vat20 = g.Sum(r => r.Vat20),
                    BaseOther = g.Sum(r => r.BaseOther), VatOther = g.Sum(r => r.VatOther),
                },
            }).ToList();
}

/// <summary>
/// Rapor ekranı ve muhasebe dökümü (kullanıcı isteği 2026-10-10: satışlar Kolay Fatura + WOLVOX birlikte, alışlar, muhasebeye
/// gelen/giden fatura dökümü, Zirve uyumlu Excel). Kaynak tek: WOLVOX (Kolay Fatura'nın kestikleri de orada); Kolay Fatura'dan
/// gelenler entegrasyon deposundan etiketlenir. Yalnızca okuma.
/// </summary>
public sealed class InvoiceReportService(InvoiceApiService api, WolvoxReadOnlyDb db, WebUserStore users, ILogger<InvoiceReportService> log)
{
    public const int MaxDays = 366;
    public const int MaxRows = 20_000;

    public sealed record Result(List<ReportRow>? Rows, List<string> Warnings, string? ErrorCode = null, string? Error = null, int Status = 200);

    public static (DateOnly From, DateOnly To, string? Error) Range(DateOnly? from, DateOnly? to)
    {
        var today = DateOnly.FromDateTime(DateTime.Now);
        var t = to ?? today;
        var f = from ?? new DateOnly(t.Year, t.Month, 1);
        if (f > t) return (f, t, "Başlangıç tarihi bitiş tarihinden sonra olamaz.");
        if (t.DayNumber - f.DayNumber >= MaxDays) return (f, t, $"En fazla {MaxDays} günlük aralık raporlanır.");
        return (f, t, null);
    }

    /// <summary>kind: "giden" (satış + alıştan iade), "gelen" (alış + satıştan iade), boş/"tum" hepsi.</summary>
    public async Task<Result> RowsAsync(DateOnly from, DateOnly to, string? kind, CancellationToken ct)
    {
        var warnings = new List<string>();
        List<InvoiceReportReader.Header> headers;
        List<InvoiceReportReader.VatLine> vat;
        List<InvoiceReportReader.Rate> rates;
        try
        {
            var reader = new InvoiceReportReader(db);
            headers = await reader.ReadHeadersAsync(from, to, MaxRows, ct);
            vat = await reader.ReadVatAsync(from, to, ct);
            rates = await reader.ReadRatesAsync(from, to, ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Rapor: WOLVOX okunamadı ({Error})", ex.GetType().Name);
            return new Result(null, warnings, "WOLVOX_UNAVAILABLE", "WOLVOX'a ulaşılamadı; rapor alınamadı.", 503);
        }
        if (headers.Count > MaxRows)
        {
            headers = headers.Take(MaxRows).ToList();
            warnings.Add($"İlk {MaxRows} fatura raporlandı; aralığı daraltın.");
        }

        // Kolay Fatura'dan yazılanlar (WEB- satış, GELEN- alış, API- kaynak sistem) → kaynak etiketi
        var sources = api.ListWritten("", new DateTimeOffset(from.AddDays(-370).ToDateTime(TimeOnly.MinValue)),   // panel kaydı faturadan önce açılır
                new DateTimeOffset(to.AddDays(400).ToDateTime(TimeOnly.MinValue)), 100_000)
            .Where(x => x.Record.WolvoxInvoiceId is not null)
            .GroupBy(x => x.Record.WolvoxInvoiceId!.Value)
            .ToDictionary(g => g.Key, g => g.First().Record.ExternalId switch
            {
                var e when e.StartsWith("WEB-", StringComparison.Ordinal) => "Kolay Fatura",
                var e when e.StartsWith(IncomingPurchaseMapper.ExternalPrefix, StringComparison.Ordinal) => "Kolay Fatura (alış)",
                var e when Wolvox.Invoice.Core.Partner.UzdContract.IsReserved(e) => Wolvox.Invoice.Core.Partner.UzdContract.Label,
                var e when Wolvox.Invoice.Core.Partner.SaleContract.IsReserved(e) => Wolvox.Invoice.Core.Partner.SaleContract.Label,
                _ => "API",
            });
        var vatBy = vat.GroupBy(v => v.InvoiceId).ToDictionary(g => g.Key, g => (IReadOnlyList<InvoiceReportReader.VatLine>)g.ToList());
        var rateBy = rates.GroupBy(v => v.InvoiceId).ToDictionary(g => g.Key, g => (IReadOnlyList<InvoiceReportReader.Rate>)g.ToList());

        var rows = headers.Select(h => InvoiceReportBuilder.Build(h, vatBy.GetValueOrDefault(h.Id) ?? [], rateBy.GetValueOrDefault(h.Id) ?? [],
                sources.GetValueOrDefault(h.Id, "WOLVOX")))
            .Where(r => kind switch
            {
                "giden" => r.Direction == InvoiceReportBuilder.Outgoing,
                "gelen" => r.Direction == InvoiceReportBuilder.Incoming,
                _ => true,
            }).ToList();
        var af = rows.Count(r => r.Kind == 5 && r.InvoiceNo?.StartsWith("AF", StringComparison.Ordinal) == true && !r.Cancelled);
        if (af > 0) warnings.Add($"{af} alış faturası WOLVOX iç numarasıyla (AF…) girilmiş; muhasebe için tedarikçinin fatura numarası gerekir.");
        return new Result(rows, warnings);
    }

    public async Task<object> ReportAsync(DateOnly? from, DateOnly? to, string? kind, string user, string? ip, CancellationToken ct)
    {
        var (f, t, err) = Range(from, to);
        if (err is not null) return new InvoiceResponse { ErrorCode = "VALIDATION_ERROR", Errors = { err } };
        var r = await RowsAsync(f, t, kind, ct);
        if (r.Rows is null) return new InvoiceResponse { ErrorCode = r.ErrorCode, Errors = { r.Error! } };
        users.Audit(user, "report", "OK", ip: ip, detail: $"{f:yyyy-MM-dd}..{t:yyyy-MM-dd} {kind ?? "tum"} {r.Rows.Count} fatura");
        return new
        {
            From = f, To = t, Kind = kind ?? "tum", Count = r.Rows.Count, Cancelled = r.Rows.Count(x => x.Cancelled),
            Summary = InvoiceReportBuilder.Summary(r.Rows), Rows = r.Rows, r.Warnings,
        };
    }

    /// <summary>Zirve "Fatura Excel" aktarımı için .xlsx (iptaller hariç; sayfa adı Sayfa1).</summary>
    public async Task<(byte[]? File, string FileName, string? ErrorCode, string? Error, int Status)> ZirveAsync(
        DateOnly? from, DateOnly? to, string? kind, string user, string? ip, CancellationToken ct)
    {
        var (f, t, err) = Range(from, to);
        if (err is not null) return (null, "", "VALIDATION_ERROR", err, 400);
        var r = await RowsAsync(f, t, kind, ct);
        if (r.Rows is null) return (null, "", r.ErrorCode, r.Error, r.Status);
        var rows = r.Rows.Where(x => !x.Cancelled).ToList();
        var file = SimpleXlsx.Write("Sayfa1", InvoiceReportBuilder.ZirveHeaders, rows.Select(InvoiceReportBuilder.ZirveRow), InvoiceReportBuilder.ZirveWidths);
        users.Audit(user, "report_zirve", "OK", ip: ip, detail: $"{f:yyyy-MM-dd}..{t:yyyy-MM-dd} {kind ?? "tum"} {rows.Count} fatura");
        var label = kind switch { "giden" => "giden", "gelen" => "gelen", _ => "tum" };
        return (file, $"zirve-fatura-{label}-{f:yyyyMMdd}-{t:yyyyMMdd}.xlsx", null, null, 200);
    }
}
