using System.Globalization;
using Wolvox.Invoice.Core.Cards;
using static Wolvox.Invoice.Adapters.Wolvox.WolvoxReadOnlyDb;

namespace Wolvox.Invoice.Adapters.Wolvox.Write;

/// <summary>Kart planı + kullanıcıya gösterilecek kontrol sonuçları (yazım yok).</summary>
public sealed record CardPlan(
    WritePlan Plan,
    InvoiceCounter Counter,
    string? NextCode,              // sayacın şu anki değerinden tahmin (yazım anında WOLVOX aynı sayaçtan başkasını alabilir)
    List<string> Errors,
    List<string> Warnings,
    int? EInvoiceUsage = null,     // cari: 1 e-Fatura, 2 e-Arşiv
    bool GibListed = false);

public sealed record CardWriteOutcome(long Id, string Code, int RowsInserted, IReadOnlyList<ColumnResult> Verification, string? VerificationError)
{
    public bool VerifiedClean => VerificationError is null
        && !Verification.Any(r => r.Verdict is ColumnVerdict.Mismatch or ColumnVerdict.MissingInPlan or ColumnVerdict.ExtraInPlan);
}

/// <summary>
/// WOLVOX'ta yeni cari / stok kartı: kontroller ve plan READ ONLY; yazma yalnızca <see cref="WriteAsync"/> ile
/// (çağıran önce <see cref="WriteGuard.Ensure"/> + kart yazma iznini doğrular). Kod WOLVOX'un kendi sayacından
/// (FATURAFISSAYAC 1 = CR "PBE" + 4 hane, 12 = ST "ST" + 5 hane; SAYAC_CR_1_GEN / SAYAC_ST_12_GEN, docs/wolvox-diff-test-cards.md).
/// </summary>
public sealed class CardWriteService(WolvoxReadOnlyDb db)
{
    public const long DefaultCustomerCounter = 1, DefaultStockCounter = 12;
    private static readonly CultureInfo Tr = CultureInfo.GetCultureInfo("tr-TR");

    public async Task<CardSettings> ReadSettingsAsync(CancellationToken ct = default) =>
        await db.QueryAsync("""
            SELECT FIRST 1 DEPO_ADI, STOK_BIRIMI, STOK_SIP_EKLE, STOK_SIP_MIN_MIKTAR, STOK_SIP_EKLN_MIKTAR,
                   STOK_BARKOD_TIPI, STOK_SERILOT_MLYESLS, CARI_KREDI_LIMIT_UYARI, CARI_KAREKOD_TRSALAN, STOK_BAKIYE_UYARI
            FROM AYAR
            """, null, async r =>
        {
            if (!await r.ReadAsync(ct)) throw new InvalidOperationException("AYAR satırı yok.");
            var unit = GetString(r, 1)?.Trim();
            return new CardSettings(
                GetString(r, 0)?.Trim(),
                string.IsNullOrEmpty(unit) ? "ADET" : unit.ToUpper(Tr),
                GetInt(r, 2) ?? 0, GetDecimalFromDouble(r, 3) ?? 0, GetDecimalFromDouble(r, 4) ?? 0,
                GetInt(r, 5) ?? 0, GetInt(r, 6) ?? 0, GetInt(r, 7) ?? 0, (GetInt(r, 8) ?? 0).ToString(CultureInfo.InvariantCulture),
                GetInt(r, 9) ?? 0);
        }, ct);

    /// <summary>Kart sayacı; türü (SAYACTIPI) beklenen değilse durur (yanlış sayaçla kod üretilmesin).</summary>
    public async Task<InvoiceCounter> ReadCounterAsync(long id, string expectedType, CancellationToken ct = default)
    {
        var counter = await new WolvoxWriteContextReader(db).ReadCounterAsync(id, ct);
        if (!string.Equals(counter.Type.Trim(), expectedType, StringComparison.Ordinal))
            throw new InvalidOperationException($"FATURAFISSAYAC {id} türü {counter.Type}; {expectedType} sayacı bekleniyordu (.env kart sayacı ayarını kontrol edin).");
        return counter;
    }

    /// <summary>Sayacın şu anki değerinden sıradaki kod (GEN_ID(g, 0) değeri artırmaz).</summary>
    public async Task<string?> NextCodeAsync(InvoiceCounter counter, CancellationToken ct = default)
    {
        if (!System.Text.RegularExpressions.Regex.IsMatch(counter.GeneratorName, "^[A-Z0-9_]+$")) return null;
        try
        {
            var current = await db.QueryAsync($"SELECT GEN_ID({counter.GeneratorName}, 0) FROM RDB$DATABASE", null,
                async r => await r.ReadAsync(ct) ? Convert.ToInt64(r.GetValue(0)) : (long?)null, ct);
            return current is { } v ? counter.Format(v + 1) : null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException) { return null; }
    }

    /// <summary>
    /// Aynı VKN / TCKN ile silinmemiş cari kartları (pasifler dahil). Numara iki alanda da aranır (şahıs carilerinde TCKN bazen
    /// VERGI_NO'da durur) ve kayıttaki boşluklar yok sayılır; yoksa aynı müşteriye ikinci kart açılabiliyordu.
    /// </summary>
    public Task<List<(string Code, string Name, bool Active)>> FindCustomersAsync(string? taxNumber, string? tcNumber, CancellationToken ct = default)
    {
        var number = taxNumber ?? tcNumber ?? throw new ArgumentException("VKN ya da TCKN gerekli.");
        return db.QueryAsync("""
            SELECT CARIKODU, COALESCE(NULLIF(TRIM(TICARI_UNVANI), ''), TRIM(COALESCE(ADI, '') || ' ' || COALESCE(SOYADI, ''))), AKTIF
            FROM CARI WHERE (REPLACE(VERGI_NO, ' ', '') = @v1 OR REPLACE(TC_KIMLIK_NO, ' ', '') = @v2) AND COALESCE(SILINDI, 0) = 0
            ORDER BY BLKODU
            """, p => { p.Add("@v1", number); p.Add("@v2", number); }, async r =>
        {
            var list = new List<(string, string, bool)>();
            while (await r.ReadAsync(ct)) list.Add((GetString(r, 0)?.Trim() ?? "", GetString(r, 1)?.Trim() ?? "", (GetInt(r, 2) ?? 1) != 0));
            return list;
        }, ct);
    }

    /// <summary>Barkodu kullanan stoklar (ana barkod STOK.BARKODU ya da ek barkod STOK_BARKOD).</summary>
    public Task<List<string>> FindStocksByBarcodeAsync(string barcode, CancellationToken ct = default) =>
        db.QueryAsync("""
            SELECT STOKKODU FROM STOK WHERE BARKODU = @b1
            UNION
            SELECT S.STOKKODU FROM STOK_BARKOD B JOIN STOK S ON S.BLKODU = B.BLSTKODU WHERE B.BARKODU = @b2
            """, p => { p.Add("@b1", barcode); p.Add("@b2", barcode); }, async r =>
        {
            var list = new List<string>();
            while (await r.ReadAsync(ct)) list.Add(GetString(r, 0)?.Trim() ?? "");
            return list;
        }, ct);

    /// <summary>
    /// Cari kartı planı. e-belge türü: VKN/TCKN GİB e-Fatura listesinde (EFATURA_FIRMA) ise e-Fatura; değilse e-Arşiv
    /// (yerel liste eksik olabilir: kullanıcı e-Fatura seçebilir, uyarılır). Listede olan cari e-Arşiv açılamaz (EInvoiceTypeCheck ile aynı kural).
    /// </summary>
    public async Task<CardPlan> PlanCustomerAsync(NormalizedCustomerCard card, long counterId, DateTime now, string user, CancellationToken ct = default,
        bool? gibLive = null)
    {
        var errors = new List<string>();
        var warnings = new List<string>();
        var counter = await ReadCounterAsync(counterId, "CR", ct);
        var settings = await ReadSettingsAsync(ct);
        var reader = new WolvoxWriteContextReader(db);
        // Yerel liste (EFATURA_FIRMA) WOLVOX'un son güncellemesinde kalır (007'de eski); EDM'nin canlı GİB sorgusu (gibLive) varsa o da sayılır
        var localListed = await reader.IsInEInvoiceRegistryAsync(new[] { card.TaxNumber, card.TcNumber }, ct);
        var listed = localListed || gibLive == true;
        if (!localListed && gibLive == true)
            warnings.Add("GİB'de e-Fatura mükellefi (EDM canlı sorgu); WOLVOX'taki yerel liste eski olduğundan listede yok.");
        var usage = card.EInvoiceUsage ?? (listed ? 1 : 2);
        if (listed && usage == 2)
            errors.Add("Bu vergi numarası GİB e-Fatura listesinde: cari e-Fatura olarak açılmalı.");
        else if (!listed && usage == 1)
            warnings.Add(gibLive == false
                ? "Vergi numarası GİB'de e-Fatura mükellefi görünmüyor (EDM canlı sorgu); e-Fatura seçtiniz. Emin değilseniz e-Arşiv seçin."
                : "Vergi numarası WOLVOX'taki GİB e-Fatura listesinde yok; e-Fatura seçtiniz (liste eksik olabilir). Emin değilseniz e-Arşiv seçin.");
        foreach (var (code, name, active) in await FindCustomersAsync(card.TaxNumber, card.TcNumber, ct))
            errors.Add($"Bu vergi numarasıyla cari zaten var: {code} {name}"
                + (active ? "" : " (pasif; yeni kart yerine Cari listesinden aktife alın)"));

        var plan = CardPlanBuilder.Customer(new CardPlanBuilder.CustomerInput(card, usage, settings, counter, now, user));
        return new CardPlan(plan, counter, await NextCodeAsync(counter, ct), errors, warnings, usage, listed);
    }

    /// <summary>Stok kartı planı. Barkod başka stokta varsa durur; aynı ad kontrolünü çağıran yapar (önbellekli ad araması).</summary>
    public async Task<CardPlan> PlanStockAsync(NormalizedStockCard card, long counterId, DateTime now, string user, CancellationToken ct = default, string? imagePath = null)
    {
        var errors = new List<string>();
        var counter = await ReadCounterAsync(counterId, "ST", ct);
        var settings = await ReadSettingsAsync(ct);
        if (card.Barcode is { } b)
            foreach (var code in await FindStocksByBarcodeAsync(b, ct))
                errors.Add($"Bu barkod başka stokta kayıtlı: {code}");
        var plan = CardPlanBuilder.Stock(new CardPlanBuilder.StockInput(card, settings, counter, now, user, imagePath));
        return new CardPlan(plan, counter, await NextCodeAsync(counter, ct), errors, new List<string>());
    }

    /// <summary>
    /// Planı uygular (tek transaction) ve yazılan kartı geri okuyup planla karşılaştırır.
    /// Çağıran, önce <see cref="WriteGuard.Ensure"/> ile yazma iznini doğrulamalıdır.
    /// </summary>
    public async Task<CardWriteOutcome> WriteAsync(CardPlan built, DefaultValueProfile? profile, CancellationToken ct = default)
    {
        profile?.Apply(built.Plan);
        var main = built.Plan.Rows[0];   // CARI#1 ya da STOK#1
        var (ids, inserted) = await new WolvoxPlanExecutor(db.Options).ExecuteRowsAsync(built.Plan, ct);
        var id = ids[main.Alias];
        var code = (string)WolvoxPlanExecutor.Resolve(main.Columns[main.Table == "CARI" ? "CARIKODU" : "STOKKODU"], ids)!;
        try
        {
            var reader = new GoldenCardReader(db);
            var written = main.Table == "CARI" ? await reader.ReadCustomerAsync(id, CancellationToken.None) : await reader.ReadStockAsync(id, CancellationToken.None);
            return new CardWriteOutcome(id, code, inserted, PlanComparer.Compare(built.Plan, written, built.Counter), null);
        }
        catch (Exception ex)
        {
            // Kart yazıldı; yalnızca doğrulama okunamadı
            return new CardWriteOutcome(id, code, inserted, Array.Empty<ColumnResult>(), $"{ex.GetType().Name}: {ex.Message.Split('\n')[0]}");
        }
    }
}
