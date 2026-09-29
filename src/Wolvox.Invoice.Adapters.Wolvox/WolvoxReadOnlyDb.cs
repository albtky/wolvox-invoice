using System.Data;
using FirebirdSql.Data.FirebirdClient;

namespace Wolvox.Invoice.Adapters.Wolvox;

/// <summary>
/// WOLVOX Firebird DB'sine yalnızca READ ONLY transaction ile erişir.
/// Bu sınıf üzerinden yazma yapılamaz: Firebird, read-only transaction içinde DML'yi reddeder.
/// </summary>
public sealed class WolvoxReadOnlyDb(WolvoxConnectionOptions options)
{
    // WIN1254 gibi Windows kod sayfaları .NET'te varsayılan olarak kayıtlı değil.
    static WolvoxReadOnlyDb() => System.Text.Encoding.RegisterProvider(System.Text.CodePagesEncodingProvider.Instance);

    private static readonly FbTransactionOptions ReadOnlyTx = new()
    {
        TransactionBehavior = FbTransactionBehavior.Read | FbTransactionBehavior.ReadCommitted
                              | FbTransactionBehavior.RecVersion | FbTransactionBehavior.NoWait,
    };

    public WolvoxConnectionOptions Options => options;

    public async Task<T> QueryAsync<T>(string sql, Action<FbParameterCollection>? bind, Func<FbDataReader, Task<T>> read, CancellationToken ct = default)
    {
        await using var conn = new FbConnection(options.ToConnectionString());
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(ReadOnlyTx, ct);
        await using var cmd = new FbCommand(sql, conn, tx);
        bind?.Invoke(cmd.Parameters);
        await using var reader = await cmd.ExecuteReaderAsync(CommandBehavior.Default, ct);
        var result = await read(reader);
        await tx.RollbackAsync(ct);
        return result;
    }

    public static string? GetString(FbDataReader r, int i) => r.IsDBNull(i) ? null : r.GetString(i).TrimEnd();
    public static int? GetInt(FbDataReader r, int i) => r.IsDBNull(i) ? null : Convert.ToInt32(r.GetValue(i));

    /// <summary>DOUBLE PRECISION kolonları decimal'e çevirir (4 hane).</summary>
    public static decimal? GetDecimalFromDouble(FbDataReader r, int i) =>
        r.IsDBNull(i) ? null : Math.Round((decimal)r.GetDouble(i), 4, MidpointRounding.AwayFromZero);
}
