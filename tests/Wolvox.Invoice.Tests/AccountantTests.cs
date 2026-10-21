using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Tests;

/// <summary>Mali müşavir (GİB) ayarı: şirket başına depo, parola şifreli saklanır ve hiçbir yanıtta dönmez.</summary>
public class AccountantTests : IDisposable
{
    private readonly SubmissionStore _store = SubmissionStore.OpenInMemory();
    private readonly WebUserStore _users = new("Data Source=:memory:");
    private AccountantService Svc() => new(_store, _users, NullLogger<AccountantService>.Instance);

    public void Dispose() { _store.Dispose(); _users.Dispose(); }

    private static AccountantInput Input(string? pw = "gizli-parola-1") => new()
    {
        Vkn = "1234567890", FullName = "Ali Mali Müşavir", Phone = "0532 123 45 67", Email = "ali@ornek.com",
        GibUser = "kullanici01", GibPassword = pw, EArsiv = true, ESmm = true,
    };

    [Fact]
    public void SecretBox_GidisDonus_YanlisAnahtardaCozulemez()
    {
        var box = new SecretBox(null);
        var enc = box.Encrypt("parola-ğüşiöç");
        Assert.StartsWith("v1:", enc);
        Assert.DoesNotContain("parola", enc);
        Assert.Equal("parola-ğüşiöç", box.Decrypt(enc));
        Assert.NotEqual(enc, box.Encrypt("parola-ğüşiöç"));            // her şifrelemede farklı nonce
        Assert.Null(new SecretBox(null).Decrypt(enc));                 // başka anahtar
        Assert.Null(box.Decrypt("v1:bozuk"));
        Assert.Null(box.Decrypt(null));
    }

    [Fact]
    public void SecretBox_AnahtarDosyasiKalicidir()
    {
        var dir = Path.Combine(Path.GetTempPath(), "sb-" + Guid.NewGuid().ToString("N"));
        try
        {
            var path = Path.Combine(dir, "keys", "secret.key");
            var enc = new SecretBox(path).Encrypt("x-1234");
            Assert.Equal(32, File.ReadAllBytes(path).Length);
            Assert.Equal("x-1234", new SecretBox(path).Decrypt(enc));  // yeni örnek aynı dosyayı okur
        }
        finally { if (Directory.Exists(dir)) Directory.Delete(dir, true); }
    }

    [Fact]
    public void Kaydet_ParolaYanittaDonmez_VeSifreliSaklanir()
    {
        var svc = Svc();
        var saved = svc.Save(Input(), "emrullahyz", "127.0.0.1");
        var json = JsonSerializer.Serialize(saved);
        Assert.DoesNotContain("gizli-parola-1", json);
        Assert.DoesNotContain("GibPassword", json);
        Assert.Contains("\"PasswordSet\":true", json);
        var row = _store.GetAccountant()!;
        Assert.NotNull(row.GibPasswordEncrypted);
        Assert.DoesNotContain("gizli-parola-1", row.GibPasswordEncrypted);
        Assert.Equal("kullanici01", svc.Credentials()!.Value.User);
        Assert.Equal("gizli-parola-1", svc.Credentials()!.Value.Password);
    }

    [Fact]
    public void Guncelle_ParolaBosSaVarOlanKorunur_YeniyseYenilenir()
    {
        var svc = Svc();
        svc.Save(Input(), "u", null);
        var changed = Input(pw: null); changed.GibUser = "yeni-kod"; changed.EOkc = true;
        svc.Save(changed, "u", null);
        Assert.Equal(("yeni-kod", "gizli-parola-1"), (svc.Credentials()!.Value.User, svc.Credentials()!.Value.Password));
        svc.Save(Input("baska-parola-2"), "u", null);
        Assert.Equal("baska-parola-2", svc.Credentials()!.Value.Password);
    }

    [Fact]
    public void Dogrulama_ZorunluAlanlarVeBicim()
    {
        Assert.Empty(AccountantService.Validate(Input(), hasPassword: false));
        Assert.Contains(AccountantService.Validate(Input(pw: null), false), e => e.Contains("parolası gerekli"));
        Assert.Empty(AccountantService.Validate(Input(pw: null), hasPassword: true));             // ikinci kayıt: parola korunur
        var bad = new AccountantInput { Vkn = "123", FullName = "A", Phone = "12", Email = "x", GibUser = "a b", GibPassword = "123" };
        Assert.Equal(6, AccountantService.Validate(bad, false).Count);
        // telefon/e-posta isteğe bağlı
        var minimal = Input(); minimal.Phone = null; minimal.Email = null;
        Assert.Empty(AccountantService.Validate(minimal, false));
    }

    [Fact]
    public void Sirketler_BirbirindenAyri_VeSilinebilir()
    {
        using var other = SubmissionStore.OpenInMemory();                   // 007'nin deposu
        var a = new AccountantService(_store, _users, NullLogger<AccountantService>.Instance);
        var b = new AccountantService(other, _users, NullLogger<AccountantService>.Instance);
        a.Save(Input(), "u", null);
        Assert.Contains("\"Configured\":false", JsonSerializer.Serialize(b.Get()));
        Assert.Null(b.Credentials());
        a.Delete("u", null);
        Assert.Null(a.Credentials());
        Assert.Contains("\"Configured\":false", JsonSerializer.Serialize(a.Get()));
    }

    [Fact]
    public void ArayuzGovdesi_SnakeCaseBaglanir_YanitAlanAdlariArayuzleUyumlu()
    {
        // arayüzün (app.js saveAccountant) gönderdiği alan adları; bilinmeyen alan 400 olur (Disallow)
        const string body = """
            {"vkn":"1234567890","full_name":"Ali Mali","phone":null,"email":null,"gib_user":"kod01","gib_password":"p-1234",
             "other_integrator":true,"e_arsiv":true,"e_smm":false,"e_mm":true,"e_okc":false}
            """;
        var i = Wolvox.Invoice.Core.Invoice.InvoiceJson.Options is { } o ? JsonSerializer.Deserialize<AccountantInput>(body, o)! : null!;
        Assert.Equal(("1234567890", "kod01", "p-1234"), (i.Vkn, i.GibUser, i.GibPassword));
        Assert.True(i.OtherIntegrator && i.EArsiv && i.EMm); Assert.False(i.ESmm || i.EOkc);
        Assert.Throws<JsonException>(() => JsonSerializer.Deserialize<AccountantInput>("""{"current_password":"x"}""", Wolvox.Invoice.Core.Invoice.InvoiceJson.Options));

        var svc = Svc();
        svc.Save(i, "u", null);
        var json = Wolvox.Invoice.Core.Invoice.InvoiceJson.Serialize(svc.Get());
        foreach (var k in new[] { "configured", "vkn", "full_name", "phone", "email", "gib_user", "password_set", "other_integrator", "e_arsiv", "e_smm", "e_mm", "e_okc" })
            Assert.Contains($"\"{k}\":", json);
        Assert.DoesNotContain("p-1234", json);
    }

    [Fact]
    public void Varsayilanlar_BesSecenekAcik()
    {
        var json = JsonSerializer.Serialize(Svc().Get());
        foreach (var k in new[] { "OtherIntegrator", "EArsiv", "ESmm", "EMm", "EOkc" }) Assert.Contains($"\"{k}\":true", json);
    }
}
