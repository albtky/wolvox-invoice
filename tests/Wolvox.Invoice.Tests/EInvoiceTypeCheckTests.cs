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

    // KAMU: kamu kurumu carisi ⇔ harcama birimi dolu (WEB 2025+: 342/342), e-Fatura temel senaryo, harcama birimi = cari VKN'si
    [Fact]
    public void Kamu_HarcamaBirimiCariVkn_Sorunsuz() =>
        EInvoiceTypeCheck.CheckPublicInstitution(true, 1, 1, TestData.ValidVkn, TestData.ValidVkn);

    [Fact]
    public void KamuDegil_HarcamaBirimsiz_Sorunsuz() =>
        EInvoiceTypeCheck.CheckPublicInstitution(false, 1, 1, TestData.ValidVkn, null);

    [Theory]
    [InlineData(true, 1, 1, null)]        // kamu kurumu ama harcama birimi yok
    [InlineData(false, 1, 1, "VKN")]      // harcama birimi var ama kart kamu kurumu değil (16031 gibi)
    [InlineData(true, 2, 1, "VKN")]       // kamu kurumu e-Arşiv
    [InlineData(true, 1, 2, "VKN")]       // kamu kurumu ticari senaryo
    [InlineData(true, 1, 1, "BASKA")]     // harcama birimi carinin VKN'sinden farklı (14963, gönderilmemiş)
    public void Kamu_DogrulanmamisBirlesim_Durdurulur(bool publicInstitution, int usage, int scenario, string? unit) =>
        Assert.Throws<DocumentTypeException>(() => EInvoiceTypeCheck.CheckPublicInstitution(publicInstitution, usage, scenario, TestData.ValidVkn,
            unit switch { "VKN" => TestData.ValidVkn, "BASKA" => "9990000013", _ => unit }));
}
