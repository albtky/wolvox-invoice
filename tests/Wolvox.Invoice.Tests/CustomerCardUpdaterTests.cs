using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Tests;

/// <summary>Cari kartı düzenleme planı (saf fonksiyon): değişen kolonlar, doğrulamalar, firma/kişi ayrımı. WOLVOX'a dokunmaz.</summary>
public class CustomerCardUpdaterTests
{
    private static readonly ExistingCustomer Firma = new(7, "PBE0007", "ACME LTD ŞTİ", null, null, "İZMİT VD", "Eski Mah. 1. Sok.", "KOCAELİ", "İZMİT", "02623334455", "info@acme.com", true);
    private static readonly ExistingCustomer Kisi = new(8, "PBE0008", null, "Ali", "Veli", null, null, "İZMİR", null, null, null, true);

    private static CustomerEdit Same(ExistingCustomer c) => new(c.TradeName, c.FirstName, c.LastName, c.TaxOffice, c.Address, c.City, c.District, c.Phone, c.Email);

    [Fact]
    public void Degisiklik_yoksa_plan_bos()
    {
        var plan = CustomerCardUpdater.Plan(Firma, Same(Firma));
        Assert.False(plan.HasChanges);
        Assert.Empty(plan.Errors);
    }

    [Fact]
    public void Yalnizca_degisen_kolonlar_ve_bosluklar_sadelestirilir()
    {
        var plan = CustomerCardUpdater.Plan(Firma, Same(Firma) with { Address = "  Yeni   Mah.  2. Sok. ", Phone = "0262 111 22 33" });
        Assert.Empty(plan.Errors);
        Assert.Equal(new[] { "ADRESI_1", "TEL1" }, plan.Changes.Select(c => c.Column));
        Assert.Equal("Yeni Mah. 2. Sok.", plan.Changes[0].New);
        Assert.Equal("Eski Mah. 1. Sok.", plan.Changes[0].Old);
    }

    [Fact]
    public void Firmada_unvan_bos_olamaz_ve_unvan_degisince_uyari_verir()
    {
        var bos = CustomerCardUpdater.Plan(Firma, Same(Firma) with { TradeName = "  " });
        Assert.Contains(bos.Errors, e => e.Contains("Ünvan"));
        var yeni = CustomerCardUpdater.Plan(Firma, Same(Firma) with { TradeName = "ACME A.Ş." });
        Assert.Equal("TICARI_UNVANI", Assert.Single(yeni.Changes).Column);
        Assert.NotEmpty(yeni.Warnings);
    }

    [Fact]
    public void Kisi_kartinda_ad_soyad_duzenlenir_unvan_yazilmaz()
    {
        var plan = CustomerCardUpdater.Plan(Kisi, Same(Kisi) with { TradeName = "Bunun etkisi yok", FirstName = "Ahmet", LastName = "Yılmaz" });
        Assert.Equal(new[] { "ADI", "SOYADI" }, plan.Changes.Select(c => c.Column));
        Assert.DoesNotContain(plan.Changes, c => c.Column == "TICARI_UNVANI");
        Assert.Contains(CustomerCardUpdater.Plan(Kisi, Same(Kisi) with { FirstName = "" }).Errors, e => e.Contains("Ad"));
    }

    [Fact]
    public void Alan_bosaltilabilir_ve_uzunluk_ile_bicim_denetlenir()
    {
        var bosalt = CustomerCardUpdater.Plan(Firma, Same(Firma) with { Email = "", Address = null });
        Assert.Equal(new[] { "ADRESI_1", "E_MAIL" }, bosalt.Changes.Select(c => c.Column).OrderBy(x => x));
        Assert.All(bosalt.Changes, c => Assert.Null(c.New));

        Assert.Contains(CustomerCardUpdater.Plan(Firma, Same(Firma) with { City = new string('A', 26) }).Errors, e => e.Contains("25"));
        Assert.Contains(CustomerCardUpdater.Plan(Firma, Same(Firma) with { Email = "gecersiz" }).Errors, e => e.Contains("E-posta"));
        Assert.Contains(CustomerCardUpdater.Plan(Firma, Same(Firma) with { Phone = "abc" }).Errors, e => e.Contains("Telefon"));
    }
}
