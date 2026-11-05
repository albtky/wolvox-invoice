using Wolvox.Invoice.Core.Idempotency;

namespace Wolvox.Invoice.Api.Web;

/// <summary>Bir malzemenin stok durumu (iş emri bazında): kalan ihtiyaç, kullanılabilir ve eksik miktar.</summary>
public sealed record ProdMaterialStatus(
    string StockCode, string Name, string? Unit, decimal Required, decimal Consumed, decimal Remaining, decimal WolvoxBalance, decimal LedgerNet,
    decimal ReservedByOthers, decimal Available, decimal Missing, decimal OnOrder, decimal Received);

public sealed record ProdStageInfo(string Stage, string Label, string? NextAction, IReadOnlyList<string> Blockers);

public sealed record ProdCloseInfo(bool Allowed, bool NeedsPartialAck, IReadOnlyList<string> Blockers, string PaymentStatus, decimal? Payable, decimal Collected);

/// <summary>
/// İş emri aşaması, sonraki işlem ve geçişi engelleyen nedenler ile kapanış kuralı: saf fonksiyonlar (veritabanına dokunmaz; test edilir).
/// Aşamalar: PLANNING → MATERIAL_SHORTAGE → READY → IN_PRODUCTION → QUALITY → SHIP_APPROVAL → SHIPPING → INVOICING → COLLECTION → CLOSABLE → CLOSED (+ CANCELLED).
/// </summary>
public static class ProductionStage
{
    private const decimal Tolerance = 0.005m;

    public static string Fmt(decimal v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);

    /// <summary>Onay bekleyen miktar: final kontrolde uygun bulunan (en çok iş emri / sipariş miktarı kadar) eksi daha önce onaylanan.</summary>
    public static decimal ToApprove(ProdWorkOrder wo, ProdTotals t) => Math.Max(Math.Min(t.FinalOk, wo.Quantity) - t.Approved, 0m);

    /// <summary>Ödeme durumu: UNPAID / PARTIAL / PAID; fatura yoksa ya da döviz karşılaştırılamıyorsa UNKNOWN.</summary>
    public static string PaymentStatus(bool invoiced, decimal? payable, decimal collected)
    {
        if (!invoiced || payable is null) return "UNKNOWN";
        if (collected + Tolerance >= payable) return "PAID";
        return collected > Tolerance ? "PARTIAL" : "UNPAID";
    }

    /// <summary>
    /// Kapanış kuralı (projede karşılığı yoktu; AÇIK KARAR): üretimi tamamlanmış, en az bir sevkiyatı olan ve FATURALANMIŞ iş emri kapatılabilir. Tahsilat tam değilse
    /// (kısmi / yok / karşılaştırılamayan döviz) kapanış YETKİLİ kullanıcının açık onayını ve gerekçesini ister (<see cref="ProdCloseInfo.NeedsPartialAck"/>).
    /// </summary>
    public static ProdCloseInfo Close(ProdWorkOrder wo, ProdTotals t, bool invoiced, decimal? payable, decimal collected)
    {
        var blockers = new List<string>();
        if (wo.Status == ProdWoStatus.Closed) blockers.Add("İş emri zaten kapalı.");
        else if (wo.Status == ProdWoStatus.Cancelled) blockers.Add("İş emri iptal edilmiş.");
        else if (wo.Status != ProdWoStatus.Produced) blockers.Add("Üretim tamamlanmadan iş kapatılamaz.");
        if (t.Shipped <= 0) blockers.Add("Sevkiyat kaydı yok.");
        if (!invoiced) blockers.Add("Sipariş faturalanmamış.");
        var pay = PaymentStatus(invoiced, payable, collected);
        return new ProdCloseInfo(blockers.Count == 0, invoiced && pay != "PAID", blockers, pay, payable, collected);
    }

    public static ProdStageInfo Describe(ProdWorkOrder wo, IReadOnlyList<ProdMaterialStatus> materials, ProdTotals t, bool invoiced, ProdCloseInfo close, int intermediateFails)
    {
        var blockers = new List<string>();
        switch (wo.Status)
        {
            case ProdWoStatus.Cancelled: return new("CANCELLED", "İptal", null, blockers);
            case ProdWoStatus.Closed: return new("CLOSED", "Kapalı", null, blockers);
            case ProdWoStatus.Open:
                if (materials.Count == 0)
                {
                    blockers.Add("Malzeme listesi girilmemiş.");
                    return new("PLANNING", "Planlama", "Planı ve malzeme listesini girin.", blockers);
                }
                var short_ = materials.Where(m => m.Missing > 0).ToList();
                if (short_.Count > 0)
                {
                    foreach (var m in short_) blockers.Add($"{m.Name} ({m.StockCode}): eksik {Fmt(m.Missing)} {m.Unit} (gereken {Fmt(m.Remaining)}, kullanılabilir {Fmt(m.Available)}).");
                    return new("MATERIAL_SHORTAGE", "Malzeme eksik", "Eksik kalemler için satın alma kaydı açın ve malzeme kabulünü girin; kabul sonrası eksikler yeniden hesaplanır.", blockers);
                }
                return new("READY", "Üretime hazır", "Üretimi başlatın.", blockers);
            case ProdWoStatus.InProduction:
                if (t.Produced <= 0) blockers.Add("Üretilen miktar girilmemiş.");
                if (intermediateFails > 0) blockers.Add($"{intermediateFails} ara kalite kontrolünde uygunsuzluk kaydı var (bilgi; üretimi engellemez).");
                return new("IN_PRODUCTION", "Üretimde", t.Produced > 0 ? "Tüketim / üretilen miktarı girin; bitince üretimi tamamlayın." : "Hammadde tüketimini ve üretilen miktarı girin.", blockers);
        }
        // PRODUCED
        if (t.FinalChecks == 0 || t.FinalOk + t.FinalNok < t.Produced)
        {
            if (t.FinalChecks > 0) blockers.Add($"Final kalite kontrolü tamamlanmadı: kontrol edilen {Fmt(t.FinalOk + t.FinalNok)} / üretilen {Fmt(t.Produced)}.");
            else blockers.Add("Final kalite kontrolü yapılmamış: sevkiyat onaylanamaz.");
            if (t.FinalNok > 0) blockers.Add($"{Fmt(t.FinalNok)} adet uygunsuz: sevkiyata kapalı.");
            return new("QUALITY", "Final kalite kontrolü", "Final kalite kontrolünü girin.", blockers);
        }
        if (t.FinalNok > 0) blockers.Add($"{Fmt(t.FinalNok)} adet uygunsuz bulundu: bu miktar sevkiyata kapalıdır (yeniden işleme / hurda / iade otomatik başlatılmaz).");
        if (t.FinalOk <= 0) { blockers.Add("Sevk edilebilir (uygun) miktar yok."); return new("QUALITY", "Final kalite: uygun ürün yok", null, blockers); }
        if (ToApprove(wo, t) > 0)
            return new("SHIP_APPROVAL", "Sevkiyat onayı", $"Sevkiyat onayı verin (yetkili kullanıcı): onay bekleyen {Fmt(ToApprove(wo, t))}.", blockers);
        if (t.Approved - t.Shipped > 0)
            return new("SHIPPING", "Sevkiyat", $"Paketleme ve sevkiyatı kaydedin: sevk edilecek {Fmt(t.Approved - t.Shipped)}.", blockers);
        if (t.Shipped > 0 && !invoiced)
            return new("INVOICING", "Faturalama", "Siparişi faturaya aktarın.", blockers);
        if (close.Allowed && close.NeedsPartialAck)
        {
            blockers.Add($"Tahsilat tamamlanmadı ({PayText(close)}): kapanış için yetkili onayı ve gerekçe gerekir.");
            return new("COLLECTION", "Tahsilat", "Tahsilatı bağlayın ya da yetkili kullanıcı gerekçeyle kapatsın.", blockers);
        }
        if (close.Allowed) return new("CLOSABLE", "Kapatılabilir", "İşi kapatın (yetkili kullanıcı).", blockers);
        blockers.AddRange(close.Blockers);
        return new("SHIPPING", "Sevkiyat", "Sevkiyat kaydı girin.", blockers);
    }

    private static string PayText(ProdCloseInfo c) =>
        c.Payable is null ? "tutar karşılaştırılamıyor" : $"tahsil edilen {Fmt(c.Collected)} / fatura {Fmt(c.Payable.Value)}";
}
