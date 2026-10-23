namespace Wolvox.Invoice.Adapters.Wolvox.StockCount;

/// <summary>İşlenmiş sayımdan geri alınacak satır: <see cref="Diff"/> = WOLVOX fişindeki MIKTARI_FARK (sayılan − o günkü sistem).</summary>
public sealed record ReversalSource(long StockId, string Code, decimal Diff);

/// <summary>
/// Tersine sayım (saf hesap): her satırın farkını şimdiki bakiyeye göre geri alacak sayım adedini bulur.
/// Hedef sayılan = şimdiki sistem bakiyesi − orijinal fark; böylece yazılacak yeni fark = −orijinal fark olur
/// (arada başka stok hareketi olduysa da o hareketlere dokunulmaz). Sayılan adet eksi çıkıyorsa (bakiye zaten
/// farkı geri alamayacak kadar azalmış) o satır hata verir: sayım adedi eksi olamaz, kullanıcı WOLVOX'ta incelemelidir.
/// </summary>
public static class StockCountReversalPlanner
{
    public sealed record Result(IReadOnlyList<StockCountItemInput> Items, IReadOnlyList<string> Errors, IReadOnlyList<string> Notes);

    public static Result Plan(IEnumerable<ReversalSource> source, IReadOnlyDictionary<long, decimal> currentSystem)
    {
        var items = new List<StockCountItemInput>();
        var errors = new List<string>();
        var notes = new List<string>();
        foreach (var s in source.Where(s => s.Diff != 0))
        {
            var system = currentSystem.GetValueOrDefault(s.StockId);
            var target = system - s.Diff;
            if (target < 0)
            {
                errors.Add($"{s.Code}: geri alınamaz. Sayımda {Fmt(s.Diff)} fark yazılmıştı, şimdiki bakiye {Fmt(system)}; geri alırsak {Fmt(target)} (eksi) kalırdı. " +
                           "Bu üründe sayımdan sonra stok hareketi olmuş olabilir; WOLVOX'ta stok kartını kontrol edin.");
                continue;
            }
            items.Add(new StockCountItemInput(s.StockId, s.Code, target));
        }
        if (items.Count == 0 && errors.Count == 0) errors.Add("Geri alınacak fark yok (sayımda fark satırı bulunamadı).");
        // Ya hepsi ya hiçbiri: kısmi geri alma sayımı yarım bırakır; hata varsa çağıran ters sayım oturumu açmaz
        return new Result(errors.Count > 0 ? [] : items, errors, notes);
    }

    private static string Fmt(decimal v) => v.ToString("0.####", System.Globalization.CultureInfo.InvariantCulture);
}
