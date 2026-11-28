using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Api.Partner;

/// <summary>Panel kapısının gördüğü şirket. <see cref="Service"/> yapılandırması bozuk şirkette null döner.</summary>
public sealed record UzdCompany(string Code, string Name, bool Allowed, bool IsDefault, string? AmbientCode, Func<UzdService?> Service);

/// <summary>
/// Panel istekleri için şirket koordinatörü (tek örnek). Her şirketin kendi <see cref="UzdService"/>'i ve işlem kaydı vardır;
/// burada yalnız şirket seçilir ve şirketler arası çift fatura koruması uygulanır:
///   - "company" yoksa varsayılan şirket; izin listesinde olmayan kod 422,
///   - external_id ilk gittiği şirkete kalıcıdır,
///   - aynı firma-dönem-sırada herhangi bir şirkette serbest olmayan kayıt varsa yeni revizyon alınmaz,
///   - izinli bir şirket sorulamıyorsa alım 503 ("yok" denmez; panel kilidi açmaz).
/// </summary>
public sealed class UzdHub(IReadOnlyList<UzdCompany> companies, bool selectable, ILogger log)
{
    /// <summary>Alımlar sırayla işlenir: aynı dönem iki şirkete aynı anda alınmasın.</summary>
    private readonly SemaphoreSlim _intake = new(1, 1);

    /// <summary>PARTNER_COMPANIES tanımlı mı; değilse şirket listesi ucu yoktur (panelde seçim gizli kalır).</summary>
    public bool Selectable => selectable;

    /// <summary>Panelin seçebileceği şirketler; varsayılan başta.</summary>
    public IReadOnlyList<object> Companies() => companies.Where(c => c.Allowed).OrderByDescending(c => c.IsDefault)
        .Select(c => (object)new { code = c.Code, name = c.Name, @default = c.IsDefault, ready = c.Service()?.Ready == true })
        .ToList();

    private static UzdResult Error(int status, string code, params string[] errors) => new(status, new { error_code = code, errors });

    private static UzdResult Unavailable(UzdCompany c) => Error(503, UzdErrors.CompanyUnavailable,
        $"{c.Code} şirketi şu an kullanılamıyor; gönderimler denetlenemediği için biraz sonra yeniden deneyin.");

    private static UzdResult StoreUnavailable() => Error(503, ErrorCodes.DbUnavailable, "İşlem kaydı okunamadı.");

    public async Task<UzdResult> SubmitAsync(UzdRequest request, CancellationToken ct)
    {
        var identity = UzdContract.IdentityProblems(request);
        if (identity.Count > 0) return new UzdResult(400, new { error_code = ErrorCodes.ValidationError, errors = identity });

        var asked = request.Company?.Trim();
        var target = string.IsNullOrEmpty(asked) ? companies.FirstOrDefault(c => c.IsDefault)
            : companies.FirstOrDefault(c => string.Equals(c.Code, asked, StringComparison.OrdinalIgnoreCase));
        if (target is not { Allowed: true })
            return Error(422, UzdErrors.CompanyNotAllowed, "Bu şirket panel gönderimine açık değil.");
        request.Company = string.IsNullOrEmpty(asked) ? null : target.Code;

        await _intake.WaitAsync(ct);
        try
        {
            if (target.Service() is not { } service) return Unavailable(target);
            var others = new List<(UzdCompany Company, UzdService Service)>();
            foreach (var c in companies.Where(c => c != target))
            {
                if (c.Service() is { } s) others.Add((c, s));
                else if (c.Allowed) return Unavailable(c);
            }
            foreach (var (c, s) in others)
                if (s.Holds(request.ExternalId))
                    return Error(409, ErrorCodes.DuplicateRequest, $"Bu kimlik daha önce {c.Code} şirketine gönderildi.");

            using var _ = CompanyAmbient.Use(target.AmbientCode);
            return await service.SubmitAsync(request, ct, async token =>
            {
                var release = new List<(UzdService Service, List<string> Ids)>();
                foreach (var (c, s) in others)
                {
                    using var ambient = CompanyAmbient.Use(c.AmbientCode);
                    var (block, releasable) = await s.CheckPeriodAsync(request, token);
                    if (block is not null) return (block, null);
                    if (releasable.Count > 0) release.Add((s, releasable));
                }
                return ((UzdResult?)null, (Action?)(() => release.ForEach(r => r.Service.CloseReleased(r.Ids))));
            });
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            log.LogError("Panel alımı: işlem kaydı okunamadı ({Error})", ex.GetType().Name);
            return StoreUnavailable();
        }
        finally
        {
            _intake.Release();
        }
    }

    /// <summary>İstekte şirket gerekmez: her kimlik kaydın bulunduğu şirketten okunur ve cevapta "company" döner.</summary>
    public async Task<UzdResult> StatusAsync(IReadOnlyList<string>? externalIds, bool refresh, CancellationToken ct)
    {
        if (UzdService.StatusRequestProblem(externalIds) is { } problem) return problem;
        try
        {
            var available = new List<(UzdCompany Company, UzdService Service)>();
            UzdCompany? missing = null;
            foreach (var c in companies)
            {
                if (c.Service() is { } s) available.Add((c, s));
                else if (c.Allowed) missing = c;
            }
            var items = new Dictionary<string, object>(StringComparer.Ordinal);
            var held = externalIds!.Distinct(StringComparer.Ordinal)
                .GroupBy(id => available.FindIndex(a => a.Service.Holds(id))).ToList();
            // Bulunamayan kimlik sorulamayan şirkette olabilir: "yok" denirse panel kilidi açar → 503
            if (missing is not null && held.Any(g => g.Key < 0)) return Unavailable(missing);
            foreach (var group in held)
            {
                if (group.Key < 0)
                {
                    foreach (var id in group) items[id] = new { external_id = id, found = false };
                    continue;
                }
                var (company, service) = available[group.Key];
                using var _ = CompanyAmbient.Use(company.AmbientCode);
                foreach (var (id, item) in await service.StatusItemsAsync(group.ToList(), refresh, ct)) items[id] = item;
            }
            return new UzdResult(200, new { items = externalIds!.Select(id => items[id]).ToList() });
        }
        catch (Microsoft.Data.Sqlite.SqliteException ex)
        {
            log.LogError("Panel durum sorgusu: işlem kaydı okunamadı ({Error})", ex.GetType().Name);
            return StoreUnavailable();
        }
    }
}
