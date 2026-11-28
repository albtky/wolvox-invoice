using System.Globalization;
using Wolvox.Invoice.Core.Customer;
using Wolvox.Invoice.Core.Text;

namespace Wolvox.Invoice.Adapters.Wolvox;

/// <summary>
/// Web arayüzü için cari ve stok listesi (salt okunur). Aktif kartlar bellekte önbelleklenir (varsayılan 5 dk);
/// arama Türkçe harf duyarsız. Sonuçlar yalnızca aday: faturaya giden seçim kullanıcının seçtiği kod ile yapılır.
/// </summary>
public sealed class WolvoxDirectory(WolvoxReadOnlyDb db, TimeSpan? ttl = null)
{
    public sealed record CustomerEntry(long Id, string Code, string Name, string? TaxNumber, string? TcNumber, string? City,
        int? EInvoiceUsage, bool PublicInstitution,
        string? CurrencySymbol = null,   // CARI.DOVIZ_BIRIMI, yalnızca DOVIZ_KULLAN=1 ise (ör. "$")
        int? EInvoiceAccount = null)     // CARI.EFATURA_HESAP: 2 = varsayılan USD belge
    {
        // Yalnız liste ve veri temizliği süzgeçleri için
        public string? TaxOffice { get; init; }
        public string? Address { get; init; }
        public string? District { get; init; }
        public string? Phone { get; init; }       // TEL1, yoksa CEP_TEL, yoksa TEL2
        public string? Email { get; init; }

        /// <summary>Uyduğu süzgeç anahtarları (<see cref="CustomerQuality"/>); liste yüklenirken hesaplanır.</summary>
        public IReadOnlySet<string> Tags { get; init; } = new HashSet<string>();

        internal string Key { get; init; } = "";
    }

    /// <summary>Kartlara süzgeç etiketlerini ekler (mükerrer numara tüm aktif kartlara göre).</summary>
    private static List<CustomerEntry> Tagged(List<CustomerEntry> cards)
    {
        var shared = CustomerQuality.SharedNumbers(cards.Select(c => (c.TaxNumber, c.TcNumber)));
        return cards.Select(c => c with
        {
            Tags = CustomerQuality.Tags(new CustomerQualityInput(c.Name, c.TaxNumber, c.TcNumber, c.TaxOffice, c.Address, c.City, c.District,
                c.Phone, c.Email), shared),
        }).ToList();
    }

    public sealed record StockEntry(long Id, string Code, string Name, string? Barcode, string? Unit, decimal? VatRate)
    {
        internal string Key { get; init; } = "";
    }

    /// <param name="Suggested">Kesin eşleşme yoktu; benzerlik önerisi ("Bunu mu demek istediniz?") — asla otomatik seçilmez.</param>
    public sealed record Hit<T>(T Entry, int Score, bool Exact, bool Suggested = false);

    /// <summary>Kesin arama boşsa benzer adlar (puan ≥ eşik, en yüksek önce).</summary>
    private static List<Hit<T>> Suggest<T>(IEnumerable<T> all, Func<T, string> key, string[] tokens, int limit) =>
        all.Select(e => (Entry: e, Score: TurkishSearch.SimilarityScore(tokens, key(e))))
            .Where(x => x.Score >= TurkishSearch.SuggestionThreshold)
            .OrderByDescending(x => x.Score).ThenBy(x => key(x.Entry), StringComparer.Ordinal)
            .Take(limit)
            .Select(x => new Hit<T>(x.Entry, (int)Math.Round(x.Score * 100), false, Suggested: true))
            .ToList();

    private readonly TimeSpan _ttl = ttl ?? TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _gate = new(1, 1);
    private (DateTime At, List<CustomerEntry> Items)? _customers;
    private (DateTime At, List<StockEntry> Items)? _stocks;

    public async Task<IReadOnlyList<Hit<CustomerEntry>>> SearchCustomersAsync(string? query, int limit, CancellationToken ct = default)
    {
        var tokens = TurkishSearch.Tokens(query);
        if (tokens.Length == 0) return [];
        var all = await CustomersAsync(ct);
        var hits = all
            .Select(c =>
            {
                var exact = TurkishSearch.ExactKey(query!, c.Code) || TurkishSearch.ExactKey(query!, c.TaxNumber) || TurkishSearch.ExactKey(query!, c.TcNumber);
                return new Hit<CustomerEntry>(c, exact ? 1000 : TurkishSearch.NameScore(tokens, c.Key), exact);
            })
            .Where(h => h.Score > 0)
            .OrderByDescending(h => h.Score).ThenBy(h => h.Entry.Name, StringComparer.Ordinal)
            .Take(limit).ToList();
        // Rakamdan ibaret aramada (VKN/TCKN/kod) benzerlik önerisi yapılmaz
        return hits.Count > 0 || tokens.All(t => t.All(char.IsDigit)) ? hits : Suggest(all, c => c.Key, tokens, Math.Min(limit, 5));
    }

    public async Task<IReadOnlyList<Hit<StockEntry>>> SearchStocksAsync(string? query, int limit, CancellationToken ct = default)
    {
        var tokens = TurkishSearch.Tokens(query);
        if (tokens.Length == 0) return [];
        var all = await StocksAsync(ct);
        var hits = all
            .Select(s =>
            {
                var exact = TurkishSearch.ExactKey(query!, s.Code) || TurkishSearch.ExactKey(query!, s.Barcode);
                return new Hit<StockEntry>(s, exact ? 1000 : TurkishSearch.NameScore(tokens, s.Key), exact);
            })
            .Where(h => h.Score > 0)
            .OrderByDescending(h => h.Score).ThenBy(h => h.Entry.Name, StringComparer.Ordinal)
            .Take(limit).ToList();
        return hits.Count > 0 || tokens.All(t => t.All(char.IsDigit)) ? hits : Suggest(all, s => s.Key, tokens, Math.Min(limit, 5));
    }

    private static readonly StringComparer TrOrder = StringComparer.Create(new CultureInfo("tr-TR"), true);

    /// <summary>Liste sayfası: toplam kayıt ve istenen sayfa (1'den başlar; son sayfadan öteye gidilirse son sayfa).</summary>
    public sealed record Listing<T>(IReadOnlyList<T> Items, int Total, int Page, int Size, int Pages);

    /// <summary>Süzgeçli cari sayfası. <see cref="Counts"/>: aramaya uyan kartlarda anahtar başına sayı ("all" = hepsi).</summary>
    public sealed record CustomerListing(Listing<CustomerEntry> Page, IReadOnlyDictionary<string, int> Counts);

    private static Listing<T> Slice<T>(IReadOnlyList<T> sorted, int page, int size)
    {
        size = size is 20 or 50 or 100 ? size : 20;
        var pages = Math.Max(1, (sorted.Count + size - 1) / size);
        page = Math.Clamp(page, 1, pages);
        return new Listing<T>(sorted.Skip((page - 1) * size).Take(size).ToList(), sorted.Count, page, size, pages);
    }

    /// <summary>Aktif cariler (arama boşsa ada göre, doluysa arama puanına göre), sayfalı. Öneri ("bunu mu demek istediniz") listelenmez.</summary>
    public async Task<Listing<CustomerEntry>> ListCustomersAsync(string? query, int page, int size, CancellationToken ct = default) =>
        (await ListCustomersAsync(query, page, size, null, ct)).Page;

    /// <summary>Arama + temizlik süzgeçleri. Aramasız "mükerrer numara" süzgecinde aynı numaralı kartlar yan yana gelir.</summary>
    public async Task<CustomerListing> ListCustomersAsync(string? query, int page, int size, CustomerFilter? filter, CancellationToken ct = default)
    {
        var found = await SearchListAsync(query, ct);
        var counts = CustomerQuality.NumberKeys.Concat(CustomerQuality.MissingKeys).ToDictionary(k => k, k => found.Count(c => c.Tags.Contains(k)));
        counts["all"] = found.Count;
        if (filter is null || filter.IsEmpty) return new CustomerListing(Slice(found, page, size), counts);
        var matched = found.Where(c => filter.Matches(c.Tags)).ToList();
        if (filter.Number == CustomerQuality.NumberDuplicate && TurkishSearch.Tokens(query).Length == 0)
        {
            var shared = CustomerQuality.SharedNumbers((await CustomersAsync(ct)).Select(c => (c.TaxNumber, c.TcNumber)));
            matched = matched.OrderBy(c => CustomerQuality.Numbers(c.TaxNumber, c.TcNumber).Where(shared.Contains).Min(StringComparer.Ordinal),
                StringComparer.Ordinal).ThenBy(c => c.Name, TrOrder).ToList();
        }
        return new CustomerListing(Slice(matched, page, size), counts);
    }

    /// <summary>Aramaya uyan aktif cariler, listelenme sırasıyla.</summary>
    private async Task<List<CustomerEntry>> SearchListAsync(string? query, CancellationToken ct)
    {
        var all = await CustomersAsync(ct);
        var tokens = TurkishSearch.Tokens(query);
        if (tokens.Length == 0) return all.OrderBy(c => c.Name, TrOrder).ToList();
        return all
            .Select(c =>
            {
                var exact = TurkishSearch.ExactKey(query!, c.Code) || TurkishSearch.ExactKey(query!, c.TaxNumber) || TurkishSearch.ExactKey(query!, c.TcNumber);
                return (Entry: c, Score: exact ? 1000 : TurkishSearch.NameScore(tokens, c.Key));
            })
            .Where(h => h.Score > 0)
            .OrderByDescending(h => h.Score).ThenBy(h => h.Entry.Name, TrOrder)
            .Select(h => h.Entry).ToList();
    }

    /// <summary>Aktif stoklar (arama boşsa ada göre), sayfalı.</summary>
    public async Task<Listing<StockEntry>> ListStocksAsync(string? query, int page, int size, CancellationToken ct = default)
    {
        var all = await StocksAsync(ct);
        var tokens = TurkishSearch.Tokens(query);
        if (tokens.Length == 0) return Slice(all.OrderBy(s => s.Name, TrOrder).ToList(), page, size);
        var hits = all
            .Select(s =>
            {
                var exact = TurkishSearch.ExactKey(query!, s.Code) || TurkishSearch.ExactKey(query!, s.Barcode);
                return (Entry: s, Score: exact ? 1000 : TurkishSearch.NameScore(tokens, s.Key));
            })
            .Where(h => h.Score > 0)
            .OrderByDescending(h => h.Score).ThenBy(h => h.Entry.Name, TrOrder)
            .Select(h => h.Entry).ToList();
        return Slice(hits, page, size);
    }

    /// <summary>Önbelleği verilen kartlarla doldurur: yalnızca testler (Firebird olmadan servis testi; <c>ttl</c> uzun verilmelidir). Üretimde çağrılmaz.</summary>
    public void Prime(IEnumerable<CustomerEntry> customers, IEnumerable<StockEntry> stocks)
    {
        _customers = (DateTime.UtcNow, Tagged(customers.Select(c => c with { Key = TurkishSearch.Normalize(c.Name) }).ToList()));
        _stocks = (DateTime.UtcNow, stocks.Select(s => s with { Key = TurkishSearch.Normalize(s.Name) }).ToList());
    }

    /// <summary>Önbelleği boşaltır (Kolay Fatura'dan yeni kart açılınca arama hemen görsün).</summary>
    public void Invalidate()
    {
        _customers = null;
        _stocks = null;
    }

    public async Task<CustomerEntry?> CustomerByCodeAsync(string code, CancellationToken ct = default) =>
        (await CustomersAsync(ct)).FirstOrDefault(c => c.Code == code.Trim());

    /// <summary>VKN ya da TCKN'si tam olarak bu olan aktif cariler (gelen e-faturanın tedarikçisi).</summary>
    public async Task<IReadOnlyList<CustomerEntry>> CustomersByTaxIdAsync(string taxId, CancellationToken ct = default) =>
        (await CustomersAsync(ct)).Where(c => c.TaxNumber == taxId.Trim() || c.TcNumber == taxId.Trim()).ToList();

    /// <summary>Ana barkodu tam olarak bu olan stoklar.</summary>
    public async Task<IReadOnlyList<StockEntry>> StocksByBarcodeAsync(string barcode, CancellationToken ct = default) =>
        (await StocksAsync(ct)).Where(s => s.Barcode is { } b && b.Trim() == barcode.Trim()).ToList();

    public async Task<StockEntry?> StockByCodeAsync(string code, CancellationToken ct = default) =>
        (await StocksAsync(ct)).FirstOrDefault(s => s.Code == code.Trim());

    private async Task<List<CustomerEntry>> CustomersAsync(CancellationToken ct)
    {
        if (_customers is { } c && DateTime.UtcNow - c.At < _ttl) return c.Items;
        await _gate.WaitAsync(ct);
        try
        {
            if (_customers is { } c2 && DateTime.UtcNow - c2.At < _ttl) return c2.Items;
            var items = await db.QueryAsync("""
                SELECT BLKODU, CARIKODU, TICARI_UNVANI, ADI, SOYADI, VERGI_NO, TC_KIMLIK_NO, ILI_1, EFATURA_KULLAN, KAMU_KURUMU,
                       DOVIZ_KULLAN, DOVIZ_BIRIMI, EFATURA_HESAP, VERGI_DAIRESI, ADRESI_1, ILCESI_1, TEL1, CEP_TEL, TEL2, E_MAIL
                FROM CARI WHERE COALESCE(SILINDI, 0) = 0 AND COALESCE(AKTIF, 1) = 1
                """, null, async r =>
            {
                var list = new List<CustomerEntry>();
                while (await r.ReadAsync(ct))
                {
                    var unvan = WolvoxReadOnlyDb.GetString(r, 2)?.Trim();
                    var adSoyad = string.Join(' ', new[] { WolvoxReadOnlyDb.GetString(r, 3), WolvoxReadOnlyDb.GetString(r, 4) }
                        .Where(s => !string.IsNullOrWhiteSpace(s)).Select(s => s!.Trim()));
                    var name = !string.IsNullOrWhiteSpace(unvan) ? unvan : adSoyad;
                    list.Add(new CustomerEntry(r.GetInt64(0), WolvoxReadOnlyDb.GetString(r, 1)?.Trim() ?? "", name,
                        Blank(WolvoxReadOnlyDb.GetString(r, 5)), Blank(WolvoxReadOnlyDb.GetString(r, 6)), Blank(WolvoxReadOnlyDb.GetString(r, 7)),
                        WolvoxReadOnlyDb.GetInt(r, 8), WolvoxReadOnlyDb.GetInt(r, 9) == 1,
                        WolvoxReadOnlyDb.GetInt(r, 10) == 1 ? Blank(WolvoxReadOnlyDb.GetString(r, 11)) : null,
                        WolvoxReadOnlyDb.GetInt(r, 12))
                    {
                        Key = TurkishSearch.Normalize(name),
                        TaxOffice = Blank(WolvoxReadOnlyDb.GetString(r, 13)), Address = Blank(WolvoxReadOnlyDb.GetString(r, 14)),
                        District = Blank(WolvoxReadOnlyDb.GetString(r, 15)),
                        Phone = Blank(WolvoxReadOnlyDb.GetString(r, 16)) ?? Blank(WolvoxReadOnlyDb.GetString(r, 17))
                            ?? Blank(WolvoxReadOnlyDb.GetString(r, 18)),
                        Email = Blank(WolvoxReadOnlyDb.GetString(r, 19)),
                    });
                }
                return list;
            }, ct);
            items = Tagged(items);
            _customers = (DateTime.UtcNow, items);
            return items;
        }
        finally { _gate.Release(); }
    }

    private async Task<List<StockEntry>> StocksAsync(CancellationToken ct)
    {
        if (_stocks is { } s && DateTime.UtcNow - s.At < _ttl) return s.Items;
        await _gate.WaitAsync(ct);
        try
        {
            if (_stocks is { } s2 && DateTime.UtcNow - s2.At < _ttl) return s2.Items;
            var items = await db.QueryAsync("""
                SELECT BLKODU, STOKKODU, STOK_ADI, BARKODU, BIRIMI, KDV_ORANI
                FROM STOK WHERE COALESCE(AKTIF, 1) = 1
                """, null, async r =>
            {
                var list = new List<StockEntry>();
                while (await r.ReadAsync(ct))
                {
                    var name = WolvoxReadOnlyDb.GetString(r, 2)?.Trim() ?? "";
                    list.Add(new StockEntry(r.GetInt64(0), WolvoxReadOnlyDb.GetString(r, 1)?.Trim() ?? "", name,
                        Blank(WolvoxReadOnlyDb.GetString(r, 3)), Blank(WolvoxReadOnlyDb.GetString(r, 4)), WolvoxReadOnlyDb.GetDecimalFromDouble(r, 5))
                        { Key = TurkishSearch.Normalize(name) });
                }
                return list;
            }, ct);
            _stocks = (DateTime.UtcNow, items);
            return items;
        }
        finally { _gate.Release(); }
    }

    private static string? Blank(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();
}
