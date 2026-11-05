using PdfSharp.Fonts;
using PdfSharp.Drawing;

namespace Wolvox.Invoice.Api.Print;

/// <summary>
/// PDF'e gömülen yazı tipi: Noto Sans (Regular + Bold; SIL OFL 1.1, lisans <c>Print/Fonts/NotoSans-OFL.txt</c>). Türkçe karakterler (ı ş ğ ü ö ç İ) ve ₺ içerir.
/// Sunucudaki yazı tiplerine BAĞLI DEĞİLDİR (Windows servisi, Linux testleri aynı çıktıyı verir). PDFsharp yazı tiplerini alt küme olarak PDF'e gömer.
/// İstenen aile / stil ne olursa olsun bu iki yüze düşülür (MigraDoc'un dahili hata fontu "Courier New" dahil).
/// </summary>
public static class PdfFonts
{
    public const string Family = "Noto Sans";
    private const string Regular = "NotoSans-Regular", Bold = "NotoSans-Bold";
    private static readonly object Gate = new();
    private static bool _registered;
    private static readonly Lazy<byte[]> RegularBytes = new(() => Load(Regular));
    private static readonly Lazy<byte[]> BoldBytes = new(() => Load(Bold));

    private static byte[] Load(string name)
    {
        using var s = typeof(PdfFonts).Assembly.GetManifestResourceStream($"Print.Fonts.{name}.ttf")
                      ?? throw new InvalidOperationException($"Gömülü yazı tipi bulunamadı: {name}");
        using var ms = new MemoryStream();
        s.CopyTo(ms);
        return ms.ToArray();
    }

    /// <summary>Çözücüyü (bir kez) kaydeder.</summary>
    public static void EnsureRegistered()
    {
        lock (Gate)
        {
            if (_registered) return;
            GlobalFontSettings.FontResolver = new Resolver();
            _registered = true;
        }
    }

    private sealed class Resolver : IFontResolver
    {
        public FontResolverInfo? ResolveTypeface(string familyName, bool isBold, bool isItalic) => new(isBold ? Bold : Regular);
        public byte[]? GetFont(string faceName) => faceName == Bold ? BoldBytes.Value : RegularBytes.Value;
    }

    /// <summary>Logonun piksel boyutu; PNG / JPEG okunamıyorsa null (yükleme sırasında ve çizimden önce denetlenir).</summary>
    public static (int Width, int Height)? ProbeImage(byte[] data)
    {
        try
        {
            using var ms = new MemoryStream(data);
            using var img = XImage.FromStream(ms);
            return (img.PixelWidth, img.PixelHeight);
        }
        catch (Exception ex) when (ex is not OutOfMemoryException) { return null; }
    }
}
