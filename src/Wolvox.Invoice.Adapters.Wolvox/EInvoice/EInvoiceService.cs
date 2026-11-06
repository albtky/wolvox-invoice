using System.Xml.Linq;
using Wolvox.Invoice.Adapters.Wolvox.Write;
using Wolvox.Invoice.Edm;
using Wolvox.Invoice.Edm.Ubl;

namespace Wolvox.Invoice.Adapters.Wolvox.EInvoice;

/// <summary>
/// WOLVOX'a yazılmış faturayı e-belgeye dönüştürüp EDM'ye TASLAK yükler; numara gelirse WOLVOX'a geri yazar.
/// CLI (edm-load-draft) ve API (approve) ortak yolu. GİB'e gönderim (SendInvoice) yok.
/// Çağıran: UUID'yi yüklemeden önce kendi deposunda ayırmalı ve geri yazımdan önce WriteGuard.Ensure çağırmalıdır.
/// </summary>
public sealed class EInvoiceService(WolvoxReadOnlyDb db, string root)
{
    public sealed record Outcome(Guid Uuid, string? EdmInvoiceNo, bool WrittenBack, UblProfile Profile, List<string> Warnings, string XmlPath);

    /// <summary>
    /// EDM yüklemeyi reddettiğinde (FaultException) istisnanın <c>Data</c> sözlüğüne konan <c>string[]</c>: istenen seri + EDM seri listesi + öneri
    /// (<see cref="EdmSeriesAdvisor.NotesAsync"/>). Çağıran (API) bunları uyarı olarak gösterir.
    /// </summary>
    public const string NotesKey = "edm_series_notes";

    public async Task<Outcome> LoadDraftAsync(long invoiceId, EdmOptions edm, Guid uuid, UblInternetSale? internetSale,
        bool generateId, bool writeBack, CancellationToken ct = default)
    {
        var warnings = new List<string>();
        var src = await new GoldenInvoiceReader(db).ReadAsync(invoiceId, ct);
        var f = src.Tables["FATURA"][0];
        if (Convert.ToInt32(f["EFATURA_DURUM"] ?? 0) != 1 || f["EFATURA_FATURANO"] is string { Length: > 0 })
            throw new InvalidOperationException($"FATURA {invoiceId} gönderilmiş görünüyor (EFATURA_DURUM/EFATURA_FATURANO).");
        if (Convert.ToInt32(f["EFATURA_KULLAN"] ?? 0) != 1)
            throw new InvalidOperationException($"FATURA {invoiceId} e-belge olarak yazılmamış (EFATURA_KULLAN≠1; WOLVOX_EBELGE=true gerekir).");

        var (ubl, doc) = await BuildAsync(src, uuid, internetSale, ct);
        var outDir = Path.Combine(root, "docs", "diff", "edm");
        Directory.CreateDirectory(outDir);
        var xmlPath = Path.Combine(outDir, $"draft-{invoiceId}-{uuid:N}.xml");
        doc.Save(xmlPath);

        // Geriye tarihli fatura: EDM'nin ana serisinde daha ileri tarihli fatura varsa numara üretilemez; bu belge türü için tanımlı YAN SERİ (ör. 007 e-Arşiv: YZC) istenir.
        var eArchive = ubl.Profile == UblProfile.EArsivFatura;
        var invoiceDate = (DateTime)f["TARIHI"]!;
        var series = generateId ? edm.RequestedSeries(eArchive, invoiceDate, DateTime.Today) : null;
        if (series is not null)
            warnings.Add($"EDM yan seri: fatura {invoiceDate:dd.MM.yyyy} tarihli (geriye tarihli); EDM'den {series} serisi istendi.");

        await using var client = await EdmReadClient.LoginAsync(edm);
        using var ms = new MemoryStream();
        doc.Save(ms);
        global::Wolvox.Invoice.Edm.Generated.LoadInvoiceResponse? resp;
        try
        {
            resp = await client.LoadDraftAsync(edm, ms.ToArray(), ubl.Supplier.Id, ubl.Customer.Id,
                eArchive, generateId, internetSale, series);
        }
        catch (Exception ex) when (ex is System.ServiceModel.FaultException && generateId)
        {
            // EDM yanıt verdi ama numara üretemedi / reddetti: hangi serinin istendiği ve EDM'nin seri listesi (son fatura tarihi, son sıra) iletiye eklenir.
            // Salt okunur tanı; kendi hatası asıl hatayı değiştirmez.
            ex.Data[NotesKey] = await EdmSeriesAdvisor.NotesAsync(client.GetInvoiceSerialsAsync, eArchive, invoiceDate, DateTime.Today, series);
            throw;
        }
        var rc = resp?.REQUEST_RETURN?.RETURN_CODE;
        if (rc != 0) throw new InvalidOperationException($"EDM taslak yükleme başarısız: RETURN_CODE={rc} {resp?.REQUEST_RETURN?.WARNINGS}");
        var edmNo = resp?.INVOICE?.FirstOrDefault()?.ID is { Length: > 0 } no ? no : null;
        if (series is not null && edmNo is not null && !edmNo.StartsWith(series, StringComparison.OrdinalIgnoreCase))
            warnings.Add($"EDM istenen {series} serisini kullanmadı (verilen numara {edmNo}); tarih sırasını EDM portalında kontrol edin.");

        var written = false;
        if (writeBack && edmNo is not null)
        {
            var erpNo = ((string?)f["FATURA_NO"])?.Trim() ?? "";
            // Taslak: WOLVOX'un WEB (TASLAK_DURUMU=1) gönderimindeki değerler
            var wb = await new EBelgeStatusWriter(db.Options).MarkSentAsync(invoiceId, erpNo,
                new EBelgeSentStatus(edmNo, uuid, DateTime.Now, "SUCCEED", -100), ct);
            warnings.AddRange(wb.Warnings);
            written = true;
        }
        else if (writeBack)
            warnings.Add("EDM numara vermedi; WOLVOX'a geri yazılmadı.");
        return new Outcome(uuid, edmNo, written, ubl.Profile, warnings, xmlPath);
    }

    /// <summary>WOLVOX kaydından UBL (DVZ_KUR: döviz kartındaki her para birimi için fatura anındaki kur).</summary>
    public async Task<(UblInvoice Ubl, XDocument Doc)> BuildAsync(GoldenInvoiceReader.GoldenInvoice src, Guid? uuid,
        UblInternetSale? internetSale, CancellationToken ct = default, string? id = "")
    {
        var f = src.Tables["FATURA"][0];
        var at = (DateTime)f["TARIHI"]!;
        var reader = new WolvoxWriteContextReader(db);
        // Faturanın kendi kuru (FATURA_KUR) varsa o: entegrasyonun yazdığı kur ya fatura anındaki DOVIZ_HAREKET ya da kullanıcının
        // elle girdiği kur (WOLVOX kuru eskiyken). Diğer semboller için fatura anındaki DOVIZ_HAREKET.
        var own = src.Tables.GetValueOrDefault("FATURA_KUR") ?? new List<Dictionary<string, object?>>();
        var rates = new List<(string, decimal)>();
        foreach (var sym in await reader.ReadCurrencySymbolsAsync(ct))
        {
            var k = own.FirstOrDefault(r => (r.GetValueOrDefault("DOVIZ_BIRIMI") as string)?.Trim() == sym
                                            && Convert.ToDecimal(r.GetValueOrDefault("DOVIZ_SATIS") ?? 0m, System.Globalization.CultureInfo.InvariantCulture) > 0);
            if (k is not null) rates.Add((sym, Convert.ToDecimal(k["DOVIZ_SATIS"], System.Globalization.CultureInfo.InvariantCulture)));
            else if (await reader.ReadRateAsync(sym, at, ct) is { } r) rates.Add((sym, r.Sell));
        }
        var profileGuess = Convert.ToInt32(f["EFATURA_TURU"] ?? 0) == 2 ? UblProfile.EArsivFatura : UblProfile.TemelFatura;
        var xsltPath = EdmLocalConfig.XsltPath(root, profileGuess);
        var ubl = UblFromWolvox.Build(src, new UblFromWolvox.Options(
            EdmLocalConfig.LoadSupplier(root),
            File.Exists(xsltPath) ? await File.ReadAllBytesAsync(xsltPath, ct) : null,
            rates, Id: id, Uuid: uuid, InternetSale: internetSale,
            Kamu: UblFromWolvox.IsKamu(f) ? await ReadKamuAsync(reader, f, ct) : null,
            CustomerCard: await reader.ReadCustomerAsync(Convert.ToInt64(f["BLCRKODU"]), ct)));
        return (ubl, UblWriter.Write(ubl));
    }

    /// <summary>KAMU: alıcı kurum harcama birimi VKN'sinin cari kartından, IBAN git dışı config/edm-kamu.local.json'dan.</summary>
    private async Task<UblKamu> ReadKamuAsync(WolvoxWriteContextReader reader, Dictionary<string, object?> f, CancellationToken ct)
    {
        var account = EdmLocalConfig.LoadKamuAccount(root)
            ?? throw new InvalidOperationException(
                "KAMU faturası: firma IBAN'ı yapılandırılmamış (config/edm-kamu.local.json). " +
                "WOLVOX'un gönderdiği bir KAMU faturasından çıkarın: edm-extract-config <KAMU referans.xml> --kamu");
        var vkn = ((string)f["EFATURA_HBIRIMI_VERGINO"]!).Trim();
        var (name, district, city) = await reader.ReadSpendingUnitAsync(vkn, Convert.ToInt64(f["BLCRKODU"]), ct);
        return new UblKamu(vkn, name, district, city, account);
    }
}
