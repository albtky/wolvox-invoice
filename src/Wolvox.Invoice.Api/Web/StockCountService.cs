using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.StockCount;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Core.Config;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.StockCount;
using StockCard = Wolvox.Invoice.Adapters.Wolvox.StockCount.StockCountReader.StockCard;

namespace Wolvox.Invoice.Api.Web;

public sealed class StockCountCreateInput
{
    public string? Title { get; set; }
    public string? Depo { get; set; }
}

public sealed class StockCountScanInput
{
    /// <summary>Barkod (ana/ek), stok kodu. Kesin eşleşme; ad ile arama yok.</summary>
    public string? Code { get; set; }

    /// <summary>Eklenecek adet (boşsa 1).</summary>
    public decimal? Quantity { get; set; }
}

public sealed class StockCountQuantityInput
{
    /// <summary>Sayılan toplam adet (doğrudan ayarlanır; 0 geçerli).</summary>
    public decimal? Quantity { get; set; }
}

public sealed class StockCountImportInput
{
    /// <summary>.xlsx dosyası, base64 (en fazla 5 MB).</summary>
    public string? File { get; set; }

    /// <summary>"preview" (varsayılan: yalnızca eşleştirir, hiçbir şey kaydetmez) ya da "apply" (sayıma işler).</summary>
    public string? Mode { get; set; }

    /// <summary>"set" (varsayılan): ürünün sayılan adedi dosyadaki olur · "add": dosyadaki adet mevcut adede eklenir.</summary>
    public string? How { get; set; }
}

public sealed class StockCountCommitInput
{
    /// <summary>Önizlemedeki özet (sistem bakiyesi + sayılan adetler). Yazım anında farklıysa yazılmaz.</summary>
    public string? Hash { get; set; }
}

/// <summary>
/// Stok sayımı: oturum (depo) aç, barkod okut, adet gir, önizle ve WOLVOX'a işle (<see cref="CommitAsync"/>).
/// Okuma/önizleme WOLVOX'u SALT OKUNUR kullanır. Yazım yalnızca <c>.env WOLVOX_ALLOW_STOCKCOUNT_WRITE=true</c> + <see cref="WriteGuard"/>
/// koşullarıyla (varsayılan KAPALI; DRY_RUN'da yalnızca plan özeti döner) ve oturum başına bir kez (OPEN → POSTING → POSTED).
/// </summary>
public sealed class StockCountService(SubmissionStore store, WolvoxReadOnlyDb db, WebUserStore users, IntegrationOptions options,
    IReadOnlyDictionary<string, string> env, ApiPaths paths, ILogger<StockCountService> log)
{
    public const decimal MaxQuantity = 1_000_000m;
    public const string WriteFlag = "WOLVOX_ALLOW_STOCKCOUNT_WRITE";
    public const string ProfileFile = "wolvox-stockcount-zeros.json";

    private readonly StockCountReader _reader = new(db);
    private readonly StockCountWriteService _writer = new(db);
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<string, SemaphoreSlim> WriteLocks = new(StringComparer.OrdinalIgnoreCase);

    public bool WriteFlagOn => bool.TryParse(env.GetValueOrDefault(WriteFlag), out var v) && v;

    /// <summary>WRITE: gerçekten yazılır · DRY_RUN: yalnızca plan · DISABLED: sayım yazma izni kapalı.</summary>
    public string WriteMode => options.DryRun || !options.AllowDirectDbWrite ? "DRY_RUN" : WriteFlagOn ? "WRITE" : "DISABLED";

    /// <summary>Varsayılan-sıfır profili: önce şirketin config'i, sonra üst klasörlerde (şirkete özel klasörde yoksa ortak config).</summary>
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

    private static InvoiceResponse Fail(string code, params string[] errors) => new() { ErrorCode = code, Errors = errors.ToList() };

    private static bool ValidQuantity(decimal q, bool allowZero) =>
        (allowZero ? q >= 0m : q > 0m) && q <= MaxQuantity && decimal.Round(q, 4) == q;

    public async Task<object> DepotsAsync(CancellationToken ct)
    {
        var d = await _reader.ReadDepotsAsync(ct);
        return new { Items = d.Names, Main = d.Main };
    }

    public object List() => new { Items = store.ListStockCountSessions() };

    public object Get(string id)
    {
        var s = store.GetStockCountSession(id);
        return s is null ? Fail("NOT_FOUND", "Sayım oturumu bulunamadı.") : new { Session = s, Items = store.ListStockCountItems(id) };
    }

    /// <summary>
    /// Tek sayımın Excel dökümü (<see cref="StockCountExport"/>). Yalnızca entegrasyonun kendi deposunu okur; WOLVOX'a dokunmaz,
    /// hiçbir şeyi değiştirmez (her durumdaki sayım indirilebilir). Oturum yoksa null.
    /// </summary>
    public (byte[] File, string FileName)? Export(string id, string user, string? ip)
    {
        var s = store.GetStockCountSession(id);
        if (s is null) return null;
        var items = store.ListStockCountItems(id);
        users.Audit(user, "stockcount_export", "OK", id, ip, $"{items.Count} ürün");
        return (StockCountExport.Build(items), StockCountExport.FileName(s, DateTimeOffset.Now));
    }

    /// <summary>
    /// Excel'den içeri alma (<see cref="StockCountImport"/>): her satır stok kodu (yoksa barkod) ile WOLVOX stok kartına KESİN eşleşir
    /// (ad ile arama yok; eşleşmeyen ya da birden fazla karta giden satır alınmaz, listelenir). Aynı ürün dosyada birden çok satırdaysa adetler toplanır.
    /// "preview" yalnızca özet döner; "apply" sayıma işler (<c>set</c>: adet dosyadaki olur · <c>add</c>: mevcut adede eklenir). Yalnızca açık sayımda.
    /// WOLVOX'a hiçbir şey yazılmaz; sayım yine normal önizleme ve "WOLVOX'a işle" onayıyla işlenir.
    /// </summary>
    public async Task<object> ImportAsync(string id, StockCountImportInput i, string user, string? ip, CancellationToken ct)
    {
        var session = store.GetStockCountSession(id);
        if (session is null) return Fail("NOT_FOUND", "Sayım oturumu bulunamadı.");
        if (session.Status != StockCountStatus.Open) return Fail("SESSION_CLOSED", "Sayım oturumu açık değil.");
        var apply = string.Equals(i.Mode, "apply", StringComparison.OrdinalIgnoreCase);
        if (!apply && !string.IsNullOrEmpty(i.Mode) && !string.Equals(i.Mode, "preview", StringComparison.OrdinalIgnoreCase))
            return Fail("VALIDATION_ERROR", "Mod \"preview\" ya da \"apply\" olmalı.");
        var add = string.Equals(i.How, "add", StringComparison.OrdinalIgnoreCase);
        if (!add && !string.IsNullOrEmpty(i.How) && !string.Equals(i.How, "set", StringComparison.OrdinalIgnoreCase))
            return Fail("VALIDATION_ERROR", "Yöntem \"set\" ya da \"add\" olmalı.");
        if (string.IsNullOrEmpty(i.File) || i.File.Length > StockCountImport.MaxFileBytes * 4 / 3 + 16)
            return Fail("VALIDATION_ERROR", "Excel dosyası gerekli (en fazla 5 MB).");
        byte[] bytes;
        try { bytes = Convert.FromBase64String(i.File); }
        catch (FormatException) { return Fail("VALIDATION_ERROR", "Dosya okunamadı."); }
        var parsed = StockCountImport.Parse(bytes);
        if (parsed.Error is not null) return Fail("IMPORT_FILE", parsed.Error);

        // Kesin eşleşme: önce stok kodu, bulunamazsa barkod. Aynı anahtar tekrar sorgulanmaz.
        var cache = new Dictionary<string, List<StockCard>>(StringComparer.OrdinalIgnoreCase);
        async Task<List<StockCard>> Find(string key)
        {
            if (!cache.TryGetValue(key, out var found)) cache[key] = found = await _reader.FindStockAsync(key, ct);
            return found;
        }
        var matched = new Dictionary<long, (StockCard Card, decimal Qty, int Rows)>();
        var notFound = new List<object>();
        var ambiguous = new List<object>();
        foreach (var row in parsed.Rows)
        {
            StockCard? card = null;
            var many = false;
            foreach (var key in new[] { row.Code, row.Barcode }.Where(k => k is not null).Distinct(StringComparer.OrdinalIgnoreCase))
            {
                var found = await Find(key!);
                if (found.Count == 1) { card = found[0]; break; }
                if (found.Count > 1) { many = true; break; }
            }
            if (card is null) { (many ? ambiguous : notFound).Add(new { row.Row, Code = row.Code ?? row.Barcode }); continue; }
            matched[card.Id] = matched.TryGetValue(card.Id, out var m) ? (m.Card, m.Qty + row.Quantity, m.Rows + 1) : (card, row.Quantity, 1);
        }
        var tooLarge = matched.Where(x => x.Value.Qty > MaxQuantity).ToList();
        foreach (var x in tooLarge) matched.Remove(x.Key);

        var existing = store.ListStockCountItems(id).ToDictionary(x => x.StockId);
        var lines = matched.Values.Select(m =>
        {
            var current = existing.TryGetValue(m.Card.Id, out var e) ? e.Counted : 0m;
            return new { m.Card.Id, m.Card.Code, m.Card.Name, Current = current, File = m.Qty, Result = add ? current + m.Qty : m.Qty, m.Rows };
        }).OrderBy(l => l.Code, StringComparer.Ordinal).ToList();
        var summary = new
        {
            Rows = parsed.Rows.Count, Products = lines.Count, Total = lines.Sum(l => l.File), Mode = add ? "add" : "set",
            Duplicates = lines.Count(l => l.Rows > 1), NewProducts = lines.Count(l => !existing.ContainsKey(l.Id)),
            ExistingProducts = lines.Count(l => existing.ContainsKey(l.Id)),
        };
        var skipped = new
        {
            NotFound = notFound.Take(100), NotFoundCount = notFound.Count, Ambiguous = ambiguous.Take(100), AmbiguousCount = ambiguous.Count,
            Invalid = parsed.Problems.Take(100).Select(p => new { p.Row, p.Reason }), InvalidCount = parsed.Problems.Count,
            TooLarge = tooLarge.Select(x => x.Value.Card.Code),
        };
        if (!apply) return new { Applied = false, Summary = summary, Skipped = skipped, Lines = lines.Take(200) };

        if (lines.Count == 0) return Fail("NOTHING_TO_IMPORT", "Sayıma alınacak eşleşen ürün yok.");
        var imported = 0;
        foreach (var l in lines)
        {
            if (add && l.File == 0m) continue;   // 0 eklemek değişiklik değildir
            var card = matched[l.Id].Card;
            var result = store.UpsertStockCountItem(id, card.Id, card.Code, card.Name, card.Barcode, l.File, add, user);
            if (result is null) return Fail("SESSION_CLOSED", $"Sayım oturumu içeri alma sırasında kapandı; {imported} ürün alındı.");
            imported++;
        }
        users.Audit(user, "stockcount_import", "OK", id, ip, $"{imported} ürün, {(add ? "ekle" : "üzerine yaz")}; atlanan: {notFound.Count + ambiguous.Count + parsed.Problems.Count}");
        log.LogInformation("Sayıma Excel'den ürün alındı: {User} {Id} {Count} ürün ({How})", user, id, imported, add ? "add" : "set");
        return new { Applied = true, Imported = imported, Summary = summary, Skipped = skipped, Session = store.GetStockCountSession(id), Items = store.ListStockCountItems(id) };
    }

    public async Task<object> CreateAsync(StockCountCreateInput i, string user, string? ip, CancellationToken ct)
    {
        var depots = await _reader.ReadDepotsAsync(ct);
        var depo = depots.Names.FirstOrDefault(n => string.Equals(n, i.Depo?.Trim(), StringComparison.OrdinalIgnoreCase));
        if (depo is null) return Fail("DEPO_NOT_FOUND", $"Depo bulunamadı: {i.Depo?.Trim() ?? "(boş)"}. Seçenekler: {string.Join(", ", depots.Names)}");
        var title = string.IsNullOrWhiteSpace(i.Title) ? $"{depo} sayımı {DateTime.Now:yyyy-MM-dd HH:mm}" : i.Title.Trim();
        if (title.Length > 100) return Fail("VALIDATION_ERROR", "Başlık en fazla 100 karakter.");
        var now = DateTimeOffset.Now;
        var s = new StockCountSession(Guid.NewGuid().ToString("N"), title, depo, StockCountStatus.Open, user, now, now);
        store.InsertStockCountSession(s);
        users.Audit(user, "stockcount_create", "OK", s.Id, ip, $"{depo}");
        log.LogInformation("Sayım oturumu açıldı: {User} {Id} {Depo}", user, s.Id, depo);
        return new { Session = s, Items = Array.Empty<StockCountItem>() };
    }

    /// <summary>Barkod/stok kodu okut: stok bulunursa adet eklenir (varsayılan +1). Bulunamazsa STOCK_NOT_FOUND (kart açılabilir).</summary>
    public async Task<object> ScanAsync(string id, StockCountScanInput i, string user, string? ip, CancellationToken ct)
    {
        var session = store.GetStockCountSession(id);
        if (session is null) return Fail("NOT_FOUND", "Sayım oturumu bulunamadı.");
        if (session.Status != StockCountStatus.Open) return Fail("SESSION_CLOSED", "Sayım oturumu açık değil.");
        var code = i.Code?.Trim();
        if (string.IsNullOrEmpty(code) || code.Length > 100) return Fail("VALIDATION_ERROR", "Barkod/stok kodu gerekli (en fazla 100 karakter).");
        var qty = i.Quantity ?? 1m;
        if (!ValidQuantity(qty, allowZero: false)) return Fail("VALIDATION_ERROR", "Adet 0'dan büyük, en fazla 1.000.000 ve en çok 4 ondalık olmalı.");

        var found = await _reader.FindStockAsync(code, ct);
        if (found.Count == 0)
            return new InvoiceResponse
            {
                ErrorCode = "STOCK_NOT_FOUND",
                Errors = [$"Stok bulunamadı: {code}. Stok kartı açabilirsiniz (Stok ekle); barkod hazır gelir."],
            };
        if (found.Count > 1)
            return new { ErrorCode = "AMBIGUOUS_STOCK", Errors = new[] { "Bu barkod/kod birden fazla stoğa ait; birini seçin." }, Candidates = found };

        var card = found[0];
        var result = store.UpsertStockCountItem(id, card.Id, card.Code, card.Name, card.Barcode ?? code, qty, add: true, user);
        if (result is null) return Fail("SESSION_CLOSED", "Sayım oturumu açık değil.");
        var system = StockCalculator.Balance(await _reader.ReadMovementsAsync([card.Id], ct), DateTime.Now, DepoScope.Only(session.Depo));
        return new
        {
            Item = new { card.Id, card.Code, card.Name, card.Barcode },
            result.Value.Counted, result.Value.Scans, Added = qty, SystemBalance = system, Diff = result.Value.Counted - system,
        };
    }

    public object SetQuantity(string id, long stockId, StockCountQuantityInput i, string user, string? ip)
    {
        var session = store.GetStockCountSession(id);
        if (session is null) return Fail("NOT_FOUND", "Sayım oturumu bulunamadı.");
        if (session.Status != StockCountStatus.Open) return Fail("SESSION_CLOSED", "Sayım oturumu açık değil.");
        if (i.Quantity is not { } q || !ValidQuantity(q, allowZero: true))
            return Fail("VALIDATION_ERROR", "Adet 0 ile 1.000.000 arasında, en çok 4 ondalık olmalı.");
        var item = store.ListStockCountItems(id).FirstOrDefault(x => x.StockId == stockId);
        if (item is null) return Fail("NOT_FOUND", "Bu stok oturumda yok.");
        store.UpsertStockCountItem(id, stockId, item.StockCode, item.StockName, item.Barcode, q, add: false, user);
        users.Audit(user, "stockcount_set_qty", "OK", id, ip, $"{item.StockCode}={q}");
        return Get(id);
    }

    public object Remove(string id, long stockId, string user, string? ip)
    {
        if (!store.RemoveStockCountItem(id, stockId)) return Fail("NOT_FOUND", "Stok oturumda yok ya da oturum açık değil.");
        users.Audit(user, "stockcount_remove", "OK", id, ip, stockId.ToString());
        return Get(id);
    }

    /// <summary>
    /// Sayımı listeden siler (yumuşak silme; kullanıcı isteği 2026-11-05). WOLVOX'a dokunmaz: işlenmiş sayımın WOLVOX'taki stok hareketi silinmez,
    /// yalnızca bu listeden kalkar. Yazımı süren oturum silinemez. Silinen sayım "Silinen kayıtlar"dan geri alınabilir.
    /// </summary>
    public object Delete(string id, string user, string? ip)
    {
        var s = store.GetStockCountSession(id);
        if (s is null) return Fail("NOT_FOUND", "Sayım oturumu bulunamadı.");
        if (s.Status == StockCountStatus.Posting) return Fail("SESSION_POSTING", "Bu sayımın WOLVOX'a yazımı sürüyor ya da yarıda kalmış; silinemez. WOLVOX'ta kontrol edin.");
        if (!store.SoftDeleteStockCountSession(id, user)) return Fail("NOT_FOUND", "Sayım oturumu silinemedi.");
        users.Audit(user, "stockcount_delete", "OK", id, ip, s.Status);
        return new { Deleted = true, WasPosted = s.Status == StockCountStatus.Posted };
    }

    /// <summary>Silinen sayımlar (geri almak için).</summary>
    public object ListDeleted() => new { Items = store.ListDeletedStockCountSessions().Select(d => new { d.Session, d.DeletedAt, d.DeletedBy }).ToList() };

    /// <summary>Silinen sayımı sayım listesine geri alır.</summary>
    public object Restore(string id, string user, string? ip)
    {
        if (!store.RestoreStockCountSession(id)) return Fail("NOT_FOUND", "Silinmiş sayım bulunamadı.");
        users.Audit(user, "stockcount_restore", "OK", id, ip, null);
        return new { Restored = true };
    }

    public object Cancel(string id, string user, string? ip)
    {
        if (!store.CancelStockCountSession(id)) return Fail("NOT_FOUND", "Açık oturum bulunamadı.");
        users.Audit(user, "stockcount_cancel", "OK", id, ip, null);
        return Get(id);
    }

    /// <summary>Önizleme: sistem bakiyesi, fark, Tip 7 TL maliyeti ve TL karşılığı (WOLVOX salt okunur; hiçbir şey yazılmaz) + "WOLVOX'a işle" durumu.</summary>
    public async Task<object> PreviewAsync(string id, CancellationToken ct)
    {
        var session = store.GetStockCountSession(id);
        if (session is null) return Fail("NOT_FOUND", "Sayım oturumu bulunamadı.");
        var items = store.ListStockCountItems(id);
        var movements = await _reader.ReadMovementsAsync(items.Select(x => x.StockId), ct);
        var preview = StockCountPreviewBuilder.Build(session.Depo,
            items.Select(x => new CountedStock(x.StockId, x.StockCode, x.StockName, x.Barcode, x.Counted)), movements, DateTime.Now);

        object? write = null;
        if (session.Status == StockCountStatus.Open && items.Count > 0)
        {
            var wp = await _writer.PlanAsync(session.Depo, ToInputs(items), "onizleme", DateTime.Now, ct);
            write = new
            {
                Mode = WriteMode, wp.CanWrite, wp.Hash, wp.Errors, wp.Warnings, ProfileFound = FindProfile() is not null,
                Lines = wp.Lines.Count(l => l.Diff != 0), wp.Total,
            };
        }
        return new { Session = session, Preview = preview, WriteEnabled = WriteMode == "WRITE", Write = write };
    }

    private static List<StockCountItemInput> ToInputs(IEnumerable<StockCountItem> items) =>
        items.Select(x => new StockCountItemInput(x.StockId, x.StockCode, x.Counted)).ToList();

    /// <summary>
    /// "Tersine sayım": WOLVOX'a işlenmiş bir sayımın farklarını geri alacak yeni bir (açık) sayım oturumu hazırlar. Orijinal sayımın WOLVOX fişindeki
    /// fark satırları okunur; her ürün için hedef adet = şimdiki bakiye − orijinal fark. Hiçbir şey yazılmaz: kullanıcı normal önizleme ve
    /// "WOLVOX'a işle" onayıyla ters yönde yeni fiş yazar (eski fiş silinmez). Ya hepsi ya hiçbiri; bir kez geri alınabilir.
    /// </summary>
    public async Task<object> ReverseAsync(string id, string user, string? ip, CancellationToken ct)
    {
        var original = store.GetStockCountSession(id);
        if (original is null) return Fail("NOT_FOUND", "Sayım oturumu bulunamadı.");
        if (original.Status != StockCountStatus.Posted || original.WolvoxCountId is not { } countId)
            return Fail("NOT_POSTED", "Yalnızca WOLVOX'a işlenmiş sayım tersine çevrilir.");
        if (original.ReversalOf is not null) return Fail("REVERSAL_OF_REVERSAL", "Geri alma sayımı tekrar geri alınmaz; gerekirse yeni bir sayım yapın.");
        if (original.ReversedBy is not null) return Fail("ALREADY_REVERSED", "Bu sayım zaten geri alındı.");

        var lines = (await _reader.ReadCountLinesAsync(countId, ct)).Where(l => l.Diff is { } d && d != 0).ToList();
        if (lines.Count == 0) return Fail("REVERSAL_NOT_POSSIBLE", $"WOLVOX'ta fiş {countId} ya da fark satırları bulunamadı (silinmiş olabilir).");
        var ids = lines.Select(l => l.StockId).ToList();
        var infos = await _reader.ReadStockInfoAsync(ids, ct);
        var movements = await _reader.ReadMovementsAsync(ids, ct);
        var now = DateTime.Now;
        var scope = DepoScope.Only(original.Depo);
        var system = ids.Distinct().ToDictionary(i => i, i => StockCalculator.Balance(movements.Where(m => m.StockId == i), now, scope));
        var planned = StockCountReversalPlanner.Plan(
            lines.Select(l => new ReversalSource(l.StockId, infos.GetValueOrDefault(l.StockId)?.Code ?? l.StockId.ToString(), l.Diff!.Value)), system);
        if (planned.Errors.Count > 0) return Fail("REVERSAL_NOT_POSSIBLE", planned.Errors.ToArray());

        foreach (var open in store.ListOpenReversalSessions(id)) store.CancelStockCountSession(open.Id);   // eski taslak ters sayım yenisiyle değişir (bakiyeler güncel olsun)
        var at = DateTimeOffset.Now;
        var reversal = new StockCountSession(Guid.NewGuid().ToString("N"), $"Geri alma: {original.Title}", original.Depo, StockCountStatus.Open, user, at, at, ReversalOf: id);
        store.InsertStockCountSession(reversal);
        foreach (var item in planned.Items)
        {
            var info = infos.GetValueOrDefault(item.StockId);
            store.UpsertStockCountItem(reversal.Id, item.StockId, item.Code, info?.Name, info?.Barcode, item.Counted, add: false, user);
        }
        users.Audit(user, "stockcount_reverse", "OK", id, ip, $"yeni oturum {reversal.Id}; fiş {countId}");
        log.LogInformation("Tersine sayım hazırlandı: {User} {Original} → {Reversal} (fiş {CountId})", user, id, reversal.Id, countId);
        return new { Session = store.GetStockCountSession(reversal.Id), Items = store.ListStockCountItems(reversal.Id), OriginalId = id, OriginalCountId = countId };
    }

    /// <summary>
    /// "WOLVOX'a işle": önizlemedeki özetle yeniden planlar (bakiye değiştiyse durur), WriteGuard + sayım yazma bayrağını denetler,
    /// oturumu atomik olarak POSTING yapar, yazar, geri okuyup planla karşılaştırır, POSTED yapar. DRY_RUN'da hiçbir şey yazılmaz (yalnızca plan özeti).
    /// </summary>
    public async Task<object> CommitAsync(string id, StockCountCommitInput input, string user, string? ip, CancellationToken ct)
    {
        var session = store.GetStockCountSession(id);
        if (session is null) return Fail("NOT_FOUND", "Sayım oturumu bulunamadı.");
        if (session.Status != StockCountStatus.Open)
            return Fail(session.Status is StockCountStatus.Posted or StockCountStatus.Posting ? "ALREADY_POSTED" : "SESSION_CLOSED",
                session.Status == StockCountStatus.Posted ? $"Bu sayım zaten WOLVOX'a işlendi (fiş {session.WolvoxCountId})."
                : session.Status == StockCountStatus.Posting ? "Bu sayımın WOLVOX'a yazımı başlamış (ya da yarıda kalmış); WOLVOX'ta fişi kontrol edin, yeniden yazılmaz."
                : "Sayım oturumu açık değil.");
        var items = store.ListStockCountItems(id);
        if (items.Count == 0) return Fail("VALIDATION_ERROR", "Sayımda ürün yok.");

        // Tersine sayım: aynı yazma hattı; başlık açıklamasına geri alınan fiş yazılır, orijinal henüz geri alınmamış olmalı
        string? note = null;
        if (session.ReversalOf is { } originalId)
        {
            var original = store.GetStockCountSession(originalId);
            if (original is null || original.Status != StockCountStatus.Posted || original.ReversedBy is not null)
                return Fail("ALREADY_REVERSED", "Geri alınacak sayım artık geri alınabilir durumda değil (zaten geri alınmış ya da işlenmemiş).");
            note = $"geri alma: fiş {original.WolvoxCountId}";
        }

        var plan = await _writer.PlanAsync(session.Depo, ToInputs(items), user, DateTime.Now, ct, note);
        if (!plan.CanWrite) return Fail("PLAN_ERROR", plan.Errors.ToArray());
        if (!string.Equals(plan.Hash, input.Hash, StringComparison.Ordinal))
        {
            users.Audit(user, "stockcount_commit", "STALE", id, ip);
            return Fail("PREVIEW_STALE", "Sistem bakiyesi ya da sayılan adet önizlemeden sonra değişti. Önizlemeyi yenileyip tekrar onaylayın.");
        }
        var summary = new { Lines = plan.Lines.Count(l => l.Diff != 0), plan.Total, plan.Warnings, Depo = plan.Depo };

        if (WriteMode == "DRY_RUN")
        {
            users.Audit(user, "stockcount_commit", "DRY_RUN", id, ip);
            return new { DryRun = true, Written = false, Summary = summary, Warnings = plan.Warnings.Append("Prova: DRY_RUN açık ya da yazma izni kapalı; WOLVOX'a hiçbir şey yazılmadı.") };
        }
        if (WriteMode == "DISABLED")
        {
            users.Audit(user, "stockcount_commit", "WRITE_DISABLED", id, ip);
            return Fail("STOCKCOUNT_WRITE_DISABLED", $"WOLVOX'a sayım yazımı kapalı ({WriteFlag}=true değil). Sunucu yöneticisi açabilir.");
        }
        try { WriteGuard.Ensure(options, env, db.Options, productionCapable: true); }
        catch (InvalidOperationException ex)
        {
            users.Audit(user, "stockcount_commit", "WRITE_DENIED", id, ip, ex.Message);
            return Fail("WRITE_DENIED", ex.Message);
        }
        var profilePath = FindProfile();
        if (profilePath is null)
            return Fail("PROFILE_MISSING", $"config\\{ProfileFile} bulunamadı; sayım yazımı için gerekli (CLI stock-count-capture-defaults ile referans fişlerden üretilir).");

        var gate = WriteLocks.GetOrAdd(db.Options.Database, _ => new SemaphoreSlim(1, 1));
        await gate.WaitAsync(ct);
        try
        {
            // Yazımlar tek tek: önce oturumu POSTING yap (ikinci istek/çift tık yazamaz), sonra bakiyeyi yeniden doğrula
            if (!store.TryBeginStockCountPost(id)) return Fail("ALREADY_POSTED", "Bu sayım zaten işleniyor ya da işlendi.");
            StockCountWriteOutcome outcome;
            try
            {
                var fresh = await _writer.PlanAsync(session.Depo, ToInputs(items), user, DateTime.Now, ct, note);
                outcome = await _writer.WriteAsync(fresh, input.Hash!, DefaultValueProfile.Load(profilePath), ct);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                // Kayıt transaction'ı geri alındı (WOLVOX'ta fiş yok): oturum yeniden denenebilir
                store.AbortStockCountPost(id);
                log.LogError(ex, "Sayım WOLVOX'a yazılamadı {Id}", id);
                users.Audit(user, "stockcount_commit", "WOLVOX_ERROR", id, ip, ex.GetType().Name);
                return Fail("WOLVOX_ERROR", "Sayım WOLVOX'a yazılamadı (işlem geri alındı): " + ex.Message.Split('\n')[0]);
            }

            var issues = outcome.Verification
                .Where(v => v.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan)
                .Select(v => $"{v.Table}.{v.Column}: plan {v.Plan ?? "∅"}, WOLVOX {v.Golden ?? "∅"}").ToList();
            var detail = $"{outcome.RowsInserted} satır, evrak {outcome.FirstEvrak}–{outcome.LastEvrak}";
            store.FinishStockCountPost(id, outcome.CountId, detail);
            if (session.ReversalOf is { } reversed) store.MarkStockCountReversed(reversed, id);   // geri alınan sayım "geri alındı" olur
            users.Audit(user, "stockcount_commit", "POSTED", id, ip, $"fiş {outcome.CountId}; {detail}");
            log.LogInformation("Sayım WOLVOX'a işlendi: {User} {Id} fiş {CountId} {Detail}", user, id, outcome.CountId, detail);
            var warnings = plan.Warnings.ToList();
            if (outcome.VerificationError is not null || issues.Count > 0)
                warnings.Add("Sayım yazıldı; geri okuma kontrolünde fark var, WOLVOX'ta fişi kontrol edin.");
            return new
            {
                Written = true, DryRun = false, outcome.CountId, outcome.RowsInserted, outcome.FirstEvrak, outcome.LastEvrak, Summary = summary, Warnings = warnings,
                Verification = new { Clean = outcome.VerifiedClean, Issues = issues, outcome.VerificationError },
            };
        }
        finally { gate.Release(); }
    }
}
