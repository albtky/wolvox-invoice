using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Tests;

/// <summary>Cari kartı (EFATURA_KULLAN) x GİB e-Fatura listesi (EFATURA_FIRMA) x sayaç tutarlılığı.</summary>
public class EInvoiceTypeCheckTests
{
    [Fact]
    public void EFaturaKartiVeListede_Sorunsuz() => Assert.Empty(EInvoiceTypeCheck.Check(1, gibListed: true));

    [Fact]
    public void EArsivKartiVeListedeDegil_Sorunsuz() => Assert.Empty(EInvoiceTypeCheck.Check(2, gibListed: false));

    [Fact]
    public void EFaturaKartiAmaListedeYok_YalnizcaUyari() =>
        Assert.Single(EInvoiceTypeCheck.Check(1, gibListed: false));

    [Fact]
    public void EArsivKartiAmaGibListesinde_Durdurulur() =>
        Assert.Throws<DocumentTypeException>(() => EInvoiceTypeCheck.Check(2, gibListed: true));

    [Theory]
    [InlineData(null)]
    [InlineData(0)]
    [InlineData(3)]
    public void BelgeTuruBelirsiz_Durdurulur(int? usage) =>
        Assert.Throws<DocumentTypeException>(() => EInvoiceTypeCheck.Check(usage, gibListed: false));

    [Theory]
    [InlineData(1)]
    [InlineData(2)]
    public void SatisSayaci_HerIkiTurdeKullanilir(int usage) =>
        EInvoiceTypeCheck.CheckCounter(new InvoiceCounter(22, "SF", 6, null, null, "A"), usage);

    [Fact]
    public void EFaturaSayaci_EArsivCariyeUyumsuz() =>
        Assert.Throws<DocumentTypeException>(() => EInvoiceTypeCheck.CheckCounter(new InvoiceCounter(23, "ESF", 9, "PBE2021", null, null), 2));

    [Fact]
    public void EArsivSayaci_EFaturaCariyeUyumsuz() =>
        Assert.Throws<DocumentTypeException>(() => EInvoiceTypeCheck.CheckCounter(new InvoiceCounter(43, "EASF", 9, "PBA", null, null), 1));
}
