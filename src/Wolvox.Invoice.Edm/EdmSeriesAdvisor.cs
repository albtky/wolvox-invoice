using Wolvox.Invoice.Edm.Generated;

namespace Wolvox.Invoice.Edm;

/// <summary>
/// EDM fatura serisi tanısı (<c>GetInvoiceSerial</c> yanıtı): EDM numara üretemediğinde (ör. "üretilen fatura numarası daha önce kullanılmış, … yeni seri
/// tanımlamalısınız") hata iletisine eklenen seri özeti ve öneri. Saf işlevler; EDM'ye yalnızca verilen <c>fetch</c> işleviyle gider ve her hatayı yutar
/// (tanı asıl hatayı asla gizlemez). Seri TÜRÜ (e-Arşiv / e-Fatura / internet satışı) yanıttaki alanlardan güvenle çıkarılamadığından öneri yalnızca
/// seri kodu, yıl ve son kullanılan fatura tarihine dayanır (EDM seri içinde tarih sırasını korur: ana seride daha ileri tarihli fatura varsa geriye
/// tarihli fatura o seriden numara alamaz).
/// </summary>
public static class EdmSeriesAdvisor
{
    /// <summary>Listede en çok kaç seri yazılır (iletiyi şişirmemek için).</summary>
    public const int MaxListed = 12;

    /// <summary>Seri listesi çağrısı için üst süre (WCF zaman aşımı 60 sn; tanı için beklenmez).</summary>
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(15);

    private static bool SameYear(INVOICESERIALLIST s, int year) => s.YEAR == 0 || s.YEAR == year;
    private static bool Same(string? a, string? b) => string.Equals(a?.Trim(), b?.Trim(), StringComparison.OrdinalIgnoreCase);

    /// <summary>Tek satırlık seri listesi: <c>YZA (son fatura 05.11.2026, son sıra 87) · YZC (kullanım kaydı yok)</c>.</summary>
    public static string Describe(IEnumerable<INVOICESERIALLIST>? list, int year)
    {
        var rows = (list ?? Array.Empty<INVOICESERIALLIST>())
            .Where(s => !string.IsNullOrWhiteSpace(s.INVOICESERIALCODE) && SameYear(s, year))
            .OrderBy(s => s.INVOICESERIALCODE!.Trim(), StringComparer.Ordinal).ToList();
        if (rows.Count == 0) return $"{year} yılı için EDM'de seri bulunamadı";
        var parts = rows.Take(MaxListed).Select(s =>
        {
            var d = new List<string>();
            if (s.LASTINVOICEDATEUSED is { } date) d.Add($"son fatura {date:dd.MM.yyyy}");
            if (s.LASTSERIALUSED is { } no) d.Add($"son sıra {no}");
            if (d.Count == 0) d.Add("kullanım kaydı yok");
            if (!string.IsNullOrWhiteSpace(s.INVOİCESENDTYPE)) d.Add($"tür {s.INVOİCESENDTYPE!.Trim()}");
            if (!string.IsNullOrWhiteSpace(s.SOURCESYSTEMNAME)) d.Add($"kaynak {s.SOURCESYSTEMNAME!.Trim()}");
            return $"{s.INVOICESERIALCODE!.Trim()} ({string.Join(", ", d)})";
        });
        var text = string.Join(" · ", parts);
        return rows.Count > MaxListed ? $"{text} · …(+{rows.Count - MaxListed})" : text;
    }

    /// <summary>
    /// Seri durumundan öneri. <paramref name="requested"/> verilmişse onun durumu (listede var mı, daha ileri tarihli fatura var mı); verilmemişse (geriye tarihli
    /// fatura, yan seri tanımsız) tarih bakımından uygun seriler. <paramref name="envKey"/>: ilgili .env anahtarı (iletide adı geçer).
    /// </summary>
    public static string Advise(IEnumerable<INVOICESERIALLIST>? list, string? requested, DateTime invoiceDate, string envKey)
    {
        var rows = (list ?? Array.Empty<INVOICESERIALLIST>())
            .Where(s => !string.IsNullOrWhiteSpace(s.INVOICESERIALCODE) && SameYear(s, invoiceDate.Year)).ToList();
        var day = invoiceDate.Date;
        if (!string.IsNullOrWhiteSpace(requested))
        {
            var hit = rows.Where(s => Same(s.INVOICESERIALCODE, requested)).ToList();
            if (hit.Count == 0)
                return $"İstenen {requested} serisi EDM'nin {invoiceDate.Year} yılı seri listesinde görünmüyor: seri, bu EDM hesabının şirketi için portalda " +
                       "(Tanımlar → Fatura Seri No) tanımlı olmalı; kodu da gözden geçirin.";
            if (hit.Max(s => s.LASTINVOICEDATEUSED?.Date) is { } last && last > day)
                return $"{requested} serisinde {last:dd.MM.yyyy} tarihli fatura var; {day:dd.MM.yyyy} tarihli fatura bu seriden büyük olasılıkla numara alamaz " +
                       $"(EDM seri içinde tarih sırasını korur). EDM'de daha eski tarihleri de kapsayan yeni bir yan seri tanımlayıp {envKey} değerini ona çevirin.";
            return $"{requested} serisi tarih bakımından uygun görünüyor. EDM yine de reddediyorsa seri bu belge türü (e-Arşiv / e-Fatura) için tanımlı değildir " +
                   "ya da EDM istenen seri alanını (INVOICESERIAL_REQUESTED) dikkate almıyordur; ret metnini EDM destek ekibine iletin.";
        }
        var fit = rows.Where(s => s.LASTINVOICEDATEUSED is not { } d || d.Date <= day)
            .Select(s => s.INVOICESERIALCODE!.Trim()).Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(c => c, StringComparer.Ordinal).ToList();
        return fit.Count > 0
            ? $"{day:dd.MM.yyyy} tarihi için tarih bakımından uygun seri(ler): {string.Join(", ", fit)}. Geriye tarihli faturalarda kendiliğinden istenmesi için " +
              $"belge türüne uygun olanı .env'e yazın: {envKey}=<seri> (varsayılan olmayan şirkette COMPANY_<kod>_ önekiyle)."
            : $"{day:dd.MM.yyyy} tarihini karşılayan seri yok (hepsinde daha ileri tarihli fatura var); EDM portalında (Tanımlar → Fatura Seri No) yeni yan seri tanımlayın.";
    }

    /// <summary>
    /// EDM numara üretemediğinde iletiye eklenecek satırlar: hangi serinin istendiği (ya da neden istenmediği), EDM'nin seri listesi ve öneri.
    /// <paramref name="fetch"/> (yıl → seriler) yalnızca okuma yapar; hata / zaman aşımı satırı "okunamadı" olur, istisna fırlatmaz.
    /// </summary>
    public static async Task<string[]> NotesAsync(Func<int, Task<INVOICESERIALLIST[]>> fetch, bool eArchive, DateTime invoiceDate, DateTime today,
        string? requested, TimeSpan? timeout = null)
    {
        var backdated = invoiceDate.Date < today.Date;
        var envKey = eArchive ? "EDM_EARSIV_BACKDATE_SERIES" : "EDM_EFATURA_BACKDATE_SERIES";
        var notes = new List<string>
        {
            !string.IsNullOrWhiteSpace(requested) ? $"EDM'den {requested} serisi istendi (fatura {invoiceDate:dd.MM.yyyy}, geriye tarihli)."
            : backdated ? $"EDM'den yan seri İSTENMEDİ: geriye tarihli fatura için {envKey} tanımlı değil (varsayılan olmayan şirkette COMPANY_<kod>_ önekiyle)."
            : "EDM'den seri istenmedi (fatura tarihi bugün; EDM ana seriyi kendisi seçer).",
        };
        try
        {
            var task = fetch(invoiceDate.Year);
            if (await Task.WhenAny(task, Task.Delay(timeout ?? DefaultTimeout)) != task)
            {
                notes.Add("EDM seri listesi zamanında gelmedi.");
                return notes.ToArray();
            }
            var list = await task;
            notes.Add("EDM serileri: " + Describe(list, invoiceDate.Year) + ".");
            notes.Add(Advise(list, requested, invoiceDate, envKey));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            notes.Add($"EDM seri listesi okunamadı ({ex.GetType().Name}).");
        }
        return notes.ToArray();
    }
}
