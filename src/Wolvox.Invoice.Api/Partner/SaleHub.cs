using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Api.Partner;

/// <summary>Satış kapısının gördüğü şirket. <see cref="Service"/> yapılandırması bozuk şirkette null döner.</summary>
public sealed record SaleCompany(string Code, bool Allowed, string? AmbientCode, Func<SaleService?> Service);

/// <summary>
/// Satış kapısı için şirket koordinatörü (tek örnek). Her şirketin kendi <see cref="SaleService"/>'i ve işlem kaydı vardır;
/// burada yalnız şirket seçilir ve şirketler arası çift fatura koruması uygulanır:
///   - "company" zorunlu; PARTNER_SALES_COMPANIES'te olmayan kod 422,
///   - kimlik ilk gittiği şirkete kalıcıdır,
///   - aynı kaydın herhangi bir şirkette serbest olmayan revizyonu varsa yeni revizyon alınmaz,
///   - izinli bir şirket sorulamıyorsa alım 503 ("yok" denmez).
/// </summary>
public sealed class SaleHub(IReadOnlyList<SaleCompany> companies, ILogger log)
{
    private readonly SemaphoreSlim _intake = new(1, 1);

    public bool Enabled => companies.Any(c => c.Allowed);

    private static UzdResult Unavailable(SaleCompany c) => SaleService.Error(503, SaleErrors.Unavailable,
        $"{c.Code} şirketi şu an kullanılamıyor; biraz sonra yeniden deneyin.");

    public async Task<UzdResult> SubmitAsync(SaleRequest request, string source, CancellationToken ct)
    {
        var identity = SaleContract.IdentityProblems(request, source);
        if (identity.Count > 0) return SaleService.Error(400, ErrorCodes.ValidationError, identity);

        var target = companies.FirstOrDefault(c => c.Allowed && c.Code == request.Company);
        if (target is null) return SaleService.Error(422, UzdErrors.CompanyNotAllowed, $"{request.Company} şirketi satış kapısına açık değil.");

        await _intake.WaitAsync(ct);
        try
        {
            if (target.Service() is not { } service) return Unavailable(target);
            var others = new List<(SaleCompany Company, SaleService Service)>();
            foreach (var c in companies.Where(c => c != target))
            {
                if (c.Service() is { } s) others.Add((c, s));
                else if (c.Allowed) return Unavailable(c);
            }
            foreach (var (c, s) in others)
                if (s.Holds(request.ExternalId))
                    return SaleService.Error(409, ErrorCodes.DuplicateRequest, $"Bu kimlik daha önce {c.Code} şirketine gönderildi.");

            using var _ = CompanyAmbient.Use(target.AmbientCode);
            return await service.SubmitAsync(request, ct, async token =>
            {
                var release = new List<(SaleService Service, List<string> Ids)>();
                foreach (var (c, s) in others)
                {
                    using var ambient = CompanyAmbient.Use(c.AmbientCode);
                    var (block, releasable) = await s.CheckRevisionsAsync(request.ExternalId, token);
                    if (block is not null) return (block, null);
                    if (releasable.Count > 0) release.Add((s, releasable));
                }
                return ((UzdResult?)null, (Action?)(() => release.ForEach(r => r.Service.CloseReleased(r.Ids))));
            });
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            log.LogError("Satış kapısı: işlem kaydı okunamadı ({Error})", ex.GetType().Name);
            return SaleService.Error(503, SaleErrors.Unavailable, "İşlem kaydı okunamadı.");
        }
        finally
        {
            _intake.Release();
        }
    }

    /// <summary>Her kimlik kaydın bulunduğu şirketten okunur. Hiçbir şirkette olmayan kimlik sonuçta yer almaz.</summary>
    public async Task<UzdResult> StatusAsync(IReadOnlyList<string>? externalIds, CancellationToken ct)
    {
        if (externalIds is null || externalIds.Count is 0 or > SaleContract.MaxStatusIds
            || externalIds.Any(i => string.IsNullOrWhiteSpace(i) || i.Length > SaleContract.MaxExternalIdLength))
            return SaleService.Error(400, ErrorCodes.ValidationError, $"external_ids: 1-{SaleContract.MaxStatusIds} kimlik olmalı.");
        try
        {
            var available = new List<(SaleCompany Company, SaleService Service)>();
            SaleCompany? missing = null;
            foreach (var c in companies)
            {
                if (c.Service() is { } s) available.Add((c, s));
                else if (c.Allowed) missing = c;
            }
            var items = new Dictionary<string, object>(StringComparer.Ordinal);
            var held = externalIds.Distinct(StringComparer.Ordinal).GroupBy(id => available.FindIndex(a => a.Service.Holds(id))).ToList();
            // Bulunamayan kimlik sorulamayan şirkette olabilir: "yok" denirse ürün yanlış karar verebilir → 503
            if (missing is not null && held.Any(g => g.Key < 0)) return Unavailable(missing);
            foreach (var group in held.Where(g => g.Key >= 0))
            {
                var (company, service) = available[group.Key];
                using var _ = CompanyAmbient.Use(company.AmbientCode);
                foreach (var (id, item) in await service.StatusItemsAsync(group.ToList(), ct)) items[id] = item;
            }
            return new UzdResult(200, new
            {
                items = externalIds.Distinct(StringComparer.Ordinal).Where(items.ContainsKey).Select(id => items[id]).ToList(),
            });
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            log.LogError("Satış kapısı durum sorgusu: işlem kaydı okunamadı ({Error})", ex.GetType().Name);
            return SaleService.Error(503, SaleErrors.Unavailable, "İşlem kaydı okunamadı.");
        }
    }
}
