using System.Text;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;
using Wolvox.Invoice.Core.Processing;

// WOLVOX entegrasyon CLI. Komutların tamamı salt okunurdur; tek istisna write-test:
// yalnızca WEB test DB'sine, .env izinleri (WriteGuard) + --confirm <external_id> ile yazar.
Console.OutputEncoding = Encoding.UTF8;

if (args.Length == 0 || args[0] is "-h" or "--help")
{
    Console.WriteLine("""
        Kullanım (varsayılan --target test):
          check-connection                                  WOLVOX DB'ye salt okunur bağlantı testi
          process <invoice.json>                            Doğrula/eşleştir/hesapla, external_id rezerve et (yazmaz)
          plan <invoice.json> --counter <id> [--at <t>] [--user <ad>] [--cash <kasa>]   DRY_RUN yazma planı
          compare-golden <invoice.json> --golden <BLKODU>   Planı WOLVOX'un kestiği faturayla karşılaştır
          golden-request <BLKODU>                           WOLVOX faturasından eşdeğer istek üret (docs/diff/)
          show-invoice <BLKODU>                             Faturanın dolu alanları
          null-profile <yazılan> <referans>                 NULL ↔ 0 farkları
          capture-defaults <BLKODU...>                      Varsayılan 0/'' profilini üret (config/)
          write-test <invoice.json> --confirm <external_id> WEB test DB'sine TEK fatura yaz (izin gerekir)
          edm-get <GİB no> [--uuid <uuid>] [--pdf]          EDM'den giden faturayı OKU (XML/PDF → docs/diff/edm/)
          web-user list | add <ad> [--name "Ad Soyad"] [--no-2fa] | password <ad> | disable <ad> | enable <ad>
                   | unlock <ad> | reset-2fa <ad>               Web arayüzü kullanıcıları (şifre ekrandan, gizli)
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
        case "edm-config-check":
            // .env EDM kullanıcısı ↔ WOLVOX EFATURA_AYAR (WS_USER/PORTAL_USER/WS_PWD): yalnızca AYNI/FARKLI yazdırır, değer asla.
            {
                var row = await db.QueryAsync("SELECT FIRST 1 WS_USER, WS_PWD, PORTAL_USER FROM EFATURA_AYAR", null, async r =>
                    await r.ReadAsync() ? (WsUser: r.IsDBNull(0) ? "" : r.GetString(0).Trim(), WsPwd: r.IsDBNull(1) ? "" : r.GetString(1).Trim(),
                                           PortalUser: r.IsDBNull(2) ? "" : r.GetString(2).Trim()) : (WsUser: "", WsPwd: "", PortalUser: ""));
                var u = env.GetValueOrDefault("EDM_API_USER", "").Trim();
                var p = env.GetValueOrDefault("EDM_API_PASSWORD", "").Trim();
                string Cmp(string a, string b) => a.Length == 0 ? "WOLVOX'ta boş" : string.Equals(a, b, StringComparison.Ordinal) ? "AYNI"
                    : string.Equals(a, b, StringComparison.OrdinalIgnoreCase) ? "yalnızca büyük/küçük harf farkı" : "FARKLI";
                Console.WriteLine($".env EDM_API_USER ↔ WOLVOX WS_USER    : {Cmp(row.WsUser, u)} (WOLVOX uzunluk {row.WsUser.Length}, .env {u.Length})");
                Console.WriteLine($".env EDM_API_USER ↔ WOLVOX PORTAL_USER: {Cmp(row.PortalUser, u)}");
                Console.WriteLine($".env EDM_API_PASSWORD ↔ WOLVOX WS_PWD  : {Cmp(row.WsPwd, p)} (WOLVOX uzunluk {row.WsPwd.Length}, .env {p.Length})");
                return 0;
            }
        case "edm-extract-config":
            // Referans UBL'den görsel şablonu (ve --supplier ile firma bilgisini) git dışı config'e çıkarır.
            // --kamu: KAMU referansındaki firma IBAN'ı → config/edm-kamu.local.json (değer yazdırılmaz)
            if (args.Length < 2) { Console.Error.WriteLine("edm-extract-config <referans.xml> [--supplier] [--kamu]"); return 2; }
            foreach (var path in Wolvox.Invoice.Edm.Ubl.EdmLocalConfig.ExtractFrom(
                         System.Xml.Linq.XDocument.Load(args[1]), Path.GetDirectoryName(envPath)!, args.Contains("--supplier"), args.Contains("--kamu")))
                Console.WriteLine($"Yazıldı: {path}");
            return 0;
        case "ubl-build":
            if (args.Length < 2) { Console.Error.WriteLine("ubl-build <FATURA.BLKODU> [--compare <referans.xml>]"); return 2; }
            return await UblBuild(long.Parse(args[1]), args, db, envPath);
        case "edm-load-draft":
            if (args.Length < 2) { Console.Error.WriteLine("edm-load-draft <FATURA.BLKODU> [--generate-id] --confirm <BLKODU>"); return 2; }
            return await EdmLoadDraft(long.Parse(args[1]), args, options, env, db, envPath, target);
        case "edm-list":
            // EDM giden fatura başlıkları (okuma): numara, profil, tarih, tutar, durum. Cari adı yazdırılmaz.
            {
                var o = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env);
                var from = DateTime.Parse(GetOption(args, "--from") ?? DateTime.Today.AddDays(-30).ToString("yyyy-MM-dd"), System.Globalization.CultureInfo.InvariantCulture);
                var to = DateTime.Parse(GetOption(args, "--to") ?? DateTime.Today.ToString("yyyy-MM-dd"), System.Globalization.CultureInfo.InvariantCulture);
                await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(o);
                var list = await edm.ListOutgoingAsync(from, to, int.Parse(GetOption(args, "--limit") ?? "100"));
                Console.WriteLine($"{list.Length} fatura ({from:yyyy-MM-dd} – {to:yyyy-MM-dd})");
                foreach (var inv in list.OrderBy(i => i.ID))
                {
                    var h = inv.HEADER;
                    Console.WriteLine($"{inv.ID,-18} {h?.PROFILEID,-14} {h?.INVOICE_TYPE,-8} {h?.ISSUE_DATE:yyyy-MM-dd} {h?.PAYABLE_AMOUNT?.Value,14} {h?.PAYABLE_AMOUNT?.currencyID,-4} {h?.STATUS}");
                }
                return 0;
            }
        case "edm-get":
            if (args.Length < 2) { Console.Error.WriteLine("edm-get <GİB fatura no> [--uuid <uuid>] [--pdf]"); return 2; }
            return await EdmGet(args, env, envPath, db);
        case "web-user":
            return WebUserCommand(args, env, Path.GetDirectoryName(envPath)!);
        case "search-eval":
            // Web arayüzü cari aramasının gerçek veride ölçümü (salt okunur; ad yazdırılmaz, yalnızca oranlar)
            return await SearchEval(db, int.Parse(GetOption(args, "--n") ?? "200"));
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
    var goldenHead = golden?.Tables["FATURA"][0];

    var counterId = GetOption(args, "--counter") is { } c ? long.Parse(c)
        : goldenHead?["BLSAYACKODU"] is { } gc ? Convert.ToInt64(gc)
        : env.TryGetValue("WOLVOX_COUNTER_ID", out var ec) && long.TryParse(ec, out var ecv) ? ecv
        : throw new ArgumentException("--counter <FATURAFISSAYAC.BLKODU> veya .env WOLVOX_COUNTER_ID gerekli");
    // Fatura zamanı: --at → referansın TARIHI → istek (invoice_date + şimdiki saat, API ile aynı kural)
    // Kayıt anı: referansın KAYIT_TARIHI → --at verildiyse o an → şimdi
    var now = DateTime.Now;
    var atOption = GetOption(args, "--at") is { } a ? DateTime.Parse(a, System.Globalization.CultureInfo.InvariantCulture) : (DateTime?)null;
    var at = atOption
        ?? (goldenHead?["TARIHI"] is DateTime gt ? gt : InvoiceWriteService.InvoiceTime(request, now));
    var recorded = goldenHead?["KAYIT_TARIHI"] is DateTime gk ? gk : atOption ?? now;
    var user = GetOption(args, "--user")
        ?? (goldenHead?["KAYDEDEN"] as string)?.Trim()
        ?? env.GetValueOrDefault("WOLVOX_WRITE_USER", "ENTEGRASYON");

    // Dövizli/dövizsiz: referansta faturanın kendisinden; aksi halde istek → .env (ortak kural)
    var tracking = goldenHead is not null
        ? Convert.ToInt32(goldenHead["DOVIZ_KULLAN"] ?? 0) == 1
        : InvoiceWriteService.ResolveCurrencyTracking(request, env);
    var cash = GetOption(args, "--cash")
        ?? (golden?.Tables["CARIHR"].FirstOrDefault(r => (r["ENTEGRASYON"] as string)?.StartsWith("FTK_") == true)?["KASA_ADI"] as string)?.Trim()
        ?? env.GetValueOrDefault("WOLVOX_CASH_NAME");

    // e-belge: referansta EFATURA_KULLAN'dan (sayaç referansınki), aksi halde .env WOLVOX_EBELGE (sayaç cariye göre 23/43)
    var envParams = InvoiceWriteService.ParametersFromEnv(request, env, now);
    var eBelge = goldenHead is not null ? Convert.ToInt32(goldenHead["EFATURA_KULLAN"] ?? 0) == 1 : envParams.EBelge;
    var calc = InvoiceCalculator.Calculate(request, eBelgeRounding: eBelge);
    var parameters = new PlanParameters(counterId, at, user, tracking, cash, recorded, eBelge,
        goldenHead is not null ? counterId : envParams.EFaturaCounterId, goldenHead is not null ? counterId : envParams.EArsivCounterId);

    // Plan kurma API ile aynı servisten
    var built = await new InvoiceWriteService(db).BuildPlanAsync(request, calc, processed.Customer!.Id, parameters);
    return (built.Plan, built.Counter, built.Rate, user);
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

    // 2) plan (API ile aynı servis)
    var (plan, counter, rate, user) = await BuildPlan(request, processed, db, env, args, null);
    foreach (var w in plan.Warnings) Console.WriteLine($"UYARI: {w}");
    Console.WriteLine($"Plan: {plan.Rows.Count} satır, sayaç {counter.Id} ({counter.Type}), kur {(rate is null ? "-" : $"{rate.Symbol} {rate.Sell}")}, kullanıcı {user}");

    // 3) --confirm kullanıcı onayı sayılır
    store.UpdateStatus(request.ExternalId, InvoiceStatus.Approved);
    store.Audit(processed.RequestId, request.ExternalId, "approve", "CLI_CONFIRM");
    store.UpdateStatus(request.ExternalId, InvoiceStatus.SendingToWolvox);

    // 4) yazım + geri okuma doğrulaması (API ile aynı servis)
    WriteOutcome outcome;
    try
    {
        outcome = await new InvoiceWriteService(db).WriteAsync(new PlanBuildResult(plan, counter, rate), profile);
    }
    catch (Exception ex)
    {
        // Commit olmadı → WOLVOX'ta kayıt yok, tekrar denenebilir (generator değerleri boşta kalmış olabilir)
        store.UpdateStatus(request.ExternalId, InvoiceStatus.Failed, ErrorCodes.WolvoxUnavailable);
        store.Audit(processed.RequestId, request.ExternalId, "write", "FAILED", ErrorCodes.WolvoxUnavailable, null, ex.GetType().Name);
        Console.Error.WriteLine($"YAZIM BAŞARISIZ, rollback yapıldı: {ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        return 1;
    }

    var exec = outcome.Execution;
    try
    {
        store.MarkCreated(request.ExternalId, exec.InvoiceId, exec.InvoiceNo);
        store.Audit(processed.RequestId, request.ExternalId, "write", "CREATED", null, null,
            $"blkodu={exec.InvoiceId} no={exec.InvoiceNo} verified={outcome.VerifiedClean}");
    }
    catch (Exception ex)
    {
        Console.Error.WriteLine($"KRİTİK: fatura WOLVOX'a yazıldı (BLKODU {exec.InvoiceId}) ama yerel depo güncellenemedi: {ex.Message}");
    }
    Console.WriteLine($"YAZILDI: FATURA.BLKODU={exec.InvoiceId} FATURA_NO={exec.InvoiceNo} ({exec.RowsInserted} satır, profilden {outcome.ProfileColumnsFilled} kolon)");

    if (outcome.VerificationError is not null)
    {
        Console.Error.WriteLine($"UYARI: yazım tamam ama geri okuma doğrulanamadı: {outcome.VerificationError}");
        return 3;
    }
    var reportPath = Path.Combine(root, "docs", "diff", $"written-{exec.InvoiceId}.md");
    Directory.CreateDirectory(Path.GetDirectoryName(reportPath)!);
    await File.WriteAllTextAsync(reportPath, PlanComparer.ToMarkdown(outcome.Verification, exec.InvoiceId, plan.Warnings));
    foreach (var grp in outcome.Verification.GroupBy(r => r.Verdict)) Console.WriteLine($"{grp.Key}: {grp.Count()}");
    Console.WriteLine($"Doğrulama raporu: {reportPath}");
    return outcome.VerifiedClean ? 0 : 3;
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
    // Alıştan iade (16046): FATURA_DURUMU 6 + iadeye konu fatura FATURA_TEVKIFAT_IADE'den
    var returnOf = D(h.GetValueOrDefault("FATURA_DURUMU")) == 6 && g.Tables.GetValueOrDefault("FATURA_TEVKIFAT_IADE") is { Count: > 0 } iade
        ? new ReturnReference { InvoiceNo = (iade[0]["EVRAK_NO"] as string)?.Trim(), InvoiceDate = DateOnly.FromDateTime((DateTime)iade[0]["TARIHI"]!) }
        : null;

    var request = new InvoiceRequest
    {
        ExternalId = $"GOLDEN-{id}",
        Customer = new CustomerInfo { Code = (h["CARIKODU"] as string)?.Trim() },
        Invoice = new InvoiceHeader
        {
            Type = returnOf is null ? "SALE" : "PURCHASE_RETURN", Currency = "TRY",
            ReturnOf = returnOf,
            // USD belge (16016) ve elle girilen kur (alış = satış; USD belgelerin 313/337'si)
            DocumentCurrency = D(h.GetValueOrDefault("EFATURA_HESAP")) == 2 ? "USD" : null,
            // Kur kaydı 0/0 olabilir (dövizsiz fatura; production 16036) → elle kur sayılmaz
            ExchangeRate = g.Tables.GetValueOrDefault("FATURA_KUR")?.FirstOrDefault() is { } kur && D(kur["DOVIZ_SATIS"]) > 0 && D(kur["DOVIZ_ALIS"]) == D(kur["DOVIZ_SATIS"])
                ? R(D(kur["DOVIZ_SATIS"])) : null,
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

// WEB test faturasını EDM'ye TASLAK olarak yükler. Koşullar: --target test, --confirm <BLKODU>, EDM_SEND_ENABLED=true,
// EDM_DRAFT_ONLY=true, fatura gönderilmemiş (EFATURA_DURUM=1) ve daha önce yüklenmemiş (docs/diff/edm/draft-<id>.json).
// WOLVOX'a geri yazım yok (sonraki adım).
static async Task<int> EdmLoadDraft(long id, string[] args, IntegrationOptions options, IReadOnlyDictionary<string, string> env, WolvoxReadOnlyDb db, string envPath, string target)
{
    if (target != "test") { Console.Error.WriteLine("edm-load-draft yalnızca --target test (WEB) ile."); return 2; }
    if (GetOption(args, "--confirm") != id.ToString()) { Console.Error.WriteLine($"Onay eksik: --confirm {id}"); return 2; }
    var root = Path.GetDirectoryName(envPath)!;
    var marker = Path.Combine(root, "docs", "diff", "edm", $"draft-{id}.json");
    if (File.Exists(marker)) { Console.Error.WriteLine($"Bu fatura daha önce yüklendi: {marker}"); return 2; }

    var o = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env);
    var src = await new GoldenInvoiceReader(db).ReadAsync(id);
    var f = src.Tables["FATURA"][0];
    if (Convert.ToInt32(f["EFATURA_DURUM"] ?? 0) != 1 || f["EFATURA_FATURANO"] is string { Length: > 0 })
        { Console.Error.WriteLine("Fatura gönderilmiş görünüyor (EFATURA_DURUM/EFATURA_FATURANO)."); return 2; }

    // --request <json>: istekteki internet satışı bilgisi (API akışında saklanan istekten gelir)
    var internetSale = GetOption(args, "--request") is { } reqPath
        ? Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.InternetSaleFrom(InvoiceJson.Deserialize(await File.ReadAllTextAsync(reqPath)))
        : null;
    var (ubl, doc) = await BuildUbl(src, db, root, id: "", internetSale);
    var uuid = ubl.Uuid;
    Directory.CreateDirectory(Path.GetDirectoryName(marker)!);
    var xmlPath = Path.Combine(root, "docs", "diff", "edm", $"draft-{id}.xml");
    doc.Save(xmlPath);
    // Çift yüklemeyi önlemek için işaret ÖNCE yazılır (hata olsa bile tekrar denemek bilinçli silme gerektirir)
    await File.WriteAllTextAsync(marker, $"{{\"blkodu\":{id},\"uuid\":\"{uuid}\",\"time\":\"{DateTime.Now:O}\",\"status\":\"loading\"}}");

    Console.WriteLine($"EDM taslak yükleme: {o} — fatura {id}, UUID {uuid}, profil {ubl.Profile}, ödenecek {ubl.Payable}");
    await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(o);
    using var ms = new MemoryStream();
    doc.Save(ms);
    var resp = await edm.LoadDraftAsync(o, ms.ToArray(), ubl.Supplier.Id, ubl.Customer.Id,
        ubl.Profile == Wolvox.Invoice.Edm.Ubl.UblProfile.EArsivFatura, args.Contains("--generate-id"), internetSale);
    var rr = resp?.REQUEST_RETURN;
    Console.WriteLine($"Sonuç: RETURN_CODE={rr?.RETURN_CODE} INTL_TXN_ID={rr?.INTL_TXN_ID} UYARI={rr?.WARNINGS}");
    foreach (var inv in resp?.INVOICE ?? Array.Empty<Wolvox.Invoice.Edm.Generated.INVOICE>())
        Console.WriteLine($"  ID={inv.ID} UUID={inv.UUID} durum={inv.HEADER?.STATUS} ({inv.HEADER?.STATUS_DESCRIPTION})");
    var edmId = resp?.INVOICE?.FirstOrDefault()?.ID;
    await File.WriteAllTextAsync(marker, $"{{\"blkodu\":{id},\"uuid\":\"{uuid}\",\"time\":\"{DateTime.Now:O}\",\"status\":\"loaded\",\"return_code\":{rr?.RETURN_CODE ?? -1},\"edm_id\":\"{edmId}\"}}");
    if (rr?.RETURN_CODE != 0) return 3;

    // --write-back: EDM numarası WOLVOX faturasına (WOLVOX'un WEB taslak gönderimiyle aynı: SUCCEED / -100)
    if (!args.Contains("--write-back")) return 0;
    if (string.IsNullOrWhiteSpace(edmId)) { Console.Error.WriteLine("EDM numara vermedi (--generate-id gerekli); geri yazım yapılmadı."); return 3; }
    WriteGuard.Ensure(options, env, db.Options);
    var erpNo = ((string?)f["FATURA_NO"])?.Trim() ?? "";
    var wb = await new EBelgeStatusWriter(db.Options).MarkSentAsync(id, erpNo,
        new EBelgeSentStatus(edmId, uuid, DateTime.Now, "SUCCEED", -100));
    Console.WriteLine($"WOLVOX geri yazım: FATURA {wb.Invoice}, CARIHR {wb.CustomerMovements}, STOKHR {wb.StockMovements} satır");
    foreach (var w in wb.Warnings) Console.WriteLine($"UYARI: {w}");
    await File.WriteAllTextAsync(marker, $"{{\"blkodu\":{id},\"uuid\":\"{uuid}\",\"time\":\"{DateTime.Now:O}\",\"status\":\"written_back\",\"edm_id\":\"{edmId}\"}}");
    return 0;
}

static async Task<(Wolvox.Invoice.Edm.Ubl.UblInvoice Ubl, System.Xml.Linq.XDocument Doc)> BuildUbl(
    GoldenInvoiceReader.GoldenInvoice src, WolvoxReadOnlyDb db, string root, string? id = null,
    Wolvox.Invoice.Edm.Ubl.UblInternetSale? internetSale = null)
{
    var f = src.Tables["FATURA"][0];
    var at = (DateTime)f["TARIHI"]!;
    var reader = new WolvoxWriteContextReader(db);
    var rates = new List<(string, decimal)>();
    foreach (var sym in await reader.ReadCurrencySymbolsAsync())
        if (await reader.ReadRateAsync(sym, at) is { } r) rates.Add((sym, r.Sell));
    var profileGuess = Convert.ToInt32(f["EFATURA_TURU"] ?? 0) == 2 ? Wolvox.Invoice.Edm.Ubl.UblProfile.EArsivFatura : Wolvox.Invoice.Edm.Ubl.UblProfile.TemelFatura;
    var xsltPath = Wolvox.Invoice.Edm.Ubl.EdmLocalConfig.XsltPath(root, profileGuess);
    var ubl = Wolvox.Invoice.Adapters.Wolvox.EInvoice.UblFromWolvox.Build(src, new(
        Wolvox.Invoice.Edm.Ubl.EdmLocalConfig.LoadSupplier(root),
        File.Exists(xsltPath) ? await File.ReadAllBytesAsync(xsltPath) : null,
        rates, Id: id, InternetSale: internetSale));
    return (ubl, Wolvox.Invoice.Edm.Ubl.UblWriter.Write(ubl));
}

// WOLVOX faturasından UBL üretir (docs/diff/edm/built-<BLKODU>.xml); --compare ile referans UBL'e karşı alan alan fark.
static async Task<int> UblBuild(long id, string[] args, WolvoxReadOnlyDb db, string envPath)
{
    var root = Path.GetDirectoryName(envPath)!;
    var src = await new GoldenInvoiceReader(db).ReadAsync(id);

    // Taslak yüklemeyle aynı yol (DVZ_KUR, XSLT, KAMU alıcı kurumu); numara ve UUID WOLVOX kaydından
    var (ubl, doc) = await new Wolvox.Invoice.Adapters.Wolvox.EInvoice.EInvoiceService(db, root).BuildAsync(src, null, null, id: null);

    var outDir = Path.Combine(root, "docs", "diff", "edm");
    Directory.CreateDirectory(outDir);
    var outPath = Path.Combine(outDir, $"built-{id}.xml");
    doc.Save(outPath);
    Console.WriteLine($"Üretildi: {outPath} (profil {ubl.Profile}, {ubl.Lines.Count} satır, ödenecek {ubl.Payable})");

    if (GetOption(args, "--compare") is not { } refPath) return 0;
    var diffs = Wolvox.Invoice.Edm.Ubl.UblComparer.Compare(System.Xml.Linq.XDocument.Load(refPath), doc);
    Console.WriteLine($"Karşılaştırma ({Path.GetFileName(refPath)}): {diffs.Count} fark");
    foreach (var d in diffs) Console.WriteLine($"  {d.Path}\n      referans: {d.Expected ?? "∅"}\n      üretilen: {d.Actual ?? "∅"}");
    return diffs.Count == 0 ? 0 : 3;
}

// EDM'den giden faturayı OKUR (Login → GetInvoice → Logout). Gönderim yok; içerik docs/diff/edm/ altına (git dışı).
static async Task<int> EdmGet(string[] args, IReadOnlyDictionary<string, string> env, string envPath, WolvoxReadOnlyDb db)
{
    var o = Wolvox.Invoice.Edm.EdmOptions.FromEnv(env);
    if (args.Contains("--wolvox-credentials"))
    {
        // Web servis kullanıcı/şifresi WOLVOX'un kendi ayarından (EFATURA_AYAR.WS_USER/WS_PWD), yalnızca bellekte.
        var (user, pwd) = await db.QueryAsync("SELECT FIRST 1 WS_USER, WS_PWD FROM EFATURA_AYAR", null, async r =>
            await r.ReadAsync() ? (r.IsDBNull(0) ? "" : r.GetString(0).Trim(), r.IsDBNull(1) ? "" : r.GetString(1).Trim()) : ("", ""));
        if (user.Length == 0 || pwd.Length == 0) throw new InvalidOperationException("WOLVOX EFATURA_AYAR web servis bilgisi boş.");
        o = o with { User = user, Password = pwd };
        Console.WriteLine("Kimlik bilgisi: WOLVOX EFATURA_AYAR (değerler yazdırılmaz)");
    }
    Console.WriteLine($"EDM (yalnızca okuma): {o}");
    // Birden çok numara virgülle: edm-get PBS2026000000125,PBE2026000000426
    var ids = args[1].StartsWith("--") ? new string?[] { null } : args[1].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    var uuid = GetOption(args, "--uuid");
    var content = args.Contains("--pdf") ? Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.PDF : Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.XML;

    await using var edm = await Wolvox.Invoice.Edm.EdmReadClient.LoginAsync(o);
    Console.WriteLine("Oturum açıldı.");
    var invoices = new List<Wolvox.Invoice.Edm.Generated.INVOICE>();
    foreach (var id in ids) invoices.AddRange(await edm.GetOutgoingInvoiceAsync(id, uuid, content));
    Console.WriteLine($"Bulunan: {invoices.Count}");

    var outDir = Path.Combine(Path.GetDirectoryName(envPath)!, "docs", "diff", "edm");
    Directory.CreateDirectory(outDir);
    foreach (var inv in invoices)
    {
        var h = inv.HEADER;
        Console.WriteLine($"- ID={inv.ID} UUID={inv.UUID} profil={h?.PROFILEID} tür={h?.INVOICE_TYPE} e-Arşiv={h?.EARCHIVE} internet={h?.INTERNETSALES}");
        Console.WriteLine($"  tarih={h?.ISSUE_DATE:yyyy-MM-dd} oluşturma={h?.CDATE:yyyy-MM-dd HH:mm:ss} durum={h?.STATUS} ({h?.STATUS_DESCRIPTION}) GİB={h?.GIB_STATUS_CODE} ({h?.GIB_STATUS_DESCRIPTION})");
        Console.WriteLine($"  tutar={h?.PAYABLE_AMOUNT?.Value} {h?.PAYABLE_AMOUNT?.currencyID} zarf={h?.ENVELOPE_IDENTIFIER}");
        if (inv.CONTENT?.Value is { Length: > 0 } bytes)
        {
            var path = Path.Combine(outDir, $"{inv.ID ?? inv.UUID}.{(content == Wolvox.Invoice.Edm.Generated.INVOICE_CONTENT_TYPE.PDF ? "pdf" : "xml")}");
            await File.WriteAllBytesAsync(path, bytes);
            Console.WriteLine($"  içerik: {path} ({bytes.Length} byte)");
        }
    }
    return invoices.Count > 0 ? 0 : 3;
}

// Web arayüzü kullanıcıları (git dışı data/web.db). Şifre komut satırından alınmaz: ekrandan gizli (ya da yönlendirilmiş stdin'den).
// İki adımlı doğrulama anahtarı yalnızca bir kez gösterilir (--secret-file <yol>: ekrana değil dosyaya yazılır).
static int WebUserCommand(string[] args, IReadOnlyDictionary<string, string> env, string root)
{
    var dbPath = env.GetValueOrDefault("WEB_USERS_DB") is { Length: > 0 } p ? p : Path.Combine("data", "web.db");
    using var store = Wolvox.Invoice.Core.Auth.WebUserStore.OpenFile(Path.IsPathRooted(dbPath) ? dbPath : Path.Combine(root, dbPath));
    var sub = args.Length > 1 ? args[1] : "list";
    var name = args.Length > 2 && !args[2].StartsWith("--") ? args[2] : null;
    if (sub == "audit")
    {
        // Giriş denemeleri ve nedenleri (NO_USER, BAD_PASSWORD, BAD_CODE, NO_TOTP, LOCKED, INACTIVE; +LOCKED = bu denemeyle kilitlendi)
        foreach (var a in store.Recent(GetOption(args, "--action") ?? "login", int.Parse(GetOption(args, "--limit") ?? "20")))
            Console.WriteLine($"{a.At:dd.MM.yyyy HH:mm:ss}  {a.Username,-20} {a.Result,-20} {a.ExternalId} {a.Detail}");
        return 0;
    }
    if (sub != "list" && name is null) { Console.Error.WriteLine($"web-user {sub} <kullanıcı adı>"); return 2; }
    var issuer = env.GetValueOrDefault("WEB_TOTP_ISSUER") is { Length: > 0 } i ? i : "PRODOS WOLVOX Fatura";

    void ShowTotp(string user, string secret)
    {
        var uri = Wolvox.Invoice.Core.Auth.Totp.ProvisioningUri(issuer, user, secret);
        if (GetOption(args, "--secret-file") is { } file)
        {
            File.WriteAllText(file, secret + Environment.NewLine + uri + Environment.NewLine);
            Console.WriteLine($"İki adımlı doğrulama anahtarı dosyaya yazıldı: {file} (Authenticator'a ekledikten sonra silin).");
            return;
        }
        Console.WriteLine();
        Console.WriteLine("İki adımlı doğrulama — Google/Microsoft Authenticator'da 'Kurulum anahtarı gir' ile ekleyin (yalnızca bir kez gösterilir):");
        Console.WriteLine($"  Hesap  : {user}");
        Console.WriteLine($"  Anahtar: {string.Join(' ', secret.Chunk(4).Select(c => new string(c)))}");
        Console.WriteLine($"  Tür    : Zamana dayalı (TOTP), 6 hane, 30 sn");
        Console.WriteLine($"  Adres  : {uri}");
    }

    string ReadNewPassword(string user)
    {
        if (Console.IsInputRedirected)
        {
            // Yönlendirilmiş girdi (betik): UTF-8 okunur, PowerShell'in eklediği BOM atılır (yoksa şifrenin başına görünmez karakter girer)
            Console.InputEncoding = new UTF8Encoding(false);
            return (Console.In.ReadLine() ?? "").TrimStart('﻿');
        }
        var first = ReadHidden($"'{user}' için yeni şifre (en az {Wolvox.Invoice.Core.Auth.PasswordHasher.MinLength} karakter): ");
        if (ReadHidden("Şifre (tekrar): ") != first) throw new ArgumentException("Şifreler aynı değil.");
        return first;
    }

    try
    {
        switch (sub)
        {
            case "list":
                var users = store.List();
                if (users.Count == 0) Console.WriteLine("Kullanıcı yok. Eklemek için: web-user add <ad>");
                foreach (var u in users)
                    Console.WriteLine($"{u.Username,-20} {u.DisplayName,-24} {(u.Active ? "aktif" : "PASİF"),-6} 2FA:{(u.TotpSecret is null ? "yok" : "var"),-4} " +
                                      $"kilit:{(u.LockedUntil > DateTimeOffset.Now ? u.LockedUntil.Value.ToString("HH:mm") : "-"),-6} son giriş:{u.LastLoginAt?.ToString("dd.MM.yyyy HH:mm") ?? "-"}");
                return 0;
            case "add":
            {
                if (Wolvox.Invoice.Core.Auth.WebUserStore.UsernameProblem(name!) is { } problem) throw new ArgumentException(problem);
                if (store.Find(name!) is not null) throw new InvalidOperationException($"'{name}' zaten var.");
                var secret = args.Contains("--no-2fa") ? null : Wolvox.Invoice.Core.Auth.Totp.NewSecret();
                store.Create(name!, GetOption(args, "--name"), ReadNewPassword(name!), secret);
                store.Audit(Environment.UserName, "user_add", "OK", detail: name);
                Console.WriteLine($"Kullanıcı eklendi: {name}");
                if (secret is not null) ShowTotp(name!, secret);
                else Console.WriteLine("UYARI: iki adımlı doğrulama yok; WEB_REQUIRE_2FA=true iken bu kullanıcı giriş yapamaz.");
                return 0;
            }
            case "password":
                store.SetPassword(name!, ReadNewPassword(name!));
                store.Audit(Environment.UserName, "user_password", "OK", detail: name);
                Console.WriteLine("Şifre değişti; açık oturumlar kapandı.");
                return 0;
            case "disable":
            case "enable":
                store.SetActive(name!, sub == "enable");
                store.Audit(Environment.UserName, "user_" + sub, "OK", detail: name);
                Console.WriteLine(sub == "enable" ? "Kullanıcı aktif." : "Kullanıcı pasif; açık oturumları kapandı.");
                return 0;
            case "unlock":
                store.Unlock(name!);
                Console.WriteLine("Kilit kaldırıldı.");
                return 0;
            case "reset-2fa":
            {
                var secret = Wolvox.Invoice.Core.Auth.Totp.NewSecret();
                store.SetTotp(name!, secret);
                store.Audit(Environment.UserName, "user_reset_2fa", "OK", detail: name);
                Console.WriteLine("Yeni iki adımlı doğrulama anahtarı oluşturuldu; eskisi geçersiz.");
                ShowTotp(name!, secret);
                return 0;
            }
            default:
                Console.Error.WriteLine($"Bilinmeyen alt komut: {sub}");
                return 2;
        }
    }
    catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
    {
        Console.Error.WriteLine($"HATA: {ex.Message}");
        return 1;
    }
}

// Rastgele carilerin adı bozulup aranır: hedef cari ilk 5 sonuçta mı (kesin ya da öneri)? Cari adları yazdırılmaz.
static async Task<int> SearchEval(WolvoxReadOnlyDb db, int n)
{
    var dir = new WolvoxDirectory(db);
    var all = (await db.QueryAsync("SELECT CARIKODU FROM CARI WHERE COALESCE(SILINDI, 0) = 0 AND COALESCE(AKTIF, 1) = 1", null, async r =>
    {
        var l = new List<string>();
        while (await r.ReadAsync()) l.Add(WolvoxReadOnlyDb.GetString(r, 0)?.Trim() ?? "");
        return l;
    })).Where(c => c.Length > 0).ToList();
    var rnd = new Random(42);
    var sample = all.OrderBy(_ => rnd.Next()).Take(n).ToList();
    var variants = new (string Name, Func<string, string?> Make)[]
    {
        ("ad aynen (küçük harf, Türkçe karaktersiz)", s => Ascii(s.ToLowerInvariant())),
        ("ilk iki kelime", s => string.Join(' ', Words(s).Take(2))),
        ("bir harf hatası (≥5 harfli kelimede)", s => Typo(s, rnd)),
        ("fazladan kelime", s => s + " Market"),
        ("şirket eki açık yazılmış", s => Words(s).Any(w => w is "LTD" or "ŞTİ" or "STI") ? string.Join(' ', Words(s).Select(w => w switch { "LTD" => "Limited", "ŞTİ" or "STI" => "Şirketi", _ => w })) : null),
    };
    Console.WriteLine($"{sample.Count} rastgele cari (toplam {all.Count}); hedef cari ilk 5 sonuçta mı:");
    foreach (var (name, make) in variants)
    {
        int tried = 0, top1 = 0, top5 = 0, suggested = 0, none = 0;
        foreach (var code in sample)
        {
            var c = await dir.CustomerByCodeAsync(code);
            if (c is null || c.Name.Length < 3 || make(c.Name) is not { Length: > 0 } q) continue;
            tried++;
            var hits = await dir.SearchCustomersAsync(q, 5);
            if (hits.Count == 0) { none++; continue; }
            if (hits[0].Suggested) suggested++;
            if (hits[0].Entry.Id == c.Id) top1++;
            if (hits.Any(h => h.Entry.Id == c.Id)) top5++;
        }
        Console.WriteLine($"  {name,-42} denenen {tried,4}  ilk sırada %{100.0 * top1 / Math.Max(1, tried),5:N1}  ilk 5'te %{100.0 * top5 / Math.Max(1, tried),5:N1}  (öneri modunda {suggested}, sonuçsuz {none})");
    }
    return 0;

    static IEnumerable<string> Words(string s) => s.Split(' ', StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim('.', ','));
    static string Ascii(string s) => s.Replace('ı', 'i').Replace('ş', 's').Replace('ğ', 'g').Replace('ü', 'u').Replace('ö', 'o').Replace('ç', 'c').Replace('İ', 'i');
    static string? Typo(string s, Random rnd)
    {
        var words = s.Split(' ');
        var idx = Enumerable.Range(0, words.Length).Where(i => words[i].Length >= 5).ToList();
        if (idx.Count == 0) return null;
        var i = idx[rnd.Next(idx.Count)];
        var w = words[i].ToCharArray();
        var p = rnd.Next(1, w.Length - 1);
        w[p] = w[p] == 'A' ? 'E' : 'A';
        words[i] = new string(w);
        return string.Join(' ', words);
    }
}

static string ReadHidden(string prompt)
{
    Console.Write(prompt);
    var sb = new StringBuilder();
    while (true)
    {
        var k = Console.ReadKey(intercept: true);
        if (k.Key == ConsoleKey.Enter) break;
        if (k.Key == ConsoleKey.Backspace) { if (sb.Length > 0) sb.Length--; continue; }
        if (!char.IsControl(k.KeyChar)) sb.Append(k.KeyChar);
    }
    Console.WriteLine();
    return sb.ToString();
}

static string? GetOption(string[] args, string name)
{
    var i = Array.IndexOf(args, name);
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}
