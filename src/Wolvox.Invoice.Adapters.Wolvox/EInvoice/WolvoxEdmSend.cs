using System.Globalization;
using System.Security.Cryptography;
using System.Text;

namespace Wolvox.Invoice.Adapters.Wolvox.EInvoice;

/// <summary>
/// WOLVOX'ta elle kesilmiş (Kolay Fatura'dan kesilmemiş) bir satış faturasını EDM'ye TASLAK göndermenin saf kuralları
/// (kullanıcı isteği 2026-10-12: 007'de WOLVOX'un kendi gönderimi lisans VKN'si yüzünden çalışmıyor). Veritabanı/EDM çağrısı yok; test edilir.
/// </summary>
public static class WolvoxEdmSend
{
    /// <summary>ETTN üretiminde sabit ad alanı (RFC 4122 UUIDv5): aynı şirket DB'si + aynı BLKODU her zaman aynı ETTN'yi verir.</summary>
    private static readonly Guid Namespace = new("6f7b0c1e-4a9d-4e53-9b2a-2c8d5f1a7e30");

    /// <summary>
    /// Faturanın ETTN'si: WOLVOX'ta zaten bir EFATURA_GUID varsa o (WOLVOX ile tutarlı kalır), yoksa şirket DB'si + BLKODU'dan
    /// deterministik UUIDv5. Deterministik olması, yükleme yanıt vermeden kesilse bile ikinci denemede EDM'de aynı UUID'nin aranıp
    /// çift belge oluşmamasını sağlar (depo kaydı gerekmez).
    /// </summary>
    public static Guid Uuid(string database, long invoiceId, string? existingGuid)
    {
        if (!string.IsNullOrWhiteSpace(existingGuid) && Guid.TryParse(existingGuid.Trim(), out var g) && g != Guid.Empty) return g;
        return V5(Namespace, $"wolvox-fatura:{database.Trim().ToUpperInvariant()}:{invoiceId.ToString(CultureInfo.InvariantCulture)}");
    }

    /// <summary>RFC 4122 UUIDv5 (ad alanı + ad, SHA-1). Test vektörü: DNS alanı + "www.example.com" → 2ed6657d-e927-568b-95e1-2665a8aea6a2.</summary>
    public static Guid V5(Guid ns, string name)
    {
        var nsBytes = ns.ToByteArray();
        SwapGuidByteOrder(nsBytes);   // .NET Guid bayt sırası → ağ sırası
        var hash = SHA1.HashData(nsBytes.Concat(Encoding.UTF8.GetBytes(name)).ToArray());
        var bytes = hash[..16];
        bytes[6] = (byte)((bytes[6] & 0x0F) | 0x50);   // sürüm 5
        bytes[8] = (byte)((bytes[8] & 0x3F) | 0x80);   // RFC 4122 varyantı
        SwapGuidByteOrder(bytes);
        return new Guid(bytes);
    }

    private static void SwapGuidByteOrder(byte[] b)
    {
        (b[0], b[3]) = (b[3], b[0]);
        (b[1], b[2]) = (b[2], b[1]);
        (b[4], b[5]) = (b[5], b[4]);
        (b[6], b[7]) = (b[7], b[6]);
    }

    /// <summary>
    /// Göndermeye uygun mu? FATURA satırından (GoldenInvoiceReader): yalnızca silinmemiş, iptal edilmemiş, e-belge kutusu işaretli,
    /// gönderilmemiş (EFATURA_DURUM 1, resmi numara yok) SATIŞ faturası (FATURA_TIPI 1, FATURA_DURUMU 1). Uygunsa null, değilse kullanıcıya gösterilecek neden.
    /// </summary>
    public static string? Problem(IReadOnlyDictionary<string, object?> f)
    {
        static int I(object? v) => v is null or DBNull ? 0 : Convert.ToInt32(v, CultureInfo.InvariantCulture);
        if (I(f.GetValueOrDefault("SILINDI")) == 1) return "Fatura WOLVOX'ta silinmiş.";
        if (I(f.GetValueOrDefault("IPTAL")) == 1) return "Fatura WOLVOX'ta iptal edilmiş.";
        if (I(f.GetValueOrDefault("FATURA_TIPI")) != 1 || I(f.GetValueOrDefault("FATURA_DURUMU")) != 1)
            return "Yalnızca satış faturaları EDM'ye gönderilir (alış, iade vb. desteklenmiyor).";
        if (I(f.GetValueOrDefault("EFATURA_KULLAN")) != 1) return "Faturada e-belge kutusu (e-Fatura/e-Arşiv) işaretli değil; WOLVOX'ta işaretleyip kaydedin.";
        if (I(f.GetValueOrDefault("EFATURA_DURUM")) != 1 || !string.IsNullOrWhiteSpace(f.GetValueOrDefault("EFATURA_FATURANO") as string))
            return "Fatura e-belge olarak gönderilmiş görünüyor (EFATURA_DURUM / resmi numara).";
        return null;
    }
}
