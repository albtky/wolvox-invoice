namespace Wolvox.Invoice.Adapters.Wolvox.Write;

public sealed class DocumentTypeException(string message) : Exception(message);

/// <summary>
/// e-belge türü tutarlılığı. Sayaç yapılandırmadan gelir (production kararı: WOLVOX_SF, A seri; gönderimde EDM numarası).
/// e-Fatura / e-Arşiv ayrımını gönderimde sayaç değil FATURA.EFATURA_TURU (= CARI.EFATURA_KULLAN: 1 e-Fatura, 2 e-Arşiv) belirler.
///
/// WEB kopyasındaki veri (docs/schema/einvoice-registry-web-raw.txt):
///   - kart e-Arşiv + VKN GİB listesinde (EFATURA_FIRMA): 51 cari → e-Fatura mükellefine e-Arşiv riski → durdurulur
///   - kart e-Fatura + VKN listede yok: 208 cari, 2025+ 434 fatura sorunsuz gönderilmiş → liste eksik, yalnızca uyarı
/// </summary>
public static class EInvoiceTypeCheck
{
    public const int EFatura = 1;
    public const int EArsiv = 2;

    /// <param name="eInvoiceUsage">CARI.EFATURA_KULLAN</param>
    /// <param name="gibListed">VKN/TCKN EFATURA_FIRMA'da var mı</param>
    /// <returns>Uyarılar. Durdurulması gereken durumda <see cref="DocumentTypeException"/>.</returns>
    public static List<string> Check(int? eInvoiceUsage, bool gibListed)
    {
        var warnings = new List<string>();
        switch (eInvoiceUsage)
        {
            case EFatura when !gibListed:
                warnings.Add("Cari kartı e-Fatura kullanıcısı ama VKN/TCKN WOLVOX'taki GİB e-Fatura listesinde yok (liste güncel olmayabilir).");
                break;
            case EFatura:
                break;
            case EArsiv when gibListed:
                throw new DocumentTypeException(
                    "Cari kartında e-Arşiv seçili ama VKN/TCKN GİB e-Fatura mükellef listesinde (EFATURA_FIRMA). " +
                    "e-Fatura mükellefine e-Arşiv kesilmemesi için fatura durduruldu; cari kartındaki e-Fatura bilgisini WOLVOX'ta kontrol edin.");
            case EArsiv:
                break;
            default:
                throw new DocumentTypeException(
                    $"Cari kartında e-Fatura kullanım bilgisi (EFATURA_KULLAN={eInvoiceUsage?.ToString() ?? "boş"}) e-Fatura (1) veya e-Arşiv (2) değil; " +
                    "belge türü belirlenemedi. Cari kartını WOLVOX'ta düzeltin.");
        }
        return warnings;
    }

    /// <summary>
    /// KAMU tutarlılığı. WEB 2025+ (scripts/discovery/kamu-invoice.sql, kamu-buyer.sql): 342 KAMU faturasının hepsinde
    /// CARI.KAMU_KURUMU = 1 + harcama birimi dolu + e-Fatura temel senaryo; kamu kurumu carisinde harcama birimsiz fatura yok;
    /// 341'inde harcama birimi = carinin VKN'si (farklı olan tek fatura 14963 gönderilmemiş). Doğrulanmamış birleşim durdurulur.
    /// </summary>
    /// <param name="scenario">FATURA.EFATURA_SENARYO olacak değer (istek ya da cari kartı)</param>
    public static void CheckPublicInstitution(bool publicInstitution, int? eInvoiceUsage, int? scenario, string? customerTaxNumber,
        string? spendingUnitTaxNumber)
    {
        var unit = string.IsNullOrWhiteSpace(spendingUnitTaxNumber) ? null : spendingUnitTaxNumber.Trim();
        if (!publicInstitution)
        {
            if (unit is not null)
                throw new DocumentTypeException(
                    "invoice.spending_unit_tax_number yalnızca kamu kurumu carisinde kullanılır; cari kartında 'kamu kurumu' (KAMU_KURUMU) işaretli değil.");
            return;
        }
        if (eInvoiceUsage != EFatura || scenario != 1)
            throw new DocumentTypeException(
                "Kamu kurumu carisi: KAMU faturası yalnızca e-Fatura temel senaryoda doğrulandı " +
                $"(cari EFATURA_KULLAN={eInvoiceUsage?.ToString() ?? "boş"}, senaryo={scenario?.ToString() ?? "boş"}).");
        if (unit is null)
            throw new DocumentTypeException(
                "Kamu kurumu carisi: invoice.spending_unit_tax_number (harcama birimi VKN) zorunlu; WOLVOX'taki KAMU faturalarında carinin kendi VKN'si.");
        if (unit != customerTaxNumber?.Trim())
            throw new DocumentTypeException("Harcama birimi VKN'si carinin VKN'sinden farklı; bu KAMU durumu doğrulanmadı.");
    }

    /// <summary>Yapılandırılan sayaç e-belge sayacıysa carinin belge türüyle uyumlu olmalı (SF her iki türde kullanılır).</summary>
    public static void CheckCounter(InvoiceCounter counter, int? eInvoiceUsage)
    {
        var mismatch = counter.Type switch
        {
            "ESF" => eInvoiceUsage != EFatura,
            "EASF" => eInvoiceUsage != EArsiv,
            _ => false,
        };
        if (mismatch)
            throw new DocumentTypeException(
                $"Sayaç {counter.Id} ({counter.Type}) carinin e-belge türüyle (EFATURA_KULLAN={eInvoiceUsage}) uyumsuz.");
    }
}
