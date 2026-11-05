using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Api.Web;

/// <summary>Müşterinin belge çıktısındaki iletişim bilgileri (WOLVOX cari kartından, salt okunur).</summary>
public sealed record CustomerContact(string? Address, string? TaxOffice, string? Phone, string? Email);

/// <summary>Cari kartından iletişim bilgisi okuyucu. Üretimde WOLVOX; testlerde / deneme sunucusunda sahte (Firebird gerekmez).</summary>
public interface ICustomerContactReader
{
    Task<CustomerContact?> ReadAsync(long customerId, CancellationToken ct);
}

/// <summary>WOLVOX cari kartı (<see cref="CustomerCardUpdater"/>.ReadAsync; salt okunur sorgu).</summary>
public sealed class WolvoxCustomerContactReader(WebCardService cards) : ICustomerContactReader
{
    public async Task<CustomerContact?> ReadAsync(long customerId, CancellationToken ct) => await cards.ReadContactAsync(customerId, ct);
}
