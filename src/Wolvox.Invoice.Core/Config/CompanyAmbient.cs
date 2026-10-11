namespace Wolvox.Invoice.Core.Config;

/// <summary>
/// İstek boyunca "hangi şirket" bilgisi (yalnızca işlem kaydı için; iş mantığı şirketi DI'dan alır).
/// API ara katmanı her istekte ayarlar ve istek bitince geri alır. Çok şirketli değilse hep varsayılan şirket kodu ya da null.
/// </summary>
public static class CompanyAmbient
{
    private static readonly AsyncLocal<string?> Code = new();

    public static string? Current => Code.Value;

    /// <summary>Kodu ayarlar; dönen nesne dispose edilince eski değer geri gelir.</summary>
    public static IDisposable Use(string? code)
    {
        var previous = Code.Value;
        Code.Value = code;
        return new Restore(previous);
    }

    private sealed class Restore(string? previous) : IDisposable
    {
        public void Dispose() => Code.Value = previous;
    }
}
