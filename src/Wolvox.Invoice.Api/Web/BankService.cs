using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Bank;
using Wolvox.Invoice.Adapters.Wolvox.Collection;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api.Web;

public sealed class BankImportRowDto
{
    public string? Date { get; set; }
    public string? Description { get; set; }
    public string? Label { get; set; }
    public decimal? Amount { get; set; }
    public decimal? Balance { get; set; }
    public string? ReceiptNo { get; set; }
    public string? Party { get; set; }
}

public sealed class BankImportDto
{
    public string? Iban { get; set; }
    public string? Account { get; set; }
    public List<BankImportRowDto>? Rows { get; set; }
}

public sealed class BankAssignDto
{
    public string? CustomerCode { get; set; }
    public string? CustomerName { get; set; }
    /// <summary>Aynı karşı tarafın sonraki ve henüz eşlenmemiş hareketleri de bu cariye eşlensin.</summary>
    public bool Remember { get; set; }
    public string? Note { get; set; }
}

public sealed class BankPostDto
{
    /// <summary>"bank" = banka hesabı hareketi (+ cari hareketi); "cari" = yalnızca cari hareketi (açıklamada banka/tarih).</summary>
    public string? Mode { get; set; }
}

public sealed class BankAccountMapDto
{
    public string? Iban { get; set; }
    public long? AccountId { get; set; }
}

public sealed class BankNoteDto
{
    public string? Note { get; set; }
}

/// <summary>
/// Banka modülü, Faz 1: tarayıcıda okunan ekstre satırlarını içeri alır (yinelenenler atlanır), karşı tarafı cariye eşler (hatırlanır) ya da atlar.
/// WOLVOX'a HİÇBİR ŞEY YAZMAZ; yalnızca cari varlığı salt okunur doğrulanır. WOLVOX'a işleme (banka hareketi + cari) ayrı bir aşamadır ve
/// WOLVOX'taki banka hareketi biçimi referans kayıtla doğrulanmadan kodlanmaz.
/// </summary>
public sealed partial class BankService(SubmissionStore store, WolvoxReadOnlyDb db, WebUserStore users, IntegrationOptions options,
    IReadOnlyDictionary<string, string> env, ApiPaths paths, ILogger<BankService> log)
{
    public const string WriteFlag = "WOLVOX_ALLOW_BANK_WRITE";
    public const string ProfileFile = "wolvox-bank-zeros.json";
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> WriteLocks = new(StringComparer.OrdinalIgnoreCase);

    public bool WriteFlagOn => bool.TryParse(env.GetValueOrDefault(WriteFlag), out var v) && v;

    /// <summary>WRITE: gerçekten yazılır · DRY_RUN: yalnızca plan · DISABLED: banka yazma izni kapalı.</summary>
    public string WriteMode => options.DryRun || !options.AllowDirectDbWrite ? "DRY_RUN" : WriteFlagOn ? "WRITE" : "DISABLED";

    private string? FindProfile()
    {
        var dir = new DirectoryInfo(paths.Root);
        for (var i = 0; i < 4 && dir is not null; i++, dir = dir.Parent)
        {
            var p = Path.Combine(dir.FullName, "config", ProfileFile);
            if (File.Exists(p)) return p;
        }
        return null;
    }

    public const int MaxRows = 2000;
    private static readonly CultureInfo Tr = new("tr-TR");

    [GeneratedRegex(@"^TR\d{24}$")]
    private static partial Regex IbanPattern();

    [GeneratedRegex(@"^[0-9a-f]{32}$")]
    private static partial Regex IdPattern();

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    private static string? Clip(string? s, int max)
    {
        var t = Regex.Replace(s ?? "", @"\s+", " ").Trim();
        return t.Length == 0 ? null : t.Length > max ? t[..max] : t;
    }

    /// <summary>Karşı taraf anahtarı: büyük harf (tr), tek boşluk, en çok 100 karakter. Boşsa eşleme hatırlanmaz.</summary>
    public static string PartyKey(string? party) => Clip(party, 100)?.ToUpper(Tr) ?? "";

    private static string RowId(string iban, string date, string receipt, decimal amount, string description, int occurrence)
    {
        var raw = $"{iban}|{date}|{receipt}|{amount.ToString(CultureInfo.InvariantCulture)}|{description}|{occurrence}";
        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(raw)))[..32].ToLowerInvariant();
    }

    private static object Dto(BankRow r) => new
    {
        r.Id, r.Iban, r.AccountLabel, Date = r.TxDate, r.Description, r.Label, r.Amount, r.Balance, r.ReceiptNo, r.Party, r.Status,
        r.CustomerCode, r.CustomerName, r.Note, r.ImportedBy, r.UpdatedBy, r.PostMode, r.EvrakNo, r.CarihrId,
    };

    /// <summary>Arayüz açılışı: içeri alınmış hareketler (yeni tarih önce) ve durum sayıları.</summary>
    public object Info()
    {
        var rows = store.ListBankRows(null, 2000);
        return new
        {
            Rows = rows.Select(Dto).ToList(),
            Counts = new
            {
                New = rows.Count(r => r.Status == BankRowStatus.New), Assigned = rows.Count(r => r.Status == BankRowStatus.Assigned),
                Skipped = rows.Count(r => r.Status == BankRowStatus.Skipped), Posted = rows.Count(r => r.Status is BankRowStatus.Posted or BankRowStatus.Posting),
            },
            Truncated = rows.Count >= 2000,
            Mode = WriteMode, WriteEnabled = WriteMode == "WRITE",
            AccountMap = store.GetBankAccountMap().ToDictionary(kv => kv.Key, kv => new { Id = kv.Value.AccountId, kv.Value.Label }),
        };
    }

    /// <summary>Ekstre satırlarını içeri alır: doğrular, yinelenenleri atlar, hatırlanan karşı tarafları otomatik cariye eşler.</summary>
    public object Import(BankImportDto i, string user, string? ip)
    {
        var iban = Regex.Replace(i.Iban ?? "", @"\s+", "").ToUpperInvariant();
        if (!IbanPattern().IsMatch(iban)) return Fail("VALIDATION_ERROR", "Ekstrede geçerli bir IBAN bulunamadı.");
        if (i.Rows is not { Count: > 0 } rows) return Fail("VALIDATION_ERROR", "İçeri alınacak hareket yok.");
        if (rows.Count > MaxRows) return Fail("VALIDATION_ERROR", $"Tek seferde en fazla {MaxRows} hareket alınabilir.");
        var account = Clip(i.Account, 60) ?? iban;
        var today = DateOnly.FromDateTime(DateTime.Now);

        var map = store.GetBankPartyMap();
        var seen = new Dictionary<string, int>(StringComparer.Ordinal);
        int added = 0, duplicates = 0, auto = 0;
        var errors = new List<string>();
        var now = DateTimeOffset.Now;
        for (var n = 0; n < rows.Count; n++)
        {
            var r = rows[n];
            if (!DateOnly.TryParseExact(r.Date?.Trim(), "yyyy-MM-dd", CultureInfo.InvariantCulture, DateTimeStyles.None, out var d) || d > today.AddDays(1) || d.Year < 2000)
            { errors.Add($"{n + 1}. satır: tarih geçersiz."); continue; }
            if (r.Amount is not { } amount || amount == 0 || Math.Abs(amount) >= 1_000_000_000m || decimal.Round(amount, 2) != amount)
            { errors.Add($"{n + 1}. satır: tutar geçersiz."); continue; }
            var description = Clip(r.Description, 500) ?? "";
            var receipt = Clip(r.ReceiptNo, 64) ?? "";
            var dateText = d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            // Aynı dosyada birebir aynı satır birden fazla ise (nadir) sırası kimliğe katılır
            var baseKey = $"{dateText}|{receipt}|{amount}|{description}";
            var occ = seen.TryGetValue(baseKey, out var c) ? c + 1 : 1;
            seen[baseKey] = occ;

            var party = Clip(r.Party, 100);
            var key = PartyKey(party);
            var mapped = key.Length > 0 && map.TryGetValue(key, out var m) ? m : default;
            var hasMap = mapped.Code is not null;
            var row = new BankRow(RowId(iban, dateText, receipt, amount, description, occ), iban, account, dateText, description, Clip(r.Label, 60), amount,
                r.Balance is { } b && Math.Abs(b) < 1_000_000_000_000m ? decimal.Round(b, 2) : null, receipt.Length == 0 ? null : receipt, party,
                hasMap ? BankRowStatus.Assigned : BankRowStatus.New, hasMap ? mapped.Code : null, hasMap ? mapped.Name : null,
                hasMap ? "Hatırlanan eşleme" : null, user, now, null, null);
            if (store.TryAddBankRow(row)) { added++; if (hasMap) auto++; }
            else duplicates++;
        }
        users.Audit(user, "bank_import", "OK", null, ip, $"{added} yeni, {duplicates} yinelenen, {auto} otomatik eşleme; {iban[^4..]}");
        log.LogInformation("Banka ekstresi içeri alındı: {User} {Added} yeni, {Dup} yinelenen, {Auto} otomatik eşleme", user, added, duplicates, auto);
        return new { Added = added, Duplicates = duplicates, AutoAssigned = auto, Errors = errors };
    }

    /// <summary>Hareketi cariye eşler (WOLVOX'ta cari var olmalı). "Hatırla" açıksa aynı karşı tarafın eşlenmemiş diğer hareketleri de eşlenir.</summary>
    public async Task<object> AssignAsync(string id, BankAssignDto i, string user, string? ip, CancellationToken ct)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz hareket kimliği.");
        var row = store.GetBankRow(id!);
        if (row is null) return Fail("NOT_FOUND", "Hareket bulunamadı.");
        if (row.Status is BankRowStatus.Posting or BankRowStatus.Posted) return Fail("ALREADY_POSTED", "Bu hareket WOLVOX'a işlenmiş (ya da işleniyor); eşlemesi değiştirilemez.");
        if (string.IsNullOrWhiteSpace(i.CustomerCode)) return Fail("VALIDATION_ERROR", "Cari seçilmedi.");
        var code = i.CustomerCode.Trim();
        if (await new CollectionWriteService(db).FindCustomerIdAsync(code, ct) is null) return Fail("CUSTOMER_NOT_FOUND", $"Cari bulunamadı: {code}");
        var name = Clip(i.CustomerName, 150);
        store.UpdateBankRow(id!, BankRowStatus.Assigned, code, name, Clip(i.Note, 200), user);
        var also = 0;
        var key = PartyKey(row.Party);
        if (i.Remember && key.Length > 0)
        {
            store.SetBankPartyMap(key, code, name, user);
            foreach (var other in store.ListBankRows(BankRowStatus.New, 5000))
                if (PartyKey(other.Party) == key && store.UpdateBankRow(other.Id, BankRowStatus.Assigned, code, name, "Hatırlanan eşleme", user)) also++;
        }
        users.Audit(user, "bank_assign", "OK", id, ip, $"{code}{(i.Remember ? $"; hatırla, +{also}" : "")}");
        return new { Assigned = true, AlsoAssigned = also };
    }

    /// <summary>Cariyle ilgisiz hareketi atlar (masraf, kart ödemesi, hesaplar arası aktarım vb.).</summary>
    public object Skip(string id, BankNoteDto i, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz hareket kimliği.");
        if (store.GetBankRow(id!) is { Status: BankRowStatus.Posting or BankRowStatus.Posted }) return Fail("ALREADY_POSTED", "Bu hareket WOLVOX'a işlenmiş; atlanamaz.");
        if (!store.UpdateBankRow(id!, BankRowStatus.Skipped, null, null, Clip(i.Note, 200), user)) return Fail("NOT_FOUND", "Hareket bulunamadı.");
        users.Audit(user, "bank_skip", "OK", id, ip);
        return new { Skipped = true };
    }

    /// <summary>WOLVOX banka hesapları + ekstre IBAN eşlemeleri (hesap seçimi için; WOLVOX salt okunur).</summary>
    public async Task<object> AccountsAsync(CancellationToken ct)
    {
        var list = await new BankWriteService(db).ListAccountsAsync(ct);
        return new
        {
            Accounts = list.Select(a => new { a.Id, a.Label, a.Iban }).ToList(),
            Map = store.GetBankAccountMap().ToDictionary(kv => kv.Key, kv => new { Id = kv.Value.AccountId, kv.Value.Label }),
        };
    }

    /// <summary>Ekstre IBAN'ını bir WOLVOX banka hesabına eşler (Banka biçimi için gerekli).</summary>
    public async Task<object> MapAccountAsync(BankAccountMapDto i, string user, string? ip, CancellationToken ct)
    {
        var iban = Regex.Replace(i.Iban ?? "", @"\s+", "").ToUpperInvariant();
        if (!IbanPattern().IsMatch(iban)) return Fail("VALIDATION_ERROR", "Geçerli bir IBAN gerekli.");
        if (i.AccountId is not { } id) return Fail("VALIDATION_ERROR", "Banka hesabı seçilmedi.");
        if (await new BankWriteService(db).FindAccountAsync(id, ct) is not { } acc) return Fail("ACCOUNT_NOT_FOUND", $"Banka hesabı bulunamadı (BANKA_HESAP {id}).");
        if (!string.Equals(acc.Currency, "TL", StringComparison.OrdinalIgnoreCase)) return Fail("ACCOUNT_NOT_TL", $"Yalnızca TL banka hesabı eşlenebilir (hesap türü: {acc.Currency}).");
        store.SetBankAccountMap(iban, acc.Id, acc.Label, user);
        users.Audit(user, "bank_account_map", "OK", null, ip, $"{iban[^4..]} → {acc.Id}");
        return new { Mapped = true, AccountId = acc.Id, acc.Label };
    }

    /// <summary>
    /// "WOLVOX'a işle" (Faz 2): eşlenmiş hareketi seçilen biçimle yazar. <c>bank</c>: CARIHR (ISLEM_TURU 4) + BANKAHR; <c>cari</c>: yalnızca CARIHR (ISLEM_TURU 2).
    /// Plan 007 referans kayıtlarıyla doğrulandı (bank-plan). Koşullar: <c>WOLVOX_ALLOW_BANK_WRITE=true</c> + <see cref="WriteGuard"/> + config\wolvox-bank-zeros.json;
    /// hareket başına bir kez (ASSIGNED → POSTING → POSTED). DRY_RUN'da yalnızca plan özeti. Yalnızca TL hesap.
    /// </summary>
    public async Task<object> PostAsync(string id, BankPostDto i, string user, string? ip, CancellationToken ct)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz hareket kimliği.");
        var modeText = i.Mode?.Trim().ToLowerInvariant();
        if (modeText is not ("bank" or "cari")) return Fail("VALIDATION_ERROR", "İşleme biçimi 'bank' (banka hareketi) ya da 'cari' (yalnızca cari) olmalı.");
        var row = store.GetBankRow(id!);
        if (row is null) return Fail("NOT_FOUND", "Hareket bulunamadı.");
        if (row.Status is BankRowStatus.Posted) return Fail("ALREADY_POSTED", $"Bu hareket zaten WOLVOX'a işlendi (evrak {row.EvrakNo}).");
        if (row.Status is BankRowStatus.Posting) return Fail("ALREADY_POSTED", "Bu hareketin WOLVOX'a yazımı başlamış (ya da yarıda kalmış); WOLVOX'ta cari hareketini kontrol edin, yeniden yazılmaz.");
        if (row.Status != BankRowStatus.Assigned || row.CustomerCode is null) return Fail("NOT_ASSIGNED", "Önce hareketi bir cariye eşleyin.");
        var mode = modeText == "bank" ? BankPostMode.Bank : BankPostMode.Cari;

        var writer = new BankWriteService(db);
        var customerId = await new CollectionWriteService(db).FindCustomerIdAsync(row.CustomerCode, ct);
        if (customerId is null) return Fail("CUSTOMER_NOT_FOUND", $"Cari bulunamadı: {row.CustomerCode}");
        long? accountId = null;
        if (mode == BankPostMode.Bank)
        {
            if (!store.GetBankAccountMap().TryGetValue(row.Iban, out var map))
                return Fail("ACCOUNT_NOT_MAPPED", "Bu ekstrenin IBAN'ı bir WOLVOX banka hesabına eşlenmemiş: sayfanın üstündeki 'Banka hesabı' bölümünden seçin.");
            accountId = map.AccountId;
        }
        var date = DateOnly.ParseExact(row.TxDate, "yyyy-MM-dd", CultureInfo.InvariantCulture);
        var text = mode == BankPostMode.Cari ? $"BANKA {date:dd.MM.yyyy} - {row.Description}" : row.Description;
        if (text.Length > 100) text = text[..100];
        var req = new BankRequest(mode, row.Amount > 0, customerId.Value, Math.Abs(row.Amount), date, text, accountId);
        var plan = await writer.PlanAsync(req, user, DateTime.Now, ct);
        if (!plan.CanWrite) return Fail("PLAN_ERROR", plan.Errors.ToArray());

        object Summary() => new
        {
            Mode = modeText, Incoming = req.Incoming, Customer = row.CustomerName ?? row.CustomerCode, Amount = req.Amount, Date = row.TxDate, Description = text,
            Bank = plan.BankLabel,
        };
        if (WriteMode == "DRY_RUN")
        {
            users.Audit(user, "bank_post", "DRY_RUN", id, ip, modeText);
            return new { DryRun = true, Written = false, Summary = Summary(), Warnings = plan.Warnings.Append("Prova: DRY_RUN açık ya da yazma izni kapalı; WOLVOX'a hiçbir şey yazılmadı.") };
        }
        if (WriteMode == "DISABLED")
        {
            users.Audit(user, "bank_post", "WRITE_DISABLED", id, ip, modeText);
            return Fail("BANK_WRITE_DISABLED", $"WOLVOX'a banka hareketi yazımı kapalı ({WriteFlag}=true değil). Sunucu yöneticisi açabilir.");
        }
        try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
        catch (InvalidOperationException ex)
        {
            users.Audit(user, "bank_post", "WRITE_DENIED", id, ip, ex.Message);
            return Fail("WRITE_DENIED", ex.Message);
        }
        var profilePath = FindProfile();
        if (profilePath is null) return Fail("PROFILE_MISSING", $"config\\{ProfileFile} bulunamadı; banka hareketi yazımı için gerekli.");

        var gate = WriteLocks.GetOrAdd(db.Options.Database, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            if (!store.TryBeginBankPost(id!, modeText!, user)) return Fail("ALREADY_POSTED", "Bu hareket zaten işleniyor ya da işlendi.");
            BankWriteOutcome outcome;
            try
            {
                // Yazımdan hemen önce yeniden planla (cari/hesap/sayaç anlık doğrulansın); sayaç değeri yazım anında generator'dan alınır
                var fresh = await writer.PlanAsync(req, user, DateTime.Now, ct);
                outcome = await writer.WriteAsync(fresh, DefaultValueProfile.Load(profilePath), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                store.AbortBankPost(id!);   // transaction geri alındı: WOLVOX'ta kayıt yok, yeniden denenebilir
                log.LogError(ex, "Banka hareketi WOLVOX'a yazılamadı {Id}", id);
                users.Audit(user, "bank_post", "WOLVOX_ERROR", id, ip, ex.GetType().Name);
                return Fail("WOLVOX_ERROR", "WOLVOX'a yazılamadı (işlem geri alındı): " + ex.Message.Split('\n')[0]);
            }
            var issues = outcome.Verification
                .Where(v => v.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan)
                .Select(v => $"{v.Table}.{v.Column}: plan {v.Plan ?? "∅"}, WOLVOX {v.Golden ?? "∅"}").ToList();
            var detail = $"{outcome.RowsInserted} satır, CARIHR {outcome.CustomerMovementId}" + (outcome.BankMovementId is { } b ? $", BANKAHR {b}" : "");
            store.FinishBankPost(id!, outcome.CustomerMovementId, outcome.EvrakNo, detail);
            users.Audit(user, "bank_post", "POSTED", id, ip, $"{modeText} {outcome.EvrakNo}; {detail}");
            log.LogInformation("Banka hareketi WOLVOX'a işlendi: {User} {Id} {Mode} {Evrak} CARIHR {CarihrId}", user, id, modeText, outcome.EvrakNo, outcome.CustomerMovementId);
            var warnings = plan.Warnings.ToList();
            if (outcome.VerificationError is not null || issues.Count > 0)
                warnings.Add("Hareket yazıldı; geri okuma kontrolünde fark var, WOLVOX'ta cari/banka hareketini kontrol edin.");
            return new
            {
                Written = true, DryRun = false, outcome.EvrakNo, outcome.CustomerMovementId, outcome.BankMovementId, Summary = Summary(), Warnings = warnings,
                Verification = new { Clean = outcome.VerifiedClean, Issues = issues, outcome.VerificationError },
            };
        }
        finally { gate.Release(); }
    }

    /// <summary>Eşlenmemiş hareketlerin dökümünü temizler (yalnızca NEW; eşlenen/atlanan/işlenen ve hatırlanan eşlemeler kalır).</summary>
    public object ClearUnmatched(string user, string? ip)
    {
        var n = store.DeleteNewBankRows();
        users.Audit(user, "bank_clear", "OK", null, ip, $"{n} eşlenmemiş hareket");
        log.LogInformation("Banka: eşlenmemiş döküm temizlendi: {User} {Count} hareket", user, n);
        return new { Cleared = n };
    }

    /// <summary>Eşlemeyi ya da atlamayı geri alır (hareket yeniden "eşlenmemiş" olur). Hatırlanan eşleme silinmez.</summary>
    public object Reset(string id, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz hareket kimliği.");
        if (store.GetBankRow(id!) is { Status: BankRowStatus.Posting or BankRowStatus.Posted }) return Fail("ALREADY_POSTED", "Bu hareket WOLVOX'a işlenmiş; geri alınamaz (WOLVOX'ta silinmesi gerekir).");
        if (!store.UpdateBankRow(id!, BankRowStatus.New, null, null, null, user)) return Fail("NOT_FOUND", "Hareket bulunamadı.");
        users.Audit(user, "bank_reset", "OK", id, ip);
        return new { Reset = true };
    }
}
