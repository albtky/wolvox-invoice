using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

/// <summary>Yazılacak sayım satırı. <see cref="System"/> = sayım anındaki sistem bakiyesi (WOLVOX MIKTARI_ENV), <see cref="UnitCost"/> = Tip 7 TL maliyeti (yoksa null).</summary>
public sealed record StockCountWriteLine(long StockId, string Code, string? Unit, decimal Counted, decimal System, decimal? UnitCost, string? MainStockCode = null)
{
    public decimal Diff => Counted - System;
}

/// <summary>
/// <see cref="At"/> = fiş/hareket tarihi (WOLVOX dakika hassasiyetinde yazar), <see cref="RecordedAt"/> = kayıt anı.
/// Maliyet tipi 7 + TL (kullanıcı kararı 2026-10-23, docs/stock-count-module.md §7).
/// </summary>
public sealed record StockCountWriteInput(
    string Depo, DateTime At, DateTime RecordedAt, string User, InvoiceCounter ShCounter, IReadOnlyList<StockCountWriteLine> Lines,
    int CostType = StockCountPlanBuilder.CostTypeWeightedAverage, string Account = StockCountPlanBuilder.AccountTl, string? HeaderNote = null);

/// <summary>
/// WOLVOX "Stok Sayımı ve Düzenleme" fişinin yazdığı satırların planı (saf fonksiyon, DB'ye erişmez).
/// Kaynak: 001'deki gerçek WOLVOX sayım fişleri (33: TL tip 7, 58 satır; 35: $ tip 1; 36: $ tip 6), salt okunur incelendi
/// (docs/stock-count-module.md §8, §10). Üç tablo: STOK_SAYIM_SONUC (başlık), STOK_SAYIM_SONUC_DT (satır), STOKHR (hareket).
/// Yalnızca fark ≠ 0 olan satırlar yazılır. Fiyat/tutar yalnızca birim maliyeti olan satırlarda; STOKHR'de tutar/fiyat alanları 0 kalır
/// (maliyet yalnızca fişte). STOKHR.*_M alanlarını tetikleyici doldurur (plan yazmaz). Her hareket SH sayacından bir evrak numarası alır.
/// </summary>
public static class StockCountPlanBuilder
{
    public const int CostTypeWeightedAverage = 7;
    public const string AccountTl = "TL";
    public const string HeaderAlias = "SAYIM#1";
    public const string Description = "Sayım Düzenleme";
    public const string MovementDescription = "Stok Sayımı ve Düzenleme";
    public const string HeaderGenerator = "STOK_SAYIM_SONUC_GEN", LineGenerator = "STOK_SAYIM_SONUC_DT_GEN", MovementGenerator = "STOKHR_GEN";

    public static string LineAlias(int n) => $"STOK_SAYIM_SONUC_DT#{n}";
    public static string MovementAlias(int n) => $"STOKHR#{n}";
    public static string CounterAlias(int n) => $"SAYAC#{n}";

    /// <summary>
    /// Fark ≠ 0 satırın birim maliyetle tutarı (4 hane; WOLVOX 179,7364). WOLVOX çarpımı ve yuvarlamayı kayan noktayla (double) yapıyor:
    /// tam yarım değerlerde (ör. −10006,59915) ikili gösterim sonucu belirler; decimal aritmetik 001 fiş 32'de 23 satırda 1e-4 farklı çıktı.
    /// Bu yüzden toplamlar burada (yalnızca tutar için) double ile hesaplanır; birim fiyat ve miktar decimal kalır.
    /// </summary>
    public static decimal? LineTotal(StockCountWriteLine l) =>
        l.UnitCost is { } c ? (decimal)Math.Round((double)l.Diff * (double)c, 4, MidpointRounding.AwayFromZero) : null;

    public static WritePlan Build(StockCountWriteInput input)
    {
        if (input.Account != AccountTl) throw new NotSupportedException("Yalnızca TL hesaplı sayım desteklenir ($ fişlerde döviz alanları doğrulanmadı).");
        var lines = input.Lines.Where(l => l.Diff != 0).ToList();
        if (lines.Count == 0) throw new InvalidOperationException("Fark olan satır yok; yazılacak bir şey yok.");
        var plan = new WritePlan();
        var header = plan.Generator(HeaderGenerator, HeaderAlias);
        var totals = lines.Select(LineTotal).ToList();
        decimal? total = totals.Any(t => t is not null) ? totals.Sum(t => t ?? 0m) : null;

        var recordedSeconds = new DateTime(input.RecordedAt.Year, input.RecordedAt.Month, input.RecordedAt.Day, input.RecordedAt.Hour, input.RecordedAt.Minute, input.RecordedAt.Second);
        plan.Add("STOK_SAYIM_SONUC", HeaderAlias)
            .Set("BLKODU", header)
            .Set("DEPO_ADI", input.Depo)
            .Set("ISLEM_TARIHI", input.At)
            .Set("ACIKLAMA", string.IsNullOrWhiteSpace(input.HeaderNote) ? Description : $"{Description} ({input.HeaderNote.Trim()})")
            .Set("TOPLAM_TUTAR", total)
            .Set("KAYDEDEN", input.User)
            .Set("KAYIT_TARIHI", recordedSeconds)
            .Set("MALIYET_TIPI", input.CostType)
            .Set("HESAP", input.Account);

        for (var i = 0; i < lines.Count; i++)
        {
            var l = lines[i];
            var n = i + 1;
            var lineId = plan.Generator(LineGenerator, LineAlias(n));
            plan.Add("STOK_SAYIM_SONUC_DT", LineAlias(n))
                .Set("BLKODU", lineId)
                .Set("BLMASKODU", header)
                .Set("BLSTKODU", l.StockId)
                .Set("MIKTARI_ENV", l.System == 0 ? (decimal?)null : l.System)
                .Set("MIKTARI_SAYIM", l.Counted == 0 ? (decimal?)null : l.Counted)
                .Set("MIKTARI_FARK", l.Diff)
                .Set("BIRIM_FIYATI", l.UnitCost)
                .Set("TOPLAM_TUTAR", LineTotal(l));

            var qty = Math.Abs(l.Diff);
            var movementId = plan.Generator(MovementGenerator, MovementAlias(n));
            var counter = plan.Generator(input.ShCounter.GeneratorName, CounterAlias(n));
            var hr = plan.Add("STOKHR", MovementAlias(n))
                .Set("BLKODU", movementId)
                .Set("BLSTKODU", l.StockId)
                .Set("TUTAR_TURU", l.Diff > 0 ? 1 : 0)          // 1 giriş, 0 çıkış
                .Set("TARIHI", input.At)
                .Set("EVRAK_NO", new DerivedValue($"'{input.ShCounter.Prefix}' || LPAD(SAYAC, {input.ShCounter.Digits})", counter.Alias, v => input.ShCounter.Format(v)))
                .Set("ACIKLAMA", MovementDescription)
                .Set("MIKTARI", qty)
                .Set("OZEL_KODU", Description)
                .Set("KPBDVZ", input.Account == AccountTl ? 1 : (int?)null)
                .Set("DEPO_ADI", input.Depo)
                .Set("MIKTAR_2", qty)
                .Set("KAYDEDEN", input.User)
                .Set("BIRIM_2", l.Unit)
                .Set("ANA_STOKKODU", string.IsNullOrWhiteSpace(l.MainStockCode) ? null : l.MainStockCode)   // STOK.ANA_STOKKODU (ana stoklu ürün; 001 fiş 32'de 153 satır)
                .Set("KAYIT_TARIHI", input.RecordedAt)
                .Set("BLSAYIMKODU", header);
            if (l.Diff > 0) hr.Set("KPB_GMIK", qty); else hr.Set("KPB_CMIK", qty);
        }
        return plan;
    }
}
