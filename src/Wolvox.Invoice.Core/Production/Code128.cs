using System.IO.Compression;

namespace Wolvox.Invoice.Core.Production;

/// <summary>
/// Code 128 (set B) barkod kodlayıcı + kütüphanesiz PNG üretici (PDF'e görüntü olarak gömülür; bağımlılık eklenmez).
/// Yalnızca yazdırılabilir ASCII (32–126) kabul edilir; barkod içeriği opak kimlik olmalıdır (kişisel veri / fiyat yok).
/// </summary>
public static class Code128
{
    // 107 desen (6 çubuk/boşluk genişliği); 106 = STOP (7 eleman)
    private static readonly string[] Patterns =
    {
        "212222","222122","222221","121223","121322","131222","122213","122312","132212","221213","221312","231212","112232","122132","122231","113222","123122","123221","223211","221132",
        "221231","213212","223112","312131","311222","321122","321221","312212","322112","322211","212123","212321","232121","111323","131123","131321","112313","132113","132311","211313",
        "231113","231311","112133","112331","132131","113123","113321","133121","313121","211331","231131","213113","213311","213131","311123","311321","331121","312113","312311","332111",
        "314111","221411","431111","111224","111422","121124","121421","141122","141221","112214","112412","122114","122411","142112","142211","241211","221114","413111","241112","134111",
        "111242","121142","121241","114212","124112","124211","411212","421112","421211","212141","214121","412121","111143","111341","131141","114113","114311","411113","411311","113141",
        "114131","311141","411131","211412","211214","211124","2331112",
    };

    public static bool IsEncodable(string? text) => !string.IsNullOrEmpty(text) && text.Length <= 60 && text.All(c => c >= 32 && c <= 126);

    /// <summary>Modül dizisi (true = çubuk). Başlangıç B + veri + sağlama + STOP; sessiz bölge çağırana aittir.</summary>
    public static bool[] Modules(string text)
    {
        if (!IsEncodable(text)) throw new ArgumentException("Barkod metni yalnızca yazdırılabilir ASCII (en çok 60 karakter) olabilir.", nameof(text));
        var codes = new List<int> { 104 };   // START B
        codes.AddRange(text.Select(c => c - 32));
        long sum = codes[0];
        for (var i = 1; i < codes.Count; i++) sum += (long)codes[i] * i;
        codes.Add((int)(sum % 103));
        codes.Add(106);                       // STOP
        var bars = new List<bool>();
        foreach (var code in codes)
        {
            var dark = true;
            foreach (var w in Patterns[code]) { for (var k = 0; k < w - '0'; k++) bars.Add(dark); dark = !dark; }
        }
        return bars.ToArray();
    }

    /// <summary>Gri tonlamalı PNG (8 bit): <paramref name="scale"/> piksel/modül, <paramref name="height"/> piksel yükseklik, 10 modül sessiz bölge.</summary>
    public static byte[] Png(string text, int scale = 2, int height = 48)
    {
        var mods = Modules(text);
        var quiet = 10 * scale;
        var width = mods.Length * scale + quiet * 2;
        var row = new byte[1 + width];   // süzgeç baytı 0 + piksel
        Array.Fill(row, (byte)255);
        row[0] = 0;
        for (var m = 0; m < mods.Length; m++)
            if (mods[m]) for (var s = 0; s < scale; s++) row[1 + quiet + m * scale + s] = 0;
        var raw = new byte[row.Length * height];
        for (var y = 0; y < height; y++) Buffer.BlockCopy(row, 0, raw, y * row.Length, row.Length);

        using var idat = new MemoryStream();
        using (var z = new ZLibStream(idat, CompressionLevel.Optimal, leaveOpen: true)) z.Write(raw, 0, raw.Length);

        using var png = new MemoryStream();
        png.Write(new byte[] { 0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A });
        var ihdr = new byte[13];
        WriteBe(ihdr, 0, width); WriteBe(ihdr, 4, height);
        ihdr[8] = 8; ihdr[9] = 0;   // 8 bit, gri
        Chunk(png, "IHDR", ihdr);
        Chunk(png, "IDAT", idat.ToArray());
        Chunk(png, "IEND", Array.Empty<byte>());
        return png.ToArray();
    }

    private static void WriteBe(byte[] b, int o, int v) { b[o] = (byte)(v >> 24); b[o + 1] = (byte)(v >> 16); b[o + 2] = (byte)(v >> 8); b[o + 3] = (byte)v; }

    private static void Chunk(Stream s, string type, byte[] data)
    {
        var len = new byte[4]; WriteBe(len, 0, data.Length); s.Write(len);
        var td = new byte[4 + data.Length];
        for (var i = 0; i < 4; i++) td[i] = (byte)type[i];
        Buffer.BlockCopy(data, 0, td, 4, data.Length);
        s.Write(td);
        var crc = new byte[4]; WriteBe(crc, 0, unchecked((int)Crc32(td))); s.Write(crc);
    }

    private static readonly uint[] CrcTable = Enumerable.Range(0, 256).Select(n =>
    {
        var c = (uint)n;
        for (var k = 0; k < 8; k++) c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
        return c;
    }).ToArray();

    private static uint Crc32(byte[] data)
    {
        var c = 0xFFFFFFFFu;
        foreach (var b in data) c = CrcTable[(c ^ b) & 0xFF] ^ (c >> 8);
        return c ^ 0xFFFFFFFFu;
    }
}
