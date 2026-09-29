using System.Text;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Processing;

// WOLVOX entegrasyon CLI (salt okunur). WOLVOX'a yazma komutu yoktur.
//   check-connection [--target test|prod]
//   process <invoice.json> [--target test|prod]
Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        Kullanım:
          check-connection [--target test|prod]     WOLVOX DB'ye salt okunur bağlantı testi
          process <invoice.json> [--target test|prod]  Faturayı doğrula/eşleştir/hesapla (WOLVOX'a yazmaz)
          plan <invoice.json> --counter <id> [--at <tarih>] [--user <ad>]   DRY_RUN yazma planı
          compare-golden <invoice.json> --golden <FATURA.BLKODU>           Planı WOLVOX'un kestiği faturayla karşılaştır
        Varsayılan target: test
        """);
    return 0;
}

var target = GetOption(args, "--target") ?? "test";
var envPath = EnvFile.Find(Directory.GetCurrentDirectory())
              ?? throw new InvalidOperationException(".env bulunamadı");
var env = EnvFile.Load(envPath);
var options = IntegrationOptions.FromEnv(env);
var db = new WolvoxReadOnlyDb(WolvoxConnectionOptions.FromEnv(env, target));

try
{
    switch (args[0])
    {
        case "check-connection":
            return await CheckConnection(db);
        case "process":
            if (args.Length < 2) { Console.Error.WriteLine("process <invoice.json>"); return 2; }
            return await Process(args[1], options, db, envPath);
        case "show-invoice":
            if (args.Length < 2) { Console.Error.WriteLine("show-invoice <FATURA.BLKODU>"); return 2; }
            {
                var g = await new GoldenInvoiceReader(db).ReadAsync(long.Parse(args[1]));
                foreach (var (table, rows) in g.Tables)
                    for (var i = 0; i < rows.Count; i++)
                    {
                        Console.WriteLine($"-- {table} #{i + 1}");
                        foreach (var (col, val) in rows[i])
                        {
                            var s = val switch
                            {
                                null => null,
                                string str => str.TrimEnd(),
                                byte[] b => $"<{b.Length} byte>",
                                DateTime d => d.ToString("yyyy-MM-dd HH:mm:ss.ffff"),
                                IFormattable f => f.ToString(null, System.Globalization.CultureInfo.InvariantCulture),
                                _ => val.ToString(),
                            };
                            if (string.IsNullOrEmpty(s) || s == "0") continue;
                            Console.WriteLine($"   {col} = {s}");
                        }
                    }
                return 0;
            }
        case "capture-defaults":
            if (args.Length < 2) { Console.Error.WriteLine("capture-defaults <FATURA.BLKODU> [<FATURA.BLKODU> ...]"); return 2; }
            {
                var ids = args.Skip(1).TakeWhile(a => !a.StartsWith("--")).Select(long.Parse).ToList();
                var refs = new List<GoldenInvoiceReader.GoldenInvoice>();
                foreach (var id in ids) refs.Add(await new GoldenInvoiceReader(db).ReadAsync(id));
                var profile = DefaultValueProfile.Capture(refs);
                var path = Path.Combine(Path.GetDirectoryName(envPath)!, "config", "wolvox-default-zeros.json");
                profile.Save(path);
                foreach (var (t, cols) in profile.Tables) Console.WriteLine($"{t}: {cols.Count} kolon");
                Console.WriteLine($"Yazıldı: {path}");
                return 0;
            }
        case "null-profile":
            // İki faturada NULL ↔ 0/'' farkı olan kolonlar (WOLVOX'un beklediği açık 0'lar eksik mi?)
            if (args.Length < 3) { Console.Error.WriteLine("null-profile <yazılan BLKODU> <WOLVOX referans BLKODU>"); return 2; }
            {
                var a = await new GoldenInvoiceReader(db).ReadAsync(long.Parse(args[1]));
                var b = await new GoldenInvoiceReader(db).ReadAsync(long.Parse(args[2]));
                static bool IsZero(object? v) => v switch
                {
                    string s => s.Length == 0,
                    short or int or long => Convert.ToInt64(v) == 0,
                    double d => d == 0, decimal m => m == 0, _ => false,
                };
                var diffs = 0;
                foreach (var (table, rowsA) in a.Tables)
                {
                    if (!b.Tables.TryGetValue(table, out var rowsB) || rowsA.Count == 0 || rowsB.Count == 0) continue;
                    var ra = rowsA[0]; var rb = rowsB[0];
                    foreach (var col in ra.Keys)
                    {
                        var va = ra[col]; var vb = rb.GetValueOrDefault(col);
                        if (va is null && IsZero(vb)) { Console.WriteLine($"{table}.{col}: yazılan NULL, WOLVOX {(vb is string ? "''" : "0")}"); diffs++; }
                        else if (vb is null && IsZero(va)) { Console.WriteLine($"{table}.{col}: yazılan {(va is string ? "''" : "0")}, WOLVOX NULL"); diffs++; }
                    }
                }
                Console.WriteLine($"NULL/0 farkı: {diffs}");
                return diffs == 0 ? 0 : 3;
            }
        case "write-test":
            if (args.Length < 2) { Console.Error.WriteLine("write-test <invoice.json> --confirm <external_id>"); return 2; }
            return await WriteTest(args, options, db, env, envPath, target);
        case "golden-request":
            if (args.Length < 2) { Console.Error.WriteLine("golden-request <FATURA.BLKODU>"); return 2; }
            return await GoldenRequest(long.Parse(args[1]), db, envPath);
        case "plan":
        case "compare-golden":
            if (args.Length < 2) { Console.Error.WriteLine($"{args[0]} <invoice.json>"); return 2; }
            return await PlanCommand(args[0] == "compare-golden", args, options, db, env, envPath);
        default:
            Console.Error.WriteLine($"Bilinmeyen komut: {args[0]}");
            return 2;
    }
}
catch (Exception ex)
{
    // Bağlantı dizesi/şifre içermemesi için yalnızca tip ve mesaj.
    Console.Error.WriteLine($"HATA: {ex.GetType().Name}: {ex.Message}");
    return 1;
}

static async Task<int> CheckConnection(WolvoxReadOnlyDb db)
{
    Console.WriteLine($"Bağlanılıyor (read-only): {db.Options}");
    var info = await db.QueryAsync(
        """
        SELECT RDB$GET_CONTEXT('SYSTEM', 'ENGINE_VERSION'), MON$ODS_MAJOR || '.' || MON$ODS_MINOR,
               (SELECT RDB$CHARACTER_SET_NAME FROM RDB$DATABASE),
               (SELECT COUNT(*) FROM CARI), (SELECT COUNT(*) FROM STOK), (SELECT COUNT(*) FROM FATURA)
        FROM MON$DATABASE
        """, null, async r =>
        {
            await r.ReadAsync();
            return (Engine: r.GetString(0), Ods: r.GetString(1), Charset: r.GetString(2).Trim(),
                    Cari: r.GetInt64(3), Stok: r.GetInt64(4), Fatura: r.GetInt64(5));
        });
    Console.WriteLine($"Firebird {info.Engine}, ODS {info.Ods}, charset {info.Charset}");
    Console.WriteLine($"CARI={info.Cari} STOK={info.Stok} FATURA={info.Fatura}");

    // Türkçe karakter kontrolü: 'İ' içeren ilk vergi dairesi / il adı
    var sample = await db.QueryAsync(
        "SELECT FIRST 1 VERGI_DAIRESI FROM CARI WHERE VERGI_DAIRESI CONTAINING 'İ'", null,
        async r => await r.ReadAsync() ? WolvoxReadOnlyDb.GetString(r, 0) : null);
    Console.WriteLine($"Türkçe karakter örneği: {sample ?? "(bulunamadı)"}");

    // Transaction'ın sunucu tarafında gerçekten READ ONLY açıldığını izleme tablosundan doğrula.
    var readOnly = await db.QueryAsync(
        "SELECT MON$READ_ONLY FROM MON$TRANSACTIONS WHERE MON$TRANSACTION_ID = CURRENT_TRANSACTION", null,
        async r => await r.ReadAsync() && Convert.ToInt32(r.GetValue(0)) == 1);
    if (!readOnly)
    {
        Console.WriteLine("UYARI: transaction READ ONLY değil!");
        return 1;
    }
    Console.WriteLine("Read-only transaction doğrulandı (MON$TRANSACTIONS.MON$READ_ONLY = 1)");
    return 0;
}

static async Task<int> Process(string file, IntegrationOptions options, WolvoxReadOnlyDb db, string envPath)
{
    var request = InvoiceJson.Deserialize(await File.ReadAllTextAsync(file));
    var storePath = Path.IsPathRooted(options.SubmissionDbPath)
        ? options.SubmissionDbPath
        : Path.Combine(Path.GetDirectoryName(envPath)!, options.SubmissionDbPath);
    using var store = SubmissionStore.OpenFile(storePath);

    var processor = new InvoiceProcessor(options, store, new FirebirdCustomerLookup(db), new FirebirdStockLookup(db));
    var result = await processor.ProcessAsync(request);
    Console.WriteLine(InvoiceJson.Serialize(result));
    return result.Status == InvoiceStatus.Failed ? 1 : 0;
}

// DRY_RUN: yazma planını üretir (ve istenirse referans faturayla karşılaştırır). WOLVOX'a yazmaz.
static async Task<int> PlanCommand(bool compare, string[] args, IntegrationOptions options, WolvoxReadOnlyDb db,
    IReadOnlyDictionary<string, string> env, string envPath)
{
    var request = InvoiceJson.Deserialize(await File.ReadAllTextAsync(args[1]));

    // Doğrulama + eşleştirme + hesap. Geçici bellek içi depo: external_id kalıcı depoda harcanmaz.
    using var scratch = SubmissionStore.OpenInMemory();
    var processed = await new InvoiceProcessor(options, scratch, new FirebirdCustomerLookup(db), new FirebirdStockLookup(db))
        .ProcessAsync(request);
    if (processed.Status == InvoiceStatus.Failed)
    {
        Console.WriteLine(InvoiceJson.Serialize(processed));
        return 1;
    }

    GoldenInvoiceReader.GoldenInvoice? golden = null;
    if (compare)
    {
        var gid = long.Parse(GetOption(args, "--golden") ?? throw new ArgumentException("--golden <FATURA.BLKODU> gerekli"));
        golden = await new GoldenInvoiceReader(db).ReadAsync(gid);
    }
    var (plan, counter, rate, user) = await BuildPlan(request, processed, db, env, args, golden);

    Console.WriteLine($"DRY_RUN yazma planı (WOLVOX'a yazılmadı) — sayaç {counter.Id} ({counter.Type}), kur {(rate is null ? "-" : $"{rate.Symbol} {rate.Sell} @ {rate.Date:yyyy-MM-dd HH:mm}")}, kullanıcı {user}");
    Console.WriteLine($"Generator'lar: {string.Join(", ", plan.Generators.GroupBy(g => g.Generator).Select(g => $"{g.Key}×{g.Count()}"))}");
    foreach (var w in plan.Warnings) Console.WriteLine($"UYARI: {w}");

    if (!compare)
    {
        foreach (var row in plan.Rows)
        {
            Console.WriteLine($"-- {row.Alias} ({row.Table})");
            foreach (var (col, val) in row.Columns) Console.WriteLine($"   {col} = {val}");
        }
        return 0;
    }

    var results = PlanComparer.Compare(plan, golden!, counter);
    var md = PlanComparer.ToMarkdown(results, golden!.Id, plan.Warnings);
    var reportDir = Path.Combine(Path.GetDirectoryName(envPath)!, "docs", "diff");
    Directory.CreateDirectory(reportDir);
    var reportPath = Path.Combine(reportDir, $"plan-vs-golden-{golden.Id}.md");
    await File.WriteAllTextAsync(reportPath, md);

    foreach (var grp in results.GroupBy(r => r.Verdict)) Console.WriteLine($"{grp.Key}: {grp.Count()}");
    Console.WriteLine($"Rapor: {reportPath}");
    return results.Any(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan) ? 3 : 0;
}

// Plan için bağlamı (ayar, sayaç, cari/stok, kur) salt okunur okur ve planı üretir.
static async Task<(WritePlan Plan, InvoiceCounter Counter, ExchangeRate? Rate, string User)> BuildPlan(
    InvoiceRequest request, ProcessingResult processed, WolvoxReadOnlyDb db, IReadOnlyDictionary<string, string> env,
    string[] args, GoldenInvoiceReader.GoldenInvoice? golden)
{
    var reader = new WolvoxWriteContextReader(db);
    var goldenHead = golden?.Tables["FATURA"][0];

    var counterId = GetOption(args, "--counter") is { } c ? long.Parse(c)
        : goldenHead?["BLSAYACKODU"] is { } gc ? Convert.ToInt64(gc)
        : env.TryGetValue("WOLVOX_COUNTER_ID", out var ec) && long.TryParse(ec, out var ecv) ? ecv
        : throw new ArgumentException("--counter <FATURAFISSAYAC.BLKODU> veya .env WOLVOX_COUNTER_ID gerekli");
    var at = GetOption(args, "--at") is { } a ? DateTime.Parse(a, System.Globalization.CultureInfo.InvariantCulture)
        : goldenHead?["TARIHI"] is DateTime gt ? gt
        : DateTime.Now;
    var user = GetOption(args, "--user")
        ?? (goldenHead?["KAYDEDEN"] as string)?.Trim()
        ?? env.GetValueOrDefault("WOLVOX_WRITE_USER", "ENTEGRASYON");

    var settings = await reader.ReadSettingsAsync();
    var counter = await reader.ReadCounterAsync(counterId);
    var customer = await reader.ReadCustomerAsync(processed.Customer!.Id);
    var stocks = await reader.ReadStocksAsync(request.Items.Select(i => i.StockCode.Trim()).ToList());
    var rate = customer.CurrencyTracking && !string.IsNullOrEmpty(customer.CurrencySymbol)
        ? await reader.ReadRateAsync(customer.CurrencySymbol, at)
        : null;

    // Dövizli/dövizsiz: referansta faturanın kendisinden; aksi halde istekteki invoice.currency_tracking,
    // o da yoksa .env WOLVOX_CURRENCY_TRACKING (cari|off, varsayılan cari)
    var tracking = goldenHead is not null
        ? Convert.ToInt32(goldenHead["DOVIZ_KULLAN"] ?? 0) == 1
        : request.Invoice.CurrencyTracking
          ?? !string.Equals(env.GetValueOrDefault("WOLVOX_CURRENCY_TRACKING", "cari"), "off", StringComparison.OrdinalIgnoreCase);
    var cash = GetOption(args, "--cash")
        ?? (golden?.Tables["CARIHR"].FirstOrDefault(r => (r["ENTEGRASYON"] as string)?.StartsWith("FTK_") == true)?["KASA_ADI"] as string)?.Trim()
        ?? env.GetValueOrDefault("WOLVOX_CASH_NAME");

    var plan = InvoicePlanBuilder.Build(new InvoicePlanBuilder.Input(
        request, processed.Calculation!, customer, stocks, settings, counter, rate, at, user, tracking, cash));
    return (plan, counter, rate, user);
}

// WEB test DB'sine TEK fatura yazar. Koşullar: .env izinleri (WriteGuard) + --confirm <external_id>.
static async Task<int> WriteTest(string[] args, IntegrationOptions options, WolvoxReadOnlyDb db,
    IReadOnlyDictionary<string, string> env, string envPath, string target)
{
    if (target != "test") { Console.Error.WriteLine("write-test yalnızca --target test ile çalışır."); return 2; }
    var request = InvoiceJson.Deserialize(await File.ReadAllTextAsync(args[1]));
    if (GetOption(args, "--confirm") != request.ExternalId)
    {
        Console.Error.WriteLine($"Onay eksik: yazmak için --confirm {request.ExternalId} verin.");
        return 2;
    }
    WriteGuard.Ensure(options, env, db.Options);

    var root = Path.GetDirectoryName(envPath)!;
    var profilePath = Path.Combine(root, "config", "wolvox-default-zeros.json");
    if (!File.Exists(profilePath)) { Console.Error.WriteLine($"Varsayılan profil yok: {profilePath} (capture-defaults çalıştırın)"); return 2; }
    var profile = DefaultValueProfile.Load(profilePath);

    var storePath = Path.IsPathRooted(options.SubmissionDbPath) ? options.SubmissionDbPath : Path.Combine(root, options.SubmissionDbPath);
    using var store = SubmissionStore.OpenFile(storePath);

    // 1) doğrula / eşleştir / hesapla / external_id rezerve et (kalıcı depo: duplicate koruması)
    var processed = await new InvoiceProcessor(options, store, new FirebirdCustomerLookup(db), new FirebirdStockLookup(db)).ProcessAsync(request);
    if (processed.Status is not (InvoiceStatus.ApprovalRequired or InvoiceStatus.Ready))
    {
        Console.WriteLine(InvoiceJson.Serialize(processed));
        return 1;
    }
    foreach (var w in processed.Warnings) Console.WriteLine($"UYARI: {w}");

    // 2) plan + varsayılan 0/'' profili
    var (plan, counter, rate, user) = await BuildPlan(request, processed, db, env, args, null);
    var filled = profile.Apply(plan);
    foreach (var w in plan.Warnings) Console.WriteLine($"UYARI: {w}");
    Console.WriteLine($"Plan: {plan.Rows.Count} satır, sayaç {counter.Id} ({counter.Type}), kur {(rate is null ? "-" : $"{rate.Symbol} {rate.Sell}")}, kullanıcı {user}, profilden {filled} kolon");

    // 3) --confirm kullanıcı onayı sayılır
    store.UpdateStatus(request.ExternalId, InvoiceStatus.Approved);
    store.Audit(processed.RequestId, request.ExternalId, "approve", "CLI_CONFIRM");
    store.UpdateStatus(request.ExternalId, InvoiceStatus.SendingToWolvox);

    ExecutionResult exec;
    try
    {
        exec = await new WolvoxPlanExecutor(db.Options).ExecuteAsync(plan);
    }
    catch (Exception ex)
    {
        // Commit olmadı → WOLVOX'ta kayıt yok, tekrar denenebilir (generator değerleri boşta kalmış olabilir)
        store.UpdateStatus(request.ExternalId, InvoiceStatus.Failed, ErrorCodes.WolvoxUnavailable);
        store.Audit(processed.RequestId, request.ExternalId, "write", "FAILED", ErrorCodes.WolvoxUnavailable, null, ex.GetType().Name);
        Console.Error.WriteLine($"YAZIM BAŞARISIZ, rollback yapıldı: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        return 1;
    }

    try
    {
        store.MarkCreated(request.ExternalId, exec.InvoiceId, exec.InvoiceNo);
        store.Audit(processed.RequestId, request.ExternalId, "write", "CREATED", null, null, $"blkodu={exec.InvoiceId} no={exec.InvoiceNo}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"KRİTİK: fatura WOLVOX'a yazıldı (BLKODU {exec.InvoiceId}) ama yerel depo güncellenemedi: {ex.Message}");
    }
    Console.WriteLine($"YAZILDI: FATURA.BLKODU={exec.InvoiceId} FATURA_NO={exec.InvoiceNo} ({exec.RowsInserted} satır)");

    // 4) doğrulama: yazılanı geri oku, planla karşılaştır
    var written = await new GoldenInvoiceReader(db).ReadAsync(exec.InvoiceId);
    var results = PlanComparer.Compare(plan, written, counter);
    var reportPath = Path.Combine(root, "docs", "diff", $"written-{exec.InvoiceId}.md");
    Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
    await File.WriteAllTextAsync(reportPath, PlanComparer.ToMarkdown(results, exec.InvoiceId, plan.Warnings));
    foreach (var grp in results.GroupBy(r => r.Verdict)) Console.WriteLine($"{grp.Key}: {grp.Count()}");
    Console.WriteLine($"Doğrulama raporu: {reportPath}");
    return results.Any(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan) ? 3 : 0;
}

// WOLVOX'ta kesilmiş bir faturadan eşdeğer normalize istek üretir (girdi: kullanıcının ekranda girdiği değerler).
static async Task<int> GoldenRequest(long id, WolvoxReadOnlyDb db, string envPath)
{
    var g = await new GoldenInvoiceReader(db).ReadAsync(id);
    var h = g.Tables["FATURA"][0];
    decimal D(object? v) => v is null ? 0m : Convert.ToDecimal(v, System.Globalization.CultureInfo.InvariantCulture);
    decimal R(decimal v, int n = 4) => Math.Round(v, n, MidpointRounding.AwayFromZero);

    if (D(h.GetValueOrDefault("IPTAL")) != 0 || D(h.GetValueOrDefault("SILINDI")) != 0)
        Console.WriteLine("UYARI: fatura iptal/silinmiş.");
    if (h.GetValueOrDefault("EFATURA_GUID") is not null)
        Console.WriteLine("UYARI: fatura e-belge olarak gönderilmiş; FATURA_NO ve e-belge alanları ilk kayıttan farklı.");

    var lines = g.Tables["FATURAHR"];
    // Desteklenen tek iskonto: hareket iskontosu 1 (FATURAHR.ISK_ORAN_1). Diğerleri uygulanmışsa uyar.
    foreach (var col in new[] { "ISK_TUTAR_STOK", "ISK_TUTAR_2", "ISK_TUTAR_3", "ISK_OZEL" })
        if (lines.Any(l => D(l.GetValueOrDefault(col)) != 0)) Console.WriteLine($"UYARI: satırlarda {col} uygulanmış; istek modeli bunu desteklemiyor.");
    foreach (var col in new[] { "ISK_TUTAR_ALT1", "ISK_TUTAR_ALT2" })
        if (D(h.GetValueOrDefault(col)) != 0) Console.WriteLine($"UYARI: FATURA.{col} uygulanmış; istek modeli bunu desteklemiyor.");
    // Fatura yüzde iskontosu = cari iskontosu (yalnızca tutarı uygulanmışsa)
    var invoiceDiscount = D(h.GetValueOrDefault("ISK_TUTAR_CARI")) != 0 ? R(D(h.GetValueOrDefault("ISK_ORAN_CARI"))) : 0m;

    var request = new InvoiceRequest
    {
        ExternalId = $"GOLDEN-{id}",
        Customer = new CustomerInfo { Code = (h["CARIKODU"] as string)?.Trim() },
        Invoice = new InvoiceHeader
        {
            Type = "SALE", Currency = "TRY",
            Description = (h.GetValueOrDefault("ACIKLAMA_2") as string)?.Trim(),
            Closed = g.Tables["CARIHR"].Any(r => (r["ENTEGRASYON"] as string)?.StartsWith("FTK_") == true),
            CurrencyTracking = D(h.GetValueOrDefault("DOVIZ_KULLAN")) == 1 ? null : false,
            DiscountRate = invoiceDiscount,
            Scenario = D(h.GetValueOrDefault("EFATURA_SENARYO")) switch { 1 => "TEMEL", 2 => "TICARI", _ => null },
            SpendingUnitTaxNumber = (h.GetValueOrDefault("EFATURA_HBIRIMI_VERGINO") as string)?.Trim() is { Length: > 0 } hb ? hb : null,
        },
        Items = lines.Select(l => new InvoiceItem
        {
            StockCode = ((string)l["STOKKODU"]!).Trim(),
            Quantity = R(D(l["MIKTARI"]), 3),
            Unit = ((l.GetValueOrDefault("BIRIMI") as string) ?? "ADET").Trim(),
            UnitPrice = R(D(l["KPB_FIYATI"])),
            VatRate = R(D(l["KDV_ORANI"]), 2),
            DiscountRate = R(D(l.GetValueOrDefault("ISK_ORAN_1"))),
        }).ToList(),
        // Kaynak sistem gibi kuruş düzeyinde toplam
        Totals = new SourceTotals { GrandTotal = R(D(h["TOPLAM_GENEL_KPB"]), 2) },
    };
    // Gerçek cari verisi içerebilir → git dışı docs/diff/
    var path = Path.Combine(Path.GetDirectoryName(envPath)!, "docs", "diff", $"golden-{id}.json");
    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
    await File.WriteAllTextAsync(path, InvoiceJson.Serialize(request));
    Console.WriteLine(InvoiceJson.Serialize(request));
    Console.WriteLine($"Yazıldı: {path}");
    return 0;
}

static string? GetOption(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
