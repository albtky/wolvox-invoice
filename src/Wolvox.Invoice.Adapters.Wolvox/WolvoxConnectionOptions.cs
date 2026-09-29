using FirebirdSql.Data.FirebirdClient;

namespace Wolvox.Invoice.Adapters.Wolvox;

public sealed class WolvoxConnectionOptions
{
    public required string Host { get; init; }
    public int Port { get; init; } = 3050;
    public required string Database { get; init; }
    public required string User { get; init; }
    public required string Password { get; init; }
    public string Charset { get; init; } = "WIN1254";

    /// <summary>
    /// .env'den okur. target=test → WOLVOX_TEST_* ; target=prod → WOLVOX_*.
    /// </summary>
    public static WolvoxConnectionOptions FromEnv(IReadOnlyDictionary<string, string> env, string target)
    {
        var prefix = target switch
        {
            "test" => "WOLVOX_TEST_",
            "prod" => "WOLVOX_",
            _ => throw new ArgumentException("target test veya prod olmalı", nameof(target)),
        };
        string Req(string key) =>
            env.TryGetValue(key, out var v) && !string.IsNullOrWhiteSpace(v) ? v : throw new InvalidOperationException($".env içinde {key} boş");

        return new WolvoxConnectionOptions
        {
            Host = Req(prefix + "HOST"),
            Port = env.TryGetValue(prefix + "PORT", out var p) && int.TryParse(p, out var port) ? port : 3050,
            Database = Req(target == "test" ? "WOLVOX_TEST_DB" : "WOLVOX_DATABASE"),
            User = Req(prefix + "USER"),
            Password = Req(prefix + "PASSWORD"),
        };
    }

    public string ToConnectionString() => new FbConnectionStringBuilder
    {
        DataSource = Host,
        Port = Port,
        Database = Database,
        UserID = User,
        Password = Password,
        Charset = Charset,
        Dialect = 3,
        Pooling = true,
        ConnectionTimeout = 15,
    }.ToString();

    /// <summary>Loglanabilir açıklama (şifre içermez).</summary>
    public override string ToString() => $"{Host}/{Port}:{Database} (user={User})";
}
