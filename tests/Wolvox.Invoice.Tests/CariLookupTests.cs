using Microsoft.Extensions.Logging;
using Wolvox.Invoice.Api.Partner;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;
using Wolvox.Invoice.Core.Validation;
using Xunit;

namespace Wolvox.Invoice.Tests;

public class CariLookupTests
{
    private const string Tc = "10000000146";

    /// <summary>9 haneli köke kontrol basamağı ekler.</summary>
    private static string Vkn(int seed)
    {
        var root = (100_000_000 + seed).ToString();
        return Enumerable.Range(0, 10).Select(d => root + d).First(TaxIdValidator.IsValidVkn);
    }

    private static CariRow Card(long id, string? tax, string? tc = null, bool active = true, bool deleted = false) =>
        CariContract.Row(id, $"PBE{id:0000}", $"Gizli Firma {id}", null, null, tax, tc, active, deleted);

    private sealed class Lines : ILogger
    {
        public readonly List<(LogLevel Level, string Text)> All = new();
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;
        public bool IsEnabled(LogLevel logLevel) => true;
        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception, Func<TState, Exception?, string> formatter) =>
            All.Add((logLevel, formatter(state, exception)));
    }

    private sealed class Rig
    {
        public DateTimeOffset Now = new(2026, 12, 1, 10, 0, 0, TimeSpan.FromHours(3));
        public List<CariRow> Rows = new() { Card(1, Vkn(1)), Card(2, null, Tc) };
        public bool Down;
        public bool Broken;
        public int Reads;
        public readonly Lines Log = new();
        public readonly CariLookupService Service;

        public Rig(int limit = 2000, bool allow007 = true)
        {
            CariSource Source(string id) => new(id, _ =>
            {
                Reads++;
                if (Down) throw new InvalidOperationException("wolvox kapalı");
                return Task.FromResult<IReadOnlyList<CariRow>>(Rows.ToList());
            });
            Service = new CariLookupService(new[]
            {
                new CariCompany("001", true, "001", () => Broken ? null : Source("SRC1")),
                new CariCompany("007", allow007, "007", () => Source("SRC7")),
            }, true, limit, Log, () => Now);
        }

        public async Task<(int Status, System.Text.Json.JsonElement Body, int? RetryAfter)> Ask(string? company = "001", params string?[] numbers)
        {
            var r = await Service.LookupAsync(new CariLookupRequest { Company = company, Numbers = numbers.ToList() }, default);
            return (r.Result.Status, System.Text.Json.JsonDocument.Parse(InvoiceJson.Serialize(r.Result.Body)).RootElement.Clone(), r.RetryAfterSeconds);
        }
    }

    private static string Code(System.Text.Json.JsonElement body) => body.GetProperty("error_code").GetString()!;

    [Fact]
    public async Task Cevap_SozlesmeBicimi_HerNumaraBirKez_IstekSirasiyla()
    {
        var rig = new Rig();
        var (status, body, _) = await rig.Ask("001", Tc, Vkn(9), Vkn(1));
        Assert.Equal(200, status);
        Assert.Equal(new[] { "company", "source_id", "taken_at", "results" }, body.EnumerateObject().Select(p => p.Name));
        Assert.Equal(("001", "SRC1"), (body.GetProperty("company").GetString(), body.GetProperty("source_id").GetString()));
        var results = body.GetProperty("results").EnumerateArray().ToList();
        Assert.Equal(new[] { Tc, Vkn(9), Vkn(1) }, results.Select(r => r.GetProperty("number").GetString()));
        Assert.Equal(new[] { 1, 0, 1 }, results.Select(r => r.GetProperty("items").GetArrayLength()));
        Assert.All(results, r => Assert.False(r.GetProperty("truncated").GetBoolean()));
        Assert.Equal(new[] { "id", "code", "name", "tax_number", "tc_number", "active", "deleted" },
            results[0].GetProperty("items")[0].EnumerateObject().Select(p => p.Name));
    }

    [Fact]
    public void Eslesme_IkiAlanda_RakamlarTamEsit_KismiEslesmeYok()
    {
        var n = Vkn(1);
        var spaced = $"{n[..3]} {n[3..6]}.{n[6..]}";
        var rows = new[]
        {
            Card(1, spaced), Card(2, null, n), Card(3, n, n), Card(4, n + "1"), Card(5, n[..9]), Card(6, $"{n} / {Vkn(2)}"),
            Card(7, n, active: false), Card(8, n, deleted: true), Card(9, null),
        };
        var match = CariContract.Match(rows, new[] { n, Vkn(3) });
        Assert.Equal(new long[] { 1, 2, 3, 7, 8 }, match[n].Items.Select(r => r.Id));   // her kart bir kez; pasif ve silinmiş dahil, sonda
        Assert.Equal(spaced, match[n].Items[0].TaxNumber);   // panele ham değer gider
        Assert.False(match[n].Truncated);
        Assert.Empty(match[Vkn(3)].Items);
    }

    [Fact]
    public void Eslesme_ElliKarttanFazlasiKesilir_AktiflerOnde()
    {
        var n = Vkn(1);
        var rows = Enumerable.Range(1, 55).Select(i => Card(i, n, active: i > 3)).Append(Card(100, n)).ToList();
        var match = CariContract.Match(rows, new[] { n })[n];
        Assert.True(match.Truncated);
        Assert.Equal(50, match.Items.Count);
        Assert.All(match.Items, r => Assert.True(r.Active));
        Assert.Equal(4, match.Items[0].Id);
        var exact = CariContract.Match(rows.Take(50), new[] { n })[n];
        Assert.False(exact.Truncated);
        Assert.Equal(new long[] { 1, 2, 3 }, exact.Items.TakeLast(3).Select(r => r.Id));
    }

    [Fact]
    public async Task Dogrulama_BirNumaraGecersizseSonucDonmez_HataNumarayiYazmaz()
    {
        var rig = new Rig(limit: 10);
        var bad = new[] { null, "", "11111111111", "123", " " + Vkn(1), Vkn(1)[..9] + "x", "1234567890123" };
        foreach (var number in bad)
        {
            var (status, body, _) = await rig.Ask("001", Vkn(1), number);
            Assert.Equal((400, ErrorCodes.ValidationError), (status, Code(body)));
            Assert.StartsWith("numbers[1]:", body.GetProperty("errors")[0].GetString());
            Assert.DoesNotContain(Vkn(1), body.ToString());
            Assert.False(body.TryGetProperty("results", out _));
        }
        Assert.Equal(400, (await rig.Ask("001", Vkn(1), Vkn(1))).Status);
        Assert.Equal(400, (await rig.Ask("001")).Status);
        Assert.Equal(400, (await rig.Ask("", Vkn(1))).Status);
        Assert.Equal(400, (await rig.Ask("001", Enumerable.Range(1, 51).Select(Vkn).ToArray())).Status);
        Assert.Equal(400, (await rig.Service.LookupAsync(new CariLookupRequest { Company = "001" }, default)).Result.Status);
        Assert.Equal(0, rig.Reads);
        Assert.Equal(200, (await rig.Ask("001", Enumerable.Range(1, 10).Select(Vkn).ToArray())).Status);   // hatalılar kotadan düşmedi
        Assert.Throws<System.Text.Json.JsonException>(() => System.Text.Json.JsonSerializer.Deserialize<CariLookupRequest>(
            "{\"company\":\"001\",\"numbers\":[],\"name\":\"a\"}", InvoiceJson.Options));
    }

    [Fact]
    public async Task Izin_VeOkumaHatalari_KotadanDusmez()
    {
        var rig = new Rig(limit: 1, allow007: false);
        Assert.Equal(UzdErrors.CompanyNotAllowed, Code((await rig.Ask("007", Vkn(1))).Body));
        Assert.Equal(422, (await rig.Ask("009", Vkn(1))).Status);
        Assert.Equal(0, rig.Reads);
        rig.Broken = true;
        Assert.Equal(UzdErrors.CompanyUnavailable, Code((await rig.Ask("001", Vkn(1))).Body));
        rig.Broken = false;
        rig.Down = true;
        Assert.Equal(ErrorCodes.WolvoxUnavailable, Code((await rig.Ask("001", Vkn(1))).Body));
        rig.Down = false;
        var rows = rig.Rows;
        rig.Rows = new();
        Assert.Equal(503, (await rig.Ask("001", Vkn(1))).Status);   // boş tablo "kart yok" değildir
        rig.Rows = rows;
        Assert.Equal(200, (await rig.Ask("001", Vkn(2))).Status);
    }

    [Fact]
    public async Task Kota_FarkliNumaraVeSirketSayilir_TekrarSerbest_AsanIstekButunuyleReddedilir()
    {
        var rig = new Rig(limit: 3);
        Assert.Equal(200, (await rig.Ask("001", Vkn(1), Vkn(2))).Status);                  // 2
        rig.Now = rig.Now.AddHours(1);
        Assert.Equal(200, (await rig.Ask("007", Vkn(1))).Status);                          // 3: aynı numara, başka şirket
        for (var i = 0; i < 5; i++) Assert.Equal(200, (await rig.Ask("001", Vkn(2), Vkn(1))).Status);   // tekrar düşmez
        var (status, body, retry) = await rig.Ask("001", Vkn(1), Vkn(3));
        Assert.Equal((429, CariContract.QuotaExceeded), (status, Code(body)));
        Assert.False(body.TryGetProperty("results", out _));
        Assert.Equal(24 * 3600, retry);   // Vkn(1) istekte; yer açacak ilk kayıt (007) şimdi sayıldı sayılır
        Assert.Equal(200, (await rig.Ask("001", Vkn(2))).Status);

        rig.Now = rig.Now.AddHours(24).AddSeconds(-1);
        Assert.Equal(429, (await rig.Ask("001", Vkn(3))).Status);
        rig.Now = rig.Now.AddSeconds(1);                                                   // son sorulmalarından 24 saat geçti
        Assert.Equal(200, (await rig.Ask("001", Vkn(3), Vkn(4), Vkn(5))).Status);
    }

    [Fact]
    public void Kota_BeklemeSuresi_YerAcilacakAnaKadar()
    {
        var quota = new CariLookupQuota(3);
        var start = new DateTimeOffset(2026, 12, 1, 0, 0, 0, TimeSpan.Zero);
        Assert.True(quota.TryTake("001", new[] { "a" }, start).Allowed);
        Assert.True(quota.TryTake("001", new[] { "b" }, start.AddHours(2)).Allowed);
        Assert.True(quota.TryTake("001", new[] { "c" }, start.AddHours(4)).Allowed);
        var one = quota.TryTake("001", new[] { "d" }, start.AddHours(5));
        Assert.Equal((false, 3, TimeSpan.FromHours(19)), one);
        Assert.Equal(TimeSpan.FromHours(21), quota.TryTake("001", new[] { "d", "e" }, start.AddHours(5)).RetryAfter);
        Assert.Equal(TimeSpan.FromHours(24), quota.TryTake("001", new[] { "d", "e", "f", "g" }, start.AddHours(5)).RetryAfter);
        Assert.True(quota.TryTake("001", new[] { "d" }, start.AddHours(24)).Allowed);   // reddedilenler kaydedilmedi
    }

    [Fact]
    public async Task Gunluk_YalnizSayi_KotaUyarisiSaatteBir()
    {
        var rig = new Rig(limit: 2);
        await rig.Ask("001", Vkn(1), Tc);
        for (var i = 0; i < 3; i++) await rig.Ask("001", Vkn(3));
        Assert.Single(rig.Log.All, l => l.Level == LogLevel.Warning);
        rig.Now = rig.Now.AddHours(1);
        await rig.Ask("001", Vkn(3));
        Assert.Equal(2, rig.Log.All.Count(l => l.Level == LogLevel.Warning && l.Text.Contains("UYARI cari sorgu kotası")));
        Assert.Contains(rig.Log.All, l => l.Level == LogLevel.Information && l.Text.Contains("2 numara, 2 numarada kart"));
        Assert.All(rig.Log.All, l =>
        {
            Assert.DoesNotContain(Vkn(1), l.Text);
            Assert.DoesNotContain(Vkn(3), l.Text);
            Assert.DoesNotContain(Tc, l.Text);
            Assert.DoesNotContain("Gizli Firma", l.Text);
        });
    }

    [Fact]
    public void HizSiniri_DakikadaOtuz()
    {
        var rig = new Rig();
        for (var i = 0; i < CariLookupService.RequestsPerMinute; i++) Assert.Null(rig.Service.Throttle());
        rig.Now = rig.Now.AddSeconds(20);
        var busy = rig.Service.Throttle();
        Assert.Equal((429, 40), (busy!.Result.Status, busy.RetryAfterSeconds));
        rig.Now = rig.Now.AddSeconds(40);
        Assert.Null(rig.Service.Throttle());
    }

    [Fact]
    public void Ayar_YalnizPanelSirketleriIcinAcar_KotaAyarlanir()
    {
        PartnerOptions Options(params (string Key, string Value)[] extra)
        {
            var env = new Dictionary<string, string> { ["PARTNER_ENABLED"] = "true" };
            foreach (var (k, v) in extra) env[k] = v;
            return PartnerOptions.FromEnv(env);
        }

        Assert.Empty(Options().CariLookupCompanies);
        Assert.Equal(2000, Options().CariLookupDailyLimit);
        var only = Options(("PARTNER_CARI_LOOKUP_COMPANIES", "001,007"), ("PARTNER_CARI_LOOKUP_DAILY_LIMIT", "500"));
        Assert.True(only.AllowsCariLookup("001", "001"));
        Assert.False(only.AllowsCariLookup("007", "001"));   // PARTNER_COMPANIES'te yok
        Assert.Equal(500, only.CariLookupDailyLimit);
        Assert.Empty(only.CariCompanies);   // toplu liste ucu ayrı anahtar
        Assert.False(Options(("PARTNER_CARI_COMPANIES", "001")).AllowsCariLookup("001", "001"));
        foreach (var invalid in new[] { "0", "-5", "çok" })
            Assert.Equal(2000, Options(("PARTNER_CARI_LOOKUP_DAILY_LIMIT", invalid)).CariLookupDailyLimit);
    }
}
