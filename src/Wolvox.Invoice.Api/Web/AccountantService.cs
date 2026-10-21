using System.Text.RegularExpressions;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Cards;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api.Web;

/// <summary>Arayüzün gönderdiği mali müşavir bilgisi. <see cref="GibPassword"/> boş/null ise kayıtlı parola korunur.</summary>
public sealed class AccountantInput
{
    public string? Vkn { get; set; }
    public string? FullName { get; set; }
    public string? Phone { get; set; }
    public string? Email { get; set; }
    public string? GibUser { get; set; }
    public string? GibPassword { get; set; }
    public bool OtherIntegrator { get; set; }
    public bool EArsiv { get; set; }
    public bool ESmm { get; set; }
    public bool EMm { get; set; }
    public bool EOkc { get; set; }
}

/// <summary>
/// Şirketin mali müşavir (GİB) bilgisi: GİB'den gelen e-Arşiv / e-SMM / e-MM / e-ÖKC belgelerini çekmek için kullanılacak kimlik ve seçenekler.
/// Şirket başına ayrı depoda (001 ve 007 ayrı) tutulur; GİB parolası AES-GCM ile şifreli yazılır ve hiçbir yanıtta dönmez
/// (yalnızca "kayıtlı" bilgisi). Bu servis GİB'e bağlanmaz; yalnızca ayarı saklar.
/// </summary>
public sealed partial class AccountantService(SubmissionStore store, WebUserStore users, ILogger<AccountantService> log)
{
    private readonly SecretBox _box = new(store.SecretKeyPath);

    [GeneratedRegex(@"^\d{10,11}$")] private static partial Regex TaxNo();

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    public object Get()
    {
        var a = store.GetAccountant();
        return a is null
            ? new { Configured = false, PasswordSet = false, OtherIntegrator = true, EArsiv = true, ESmm = true, EMm = true, EOkc = true }
            : (object)new
            {
                Configured = true, a.Vkn, a.FullName, a.Phone, a.Email, a.GibUser,
                PasswordSet = !string.IsNullOrEmpty(a.GibPasswordEncrypted) && _box.Decrypt(a.GibPasswordEncrypted) is not null,
                a.OtherIntegrator, a.EArsiv, a.ESmm, a.EMm, a.EOkc, a.UpdatedAt, a.UpdatedBy,
            };
    }

    /// <summary>Doğrulama hataları; boşsa geçerli. İlk kayıtta parola zorunlu, sonrakinde boş bırakılırsa eskisi korunur.</summary>
    public static List<string> Validate(AccountantInput i, bool hasPassword)
    {
        var e = new List<string>();
        if (!TaxNo().IsMatch((i.Vkn ?? "").Trim())) e.Add("Mali müşavir VKN/TCKN 10 ya da 11 haneli olmalı.");
        var name = (i.FullName ?? "").Trim();
        if (name.Length < 2 || name.Length > 100 || name.Any(char.IsControl)) e.Add("Mali müşavir adı soyadı 2–100 karakter olmalı.");
        if (!string.IsNullOrWhiteSpace(i.Phone) && CardValidator.PhoneOrNull(i.Phone) is null) e.Add("Telefon numarası geçersiz.");
        if (!string.IsNullOrWhiteSpace(i.Email) && CardValidator.EmailOrNull(i.Email) is null) e.Add("E-posta adresi geçersiz.");
        var user = (i.GibUser ?? "").Trim();
        if (user.Length is < 3 or > 64 || user.Any(c => char.IsControl(c) || char.IsWhiteSpace(c))) e.Add("GİB kullanıcı kodu 3–64 karakter olmalı, boşluk içeremez.");
        var pw = i.GibPassword ?? "";
        if (pw.Length == 0 && !hasPassword) e.Add("GİB parolası gerekli.");
        else if (pw.Length > 0 && (pw.Length is < 4 or > 128 || pw.Any(char.IsControl))) e.Add("GİB parolası 4–128 karakter olmalı.");
        return e;
    }

    /// <summary>Kaydeder; hata varsa <see cref="InvoiceResponse"/> (VALIDATION_ERROR), yoksa güncel görünüm.</summary>
    public object Save(AccountantInput i, string user, string? ip)
    {
        var existing = store.GetAccountant();
        var hasPassword = existing?.GibPasswordEncrypted is { Length: > 0 } && _box.Decrypt(existing.GibPasswordEncrypted) is not null;
        var errors = Validate(i, hasPassword);
        if (errors.Count > 0) return Fail("VALIDATION_ERROR", errors.ToArray());
        string? enc = existing?.GibPasswordEncrypted;
        if (!string.IsNullOrEmpty(i.GibPassword)) enc = _box.Encrypt(i.GibPassword);
        else if (!hasPassword) enc = null;
        store.SaveAccountant(new AccountantRecord(
            i.Vkn!.Trim(), i.FullName!.Trim(), CardValidator.PhoneOrNull(i.Phone) ?? "", CardValidator.EmailOrNull(i.Email) ?? "", i.GibUser!.Trim(), enc,
            i.OtherIntegrator, i.EArsiv, i.ESmm, i.EMm, i.EOkc, DateTimeOffset.Now, user));
        // Değerler (parola, kod, VKN) kayda yazılmaz; yalnızca ne değiştiği
        users.Audit(user, "accountant_save", "OK", null, ip, string.IsNullOrEmpty(i.GibPassword) ? "parola korundu" : "parola yenilendi");
        log.LogInformation("Mali müşavir bilgisi kaydedildi: {User}", user);
        return Get();
    }

    /// <summary>Kaydı (şifreli parola dahil) siler.</summary>
    public object Delete(string user, string? ip)
    {
        store.DeleteAccountant();
        users.Audit(user, "accountant_delete", "OK", null, ip);
        return Get();
    }

    /// <summary>GİB'e bağlanacak iş için çözülmüş kimlik (yalnızca sunucu içi; hiçbir uç döndürmez). Parola çözülemezse null.</summary>
    public (string User, string Password, AccountantRecord Record)? Credentials()
    {
        var a = store.GetAccountant();
        if (a?.GibPasswordEncrypted is null || _box.Decrypt(a.GibPasswordEncrypted) is not { } pw) return null;
        return (a.GibUser, pw, a);
    }
}
