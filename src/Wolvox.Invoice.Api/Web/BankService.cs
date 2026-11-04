using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.Collection;
using Wolvox.Invoice.Core.Auth;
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

public sealed class BankNoteDto
{
    public string? Note { get; set; }
}

/// <summary>
/// Banka modülü, Faz 1: tarayıcıda okunan ekstre satırlarını içeri alır (yinelenenler atlanır), karşı tarafı cariye eşler (hatırlanır) ya da atlar.
/// WOLVOX'a HİÇBİR ŞEY YAZMAZ; yalnızca cari varlığı salt okunur doğrulanır. WOLVOX'a işleme (banka hareketi + cari) ayrı bir aşamadır ve
/// WOLVOX'taki banka hareketi biçimi referans kayıtla doğrulanmadan kodlanmaz.
/// </summary>
public sealed partial class BankService(SubmissionStore store, WolvoxReadOnlyDb db, WebUserStore users, ILogger<BankService> log)
{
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
        r.CustomerCode, r.CustomerName, r.Note, r.ImportedBy, r.UpdatedBy,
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
                Skipped = rows.Count(r => r.Status == BankRowStatus.Skipped),
            },
            Truncated = rows.Count >= 2000,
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
        if (!store.UpdateBankRow(id!, BankRowStatus.Skipped, null, null, Clip(i.Note, 200), user)) return Fail("NOT_FOUND", "Hareket bulunamadı.");
        users.Audit(user, "bank_skip", "OK", id, ip);
        return new { Skipped = true };
    }

    /// <summary>
    /// "WOLVOX'a işle" (Faz 2): eşlenmiş hareketi seçilen biçimle işler. <c>bank</c>: banka hesabı hareketi + cari hareketi; <c>cari</c>: yalnızca cari hareketi
    /// (açıklamada banka ve tarih; tahsilat/tediye gibi). WOLVOX'taki kayıt modeli (BANKAHR/CARIHR kolonları, sayaç, banka hesabı eşlemesi) referans kayıtla
    /// DOĞRULANMADIĞI için şimdilik hiçbir şey yazılmaz ve açık hatayla durulur; biçim ve hareket doğrulanır.
    /// </summary>
    public object Post(string id, BankPostDto i, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz hareket kimliği.");
        var mode = i.Mode?.Trim().ToLowerInvariant();
        if (mode is not ("bank" or "cari")) return Fail("VALIDATION_ERROR", "İşleme biçimi 'bank' (banka hareketi) ya da 'cari' (yalnızca cari) olmalı.");
        var row = store.GetBankRow(id!);
        if (row is null) return Fail("NOT_FOUND", "Hareket bulunamadı.");
        if (row.Status != BankRowStatus.Assigned || row.CustomerCode is null) return Fail("NOT_ASSIGNED", "Önce hareketi bir cariye eşleyin.");
        users.Audit(user, "bank_post", "MODEL_UNVERIFIED", id, ip, mode);
        return Fail("BANK_MODEL_UNVERIFIED",
            "WOLVOX'a banka/cari hareketi yazımı henüz açılmadı: WOLVOX'taki kayıt biçimi gerçek bir referans hareketle doğrulanmadı (docs/bank-module.md §4). " +
            "Hareket eşli kalır; hiçbir şey yazılmadı.");
    }

    /// <summary>Eşlemeyi ya da atlamayı geri alır (hareket yeniden "eşlenmemiş" olur). Hatırlanan eşleme silinmez.</summary>
    public object Reset(string id, string user, string? ip)
    {
        if (!IdPattern().IsMatch(id ?? "")) return Fail("VALIDATION_ERROR", "Geçersiz hareket kimliği.");
        if (!store.UpdateBankRow(id!, BankRowStatus.New, null, null, null, user)) return Fail("NOT_FOUND", "Hareket bulunamadı.");
        users.Audit(user, "bank_reset", "OK", id, ip);
        return new { Reset = true };
    }
}
