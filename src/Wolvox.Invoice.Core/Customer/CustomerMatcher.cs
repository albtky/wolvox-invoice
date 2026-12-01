using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Core.Customer;

/// <summary>WOLVOX CARI kaydı (salt okunur görünüm).</summary>
public sealed record CustomerRecord(
    long Id,             // CARI.BLKODU
    string Code,         // CARI.CARIKODU
    string Name,         // TICARI_UNVANI veya ADI SOYADI
    string? TaxNumber,   // CARI.VERGI_NO
    string? TcNumber,    // CARI.TC_KIMLIK_NO
    int? EInvoiceUsage,  // CARI.EFATURA_KULLAN
    bool HasCardDiscount = false); // CARI.ISKONTO/ISKONTO_ORAN veya ISK1..3_KULLAN/ORAN tanımlı

/// <summary>Aktif ve silinmemiş cari kayıtlarını arar. Uygulamalar sadece okuma yapmalı.</summary>
public interface ICustomerLookup
{
    Task<IReadOnlyList<CustomerRecord>> FindByTaxNumberAsync(string vkn, CancellationToken ct = default);

    /// <summary>WOLVOX şahıs carilerinde TCKN bazen VERGI_NO alanında tutuluyor; ikisine de bakılmalı.</summary>
    Task<IReadOnlyList<CustomerRecord>> FindByTcNumberAsync(string tckn, CancellationToken ct = default);

    Task<IReadOnlyList<CustomerRecord>> FindByCodeAsync(string code, CancellationToken ct = default);
}

public sealed record CustomerMatchResult(CustomerRecord? Customer, string? ErrorCode, string? Message, string? MatchedBy)
{
    public bool Success => Customer is not null;
}

/// <summary>
/// Eşleştirme önceliği (SKILL.md): VKN → TCKN → cari kodu. İsimle eşleştirme yapılmaz.
/// İlk verilen tanımlayıcı karar verir; diğer verilen tanımlayıcılar bulunan kayıtla tutarlı olmalıdır.
/// </summary>
public sealed class CustomerMatcher(ICustomerLookup lookup)
{
    public async Task<CustomerMatchResult> MatchAsync(CustomerInfo info, CancellationToken ct = default)
    {
        IReadOnlyList<CustomerRecord> candidates;
        string by;

        if (!string.IsNullOrWhiteSpace(info.TaxNumber))
        {
            candidates = await lookup.FindByTaxNumberAsync(info.TaxNumber.Trim(), ct);
            by = "tax_number";
        }
        else if (!string.IsNullOrWhiteSpace(info.TcNumber))
        {
            candidates = await lookup.FindByTcNumberAsync(info.TcNumber.Trim(), ct);
            by = "tc_number";
        }
        else if (!string.IsNullOrWhiteSpace(info.Code))
        {
            candidates = await lookup.FindByCodeAsync(info.Code.Trim(), ct);
            by = "code";
        }
        else
        {
            return new(null, ErrorCodes.ValidationError, "Cari tanımlayıcısı yok.", null);
        }

        if (candidates.Count == 0)
            return new(null, ErrorCodes.CustomerNotFound, $"{by} ile aktif cari bulunamadı.", by);
        if (candidates.Count > 1)
            return new(null, ErrorCodes.DuplicateCustomer,
                $"{by} ile {candidates.Count} aktif cari bulundu: {string.Join(", ", candidates.Select(c => $"{c.Code} {c.Name}".Trim()))}.", by);

        var match = candidates[0];

        // Diğer tanımlayıcılar da verildiyse kayıtla çelişmemeli.
        if (!string.IsNullOrWhiteSpace(info.Code) && !string.Equals(info.Code.Trim(), match.Code, StringComparison.Ordinal))
            return new(null, ErrorCodes.CustomerMismatch, $"{by} ile bulunan carinin kodu farklı ({match.Code}).", by);
        if (by == "tax_number" && !string.IsNullOrWhiteSpace(info.TcNumber)
            && !string.Equals(info.TcNumber.Trim(), match.TcNumber, StringComparison.Ordinal))
            return new(null, ErrorCodes.CustomerMismatch, "Bulunan carinin TCKN'si istekle uyuşmuyor.", by);

        return new(match, null, null, by);
    }
}
