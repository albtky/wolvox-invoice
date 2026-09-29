namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>
/// WOLVOX'a yazılacak satırların planı. Bu fazda yalnızca üretilir ve raporlanır (DRY_RUN);
/// veritabanına uygulayan kod yoktur.
/// </summary>
public sealed class WritePlan
{
    public List<PlanRow> Rows { get; } = new();

    /// <summary>Yazım sırasında alınacak generator değerleri (ad → adet).</summary>
    public List<(string Generator, string Alias)> Generators { get; } = new();

    public List<string> Warnings { get; } = new();

    public PlanRow Add(string table, string alias)
    {
        var row = new PlanRow(table, alias);
        Rows.Add(row);
        return row;
    }

    public GeneratorValue Generator(string generator, string alias)
    {
        Generators.Add((generator, alias));
        return new GeneratorValue(generator, alias);
    }

    public IEnumerable<PlanRow> RowsOf(string table) => Rows.Where(r => r.Table == table);
}

public sealed class PlanRow(string table, string alias)
{
    public string Table { get; } = table;

    /// <summary>Plan içindeki takma ad (ör. FATURA#1, FATURAHR#2).</summary>
    public string Alias { get; } = alias;

    public Dictionary<string, PlanValue> Columns { get; } = new(StringComparer.Ordinal);

    public PlanRow Set(string column, PlanValue value) { Columns[column] = value; return this; }
    public PlanRow Set(string column, string? value) => Set(column, new Literal(value));
    public PlanRow Set(string column, decimal? value) => Set(column, new Literal(value));
    public PlanRow Set(string column, int? value) => Set(column, new Literal(value));
    public PlanRow Set(string column, long? value) => Set(column, new Literal(value));
    public PlanRow Set(string column, DateTime? value) => Set(column, new Literal(value));
}

public abstract record PlanValue;

/// <summary>Sabit değer (string, decimal, int, long, DateTime veya null).</summary>
public sealed record Literal(object? Value) : PlanValue
{
    public override string ToString() => Value switch
    {
        null => "NULL",
        DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.ffff"),
        decimal m => m.ToString(System.Globalization.CultureInfo.InvariantCulture),
        _ => Value.ToString() ?? "",
    };
}

/// <summary>Yazım anında GEN_ID(generator, 1) ile alınacak değer.</summary>
public sealed record GeneratorValue(string Generator, string Alias) : PlanValue
{
    public override string ToString() => $"GEN_ID({Generator}) → {Alias}";
}

/// <summary>Başka bir generator değerine dayanan metin/sayı (ör. 'FT_' || FATURA.BLKODU, sayaç biçimi).</summary>
public sealed record DerivedValue(string Description, string SourceAlias, Func<long, object> Compute) : PlanValue
{
    public override string ToString() => Description;
}
