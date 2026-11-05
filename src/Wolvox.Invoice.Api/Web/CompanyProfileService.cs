using System.Text.RegularExpressions;
using Wolvox.Invoice.Api.Print;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Api.Web;

public sealed class CompanyProfileInput
{
    public string? TradeName { get; set; }
    public string? Address { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? Website { get; set; }
    public string? TaxOffice { get; set; }
    public string? TaxNumber { get; set; }
    public string? Mersis { get; set; }
    public string? BankInfo { get; set; }
    public string? PaymentTerms { get; set; }
    public string? DeliveryTerms { get; set; }
    public string? ValidityTerms { get; set; }
}

public sealed class CompanyLogoInput
{
    /// <summary>PNG ya da JPEG dosyasının base64'ü (başında data: öneki olabilir).</summary>
    public string? DataBase64 { get; set; }
}

/// <summary>
/// Şirket profili (Ayarlar → Şirket bilgileri; şirket başına): teklif / sipariş PDF'indeki firma bloğu, banka / IBAN, ödeme-teslimat-geçerlilik koşulları ve LOGO.
/// Hiç kaydedilmemişse ekran, EDM satıcı bilgisinden (config/edm-supplier.local.json) ve şirket adından ÖNERİ gösterir; çıktı da kaydedilene kadar aynı öneriyi kullanır
/// (kaydedildikten sonra kayıtlı değerler esastır: boş bırakılan alan çıktıda gizlenir). Yazma yetkisi PHP Ayarlar sayfasındaki yöneticidedir (şifre yeniden doğrulanır).
/// </summary>
public sealed partial class CompanyProfileService(SubmissionStore store, ApiPaths paths, CompanyInfo company, IReadOnlyDictionary<string, string> env, WebUserStore users, ILogger<CompanyProfileService> log)
{
    public const int MaxLogoBytes = 512 * 1024;
    private const int MinLogoSide = 16, MaxLogoSide = 4000;

    [GeneratedRegex(@"^[^@\s]+@[^@\s]+\.[^@\s]{2,}$")]
    private static partial Regex EmailPattern();

    [GeneratedRegex(@"\bTR\d{2}(?:\s?\d{4}){5}\s?\d{2}\b", RegexOptions.IgnoreCase)]
    private static partial Regex IbanPattern();

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    // ---------- öneri ----------

    /// <summary>Kayıt yokken önerilen alanlar: EDM satıcı bilgisi (varsa), yoksa yalnızca şirket adı. Hata olursa (dosya yok / bozuk) yalnızca ad.</summary>
    public CompanyProfileFields Suggest()
    {
        var name = company.Name is { Length: > 0 } n ? n : env.GetValueOrDefault("COMPANY_NAME");
        try
        {
            if (!File.Exists(EdmLocalConfig.SupplierPath(paths.Root))) return new CompanyProfileFields(name, null, null, null, null, null, null, null, null, null, null, null);
            var s = EdmLocalConfig.LoadSupplier(paths.Root);
            var a = s.Address;
            var street = string.Join(" ", new[] { a.StreetName, a.BuildingName, string.IsNullOrWhiteSpace(a.BuildingNumber) ? null : $"No: {a.BuildingNumber}" }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var place = string.Join(" / ", new[] { a.CitySubdivisionName ?? a.District, a.CityName }.Where(x => !string.IsNullOrWhiteSpace(x)));
            var address = string.Join("\n", new[] { street, place }.Where(x => x.Length > 0));
            var trade = !string.IsNullOrWhiteSpace(s.PartyName) ? s.PartyName : string.Join(" ", new[] { s.FirstName, s.FamilyName }.Where(x => !string.IsNullOrWhiteSpace(x)));
            return new CompanyProfileFields(string.IsNullOrWhiteSpace(trade) ? name : trade, address.Length > 0 ? address : null, s.Phone, s.Email, s.Website, s.TaxOffice, s.Id,
                null, null, null, null, null);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException or InvalidOperationException or UnauthorizedAccessException)
        {
            log.LogWarning("EDM satıcı bilgisi öneri için okunamadı ({Type}).", ex.GetType().Name);
            return new CompanyProfileFields(name, null, null, null, null, null, null, null, null, null, null, null);
        }
    }

    // ---------- okuma ----------

    /// <summary>Ayarlar sayfası: kayıtlı alanlar (ya da öneri), logo (data URL; CSP img-src data:), kim / ne zaman.</summary>
    public object Get()
    {
        var saved = store.GetCompanyProfile();
        var fields = saved?.Fields ?? Suggest();
        string? logoUrl = null;
        if (saved?.HasLogo == true && store.GetCompanyLogo() is { } logo)
            logoUrl = $"data:{logo.ContentType};base64,{Convert.ToBase64String(logo.Data)}";
        return new
        {
            Configured = saved is not null && !string.IsNullOrWhiteSpace(saved.Fields.TradeName), Source = saved is null ? "suggested" : "saved",
            Fields = fields, HasLogo = saved?.HasLogo ?? false, LogoDataUrl = logoUrl,
            saved?.UpdatedAt, saved?.UpdatedBy, MaxLogoKb = MaxLogoBytes / 1024,
            Company = new { company.Code, company.Name },
        };
    }

    /// <summary>Çıktı için etkin firma bilgisi + logo baytları.</summary>
    public PrintCompany ResolveForPrint()
    {
        var saved = store.GetCompanyProfile();
        var f = saved?.Fields ?? Suggest();
        var logo = saved?.HasLogo == true ? store.GetCompanyLogo()?.Data : null;
        return new PrintCompany(f.TradeName, f.Address, f.Phone, f.Email, f.Website, f.TaxOffice, f.TaxNumber, f.Mersis, f.BankInfo, f.PaymentTerms, f.DeliveryTerms, f.ValidityTerms, logo);
    }

    // ---------- yazma ----------

    private static string? Norm(string? s, int max, List<string> errors, string label, int maxLines = 1)
    {
        if (string.IsNullOrWhiteSpace(s)) return null;
        var t = new string(s.Replace("\r", "").Where(c => c == '\n' || !char.IsControl(c)).ToArray());
        var lines = t.Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0).ToList();
        if (lines.Count > maxLines) { errors.Add($"{label}: en çok {maxLines} satır olabilir."); return null; }
        t = string.Join("\n", lines);
        if (t.Length > max) { errors.Add($"{label}: en çok {max} karakter olabilir."); return null; }
        return t.Length == 0 ? null : t;
    }

    public object Save(CompanyProfileInput i, string user, string? ip)
    {
        var errors = new List<string>();
        var f = new CompanyProfileFields(
            Norm(i.TradeName, 150, errors, "Unvan"), Norm(i.Address, 300, errors, "Adres", 4), Norm(i.Phone, 40, errors, "Telefon"), Norm(i.Email, 254, errors, "E-posta"),
            Norm(i.Website, 120, errors, "Web sitesi"), Norm(i.TaxOffice, 80, errors, "Vergi dairesi"), Norm(i.TaxNumber, 20, errors, "Vergi no"), Norm(i.Mersis, 25, errors, "MERSİS"),
            Norm(i.BankInfo, 600, errors, "Banka / IBAN", 6), Norm(i.PaymentTerms, 600, errors, "Ödeme koşulları", 8), Norm(i.DeliveryTerms, 600, errors, "Teslimat koşulları", 8),
            Norm(i.ValidityTerms, 600, errors, "Teklif geçerlilik şartları", 8));
        if (errors.Count == 0)
        {
            if (f.Email is not null && !EmailPattern().IsMatch(f.Email)) errors.Add("E-posta adresi geçerli görünmüyor.");
            if (f.Website is not null && (f.Website.Contains(' ') || !f.Website.Contains('.'))) errors.Add("Web sitesi geçerli görünmüyor (örn. www.firma.com.tr).");
            if (f.TaxNumber is not null && (!f.TaxNumber.All(char.IsAsciiDigit) || f.TaxNumber.Length is not (10 or 11))) errors.Add("Vergi no 10 haneli VKN ya da 11 haneli TCKN olmalı.");
            if (f.Mersis is { } ms && (ms.Replace(" ", "").Length != 16 || !ms.Replace(" ", "").All(char.IsAsciiDigit))) errors.Add("MERSİS no 16 haneli olmalı.");
            if (f.BankInfo is not null)
                foreach (Match m in IbanPattern().Matches(f.BankInfo))
                    if (!EdmLocalConfig.IsValidTrIban(Regex.Replace(m.Value, @"\s", "").ToUpperInvariant())) errors.Add($"IBAN geçersiz görünüyor (kontrol hanesi tutmuyor): {m.Value}");
            if (f.TradeName is null) errors.Add("Unvan boş olamaz (çıktının başlığında görünür).");
        }
        if (errors.Count > 0) return Fail("VALIDATION_ERROR", errors.ToArray());
        store.SaveCompanyProfile(f, user);
        users.Audit(user, "company_profile_save", "OK", company.Code, ip);
        log.LogInformation("Şirket profili kaydedildi: {User} ({Company})", user, company.Code);
        return Get();
    }

    private static byte[]? Decode(string? data)
    {
        if (string.IsNullOrWhiteSpace(data)) return null;
        var b64 = data.Trim();
        var comma = b64.IndexOf(',');
        if (b64.StartsWith("data:", StringComparison.OrdinalIgnoreCase) && comma > 0) b64 = b64[(comma + 1)..];
        try { return Convert.FromBase64String(b64); } catch (FormatException) { return null; }
    }

    /// <summary>Logo: PNG / JPEG, en çok 512 KB, 16–4000 piksel; çizilebildiği yüklemede denenir (yoksa PDF'te sürpriz olmasın).</summary>
    public object SetLogo(CompanyLogoInput i, string user, string? ip)
    {
        var bytes = Decode(i.DataBase64);
        if (bytes is null || bytes.Length == 0) return Fail("VALIDATION_ERROR", "Logo dosyası okunamadı. PNG ya da JPEG seçin.");
        if (bytes.Length > MaxLogoBytes) return Fail("VALIDATION_ERROR", $"Logo en çok {MaxLogoBytes / 1024} KB olabilir (seçilen: {bytes.Length / 1024} KB). Daha küçük bir dosya seçin.");
        var type = bytes.Length > 8 && bytes[0] == 0x89 && bytes[1] == 0x50 && bytes[2] == 0x4E && bytes[3] == 0x47 ? "image/png"
            : bytes.Length > 3 && bytes[0] == 0xFF && bytes[1] == 0xD8 && bytes[2] == 0xFF ? "image/jpeg" : null;
        if (type is null) return Fail("VALIDATION_ERROR", "Logo PNG ya da JPEG olmalı.");
        PdfFonts.EnsureRegistered();
        if (PdfFonts.ProbeImage(bytes) is not { } size) return Fail("VALIDATION_ERROR", "Logo okunamadı; dosya bozuk ya da desteklenmeyen bir PNG / JPEG türü. Resmi bir görsel programında yeniden kaydedip deneyin.");
        if (size.Width < MinLogoSide || size.Height < MinLogoSide || size.Width > MaxLogoSide || size.Height > MaxLogoSide)
            return Fail("VALIDATION_ERROR", $"Logo boyutu {MinLogoSide}–{MaxLogoSide} piksel arasında olmalı (seçilen: {size.Width}×{size.Height}).");
        store.SetCompanyLogo(bytes, type, user);
        users.Audit(user, "company_logo_set", "OK", company.Code, ip, $"{type} {bytes.Length / 1024} KB {size.Width}x{size.Height}");
        return Get();
    }

    public object ClearLogo(string user, string? ip)
    {
        var removed = store.ClearCompanyLogo(user);
        if (removed) users.Audit(user, "company_logo_delete", "OK", company.Code, ip);
        return Get();
    }
}
