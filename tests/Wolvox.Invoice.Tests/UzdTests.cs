using Microsoft.AspNetCore.Http;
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

/// <summary>Uzaktan Destek paneli sözleşmesi: kurallar, durum türetme, alım / onay / ret (sahte WOLVOX ve EDM).</summary>
public class UzdTests
{
    private const string StockCode = "ST06042";

    private static UzdRequest Body(int revision = 1, long amount = 250_000, string period = "2026-11", long firm = 7) => new()
    {
        ExternalId = UzdContract.ExternalId(period, firm, 1, revision),
        Period = period, PanelCustomerId = firm, Sequence = 1, Revision = revision, StatementNo = "UD-2026-11-0007",
        Customer = new UzdCustomer { TaxId = TestData.ValidVkn, Name = "Örnek A.Ş." },
        Lines = { new UzdLine { TicketNo = 123, Date = new DateOnly(2026, 11, 12), Title = "Uzaktan Destek · T-123 · 12.11.2026 · MUHASEBE-PC · 45 dk", AmountKurus = amount } },
        NetTotalKurus = amount,
    };

    private sealed class Clock
    {
        public DateTimeOffset Now = new(2026, 11, 27, 12, 0, 0, TimeSpan.FromHours(3));
    }

    /// <summary>Gerçek işlemci + depo; WOLVOX yazımı ve EDM sahte.</summary>
    private sealed class FakeBackend(SubmissionStore store) : IUzdBackend
    {
        public readonly FakeCustomerLookup Customers = new()
        {
            Records = { new CustomerRecord(500, "PBE0500", "ORNEK AS", TestData.ValidVkn, null, 2) },
        };
        public readonly FakeStockLookup Stocks = new();
        public UzdCustomerFacts Facts = new("PBE0500", "ORNEK AS", null, false);
        public bool WolvoxDown;
        public bool EdmDown;
        public bool WriteFails;
        public int Writes;
        public int WolvoxReads;
        public int EdmQueries;
        public decimal? WrittenRate;
        public List<InvoiceItem> WrittenItems = new();
        public Dictionary<long, WolvoxWriteContextReader.InvoiceDetail> Invoices = new();
        public Dictionary<string, IReadOnlyList<string?>> Edm = new(StringComparer.OrdinalIgnoreCase);

        public Task<CustomerMatchResult> MatchCustomerAsync(CustomerInfo info, CancellationToken ct)
        {
            if (WolvoxDown) throw new InvalidOperationException("wolvox kapalı");
            return new CustomerMatcher(Customers).MatchAsync(info, ct);
        }

        public Task<UzdCustomerFacts> CustomerFactsAsync(long customerId, CancellationToken ct) => Task.FromResult(Facts);
        public List<(string Code, string Name, bool Active)> Cards = new();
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
            if (lines is not null) UzdContract.ApplyLines(request, lines);
            return await SubmitAsync(request, store.Get(externalId)!.Status != InvoiceStatus.Failed, ct);
        }

        public Task<InvoiceResponse> ApproveAsync(string externalId, Action<IReadOnlyDictionary<int, long>> onLines, CancellationToken ct)
        {
            WrittenRate = InvoiceJson.Deserialize(store.GetRequestJson(externalId)!).Invoice.ExchangeRate;
            if (WriteFails)
            {
                store.UpdateStatus(externalId, InvoiceStatus.Failed, ErrorCodes.WolvoxUnavailable);
                return Task.FromResult(new InvoiceResponse
                {
                    ExternalId = externalId, Status = InvoiceStatus.Failed, ErrorCode = ErrorCodes.WolvoxUnavailable, Errors = { "Yazım başarısız" },
                });
            }
            Writes++;
            WrittenItems = InvoiceJson.Deserialize(store.GetRequestJson(externalId)!).Items;
            var id = 9000 + Writes;
            store.MarkCreated(externalId, id, "A000001");
            onLines(new Dictionary<int, long> { [1] = 555 });
            Invoices[id] = Detail("A000001", null, null);
            return Task.FromResult(new InvoiceResponse { ExternalId = externalId, Status = InvoiceStatus.Created });
        }

        public Task<IReadOnlyDictionary<long, WolvoxWriteContextReader.InvoiceDetail>> ReadInvoicesAsync(IReadOnlyCollection<long> ids, CancellationToken ct)
        {
            WolvoxReads++;
            if (WolvoxDown) throw new InvalidOperationException("wolvox kapalı");
            return Task.FromResult<IReadOnlyDictionary<long, WolvoxWriteContextReader.InvoiceDetail>>(
                Invoices.Where(i => ids.Contains(i.Key)).ToDictionary(i => i.Key, i => i.Value));
        }

        public Dictionary<long, IReadOnlyList<CariMovement>> Ledgers = new();
        public bool LedgerDown;

        public Task<IReadOnlyDictionary<long, IReadOnlyList<CariMovement>>> ReadLedgersAsync(IReadOnlyCollection<long> invoiceIds,
            CancellationToken ct)
        {
            if (WolvoxDown || LedgerDown) throw new InvalidOperationException("cari okunamadı");
            return Task.FromResult<IReadOnlyDictionary<long, IReadOnlyList<CariMovement>>>(
                Ledgers.Where(l => invoiceIds.Contains(l.Key)).ToDictionary(l => l.Key, l => l.Value));
        }

        public Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> EdmStatusesAsync(IReadOnlyCollection<string> uuids, CancellationToken ct)
        {
            EdmQueries++;
            return Task.FromResult<IReadOnlyDictionary<string, IReadOnlyList<string?>>>(
                EdmDown ? new Dictionary<string, IReadOnlyList<string?>>() : Edm.Where(e => uuids.Contains(e.Key)).ToDictionary(e => e.Key, e => e.Value));
        }

        public static WolvoxWriteContextReader.InvoiceDetail Detail(string no, string? eNo, string? guid, bool deleted = false, decimal net = 2500m) =>
            new(new WolvoxWriteContextReader.InvoiceState(no, 1, guid, eNo, deleted), new DateOnly(2026, 12, 2), net, net * 1.2m);
    }

    private sealed class Rig : IDisposable
    {
        public readonly SubmissionStore Store = SubmissionStore.OpenInMemory();
        public readonly FakeBackend Backend;
        public readonly Clock Clock = new();
        public readonly UzdService Service;

        public Rig(UzdSettings? settings = null, string? company = null)
        {
            Backend = new FakeBackend(Store);
            Service = new UzdService(Store, Backend, settings ?? new UzdSettings(StockCode, 20m), new IntegrationOptions(),
                NullLogger<UzdService>.Instance, () => Clock.Now)
            {
                CompanyCode = company,
            };
        }

        public UzdView View(string id) => UzdStatus.Derive(Store.UzdGet(id)!, Store.Get(id), Clock.Now);
        public void Dispose() => Store.Dispose();
    }

    // ---------- saf kurallar ----------

    [Fact]
    public void Kimlik_BicimiVeUyusmazlik()
    {
        Assert.Equal("API-UZD-2026-11-0007-S1-R2", UzdContract.ExternalId("2026-11", 7, 1, 2));
        Assert.Empty(UzdContract.IdentityProblems(Body()));
        var wrong = Body();
        wrong.Revision = 2;
        Assert.Single(UzdContract.IdentityProblems(wrong));
        Assert.True(UzdContract.IsReserved("api-uzd-x"));
        Assert.False(UzdContract.IsReserved("API-EDM-0001"));
    }

    [Theory]
    [InlineData("2026-11-27T12:00:00+03:00", null)]
    [InlineData("2026-11-27T09:01:59Z", null)]
    [InlineData("2026-11-27T11:57:59+03:00", "REQUEST_EXPIRED")]
    [InlineData("2026-11-27T12:02:01+03:00", "REQUEST_EXPIRED")]
    [InlineData("2026-11-27T12:00:00", "VALIDATION_ERROR")]
    [InlineData("", "VALIDATION_ERROR")]
    public void IstekTazeligi(string header, string? expected) =>
        Assert.Equal(expected, UzdContract.CheckSentAt(header, new Clock().Now)?.Code);

    [Fact]
    public void Govde_BilinmeyenAlanReddedilir_OzetBosluktanBagimsiz()
    {
        Assert.NotNull(UzdContract.Parse("{\"external_id\":\"x\",\"closed\":true}").Error);
        var json = InvoiceJson.Serialize(Body());
        var (a, _) = UzdContract.Parse(json);
        var (b, _) = UzdContract.Parse(json.Replace("\n", "").Replace("\r", ""));
        Assert.Equal(UzdContract.BodyHash(a!), UzdContract.BodyHash(b!));
        Assert.NotEqual(UzdContract.BodyHash(a!), UzdContract.BodyHash(Body(amount: 1)));
    }

    [Fact]
    public void IsKurallari()
    {
        Assert.Null(UzdContract.BusinessProblems(Body()).Code);
        var total = Body();
        total.NetTotalKurus++;
        Assert.Equal(ErrorCodes.TotalMismatch, UzdContract.BusinessProblems(total).Code);
        var title = Body();
        title.Lines[0].Title = "Danışmanlık";
        Assert.Equal(ErrorCodes.ValidationError, UzdContract.BusinessProblems(title).Code);
        var emoji = Body();
        emoji.Lines[0].Title = "Uzaktan Destek 🙂";
        Assert.Equal(ErrorCodes.ValidationError, UzdContract.BusinessProblems(emoji).Code);
        Assert.True(UzdContract.IsWin1254("Uzaktan Destek · şğüİıöç"));
    }

    [Fact]
    public void FaturaIstegi_PanelTurVeTahsilatBelirleyemez()
    {
        var r = UzdContract.ToInvoice(Body(), StockCode, "ADET", 20m, null);
        Assert.Equal("SALE", r.Invoice.Type);
        Assert.False(r.Invoice.Closed);
        Assert.Null(r.Invoice.InvoiceDate);
        Assert.Equal("Uzaktan Destek · Kasım 2026 · UD-2026-11-0007", r.Invoice.Description);
        Assert.Equal(2500m, r.Items[0].UnitPrice);
        Assert.Equal(1m, r.Items[0].Quantity);
        Assert.Equal(TestData.ValidVkn, r.Customer.TaxNumber);
    }

    [Theory]
    [InlineData(new[] { "LOAD - SUCCEED" }, "draft")]
    [InlineData(new[] { "CANCELLED - SUCCEED" }, "cancelled")]
    [InlineData(new string[0], "not_found")]
    [InlineData(new[] { "SEND - SUCCEED" }, "sent")]
    [InlineData(new[] { "ACCEPTED - SUCCEED" }, "sent")]
    [InlineData(new[] { "REJECTED - SUCCEED" }, "rejected")]
    [InlineData(new[] { "LOAD - SUCCEED", "SEND - SUCCEED" }, "unknown")]
    [InlineData(new[] { "CANCEL - FAILED" }, "unknown")]
    public void EdmDurumu_YalnizDogrulananlarTaninir(string[] statuses, string expected) =>
        Assert.Equal(expected, UzdEdm.Classify(statuses));

    // ---------- alım ----------

    [Fact]
    public async Task Alim_OnayBekler_TekrarAyniKayit_FarkliIcerik409()
    {
        using var rig = new Rig();
        var body = Body();
        Assert.Equal(202, (await rig.Service.SubmitAsync(body, default)).Status);
        Assert.Equal(UzdStates.PendingApproval, rig.View(body.ExternalId).State);
        Assert.False(rig.View(body.ExternalId).Releasable);
        Assert.Equal(250_000, rig.Store.UzdGet(body.ExternalId)!.NetKurus);
        Assert.Equal(300_000, rig.Store.UzdGet(body.ExternalId)!.GrossKurus);
        Assert.Equal(200, (await rig.Service.SubmitAsync(Body(), default)).Status);
        Assert.Equal(409, (await rig.Service.SubmitAsync(Body(amount: 100), default)).Status);
        Assert.Equal(0, rig.Backend.Writes);
    }

    [Fact]
    public async Task Alim_HataliKayitSerbest_DuzeltilipAyniKimlikleAlinir()
    {
        using var rig = new Rig();
        // Dolar dışı döviz takipli cari: alım açık hatayla biter ve serbesttir (cari yokluğu ise "cari bekliyor"dur)
        rig.Backend.Facts = new UzdCustomerFacts("PBE0500", "ORNEK AS", "€", false);
        var body = Body();
        Assert.Equal(422, (await rig.Service.SubmitAsync(body, default)).Status);
        var view = rig.View(body.ExternalId);
        Assert.Equal((UzdStates.Failed, true), (view.State, view.Releasable));
        rig.Backend.Facts = new UzdCustomerFacts("PBE0500", "ORNEK AS", null, false);
        Assert.Equal(202, (await rig.Service.SubmitAsync(Body(), default)).Status);
    }

    [Theory]
    [InlineData("€", false)]
    [InlineData(null, true)]
    public async Task Alim_DolarDisiDovizVeKamuCarisi_AcikHata(string? symbol, bool publicInstitution)
    {
        using var rig = new Rig();
        rig.Backend.Facts = new UzdCustomerFacts("PBE0500", "ORNEK AS", symbol, publicInstitution);
        Assert.Equal(422, (await rig.Service.SubmitAsync(Body(), default)).Status);
        Assert.Null(rig.Store.Get(Body().ExternalId));
    }

    [Fact]
    public async Task Alim_AyarEksikse_YapilandirmaHatasi()
    {
        using var rig = new Rig(new UzdSettings(null, 20m));
        Assert.Equal(422, (await rig.Service.SubmitAsync(Body(), default)).Status);
        Assert.Equal(UzdErrors.PartnerNotConfigured, rig.Store.UzdGet(Body().ExternalId)!.IntakeErrorCode);
    }

    [Fact]
    public async Task Alim_WolvoxKapali503_SonraAyniGovdeKabulEdilir()
    {
        using var rig = new Rig();
        rig.Backend.WolvoxDown = true;
        Assert.Equal(503, (await rig.Service.SubmitAsync(Body(), default)).Status);
        rig.Backend.WolvoxDown = false;
        Assert.Equal(202, (await rig.Service.SubmitAsync(Body(), default)).Status);
    }

    [Fact]
    public async Task DonemKorumasi_AcikKayitVarkenYeniRevizyonYok_RettenSonraVar()
    {
        using var rig = new Rig();
        await rig.Service.SubmitAsync(Body(1), default);
        Assert.Equal(409, (await rig.Service.SubmitAsync(Body(2), default)).Status);
        Assert.Null(rig.Store.UzdGet(Body(2).ExternalId));

        Assert.Equal(200, (await rig.Service.RejectAsync(Body(1).ExternalId, "Tutar yanlış", "muhasebe", default)).Status);
        Assert.Equal((UzdStates.Rejected, true), (rig.View(Body(1).ExternalId).State, rig.View(Body(1).ExternalId).Releasable));
        Assert.Equal(202, (await rig.Service.SubmitAsync(Body(2), default)).Status);
        Assert.NotNull(rig.Store.UzdGet(Body(1).ExternalId)!.ClosedAt);
        // Reddedilen ve kapanan eski gönderim tekrar gelirse yalnız mevcut hali döner
        Assert.Equal(200, (await rig.Service.SubmitAsync(Body(1), default)).Status);
        Assert.Equal(UzdStates.Rejected, rig.View(Body(1).ExternalId).State);
    }

    // ---------- WOLVOX'ta kartı olmayan firma ("Yeni cariler") ----------

    private static UzdRequest NewFirm(int revision = 1) => Body(revision);

    private static Rig WithoutCustomer()
    {
        var rig = new Rig();
        rig.Backend.Customers.Records.RemoveAll(c => c.TaxNumber == TestData.ValidVkn);
        return rig;
    }

    private static void AddCard(Rig rig) =>
        rig.Backend.Customers.Records.Add(new CustomerRecord(500, "PBE0500", "ORNEK AS", TestData.ValidVkn, null, 2));

    [Fact]
    public void YeniCari_PanelEkAlanGondermez_EskiAlanReddedilir()
    {
        Assert.DoesNotContain("new_customer", InvoiceJson.Serialize(Body()));
        var extra = InvoiceJson.Serialize(Body()).Replace("\"tax_id\"", "\"new_customer\": {}, \"tax_id\"");
        Assert.NotNull(UzdContract.Parse(extra).Error);
    }

    [Fact]
    public async Task YeniCari_KartYoksaBekler_DonemKilitli_PanelCariBulunamadiGorur()
    {
        using var rig = WithoutCustomer();
        var id = NewFirm().ExternalId;
        var result = await rig.Service.SubmitAsync(NewFirm(), default);
        Assert.Equal(422, result.Status);
        var json = InvoiceJson.Serialize(result.Body);
        Assert.Contains("\"customer_pending\": true", json);
        Assert.Contains("CUSTOMER_NOT_FOUND", json);
        var view = rig.View(id);
        Assert.Equal((UzdStates.Failed, false, true), (view.State, view.Releasable, view.CustomerPending));
        Assert.Null(rig.Store.Get(id));
        Assert.Contains("\"pending\": 1", InvoiceJson.Serialize(rig.Service.Summary().Body));
        var status = InvoiceJson.Serialize((await rig.Service.StatusAsync(new[] { id }, false, default)).Body);
        Assert.Contains("\"customer_pending\": true", status);
        Assert.Contains("\"releasable\": false", status);
        Assert.Contains("CUSTOMER_NOT_FOUND", status);
        Assert.DoesNotContain("CUSTOMER_PENDING", status);
        var detail = InvoiceJson.Serialize((await rig.Service.DetailAsync(id, default)).Body);
        Assert.Contains("\"customer_form\"", detail);
        Assert.Contains("\"can_reject\": true", detail);
        Assert.Contains("\"can_approve\": false", detail);
        // Aynı dönemde yeni revizyon alınmaz; aynı kimlikle yeniden gönderim yine bekler
        Assert.Equal(409, (await rig.Service.SubmitAsync(NewFirm(2), default)).Status);
        Assert.Equal(422, (await rig.Service.SubmitAsync(NewFirm(), default)).Status);
        Assert.True(rig.View(id).CustomerPending);
        Assert.Equal(0, rig.Backend.Writes);
    }

    [Fact]
    public async Task YeniCari_EskiCariBulunamadiKaydi_BekleyenSayilmaz()
    {
        // Bu sürümden önce "cari bulunamadı" ile kalmış kayıt panelde serbest: sonradan kilitlenmemeli
        using var rig = WithoutCustomer();
        var body = Body();
        rig.Store.UzdBeginIntake(body, UzdContract.BodyHash(body), InvoiceJson.Serialize(body), rig.Clock.Now);
        rig.Store.UzdFailIntake(body.ExternalId, ErrorCodes.CustomerNotFound, new[] { "tax_number ile aktif cari bulunamadı." }, rig.Clock.Now);
        var view = rig.View(body.ExternalId);
        Assert.Equal((UzdStates.Failed, true, false), (view.State, view.Releasable, view.CustomerPending));
        Assert.Equal(409, (await rig.Service.RecheckAsync(body.ExternalId, default)).Status);
    }

    [Fact]
    public async Task YeniCari_FormBilgisi_OnayaDuserKartAcilincaYenidenKontrolle()
    {
        using var rig = WithoutCustomer();
        var id = NewFirm().ExternalId;
        await rig.Service.SubmitAsync(NewFirm(), default);
        var (error, tax, name) = rig.Service.PendingCustomer(id);
        Assert.Null(error);
        Assert.Equal((TestData.ValidVkn, "Örnek A.Ş."), (tax, name));
        Assert.Equal(404, rig.Service.PendingCustomer("API-UZD-yok").Error!.Status);

        Assert.Equal(422, (await rig.Service.RecheckAsync(id, default)).Status);
        Assert.True(rig.View(id).CustomerPending);

        rig.Backend.WolvoxDown = true;
        Assert.Equal(503, (await rig.Service.RecheckAsync(id, default)).Status);
        Assert.True(rig.View(id).CustomerPending);
        rig.Backend.WolvoxDown = false;

        AddCard(rig);
        Assert.Equal(202, (await rig.Service.RecheckAsync(id, default)).Status);
        Assert.Equal(UzdStates.PendingApproval, rig.View(id).State);
        Assert.False(rig.View(id).CustomerPending);
        Assert.Equal(409, (await rig.Service.RecheckAsync(id, default)).Status);
        Assert.Equal(409, rig.Service.PendingCustomer(id).Error!.Status);
        // Panel aynı gövdeyi yeniden gönderirse mevcut kayıt döner
        Assert.Equal(200, (await rig.Service.SubmitAsync(NewFirm(), default)).Status);
        Assert.Equal(0, rig.Backend.Writes);
    }

    [Fact]
    public async Task YeniCari_BekleyenKayitReddedilir_YeniRevizyonAlinir()
    {
        using var rig = WithoutCustomer();
        var id = NewFirm().ExternalId;
        await rig.Service.SubmitAsync(NewFirm(), default);
        Assert.Equal(200, (await rig.Service.RejectAsync(id, "Bilgi eksik", "muhasebe", default)).Status);
        var view = rig.View(id);
        Assert.Equal((UzdStates.Rejected, true, false), (view.State, view.Releasable, view.CustomerPending));
        Assert.Equal(409, (await rig.Service.RecheckAsync(id, default)).Status);
        AddCard(rig);
        Assert.Equal(202, (await rig.Service.SubmitAsync(NewFirm(2), default)).Status);
    }

    [Fact]
    public async Task YeniCari_PasifYaDaUyumsuzKart_Beklemez()
    {
        using var rig = WithoutCustomer();
        var id = NewFirm().ExternalId;
        rig.Backend.Cards = new() { ("PBE0001", "ESKI KART", false) };
        Assert.Equal(422, (await rig.Service.SubmitAsync(NewFirm(), default)).Status);
        Assert.Equal(UzdErrors.CustomerPassive, rig.Store.UzdGet(id)!.IntakeErrorCode);
        Assert.Contains("PBE0001", rig.Store.UzdGet(id)!.IntakeErrors[0]);
        Assert.Equal((true, false), (rig.View(id).Releasable, rig.View(id).CustomerPending));

        rig.Backend.Cards = new() { ("PBE0002", "BOSLUKLU", true) };
        Assert.Equal(422, (await rig.Service.SubmitAsync(NewFirm(), default)).Status);
        Assert.Equal(ErrorCodes.CustomerMismatch, rig.Store.UzdGet(id)!.IntakeErrorCode);
        Assert.False(rig.View(id).CustomerPending);
    }

    [Fact]
    public async Task YeniCari_BagliKodVarsaBeklemez()
    {
        using var rig = WithoutCustomer();
        var linked = NewFirm();
        linked.Customer.WolvoxCode = "PBE9999";
        Assert.Equal(422, (await rig.Service.SubmitAsync(linked, default)).Status);
        Assert.Equal((true, false), (rig.View(linked.ExternalId).Releasable, rig.View(linked.ExternalId).CustomerPending));
    }

    [Fact]
    public void YeniCari_FormIstegi_NumaraKayittanGelir_KarakterKumesiDenetlenir()
    {
        var card = UzdContract.CardRequestFor(" " + TestData.ValidVkn + " ", "Yeni Ltd.", "Gebze", "Sanayi 1", "Kocaeli", "Gebze", null, null);
        Assert.Equal(TestData.ValidVkn, card.TaxNumber);
        Assert.Null(UzdContract.CharsetProblem(card));
        card.Name = "Yeni 🙂 Ltd.";
        Assert.NotNull(UzdContract.CharsetProblem(card));
    }

    [Fact]
    public async Task MukerrerCari_HataKodVeAdYazar()
    {
        using var rig = new Rig();
        rig.Backend.Customers.Records.Add(new CustomerRecord(501, "PBE0501", "ORNEK IKINCI", TestData.ValidVkn, null, 2));
        Assert.Equal(409, (await rig.Service.SubmitAsync(Body(), default)).Status);
        var error = rig.Store.UzdGet(Body().ExternalId)!.IntakeErrors[0];
        Assert.Contains("PBE0500 ORNEK AS", error);
        Assert.Contains("PBE0501 ORNEK IKINCI", error);
        Assert.Contains("kartı seçip", error);
    }

    // ---------- onay ve durum ----------

    [Fact]
    public async Task DolarCarisi_KursuzOnaylanmaz_KurlaYazilir()
    {
        using var rig = new Rig();
        rig.Backend.Facts = new UzdCustomerFacts("PBE0500", "ORNEK AS", "$", false);
        var id = Body().ExternalId;
        Assert.Equal(202, (await rig.Service.SubmitAsync(Body(), default)).Status);
        var record = rig.Store.UzdGet(id)!;
        Assert.Equal("$", record.CurrencySymbol);
        Assert.Equal(422, (await rig.Service.ApproveAsync(id, record.BodyHash, false, null, default)).Result.Status);
        Assert.Equal(422, (await rig.Service.ApproveAsync(id, record.BodyHash, false, 49.123456m, default)).Result.Status);
        Assert.Equal(0, rig.Backend.Writes);
        await rig.Service.ApproveAsync(id, record.BodyHash, false, 49.05m, default);
        Assert.Equal(1, rig.Backend.Writes);
        Assert.Equal(49.05m, rig.Backend.WrittenRate);
    }

    [Fact]
    public async Task TlCarisinde_KurYokSayilir()
    {
        using var rig = new Rig();
        var id = Body().ExternalId;
        await rig.Service.SubmitAsync(Body(), default);
        await rig.Service.ApproveAsync(id, rig.Store.UzdGet(id)!.BodyHash, false, 49.05m, default);
        Assert.Equal(1, rig.Backend.Writes);
        Assert.Null(rig.Backend.WrittenRate);
    }

    private static async Task<(Rig Rig, string Id)> Approved()
    {
        var rig = new Rig();
        var id = Body().ExternalId;
        await rig.Service.SubmitAsync(Body(), default);
        await rig.Service.ApproveAsync(id, rig.Store.UzdGet(id)!.BodyHash, false, null, default);
        return (rig, id);
    }

    [Fact]
    public async Task Onay_IcerikOzetiUyusmazsaYazilmaz()
    {
        using var rig = new Rig();
        await rig.Service.SubmitAsync(Body(), default);
        var (result, _) = await rig.Service.ApproveAsync(Body().ExternalId, "eski-ozet", false, null, default);
        Assert.Equal(409, result.Status);
        Assert.Equal(0, rig.Backend.Writes);
    }

    [Fact]
    public async Task Onay_BirKezYazar_SatirEslemesiSaklanir_NumarasizKayitFaturalandiSayilmaz()
    {
        var (rig, id) = await Approved();
        using var _ = rig;
        Assert.Equal(1, rig.Backend.Writes);
        Assert.Equal(555, rig.Store.UzdLines(id).Single().WolvoxLineId);
        Assert.Equal(UzdStates.WrittenNoNumber, rig.View(id).State);
        var (again, _) = await rig.Service.ApproveAsync(id, rig.Store.UzdGet(id)!.BodyHash, false, null, default);
        Assert.Equal(409, again.Status);
        Assert.Equal(1, rig.Backend.Writes);
        Assert.Equal(409, (await rig.Service.RejectAsync(id, "geç kaldı", "muhasebe", default)).Status);
    }

    [Fact]
    public async Task YazimHatasi_SerbestDegil_OnaylaYenidenDenenirYaDaReddedilir()
    {
        using var rig = new Rig();
        var id = Body().ExternalId;
        await rig.Service.SubmitAsync(Body(), default);
        var hash = rig.Store.UzdGet(id)!.BodyHash;
        rig.Backend.WriteFails = true;
        await rig.Service.ApproveAsync(id, hash, false, null, default);
        Assert.Equal((UzdStates.Failed, false), (rig.View(id).State, rig.View(id).Releasable));
        Assert.Equal(409, (await rig.Service.SubmitAsync(Body(2), default)).Status);
        Assert.Equal(200, (await rig.Service.SubmitAsync(Body(), default)).Status);   // aynı gövde: yeniden değerlendirilmez

        rig.Backend.WriteFails = false;
        var (needsConfirm, _) = await rig.Service.ApproveAsync(id, hash, false, null, default);
        Assert.Equal(409, needsConfirm.Status);
        await rig.Service.ApproveAsync(id, hash, true, null, default);
        Assert.Equal(1, rig.Backend.Writes);
    }

    [Fact]
    public async Task Durum_ResmiNumara_Faturalandi_SonraSilinmeVeSerbestKalma()
    {
        var (rig, id) = await Approved();
        using var _ = rig;
        const string guid = "11111111-2222-3333-4444-555555555555";
        rig.Backend.Invoices[9001] = FakeBackend.Detail("PBE2026000000001", "PBE2026000000001", guid);
        rig.Backend.Edm[guid.ToUpperInvariant()] = new[] { "LOAD - SUCCEED" };
        await rig.Service.StatusAsync(new[] { id }, false, default);
        Assert.Equal(UzdStates.NumberedNotSent, rig.View(id).State);   // EDM'de taslak: henüz faturalandı değil
        Assert.False(rig.View(id).Releasable);

        // WOLVOX'ta silindi, EDM taslağı duruyor → uyarı, serbest değil
        rig.Backend.Invoices.Remove(9001);
        rig.Clock.Now = rig.Clock.Now.AddMinutes(16);
        await rig.Service.StatusAsync(new[] { id }, false, default);
        Assert.Equal((UzdStates.Voided, false), (rig.View(id).State, rig.View(id).Releasable));
        Assert.Contains(UzdAlerts.WolvoxRemovedEdmPresent, rig.View(id).Alerts);
        Assert.Equal(409, (await rig.Service.SubmitAsync(Body(2), default)).Status);

        // EDM taslağı da silindi → serbest, yeni revizyon alınır
        rig.Backend.Edm[guid.ToUpperInvariant()] = new[] { "CANCELLED - SUCCEED" };
        rig.Clock.Now = rig.Clock.Now.AddMinutes(16);
        await rig.Service.StatusAsync(new[] { id }, false, default);
        Assert.True(rig.View(id).Releasable);
        Assert.Equal(202, (await rig.Service.SubmitAsync(Body(2), default)).Status);
    }

    [Theory]
    [InlineData("LOAD - SUCCEED", UzdStates.NumberedNotSent, null)]
    [InlineData("SEND - SUCCEED", UzdStates.Invoiced, null)]
    [InlineData("ACCEPTED - SUCCEED", UzdStates.Invoiced, null)]
    [InlineData("REJECTED - SUCCEED", UzdStates.Invoiced, UzdAlerts.EdmRejected)]
    [InlineData("CANCELLED - SUCCEED", UzdStates.NumberedNotSent, UzdAlerts.EdmDraftRemovedWolvoxPresent)]
    [InlineData("YENI BIR DURUM", UzdStates.NumberedNotSent, null)]
    public async Task Durum_FaturalandiYalnizGonderimDogrulaninca(string edmStatus, string state, string? alert)
    {
        var (rig, id) = await Approved();
        using var _ = rig;
        const string guid = "11111111-2222-3333-4444-555555555555";
        rig.Backend.Invoices[9001] = FakeBackend.Detail("PBE2026000000001", "PBE2026000000001", guid);
        rig.Backend.Edm[guid.ToUpperInvariant()] = new[] { edmStatus };
        await rig.Service.StatusAsync(new[] { id }, false, default);
        var view = rig.View(id);
        Assert.Equal((state, false, "PBE2026000000001"), (view.State, view.Releasable, view.OfficialNo));
        if (alert is null) Assert.Empty(view.Alerts);
        else Assert.Contains(alert, view.Alerts);
    }

    [Fact]
    public async Task Durum_WolvoxVeyaEdmSorulamazsa_SilinmeSayilmaz()
    {
        var (rig, id) = await Approved();
        using var _ = rig;
        rig.Backend.WolvoxDown = true;
        await rig.Service.StatusAsync(new[] { id }, true, default);
        Assert.NotEqual(UzdStates.Voided, rig.View(id).State);
        Assert.True(rig.Store.UzdGet(id)!.WolvoxCheckFailed);
        Assert.Equal(503, (await rig.Service.SubmitAsync(Body(2), default)).Status);
    }

    [Fact]
    public async Task Durum_OdemeBilgisi_Doner_OkunamazsaKorunur_SilinmisteUygulanmaz()
    {
        var (rig, id) = await Approved();
        using var _ = rig;
        async Task<System.Text.Json.JsonElement> Payment()
        {
            var json = InvoiceJson.Serialize((await rig.Service.StatusAsync(new[] { id }, false, default)).Body);
            rig.Clock.Now = rig.Clock.Now.AddMinutes(1);
            return System.Text.Json.JsonDocument.Parse(json).RootElement.GetProperty("items")[0].GetProperty("payment").Clone();
        }

        rig.Backend.Ledgers[9001] = new[]
        {
            new CariMovement(1, new DateTime(2026, 12, 2), "FTO_9001", 3000m, 0),
            new CariMovement(2, new DateTime(2026, 12, 3), null, 0, 1000m),
        };
        var first = await Payment();
        Assert.Equal("partial", first.GetProperty("state").GetString());
        Assert.Equal("account_balance", first.GetProperty("basis").GetString());
        Assert.Equal(100_000, first.GetProperty("paid_kurus").GetInt64());
        Assert.Equal(200_000, first.GetProperty("remaining_kurus").GetInt64());

        // Cari okunamazsa son bilinen değer korunur; fatura durumu etkilenmez
        rig.Backend.LedgerDown = true;
        var kept = await Payment();
        Assert.Equal("partial", kept.GetProperty("state").GetString());
        Assert.True(kept.GetProperty("check_failed").GetBoolean());
        Assert.False(rig.Store.UzdGet(id)!.WolvoxCheckFailed);

        rig.Backend.LedgerDown = false;
        rig.Backend.Invoices[9001] = FakeBackend.Detail("A000001", null, null, deleted: true);
        Assert.Equal("not_applicable", (await Payment()).GetProperty("state").GetString());
    }

    [Fact]
    public async Task Durum_EdmSorulamazsa_SilinmisFaturaSerbestSayilmaz()
    {
        var (rig, id) = await Approved();
        using var _ = rig;
        rig.Backend.Invoices[9001] = FakeBackend.Detail("A000001", null, "11111111-2222-3333-4444-555555555555", deleted: true);
        rig.Backend.EdmDown = true;
        await rig.Service.StatusAsync(new[] { id }, false, default);
        Assert.Equal((UzdStates.Voided, false), (rig.View(id).State, rig.View(id).Releasable));
        Assert.True(rig.Store.UzdGet(id)!.EdmCheckFailed);
    }

    [Fact]
    public async Task Durum_BilinmeyenKimlik_VeSinirlar()
    {
        using var rig = new Rig();
        Assert.Equal(200, (await rig.Service.StatusAsync(new[] { "API-UZD-2026-11-0099-S1-R1" }, false, default)).Status);
        Assert.Equal(400, (await rig.Service.StatusAsync(Array.Empty<string>(), false, default)).Status);
    }

    [Fact]
    public async Task Ozet_YalnizOnayBekleyenleriSayar()
    {
        using var rig = new Rig();
        string Pending() => InvoiceJson.Serialize(rig.Service.Summary().Body);
        await rig.Service.SubmitAsync(Body(), default);
        Assert.Contains("\"pending\": 1", Pending());
        await rig.Service.RejectAsync(Body().ExternalId, "deneme", "muhasebe", default);
        Assert.Contains("\"pending\": 0", Pending());
    }

    // ---------- Mila'da kalem düzenleme ----------

    /// <summary>Üç talepli gönderim (1000 + 1500 + 500 ₺).</summary>
    private static UzdRequest ThreeLines()
    {
        var body = Body();
        body.Lines.Clear();
        foreach (var (ticket, amount) in new[] { (1L, 100_000L), (2L, 150_000L), (3L, 50_000L) })
            body.Lines.Add(new UzdLine { TicketNo = ticket, Date = new DateOnly(2026, 11, (int)ticket), Title = $"Uzaktan Destek · T-{ticket}", AmountKurus = amount });
        body.NetTotalKurus = 300_000;
        return body;
    }

    private static async Task<(Rig Rig, string Id)> PendingThree()
    {
        var rig = new Rig();
        await rig.Service.SubmitAsync(ThreeLines(), default);
        return (rig, ThreeLines().ExternalId);
    }

    private static string Hash(Rig rig, string id) =>
        UzdContract.ContentHash(rig.Store.UzdGet(id)!.BodyHash, rig.Store.UzdAdjustmentOf(id)?.LinesJson);

    private static UzdEditLine Line(string title, long amount, params long[] tickets) =>
        new() { Title = title, AmountKurus = amount, TicketNos = tickets.ToList() };

    private static async Task<int> Edit(Rig rig, string id, string? reason, params UzdEditLine[] lines) =>
        (await rig.Service.EditLinesAsync(id, Hash(rig, id), lines, reason, "muhasebe", default)).Status;

    [Fact]
    public async Task Duzenleme_TekKalemeBirlestirme_GerekcesizKaydedilir_OnaydaTekSatirYazilir()
    {
        var (rig, id) = await PendingThree();
        using var _ = rig;
        var oldHash = Hash(rig, id);
        Assert.Equal(200, await Edit(rig, id, null, Line("Uzaktan Destek · Kasım 2026", 300_000, 1, 2, 3)));
        Assert.Equal(300_000, rig.Store.UzdGet(id)!.NetKurus);
        Assert.All(rig.Store.UzdLines(id), l => Assert.Equal(1, l.LineNo));
        // Eski ekrandan onay reddedilir
        Assert.Equal(409, (await rig.Service.ApproveAsync(id, oldHash, false, null, default)).Result.Status);
        await rig.Service.ApproveAsync(id, Hash(rig, id), false, null, default);
        var item = Assert.Single(rig.Backend.WrittenItems);
        Assert.Equal(("Uzaktan Destek · Kasım 2026", 3000m, 1m, StockCode, 20m),
            (item.Description, item.UnitPrice, item.Quantity, item.StockCode, item.VatRate));
        Assert.All(rig.Store.UzdLines(id), l => Assert.Equal(555, l.WolvoxLineId));
    }

    [Fact]
    public async Task Duzenleme_ToplamDegisirseGerekceZorunlu_PaneleBildirilir_WolvoxUyarisiCikmaz()
    {
        var (rig, id) = await PendingThree();
        using var _ = rig;
        var lines = new[] { Line("Uzaktan Destek · indirimli", 200_000, 1, 2) };   // 3. talep çıkarıldı
        Assert.Equal(422, await Edit(rig, id, null, lines));
        Assert.Equal(422, await Edit(rig, id, "a", lines));
        Assert.Equal(300_000, rig.Store.UzdGet(id)!.NetKurus);
        Assert.Equal(200, await Edit(rig, id, "Anlaşılan indirim", lines));
        var record = rig.Store.UzdGet(id)!;
        Assert.Equal((200_000L, 40_000L, 240_000L), (record.NetKurus!.Value, record.VatKurus!.Value, record.GrossKurus!.Value));
        Assert.Equal(0, rig.Store.UzdLines(id).Single(l => l.TicketNo == 3).LineNo);

        var status = InvoiceJson.Serialize((await rig.Service.StatusAsync(new[] { id }, false, default)).Body);
        Assert.Contains("\"panel_net_kurus\": 300000", status);
        Assert.Contains("Anlaşılan indirim", status.Replace("\\u015F", "ş"));
        Assert.DoesNotContain("muhasebe", status);
        Assert.Contains("\"version\": 1", status);
        Assert.Contains("\"ticket_no\": 3", status);
        // Aynı gövde tekrar gelirse düzenleme yanıtta da döner; panel gövdesi değişmediği için 409 olmaz
        var replay = await rig.Service.SubmitAsync(ThreeLines(), default);
        Assert.Equal(200, replay.Status);
        Assert.Contains("\"panel_net_kurus\": 300000", InvoiceJson.Serialize(replay.Body));

        await rig.Service.ApproveAsync(id, Hash(rig, id), false, null, default);
        Assert.Equal(2000m, Assert.Single(rig.Backend.WrittenItems).UnitPrice);
        Assert.Null(rig.Store.UzdLines(id).Single(l => l.TicketNo == 3).WolvoxLineId);
        rig.Backend.Invoices[9001] = FakeBackend.Detail("PBE2026000000001", "PBE2026000000001", null, net: 2000m);
        await rig.Service.StatusAsync(new[] { id }, false, default);
        Assert.DoesNotContain(UzdAlerts.AmountChangedInWolvox, rig.View(id).Alerts);
    }

    [Fact]
    public async Task Duzenleme_GeriAlinirsaPanelKalemleriYazilir()
    {
        var (rig, id) = await PendingThree();
        using var _ = rig;
        await Edit(rig, id, null, Line("Tek kalem", 300_000, 1, 2, 3));
        Assert.Equal(200, await Edit(rig, id, null, UzdContract.OriginalLines(ThreeLines()).ToArray()));
        var status = InvoiceJson.Serialize((await rig.Service.StatusAsync(new[] { id }, false, default)).Body);
        Assert.Contains("\"adjustment\": null", status);
        await rig.Service.ApproveAsync(id, Hash(rig, id), false, null, default);
        Assert.Equal(new[] { 1000m, 1500m, 500m }, rig.Backend.WrittenItems.Select(i => i.UnitPrice));
    }

    [Theory]
    [InlineData("bilinmeyen")]
    [InlineData("iki-kalemde")]
    [InlineData("bos-baslik")]
    [InlineData("sifir-tutar")]
    [InlineData("emoji")]
    [InlineData("kalemsiz")]
    [InlineData("talepsiz")]
    public async Task Duzenleme_GecersizKalemReddedilir(string kind)
    {
        var (rig, id) = await PendingThree();
        using var _ = rig;
        var lines = kind switch
        {
            "bilinmeyen" => new[] { Line("x", 300_000, 1, 2, 99) },
            "iki-kalemde" => new[] { Line("x", 100_000, 1), Line("y", 200_000, 1, 2, 3) },
            "bos-baslik" => new[] { Line("  ", 300_000, 1, 2, 3) },
            "sifir-tutar" => new[] { Line("x", 0, 1, 2, 3) },
            "emoji" => new[] { Line("x 🙂", 300_000, 1, 2, 3) },
            "kalemsiz" => Array.Empty<UzdEditLine>(),
            _ => new[] { Line("x", 300_000) },
        };
        Assert.Equal(422, await Edit(rig, id, "gerekçe", lines));
        Assert.Null(rig.Store.UzdAdjustmentOf(id));
    }

    [Fact]
    public async Task Duzenleme_OnaylananVeyaReddedilenKayitDegistirilemez()
    {
        var (rig, id) = await Approved();
        using var _ = rig;
        Assert.Equal(409, await Edit(rig, id, "geç", Line("x", 250_000, 123)));
        var (other, otherId) = await PendingThree();
        using var __ = other;
        await other.Service.RejectAsync(otherId, "yanlış", "muhasebe", default);
        Assert.Equal(409, await Edit(other, otherId, null, Line("x", 300_000, 1, 2, 3)));
    }

    // ---------- otomatik yenileme ----------

    private const string PollGuid = "11111111-2222-3333-4444-555555555555";

    private static async Task<(int Pending, string Stamp)> Poll(Rig rig)
    {
        var body = InvoiceJson.Serialize((await rig.Service.ChangesAsync(default)).Body);
        using var json = System.Text.Json.JsonDocument.Parse(body);
        return (json.RootElement.GetProperty("pending").GetInt32(), json.RootElement.GetProperty("stamp").GetString()!);
    }

    private static async Task<(Rig Rig, string Id)> ApprovedInEdm(string edmStatus)
    {
        var (rig, id) = await Approved();
        rig.Backend.Invoices[9001] = FakeBackend.Detail("PBE2026000000001", "PBE2026000000001", PollGuid);
        rig.Backend.Edm[PollGuid.ToUpperInvariant()] = new[] { edmStatus };
        return (rig, id);
    }

    [Fact]
    public async Task Yoklama_DamgaYalnizGorunenBilgiDegisinceDegisir()
    {
        using var rig = new Rig();
        var empty = await Poll(rig);
        Assert.Equal(0, empty.Pending);
        await rig.Service.SubmitAsync(ThreeLines(), default);
        var id = ThreeLines().ExternalId;
        var received = await Poll(rig);
        Assert.Equal(1, received.Pending);
        Assert.NotEqual(empty.Stamp, received.Stamp);
        rig.Clock.Now = rig.Clock.Now.AddMinutes(1);
        Assert.Equal(received.Stamp, (await Poll(rig)).Stamp);

        // Yalnız açıklama değişse de damga değişir (tutar ve kalem sayısı aynı)
        var renamed = UzdContract.OriginalLines(ThreeLines());
        renamed[0].Title = "Uzaktan Destek · yeni açıklama";
        await Edit(rig, id, null, renamed.ToArray());
        var edited = await Poll(rig);
        Assert.NotEqual(received.Stamp, edited.Stamp);

        await rig.Service.RejectAsync(id, "yanlış", "muhasebe", default);
        var rejected = await Poll(rig);
        Assert.Equal(0, rejected.Pending);
        Assert.NotEqual(edited.Stamp, rejected.Stamp);
        Assert.Equal(0, rig.Backend.WolvoxReads);   // yazılmamış kayıt için WOLVOX / EDM sorulmaz
        Assert.Equal(0, rig.Backend.EdmQueries);
    }

    [Fact]
    public async Task Yoklama_WolvoxEnSikOtuzSaniyedeBir_PanelRefreshZorlar()
    {
        var (rig, id) = await ApprovedInEdm("LOAD - SUCCEED");
        using var _ = rig;
        await Poll(rig);
        await Poll(rig);
        await rig.Service.StatusAsync(new[] { id }, false, default);
        Assert.Equal(1, rig.Backend.WolvoxReads);
        rig.Clock.Now = rig.Clock.Now.AddSeconds(30);
        await rig.Service.StatusAsync(new[] { id }, false, default);
        Assert.Equal(2, rig.Backend.WolvoxReads);
        await rig.Service.StatusAsync(new[] { id }, true, default);
        Assert.Equal(3, rig.Backend.WolvoxReads);
        await rig.Service.ListAsync(10, default);   // elle açılan liste her zaman okur
        Assert.Equal(4, rig.Backend.WolvoxReads);
    }

    [Fact]
    public async Task Yoklama_GonderimBekleyenIkiDakikada_GonderilenArtikSorulmaz()
    {
        var (rig, id) = await ApprovedInEdm("LOAD - SUCCEED");
        using var _ = rig;
        var before = (await Poll(rig)).Stamp;
        Assert.Equal(1, rig.Backend.EdmQueries);
        rig.Clock.Now = rig.Clock.Now.AddMinutes(1);
        await Poll(rig);
        Assert.Equal(1, rig.Backend.EdmQueries);

        rig.Backend.Edm[PollGuid.ToUpperInvariant()] = new[] { "SEND - SUCCEED" };
        rig.Clock.Now = rig.Clock.Now.AddMinutes(1);
        var after = (await Poll(rig)).Stamp;
        Assert.Equal(2, rig.Backend.EdmQueries);
        Assert.Equal(UzdStates.Invoiced, rig.View(id).State);
        Assert.NotEqual(before, after);

        var reads = rig.Backend.WolvoxReads;
        rig.Clock.Now = rig.Clock.Now.AddMinutes(20);
        await Poll(rig);
        Assert.Equal((2, reads), (rig.Backend.EdmQueries, rig.Backend.WolvoxReads));
    }

    [Fact]
    public async Task Yoklama_BirGunSonraNormalEdmAraligi()
    {
        var (rig, _) = await ApprovedInEdm("LOAD - SUCCEED");
        using var __ = rig;
        rig.Clock.Now = rig.Clock.Now.AddHours(25);
        await Poll(rig);
        rig.Clock.Now = rig.Clock.Now.AddMinutes(3);
        await Poll(rig);
        Assert.Equal(1, rig.Backend.EdmQueries);
        rig.Clock.Now = rig.Clock.Now.AddMinutes(13);
        await Poll(rig);
        Assert.Equal(2, rig.Backend.EdmQueries);
    }

    [Fact]
    public async Task Yoklama_EdmHatasindaBirDakikaBeklenir_ZorlananSorguBeklemez()
    {
        var (rig, id) = await ApprovedInEdm("LOAD - SUCCEED");
        using var _ = rig;
        rig.Backend.EdmDown = true;
        await rig.Service.StatusAsync(new[] { id }, false, default);
        rig.Clock.Now = rig.Clock.Now.AddSeconds(8);
        await rig.Service.StatusAsync(new[] { id }, false, default);
        await Poll(rig);
        Assert.Equal(1, rig.Backend.EdmQueries);
        await rig.Service.StatusAsync(new[] { id }, true, default);
        Assert.Equal(2, rig.Backend.EdmQueries);
        rig.Clock.Now = rig.Clock.Now.AddSeconds(60);
        await rig.Service.StatusAsync(new[] { id }, false, default);
        Assert.Equal(3, rig.Backend.EdmQueries);
    }

    // ---------- şirket seçimi (001 / 007) ----------

    private sealed class TwoCompanies : IDisposable
    {
        public readonly Rig A = new(company: "001");
        public readonly Rig B = new(company: "007");
        public bool BDown;
        public bool BAllowed = true;

        public UzdHub Hub(bool selectable = true) => new(new[]
        {
            new UzdCompany("001", "Birinci", true, true, "001", () => A.Service),
            new UzdCompany("007", "İkinci", BAllowed, false, "007", () => BDown ? null : B.Service),
        }, selectable, NullLogger<UzdHub>.Instance);

        public void Dispose() { A.Dispose(); B.Dispose(); }
    }

    private static UzdRequest For(string? company, int revision = 1)
    {
        var body = Body(revision);
        body.Company = company;
        return body;
    }

    private static string Json(object value) => InvoiceJson.Serialize(value);

    [Fact]
    public void Sirket_ListesiVarsayilanBasta_HazirDegilseBildirilir_IzinsizGorunmez()
    {
        using var two = new TwoCompanies();
        using var bare = new Rig(new UzdSettings(null, null), "007");
        var list = Json(two.Hub().Companies());
        Assert.True(list.IndexOf("\"001\"", StringComparison.Ordinal) < list.IndexOf("\"007\"", StringComparison.Ordinal));
        Assert.Contains("\"default\": true", list);
        Assert.DoesNotContain("\"ready\": false", list);
        Assert.False(bare.Service.Ready);
        two.BDown = true;
        Assert.Contains("\"ready\": false", Json(two.Hub().Companies()));
        two.BAllowed = false;
        Assert.DoesNotContain("\"007\"", Json(two.Hub().Companies()));
        Assert.False(two.Hub(selectable: false).Selectable);
    }

    [Fact]
    public async Task Sirket_GonderimSecilenSirketeGider_DurumSirketiBildirir()
    {
        using var two = new TwoCompanies();
        var hub = two.Hub();
        var id = Body().ExternalId;
        var sent = await hub.SubmitAsync(For("007"), default);
        Assert.Equal(202, sent.Status);
        Assert.Contains("\"company\": \"007\"", Json(sent.Body));
        Assert.True(two.B.Service.Holds(id));
        Assert.False(two.A.Service.Holds(id));

        var replay = await hub.SubmitAsync(For("007"), default);
        Assert.Equal(200, replay.Status);
        var status = Json((await hub.StatusAsync(new[] { id, "API-UZD-2026-11-0099-S1-R1" }, false, default)).Body);
        Assert.Contains("\"company\": \"007\"", status);
        Assert.Contains("\"found\": false", status);
        Assert.True(status.IndexOf(id, StringComparison.Ordinal) < status.IndexOf("0099", StringComparison.Ordinal));
        Assert.Equal(400, (await hub.StatusAsync(Array.Empty<string>(), false, default)).Status);
    }

    [Fact]
    public async Task Sirket_BelirtilmezseVarsayilan_AcikVarsayilanAyniIcerikSayilir()
    {
        using var two = new TwoCompanies();
        var hub = two.Hub();
        Assert.Equal(202, (await hub.SubmitAsync(For(null), default)).Status);
        Assert.True(two.A.Service.Holds(Body().ExternalId));
        Assert.Equal(200, (await hub.SubmitAsync(For("001"), default)).Status);
        Assert.Equal(200, (await hub.SubmitAsync(For(" "), default)).Status);
        Assert.Equal(UzdContract.BodyHash(For(null)), UzdContract.BodyHash(For("007")));
        var (parsed, _) = UzdContract.Parse(Json(For("007")));
        Assert.Equal("007", parsed!.Company);
        Assert.DoesNotContain("company", Json(For(null)));
    }

    [Theory]
    [InlineData("009")]
    [InlineData("007")]
    public async Task Sirket_IzinsizKod422_KayitAcilmaz(string company)
    {
        using var two = new TwoCompanies { BAllowed = false };
        var result = await two.Hub().SubmitAsync(For(company), default);
        Assert.Equal(422, result.Status);
        Assert.Contains(UzdErrors.CompanyNotAllowed, Json(result.Body));
        Assert.False(two.A.Service.Holds(Body().ExternalId));
        Assert.False(two.B.Service.Holds(Body().ExternalId));
    }

    [Fact]
    public async Task Sirket_AyniKimlikBaskaSirkete409()
    {
        using var two = new TwoCompanies();
        var hub = two.Hub();
        await hub.SubmitAsync(For("007"), default);
        foreach (var other in new[] { "001", null })
        {
            var result = await hub.SubmitAsync(For(other), default);
            Assert.Equal(409, result.Status);
            Assert.Contains(ErrorCodes.DuplicateRequest, Json(result.Body));
        }
        Assert.False(two.A.Service.Holds(Body().ExternalId));
    }

    [Fact]
    public async Task Sirket_AyniDonemIkiSirketeAlinmaz_ReddedilinceDigerineAlinirVeEskiKapanir()
    {
        using var two = new TwoCompanies();
        var hub = two.Hub();
        await hub.SubmitAsync(For("007"), default);
        var blocked = await hub.SubmitAsync(For("001", 2), default);
        Assert.Equal(409, blocked.Status);
        Assert.Contains(UzdErrors.PeriodAlreadyActive, Json(blocked.Body));
        Assert.False(two.A.Service.Holds(For("001", 2).ExternalId));

        await two.B.Service.RejectAsync(Body().ExternalId, "yanlış şirket", "muhasebe", default);
        Assert.Equal(202, (await hub.SubmitAsync(For("001", 2), default)).Status);
        Assert.NotNull(two.B.Store.UzdGet(Body().ExternalId)!.ClosedAt);
    }

    [Fact]
    public async Task Sirket_BasarisizAlimDigerSirketteYeniSurumuEngellemez_Kapanir()
    {
        using var two = new TwoCompanies();
        var hub = two.Hub();
        two.B.Backend.Facts = new UzdCustomerFacts("PBE0500", "ORNEK AS", "€", false);   // açık hatayla biten (serbest) alım
        Assert.Equal(422, (await hub.SubmitAsync(For("007"), default)).Status);
        Assert.Equal(202, (await hub.SubmitAsync(For("001", 2), default)).Status);
        Assert.NotNull(two.B.Store.UzdGet(Body().ExternalId)!.ClosedAt);
    }

    [Fact]
    public async Task Sirket_DigerSirketteYazilmisFaturaSorulamazsa503()
    {
        using var two = new TwoCompanies();
        var hub = two.Hub();
        await hub.SubmitAsync(For("007"), default);
        var id = Body().ExternalId;
        await two.B.Service.ApproveAsync(id, two.B.Store.UzdGet(id)!.BodyHash, false, null, default);
        Assert.Equal(409, (await hub.SubmitAsync(For("001", 2), default)).Status);
        two.B.Backend.WolvoxDown = true;
        Assert.Equal(503, (await hub.SubmitAsync(For("001", 2), default)).Status);
        Assert.False(two.A.Service.Holds(For("001", 2).ExternalId));
    }

    [Fact]
    public async Task Sirket_IzinliSirketKullanilamazsaAlimVeBulunamayanDurum503()
    {
        using var two = new TwoCompanies();
        var hub = two.Hub();
        await hub.SubmitAsync(For(null), default);
        two.BDown = true;
        var submit = await hub.SubmitAsync(For(null, 2), default);
        Assert.Equal(503, submit.Status);
        Assert.Contains(UzdErrors.CompanyUnavailable, Json(submit.Body));
        // Kaydı bulunan kimlik cevaplanır; bulunamayan "yok" sayılmaz
        Assert.Equal(200, (await hub.StatusAsync(new[] { Body().ExternalId }, false, default)).Status);
        Assert.Equal(503, (await hub.StatusAsync(new[] { Body().ExternalId, For(null, 2).ExternalId }, false, default)).Status);
        two.BAllowed = false;   // panelle ilgisi olmayan bozuk şirket gönderimi engellemez
        var other = Body();
        other.PanelCustomerId = 8;
        other.ExternalId = UzdContract.ExternalId(other.Period, 8, 1, 1);
        Assert.Equal(202, (await two.Hub().SubmitAsync(other, default)).Status);
    }

    [Fact]
    public async Task Sirket_EsZamanliIkiSirketGonderimindeBiriAlinir()
    {
        using var two = new TwoCompanies();
        var hub = two.Hub();
        var results = await Task.WhenAll(Task.Run(() => hub.SubmitAsync(For("001"), default)),
            Task.Run(() => hub.SubmitAsync(For("007", 2), default)));
        Assert.Equal(new[] { 202, 409 }, results.Select(r => r.Status).OrderBy(s => s));
    }

    [Fact]
    public void Sirket_AyarlarVeStokKoduMirasAlinmaz()
    {
        var env = new Dictionary<string, string>
        {
            ["COMPANIES"] = "001,007", ["DEFAULT_COMPANY"] = "001", ["PARTNER_ENABLED"] = "true",
            ["PARTNER_COMPANIES"] = " 001, 007 ", ["PARTNER_UZD_STOCK_CODE"] = "ST-BIR", ["PARTNER_UZD_VAT_RATE"] = "20",
        };
        var catalog = CompanyCatalog.FromEnv(env, Path.GetTempPath());
        var second = UzdSettings.FromEnv(catalog.Find("007")!.Env);
        Assert.Null(second.StockCode);
        Assert.Null(second.VatRate);
        Assert.Equal("ST-BIR", UzdSettings.FromEnv(catalog.Default.Env).StockCode);
        env["COMPANY_007_PARTNER_UZD_STOCK_CODE"] = "ST-YEDI";
        Assert.Equal("ST-YEDI", UzdSettings.FromEnv(CompanyCatalog.FromEnv(env, Path.GetTempPath()).Find("007")!.Env).StockCode);

        var partner = PartnerOptions.FromEnv(catalog.Default.Env);
        Assert.True(partner.Allows("001", "001"));
        Assert.True(partner.Allows("007", "001"));
        Assert.False(partner.Allows("009", "001"));
        env.Remove("PARTNER_COMPANIES");
        var single = PartnerOptions.FromEnv(CompanyCatalog.FromEnv(env, Path.GetTempPath()).Default.Env);
        Assert.Empty(single.Companies);
        Assert.True(single.Allows("001", "001"));
        Assert.False(single.Allows("007", "001"));
        Assert.False(PartnerOptions.Disabled.Allows("001", "001"));
    }

    // ---------- cari eşitlemesi ----------

    private sealed class CariRig
    {
        public readonly Clock Clock = new();
        public List<CariRow> Rows = Enumerable.Range(1, 5).Select(i =>
            CariContract.Row(i, $"PBE{i:0000}", $"Firma {i}", null, null, "1234567890", null, true, false)).ToList();
        public bool Down;
        public bool Broken;
        public int Reads;
        public readonly CariSnapshotService Service;

        public CariRig(bool allow007 = false)
        {
            CariSource Source(string id) => new(id, _ =>
            {
                Reads++;
                if (Down) throw new InvalidOperationException("wolvox kapalı");
                return Task.FromResult<IReadOnlyList<CariRow>>(Rows.ToList());
            });
            Service = new CariSnapshotService(new[]
            {
                new CariCompany("001", true, "001", () => Broken ? null : Source("SRC1")),
                new CariCompany("007", allow007, "007", () => Source("SRC7")),
            }, true, NullLogger<CariSnapshotService>.Instance, () => Clock.Now);
        }

        public async Task<(int Status, System.Text.Json.JsonElement Body)> Get(int page = 1, int size = 2, string? snapshot = null,
            string? known = null, string? company = "001")
        {
            var r = await Service.PageAsync(new CariSnapshotRequest { Company = company, Page = page, Size = size, SnapshotId = snapshot, KnownHash = known }, default);
            return (r.Status, System.Text.Json.JsonDocument.Parse(InvoiceJson.Serialize(r.Body)).RootElement.Clone());
        }
    }

    [Fact]
    public void Cari_SatirKurallari_VeOzet()
    {
        var company = CariContract.Row(1, " K1 ", "  ACME A.Ş. ", "x", "y", " 123 456 ", "  ", false, true);
        Assert.Equal(("K1", "ACME A.Ş.", "123 456", (string?)null, false, true),
            (company.Code, company.Name, company.TaxNumber, company.TcNumber, company.Active, company.Deleted));
        Assert.Equal("Ali Veli", CariContract.Row(2, "K2", "", " Ali ", "Veli", null, null, true, false).Name);
        Assert.Equal("", CariContract.Row(3, null, null, null, null, null, null, true, false).Name);
        Assert.Equal(250, CariContract.Row(4, "K4", new string('a', 300), null, null, null, null, true, false).Name.Length);

        var a = CariContract.Row(1, "A", "a", null, null, null, null, true, false);
        var b = CariContract.Row(2, "B", "b", null, null, null, null, true, false);
        Assert.Equal(CariContract.Hash(new[] { a, b }), CariContract.Hash(new[] { b, a }));
        Assert.NotEqual(CariContract.Hash(new[] { a, b }), CariContract.Hash(new[] { a }));
        foreach (var changed in new[] { b with { Code = "C" }, b with { Name = "c" }, b with { TaxNumber = "1" }, b with { TcNumber = "1" },
                     b with { Active = false }, b with { Deleted = true } })
            Assert.NotEqual(CariContract.Hash(new[] { a, b }), CariContract.Hash(new[] { a, changed }));
        Assert.Equal(CariContract.SourceId("HOST", 3050, "C:\\A.FDB"), CariContract.SourceId("host", 3050, "c:\\a.fdb "));
        Assert.NotEqual(CariContract.SourceId("host", 3050, "c:\\a.fdb"), CariContract.SourceId("host", 3050, "c:\\b.fdb"));
    }

    [Fact]
    public async Task Cari_SayfalarAyniGoruntuden_DegisiklikSonrakiTurda()
    {
        var rig = new CariRig();
        var (status, first) = await rig.Get();
        Assert.Equal(200, status);
        Assert.False(first.GetProperty("unchanged").GetBoolean());
        Assert.Equal((5, 3, 1, 2), (first.GetProperty("total").GetInt32(), first.GetProperty("pages").GetInt32(),
            first.GetProperty("page").GetInt32(), first.GetProperty("size").GetInt32()));
        var snapshot = first.GetProperty("snapshot_id").GetString()!;
        var item = first.GetProperty("items")[0];
        Assert.Equal(new[] { "id", "code", "name", "tax_number", "tc_number", "active", "deleted" }, item.EnumerateObject().Select(p => p.Name));
        Assert.Equal(System.Text.Json.JsonValueKind.Null, item.GetProperty("tc_number").ValueKind);

        rig.Rows.RemoveAt(4);   // görüntü alındıktan sonra silinen kart bu turun sayfalarını bozmaz
        var ids = new List<long>();
        for (var page = 1; page <= 3; page++)
            ids.AddRange((await rig.Get(page, snapshot: snapshot)).Body.GetProperty("items").EnumerateArray().Select(i => i.GetProperty("id").GetInt64()));
        Assert.Equal(new long[] { 1, 2, 3, 4, 5 }, ids);
        Assert.Equal(1, rig.Reads);
        Assert.Equal(400, (await rig.Get(4, snapshot: snapshot)).Status);

        var hash = first.GetProperty("hash").GetString()!;
        var (_, changed) = await rig.Get(known: hash);
        Assert.False(changed.GetProperty("unchanged").GetBoolean());
        Assert.Equal(4, changed.GetProperty("total").GetInt32());
        var (_, same) = await rig.Get(known: changed.GetProperty("hash").GetString());
        Assert.True(same.GetProperty("unchanged").GetBoolean());
        Assert.Equal("SRC1", same.GetProperty("source_id").GetString());
        Assert.False(same.TryGetProperty("items", out _));
    }

    [Fact]
    public async Task Cari_GoruntuSuresiDolarVeSirketeBaglidir()
    {
        var rig = new CariRig(allow007: true);
        var snapshot = (await rig.Get()).Body.GetProperty("snapshot_id").GetString()!;
        var (other, error) = await rig.Get(2, snapshot: snapshot, company: "007");
        Assert.Equal(409, other);
        Assert.Equal(CariContract.SnapshotExpired, error.GetProperty("error_code").GetString());
        rig.Clock.Now = rig.Clock.Now.AddMinutes(10);
        Assert.Equal(200, (await rig.Get(2, snapshot: snapshot)).Status);
        rig.Clock.Now = rig.Clock.Now.AddSeconds(1);
        Assert.Equal(409, (await rig.Get(2, snapshot: snapshot)).Status);
        Assert.Equal(409, (await rig.Get(2, snapshot: "yok")).Status);
    }

    [Theory]
    [InlineData("007", 1, 2, 422)]
    [InlineData("009", 1, 2, 422)]
    [InlineData("", 1, 2, 400)]
    [InlineData("001", 0, 2, 400)]
    [InlineData("001", 2, 2, 400)]   // 2. sayfa görüntü kimliği ister
    [InlineData("001", 1, 0, 400)]
    [InlineData("001", 1, 1001, 400)]
    public async Task Cari_IzinVeDogrulama(string company, int page, int size, int status)
    {
        var rig = new CariRig();
        Assert.Equal(status, (await rig.Get(page, size, company: company)).Status);
        Assert.Equal(0, rig.Reads);
    }

    [Fact]
    public async Task Cari_HataVeBosListeBasariSayilmaz()
    {
        var rig = new CariRig { Down = true };
        var (status, body) = await rig.Get();
        Assert.Equal((503, ErrorCodes.WolvoxUnavailable), (status, body.GetProperty("error_code").GetString()));
        rig.Down = false;
        rig.Rows.Clear();
        Assert.Equal(503, (await rig.Get()).Status);
        rig.Broken = true;
        Assert.Equal(UzdErrors.CompanyUnavailable, (await rig.Get()).Body.GetProperty("error_code").GetString());
    }

    [Fact]
    public void Cari_AyarYalnizPanelSirketleriIcinAcar()
    {
        PartnerOptions Options(params (string Key, string Value)[] extra)
        {
            var env = new Dictionary<string, string> { ["PARTNER_ENABLED"] = "true" };
            foreach (var (k, v) in extra) env[k] = v;
            return PartnerOptions.FromEnv(env);
        }

        Assert.Empty(Options().CariCompanies);
        var only = Options(("PARTNER_CARI_COMPANIES", "001,007"));
        Assert.True(only.AllowsCari("001", "001"));
        Assert.False(only.AllowsCari("007", "001"));   // PARTNER_COMPANIES'te yok
        var both = Options(("PARTNER_CARI_COMPANIES", "007"), ("PARTNER_COMPANIES", "001,007"));
        Assert.True(both.AllowsCari("007", "001"));
        Assert.False(both.AllowsCari("001", "001"));   // cari listesinde yok
        Assert.Throws<System.Text.Json.JsonException>(() =>
            System.Text.Json.JsonSerializer.Deserialize<CariSnapshotRequest>("{\"company\":\"001\",\"filter\":1}", InvoiceJson.Options));
    }

    // ---------- kapı ----------

    [Theory]
    [InlineData(9092, "/partner/v1/uzd/invoices", true)]
    [InlineData(9092, "/api/v1/invoices", false)]
    [InlineData(9092, "/gateway/v1/invoices", false)]
    [InlineData(5080, "/partner/v1/uzd/invoices", false)]
    [InlineData(9091, "/partner/v1/uzd/invoices", false)]
    [InlineData(8090, "/partner/v1/uzd/invoices", false)]
    public void PortAyrimi(int port, string path, bool allowed) =>
        Assert.Equal(allowed, WebSetup.PathAllowedOnPort(port, new PathString(path), new HashSet<int> { 8090 }, new HashSet<int> { 9091 },
            new HashSet<int> { 9092 }));

    [Theory]
    [InlineData("http://localhost:9092", 32, true)]
    [InlineData("http://0.0.0.0:9092", 32, false)]   // dışarıya açılamaz
    [InlineData("http://localhost:5080", 32, false)] // API portu
    [InlineData("http://localhost:9092", 10, false)] // anahtar kısa
    public void KapiAyarlari(string url, int keyLength, bool ok)
    {
        var options = new PartnerOptions(true, new[] { url }, new string('p', keyLength), null);
        var web = new WebOptions(false, new[] { "https://0.0.0.0:8443" }, null, null, false, true, 30, "web.db", "x");
        void Validate() => options.Validate(new[] { "http://localhost:5080" }, web, GatewayOptions.Disabled, new string('a', 32),
            new CompanyCatalogView(_ => true));
        if (ok) Validate();
        else Assert.Throws<InvalidOperationException>(Validate);
    }

    [Fact]
    public void HizSiniri_DakikaBasina()
    {
        var now = DateTimeOffset.UtcNow;
        var limit = new PartnerRateLimit(2, () => now);
        Assert.True(limit.Allow());
        Assert.True(limit.Allow());
        Assert.False(limit.Allow());
        now = now.AddMinutes(1);
        Assert.True(limit.Allow());
    }
}
