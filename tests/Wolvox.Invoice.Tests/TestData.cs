using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Stock;

namespace Wolvox.Invoice.Tests;

internal static class TestData
{
    // Kontrol hanesi geçerli, sentetik kimlikler (gerçek kişi/firma değil).
    public const string ValidTckn = "10000000146";
    public const string ValidVkn = "1234567890";

    public static InvoiceRequest Request(string externalId = "TEST-0001", params InvoiceItem[] items) => new()
    {
        ExternalId = externalId,
        Customer = new CustomerInfo { Code = "PBE1624", Name = "TEST CARI" },
        Invoice = new InvoiceHeader { Type = "SALE", Currency = "TRY" },
        Items = items.Length > 0 ? items.ToList() : new() { Item() },
    };

    public static InvoiceItem Item(string code = "ST06042", decimal qty = 1, decimal price = 100, decimal vat = 20, decimal disc = 0) =>
        new() { StockCode = code, Quantity = qty, UnitPrice = price, VatRate = vat, DiscountRate = disc, Unit = "ADET" };

    public static CustomerRecord TestCustomer => new(7197, "PBE1624", "TEST_CARI", "11111111111", "11111111111", 2);
    public static StockRecord TestStock => new(12007, "ST06042", "TEST-STOK", "ADET", 20m, true);
}

internal sealed class FakeCustomerLookup : ICustomerLookup
{
    public List<CustomerRecord> Records { get; } = new() { TestData.TestCustomer };
    public Exception? Throw { get; set; }

    public Task<IReadOnlyList<CustomerRecord>> FindByTaxNumberAsync(string vkn, CancellationToken ct = default) =>
        Find(r => r.TaxNumber == vkn);

    public Task<IReadOnlyList<CustomerRecord>> FindByTcNumberAsync(string tckn, CancellationToken ct = default) =>
        Find(r => r.TcNumber == tckn || r.TaxNumber == tckn);

    public Task<IReadOnlyList<CustomerRecord>> FindByCodeAsync(string code, CancellationToken ct = default) =>
        Find(r => r.Code == code);

    private Task<IReadOnlyList<CustomerRecord>> Find(Func<CustomerRecord, bool> pred)
    {
        if (Throw is not null) throw Throw;
        return Task.FromResult<IReadOnlyList<CustomerRecord>>(Records.Where(pred).ToList());
    }
}

internal sealed class FakeStockLookup : IStockLookup
{
    public Dictionary<string, StockRecord> Records { get; } = new() { [TestData.TestStock.Code] = TestData.TestStock };
    public Exception? Throw { get; set; }

    public Task<IReadOnlyDictionary<string, StockRecord>> FindByCodesAsync(IReadOnlyCollection<string> codes, CancellationToken ct = default)
    {
        if (Throw is not null) throw Throw;
        return Task.FromResult<IReadOnlyDictionary<string, StockRecord>>(
            codes.Where(Records.ContainsKey).ToDictionary(c => c, c => Records[c]));
    }
}
