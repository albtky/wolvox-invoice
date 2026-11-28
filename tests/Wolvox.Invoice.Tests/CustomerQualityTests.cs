using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Core.Customer;

namespace Wolvox.Invoice.Tests;

/// <summary>Cari listesi temizlik süzgeçleri (veritabanı yok; dizin kartlarla doldurulur).</summary>
public class CustomerQualityTests
{
    private const string Vkn = "1234567890";
    private const string Tckn = "10000000146";

    private static IReadOnlySet<string> Tags(string? tax = null, string? tc = null, string? name = "Ad", string? office = "Daire",
        string? address = "Adres", string? city = "İl", string? district = "İlçe", string? phone = "1", string? email = "a@b.c",
        params string[] shared) =>
        CustomerQuality.Tags(new CustomerQualityInput(name, tax, tc, office, address, city, district, phone, email), shared.ToHashSet());

    [Fact]
    public void Numara_Durumlari()
    {
        Assert.Equal(new[] { "none" }, Tags());
        Assert.Equal(new[] { "none" }, Tags(tax: "  ", tc: ""));
        Assert.Equal(new[] { "valid" }, Tags(tax: Vkn));
        Assert.Equal(new[] { "valid" }, Tags(tc: Tckn));
        Assert.Equal(new[] { "valid" }, Tags(tax: Tckn));                    // şahıs TCKN'si VERGI_NO alanında
        Assert.Equal(new[] { "valid" }, Tags(tax: "123", tc: Tckn));         // bir alan geçerliyse düzgün
        Assert.Equal(new[] { "bad" }, Tags(tax: "123"));
        Assert.Equal(new[] { "bad" }, Tags(tax: "123 456 78 90"));
        Assert.Equal(new[] { "bad", "placeholder" }, Tags(tc: "11111111111").Order());
        Assert.Contains("duplicate", Tags(tax: Vkn, shared: Vkn));
    }

    [Fact]
    public void EksikBilgiler()
    {
        Assert.Equal(new[] { "address", "city", "email", "name", "none", "phone" },
            Tags(name: " ", office: null, address: null, city: null, district: "x", phone: "", email: null).Order());
        Assert.Contains("city", Tags(tax: Vkn, district: null));
        Assert.Contains("office", Tags(tax: Vkn, office: " "));
        Assert.Contains("office", Tags(tax: "1111111111", office: null));   // 10 hane: geçersiz olsa da vergi dairesi aranır
        Assert.DoesNotContain("office", Tags(tc: Tckn, office: null));
        Assert.DoesNotContain("office", Tags(office: null));
    }

    [Fact]
    public void MukerrerNumara_AlanlarArasi_YalnizGecerliNumara()
    {
        var shared = CustomerQuality.SharedNumbers(new (string?, string?)[]
        {
            (Vkn, null), (null, $" {Vkn} "), (Tckn, Tckn), (null, "11111111111"), ("11111111111", null), ("555", null), (null, "555"), (null, null),
        });
        Assert.Equal(new[] { Vkn }, shared);   // aynı kartta iki alanda aynı numara mükerrer sayılmaz
    }

    [Fact]
    public void Filtre_Ayristirma()
    {
        var f = CustomerFilter.Parse("duplicate", "phone, email,phone,yok");
        Assert.Equal("duplicate", f.Number);
        Assert.Equal(new[] { "phone", "email" }, f.Missing);
        Assert.True(CustomerFilter.Parse("hepsi", "x").IsEmpty);
        Assert.True(CustomerFilter.Parse(null, null).IsEmpty);
        Assert.True(f.Matches(new HashSet<string> { "duplicate", "phone", "email", "valid" }));
        Assert.False(f.Matches(new HashSet<string> { "duplicate", "phone" }));
    }

    private static WolvoxDirectory.CustomerEntry Card(long id, string name, string? tax = null, string? tc = null, string? phone = null) =>
        new(id, $"K{id}", name, tax, tc, "İl", null, false) { Phone = phone, Address = "a", District = "b", Email = "c", TaxOffice = "d" };

    private static WolvoxDirectory Directory()
    {
        var directory = new WolvoxDirectory(null!, TimeSpan.FromHours(1));
        directory.Prime(new[]
        {
            Card(1, "Beta", tax: Vkn, phone: "1"), Card(2, "", tc: Tckn), Card(3, "Alfa", tax: "555", phone: "1"),
            Card(4, "Zeta", tax: Vkn), Card(5, "Gama", tc: Tckn, phone: "1"), Card(6, "Delta"),
        }, Array.Empty<WolvoxDirectory.StockEntry>());
        return directory;
    }

    [Fact]
    public async Task Liste_SayilarVeSuzgec_AramaIleBirlikte()
    {
        var directory = Directory();
        var all = await directory.ListCustomersAsync(null, 1, 20, null, default);
        Assert.Equal(6, all.Page.Total);
        Assert.Equal((6, 1, 1, 0, 4, 4, 1, 3), (all.Counts["all"],all.Counts["none"], all.Counts["bad"], all.Counts["placeholder"],
            all.Counts["duplicate"], all.Counts["valid"], all.Counts["name"], all.Counts["phone"]));

        var noPhone = await directory.ListCustomersAsync(null, 1, 20, CustomerFilter.Parse(null, "phone"), default);
        Assert.Equal(new long[] { 2, 4, 6 }.Order(), noPhone.Page.Items.Select(c => c.Id).Order());
        Assert.Equal(6, noPhone.Counts["all"]);   // sayılar süzgeçten bağımsız (aramaya göre)
        var both = await directory.ListCustomersAsync(null, 1, 20, CustomerFilter.Parse("valid", "name,phone"), default);
        Assert.Equal(2, Assert.Single(both.Page.Items).Id);

        var searched = await directory.ListCustomersAsync("beta", 1, 20, CustomerFilter.Parse("duplicate", null), default);
        Assert.Equal(1, Assert.Single(searched.Page.Items).Id);   // mükerrerlik tüm kartlara göre, sonuç aramaya göre
        Assert.Equal(1, searched.Counts["all"]);
        Assert.Equal(6, (await directory.ListCustomersAsync(null, 1, 20)).Total);
    }

    [Fact]
    public async Task Liste_MukerrerSuzgeci_AyniNumaralariYanYanaDizer()
    {
        var r = await Directory().ListCustomersAsync(null, 1, 20, CustomerFilter.Parse("duplicate", null), default);
        Assert.Equal(new[] { Tckn, Tckn, Vkn, Vkn }, r.Page.Items.Select(c => c.TaxNumber ?? c.TcNumber));
        Assert.Equal(new long[] { 2, 5, 1, 4 }, r.Page.Items.Select(c => c.Id));   // aynı numara içinde ada göre (boş ad başta)
    }
}
