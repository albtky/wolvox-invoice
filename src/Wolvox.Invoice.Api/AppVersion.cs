namespace Wolvox.Invoice.Api;

/// <summary>
/// Çalışan sürümün damgası: paketle gelen <c>VERSION.txt</c> (yyyyMMdd-HHmm; <c>update-service.ps1</c> dosyayı kurulum klasörüne kopyalar, geri dönerse eskisi
/// kalır). EDM hata iletisine yazılır: "güncelleme gerçekten uygulandı mı / geri mi alındı" sorusu tek bakışta yanıtlanır. Dosya yoksa derleme sürümü.
/// </summary>
public static class AppVersion
{
    public static string Current { get; } = Read(AppContext.BaseDirectory);

    /// <summary>Dizindeki VERSION.txt'in ilk satırı (BOM / boşluk kırpılır); yoksa ya da okunamazsa derleme sürümü.</summary>
    public static string Read(string directory)
    {
        try
        {
            var path = Path.Combine(directory, "VERSION.txt");
            if (File.Exists(path))
            {
                var first = File.ReadLines(path).FirstOrDefault()?.Trim().TrimStart('﻿').Trim();
                if (!string.IsNullOrEmpty(first) && first.Length <= 40) return first;
            }
        }
        catch { /* sürüm bilgisi isteğe bağlıdır */ }
        return typeof(AppVersion).Assembly.GetName().Version?.ToString() ?? "?";
    }
}
