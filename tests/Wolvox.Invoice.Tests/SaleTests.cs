using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Partner;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;
using Wolvox.Invoice.Core.Processing;
using Wolvox.Invoice.Core.Stock;

namespace Wolvox.Invoice.Tests;

/// <summary>Satış kapısı (YP ve diğer ürünlerin satışları): sözleşme, alım, cari bekleme, onay / ret, revizyon koruması, şirket seçimi.</summary>
public class SaleTests
{
    private const string Product = "ABN-AYLIK";
    private const string StockCode = "ST06042";   // TestData.TestStock: KDV %20, ADET

    private static SaleRequest Body(int revision = 1, long price = 150_000, long quantity = 2, string company = "001", string record = "ABN-000123") => new()
    {
        ExternalId = $"MYP-{record}-R{revision}",
        Source = "MYP",
        Company = company,
        Customer = new SaleCustomer { TaxId = TestData.ValidVkn, Name = "Örnek A.Ş.", MusteriNo = "PRD-00042" },
        Lines = { new SaleLine { ProductCode = Product, Description = "Mila aylık abonelik", Quantity = quantity, UnitPriceKurus = price, Period = "2026-12-01/2026-12-31" } },
        NetTotalKurus = price * quantity,
        Currency = "TRY",
    };

    private static JsonElement J(UzdResult r) => JsonSerializer.SerializeToElement(r.Body, InvoiceJson.Options);
    private static string? Str(UzdResult r, string name) => J(r).GetProperty(name).GetString();
    private static string? ErrorCode(UzdResult r) => J(r).GetProperty("error").GetProperty("code").GetString();
    private static string? StaffCode(UzdResult r) => J(r).GetProperty("error_code").GetString();

    private sealed class Clock
    {
        public DateTimeOffset Now = new(2026, 12, 15, 12, 0, 0, TimeSpan.FromHours(3));
    }

    /// <summary>Gerçek işlemci + depo; WOLVOX yazımı ve EDM sahte (gerçek veriye dokunmaz).</summary>
    private sealed class FakeBackend(SubmissionStore store) : IUzdBackend
    {
        public readonly FakeCustomerLookup Customers = new()
        {
            Records = { new CustomerRecord(500, "PBE0500", "ORNEK AS", TestData.ValidVkn, null, 2) },
        };
        public readonly FakeStockLookup Stocks = new();
        public UzdCustomerFacts Facts = new("PBE0500", "ORNEK AS", null, false);
        public bool WolvoxDown;
        public bool WriteFails;
        public int Writes;
        public List<(string Code, string Name, bool Active)> Cards = new();

        public Task<CustomerMatchResult> MatchCustomerAsync(CustomerInfo info, CancellationToken ct)
        {
            if (WolvoxDown) throw new InvalidOperationException("wolvox kapalı");
            return new CustomerMatcher(Customers).MatchAsync(info, ct);
        }

        public Task<UzdCustomerFacts> CustomerFactsAsync(long customerId, CancellationToken ct) => Task.FromResult(Facts);
        public Task<IReadOnlyList<(string Code, string Name, bool Active)>> CardsWithNumberAsync(string number, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<(string Code, string Name, bool Active)>>(Cards);
        public Task<StockRecord?> StockAsync(string code, CancellationToken ct) => Task.FromResult(Stocks.Records.GetValueOrDefault(code));
        public SubmissionRecord? Record(string externalId) => store.Get(externalId);

        public Task<ProcessingResult> SubmitAsync(InvoiceRequest request, bool revise, CancellationToken ct) =>
            new InvoiceProcessor(new IntegrationOptions(), store, Customers, Stocks)
                .ProcessAsync(request, revise ? ProcessMode.Revise : ProcessMode.New, ct);

        public Task<IReadOnlyList<string>> PreviewWarningsAsync(InvoiceRequest request, CancellationToken ct) =>
            Task.FromResult<IReadOnlyList<string>>(Array.Empty<string>());

        public async Task<ProcessingResult?> PrepareApprovalAsync(string externalId, decimal? exchangeRate, IReadOnlyList<UzdEditLine>? lines,
            CancellationToken ct)
        {
            var request = InvoiceJson.Deserialize(store.GetRequestJson(externalId)!);
            request.Invoice.ExchangeRate = exchangeRate;
            return await SubmitAsync(request, store.Get(externalId)!.Status != InvoiceStatus.Failed, ct);
        }

        public Task<InvoiceResponse> ApproveAsync(string externalId, Action<IReadOnlyDictionary<int, long>> onLines, CancellationToken ct)
        {
            if (WriteFails)
            {
                store.UpdateStatus(externalId, InvoiceStatus.Failed, ErrorCodes.WolvoxUnavailable);
                return Task.FromResult(new InvoiceResponse
                {
                    ExternalId = externalId, Status = InvoiceStatus.Failed, ErrorCode = ErrorCodes.WolvoxUnavailable, Errors = { "Yazım başarısız" },
                });
            }
            Writes++;
            store.MarkCreated(externalId, 9000 + Writes, "A00000" + Writes);
            return Task.FromResult(new InvoiceResponse { ExternalId = externalId, Status = InvoiceStatus.Created });
        }

        public Task<IReadOnlyDictionary<long, WolvoxWriteContextReader.InvoiceDetail>> ReadInvoicesAsync(IReadOnlyCollection<long> ids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<long, WolvoxWriteContextReader.InvoiceDetail>>(
                ids.ToDictionary(i => i, i => new WolvoxWriteContextReader.InvoiceDetail(
                    new WolvoxWriteContextReader.InvoiceState("A00000" + (i - 9000), 1, null, null, false), new DateOnly(2026, 12, 15), 3000m, 3600m)));

        public Task<IReadOnlyDictionary<long, IReadOnlyList<CariMovement>>> ReadLedgersAsync(IReadOnlyCollection<long> invoiceIds, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<CariMovement>>>(new Dictionary<long, IReadOnlyList<CariMovement>>());

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> EdmStatusesAsync(IReadOnlyCollection<string> uuids, CancellationToken ct) =>
            Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string?>>>(new Dictionary<string, IReadOnlyList<string?>>());
    }

    private sealed class Rig : IDisposable
    {
        public readonly SubmissionStore Store = SubmissionStore.OpenInMemory();
        public readonly FakeBackend Backend;
        public readonly Clock Clock = new();
        public readonly SaleService Service;

        public Rig(string company = "001", bool map = true)
        {
            Backend = new FakeBackend(Store);
            Service = new SaleService(Store, Backend, new IntegrationOptions(), NullLogger<SaleService>.Instance, () => Clock.Now)
            {
                Enabled = true, CompanyCode = company, Admins = new[] { "yonetici" },
            };
            if (map) Store.SatSetMap(Product, StockCode, "yonetici", Clock.Now);
        }

        public Task<UzdResult> Submit(SaleRequest r) => Service.SubmitAsync(r, CancellationToken.None);
        public string Hash(string invoiceId) => Store.SatGet(invoiceId)!.Core.BodyHash;
        public void Dispose() => Store.Dispose();
    }

    private static string Id(SaleRequest r) => SaleContract.InvoiceId(r.ExternalId);

    // ---------- saf kurallar ----------

    [Fact]
    public void Kimlik_BicimKaynakSirket()
    {
        Assert.True(SaleContract.TryParseExternalId("MYP-ABN-000123-R2", out var source, out var revision));
        Assert.Equal(("MYP", 2), (source, revision));
        Assert.Equal("MYP-ABN-000123", SaleContract.BaseId("MYP-ABN-000123-R2"));
        foreach (var bad in new[] { "MYP-ABN-000123", "myp-ABN-1-R1", "MYP--1-R1", "MYP-ABN-1-R0", "MYP-ABN 1-R1" })
            Assert.False(SaleContract.TryParseExternalId(bad, out _, out _));
        Assert.Empty(SaleContract.IdentityProblems(Body(), "MYP"));
        Assert.NotEmpty(SaleContract.IdentityProblems(Body(), "UZD"));   // MYP anahtarı başka kaynak kaydı bırakamaz
        var noCompany = Body();
        noCompany.Company = null;
        Assert.Single(SaleContract.IdentityProblems(noCompany, "MYP"));   // şirket zorunlu
        Assert.Equal("API-SAT-MYP-ABN-000123-R1", Id(Body()));
        Assert.True(SaleContract.IsReserved("api-sat-x"));
        Assert.False(SaleContract.IsReserved("API-UZD-2026-11-0007-S1-R1"));
    }

    [Fact]
    public void IsKurallari_ToplamDovizNumara()
    {
        Assert.Null(SaleContract.BusinessProblems(Body()).Code);
        var total = Body();
        total.NetTotalKurus += 1;
        Assert.Equal(ErrorCodes.TotalMismatch, SaleContract.BusinessProblems(total).Code);
        var usd = Body();
        usd.Currency = "USD";
        Assert.Equal(ErrorCodes.ValidationError, SaleContract.BusinessProblems(usd).Code);
        var tax = Body();
        tax.Customer.TaxId = "1234567891";
        Assert.Equal(ErrorCodes.ValidationError, SaleContract.BusinessProblems(tax).Code);
    }

    [Fact]
    public void FaturaIstegi_KdvHaricFiyatStokKartindanKdv()
    {
        var invoice = SaleContract.ToInvoice(Body(), new[] { new SaleResolvedLine(StockCode, "ADET", 20m) }, "PBE0500");
        var item = Assert.Single(invoice.Items);
        Assert.Equal(1500m, item.UnitPrice);   // kuruş → TL, KDV hariç
        Assert.Equal(20m, item.VatRate);
        Assert.Equal("PBE0500", invoice.Customer.Code);
        Assert.Contains("MYP-ABN-000123-R1", invoice.Invoice.Description);
        Assert.Contains("Müşteri no PRD-00042", invoice.Invoice.Description);
        Assert.Contains("01.12.2026 – 31.12.2026", invoice.Invoice.Description);
    }

    // ---------- alım ----------

    [Fact]
    public async Task Alim_OnayBekler_AyniIstekTekrarlaninca200_FarkliIcerik409()
    {
        using var rig = new Rig();
        var first = await rig.Submit(Body());
        Assert.Equal(201, first.Status);
        Assert.Equal(UzdStates.PendingApproval, Str(first, "status"));
        Assert.Equal("MYP-ABN-000123-R1", Str(first, "external_id"));
        Assert.Equal("001", Str(first, "company"));
        Assert.Equal(JsonValueKind.Null, J(first).GetProperty("invoice").ValueKind);
        Assert.Equal(0, rig.Backend.Writes);   // onaysız yazım yok

        var again = await rig.Submit(Body());
        Assert.Equal(200, again.Status);
        Assert.Equal(UzdStates.PendingApproval, Str(again, "status"));

        var changed = await rig.Submit(Body(price: 160_000));
        Assert.Equal(409, changed.Status);
        Assert.Equal(ErrorCodes.DuplicateRequest, ErrorCode(changed));
    }

    [Fact]
    public async Task Alim_EslenmemisUrun422_EslemeSonrasiAyniKimlikKabul()
    {
        using var rig = new Rig(map: false);
        var first = await rig.Submit(Body());
        Assert.Equal(422, first.Status);
        Assert.Equal(SaleErrors.UnknownProduct, ErrorCode(first));

        Assert.Equal(200, (await rig.Service.SetProductAsync(Product, StockCode, "yonetici", CancellationToken.None)).Status);
        var again = await rig.Submit(Body());
        Assert.Equal(201, again.Status);
        Assert.Equal(UzdStates.PendingApproval, Str(again, "status"));
    }

    [Fact]
    public async Task Alim_CariYoksaCariBekler_KartSecilinceOnayaDuser()
    {
        using var rig = new Rig();
        rig.Backend.Customers.Records.Clear();
        var first = await rig.Submit(Body());
        Assert.Equal(201, first.Status);
        Assert.Equal(SaleStates.CustomerPending, Str(first, "status"));
        Assert.False(J(first).GetProperty("releasable").GetBoolean());

        // Numarası tutmayan kart seçilemez
        rig.Backend.Customers.Records.Add(new CustomerRecord(600, "PBE0600", "BASKA", "1111111111", null, 2));
        var wrong = await rig.Service.ChooseCustomerAsync(Id(Body()), "PBE0600", "personel", CancellationToken.None);
        Assert.Equal(422, wrong.Status);
        Assert.Equal(ErrorCodes.CustomerMismatch, StaffCode(wrong));

        rig.Backend.Customers.Records.Add(new CustomerRecord(500, "PBE0500", "ORNEK AS", TestData.ValidVkn, null, 2));
        var chosen = await rig.Service.ChooseCustomerAsync(Id(Body()), "PBE0500", "personel", CancellationToken.None);
        Assert.Equal(200, chosen.Status);
        Assert.Equal(UzdStates.PendingApproval, Str(chosen, "state"));
        Assert.Equal("PBE0500", rig.Store.SatGet(Id(Body()))!.ChosenCustomerCode);
    }

    [Fact]
    public async Task Alim_WolvoxErisilemezse503_AyniKimlikSonraKabul()
    {
        using var rig = new Rig();
        rig.Backend.WolvoxDown = true;
        var down = await rig.Submit(Body());
        Assert.Equal(503, down.Status);
        Assert.Equal(SaleErrors.Unavailable, ErrorCode(down));
        rig.Backend.WolvoxDown = false;
        Assert.Equal(201, (await rig.Submit(Body())).Status);
    }

    // ---------- onay / ret ----------

    [Fact]
    public async Task Onay_IcerikOzetiTutmali_SonraWolvoxaYazilir()
    {
        using var rig = new Rig();
        await rig.Submit(Body());
        var id = Id(Body());
        var (stale, _) = await rig.Service.ApproveAsync(id, "eski", false, null, CancellationToken.None);
        Assert.Equal(409, stale.Status);
        Assert.Equal(0, rig.Backend.Writes);

        var (ok, _) = await rig.Service.ApproveAsync(id, rig.Hash(id), false, null, CancellationToken.None);
        Assert.Equal(200, ok.Status);
        Assert.True(J(ok).GetProperty("ok").GetBoolean());
        Assert.Equal(1, rig.Backend.Writes);

        // Aynı kayıt ikinci kez onaylanamaz; aynı kimlik ikinci faturayı oluşturmaz
        var (twice, _) = await rig.Service.ApproveAsync(id, rig.Hash(id), false, null, CancellationToken.None);
        Assert.Equal(409, twice.Status);
        Assert.Equal(200, (await rig.Submit(Body())).Status);
        Assert.Equal(1, rig.Backend.Writes);
    }

    [Fact]
    public async Task Onay_DolarCariKurIster()
    {
        using var rig = new Rig();
        rig.Backend.Facts = new UzdCustomerFacts("PBE0500", "ORNEK AS", "$", false);
        await rig.Submit(Body());
        var id = Id(Body());
        var (noRate, _) = await rig.Service.ApproveAsync(id, rig.Hash(id), false, null, CancellationToken.None);
        Assert.Equal("RATE_REQUIRED", StaffCode(noRate));
        var (withRate, _) = await rig.Service.ApproveAsync(id, rig.Hash(id), false, 42.1234m, CancellationToken.None);
        Assert.Equal(200, withRate.Status);
        Assert.Equal(1, rig.Backend.Writes);
    }

    [Fact]
    public async Task Ret_GerekceIleRet_UrunRejectedGorur()
    {
        using var rig = new Rig();
        await rig.Submit(Body());
        var id = Id(Body());
        Assert.Equal(400, (await rig.Service.RejectAsync(id, "x", "personel", CancellationToken.None)).Status);
        Assert.Equal(200, (await rig.Service.RejectAsync(id, "Fiyat yanlış girilmiş", "personel", CancellationToken.None)).Status);
        var status = await rig.Service.StatusItemsAsync(new[] { Body().ExternalId }, CancellationToken.None);
        var item = JsonSerializer.SerializeToElement(status[Body().ExternalId], InvoiceJson.Options);
        Assert.Equal(UzdStates.Rejected, item.GetProperty("status").GetString());
        Assert.Equal("Fiyat yanlış girilmiş", item.GetProperty("reason").GetString());
        Assert.True(item.GetProperty("releasable").GetBoolean());
    }

    // ---------- revizyon koruması (çift fatura) ----------

    [Fact]
    public async Task Revizyon_AcikOncekiVarken409_ReddedilinceKabul_EskisiKapanir()
    {
        using var rig = new Rig();
        await rig.Submit(Body(1));
        var blocked = await rig.Submit(Body(2, price: 160_000));
        Assert.Equal(409, blocked.Status);
        Assert.Equal(SaleErrors.RevisionActive, ErrorCode(blocked));

        await rig.Service.RejectAsync(Id(Body(1)), "Fiyat güncellenecek", "personel", CancellationToken.None);
        var second = await rig.Submit(Body(2, price: 160_000));
        Assert.Equal(201, second.Status);
        Assert.NotNull(rig.Store.SatGet(Id(Body(1)))!.Core.ClosedAt);

        // Eski revizyon yeniden gönderilemez
        var older = await rig.Submit(Body(1, price: 170_000));
        Assert.Equal(409, older.Status);
    }

    [Fact]
    public async Task Revizyon_YazimiBasarisizKayitSerbestDegil()
    {
        using var rig = new Rig();
        await rig.Submit(Body(1));
        var id = Id(Body(1));
        rig.Backend.WriteFails = true;
        await rig.Service.ApproveAsync(id, rig.Hash(id), false, null, CancellationToken.None);
        var status = await rig.Service.StatusItemsAsync(new[] { Body(1).ExternalId }, CancellationToken.None);
        var item = JsonSerializer.SerializeToElement(status[Body(1).ExternalId], InvoiceJson.Options);
        Assert.Equal(UzdStates.Failed, item.GetProperty("status").GetString());
        Assert.False(item.GetProperty("releasable").GetBoolean());   // WOLVOX'ta fatura oluşmuş olabilir

        var r2 = await rig.Submit(Body(2, price: 160_000));
        Assert.Equal(409, r2.Status);
        Assert.Equal(SaleErrors.RevisionActive, ErrorCode(r2));

        // Yeniden deneme: WOLVOX'ta olmadığı onaylanmadan yazılmaz
        rig.Backend.WriteFails = false;
        var (noConfirm, _) = await rig.Service.ApproveAsync(id, rig.Hash(id), false, null, CancellationToken.None);
        Assert.Equal("CONFIRM_REQUIRED", StaffCode(noConfirm));
        var (retry, _) = await rig.Service.ApproveAsync(id, rig.Hash(id), true, null, CancellationToken.None);
        Assert.Equal(200, retry.Status);
        Assert.Equal(1, rig.Backend.Writes);
    }

    // ---------- şirket seçimi (hub) ----------

    private sealed class TwoCompanies : IDisposable
    {
        public readonly Rig A = new("001"), B = new("007");
        public bool BAllowed = true;
        public SaleHub Hub => new(new[]
        {
            new SaleCompany("001", true, null, () => A.Service),
            new SaleCompany("007", BAllowed, null, () => B.Service),
        }, NullLogger.Instance);
        public void Dispose() { A.Dispose(); B.Dispose(); }
    }

    [Fact]
    public async Task Hub_SirketSecimi_KimlikIlkSirketeKalir()
    {
        using var two = new TwoCompanies();
        var to007 = await two.Hub.SubmitAsync(Body(company: "007"), "MYP", CancellationToken.None);
        Assert.Equal(201, to007.Status);
        Assert.Equal("007", Str(to007, "company"));
        Assert.Null(two.A.Store.SatGet(Id(Body())));

        var moved = await two.Hub.SubmitAsync(Body(company: "001"), "MYP", CancellationToken.None);
        Assert.Equal(409, moved.Status);
        Assert.Equal(ErrorCodes.DuplicateRequest, ErrorCode(moved));

        // R2 başka şirkete: önceki revizyon 007'de açık → 409
        var r2 = await two.Hub.SubmitAsync(Body(2, company: "001"), "MYP", CancellationToken.None);
        Assert.Equal(409, r2.Status);
        Assert.Equal(SaleErrors.RevisionActive, ErrorCode(r2));

        two.BAllowed = false;
        var closed = await two.Hub.SubmitAsync(Body(record: "ABN-000999", company: "007"), "MYP", CancellationToken.None);
        Assert.Equal(422, closed.Status);
        Assert.Equal(UzdErrors.CompanyNotAllowed, ErrorCode(closed));

        var wrongSource = await two.Hub.SubmitAsync(Body(), "UZD", CancellationToken.None);
        Assert.Equal(400, wrongSource.Status);
    }

    [Fact]
    public async Task Hub_DurumSorgusu_BilinmeyenKimlikYer_Almaz()
    {
        using var two = new TwoCompanies();
        await two.Hub.SubmitAsync(Body(company: "001"), "MYP", CancellationToken.None);
        await two.Hub.SubmitAsync(Body(record: "KNT-000005", company: "007"), "MYP", CancellationToken.None);
        var r = await two.Hub.StatusAsync(new[] { "MYP-ABN-000123-R1", "MYP-KNT-000005-R1", "MYP-YOK-000001-R1" }, CancellationToken.None);
        Assert.Equal(200, r.Status);
        var items = J(r).GetProperty("items").EnumerateArray().ToList();
        Assert.Equal(2, items.Count);
        Assert.Equal(new[] { "001", "007" }, items.Select(i => i.GetProperty("company").GetString()));
        Assert.Equal(400, (await two.Hub.StatusAsync(Array.Empty<string>(), CancellationToken.None)).Status);
    }

    // ---------- personel uçları ----------

    [Fact]
    public async Task Personel_UrunEslemesiYalnizYetkili_StokKartiDenetlenir()
    {
        using var rig = new Rig(map: false);
        var denied = await rig.Service.SetProductAsync(Product, StockCode, "personel", CancellationToken.None);
        Assert.Equal(403, denied.Status);
        Assert.Equal(422, (await rig.Service.SetProductAsync(Product, "YOK-STOK", "yonetici", CancellationToken.None)).Status);
        var ok = await rig.Service.SetProductAsync(Product, StockCode, "Yonetici", CancellationToken.None);   // büyük/küçük harf duyarsız
        Assert.Equal(200, ok.Status);
        Assert.Equal(StockCode, rig.Store.SatStockCodeOf(Product));
        Assert.True(J(rig.Service.Products("yonetici")).GetProperty("can_edit").GetBoolean());
        Assert.False(J(rig.Service.Products("personel")).GetProperty("can_edit").GetBoolean());
        Assert.Equal(403, rig.Service.RemoveProduct(Product, "personel").Status);
        Assert.Equal(200, rig.Service.RemoveProduct(Product, "yonetici").Status);
        Assert.Null(rig.Store.SatStockCodeOf(Product));
    }

    [Fact]
    public async Task Personel_ListeAyrintiOzet()
    {
        using var rig = new Rig();
        await rig.Submit(Body());
        Assert.Equal(1, J(rig.Service.Summary()).GetProperty("pending").GetInt32());
        var list = J(await rig.Service.ListAsync(50, CancellationToken.None)).GetProperty("items");
        var row = Assert.Single(list.EnumerateArray());
        Assert.Equal("API-SAT-MYP-ABN-000123-R1", row.GetProperty("id").GetString());
        Assert.Equal(300_000, row.GetProperty("totals").GetProperty("net_kurus").GetInt64());
        Assert.Equal(360_000, row.GetProperty("totals").GetProperty("gross_kurus").GetInt64());   // KDV %20 stok kartından

        var detail = J(await rig.Service.DetailAsync(Id(Body()), CancellationToken.None));
        Assert.True(detail.GetProperty("can_approve").GetBoolean());
        Assert.Equal(StockCode, detail.GetProperty("lines")[0].GetProperty("stock_code").GetString());
        Assert.Equal(ErrorCodes.NotFound, StaffCode(await rig.Service.DetailAsync("API-SAT-MYP-YOK-1-R1", CancellationToken.None)));
    }

    // ---------- ayarlar ----------

    [Fact]
    public void Ayar_SatisAnahtariVeSirketleri()
    {
        var key = new string('s', 32);
        var env = new Dictionary<string, string>
        {
            ["PARTNER_ENABLED"] = "true", ["PARTNER_SALES_KEY_MYP"] = key, ["PARTNER_SALES_COMPANIES"] = "001,007",
        };
        var options = PartnerOptions.FromEnv(env);
        Assert.Equal(key, options.SalesKeys["MYP"]);
        Assert.True(options.AllowsSales("007"));
        Assert.False(options.AllowsSales("002"));

        var web = new WebOptions(false, new[] { "https://0.0.0.0:8443" }, null, null, false, true, 30, "web.db", "x");
        void Validate(PartnerOptions o) => o.Validate(new[] { "http://localhost:5080" }, web, GatewayOptions.Disabled, new string('a', 32),
            new CompanyCatalogView(_ => true));
        Validate(options);   // PARTNER_API_KEY olmadan yalnız satış kapısı açılabilir
        Assert.Throws<InvalidOperationException>(() => Validate(options with { SalesKeys = new Dictionary<string, string> { ["MYP"] = "kisa" } }));
        Assert.Throws<InvalidOperationException>(() => Validate(options with { SalesCompanies = Array.Empty<string>() }));
        Assert.Throws<InvalidOperationException>(() => Validate(options with { SalesKeys = new Dictionary<string, string> { ["MYP"] = new string('a', 32) } }));   // API_KEY ile aynı
        Assert.Throws<InvalidOperationException>(() => options.Validate(new[] { "http://localhost:5080" }, web, GatewayOptions.Disabled, new string('a', 32),
            new CompanyCatalogView(code => code == "001")));   // 007 bilinmiyor
    }

    [Theory]
    [InlineData(9092, "/partner/v1/sales", true)]
    [InlineData(9092, "/partner/v1/sales/status", true)]
    [InlineData(5080, "/partner/v1/sales", false)]
    [InlineData(8090, "/partner/v1/sales", false)]
    public void PortAyrimi(int port, string path, bool allowed) =>
        Assert.Equal(allowed, WebSetup.PathAllowedOnPort(port, new Microsoft.AspNetCore.Http.PathString(path), new HashSet<int> { 8090 },
            new HashSet<int> { 9091 }, new HashSet<int> { 9092 }));
}
