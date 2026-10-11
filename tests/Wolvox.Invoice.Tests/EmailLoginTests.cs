using Wolvox.Invoice.Core.Auth;

namespace Wolvox.Invoice.Tests;

/// <summary>E-posta ile giriş kodu: .NET web-user email (PHP Mailer::normalizeEmail / mask ile uyumlu).</summary>
public class EmailLoginTests
{
    [Theory]
    [InlineData("  Ad.Soyad@Firma.COM ", "ad.soyad@firma.com")]
    [InlineData("fatura@prodos.com.tr", "fatura@prodos.com.tr")]
    [InlineData("yok", null)]
    [InlineData("a b@c.com", null)]
    [InlineData("a@b", null)]
    [InlineData("a@@b.com", null)]
    [InlineData("<a@b.com>", null)]
    public void Normalize(string raw, string? expected) => Assert.Equal(expected, WebUserStore.NormalizeEmail(raw));

    [Fact]
    public void Maske() =>
        Assert.Equal(("e***h@p***s.com.tr", "a*@x*.io"), (WebUserStore.MaskEmail("emrullah@prodos.com.tr"), WebUserStore.MaskEmail("ab@x.io")));

    [Fact]
    public void AdresTanimla_Kaldir()
    {
        var path = Path.Combine(Path.GetTempPath(), "kf-email-" + Guid.NewGuid().ToString("N") + ".db");
        try
        {
            using (var store = WebUserStore.OpenFile(path))
            {
                store.Create("muhasebe", null, "Uzun-ve-guclu-sifre-42", null);
                Assert.Throws<ArgumentException>(() => store.SetEmail("muhasebe", "yok"));
                store.SetEmail("muhasebe", "Muhasebe@Firma.com");
                Assert.Equal("muhasebe@firma.com", store.Email("muhasebe"));
                store.SetEmail("muhasebe", null);
                Assert.Null(store.Email("muhasebe"));
            }
        }
        finally
        {
            Microsoft.Data.Sqlite.SqliteConnection.ClearAllPools();
            foreach (var f in new[] { path, path + "-wal", path + "-shm" }) if (File.Exists(f)) File.Delete(f);
        }
    }
}
