using System.Text.RegularExpressions;
using FirebirdSql.Data.FirebirdClient;
using Wolvox.Invoice.Core.Config;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>
/// Yazma izni kontrolleri. Hepsi sağlanmadıkça WOLVOX'a yazılmaz:
///   - ALLOW_DIRECT_DB_WRITE=true ve DRY_RUN=false
///   - hedef DB, .env'deki WOLVOX_WRITE_ALLOWED_DB ile birebir aynı
///   - hedef DB production (yolu WOLVOX_DATABASE ile aynı; sunucu adresine bakılmaz) ise ayrıca:
///     çağıran production'a yazabilen bir yol olmalı (API servisi; CLI test yazımı asla) ve
///     WOLVOX_ALLOW_PRODUCTION_WRITE=true (kullanıcı kararı 2026-10-04: 001 şirketine geçiş)
/// </summary>
public static class WriteGuard
{
    public const string ProductionFlag = "WOLVOX_ALLOW_PRODUCTION_WRITE";

    /// <summary>Hedef DB production mı (yol, büyük/küçük harf duyarsız; adres yazımı localhost/IP farkıyla kilidi atlatamasın).</summary>
    public static bool IsProduction(IReadOnlyDictionary<string, string> env, WolvoxConnectionOptions target) =>
        env.GetValueOrDefault("WOLVOX_DATABASE") is { } prodDb && !string.IsNullOrWhiteSpace(prodDb)
        && string.Equals(prodDb.Trim(), target.Database.Trim(), StringComparison.OrdinalIgnoreCase);

    public static bool ProductionWriteEnabled(IReadOnlyDictionary<string, string> env) =>
        env.GetValueOrDefault(ProductionFlag)?.Trim().ToLowerInvariant() is "true" or "1";

    public static void Ensure(IntegrationOptions options, IReadOnlyDictionary<string, string> env, WolvoxConnectionOptions target,
        bool productionCapable = false)
    {
        if (!options.AllowDirectDbWrite) throw new InvalidOperationException("Yazma kapalı: ALLOW_DIRECT_DB_WRITE=true değil.");
        if (options.DryRun) throw new InvalidOperationException("Yazma kapalı: DRY_RUN=true.");

        var allowed = env.GetValueOrDefault("WOLVOX_WRITE_ALLOWED_DB");
        if (string.IsNullOrWhiteSpace(allowed))
            throw new InvalidOperationException("Yazma kapalı: .env WOLVOX_WRITE_ALLOWED_DB tanımlı değil.");
        if (!string.Equals(allowed.Trim(), target.Database, StringComparison.OrdinalIgnoreCase))
            throw new InvalidOperationException($"Yazma reddedildi: hedef DB ({target.Database}) WOLVOX_WRITE_ALLOWED_DB ile aynı değil.");

        if (IsProduction(env, target))
        {
            if (!productionCapable)
                throw new InvalidOperationException("Yazma reddedildi: hedef production DB (bu araç production'a yazamaz).");
            if (!ProductionWriteEnabled(env))
                throw new InvalidOperationException($"Yazma reddedildi: hedef production DB ({ProductionFlag}=true değil).");
        }
    }
}

public sealed record ExecutionResult(Dictionary<string, long> Ids, long InvoiceId, string InvoiceNo, int RowsInserted);

/// <summary>
/// Yazma planını tek transaction içinde uygular. Hata olursa ROLLBACK.
/// Not: generator'lar (GEN_ID) transaction dışıdır; rollback olursa alınan numaralar boşta kalır
/// (fatura numarasında atlama olabilir).
/// </summary>
public sealed partial class WolvoxPlanExecutor(WolvoxConnectionOptions target)
{
    [GeneratedRegex("^[A-Z0-9_]+$")]
    private static partial Regex Identifier();

    private static readonly FbTransactionOptions WriteTx = new()
    {
        TransactionBehavior = FbTransactionBehavior.Write | FbTransactionBehavior.ReadCommitted
                              | FbTransactionBehavior.RecVersion | FbTransactionBehavior.Wait,
        WaitTimeout = TimeSpan.FromSeconds(10),
    };

    public async Task<ExecutionResult> ExecuteAsync(WritePlan plan, CancellationToken ct = default)
    {
        var (ids, inserted) = await ExecuteRowsAsync(plan, ct);
        var invoiceRow = plan.RowsOf("FATURA").Single();
        var invoiceNo = (string)Resolve(invoiceRow.Columns["FATURA_NO"], ids)!;
        return new ExecutionResult(ids, ids[InvoicePlanBuilder.InvoiceAlias], invoiceNo, inserted);
    }

    /// <summary>Planı uygular (fatura ya da kart); generator değerleri (takma ad → değer) ve eklenen satır sayısı.</summary>
    public async Task<(Dictionary<string, long> Ids, int Inserted)> ExecuteRowsAsync(WritePlan plan, CancellationToken ct = default)
    {
        foreach (var name in plan.Generators.Select(g => g.Generator).Concat(plan.Rows.Select(r => r.Table))
                     .Concat(plan.Rows.SelectMany(r => r.Columns.Keys)))
            if (!Identifier().IsMatch(name)) throw new InvalidOperationException($"Geçersiz tanımlayıcı: {name}");

        await using var conn = new FbConnection(target.ToConnectionString());
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(WriteTx, ct);
        try
        {
            // 1) generator'lar var mı
            var known = new HashSet<string>(StringComparer.Ordinal);
            await using (var cmd = new FbCommand("SELECT TRIM(RDB$GENERATOR_NAME) FROM RDB$GENERATORS", conn, tx))
            await using (var r = await cmd.ExecuteReaderAsync(ct))
                while (await r.ReadAsync(ct)) known.Add(r.GetString(0));
            var missing = plan.Generators.Select(g => g.Generator).Where(g => !known.Contains(g)).Distinct().ToList();
            if (missing.Count > 0) throw new InvalidOperationException($"Generator yok: {string.Join(", ", missing)}");

            // 2) değerleri al (plan sırasıyla)
            var ids = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var (gen, alias) in plan.Generators)
            {
                await using var cmd = new FbCommand($"SELECT GEN_ID({gen}, 1) FROM RDB$DATABASE", conn, tx);
                ids[alias] = Convert.ToInt64(await cmd.ExecuteScalarAsync(ct));
            }

            // 3) INSERT'ler (plan sırasıyla; NULL değerli kolonlar yazılmaz)
            var inserted = 0;
            foreach (var row in plan.Rows)
            {
                var cols = new List<string>();
                await using var cmd = new FbCommand { Connection = conn, Transaction = tx };
                foreach (var (col, pv) in row.Columns)
                {
                    var value = Resolve(pv, ids);
                    if (value is null) continue;
                    var p = $"@p{cols.Count}";
                    cols.Add(col);
                    cmd.Parameters.Add(p, value);
                }
                cmd.CommandText = $"INSERT INTO {row.Table} ({string.Join(", ", cols)}) VALUES ({string.Join(", ", cols.Select((_, i) => $"@p{i}"))})";
                inserted += await cmd.ExecuteNonQueryAsync(ct);
            }

            await tx.CommitAsync(ct);
            return (ids, inserted);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }
    }

    public static object? Resolve(PlanValue v, IReadOnlyDictionary<string, long> ids) => v switch
    {
        Literal l => l.Value,
        GeneratorValue g => ids[g.Alias],
        DerivedValue d => d.Compute(ids[d.SourceAlias]),
        _ => throw new InvalidOperationException($"Bilinmeyen değer: {v}"),
    };
}
