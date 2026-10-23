using Wolvox.Invoice.Adapters.Wolvox.Write;

namespace Wolvox.Invoice.Adapters.Wolvox.Collection;

public enum CollectionKind
{
    /// <summary>Cari tahsilat: müşteriden kasaya para girişi (CARIHR alacak + KASAHR giriş).</summary>
    Collection,

    /// <summary>Cari tediye: tedarikçiye kasadan ödeme (CARIHR borç + KASAHR çıkış).</summary>
    Payment,
}

/// <summary>
/// <see cref="At"/> = cari hareket zamanı (milisaniyeli, WOLVOX CARIHR.TARIHI), <see cref="RecordedAt"/> = kayıt anı.
/// <see cref="Rate"/> doluysa döviz hareketidir: <see cref="AmountFx"/> döviz tutarı, <see cref="AmountTl"/> TL karşılığı.
/// </summary>
public sealed record CollectionInput(
    CollectionKind Kind, long CustomerId, string Kasa, DateTime At, DateTime RecordedAt, string User, string? Description,
    decimal AmountTl, ExchangeRate? Rate, decimal? AmountFx, InvoiceCounter Counter,
    string? TlSymbol = null);   // dövizli takipli cariye TL hareket: yalnızca DOVIZ_BIRIMI yazılır (DOVIZ_KULLAN 0, döviz tutarı/kur yok; 007'de 106 kayıt)

/// <summary>
/// Bağımsız cari tahsilat / tediye (kasa) için WOLVOX kayıt planı (saf fonksiyon, DB'ye erişmez).
/// Kaynak: 001'deki gerçek WOLVOX kayıtları (CH07190 TL tahsilat, CH05900/CH07295 tediye, CH07299 dövizli tahsilat), salt okunur incelendi
/// (docs/collection-payment-module.md). İki satır: CARIHR (ISLEM_TURU 3) + ona bağlı KASAHR (BLCHKODU), aynı CH evrak numarası.
/// Faturaya bağlı kapalı-fatura tahsilatının (InvoicePlanBuilder, ENTEGRASYON 'FTK_…') bağımsız hâli: ENTEGRASYON boş.
/// </summary>
public static class CollectionPlanBuilder
{
    public const string CustomerAlias = "CARIHR#1", CashAlias = "KASAHR#1", CounterAlias = "SAYAC#1";
    public const string CustomerGenerator = "CARIHR_GEN", CashGenerator = "KASAHR_GEN";

    public static WritePlan Build(CollectionInput input)
    {
        if (input.AmountTl <= 0) throw new InvalidOperationException("Tutar sıfırdan büyük olmalı.");
        if ((input.Rate is null) != (input.AmountFx is null)) throw new InvalidOperationException("Döviz tutarı ile kur birlikte verilmeli.");
        var isCollection = input.Kind == CollectionKind.Collection;
        var atMs = input.At;
        var atSec = new DateTime(atMs.Year, atMs.Month, atMs.Day, atMs.Hour, atMs.Minute, atMs.Second);
        var recMs = input.RecordedAt;
        var recSec = new DateTime(recMs.Year, recMs.Month, recMs.Day, recMs.Hour, recMs.Minute, recMs.Second);
        var description = string.IsNullOrWhiteSpace(input.Description) ? null : input.Description.Trim();

        var plan = new WritePlan();
        var cariId = plan.Generator(CustomerGenerator, CustomerAlias);
        var kasaId = plan.Generator(CashGenerator, CashAlias);
        var counter = plan.Generator(input.Counter.GeneratorName, CounterAlias);
        var evrak = new DerivedValue($"'{input.Counter.Prefix}' || LPAD(SAYAC, {input.Counter.Digits})", counter.Alias, v => input.Counter.Format(v));

        var ch = plan.Add("CARIHR", CustomerAlias)
            .Set("BLKODU", cariId)
            .Set("BLCRKODU", input.CustomerId)
            .Set("EVRAK_NO", evrak)
            .Set("TARIHI", atMs)
            .Set("VADESI", atMs.Date)
            .Set("KPBDVZ", 1)
            .Set("ACIKLAMA", description)
            .Set("KASA_ADI", input.Kasa)
            .Set("KAYDEDEN", input.User)
            .Set("ISLEM_TURU", 3)                 // kasa tahsilatı/tediyesi
            .Set("KAYIT_TARIHI", recMs)
            .Set(isCollection ? "KPB_ATUT" : "KPB_BTUT", input.AmountTl);

        var kh = plan.Add("KASAHR", CashAlias)
            .Set("BLKODU", kasaId)
            .Set("BLCHKODU", new DerivedValue(CustomerAlias, CustomerAlias, v => v))
            .Set("BLCRKODU", input.CustomerId)
            .Set("KASA_ADI", input.Kasa)
            .Set("EVRAK_NO", evrak)
            .Set("TARIHI", atSec)
            .Set("KPBDVZ", 1)
            .Set("ACIKLAMA", description)
            .Set("KAYDEDEN", input.User)
            .Set("KAYIT_TARIHI", recSec)
            .Set(isCollection ? "KPB_GLTUT" : "KPB_GDTUT", input.AmountTl);   // kasa girişi / çıkışı

        if (input.Rate is { } rate)
        {
            ch.Set("DOVIZ_KULLAN", 1).Set("DOVIZ_BIRIMI", rate.Symbol).Set("DOVIZ_ALIS", rate.Buy).Set("DOVIZ_SATIS", rate.Sell)
              .Set(isCollection ? "DVZ_ATUT" : "DVZ_BTUT", input.AmountFx);
            kh.Set("DOVIZ_KULLAN", 1).Set("DOVIZ_BIRIMI", rate.Symbol).Set("DOVIZ_ALIS", rate.Buy).Set("DOVIZ_SATIS", rate.Sell)
              .Set(isCollection ? "DVZ_GLTUT" : "DVZ_GDTUT", input.AmountFx);
        }
        else if (!string.IsNullOrWhiteSpace(input.TlSymbol))
        {
            ch.Set("DOVIZ_BIRIMI", input.TlSymbol);
            kh.Set("DOVIZ_BIRIMI", input.TlSymbol);
        }
        return plan;
    }
}
