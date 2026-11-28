using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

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
