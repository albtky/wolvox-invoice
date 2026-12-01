using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Wolvox.Invoice.Core.Validation;

namespace Wolvox.Invoice.Core.Partner;

// WOLVOX cari listesi → destek paneli (tek yön, salt okunur). Saf kurallar: WOLVOX/depo bağımlılığı yok.

/// <summary>POST /partner/v1/cari/snapshot isteği. Tanınmayan alan reddedilir.</summary>
public sealed class CariSnapshotRequest
{
    public string? Company { get; set; }

    /// <summary>Panelin son uyguladığı özet; liste değişmediyse satırlar gönderilmez.</summary>
    public string? KnownHash { get; set; }

    /// <summary>2. ve sonraki sayfalar için ilk cevaptaki kimlik.</summary>
    public string? SnapshotId { get; set; }

    public int Page { get; set; } = 1;
    public int Size { get; set; } = CariContract.MaxPageSize;
}

/// <summary>POST /partner/v1/cari/lookup isteği: yalnız vergi / T.C. numarasıyla sorgu. Tanınmayan alan reddedilir.</summary>
public sealed class CariLookupRequest
{
    public string? Company { get; set; }
    public List<string?>? Numbers { get; set; }
}

/// <summary>Panele giden cari satırı. İl, telefon, e-posta, adres ve bakiye bilinçli olarak yoktur.</summary>
public sealed record CariRow(long Id, string Code, string Name, string? TaxNumber, string? TcNumber, bool Active, bool Deleted);

public static class CariContract
{
    public const int MaxPageSize = 1000;
    public const int MaxNameLength = 250;
    public static readonly TimeSpan SnapshotLifetime = TimeSpan.FromMinutes(10);
    public const string SnapshotExpired = "SNAPSHOT_EXPIRED";

    public static IReadOnlyList<string> Problems(CariSnapshotRequest r)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(r.Company)) errors.Add("company: zorunlu");
        if (r.Size is < 1 or > MaxPageSize) errors.Add($"size: 1-{MaxPageSize} olmalı");
        if (r.Page < 1) errors.Add("page: 1 ya da büyük olmalı");
        else if (r.Page > 1 && string.IsNullOrWhiteSpace(r.SnapshotId)) errors.Add("snapshot_id: 2. ve sonraki sayfalarda zorunlu");
        if (r.KnownHash is { Length: > 128 } || r.SnapshotId is { Length: > 64 }) errors.Add("known_hash / snapshot_id çok uzun");
        return errors;
    }

    public const int MaxLookupNumbers = 50;
    public const int MaxCardsPerNumber = 50;
    public const string QuotaExceeded = "QUOTA_EXCEEDED";

    /// <summary>Sorgu kuralları: 1-50 farklı, kontrol basamağı geçerli VKN / TCKN. Hata metni numarayı yazmaz, yalnız sırasını.</summary>
    public static IReadOnlyList<string> Problems(CariLookupRequest r)
    {
        var errors = new List<string>();
        if (string.IsNullOrWhiteSpace(r.Company)) errors.Add("company: zorunlu");
        if (r.Numbers is not { Count: > 0 and <= MaxLookupNumbers } numbers)
        {
            errors.Add($"numbers: 1-{MaxLookupNumbers} numara olmalı");
            return errors;
        }
        var seen = new HashSet<string>(StringComparer.Ordinal);
        for (var i = 0; i < numbers.Count; i++)
        {
            var n = numbers[i];
            if (n is null || !(TaxIdValidator.IsValidVkn(n) || TaxIdValidator.IsValidTckn(n)))
                errors.Add($"numbers[{i}]: geçerli bir vergi numarası (10 hane) ya da T.C. kimlik numarası (11 hane) değil");
            else if (!seen.Add(n)) errors.Add($"numbers[{i}]: tekrar ediyor");
        }
        return errors;
    }

    /// <summary>Karttaki numaranın yalnız rakamları (WOLVOX alanında boşluk, nokta vb. olabilir).</summary>
    public static string Digits(string? value) => value is null ? "" : string.Concat(value.Where(char.IsAsciiDigit));

    /// <summary>
    /// Her numara için kartlar (VKN ya da TCKN alanı rakamlarıyla tam eşit). Silinmemiş ve aktif kartlar önde, sonra kimlik sırası;
    /// 50'den fazlası kesilir. Dönen sözlükte istenen her numara vardır.
    /// </summary>
    public static IReadOnlyDictionary<string, (IReadOnlyList<CariRow> Items, bool Truncated)> Match(IEnumerable<CariRow> rows,
        IReadOnlyCollection<string> numbers)
    {
        var found = numbers.ToDictionary(n => n, _ => new List<CariRow>(), StringComparer.Ordinal);
        foreach (var row in rows)
        {
            var tax = Digits(row.TaxNumber);
            var tc = Digits(row.TcNumber);
            if (found.TryGetValue(tax, out var byTax)) byTax.Add(row);
            if (tc != tax && found.TryGetValue(tc, out var byTc)) byTc.Add(row);
        }
        return found.ToDictionary(p => p.Key, p => (
            (IReadOnlyList<CariRow>)p.Value.OrderBy(r => r.Deleted || !r.Active ? 1 : 0).ThenBy(r => r.Id).Take(MaxCardsPerNumber).ToList(),
            p.Value.Count > MaxCardsPerNumber), StringComparer.Ordinal);
    }

    /// <summary>Ham WOLVOX alanlarından satır: boşluk kırpılır, ad ünvan yoksa ad soyad; numaralar doğrulanmaz.</summary>
    public static CariRow Row(long id, string? code, string? tradeName, string? firstName, string? lastName, string? taxNumber, string? tcNumber,
        bool active, bool deleted)
    {
        var name = Clean(tradeName) ?? string.Join(' ', new[] { Clean(firstName), Clean(lastName) }.Where(s => s is not null));
        if (name.Length > MaxNameLength) name = name[..MaxNameLength].TrimEnd();
        return new CariRow(id, Clean(code) ?? "", name, Clean(taxNumber), Clean(tcNumber), active, deleted);
    }

    private static string? Clean(string? value) => value?.Trim() is { Length: > 0 } v ? v : null;

    /// <summary>Yalnız panele dönen alanlardan, kimlik sırasıyla.</summary>
    public static string Hash(IEnumerable<CariRow> rows)
    {
        using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
        foreach (var r in rows.OrderBy(r => r.Id))
        {
            hash.AppendData(JsonSerializer.SerializeToUtf8Bytes(new object?[] { r.Id, r.Code, r.Name, r.TaxNumber, r.TcNumber, r.Active, r.Deleted }));
            hash.AppendData("\n"u8);
        }
        return Convert.ToHexString(hash.GetHashAndReset());
    }

    /// <summary>Veritabanı parmak izi: yolun kendisi gönderilmez; veritabanı değişirse panel silme işaretlemez.</summary>
    public static string SourceId(string host, int port, string database) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes($"{host.Trim().ToLowerInvariant()}|{port}|{database.Trim().ToLowerInvariant()}")))[..16];
}
