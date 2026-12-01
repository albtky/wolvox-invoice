namespace Wolvox.Invoice.Core.Partner;

/// <summary>
/// Cari sorgu kotası: son 24 saatte sorulan FARKLI (şirket, numara) çifti sayısı. Aynı çiftin yeniden sorulması kotadan düşmez.
/// Kotayı aşacak istek bütünüyle reddedilir. Bellekte tutulur (servis yeniden başlarsa sıfırlanır); numaralar hiçbir yere yazılmaz.
/// </summary>
public sealed class CariLookupQuota(int limit)
{
    public const int DefaultLimit = 2000;
    public static readonly TimeSpan Window = TimeSpan.FromHours(24);

    private readonly object _gate = new();
    private readonly Dictionary<(string Company, string Number), DateTimeOffset> _lastAsked = new();

    public int Limit => limit;

    /// <summary>Yer varsa çiftleri sayar. Yoksa hiçbir şey kaydetmez; <c>RetryAfter</c> yeterli yerin açılacağı süredir.</summary>
    public (bool Allowed, int Used, TimeSpan RetryAfter) TryTake(string company, IReadOnlyCollection<string> numbers, DateTimeOffset now)
    {
        lock (_gate)
        {
            foreach (var old in _lastAsked.Where(p => now - p.Value >= Window).Select(p => p.Key).ToList())
                _lastAsked.Remove(old);

            var keys = numbers.Select(n => (company.ToUpperInvariant(), n)).Distinct().ToList();
            var over = _lastAsked.Count + keys.Count(k => !_lastAsked.ContainsKey(k)) - limit;
            if (over > 0 && keys.Any(k => !_lastAsked.ContainsKey(k)))
            {
                // İstekte zaten sayılmış olanlar yer açmaz: yalnız diğer kayıtların süresinin dolması beklenir
                var others = _lastAsked.Where(p => !keys.Contains(p.Key)).Select(p => p.Value).Order().ToList();
                var wait = over <= others.Count ? others[over - 1] + Window - now : Window;
                return (false, _lastAsked.Count, wait);
            }
            foreach (var key in keys) _lastAsked[key] = now;
            return (true, _lastAsked.Count, TimeSpan.Zero);
        }
    }
}
