using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Recurring;

namespace Wolvox.Invoice.Tests;

public sealed class RecurringTests : IDisposable
{
    private readonly SubmissionStore _store = SubmissionStore.OpenInMemory();
    private static readonly IReadOnlySet<decimal> Vat = new HashSet<decimal> { 0m, 1m, 10m, 20m };
    private static readonly DateTimeOffset Now = new(2026, 10, 12, 10, 0, 0, TimeSpan.Zero);

    public void Dispose() => _store.Dispose();

    private static RecurringInput Input() => new()
    {
        Title = "Aylık bakım", Category = "MAINTENANCE", CustomerCode = "CR00413", PeriodMonths = 1,
        NextDue = new DateOnly(2026, 10, 15), RemindDays = 7, PriceCurrency = "TRY", Note = "{donem} bakım",
        Lines = { new RecurringLine { StockCode = "ST06042", Quantity = 1, Price = 1000m, VatRate = 20m } },
    };

    private RecurringPlan Plan(string id = "p1", DateOnly? due = null, int months = 1, int anchor = 15)
    {
        var d = due ?? new DateOnly(2026, 10, 15);
        var p = new RecurringPlan(id, "Aylık bakım", "MAINTENANCE", "CR00413", "ABC Yapı", months, anchor, d, 7, "TRY", "{donem} bakım",
            new List<RecurringLine> { new() { StockCode = "ST06042", Description = "Bakım", Quantity = 2, Price = 1000.5m, PriceIncludesVat = true, VatRate = 20m } },
            true, null, null, null, null, "ali", Now, Now);
        _store.InsertRecurring(p);
        return p;
    }

    // ---------- dönem hesabı ----------

    [Theory]
    [InlineData("2026-01-31", 1, 31, "2026-02-28")]   // ay kısa: ayın son günü
    [InlineData("2026-02-28", 1, 31, "2026-03-31")]   // çapa 31: yeniden 31'e döner
    [InlineData("2028-02-29", 12, 29, "2029-02-28")]  // artık yıl
    [InlineData("2026-10-15", 3, 15, "2027-01-15")]   // yıl atlar
    [InlineData("2026-11-30", 1, 30, "2026-12-30")]
    public void Sonraki_donem_capa_gunune_gore(string from, int months, int anchor, string expected) =>
        Assert.Equal(DateOnly.Parse(expected), RecurrenceSchedule.Next(DateOnly.Parse(from), months, anchor));

    [Fact]
    public void Durum_gecikmis_hatirlatma_yaklasan()
    {
        var today = new DateOnly(2026, 10, 12);
        Assert.Equal(DueState.Overdue, RecurrenceSchedule.State(today, new DateOnly(2026, 10, 11), 7));
        Assert.Equal(DueState.Due, RecurrenceSchedule.State(today, today, 0));                    // bugün: pencere 0 gün olsa da zamanı gelmiş
        Assert.Equal(DueState.Due, RecurrenceSchedule.State(today, new DateOnly(2026, 10, 19), 7));
        Assert.Equal(DueState.Upcoming, RecurrenceSchedule.State(today, new DateOnly(2026, 10, 20), 7));
    }

    [Fact]
    public void Donem_adi_ve_not_yer_tutucusu()
    {
        Assert.Equal("Ekim 2026", RecurrenceSchedule.PeriodLabel(new DateOnly(2026, 10, 1), 1));
        Assert.Equal("01.10.2026 – 30.09.2027", RecurrenceSchedule.PeriodLabel(new DateOnly(2026, 10, 1), 12));
        Assert.Equal("Ekim 2026 bakım bedeli", RecurrenceSchedule.ResolveNote("{donem} bakım bedeli", new DateOnly(2026, 10, 15), 1));
        Assert.Null(RecurrenceSchedule.ResolveNote("  ", new DateOnly(2026, 10, 15), 1));
        Assert.Equal("sabit not", RecurrenceSchedule.ResolveNote("sabit not", new DateOnly(2026, 10, 15), 1));
    }

    [Fact]
    public void Dönem_sonunda_kesilen_fatura_onceki_donemi_kapsar()
    {
        // 2027 tarihli yıllık hosting faturası 2026-2027 dönemini kapsar (fatura dönem sonunda kesilir)
        var due = new DateOnly(2027, 6, 8);
        Assert.Equal("08.06.2026 – 07.06.2027", RecurrenceSchedule.PeriodLabel(due, 12, RecurrenceSchedule.BasisEnd));
        Assert.Equal("08.06.2027 – 07.06.2028", RecurrenceSchedule.PeriodLabel(due, 12, RecurrenceSchedule.BasisStart));
        Assert.Equal("08.06.2027 – 07.06.2028", RecurrenceSchedule.PeriodLabel(due, 12));   // varsayılan: başında
        // aylık: fatura Kasım'da dönem sonunda kesiliyorsa dönem Ekim
        Assert.Equal("Ekim 2026", RecurrenceSchedule.PeriodLabel(new DateOnly(2026, 11, 15), 1, RecurrenceSchedule.BasisEnd));
        Assert.Equal("Kasım 2026", RecurrenceSchedule.PeriodLabel(new DateOnly(2026, 11, 15), 1, RecurrenceSchedule.BasisStart));
        Assert.Equal("08.06.2026 – 07.06.2027 hosting",
            RecurrenceSchedule.ResolveNote("{donem} hosting", due, 12, RecurrenceSchedule.BasisEnd));
    }

    [Fact]
    public void Donem_hesabi_depoda_saklanir_ve_gecersiz_deger_reddedilir()
    {
        var p = Plan() with { PeriodBasis = RecurrenceSchedule.BasisEnd };
        _store.UpdateRecurring(p);
        Assert.Equal(RecurrenceSchedule.BasisEnd, _store.GetRecurring("p1")!.PeriodBasis);
        var i = Input();
        i.PeriodBasis = "X";
        Assert.Contains(RecurringValidator.Validate(i, Vat), m => m.Contains("Dönem hesabı"));
        i.PeriodBasis = null;
        Assert.Empty(RecurringValidator.Validate(i, Vat));
    }

    // ---------- doğrulama ----------

    [Fact]
    public void Gecerli_girdi_hata_vermez() => Assert.Empty(RecurringValidator.Validate(Input(), Vat));

    [Fact]
    public void Gecersiz_girdiler()
    {
        var i = Input();
        i.Title = " "; i.Category = "X"; i.CustomerCode = ""; i.PeriodMonths = 0; i.NextDue = null; i.RemindDays = 61; i.PriceCurrency = "EUR";
        i.Lines[0].Quantity = 0; i.Lines[0].VatRate = 8m; i.Lines[0].Price = 1.23456m;
        var e = RecurringValidator.Validate(i, Vat);
        Assert.Contains(e, m => m.StartsWith("Plan adı")); Assert.Contains(e, m => m == "Tür geçersiz.");
        Assert.Contains(e, m => m == "Cari seçin."); Assert.Contains(e, m => m.StartsWith("Periyot"));
        Assert.Contains(e, m => m.StartsWith("İlk fatura")); Assert.Contains(e, m => m.StartsWith("Hatırlatma"));
        Assert.Contains(e, m => m.StartsWith("Fiyat para birimi")); Assert.Contains(e, m => m.Contains("adet"));
        Assert.Contains(e, m => m.Contains("KDV oranı")); Assert.Contains(e, m => m.Contains("4 ondalık"));
    }

    [Fact]
    public void Kalemsiz_plan_gecersiz()
    {
        var i = Input();
        i.Lines.Clear();
        Assert.Contains(RecurringValidator.Validate(i, Vat), m => m.Contains("kalem olmalı"));
    }

    // ---------- depo ----------

    [Fact]
    public void Plan_kaydedilir_ve_okunur()
    {
        Plan();
        var p = Assert.Single(_store.ListRecurring());
        Assert.Equal(new DateOnly(2026, 10, 15), p.NextDue);
        Assert.Equal("Bakım", p.Lines[0].Description);
        Assert.Equal(1000.5m, p.Lines[0].Price);
        Assert.True(p.Lines[0].PriceIncludesVat);
        Assert.Equal("ABC Yapı", _store.GetRecurring("p1")!.CustomerName);
        Assert.Equal(Now, _store.GetRecurring("p1")!.CreatedAt);
        Assert.Null(_store.GetRecurring("yok"));
    }

    [Fact]
    public void Fatura_kesilince_donem_kapanir_ve_plan_ilerler()
    {
        Plan();
        Assert.True(_store.CloseRecurringPeriod("p1", new DateOnly(2026, 10, 15), "INVOICED", "WEB-1", "FT-1", "ali", Now));
        var p = _store.GetRecurring("p1")!;
        Assert.Equal(new DateOnly(2026, 11, 15), p.NextDue);
        Assert.Equal(new DateOnly(2026, 10, 15), p.LastDue);
        Assert.Equal("FT-1", p.LastInvoiceNo);
        Assert.Equal("WEB-1", p.LastExternalId);
        var run = Assert.Single(_store.RecurringRuns("p1", 10));
        Assert.Equal("INVOICED", run.Kind);
    }

    [Fact]
    public void Ayni_donem_iki_kez_kapatilamaz()
    {
        Plan();
        Assert.True(_store.CloseRecurringPeriod("p1", new DateOnly(2026, 10, 15), "INVOICED", "WEB-1", "FT-1", "ali", Now));
        // plan artık 15 Kasım'da: eski dönem için ikinci kapatma reddedilir ve plan değişmez
        Assert.False(_store.CloseRecurringPeriod("p1", new DateOnly(2026, 10, 15), "INVOICED", "WEB-2", "FT-2", "ali", Now));
        Assert.Equal(new DateOnly(2026, 11, 15), _store.GetRecurring("p1")!.NextDue);
        Assert.Equal("FT-1", _store.GetRecurring("p1")!.LastInvoiceNo);
        Assert.Single(_store.RecurringRuns("p1", 10));
    }

    [Fact]
    public void Sirada_olmayan_donem_ya_da_olmayan_plan_kapatilamaz()
    {
        Plan();
        Assert.False(_store.CloseRecurringPeriod("p1", new DateOnly(2026, 11, 15), "INVOICED", "W", "N", "ali", Now));
        Assert.False(_store.CloseRecurringPeriod("yok", new DateOnly(2026, 10, 15), "INVOICED", "W", "N", "ali", Now));
        Assert.Equal(new DateOnly(2026, 10, 15), _store.GetRecurring("p1")!.NextDue);
        Assert.Empty(_store.RecurringRuns("p1", 10));
    }

    [Fact]
    public void Atlanan_donem_son_fatura_bilgisini_korur()
    {
        Plan();
        _store.CloseRecurringPeriod("p1", new DateOnly(2026, 10, 15), "INVOICED", "WEB-1", "FT-1", "ali", Now);
        Assert.True(_store.CloseRecurringPeriod("p1", new DateOnly(2026, 11, 15), "SKIPPED", null, null, "ali", Now));
        var p = _store.GetRecurring("p1")!;
        Assert.Equal(new DateOnly(2026, 12, 15), p.NextDue);
        Assert.Equal("FT-1", p.LastInvoiceNo);                    // atlama son faturayı silmez
        Assert.Equal(new DateOnly(2026, 10, 15), p.LastDue);
        Assert.Equal("SKIPPED", _store.RecurringRuns("p1", 10)[0].Kind);
    }

    [Fact]
    public void Aylik_plan_31inde_ay_sonuna_iner_ve_geri_doner()
    {
        Plan(due: new DateOnly(2027, 1, 31), anchor: 31);
        _store.CloseRecurringPeriod("p1", new DateOnly(2027, 1, 31), "INVOICED", "W1", "N1", "ali", Now);
        Assert.Equal(new DateOnly(2027, 2, 28), _store.GetRecurring("p1")!.NextDue);
        _store.CloseRecurringPeriod("p1", new DateOnly(2027, 2, 28), "INVOICED", "W2", "N2", "ali", Now);
        Assert.Equal(new DateOnly(2027, 3, 31), _store.GetRecurring("p1")!.NextDue);
    }

    [Fact]
    public void Guncelleme_ve_silme()
    {
        var p = Plan();
        Assert.True(_store.UpdateRecurring(p with { Title = "Yeni ad", Active = false, UpdatedAt = Now.AddDays(1) }));
        var g = _store.GetRecurring("p1")!;
        Assert.Equal("Yeni ad", g.Title);
        Assert.False(g.Active);
        Assert.False(_store.UpdateRecurring(p with { Id = "yok" }));
        Assert.True(_store.DeleteRecurring("p1"));
        Assert.False(_store.DeleteRecurring("p1"));
        Assert.Empty(_store.ListRecurring());
    }

    [Fact]
    public void Silinen_planin_gecmisi_de_silinir()
    {
        Plan();
        _store.CloseRecurringPeriod("p1", new DateOnly(2026, 10, 15), "INVOICED", "W", "N", "ali", Now);
        _store.DeleteRecurring("p1");
        Assert.Empty(_store.RecurringRuns("p1", 10));
    }

    [Fact]
    public void Liste_etkin_planlar_once_sonra_tarihe_gore()
    {
        Plan("a", new DateOnly(2026, 12, 1));
        Plan("b", new DateOnly(2026, 10, 1));
        var paused = Plan("c", new DateOnly(2026, 9, 1));
        _store.UpdateRecurring(paused with { Active = false });
        Assert.Equal(["b", "a", "c"], _store.ListRecurring().Select(x => x.Id).ToArray());
    }
}
