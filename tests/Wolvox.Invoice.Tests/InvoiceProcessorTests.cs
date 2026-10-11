using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Processing;
using static Wolvox.Invoice.Tests.TestData;

namespace Wolvox.Invoice.Tests;

public sealed class InvoiceProcessorTests : IDisposable
{
    private readonly SubmissionStore _store = SubmissionStore.OpenInMemory();
    private readonly FakeCustomerLookup _customers = new();
    private readonly FakeStockLookup _stocks = new();

    private InvoiceProcessor Processor(bool autoInvoice = false) =>
        new(new IntegrationOptions { AutoInvoice = autoInvoice }, _store, _customers, _stocks, () => new DateOnly(2026, 9, 29));

    public void Dispose() => _store.Dispose();

    [Fact]
    public async Task BasariliAkis_OnayBekler()
    {
        var req = Request();
        req.Totals = new SourceTotals { GrandTotal = 120m };
        var r = await Processor().ProcessAsync(req);

        Assert.Equal(InvoiceStatus.ApprovalRequired, r.Status);
        Assert.Null(r.ErrorCode);
        Assert.Equal(120m, r.Calculation!.GrandTotal);
        Assert.Equal(7197, r.Customer!.Id);
        Assert.Equal(InvoiceStatus.ApprovalRequired, _store.Get("TEST-0001")!.Status);
        Assert.Contains(_store.GetAudit("TEST-0001"), a => a.Step == "complete");
    }

    [Fact]
    public async Task AyniExternalIdFarkliIcerik_DuplicateRequest()
    {
        var p = Processor();
        await p.ProcessAsync(Request("ORDER-1"));
        var second = await p.ProcessAsync(Request("ORDER-1", Item(price: 200)));

        Assert.Equal(InvoiceStatus.ApprovalRequired, second.Status); // mevcut kaydın durumu
        Assert.Equal(ErrorCodes.DuplicateRequest, second.ErrorCode);
        // İlk kaydın durumu bozulmamalı
        Assert.Equal(InvoiceStatus.ApprovalRequired, _store.Get("ORDER-1")!.Status);
    }

    [Fact]
    public async Task AyniExternalIdAyniIcerik_MevcutDurumDoner()
    {
        var p = Processor();
        await p.ProcessAsync(Request("ORDER-1B"));
        var again = await p.ProcessAsync(Request("ORDER-1B"));

        Assert.True(again.Replayed);
        Assert.Null(again.ErrorCode);
        Assert.Equal(InvoiceStatus.ApprovalRequired, again.Status);
    }

    [Fact]
    public async Task Revizyon_YazilmamisKayitYenidenIslenir()
    {
        var p = Processor();
        await p.ProcessAsync(Request("REV-1"));
        var rev = await p.ProcessAsync(Request("REV-1", Item(price: 200)), ProcessMode.Revise);

        Assert.Equal(InvoiceStatus.ApprovalRequired, rev.Status);
        Assert.Equal(240m, rev.Calculation!.GrandTotal);
        Assert.Contains("200", _store.GetRequestJson("REV-1"));
    }

    [Fact]
    public async Task Revizyon_WolvoxaYazilmisKaydaYapilamaz()
    {
        var p = Processor();
        await p.ProcessAsync(Request("REV-2"));
        _store.MarkCreated("REV-2", 99999, "008999");
        var rev = await p.ProcessAsync(Request("REV-2", Item(price: 200)), ProcessMode.Revise);

        Assert.Equal(ErrorCodes.RevisionNotAllowed, rev.ErrorCode);
        Assert.Equal(InvoiceStatus.Created, _store.Get("REV-2")!.Status);
    }

    [Fact]
    public async Task Revizyon_BilinmeyenKayit()
    {
        var rev = await Processor().ProcessAsync(Request("YOK-1"), ProcessMode.Revise);
        Assert.Equal(ErrorCodes.NotFound, rev.ErrorCode);
    }

    [Fact]
    public void Iptal_YalnizcaYazilmamisKayit()
    {
        _store.TryReserve("CAN-1", "h");
        _store.UpdateStatus("CAN-1", InvoiceStatus.ApprovalRequired);
        Assert.True(_store.TryTransition("CAN-1", InvoiceStatus.Cancelled, InvoiceStatus.ApprovalRequired, InvoiceStatus.Ready));
        Assert.False(_store.TryTransition("CAN-1", InvoiceStatus.Cancelled, InvoiceStatus.ApprovalRequired, InvoiceStatus.Ready));
    }

    [Fact]
    public async Task BasarisizOlanTekrarDenenebilir()
    {
        var p = Processor();
        var first = await p.ProcessAsync(Request("ORDER-2", Item(code: "YOK")));
        Assert.Equal(ErrorCodes.StockNotFound, first.ErrorCode);

        var retry = await p.ProcessAsync(Request("ORDER-2"));
        Assert.Equal(InvoiceStatus.ApprovalRequired, retry.Status);
    }

    [Fact]
    public async Task YanlisToplam_TotalMismatch()
    {
        var req = Request();
        req.Totals = new SourceTotals { GrandTotal = 119.99m };
        var r = await Processor().ProcessAsync(req);
        Assert.Equal(ErrorCodes.TotalMismatch, r.ErrorCode);
        Assert.Equal(InvoiceStatus.Failed, _store.Get("TEST-0001")!.Status);
    }

    [Fact]
    public async Task CariBulunamadi()
    {
        var req = Request();
        req.Customer.Code = "YOK";
        var r = await Processor().ProcessAsync(req);
        Assert.Equal(ErrorCodes.CustomerNotFound, r.ErrorCode);
    }

    [Fact]
    public async Task StokBulunamadi_FaturaOlusmaz()
    {
        var r = await Processor().ProcessAsync(Request(items: Item(code: "YOK")));
        Assert.Equal(ErrorCodes.StockNotFound, r.ErrorCode);
        Assert.Null(r.Calculation);
    }

    [Fact]
    public async Task DogrulamaHatasi_DepoyaYazilmaz()
    {
        var r = await Processor().ProcessAsync(Request(items: Item(vat: 18)));
        Assert.Equal(ErrorCodes.ValidationError, r.ErrorCode);
        Assert.Null(_store.Get("TEST-0001"));
    }

    [Fact]
    public async Task WolvoxErisilemez()
    {
        _customers.Throw = new TimeoutException("bağlantı zaman aşımı");
        var r = await Processor().ProcessAsync(Request());
        Assert.Equal(ErrorCodes.WolvoxUnavailable, r.ErrorCode);
        Assert.Equal(InvoiceStatus.Failed, _store.Get("TEST-0001")!.Status);
    }

    [Fact]
    public async Task DepoErisilemez()
    {
        var store = SubmissionStore.OpenInMemory();
        store.Dispose();
        var p = new InvoiceProcessor(new IntegrationOptions(), store, _customers, _stocks);
        var r = await p.ProcessAsync(Request());
        Assert.Equal(ErrorCodes.DbUnavailable, r.ErrorCode);
    }

    [Fact]
    public async Task ParaHassasiyeti_SirketAyarindanGelir()
    {
        // 007: AYAR.PARA_HASSASIYETI=2 → KDV grubu 2 haneye; 001: 4 hane
        var req = Request(items: Item(price: 33.3333m));
        var two = await new InvoiceProcessor(new IntegrationOptions(), _store, _customers, _stocks, () => new DateOnly(2026, 9, 29), moneyPrecision: 2)
            .ProcessAsync(req);
        Assert.Equal(2, two.Calculation!.Precision);

        var four = await new InvoiceProcessor(new IntegrationOptions(), _store, _customers, _stocks, () => new DateOnly(2026, 9, 29))
            .ProcessAsync(Request("TEST-0002", Item(price: 33.3333m)));
        Assert.Equal(4, four.Calculation!.Precision);
    }

    [Fact]
    public async Task AutoInvoiceAcikOlsaBileYazimYapilmaz()
    {
        var r = await Processor(autoInvoice: true).ProcessAsync(Request());
        Assert.Equal(InvoiceStatus.Ready, r.Status);
        Assert.Contains(r.Warnings, w => w.Contains("yazma katmanı"));
    }

    [Fact]
    public async Task CariKartindaIskontoVarsa_AutoInvoiceAcikOlsaBileOnayaDuser()
    {
        _customers.Records.Clear();
        _customers.Records.Add(TestCustomer with { HasCardDiscount = true });
        var r = await Processor(autoInvoice: true).ProcessAsync(Request());
        Assert.Equal(InvoiceStatus.ApprovalRequired, r.Status);
        Assert.Contains(r.Warnings, w => w.Contains("Cari kartında iskonto"));
        Assert.Equal(120m, r.Calculation!.GrandTotal); // kart iskontosu uygulanmadı
    }

    [Fact]
    public async Task EsZamanliAyniExternalId_SadeceBiriKabulEdilir()
    {
        var p = Processor();
        var results = await Task.WhenAll(Enumerable.Range(0, 10).Select(_ => Task.Run(() => p.ProcessAsync(Request("RACE-1")))));
        // Yalnızca biri işlenir; diğer 9'u aynı içerik olduğu için "replay" döner (yeni işlem yok)
        Assert.Equal(1, results.Count(r => !r.Replayed && r.Status == InvoiceStatus.ApprovalRequired));
        Assert.Equal(9, results.Count(r => r.Replayed));
    }
}

public class InvoiceJsonTests
{
    [Fact]
    public void SnakeCaseIstekOkunur()
    {
        const string json = """
            {
              "external_id": "PRODOS-WEB-928392",
              "customer": { "code": "PBE1624", "tax_number": "", "name": "TEST CARI" },
              "invoice": { "type": "SALE", "currency": "TRY", "invoice_date": "2026-09-29", "discount_rate": 10 },
              "items": [ { "stock_code": "ST06042", "quantity": 1, "unit": "ADET", "unit_price": 100.00, "vat_rate": 20, "discount_rate": 0 } ],
              "totals": { "grand_total": 108.00 }
            }
            """;
        var r = InvoiceJson.Deserialize(json);
        Assert.Equal("PRODOS-WEB-928392", r.ExternalId);
        Assert.Equal(new DateOnly(2026, 9, 29), r.Invoice.InvoiceDate);
        Assert.Equal(10m, r.Invoice.DiscountRate);
        Assert.Equal(100.00m, r.Items[0].UnitPrice);
        Assert.Equal(108.00m, r.Totals!.GrandTotal);
    }

    [Fact]
    public void BilinmeyenAlanReddedilir()
    {
        const string json = """{ "external_id": "X", "invoice": { "type": "SALE", "yeni_alan": 1 }, "items": [] }""";
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => InvoiceJson.Deserialize(json));
    }

    [Fact]
    public void TutarStringOlarakGelirseReddedilir()
    {
        const string json = """{ "external_id": "X", "items": [ { "stock_code": "A", "quantity": 1, "unit_price": "100" } ] }""";
        Assert.ThrowsAny<System.Text.Json.JsonException>(() => InvoiceJson.Deserialize(json));
    }
}
