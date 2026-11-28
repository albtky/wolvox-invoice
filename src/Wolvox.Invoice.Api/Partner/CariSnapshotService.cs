using System.Collections.Concurrent;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Api.Partner;

/// <summary>Bir şirketin cari kaynağı: parmak izi + tüm listeyi okuyan işlev.</summary>
public sealed record CariSource(string SourceId, Func<CancellationToken, Task<IReadOnlyList<CariRow>>> ReadAll);

/// <summary>Panel kapısının gördüğü şirket. <see cref="Open"/> yapılandırması bozuk şirkette null döner.</summary>
public sealed record CariCompany(string Code, bool Allowed, string? AmbientCode, Func<CariSource?> Open);

/// <summary>
/// Cari listesinin anlık görüntüsü (tek örnek). 1. sayfa WOLVOX'u okur; özet panelinkiyle aynıysa satır gönderilmez, değilse
/// görüntü <see cref="CariContract.SnapshotLifetime"/> boyunca bellekte tutulur ve sayfalar hep aynı görüntüden verilir.
/// Kısmi ya da boş liste hiçbir zaman başarı sayılmaz. WOLVOX'a yazmaz; günlüğe yalnız sayı yazılır.
/// </summary>
public sealed class CariSnapshotService(IReadOnlyList<CariCompany> companies, bool enabled, ILogger log, Func<DateTimeOffset>? clock = null)
{
    private const int KeptPerCompany = 2;

    private sealed record Snapshot(string Id, string Company, string Hash, string SourceId, DateTimeOffset TakenAt, IReadOnlyList<CariRow> Rows);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _reading = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _gate = new();
    private readonly List<Snapshot> _snapshots = new();

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.Now;

    /// <summary>PARTNER_CARI_COMPANIES tanımlı mı; değilse uç yoktur (404).</summary>
    public bool Enabled => enabled;

    private static UzdResult Error(int status, string code, params string[] errors) => new(status, new { error_code = code, errors });

    public async Task<UzdResult> PageAsync(CariSnapshotRequest request, CancellationToken ct)
    {
        var problems = CariContract.Problems(request);
        if (problems.Count > 0) return new UzdResult(400, new { error_code = ErrorCodes.ValidationError, errors = problems });
        var company = companies.FirstOrDefault(c => string.Equals(c.Code, request.Company!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (company is not { Allowed: true })
            return Error(422, UzdErrors.CompanyNotAllowed, "Bu şirket cari eşitlemesine açık değil.");

        if (!string.IsNullOrWhiteSpace(request.SnapshotId))
        {
            var kept = Find(company.Code, request.SnapshotId!);
            return kept is null
                ? Error(409, CariContract.SnapshotExpired, "Anlık görüntü yok ya da süresi dolmuş; 1. sayfadan yeniden başlayın.")
                : Page(kept, request);
        }

        if (company.Open() is not { } source)
            return Error(503, UzdErrors.CompanyUnavailable, $"{company.Code} şirketi şu an kullanılamıyor.");

        var gate = _reading.GetOrAdd(company.Code, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            using var _ = CompanyAmbient.Use(company.AmbientCode);
            IReadOnlyList<CariRow> rows;
            try { rows = await source.ReadAll(ct); }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                log.LogWarning("Cari eşitlemesi: şirket {Company} okunamadı ({Error})", company.Code, ex.GetType().Name);
                return Error(503, ErrorCodes.WolvoxUnavailable, "WOLVOX cari listesi şu an okunamıyor.");
            }
            if (rows.Count == 0)
            {
                log.LogWarning("Cari eşitlemesi: şirket {Company} boş liste döndü", company.Code);
                return Error(503, ErrorCodes.WolvoxUnavailable, "WOLVOX boş cari listesi döndü; eşitleme uygulanmamalı.");
            }
            var hash = CariContract.Hash(rows);
            var now = Now;
            if (string.Equals(request.KnownHash, hash, StringComparison.OrdinalIgnoreCase))
                return new UzdResult(200, new { company = company.Code, unchanged = true, hash, source_id = source.SourceId, taken_at = now });

            var snapshot = new Snapshot(Guid.NewGuid().ToString("N"), company.Code, hash, source.SourceId, now, rows);
            Keep(snapshot);
            log.LogInformation("Cari eşitlemesi: şirket {Company}, {Count} kart", company.Code, rows.Count);
            return Page(snapshot, request);
        }
        finally
        {
            gate.Release();
        }
    }

    private static UzdResult Page(Snapshot s, CariSnapshotRequest request)
    {
        var pages = (s.Rows.Count + request.Size - 1) / request.Size;
        if (request.Page > pages) return Error(400, ErrorCodes.ValidationError, $"page: en fazla {pages}");
        return new UzdResult(200, new
        {
            company = s.Company, unchanged = false, snapshot_id = s.Id, hash = s.Hash, source_id = s.SourceId, taken_at = s.TakenAt,
            total = s.Rows.Count, page = request.Page, pages, size = request.Size,
            items = s.Rows.Skip((request.Page - 1) * request.Size).Take(request.Size).ToList(),
        });
    }

    private Snapshot? Find(string company, string id)
    {
        lock (_gate)
        {
            Prune();
            return _snapshots.FirstOrDefault(s => s.Id == id && string.Equals(s.Company, company, StringComparison.OrdinalIgnoreCase));
        }
    }

    private void Keep(Snapshot snapshot)
    {
        lock (_gate)
        {
            Prune();
            _snapshots.Add(snapshot);
            while (_snapshots.Count(s => s.Company == snapshot.Company) > KeptPerCompany)
                _snapshots.Remove(_snapshots.First(s => s.Company == snapshot.Company));
        }
    }

    private void Prune()
    {
        var now = Now;
        _snapshots.RemoveAll(s => now - s.TakenAt > CariContract.SnapshotLifetime);
    }
}
