using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Tests;

/// <summary>Cari pasife alma kuralları (veritabanı yok): hangi durumdan geçilir, WOLVOX'a hangi alanlar yazılır.</summary>
public class CustomerStatusTests
{
    [Theory]
    [InlineData(1, false, true)]
    [InlineData(null, false, true)]
    [InlineData(0, true, true)]
    [InlineData(0, false, false)]     // zaten pasif
    [InlineData(1, true, false)]      // zaten aktif
    [InlineData(null, true, false)]
    [InlineData(2, false, false)]     // bilinmeyen durum: dokunulmaz
    [InlineData(2, true, false)]
    public void Gecis_YalnizAktifPasifArasinda(int? current, bool makeActive, bool allowed) =>
        Assert.Equal(allowed, CustomerStatusUpdater.Refusal(current, makeActive) is null);

    private static string[] Written(bool makeActive) =>
        Regex.Matches(CustomerStatusUpdater.UpdateSql(makeActive).Split(" WHERE ")[0], @"(\w+) =").Select(m => m.Groups[1].Value).ToArray();

    [Fact]
    public void Yazim_YalnizDurumVeDegistirmeAlanlari_TekKart_SilmeYok()
    {
        Assert.Equal(new[] { "AKTIF", "PASIFLIK_TARIHI", "DEGISTIREN", "DEGISTIRME_TARIHI" }, Written(false));
        Assert.Equal(new[] { "AKTIF", "DEGISTIREN", "DEGISTIRME_TARIHI" }, Written(true));   // pasiflik tarihi WOLVOX'taki gibi kalır
        foreach (var sql in new[] { CustomerStatusUpdater.UpdateSql(false), CustomerStatusUpdater.UpdateSql(true) })
        {
            Assert.StartsWith("UPDATE CARI SET ", sql);
            Assert.EndsWith(" WHERE BLKODU = @id", sql);
            Assert.DoesNotContain("DELETE", sql, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("SILINDI", sql, StringComparison.OrdinalIgnoreCase);
        }
    }

    [Fact]
    public void Bakiye_BorcEksiAlacak()
    {
        var s = new CustomerStatus(1, "K", "Ad", 1, null, 100.005m, 40m);
        Assert.Equal(60.01m, s.Balance);
        Assert.True((s with { Debit = 0m }).Balance < 0);
    }
}
