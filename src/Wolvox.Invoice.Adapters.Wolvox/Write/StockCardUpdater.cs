using System.Globalization;
using System.Text.RegularExpressions;
using FirebirdSql.Data.FirebirdClient;
using Wolvox.Invoice.Core.Cards;
using static Wolvox.Invoice.Adapters.Wolvox.WolvoxReadOnlyDb;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>Satış fiyatı satırı (STOK_FIYAT: ALIS_SATIS = 2, FIYAT_NO = 1 → "SATIŞ FİYATI -1"). RowCount: bu koşulu sağlayan satır sayısı.</summary>
public sealed record ExistingSalePrice(long RowId, decimal Price, string Account, int RowCount);

/// <summary>Düzenlenecek mevcut stok kartı (yalnızca düzenlenebilen alanlar).</summary>
public sealed record ExistingStock(long Id, string Code, string Name, string? Barcode, decimal Vat, decimal? VatBuy, decimal? VatSaleTpt,
    bool WebVisible, bool Active, ExistingSalePrice? Sale);

/// <summary>Tek kolon değişikliği (eski → yeni). Değerler WOLVOX'a yazılacak tipte: string, decimal (DOUBLE kolonlar) ya da int (SMALLINT).</summary>
public sealed record StockColumnChange(string Table, string Column, object? Old, object New)
{
    public string Describe() => $"{Table}.{Column}: {Show(Old)} → {Show(New)}";
    private static string Show(object? v) => v switch
    {
        null => "∅",
        decimal d => d.ToString("0.####", CultureInfo.InvariantCulture),
        _ => Convert.ToString(v, CultureInfo.InvariantCulture) ?? "",
    };
}

/// <summary>Güncelleme planı: önce/sonra farkı, hatalar (yazım durur) ve uyarılar. Saf veri; DB'ye erişmez.</summary>
public sealed record StockUpdatePlan(ExistingStock Before, IReadOnlyList<StockColumnChange> Changes, List<string> Errors, List<string> Warnings)
{
    public bool HasChanges => Changes.Count > 0;
}

public sealed record StockUpdateOutcome(IReadOnlyList<string> Applied, IReadOnlyList<string> Issues, string? VerificationError)
{
    public bool VerifiedClean => VerificationError is null && Issues.Count == 0;
}

/// <summary>Kart değişikliği sırasında başka bir yerden değiştirilmiş (iyimser kilit): yazılmadı, kart yeniden okunmalı.</summary>
public sealed class StockChangedException(string message) : Exception(message);

/// <summary>
/// Mevcut WOLVOX stok kartında sınırlı düzenleme (kullanıcı kararı 2026-10-29: Stok sayımı ekranından kart düzeltme).
/// Düzenlenebilenler: ürün adı (STOK_ADI), barkod (BARKODU), KDV oranı (KDV_ORANI; alış / satış KDV'si eskisiyle aynıysa onlar da),
/// "Web'de görünsün" (WEBDE_GORUNSUN) ve satış fiyatı (STOK_FIYAT "SATIŞ FİYATI -1", para birimi değişmez).
/// Kod, birim, muhasebe kodları, ek barkodlar (STOK_BARKOD) ve resim değişmez.
///
/// DOĞRULANMAMIŞ: bu yol için WOLVOX'un kendi kart düzenlemesinden alınmış referans fark (compare-golden) yoktur. Yazılan kolonlar kart
/// açılışında doğrulanmış kolonlardır; STOK.DEGISTIREN / DEGISTIRME_TARIHI'nin WOLVOX'ta düzenlemede dolduğu varsayımdır (tetikleyici
/// dolduruyor görünmüyor). Fiyat değişimini STOK_FIYATUPDATE / STOK_FIYAT_SFD_TRG tetikleyicileri işler (etiket bayrağı, değişim günlüğü);
/// WEBENTTRG_STOK güncellemeyi WEBENT_LOG_TABLE'a yazar. İlk gerçek yazım WEB test veritabanında, kullanıcı yedeğiyle denenir.
/// Çağıran, önce <see cref="WriteGuard.Ensure"/> + stok güncelleme izni doğrulamalıdır.
/// </summary>
public sealed partial class StockCardUpdater(WolvoxReadOnlyDb db)
{
    private static readonly FbTransactionOptions WriteTx = new()
    {
        TransactionBehavior = FbTransactionBehavior.Write | FbTransactionBehavior.ReadCommitted
                              | FbTransactionBehavior.RecVersion | FbTransactionBehavior.Wait,
        WaitTimeout = TimeSpan.FromSeconds(10),
    };

    /// <summary>Yazılmasına izin verilen STOK kolonları (SQL'e yalnızca bunlar girer).</summary>
    private static readonly HashSet<string> StockColumns = new(StringComparer.Ordinal)
    {
        "STOK_ADI", "BARKODU", "KDV_ORANI", "KDV_ORANI_ALIS", "KDV_ORANI_SATIS_TPT", "WEBDE_GORUNSUN",
    };

    [GeneratedRegex(@"\s+")]
    private static partial Regex Spaces();

    private static decimal? Exact(FbDataReader r, int i)
    {
        if (r.IsDBNull(i)) return null;
        var d = r.GetDouble(i);
        return Math.Abs(d) < 7e27 && !double.IsNaN(d) ? Math.Round((decimal)d, 4, MidpointRounding.AwayFromZero) : null;
    }

    private static string? NullIfEmpty(string? s) => string.IsNullOrWhiteSpace(s) ? null : s.Trim();

    private static string NormalizeName(string? s) => Spaces().Replace((s ?? "").Trim(), " ");

    public async Task<ExistingStock?> ReadAsync(long id, CancellationToken ct = default)
    {
        var card = await db.QueryAsync("""
            SELECT BLKODU, TRIM(STOKKODU), TRIM(STOK_ADI), TRIM(BARKODU), KDV_ORANI, KDV_ORANI_ALIS, KDV_ORANI_SATIS_TPT, WEBDE_GORUNSUN, AKTIF
            FROM STOK WHERE BLKODU = @id
            """, p => p.Add("@id", id), async r =>
        {
            if (!await r.ReadAsync(ct)) return null;
            return new ExistingStock(Convert.ToInt64(r.GetValue(0)), GetString(r, 1) ?? "", GetString(r, 2) ?? "", NullIfEmpty(GetString(r, 3)),
                Exact(r, 4) ?? 0m, Exact(r, 5), Exact(r, 6), (GetInt(r, 7) ?? 0) == 1, (GetInt(r, 8) ?? 1) == 1, null);
        }, ct);
        if (card is null) return null;
        var rows = await db.QueryAsync("""
            SELECT BLKODU, FIYATI, TRIM(HESAP), KPB_MI FROM STOK_FIYAT
            WHERE BLSTKODU = @id AND ALIS_SATIS = 2 AND FIYAT_NO = 1
            ORDER BY BLKODU
            """, p => p.Add("@id", id), async r =>
        {
            var list = new List<(long Id, decimal Price, string Account)>();
            while (await r.ReadAsync(ct))
            {
                var fx = (GetInt(r, 3) ?? 1) == 2;
                var hesap = GetString(r, 2);
                list.Add((Convert.ToInt64(r.GetValue(0)), Exact(r, 1) ?? 0m, fx ? (string.IsNullOrWhiteSpace(hesap) ? "$" : hesap!) : "TL"));
            }
            return list;
        }, ct);
        var sale = rows.Count == 0 ? null : new ExistingSalePrice(rows[0].Id, rows[0].Price, rows[0].Account, rows.Count);
        return card with { Sale = sale };
    }

    /// <summary>Barkodu <paramref name="exceptId"/> dışında kullanan stoklar (ana barkod ya da ek barkod).</summary>
    public Task<List<string>> BarcodeOwnersAsync(string barcode, long exceptId, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT TRIM(STOKKODU) FROM STOK WHERE BARKODU = @b1 AND BLKODU <> @i1
            UNION
            SELECT TRIM(S.STOKKODU) FROM STOK_BARKOD B JOIN STOK S ON S.BLKODU = B.BLSTKODU WHERE B.BARKODU = @b2 AND S.BLKODU <> @i2
            """, p => { p.Add("@b1", barcode); p.Add("@i1", exceptId); p.Add("@b2", barcode); p.Add("@i2", exceptId); }, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync(ct)) list.Add(GetString(r, 0) ?? "");
            return list;
        }, ct);

    /// <summary>Saf plan: mevcut kart + istenen değerler → değişen kolonlar. <paramref name="barcodeOwners"/>: istenen barkodu kullanan diğer stoklar.</summary>
    public static StockUpdatePlan Plan(ExistingStock before, NormalizedStockCard card, IReadOnlyList<string> barcodeOwners)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var changes = new List<StockColumnChange>();
        if (!before.Active) warnings.Add("Stok kartı WOLVOX'ta pasif (AKTIF=0).");

        if (!string.Equals(card.Name, NormalizeName(before.Name), StringComparison.Ordinal))
            changes.Add(new("STOK", "STOK_ADI", before.Name, card.Name));

        if (card.Barcode is null)
        {
            if (before.Barcode is not null) errors.Add("Barkod boş bırakılamaz; değiştirmek için yeni barkodu okutun.");
        }
        else if (!string.Equals(card.Barcode, before.Barcode, StringComparison.Ordinal))
        {
            foreach (var code in barcodeOwners) errors.Add($"Bu barkod başka stokta kayıtlı: {code}");
            changes.Add(new("STOK", "BARKODU", before.Barcode, card.Barcode));
        }

        if (card.VatRate != before.Vat)
        {
            changes.Add(new("STOK", "KDV_ORANI", before.Vat, card.VatRate));
            if (before.VatBuy == before.Vat) changes.Add(new("STOK", "KDV_ORANI_ALIS", before.VatBuy, card.VatRate));
            else warnings.Add("Alış KDV oranı satıştakinden farklıydı; yalnızca satış KDV oranı değişti.");
            if (before.VatSaleTpt == before.Vat) changes.Add(new("STOK", "KDV_ORANI_SATIS_TPT", before.VatSaleTpt, card.VatRate));
        }

        if (card.WebVisible != before.WebVisible)
            changes.Add(new("STOK", "WEBDE_GORUNSUN", before.WebVisible ? 1 : 0, card.WebVisible ? 1 : 0));

        if (card.PriceExclVat is { } price)
        {
            if (before.Sale is null) errors.Add("Stok kartında satış fiyatı satırı yok (WOLVOX'ta fiyat sekmesi açılmamış); fiyatı WOLVOX'tan girin.");
            else if (before.Sale.RowCount != 1) errors.Add($"Stok kartında {before.Sale.RowCount} satış fiyatı satırı var; fiyat buradan değiştirilemez.");
            else
            {
                var account = card.PriceCurrency == "USD" ? "$" : "TL";
                if (!string.Equals(account, before.Sale.Account, StringComparison.Ordinal))
                    errors.Add($"Fiyatın para birimi değiştirilemez (kartta {before.Sale.Account}).");
                else if (Math.Round(price, 4) != Math.Round(before.Sale.Price, 4))
                    changes.Add(new("STOK_FIYAT", "FIYATI", before.Sale.Price, price));
            }
        }
        return new StockUpdatePlan(before, changes, errors, warnings);
    }

    /// <summary>
    /// Planı tek transaction'da uygular: kartı kilitler, okunan değerlerin planın "önceki" değerleriyle aynı olduğunu doğrular (değilse
    /// <see cref="StockChangedException"/>), UPDATE eder ve her UPDATE'in tek satır etkilediğini denetler; sonra kartı geri okur.
    /// </summary>
    public async Task<StockUpdateOutcome> ApplyAsync(StockUpdatePlan plan, string user, DateTime now, CancellationToken ct = default)
    {
        if (plan.Errors.Count > 0) throw new InvalidOperationException("Plan hatalı; yazılamaz.");
        if (!plan.HasChanges) throw new InvalidOperationException("Değişiklik yok.");
        var stockSets = plan.Changes.Where(c => c.Table == "STOK").ToList();
        var priceChange = plan.Changes.SingleOrDefault(c => c.Table == "STOK_FIYAT");
        foreach (var c in stockSets)
            if (!StockColumns.Contains(c.Column)) throw new InvalidOperationException($"İzinsiz kolon: {c.Column}");
        var id = plan.Before.Id;

        await using var conn = new FbConnection(db.Options.ToConnectionString());
        await conn.OpenAsync(ct);
        await using var tx = await conn.BeginTransactionAsync(WriteTx, ct);
        try
        {
            // 1) kilitle + kart aynı mı (iyimser kilit)
            await using (var sel = new FbCommand("SELECT TRIM(STOK_ADI), TRIM(BARKODU), KDV_ORANI, WEBDE_GORUNSUN FROM STOK WHERE BLKODU = @id WITH LOCK", conn, tx))
            {
                sel.Parameters.Add("@id", id);
                await using var r = await sel.ExecuteReaderAsync(ct);
                if (!await r.ReadAsync(ct)) throw new InvalidOperationException($"STOK {id} yok.");
                var name = GetString(r, 0);
                var barcode = NullIfEmpty(GetString(r, 1));
                var vat = Exact(r, 2) ?? 0m;
                var web = (GetInt(r, 3) ?? 0) == 1;
                if (NormalizeName(name) != NormalizeName(plan.Before.Name) || barcode != plan.Before.Barcode || vat != plan.Before.Vat || web != plan.Before.WebVisible)
                    throw new StockChangedException("Stok kartı başka bir yerde değiştirilmiş; kartı yeniden açıp tekrar deneyin.");
            }

            // 2) STOK
            if (stockSets.Count > 0)
            {
                await using var up = new FbCommand { Connection = conn, Transaction = tx };
                var sets = new List<string>();
                foreach (var c in stockSets)
                {
                    var p = $"@p{sets.Count}";
                    sets.Add($"{c.Column} = {p}");
                    up.Parameters.Add(p, c.New is decimal d ? (double)d : c.New);
                }
                sets.Add("DEGISTIREN = @u"); up.Parameters.Add("@u", user.Length <= 20 ? user : user[..20]);
                sets.Add("DEGISTIRME_TARIHI = @t"); up.Parameters.Add("@t", now);
                up.Parameters.Add("@id", id);
                up.CommandText = $"UPDATE STOK SET {string.Join(", ", sets)} WHERE BLKODU = @id";
                var n = await up.ExecuteNonQueryAsync(ct);
                if (n != 1) throw new InvalidOperationException($"STOK güncellemesi {n} satır etkiledi (1 bekleniyordu).");
            }

            // 3) satış fiyatı
            if (priceChange is not null)
            {
                var rowId = plan.Before.Sale!.RowId;
                await using (var sel = new FbCommand("SELECT FIYATI FROM STOK_FIYAT WHERE BLKODU = @r AND BLSTKODU = @id AND ALIS_SATIS = 2 AND FIYAT_NO = 1 WITH LOCK", conn, tx))
                {
                    sel.Parameters.Add("@r", rowId); sel.Parameters.Add("@id", id);
                    await using var r = await sel.ExecuteReaderAsync(ct);
                    if (!await r.ReadAsync(ct)) throw new StockChangedException("Satış fiyatı satırı değişmiş; kartı yeniden açıp tekrar deneyin.");
                    if (Exact(r, 0) is { } cur && Math.Round(cur, 4) != Math.Round(plan.Before.Sale.Price, 4))
                        throw new StockChangedException("Satış fiyatı başka bir yerde değiştirilmiş; kartı yeniden açıp tekrar deneyin.");
                }
                await using var up = new FbCommand("UPDATE STOK_FIYAT SET FIYATI = @f WHERE BLKODU = @r AND BLSTKODU = @id", conn, tx);
                up.Parameters.Add("@f", (double)(decimal)priceChange.New);
                up.Parameters.Add("@r", rowId); up.Parameters.Add("@id", id);
                var n = await up.ExecuteNonQueryAsync(ct);
                if (n != 1) throw new InvalidOperationException($"STOK_FIYAT güncellemesi {n} satır etkiledi (1 bekleniyordu).");
            }

            await tx.CommitAsync(ct);
        }
        catch
        {
            await tx.RollbackAsync(CancellationToken.None);
            throw;
        }

        // 4) geri okuma: yazılan değerler kartta aynen duruyor mu
        var applied = plan.Changes.Select(c => c.Describe()).ToList();
        try
        {
            var after = await ReadAsync(id, CancellationToken.None);
            if (after is null) return new StockUpdateOutcome(applied, [], "Kart geri okunamadı.");
            var issues = new List<string>();
            foreach (var c in plan.Changes)
            {
                object? got = c.Column switch
                {
                    "STOK_ADI" => after.Name,
                    "BARKODU" => after.Barcode,
                    "KDV_ORANI" => after.Vat,
                    "KDV_ORANI_ALIS" => after.VatBuy,
                    "KDV_ORANI_SATIS_TPT" => after.VatSaleTpt,
                    "WEBDE_GORUNSUN" => after.WebVisible ? 1 : 0,
                    "FIYATI" => after.Sale?.Price,
                    _ => null,
                };
                var same = c.New is decimal d ? got is decimal g && Math.Round(g, 4) == Math.Round(d, 4)
                    : c.Column == "STOK_ADI" ? NormalizeName(got as string) == NormalizeName((string)c.New)
                    : Equals(got, c.New);
                if (!same) issues.Add($"{c.Table}.{c.Column}: plan {c.New}, WOLVOX {got ?? "∅"}");
            }
            return new StockUpdateOutcome(applied, issues, null);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            return new StockUpdateOutcome(applied, [], $"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
    }
}
