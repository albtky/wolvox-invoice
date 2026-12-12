using System.Net;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging.Abstractions;
using Wolvox.Invoice.Api;
using Wolvox.Invoice.Api.Web;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Despatches;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Tests;

/// <summary>e-İrsaliye: kurallar, UBL yaz / oku, servis akışı (sahte cari / stok ve sahte EDM; WOLVOX ve ağ yok).</summary>
public sealed class DespatchTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "despatch-" + Guid.NewGuid().ToString("N"));
    private readonly SubmissionStore _store = SubmissionStore.OpenInMemory();
    private readonly WebUserStore _users = WebUserStore.OpenInMemory();
    private readonly FakeEdm _edm = new();

    public DespatchTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "config"));
        var supplier = new UblParty("VKN", "1234567890", "ÖRNEK SATICI", null, null,
            new UblAddress("Cadde 1", "İZMİT", "KOCAELİ", "Türkiye"), "Alemdar", null, null);
        File.WriteAllText(EdmLocalConfig.SupplierPath(_root), JsonSerializer.Serialize(supplier));
    }

    public void Dispose()
    {
        _store.Dispose();
        try { Directory.Delete(_root, true); } catch (IOException) { /* geçici klasör */ }
    }

    private static DespatchCustomer Customer => new("PBE1", "ÖRNEK ALICI", null, "10000000146", "Örnek", "Alıcı", null, "Sokak 2", "Gebze", "Kocaeli", null, null);

    private sealed class Catalog : IDespatchCatalog
    {
        public Task<DespatchCustomer?> CustomerAsync(string code, CancellationToken ct) => Task.FromResult<DespatchCustomer?>(code == "PBE1" ? Customer : null);
        public Task<DespatchStock?> StockAsync(string code, CancellationToken ct) =>
            Task.FromResult<DespatchStock?>(code == "ST1" ? new DespatchStock("ST1", "Deneme Ürünü", "ADET") : null);
    }

    private sealed class FakeEdm : HttpMessageHandler
    {
        public List<string> Actions { get; } = new();

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var action = request.Headers.GetValues("SOAPAction").Single().Trim('"');
            Actions.Add(action);
            var body = action switch
            {
                "LoginRequest" => "<SESSION_ID>s1</SESSION_ID>",
                "LoadDespatchRequest" => "<REQUEST_RETURN><RETURN_CODE>0</RETURN_CODE></REQUEST_RETURN><DESPATCH ID=\"IRS2026000000001\"/>",
                _ => "",
            };
            return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent($"<s:Envelope xmlns:s=\"http://schemas.xmlsoap.org/soap/envelope/\"><s:Body><r>{body}</r></s:Body></s:Envelope>", Encoding.UTF8, "text/xml"),
            });
        }
    }

    private DespatchService Service(bool edm = false)
    {
        var env = new Dictionary<string, string>();
        if (edm)
        {
            env["EDM_API_URL"] = "https://ornek.invalid/EFaturaEDM/EFaturaEDM.svc";
            env["EDM_API_USER"] = "u";
            env["EDM_API_PASSWORD"] = "p";
            env["EDM_SEND_ENABLED"] = "true";
            env["EDM_DRAFT_ONLY"] = "true";
        }
        return new DespatchService(_store, new Catalog(), env, new IntegrationOptions { DryRun = !edm }, new ApiPaths(_root), _users,
            NullLogger<DespatchService>.Instance, _edm);
    }

    private static DespatchInput Input(bool send = false, string? clientId = null) => new()
    {
        ClientId = clientId ?? Guid.NewGuid().ToString("N"), CustomerCode = "PBE1", VehiclePlate = "41 abc 123", DriverName = "Ali Veli",
        DriverTc = "10000000146", SendToEdm = send, Note = "kapıdan teslim",
        Lines = [new DespatchLineInput { StockCode = "ST1", Quantity = 2.5m }],
    };

    private static JsonElement Json(object o) => JsonSerializer.SerializeToElement(o);

    [Fact]
    public void Kurallar_teslimat_adresini_cari_karttan_alir_hatali_alanlari_bildirir()
    {
        var ok = DespatchRules.Build(Input(), Customer, _ => new DespatchStock("ST1", "Deneme Ürünü", null), DateTime.Now);
        Assert.Empty(ok.Errors);
        Assert.Equal("41ABC123", ok.Draft!.VehiclePlate);
        Assert.Equal("KOCAELİ", ok.Draft.DeliveryCity);
        Assert.Equal("ADET", ok.Draft.Lines[0].Unit);

        var bad = Input();
        bad.VehiclePlate = "yok"; bad.DriverTc = "123"; bad.Lines = [];
        var result = DespatchRules.Build(bad, Customer, _ => null, DateTime.Now);
        Assert.Null(result.Draft);
        Assert.Equal(3, result.Errors.Count);
    }

    [Fact]
    public async Task Kesim_tekrarlanmaz_iptal_edilmeden_silinmez_XML_geri_okunur()
    {
        var svc = Service();
        var input = Input();
        var first = Json(await svc.SubmitAsync(input, "a", null, default));
        Assert.Equal(JsonValueKind.Null, first.GetProperty("error_code").ValueKind);
        var id = first.GetProperty("id").GetInt64();
        var again = Json(await svc.SubmitAsync(input, "a", null, default));
        Assert.True(again.GetProperty("replayed").GetBoolean());
        Assert.Equal(id, again.GetProperty("id").GetInt64());
        Assert.Equal(1, Json(svc.List(null, null, null)).GetProperty("count").GetInt32());

        var xml = svc.Xml("D" + id);
        Assert.Equal(200, xml.Status);
        var parsed = UblDespatch.Parse(Encoding.UTF8.GetString(xml.Content!));
        Assert.Equal("10000000146", parsed.CustomerTaxId);
        Assert.Equal("41ABC123", parsed.Plate);
        Assert.Equal("2.5", Assert.Single(parsed.Lines).Quantity);
        Assert.Equal(200, svc.Excel("D" + id).Status);

        Assert.Equal("NOT_DELETABLE", Json(svc.Delete("D" + id, "a", null)).GetProperty("error_code").GetString());
        Assert.Equal(JsonValueKind.Null, Json(svc.Cancel(id, "a", null)).GetProperty("error_code").ValueKind);
        Assert.Equal(JsonValueKind.Null, Json(svc.Delete("D" + id, "a", null)).GetProperty("error_code").ValueKind);
        Assert.Equal(0, Json(svc.List(null, null, null)).GetProperty("count").GetInt32());
        Assert.Empty(_edm.Actions);
    }

    [Fact]
    public async Task EDM_ye_yalnizca_taslak_yuklenir_ikinci_kez_yuklenmez()
    {
        var svc = Service(edm: true);
        var r = Json(await svc.SubmitAsync(Input(send: true), "a", null, default));
        Assert.True(r.GetProperty("edm_draft").GetBoolean());
        Assert.Equal("IRS2026000000001", r.GetProperty("despatch_no").GetString());
        await svc.RetryAsync(r.GetProperty("id").GetInt64(), "a", null, default);
        Assert.Equal(1, _edm.Actions.Count(a => a == "LoadDespatchRequest"));
        Assert.DoesNotContain(_edm.Actions, a => a.StartsWith("Send", StringComparison.Ordinal) || a.StartsWith("Mark", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Faturaya_baglanan_irsaliye_ikinci_faturaya_baglanmaz_iptal_edilemez()
    {
        var svc = Service();
        var id = Json(await svc.SubmitAsync(Input(), "a", null, default)).GetProperty("id").GetInt64();
        Assert.Null(svc.CheckForInvoice([id], "PBE1"));
        Assert.NotNull(svc.CheckForInvoice([id], "BASKA"));
        svc.RecordInvoiced([id], "WEB-1", "PBS1", "a");
        Assert.NotNull(svc.CheckForInvoice([id], "PBE1"));
        Assert.Equal("LINKED_TO_INVOICE", Json(svc.Cancel(id, "a", null)).GetProperty("error_code").GetString());
    }
}
