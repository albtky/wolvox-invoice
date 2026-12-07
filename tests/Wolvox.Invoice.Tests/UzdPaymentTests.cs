using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Tests;

/// <summary>Ödeme durumu hesabı: kapalı fatura bağı, sonra tahsilatların en eski borçtan düşülmesi.</summary>
public class UzdPaymentTests
{
    private static CariMovement Debit(long id, int day, decimal amount, string? link = null) =>
        new(id, new DateTime(2026, 11, day), link, amount, 0);

    private static CariMovement Credit(long id, int day, decimal amount, string? link = null) =>
        new(id, new DateTime(2026, 11, day), link, 0, amount);

    private static UzdPayment Pay(long invoice, params CariMovement[] ledger) => UzdPaymentCalculator.Calculate(invoice, ledger);

    private static UzdPayment Expected(string state, long paid, long remaining, string basis = UzdPaymentBases.AccountBalance) =>
        new(state, basis, paid, remaining);

    [Fact]
    public void TekFaturaTekTahsilat_Odendi_DevirSatirlariBakiyeyiBozmaz() =>
        Assert.Equal(Expected("paid", 9_000_000, 0), Pay(16236,
            Debit(1, 1, 8909.60m), Credit(2, 1, 8909.60m), Debit(3, 2, 90000m, "FTO_16236"), Credit(4, 5, 90000m)));

    [Fact]
    public void Tahsilat_EnEskiBorctanDusulur()
    {
        CariMovement[] ledger = { Debit(1, 1, 100m, "FTO_1"), Debit(2, 2, 100m, "FTO_2"), Debit(3, 3, 100m, "FTO_3"), Credit(4, 4, 150m) };
        Assert.Equal(Expected("paid", 10_000, 0), Pay(1, ledger));
        Assert.Equal(Expected("partial", 5_000, 5_000), Pay(2, ledger));
        Assert.Equal(Expected("unpaid", 0, 10_000), Pay(3, ledger));
    }

    [Fact]
    public void FaturadanOnceAlinanAvans_Sayilir() =>
        Assert.Equal(Expected("paid", 10_000, 0), Pay(1, Credit(1, 1, 100m), Debit(2, 2, 100m, "FTO_1")));

    [Fact]
    public void KurusAltiFark_Odendi() =>
        Assert.Equal(Expected("paid", 428_282, 0), Pay(1, Debit(1, 1, 4282.8156m, "FTO_1"), Credit(2, 2, 4282.82m)));

    [Fact]
    public void KapaliFatura_KendiOdemesiyleKapanir_EskiBorcaGitmez()
    {
        CariMovement[] ledger = { Debit(1, 1, 100m, "FTO_1"), Debit(2, 2, 70m, "FTO_2"), Credit(3, 2, 70m, "FTK_2") };
        Assert.Equal(Expected("paid", 7_000, 0, UzdPaymentBases.ClosedInvoice), Pay(2, ledger));
        Assert.Equal(Expected("unpaid", 0, 10_000), Pay(1, ledger));
    }

    [Fact]
    public void KapaliAlis_SatisBorcunuEtkilemez() =>
        Assert.Equal(Expected("unpaid", 0, 10_000), Pay(1,
            Credit(1, 1, 500m, "FTO_9"), Debit(2, 1, 500m, "FTK_9"), Debit(3, 2, 100m, "FTO_1")));

    [Fact]
    public void EksiTutar_KarsiYoneSayilir() =>
        Assert.Equal(Expected("paid", 10_000, 0), Pay(1, Debit(1, 1, 100m, "FTO_1"), Debit(2, 2, -100m)));

    /// <summary>Döviz hesabındaki hareket: TL karşılığı + döviz tutarı.</summary>
    private static CariMovement Fx(CariMovement m, decimal debit, decimal credit, string currency = "$") =>
        m with { Currency = currency, CurrencyDebit = debit, CurrencyCredit = credit };

    [Fact]
    public void CariHareketiYoksa_Belirsiz() => Assert.Equal(UzdPayment.Unknown, Pay(1, Credit(1, 1, 100m)));

    [Fact]
    public void TlHesabiVeDovizHesabi_BirbiriniKapatmaz()
    {
        CariMovement[] ledger =
        {
            Debit(1, 1, 100m, "FTO_1"),
            Fx(Debit(2, 2, 4000m, "FTO_2"), 100m, 0),
            Fx(Credit(3, 3, 4500m), 0, 100m),
        };
        Assert.Equal(Expected("unpaid", 0, 10_000), Pay(1, ledger));
        Assert.Equal(Expected("paid", 400_000, 0), Pay(2, ledger));
        Assert.Equal(Expected("unpaid", 0, 400_000), Pay(2, ledger[0], ledger[1], Credit(3, 3, 4000m)));
    }

    [Fact]
    public void DovizHesabindaKismiOdeme_FaturaTlTutarinaOranlanir() =>
        // 100 $ = 4000 TL fatura, kur değişmiş olarak 25 $ ödenmiş: kalan 3000 TL (ödemenin TL karşılığı dikkate alınmaz)
        Assert.Equal(Expected("partial", 100_000, 300_000), Pay(1,
            Fx(Debit(1, 1, 4000m, "FTO_1"), 100m, 0), Fx(Credit(2, 2, 1200m), 0, 25m)));

    [Fact]
    public void FarkliDovizHesabi_FaturayiKapatmaz() =>
        Assert.Equal(Expected("unpaid", 0, 400_000), Pay(1,
            Fx(Debit(1, 1, 4000m, "FTO_1"), 100m, 0), Fx(Credit(2, 2, 4000m), 0, 100m, "€")));

    [Fact]
    public void HesapAyrimiYapilamiyorsa_Belirsiz()
    {
        var invoice = Fx(Debit(1, 1, 4000m, "FTO_1"), 100m, 0);
        // Birimi boş döviz hareketi
        Assert.Equal(UzdPayment.Unknown, Pay(1, invoice, Fx(Credit(2, 2, 4000m), 0, 100m, "")));
        // Döviz tutarı olmayan döviz faturası
        Assert.Equal(UzdPayment.Unknown, Pay(1, invoice with { CurrencyDebit = 0 }));
        // Kapalı fatura ödemesi diğer hesapta
        Assert.Equal(UzdPayment.Unknown, Pay(1, invoice, Credit(2, 1, 4000m, "FTK_1")));
    }
}
