using Wolvox.Invoice.Adapters.Wolvox;
using Wolvox.Invoice.Adapters.Wolvox.StockCount;
using Wolvox.Invoice.Core.Auth;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.StockCount;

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

/// <summary>
/// Stok sayımı: oturum (depo) aç, barkod okut, adet gir, önizle. Yalnızca entegrasyonun kendi deposunu (şirket başına SQLite) ve
/// WOLVOX'u SALT OKUNUR kullanır; stok güncelleme (WOLVOX'a sayım yazma) bu serviste YOKTUR ve ayrı, açık onaylı aşamadır.
/// </summary>
public sealed class StockCountService(SubmissionStore store, WolvoxReadOnlyDb db, WebUserStore users, ILogger<StockCountService> log)
{
    public const decimal MaxQuantity = 1_000_000m;

    private readonly StockCountReader _reader = new(db);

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

    public object Cancel(string id, string user, string? ip)
    {
        if (!store.CancelStockCountSession(id)) return Fail("NOT_FOUND", "Açık oturum bulunamadı.");
        users.Audit(user, "stockcount_cancel", "OK", id, ip, null);
        return Get(id);
    }

    /// <summary>Önizleme: sistem bakiyesi, fark, Tip 7 TL maliyeti ve TL karşılığı (WOLVOX salt okunur; hiçbir şey yazılmaz).</summary>
    public async Task<object> PreviewAsync(string id, CancellationToken ct)
    {
        var session = store.GetStockCountSession(id);
        if (session is null) return Fail("NOT_FOUND", "Sayım oturumu bulunamadı.");
        var items = store.ListStockCountItems(id);
        var movements = await _reader.ReadMovementsAsync(items.Select(x => x.StockId), ct);
        var preview = StockCountPreviewBuilder.Build(session.Depo,
            items.Select(x => new CountedStock(x.StockId, x.StockCode, x.StockName, x.Barcode, x.Counted)), movements, DateTime.Now);
        return new { Session = session, Preview = preview, WriteEnabled = false };
    }
}
