using System.Collections.Concurrent;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Partner;

namespace Wolvox.Invoice.Api.Partner;

/// <summary>Panel sorgu cevabı; 429'da <see cref="RetryAfterSeconds"/> doludur.</summary>
public sealed record CariLookupResult(UzdResult Result, int? RetryAfterSeconds = null);

/// <summary>
/// Numarayla cari sorgusu (tek örnek): panel yalnız bildiği vergi / T.C. numaralarının kartlarını alır; liste dökümü yoktur.
/// Numara SQL'e girmez: CARI salt okunur okunup bellekte süzülür. Hız sınırı + günlük farklı numara kotası.
/// WOLVOX'a yazmaz; günlüğe yalnız sayı yazılır (numara, ad ve istek gövdesi yazılmaz).
/// </summary>
public sealed class CariLookupService(IReadOnlyList<CariCompany> companies, bool enabled, int dailyLimit, ILogger log,
    Func<DateTimeOffset>? clock = null)
{
    public const int RequestsPerMinute = 30;
    private static readonly TimeSpan WarnEvery = TimeSpan.FromHours(1);

    private readonly ConcurrentDictionary<string, SemaphoreSlim> _reading = new(StringComparer.OrdinalIgnoreCase);
    private readonly PartnerRateLimit _rate = new(RequestsPerMinute, clock);
    private readonly CariLookupQuota _quota = new(dailyLimit);
    private readonly object _gate = new();
    private DateTimeOffset _warnedAt = DateTimeOffset.MinValue;

    private DateTimeOffset Now => clock?.Invoke() ?? DateTimeOffset.Now;

    /// <summary>PARTNER_CARI_LOOKUP_COMPANIES tanımlı mı; değilse uç yoktur (404).</summary>
    public bool Enabled => enabled;

    private static CariLookupResult Error(int status, string code, string message, int? retryAfter = null) =>
        new(new UzdResult(status, new { error_code = code, errors = new[] { message } }), retryAfter);

    /// <summary>Dakikalık sınır; her istek (hatalı olsa da) sayılır. Sınır aşıldıysa cevap, aşılmadıysa null.</summary>
    public CariLookupResult? Throttle() => _rate.Allow() ? null
        : Error(429, UzdErrors.RateLimited, $"Dakikada en çok {RequestsPerMinute} cari sorgusu.", _rate.RetryAfterSeconds());

    public async Task<CariLookupResult> LookupAsync(CariLookupRequest request, CancellationToken ct)
    {
        var problems = CariContract.Problems(request);
        if (problems.Count > 0)
            return new CariLookupResult(new UzdResult(400, new { error_code = ErrorCodes.ValidationError, errors = problems }));
        var company = companies.FirstOrDefault(c => string.Equals(c.Code, request.Company!.Trim(), StringComparison.OrdinalIgnoreCase));
        if (company is not { Allowed: true })
            return Error(422, UzdErrors.CompanyNotAllowed, "Bu şirket cari sorgusuna açık değil.");
        if (company.Open() is not { } source)
            return Error(503, UzdErrors.CompanyUnavailable, $"{company.Code} şirketi şu an kullanılamıyor.");

        var numbers = request.Numbers!.Select(n => n!).ToList();
        IReadOnlyList<CariRow> rows;
        var gate = _reading.GetOrAdd(company.Code, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            using var _ = CompanyAmbient.Use(company.AmbientCode);
            rows = await source.ReadAll(ct);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            log.LogWarning("Cari sorgusu: şirket {Company} okunamadı ({Error})", company.Code, ex.GetType().Name);
            return Error(503, ErrorCodes.WolvoxUnavailable, "WOLVOX cari listesi şu an okunamıyor.");
        }
        finally
        {
            gate.Release();
        }
        // Boş tablo "kart yok" sayılamaz: panel eldeki kartları silinmiş sanmasın
        if (rows.Count == 0)
        {
            log.LogWarning("Cari sorgusu: şirket {Company} boş liste döndü", company.Code);
            return Error(503, ErrorCodes.WolvoxUnavailable, "WOLVOX boş cari listesi döndü; sonuç uygulanmamalı.");
        }

        var now = Now;
        var (allowed, used, wait) = _quota.TryTake(company.Code, numbers, now);   // yalnız sonuç dönecek istek kotadan düşer
        if (!allowed || used >= _quota.Limit) Warn(company.Code, used, numbers.Count, !allowed, now);
        if (!allowed)
            return Error(429, CariContract.QuotaExceeded, $"Son 24 saatte en çok {_quota.Limit} farklı numara sorulabilir.",
                Math.Max(1, (int)Math.Ceiling(wait.TotalSeconds)));

        var matches = CariContract.Match(rows, numbers);
        log.LogInformation("Cari sorgusu: şirket {Company}, {Asked} numara, {Found} numarada kart",
            company.Code, numbers.Count, matches.Count(m => m.Value.Items.Count > 0));
        return new CariLookupResult(new UzdResult(200, new
        {
            company = company.Code, source_id = source.SourceId, taken_at = now,
            results = numbers.Select(n => new { number = n, truncated = matches[n].Truncated, items = matches[n].Items }).ToList(),
        }));
    }

    /// <summary>Kota uyarısı (yalnız sunucu günlüğü), saatte en çok bir kez.</summary>
    private void Warn(string company, int used, int asked, bool rejected, DateTimeOffset now)
    {
        lock (_gate)
        {
            if (now - _warnedAt < WarnEvery) return;
            _warnedAt = now;
        }
        log.LogWarning("UYARI cari sorgu kotası doldu: şirket {Company}, son 24 saatte {Used}/{Limit} farklı numara, istek {Asked} numara, {Outcome}. "
            + "Panel beklenenden çok sorguluyorsa panel sunucusunu ve anahtarını kontrol edin.",
            company, used, _quota.Limit, asked, rejected ? "REDDEDİLDİ" : "kabul edildi (kota doldu)");
    }
}
