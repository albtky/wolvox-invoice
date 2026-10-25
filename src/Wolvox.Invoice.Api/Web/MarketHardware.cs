using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;

namespace Wolvox.Invoice.Api.Web;

/// <summary>
/// Sanal pazar fiyatı: ürün başlığından tür (laptop/SSD/RAM/…) ve teknik özellik (işlemci, ekran kartı, RAM, depolama, DDR, ekran…) çıkarıp aranan ürünle
/// karşılaştırır; AÇIK çelişki varsa sonuç ELENİR. Yaklaşım "Pazar Mercek" projesinden (pazar-mercek/lib/hardware.mjs, research.mjs) uyarlandı.
/// Başlık benzerliği kesin ürün eşleşmesi değildir; eksik özellik çelişki sayılmaz, yalnızca "doğrulanamadı" notu olur.
/// </summary>
public static class MarketHardware
{
    public sealed record Profile(string Kind, string Label, string Category, Dictionary<string, string> Specs);
    public sealed record Assessment(double Score, bool Rejected, List<string> Conflicts, List<string> Missing, Profile Actual);

    private static readonly CultureInfo Tr = new("tr-TR");

    private static readonly Dictionary<string, string> Labels = new()
    {
        ["laptop"] = "Laptop", ["desktop"] = "Masaüstü bilgisayar", ["ssd"] = "SSD", ["hdd"] = "Sabit disk", ["ram"] = "RAM", ["gpu"] = "Ekran kartı", ["cpu"] = "İşlemci",
        ["motherboard"] = "Anakart", ["psu"] = "Güç kaynağı", ["case"] = "Kasa", ["cooler"] = "Soğutucu", ["monitor"] = "Monitör", ["mouse"] = "Mouse", ["keyboard"] = "Klavye",
        ["headset"] = "Kulaklık", ["adapter"] = "Adaptör", ["dock"] = "Dock / hub", ["cable"] = "Kablo", ["bag"] = "Çanta / kılıf", ["webcam"] = "Webcam", ["other"] = "Ürün türü belirsiz",
    };

    private static readonly Dictionary<string, string> SpecLabels = new()
    {
        ["cpu"] = "İşlemci", ["gpu"] = "Ekran kartı", ["ram"] = "RAM", ["storage"] = "Depolama", ["capacity"] = "Kapasite", ["ddr"] = "Bellek türü", ["form"] = "Bellek biçimi",
        ["interface"] = "Bağlantı", ["power"] = "Güç", ["refresh"] = "Yenileme hızı", ["screen"] = "Ekran", ["kit"] = "Paket / kit",
    };

    private static readonly HashSet<string> Devices = ["laptop", "desktop"];
    private static readonly HashSet<string> Components = ["ssd", "hdd", "ram", "gpu", "cpu", "motherboard", "psu", "case", "cooler"];

    /// <summary>Küçük harf, Türkçe ı/diakritik sadeleştirme, "8 GB" → "8gb", "1,5" → "1.5", type-c → usb c.</summary>
    public static string Text(string? s)
    {
        var t = (s ?? "").ToLower(Tr).Replace('ı', 'i').Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(t.Length);
        foreach (var c in t) if (CharUnicodeInfo.GetUnicodeCategory(c) != UnicodeCategory.NonSpacingMark) sb.Append(c);
        t = sb.ToString();
        t = Regex.Replace(t, @"(\d),(\d)", "$1.$2");
        t = Regex.Replace(t, @"type[ -]?c|usb[ -]?c", "usb c");
        return Regex.Replace(t, @"(\d)\s+(gb|tb|mhz|hz|w)\b", "$1$2");
    }

    private static bool Has(string s, string pattern) => Regex.IsMatch(s, pattern);

    public static string KindOf(string? value, string category = "auto")
    {
        var s = Text(value);
        if (Has(s, @"\bcanta(?:si|lari)?\b|\bkilif(?:i|lari)?\b|\bcarrying\b")) return "bag";
        if (Has(s, @"\bkablo\b|\bcable\b")) return "cable";
        if (Has(s, @"\bdock(?:ing)?\b|\bhub\b|\bcoklayici\b")) return "dock";
        if (Has(s, @"\badaptor\b|\badaptoru\b|\bsarj cihazi\b|\bcharger\b")) return "adapter";
        if (Has(s, @"\bmouse\b|\bfare\b")) return "mouse";
        if (Has(s, @"\bklavye\b|\bkeyboard\b")) return "keyboard";
        if (Has(s, @"\bkulaklik\b|\bheadset\b")) return "headset";
        if (Has(s, @"\bwebcam\b")) return "webcam";
        if (Has(s, @"\bmonitor\b")) return "monitor";
        if (category != "component" && Has(s, @"\blaptop\b|\bnotebook\b|\bdizustu\b|\bmacbook\b|\bideapad\b|\bthinkpad\b|\bloq\b|\bvictus\b|\blegion\b|\bvivobook\b|\bzenbook\b|\btuf gaming\b|\brog\b|\bpredator\b|\bnitro\b|\bpavilion\b|\bswift\b|\baspire\b")) return "laptop";
        if (Has(s, @"\bmasaustu\b|\bdesktop\b|\ball in one\b")) return "desktop";
        if (Has(s, @"\banakart\b|\bmotherboard\b")) return "motherboard";
        if (Has(s, @"\bpsu\b|\bguc kaynagi\b")) return "psu";
        if (Has(s, @"\bsogutucu\b|\bcooler\b")) return "cooler";
        if (Has(s, @"\bkasa\b|\bcase\b")) return "case";
        if (Has(s, @"\bssd\b|\bnvme\b|\b990 pro\b")) return "ssd";
        if (Has(s, @"\bhdd\b|\bsabit disk\b")) return "hdd";
        if (Has(s, @"\bram\b|\bddr[ -]?[345]\b|\bsodimm\b|\bso[ -]dimm\b")) return "ram";
        if (Has(s, @"\bekran karti\b|\bgeforce\b|\brtx\s*\d|\bgtx\s*\d|\bradeon\b")) return "gpu";
        if (Has(s, @"\bislemci\b|\bryzen\b|\bintel core\b|\bi[3579][ -]?\d{4}")) return "cpu";
        return category == "laptop" ? "laptop" : "other";
    }

    private static string CategoryOf(string kind) => Devices.Contains(kind) ? "laptop" : Components.Contains(kind) ? "component" : kind == "other" ? "auto" : "accessory";

    private static string Amount(string n, string unit) => decimal.Parse(n, CultureInfo.InvariantCulture).ToString("0.##", CultureInfo.InvariantCulture) + (unit == "tb" ? "TB" : "GB");

    public static Profile ProfileOf(string? value, string category = "auto")
    {
        var s = Text(value); var kind = KindOf(value, category); var specs = new Dictionary<string, string>();
        Match m;
        if ((m = Regex.Match(s, @"\b(i[3579])[ -]?(\d{4,5}[a-z]{0,3})\b")).Success) specs["cpu"] = m.Groups[1].Value + "-" + m.Groups[2].Value.ToUpperInvariant();
        else if ((m = Regex.Match(s, @"\b(?:ryzen\s*|r)([3579])[ -]+(\d{4}[a-z0-9]{0,4})\b")).Success) specs["cpu"] = "Ryzen " + m.Groups[1].Value + " " + m.Groups[2].Value.ToUpperInvariant();
        else if ((m = Regex.Match(s, @"\b(?:core\s+)?ultra\s*([579])[ -]+(\d{3}[a-z]{1,3})\b")).Success) specs["cpu"] = "Core Ultra " + m.Groups[1].Value + " " + m.Groups[2].Value.ToUpperInvariant();
        else if ((m = Regex.Match(s, @"\bcore\s*([3579])[ -]+(\d{3}[a-z]{0,2})\b")).Success) specs["cpu"] = "Core " + m.Groups[1].Value + " " + m.Groups[2].Value.ToUpperInvariant();   // "Core 7 150U" / "Core7-150U"
        if ((m = Regex.Match(s, @"\b(rtx|gtx|rx)\s*(\d{3,4})\s*(ti|super|xtx|xt)?\b")).Success) specs["gpu"] = (m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value).ToUpperInvariant();
        if ((m = Regex.Match(s, @"\bddr[ -]?([345])\b")).Success) specs["ddr"] = "DDR" + m.Groups[1].Value;
        if (Has(s, @"\bso[ -]?dimm\b")) specs["form"] = "SO-DIMM"; else if (Has(s, @"\bu[ -]?dimm\b|\bdimm\b")) specs["form"] = "DIMM";
        if ((m = Regex.Match(s, @"\b(\d+(?:\.\d+)?)\s*w\b")).Success) specs["power"] = m.Groups[1].Value + "W";
        if ((m = Regex.Match(s, @"\b(\d{2,3})\s*hz\b")).Success) specs["refresh"] = m.Groups[1].Value + "Hz";
        if ((m = Regex.Match(s, @"\b(\d{2}(?:\.\d)?)\s*(?:inc|inch|inches|"")")).Success) specs["screen"] = m.Groups[1].Value + " inç";
        var cap = new Regex(@"(\d+(?:\.\d+)?)\s*(gb|tb)");
        if (kind == "ram")
        {
            if ((m = Regex.Match(s, @"\b(\d)\s*x\s*(\d+)\s*gb\b")).Success)
            {
                specs["capacity"] = int.Parse(m.Groups[1].Value) * int.Parse(m.Groups[2].Value) + "GB"; specs["kit"] = m.Groups[1].Value + "×" + m.Groups[2].Value + "GB";
            }
            else if ((m = cap.Match(s)).Success) specs["capacity"] = Amount(m.Groups[1].Value, m.Groups[2].Value);
        }
        else if (kind is "ssd" or "hdd") { if ((m = cap.Match(s)).Success) specs["capacity"] = Amount(m.Groups[1].Value, m.Groups[2].Value); }
        else if (Devices.Contains(kind))
        {
            if ((m = Regex.Match(s, @"(\d+)\s*gb\s*(?:ram|ddr[ -]?[345])\b")).Success) specs["ram"] = m.Groups[1].Value + "GB";
            else if ((m = Regex.Match(s, @"\bram\s*(\d+)\s*gb\b")).Success) specs["ram"] = m.Groups[1].Value + "GB";
            if ((m = Regex.Match(s, @"(\d+(?:\.\d+)?)\s*(gb|tb)\s*(?:ssd|hdd|nvme)\b")).Success) specs["storage"] = Amount(m.Groups[1].Value, m.Groups[2].Value);
            else if ((m = Regex.Match(s, @"\b(?:ssd|hdd|nvme)\s*(\d+(?:\.\d+)?)\s*(gb|tb)\b")).Success) specs["storage"] = Amount(m.Groups[1].Value, m.Groups[2].Value);
            // Pazar yeri başlıkları çoğu kez "8 GB 512 GB SSD" yazar: etiketsiz iki kapasiteden küçük GB değeri (≤ 128) RAM, büyüğü (≥ 128) depolama sayılır
            var caps = cap.Matches(s).Select(c => (Gb: decimal.Parse(c.Groups[1].Value, CultureInfo.InvariantCulture) * (c.Groups[2].Value == "tb" ? 1024m : 1m), Text: Amount(c.Groups[1].Value, c.Groups[2].Value))).ToList();
            if (caps.Count >= 2)
            {
                var ramIdx = caps.FindIndex(c => c.Gb is >= 2 and <= 128);
                if (!specs.ContainsKey("ram") && ramIdx >= 0) specs["ram"] = caps[ramIdx].Text;
                var stIdx = caps.FindIndex(c => c.Gb >= 128 && caps.IndexOf(c) != ramIdx);
                if (!specs.ContainsKey("storage") && stIdx >= 0) specs["storage"] = caps[stIdx].Text;
            }
        }
        if (kind is "ssd" or "hdd") { var nvme = Has(s, @"\bnvme\b"); var sata = Has(s, @"\bsata\b"); if (nvme != sata) specs["interface"] = nvme ? "NVMe" : "SATA"; }
        return new Profile(kind, Labels[kind], CategoryOf(kind), specs);
    }

    public static (Profile Expected, Profile Actual, List<string> Conflicts, List<string> Missing) Compare(string? query, string? title, string category = "auto")
    {
        var expected = ProfileOf(query, category); var actual = ProfileOf(title);
        var conflicts = new List<string>(); var missing = new List<string>();
        if (expected.Kind != "other" && actual.Kind != "other" && expected.Kind != actual.Kind) conflicts.Add($"Ürün türü farklı: {expected.Label} / {actual.Label}.");
        foreach (var (key, value) in expected.Specs)
        {
            if (actual.Specs.TryGetValue(key, out var got)) { if (got != value) conflicts.Add($"{SpecLabels[key]} farklı: {value} / {got}."); }
            else missing.Add($"{SpecLabels[key]} başlıktan doğrulanamadı ({value}).");
        }
        return (expected, actual, conflicts, missing);
    }

    /// <summary>Karşılaştırma için: "RTX 4060 Ti" → rtx4060ti, "DDR 5" → ddr5, notebook/dizüstü → laptop.</summary>
    public static string MatchingText(string? value)
    {
        var t = Text(value);
        t = Regex.Replace(t, @"\b(rtx|gtx|rx)\s*(\d{3,4})\s*(ti|super|xtx|xt)?\b", m => m.Groups[1].Value + m.Groups[2].Value + m.Groups[3].Value);
        t = Regex.Replace(t, @"\bddr[ -]([345])\b", "ddr$1");
        t = Regex.Replace(t, @"\bso[ -]dimm\b", "sodimm");
        t = Regex.Replace(t, @"\bnotebook\b|\bdizustu\b", "laptop");
        t = Regex.Replace(t, @"\bfare\b", "mouse");
        t = Regex.Replace(t, @"\bkeyboard\b", "klavye");
        return Regex.Replace(t, @"\bislemci\b", "cpu");
    }

    private static string Normalize(string s) => Regex.Replace(Regex.Replace(Text(s), @"(\d)\s+(tb|gb|mb|ml|kg|cm|mm|lt)\b", "$1$2"), @"[^a-z0-9]+", " ").Trim();

    private static readonly HashSet<string> Qualifiers = ["pro", "evo", "plus", "ti", "super", "xt", "xtx", "max", "ultra", "air"];
    private static readonly string[] AccessoryWords = ["kilif", "kablo", "koruyucu", "adaptoru", "standi", "yedek", "uyumlu"];

    /// <summary>
    /// Aranan ürün adı ile bulunan başlığı değerlendirir. Elenir: açık özellik/tür çelişkisi, aranan adda olup başlıkta bulunmayan rakamlı ya da ayırt edici sözcük
    /// (model kodu, pro/evo/plus/ti/super/xt/max/ultra/air), aranmadığı halde aksesuar sözcüğü. Puan = bulunan sözcük oranı.
    /// </summary>
    public static Assessment Assess(string? query, string? title, string category = "auto")
    {
        var (expected, actual, conflicts, missing) = Compare(query, title, category);
        var wanted = Normalize(MatchingText(query)).Split(' ', StringSplitOptions.RemoveEmptyEntries).Distinct().ToList();
        var titleNorm = Normalize(MatchingText(title) + " " + string.Join(" ", actual.Specs.Values));
        var have = titleNorm.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet();
        var compact = titleNorm.Replace(" ", "");   // "Core7-150U" başlığında "7" ayrı sözcük değildir
        if (wanted.Count == 0) return new Assessment(0, false, conflicts, missing, actual);
        var absent = wanted.Where(t => !have.Contains(t) && !(t.Length >= 3 && compact.Contains(t, StringComparison.Ordinal)) && !(t.Length < 3 && t.All(char.IsDigit) && compact.Contains(t, StringComparison.Ordinal))).ToList();
        var critical = absent.Where(t => t.Any(char.IsDigit) || Qualifiers.Contains(t)).ToList();
        var unwanted = expected.Category == "accessory" ? [] : AccessoryWords.Where(w => have.Contains(w) && !wanted.Contains(w)).ToList();
        var extra = Qualifiers.Where(t => have.Contains(t) && !wanted.Contains(t) && !wanted.Any(w => w.Length > t.Length && w.EndsWith(t, StringComparison.Ordinal))).ToList();   // başlıkta "pro/evo/max…" var, aranan adda yok: başka model
        if (extra.Count > 0) conflicts.Add("Başlıkta farklı model eki var: " + string.Join(", ", extra) + ".");
        var reject = conflicts.Count > 0 || critical.Count > 0 || unwanted.Count > 0;
        if (critical.Count > 0) conflicts.Add("Model / ölçü bilgisi başlıkta yok: " + string.Join(", ", critical) + ".");
        if (unwanted.Count > 0) conflicts.Add("Aksesuar veya farklı ürün olabilir.");
        var score = (double)(wanted.Count - absent.Count) / wanted.Count;
        return new Assessment(reject ? 0 : score, reject, conflicts, missing, actual);
    }
}
