using System.Globalization;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Core.Validation;

namespace Wolvox.Invoice.Core.Despatches;

/// <summary>Doğrulanmış irsaliye içeriği.</summary>
public sealed record DespatchDraft(DateOnly IssueDate, DateOnly DispatchDate, string DispatchTime, bool CarrierOwn, string? CarrierName,
    string? CarrierTaxId, string VehiclePlate, string DriverName, string DriverTc, string DeliveryAddress, string DeliveryDistrict,
    string DeliveryCity, string DeliveryPostal, string? Note, List<DespatchLine> Lines);

public sealed record DespatchBuild(DespatchDraft? Draft, List<string> Errors, List<string> Warnings);

public static partial class DespatchRules
{
    public const int MaxBackdateDays = 7;
    public const int MaxLines = 200;
    public const int NoteMax = 500;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    /// <summary>İl kodu 01-81 + 1-3 harf + 2-4 rakam (boşluksuz, büyük harf).</summary>
    [GeneratedRegex("^(0[1-9]|[1-7][0-9]|8[01])[A-Z]{1,3}[0-9]{2,4}$")]
    private static partial Regex Plate();

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    [GeneratedRegex(@"^\d{5}$")]
    private static partial Regex Postal();

    public static string Clean(string? s) => Spaces().Replace((s ?? "").Trim(), " ");
    private static string Upper(string? s) => Clean(s).ToUpper(Tr);
    private static string NormalizePlate(string? s) => (s ?? "").Replace(" ", "").Replace("-", "").ToUpperInvariant();
    private static string Digits(string? s) => Spaces().Replace(s ?? "", "");
    private static int Words(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length;

    /// <param name="stock">Stok kodu → kart; bulunamayan kod satır hatasıdır (adla eşleştirme yok).</param>
    public static DespatchBuild Build(DespatchInput input, DespatchCustomer? customer, Func<string, DespatchStock?> stock, DateTime now)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var today = DateOnly.FromDateTime(now);

        if (customer is null) errors.Add("Cari seçilmedi ya da bulunamadı.");
        else if (!TaxIdValidator.IsValidVkn(customer.TaxId) && !TaxIdValidator.IsValidTckn(customer.TaxId))
            errors.Add("Cari kartında geçerli bir VKN / TCKN yok.");

        var issue = Date(input.IssueDate, today, "İrsaliye tarihi", true, errors, warnings);
        var dispatch = Date(input.DispatchDate, today, "Sevk tarihi", false, errors, warnings);

        var nowTime = now.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
        var raw = (input.DispatchTime ?? "").Trim();
        var time = nowTime;
        if (raw.Length > 0)
        {
            if (TimeOnly.TryParseExact(raw, new[] { "HH:mm", "HH:mm:ss" }, CultureInfo.InvariantCulture, DateTimeStyles.None, out var t))
                time = t.ToString("HH:mm:ss", CultureInfo.InvariantCulture);
            else errors.Add("Sevk saati ss:dd biçiminde olmalı.");
        }
        // EDM kuralı: sevk tarihi / saati irsaliye tarihinden / saatinden önce olamaz (irsaliye saati = kesim anı)
        if (errors.Count == 0 && dispatch < issue) errors.Add("Sevk tarihi irsaliye tarihinden önce olamaz.");
        else if (errors.Count == 0 && dispatch == issue && string.CompareOrdinal(time, nowTime) < 0)
        {
            time = nowTime;
            warnings.Add("Sevk saati irsaliye saatinden önce olamayacağı için kesim saatine çekildi.");
        }

        string? carrierName = null, carrierTax = null;
        if (!input.CarrierOwn)
        {
            carrierName = Clean(input.CarrierName);
            carrierTax = Digits(input.CarrierTaxId);
            if (carrierName.Length is 0 or > 250)
                errors.Add("Taşıyıcı ünvanı gerekli (en fazla 250 karakter). Kendi aracınızsa \"Kendi aracımız\"ı seçin.");
            if (!TaxIdValidator.IsValidVkn(carrierTax) && !TaxIdValidator.IsValidTckn(carrierTax))
                errors.Add("Taşıyıcı VKN (10 hane) ya da TCKN (11 hane) geçerli değil.");
            else if (carrierTax.Length == 11 && Words(carrierName) < 2)
                errors.Add("Şahıs taşıyıcıda ad ve soyad birlikte yazılmalı.");
        }

        var plate = NormalizePlate(input.VehiclePlate);
        if (!Plate().IsMatch(plate)) errors.Add("Araç plakası geçersiz (ör. 41 ABC 123).");
        var driver = Clean(input.DriverName);
        if (driver.Length > 100 || Words(driver) < 2) errors.Add("Sürücü adı ve soyadı gerekli.");
        var driverTc = Digits(input.DriverTc);
        if (!TaxIdValidator.IsValidTckn(driverTc)) errors.Add("Sürücü TC kimlik numarası geçersiz.");

        var address = Clean(string.IsNullOrWhiteSpace(input.DeliveryAddress) ? customer?.Address : input.DeliveryAddress);
        var district = Upper(string.IsNullOrWhiteSpace(input.DeliveryDistrict) ? customer?.District : input.DeliveryDistrict);
        var city = Upper(string.IsNullOrWhiteSpace(input.DeliveryCity) ? customer?.City : input.DeliveryCity);
        var postal = Digits(input.DeliveryPostal);
        if (customer is not null)
        {
            if (district.Length == 0 || city.Length == 0)
                errors.Add("Teslimat ili ve ilçesi gerekli (cari kartında yoksa irsaliyede girin).");
            if (address.Length > 250 || district.Length > 25 || city.Length > 25)
                errors.Add("Teslimat adresi çok uzun (adres 250, il / ilçe 25 karakter).");
            if (postal.Length > 0 && !Postal().IsMatch(postal)) errors.Add("Teslimat posta kodu 5 haneli olmalı.");
            if (postal.Length == 0)
                warnings.Add("Teslimat posta kodu girilmedi; GİB zorunlu tuttuğu için XML'e 00000 yazılacak.");
        }

        var note = string.Join("\n", (input.Note ?? "").Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.None).Select(Clean).Where(l => l.Length > 0));
        if (note.Length > NoteMax) errors.Add($"Not en fazla {NoteMax} karakter olabilir.");

        var rawLines = input.Lines ?? new List<DespatchLineInput>();
        if (rawLines.Count == 0) errors.Add("En az bir ürün satırı gerekli.");
        else if (rawLines.Count > MaxLines) errors.Add($"En fazla {MaxLines} satır girilebilir.");
        var lines = new List<DespatchLine>();
        for (var i = 0; i < rawLines.Count && i < MaxLines; i++)
        {
            var n = i + 1;
            var code = (rawLines[i].StockCode ?? "").Trim();
            var card = code.Length == 0 ? null : stock(code);
            if (card is null) { errors.Add("Stok bulunamadı: " + (code.Length == 0 ? $"(satır {n})" : code)); continue; }
            var qty = rawLines[i].Quantity;
            if (qty is not > 0) { errors.Add($"Satır {n} ({code}): miktar 0'dan büyük olmalı."); continue; }
            if (decimal.Round(qty.Value, 3) != qty.Value) { errors.Add($"Satır {n} ({code}): miktar en fazla 3 ondalık olabilir."); continue; }
            var name = Clean(rawLines[i].Description);
            if (name.Length > 250) { errors.Add($"Satır {n} ({code}): ürün adı en fazla 250 karakter olabilir."); continue; }
            lines.Add(new DespatchLine(n, card.Code, card.Name, name.Length > 0 ? name : card.Name,
                string.IsNullOrWhiteSpace(card.Unit) ? "ADET" : card.Unit.Trim(), qty.Value));
        }

        if (errors.Count > 0) return new DespatchBuild(null, errors.Distinct().ToList(), warnings);
        return new DespatchBuild(new DespatchDraft(issue, dispatch, time, input.CarrierOwn, carrierName, carrierTax, plate, driver, driverTc,
            address, district, city, postal, note.Length > 0 ? note : null, lines), errors, warnings);
    }

    /// <summary>Varsayılan araç / sürücü: alanlar boş bırakılabilir, dolu olanlar irsaliyedeki kurallarla doğrulanır.</summary>
    public static (DespatchDefaults Value, List<string> Errors) Defaults(DespatchDefaults? input)
    {
        var d = new DespatchDefaults(NormalizePlate(input?.VehiclePlate), Clean(input?.DriverName), Digits(input?.DriverTc),
            Upper(input?.DeliveryDistrict), Upper(input?.DeliveryCity), Digits(input?.DeliveryPostal));
        var errors = new List<string>();
        if (d.DeliveryDistrict.Length > 25 || d.DeliveryCity.Length > 25) errors.Add("İl ve ilçe en çok 25 karakter olabilir.");
        if (d.DeliveryPostal.Length > 0 && !Postal().IsMatch(d.DeliveryPostal)) errors.Add("Posta kodu 5 haneli olmalı.");
        if (d.VehiclePlate.Length > 0 && !Plate().IsMatch(d.VehiclePlate)) errors.Add("Araç plakası geçersiz (ör. 41 ABC 123).");
        if (d.DriverName.Length > 0 && (d.DriverName.Length > 100 || Words(d.DriverName) < 2)) errors.Add("Sürücü adı ve soyadı birlikte yazılmalı.");
        if (d.DriverTc.Length > 0 && !TaxIdValidator.IsValidTckn(d.DriverTc)) errors.Add("Sürücü TC kimlik numarası geçersiz.");
        return (d, errors);
    }

    private static DateOnly Date(string? raw, DateOnly today, string label, bool limitBack, List<string> errors, List<string> warnings)
    {
        if (string.IsNullOrWhiteSpace(raw)) return today;
        if (!DateOnly.TryParseExact(raw.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d))
        {
            errors.Add($"{label} yyyy-aa-gg biçiminde olmalı.");
            return today;
        }
        if (d > today) errors.Add($"{label} ileri tarihli olamaz.");
        else if (limitBack && d < today.AddDays(-MaxBackdateDays)) errors.Add($"{label} en fazla {MaxBackdateDays} gün geriye olabilir.");
        else if (d < today) warnings.Add($"{label} geriye tarihli ({today.DayNumber - d.DayNumber} gün).");
        return d;
    }
}
