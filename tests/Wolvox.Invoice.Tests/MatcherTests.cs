using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Stock;
using static Wolvox.Invoice.Tests.TestData;

namespace Wolvox.Invoice.Tests;

public class CustomerMatcherTests
{
    private readonly FakeCustomerLookup _lookup = new();
    private CustomerMatcher Matcher => new(_lookup);

    [Fact]
    public async Task KodIleBulunur()
    {
        var r = await Matcher.MatchAsync(new CustomerInfo { Code = "PBE1624" });
        Assert.True(r.Success);
        Assert.Equal(7197, r.Customer!.Id);
        Assert.Equal("code", r.MatchedBy);
    }

    [Fact]
    public async Task VknOnceliklidir()
    {
        _lookup.Records.Add(new CustomerRecord(1, "FIRMA1", "Firma", ValidVkn, null, 1));
        var r = await Matcher.MatchAsync(new CustomerInfo { TaxNumber = ValidVkn, Code = "FIRMA1" });
        Assert.True(r.Success);
        Assert.Equal("tax_number", r.MatchedBy);
    }

    [Fact]
    public async Task TcknVergiNoAlanindaDaAranir()
    {
        _lookup.Records.Clear();
        _lookup.Records.Add(new CustomerRecord(5, "SAHIS1", "Şahıs", ValidTckn, null, 2));
        var r = await Matcher.MatchAsync(new CustomerInfo { TcNumber = ValidTckn });
        Assert.True(r.Success);
    }

    [Fact]
    public async Task Bulunamadi()
    {
        var r = await Matcher.MatchAsync(new CustomerInfo { Code = "YOK" });
        Assert.Equal(ErrorCodes.CustomerNotFound, r.ErrorCode);
    }

    [Fact]
    public async Task AyniVknIleIkiCari_DuplicateCustomer()
    {
        _lookup.Records.Add(new CustomerRecord(1, "A", "A", ValidVkn, null, 1));
        _lookup.Records.Add(new CustomerRecord(2, "B", "B", ValidVkn, null, 1));
        var r = await Matcher.MatchAsync(new CustomerInfo { TaxNumber = ValidVkn });
        Assert.Equal(ErrorCodes.DuplicateCustomer, r.ErrorCode);
        Assert.Null(r.Customer);
    }

    [Fact]
    public async Task VknIleBulunanCarininKoduFarkliysa_Mismatch()
    {
        _lookup.Records.Add(new CustomerRecord(1, "FIRMA1", "Firma", ValidVkn, null, 1));
        var r = await Matcher.MatchAsync(new CustomerInfo { TaxNumber = ValidVkn, Code = "BASKA" });
        Assert.Equal(ErrorCodes.CustomerMismatch, r.ErrorCode);
    }
}

public class StockMatcherTests
{
    private readonly FakeStockLookup _lookup = new();

    [Fact]
    public async Task Bulunur()
    {
        var r = await new StockMatcher(_lookup).MatchAsync(new[] { Item() });
        Assert.True(r.Success);
        Assert.Empty(r.Warnings);
    }

    [Fact]
    public async Task Bulunamadi()
    {
        var r = await new StockMatcher(_lookup).MatchAsync(new[] { Item(), Item(code: "YOK-1") });
        Assert.False(r.Success);
        Assert.Equal(new[] { "YOK-1" }, r.MissingCodes);
    }

    [Fact]
    public async Task PasifStokKabulEdilmez()
    {
        _lookup.Records["PASIF"] = new StockRecord(9, "PASIF", "Pasif", "ADET", 20m, false);
        var r = await new StockMatcher(_lookup).MatchAsync(new[] { Item(code: "PASIF") });
        Assert.False(r.Success);
        Assert.Equal(new[] { "PASIF" }, r.InactiveCodes);
    }

    [Fact]
    public async Task FarkliKdv_UyariVerirAmaEngellemez()
    {
        var r = await new StockMatcher(_lookup).MatchAsync(new[] { Item(vat: 10) });
        Assert.True(r.Success);
        Assert.Single(r.Warnings);
    }
}
