using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.Bank;

public enum BankPostMode
{
    /// <summary>Banka hesabı hareketi + cari hareketi: CARIHR (ISLEM_TURU 4) + BANKAHR (BAG_NO = 'CH' + CARIHR.BLKODU).</summary>
    Bank,

    /// <summary>Yalnızca cari hareketi: CARIHR (ISLEM_TURU 2, kasa/banka yok); açıklamada banka ve tarih bulunur.</summary>
    Cari,
}

/// <param name="Incoming">true = hesaba giriş (cari TAHSİLAT: CARIHR alacak, BANKAHR TUTAR_BORC); false = çıkış (cari TEDİYE: CARIHR borç, BANKAHR TUTAR_ALACAK).</param>
/// <param name="AccountId">BANKA_HESAP.BLKODU (yalnızca <see cref="BankPostMode.Bank"/>).</param>
/// <param name="BankLabel">CARIHR.BANKA_ADI metni (yalnızca Bank): "BANKA ADI - HESAP TANIMI - TL".</param>
/// <param name="TlSymbol">Dövizli takipli cariye TL hareket: yalnızca DOVIZ_BIRIMI yazılır (tahsilat/tediyedeki gibi).</param>
public sealed record BankInput(
    BankPostMode Mode, bool Incoming, long CustomerId, DateTime At, DateTime RecordedAt, string User, string? Description, decimal AmountTl,
    InvoiceCounter Counter, long? AccountId, string? BankLabel, string? TlSymbol = null);

/// <summary>
/// Banka hareketi → WOLVOX kayıt planı (saf fonksiyon). Kaynak (salt okunur incelendi, 007): CARIHR 52133 (CH08419, banka tahsilatı) / 52134 (CH08420, tediye)
/// + BANKAHR 16/17 (BAG_NO = 'CH52133'/'CH52134'); yalnız cari: CARIHR 52091, 51756 (ISLEM_TURU 2). Plan, <c>bank-plan</c> ile referansa karşı doğrulanır.
/// </summary>
public static class BankPlanBuilder
{
    public const string CustomerAlias = "CARIHR#1", BankAlias = "BANKAHR#1", CounterAlias = "SAYAC#1";
    public const string CustomerGenerator = "CARIHR_GEN", BankGenerator = "BANKAHR_GEN";

    public static WritePlan Build(BankInput input)
    {
        if (input.AmountTl <= 0) throw new InvalidOperationException("Tutar sıfırdan büyük olmalı.");
        var isBank = input.Mode == BankPostMode.Bank;
        if (isBank && (input.AccountId is null || string.IsNullOrWhiteSpace(input.BankLabel)))
            throw new InvalidOperationException("Banka hareketi için banka hesabı ve etiketi gerekli.");
        var at = input.At;
        var atSec = new DateTime(at.Year, at.Month, at.Day, at.Hour, at.Minute, at.Second);
        var rec = input.RecordedAt;
        var recSec = new DateTime(rec.Year, rec.Month, rec.Day, rec.Hour, rec.Minute, rec.Second);
        var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();

        var plan = new WritePlan();
        var cariId = plan.Generator(CustomerGenerator, CustomerAlias);
        var counter = plan.Generator(input.Counter.GeneratorName, CounterAlias);
        var evrak = new DerivedValue($"'{input.Counter.Prefix}' || LPAD(SAYAC, {input.Counter.Digits})", counter.Alias, v => input.Counter.Format(v));

        var ch = plan.Add("CARIHR", CustomerAlias)
            .Set("BLKODU", cariId)
            .Set("BLCRKODU", input.CustomerId)
            .Set("EVRAK_NO", evrak)
            .Set("TARIHI", at)
            .Set("VADESI", at.Date)
            .Set("KPBDVZ", 1)
            .Set("ACIKLAMA", description)
            .Set("KAYDEDEN", input.User)
            .Set("ISLEM_TURU", isBank ? 4 : 2)
            .Set("KAYIT_TARIHI", rec)
            .Set(input.Incoming ? "KPB_ATUT" : "KPB_BTUT", input.AmountTl);
        if (!string.IsNullOrWhiteSpace(input.TlSymbol)) ch.Set("DOVIZ_BIRIMI", input.TlSymbol);

        if (isBank)
        {
            ch.Set("BANKA_ADI", input.BankLabel).Set("BLBNHSKODU", input.AccountId);
            var bankId = plan.Generator(BankGenerator, BankAlias);
            plan.Add("BANKAHR", BankAlias)
                .Set("BLKODU", bankId)
                .Set("EVRAK_NO", evrak)
                .Set("TARIHI", atSec)
                .Set("VADESI", at.Date)
                .Set("ISLEM_TURU", 4)
                .Set("ACIKLAMA", description)
                .Set("BAG_NO", new DerivedValue($"'CH' || {CustomerAlias}", CustomerAlias, v => $"CH{v}"))
                .Set("ISLEM_TUTARI", input.AmountTl)
                .Set("KAYDEDEN", input.User)
                .Set(input.Incoming ? "TUTAR_BORC" : "TUTAR_ALACAK", input.AmountTl)   // hesaba giriş = banka borç, çıkış = banka alacak
                .Set("BLHSKODU", input.AccountId)
                .Set("BLCRKODU", input.CustomerId)
                .Set("KAYIT_TARIHI", recSec);
        }
        return plan;
    }
}
