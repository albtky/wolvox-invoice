using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;
using Wolvox.Invoice.Core.Processing;
using Wolvox.Invoice.Core.Stock;

namespace Wolvox.Invoice.Api.Partner;

/// <summary>Panel kuralları için cari bilgisi. <see cref="CurrencySymbol"/> yalnız döviz takipli caride dolu.</summary>
public sealed record UzdCustomerFacts(string Code, string Name, string? CurrencySymbol, bool PublicInstitution);

/// <summary>Panel servisinin dış dünyası (WOLVOX salt okunur, mevcut fatura akışı, EDM salt okunur). Testte sahtesi kullanılır.</summary>
public interface IUzdBackend
{
    Task<CustomerMatchResult> MatchCustomerAsync(CustomerInfo info, CancellationToken ct);
    Task<UzdCustomerFacts> CustomerFactsAsync(long customerId, CancellationToken ct);

    /// <summary>Bu VKN / TCKN'li silinmemiş cari kartları (pasifler dahil).</summary>
    Task<IReadOnlyList<(string Code, string Name, bool Active)>> CardsWithNumberAsync(string number, CancellationToken ct);
    Task<StockRecord?> StockAsync(string code, CancellationToken ct);
    SubmissionRecord? Record(string externalId);
    Task<ProcessingResult> SubmitAsync(InvoiceRequest request, bool revise, CancellationToken ct);

    /// <summary>Onayda çıkacak sorunlar için ön izleme iletileri (yazım yok; hata alımı durdurmaz).</summary>
    Task<IReadOnlyList<string>> PreviewWarningsAsync(InvoiceRequest request, CancellationToken ct);

    /// <summary>
    /// Onay öncesi hazırlık: saklanan isteğe onay kurunu ve (verildiyse) Mila'da düzenlenen kalemleri koyup yeniden işler (yazım
    /// yok). Yazımı başarısız (FAILED, WOLVOX'a yazılmamış) kayıt da böyle yeniden işlenir. Kayıt yoksa null.
    /// </summary>
    Task<ProcessingResult?> PrepareApprovalAsync(string externalId, decimal? exchangeRate, IReadOnlyList<UzdEditLine>? lines,
        CancellationToken ct);

    /// <summary>Mevcut onay akışı (aynı WriteGuard / DRY_RUN). <paramref name="onLines"/>: SIRA_NO → FATURAHR.BLKODU.</summary>
    Task<InvoiceResponse> ApproveAsync(string externalId, Action<IReadOnlyDictionary<int, long>> onLines, CancellationToken ct);

    Task<IReadOnlyDictionary<long, WolvoxWriteContextReader.InvoiceDetail>> ReadInvoicesAsync(IReadOnlyCollection<long> ids, CancellationToken ct);

    /// <summary>Fatura BLKODU başına carisinin hareketleri (ödeme durumu); cari hareketi olmayan fatura sonuçta yer almaz.</summary>
    Task<IReadOnlyDictionary<long, IReadOnlyList<CariMovement>>> ReadLedgersAsync(IReadOnlyCollection<long> invoiceIds, CancellationToken ct);

    /// <summary>ETTN başına EDM başlık durumları (boş liste = EDM'de kayıt yok). Sorulamayan ETTN sonuçta yer almaz.</summary>
    Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> EdmStatusesAsync(IReadOnlyCollection<string> uuids, CancellationToken ct);
}

public sealed class UzdBackend(InvoiceApiService api, WolvoxReadOnlyDb db, IReadOnlyDictionary<string, string> env, ILogger<UzdBackend> log)
    : IUzdBackend
{
    public Task<CustomerMatchResult> MatchCustomerAsync(CustomerInfo info, CancellationToken ct) =>
        new CustomerMatcher(new FirebirdCustomerLookup(db)).MatchAsync(info, ct);

    public async Task<UzdCustomerFacts> CustomerFactsAsync(long customerId, CancellationToken ct)
    {
        var c = await new WolvoxWriteContextReader(db).ReadCustomerAsync(customerId, ct);
        var name = !string.IsNullOrWhiteSpace(c.TradeName) ? c.TradeName!.Trim()
            : string.Join(' ', new[] { c.FirstName, c.LastName }.Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));
        var symbol = c.CurrencyTracking && !string.IsNullOrWhiteSpace(c.CurrencySymbol) ? c.CurrencySymbol!.Trim() : null;
        return new UzdCustomerFacts(c.Code.Trim(), name, symbol, c.PublicInstitution);
    }

    public async Task<IReadOnlyList<(string Code, string Name, bool Active)>> CardsWithNumberAsync(string number, CancellationToken ct) =>
        await new CardWriteService(db).FindCustomersAsync(number.Length == 10 ? number : null, number.Length == 11 ? number : null, ct);

    public async Task<StockRecord?> StockAsync(string code, CancellationToken ct) =>
        (await new FirebirdStockLookup(db).FindByCodesAsync(new[] { code }, ct)).GetValueOrDefault(code);

    public SubmissionRecord? Record(string externalId) => api.Get(externalId);

    public Task<ProcessingResult> SubmitAsync(InvoiceRequest request, bool revise, CancellationToken ct) =>
        revise ? api.ReviseAsync(request, ct) : api.SubmitAsync(request, ct);

    public async Task<IReadOnlyList<string>> PreviewWarningsAsync(InvoiceRequest request, CancellationToken ct)
    {
        try
        {
            var p = await api.PreviewAsync(request, ct);
            return p.Response.Errors.Concat(p.Response.Warnings).ToList();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Panel alımı: ön izleme yapılamadı ({Error})", ex.GetType().Name);
            return Array.Empty<string>();
        }
    }

    public async Task<ProcessingResult?> PrepareApprovalAsync(string externalId, decimal? exchangeRate, IReadOnlyList<UzdEditLine>? lines,
        CancellationToken ct)
    {
        var record = api.Get(externalId);
        if (record is null || api.RequestOf(externalId) is not { } request) return null;
        request.Invoice.ExchangeRate = exchangeRate;
        if (lines is not null) UzdContract.ApplyLines(request, lines);
        return record.Status == InvoiceStatus.Failed ? await api.SubmitAsync(request, ct) : await api.ReviseAsync(request, ct);
    }

    public Task<InvoiceResponse> ApproveAsync(string externalId, Action<IReadOnlyDictionary<int, long>> onLines, CancellationToken ct) =>
        api.ApproveAsync(externalId, ct, uploadEInvoice: true, onLinesWritten: onLines);

    public async Task<IReadOnlyDictionary<long, WolvoxWriteContextReader.InvoiceDetail>> ReadInvoicesAsync(IReadOnlyCollection<long> ids,
        CancellationToken ct) => await new WolvoxWriteContextReader(db).ReadInvoiceDetailsAsync(ids, ct);

    public async Task<IReadOnlyDictionary<long, IReadOnlyList<CariMovement>>> ReadLedgersAsync(IReadOnlyCollection<long> invoiceIds,
        CancellationToken ct) => await new WolvoxWriteContextReader(db).ReadInvoiceLedgersAsync(invoiceIds, ct);

    public async Task<IReadOnlyDictionary<string, IReadOnlyList<string?>>> EdmStatusesAsync(IReadOnlyCollection<string> uuids, CancellationToken ct)
    {
        var result = new Dictionary<string, IReadOnlyList<string?>>(StringComparer.OrdinalIgnoreCase);
        if (uuids.Count == 0) return result;
        try
        {
            var options = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env);
            await using var client = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(options);
            foreach (var uuid in uuids)
            {
                ct.ThrowIfCancellationRequested();
                var found = await client.GetOutgoingInvoiceAsync(null, uuid, Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.XML, headerOnly: true);
                result[uuid] = found.Select(f => f.HEADER?.STATUS).ToList();
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // Sorulamayanlar sonuçta yer almaz: "kontrol edilemedi" (silinme sayılmaz)
            log.LogWarning("Panel durum sorgusu: EDM okunamadı zincir: {Chain}", ErrorText.Chain(ex));
        }
        return result;
    }
}
