using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;

namespace Wolvox.Invoice.Api.Print;

/// <summary>
/// Teklif ve Sipariş için TEK ortak A4 (dikey) çıktı şablonu — e-fatura düzenine benzer: üstte logo + firma bilgileri ve belge başlığı / numarası / tarihler, "SAYIN" müşteri bloğu,
/// kalemler tablosu (her sayfada başlık tekrarı, satırlar sayfa sonunda bölünmez), sağda toplamlar (oran bazında KDV kırılımı), yazıyla tutar, notlar / koşullar, imza-kaşe alanı,
/// her sayfada "Sayfa x/y". Yazdır ve PDF İndir AYNI dosyayı kullanır (birebir aynı görünüm). Teklif / Sipariş farkı yalnızca <see cref="DocumentPrintKind"/> ile başlık ve alan etiketleridir.
/// Firma bilgisinde boş alan çıktıda hiç gösterilmez (boş satır kalmaz). Motor: PDFsharp / MigraDoc (MIT; sürüm sabit) + gömülü Noto Sans.
/// </summary>
public static class DocumentPrintTemplate
{
    private static readonly object RenderLock = new();   // PDFsharp yazı tipi önbelleği ortak: render'lar sıraya girer (çıktı seyrek ve hızlı)

    private static readonly Color Ink = new(30, 41, 59);
    private static readonly Color Muted = new(100, 116, 139);
    private static readonly Color Rule = new(203, 213, 225);
    private static readonly Color Accent = new(22, 101, 52);
    private static readonly Color AccentSoft = new(232, 243, 236);
    private static readonly Color Panel = new(246, 248, 250);

    // sayfa: A4, kenar boşlukları 10 mm → 190 mm kullanılabilir genişlik
    private const double PageContent = 190;

    private static string Title(DocumentPrintKind k) => k == DocumentPrintKind.Quote ? "TEKLİF" : "SİPARİŞ";

    /// <summary>PDF baytları. Hata olursa istisna fırlatır (çağıran Türkçe mesaja çevirir).</summary>
    public static byte[] Render(DocumentPrintModel model)
    {
        PdfFonts.EnsureRegistered();
        lock (RenderLock)
        {
            var doc = Build(model);
            var renderer = new PdfDocumentRenderer { Document = doc };
            renderer.RenderDocument();
            using var ms = new MemoryStream();
            renderer.PdfDocument.Save(ms, false);
            return ms.ToArray();
        }
    }

    // ---------- küçük yardımcılar ----------

    private static bool Has(string? s) => !string.IsNullOrWhiteSpace(s);

    private static IEnumerable<string> TextLines(string? s) =>
        (s ?? "").Replace("\r", "").Split('\n').Select(l => l.Trim()).Where(l => l.Length > 0);

    /// <summary>Boşluksuz çok uzun sözcüklerin hücreyi taşırmaması için araya görünmez kırılma noktası (U+200B) koyar.</summary>
    private static string Breakable(string s)
    {
        if (s.Length < 28) return s;
        var parts = s.Split(' ').Select(w => w.Length <= 24 ? w : string.Join('​', Enumerable.Range(0, (w.Length + 23) / 24).Select(i => w.Substring(i * 24, Math.Min(24, w.Length - i * 24)))));
        return string.Join(' ', parts);
    }

    private static Paragraph Text(Cell cell, string text, double size, bool bold = false, Color? color = null, ParagraphAlignment align = ParagraphAlignment.Left, double spaceAfter = 0)
    {
        var p = cell.AddParagraph();
        p.Format.Alignment = align;
        p.Format.SpaceAfter = Unit.FromMillimeter(spaceAfter);
        var t = p.AddFormattedText(Breakable(text), bold ? TextFormat.Bold : TextFormat.NotBold);
        t.Size = size;
        t.Color = color ?? Ink;
        return p;
    }

    private static void Multi(Cell cell, string? text, double size, bool bold = false, Color? color = null, ParagraphAlignment align = ParagraphAlignment.Left)
    {
        foreach (var line in TextLines(text)) Text(cell, line, size, bold, color, align);
    }

    private static void SetBorders(Cell c, Color color, double width, bool top = false, bool bottom = false, bool left = false, bool right = false)
    {
        if (top) { c.Borders.Top.Color = color; c.Borders.Top.Width = width; }
        if (bottom) { c.Borders.Bottom.Color = color; c.Borders.Bottom.Width = width; }
        if (left) { c.Borders.Left.Color = color; c.Borders.Left.Width = width; }
        if (right) { c.Borders.Right.Color = color; c.Borders.Right.Width = width; }
    }

    /// <summary>Bloklar arası boşluk: 1 punto yüksekliğinde paragraf (boş 8 puntoluk paragraf ~3 mm fazladan yer kaplar).</summary>
    private static void Spacer(Section s, double mm)
    {
        var p = s.AddParagraph();
        p.Format.Font.Size = 1;
        p.Format.SpaceAfter = Unit.FromMillimeter(mm);
    }

    private static Table NewTable(Section s, params double[] widthsMm)
    {
        var t = s.AddTable();
        t.Borders.Visible = false;
        t.Format.Font.Name = PdfFonts.Family;
        foreach (var w in widthsMm) t.AddColumn(Unit.FromMillimeter(w));
        return t;
    }

    // ---------- belge ----------

    public static Document Build(DocumentPrintModel m)
    {
        var doc = new Document();
        doc.Info.Title = $"{(m.Kind == DocumentPrintKind.Quote ? "Teklif" : "Sipariş")} {m.No}";
        doc.Info.Author = m.Company.TradeName ?? "";
        doc.Info.Subject = $"{m.Customer.Name}";
        doc.Info.Keywords = "Kolay Fatura";

        var normal = doc.Styles[StyleNames.Normal]!;
        normal.Font.Name = PdfFonts.Family;
        normal.Font.Size = 8;
        normal.Font.Color = Ink;
        normal.ParagraphFormat.SpaceAfter = 0;
        normal.ParagraphFormat.SpaceBefore = 0;

        var section = doc.AddSection();
        var ps = section.PageSetup;
        ps.PageFormat = PageFormat.A4;
        ps.Orientation = Orientation.Portrait;
        ps.LeftMargin = ps.RightMargin = Unit.FromMillimeter(10);
        ps.TopMargin = Unit.FromMillimeter(10);
        ps.BottomMargin = Unit.FromMillimeter(18);
        ps.FooterDistance = Unit.FromMillimeter(8);
        ps.HeaderDistance = Unit.FromMillimeter(6);
        ps.DifferentFirstPageHeaderFooter = true;   // ilk sayfada büyük başlık bloğu; sonrakilerde küçük koşu başlığı

        AddRunningHeader(section, m);
        AddFooters(section, m);
        AddTopBlock(section, m);
        AddCustomer(section, m);
        AddItems(section, m);
        AddSummary(section, m);
        AddTerms(section, m);
        AddSignatures(section, m);
        return doc;
    }

    private static void AddRunningHeader(Section section, DocumentPrintModel m)
    {
        var p = section.Headers.Primary.AddParagraph();
        p.Format.Font.Size = 7.5;
        p.Format.Font.Color = Muted;
        p.Format.Borders.Bottom.Color = Rule;
        p.Format.Borders.Bottom.Width = 0.5;
        p.Format.SpaceAfter = Unit.FromMillimeter(2);
        p.AddText($"{Title(m.Kind)} {m.No}  ·  {m.Customer.Name}");
    }

    private static void AddFooters(Section section, DocumentPrintModel m)
    {
        foreach (var footer in new[] { section.Footers.FirstPage, section.Footers.Primary })
        {
            var p = footer.AddParagraph();
            p.Format.Font.Size = 7.5;
            p.Format.Font.Color = Muted;
            p.Format.Borders.Top.Color = Rule;
            p.Format.Borders.Top.Width = 0.5;
            p.Format.TabStops.AddTabStop(Unit.FromMillimeter(PageContent), TabAlignment.Right);
            p.AddText(Has(m.Company.TradeName) ? $"{m.Company.TradeName}  ·  {m.No}" : m.No);
            p.AddTab();
            p.AddText("Sayfa ");
            p.AddPageField();
            p.AddText("/");
            p.AddNumPagesField();
        }
    }

    /// <summary>Üst blok: sol logo + firma bilgileri; sağ belge başlığı, numarası ve tarihleri.</summary>
    private static void AddTopBlock(Section section, DocumentPrintModel m)
    {
        var c = m.Company;
        var t = NewTable(section, 112, 78);
        var row = t.AddRow();
        row.VerticalAlignment = VerticalAlignment.Top;
        var left = row.Cells[0];
        var right = row.Cells[1];
        left.Borders.Bottom.Color = Accent;
        left.Borders.Bottom.Width = 1;
        right.Borders.Bottom.Color = Accent;
        right.Borders.Bottom.Width = 1;
        left.Format.SpaceAfter = Unit.FromMillimeter(2);

        // --- logo ---
        if (c.Logo is { Length: > 0 } logo && PdfFonts.ProbeImage(logo) is { } size && size.Width > 0 && size.Height > 0)
        {
            var img = left.AddImage("base64:" + Convert.ToBase64String(logo));
            img.LockAspectRatio = true;
            // en çok 55 × 20 mm kutuya sığdır
            var ratio = (double)size.Width / size.Height;
            if (ratio >= 55.0 / 20.0) img.Width = Unit.FromMillimeter(55); else img.Height = Unit.FromMillimeter(20);
            left.AddParagraph().Format.SpaceAfter = Unit.FromMillimeter(1.5);
        }

        // --- firma ---
        if (Has(c.TradeName)) Text(left, c.TradeName!, 11, bold: true, spaceAfter: 0.8);
        Multi(left, c.Address, 8);
        var contact = new[] { Has(c.Phone) ? $"Tel: {c.Phone!.Trim()}" : null, Has(c.Email) ? $"E-posta: {c.Email!.Trim()}" : null, Has(c.Website) ? $"Web: {c.Website!.Trim()}" : null }.Where(x => x is not null);
        if (contact.Any()) Text(left, string.Join("  ·  ", contact!), 8);
        var tax = new[] { Has(c.TaxOffice) ? $"Vergi Dairesi: {c.TaxOffice!.Trim()}" : null, Has(c.TaxNumber) ? $"VKN: {c.TaxNumber!.Trim()}" : null, Has(c.Mersis) ? $"MERSİS: {c.Mersis!.Trim()}" : null }.Where(x => x is not null);
        if (tax.Any()) Text(left, string.Join("  ·  ", tax!), 8);
        if (Has(c.BankInfo))
        {
            Text(left, "Banka Bilgileri", 7.5, bold: true, color: Muted).Format.SpaceBefore = Unit.FromMillimeter(1.2);
            Multi(left, c.BankInfo, 7.5);
        }

        // --- başlık + tarihler ---
        Text(right, Title(m.Kind), 22, bold: true, color: Accent, align: ParagraphAlignment.Right, spaceAfter: 1.5);
        void Meta(string label, string value)
        {
            var p = right.AddParagraph();
            p.Format.Alignment = ParagraphAlignment.Left;   // sağa hizalı paragrafta sekme durağı çalışmaz: etiket solda, değer sağ durakta
            p.Format.TabStops.AddTabStop(Unit.FromMillimeter(75), TabAlignment.Right);
            p.Format.SpaceAfter = Unit.FromMillimeter(0.6);
            var l = p.AddFormattedText(label, TextFormat.NotBold); l.Size = 8; l.Color = Muted;
            p.AddTab();
            var v = p.AddFormattedText(value, TextFormat.Bold); v.Size = 8.5; v.Color = Ink;
        }
        Meta("Belge No", m.No);
        Meta("Düzenleme Tarihi", PrintFormat.Date(m.Date));
        if (m.SecondDate is { } d) Meta(m.Kind == DocumentPrintKind.Quote ? "Geçerlilik Tarihi" : "Teslim Tarihi", PrintFormat.Date(d));
        Meta("Para Birimi", PrintFormat.CurrencyName(m.Currency));

        Spacer(section, 3);
    }

    private static void AddCustomer(Section section, DocumentPrintModel m)
    {
        var cu = m.Customer;
        var t = NewTable(section, PageContent);
        t.LeftPadding = t.RightPadding = Unit.FromMillimeter(3);
        t.TopPadding = Unit.FromMillimeter(2); t.BottomPadding = Unit.FromMillimeter(2);
        var cell = t.AddRow().Cells[0];
        cell.Shading.Color = Panel;
        SetBorders(cell, Rule, 0.5, top: true, bottom: true, left: true, right: true);
        Text(cell, "SAYIN", 7, bold: true, color: Muted, spaceAfter: 0.5);
        Text(cell, cu.Name, 10, bold: true, spaceAfter: 0.8);
        Multi(cell, cu.Address, 8);
        var tax = new[] { Has(cu.TaxOffice) ? $"Vergi Dairesi: {cu.TaxOffice!.Trim()}" : null, Has(cu.TaxNumber) ? $"VKN / TCKN: {cu.TaxNumber!.Trim()}" : null }.Where(x => x is not null);
        if (tax.Any()) Text(cell, string.Join("  ·  ", tax!), 8);
        var contact = new[] { Has(cu.Phone) ? $"Tel: {cu.Phone!.Trim()}" : null, Has(cu.Email) ? $"E-posta: {cu.Email!.Trim()}" : null }.Where(x => x is not null);
        if (contact.Any()) Text(cell, string.Join("  ·  ", contact!), 8);
        Spacer(section, 3);
    }

    /// <summary>Kalemler: Sıra, Kod, Açıklama, Miktar, Birim, Birim Fiyat, İskonto (%/tutar), KDV Oranı, KDV Tutarı, Satır Toplamı. Başlık satırı her sayfada tekrarlanır.</summary>
    private static void AddItems(Section section, DocumentPrintModel m)
    {
        var sym = PrintFormat.Symbol(m.Currency);
        double[] w = [8, 21, 49, 14, 11, 21, 19, 11, 16, 20];   // toplam 190 mm
        var t = section.AddTable();
        t.Format.Font.Name = PdfFonts.Family;
        t.Format.Font.Size = 7.5;
        t.Borders.Color = Rule;
        t.Borders.Width = 0.4;
        t.Rows.LeftIndent = 0;
        t.LeftPadding = t.RightPadding = Unit.FromMillimeter(1.2);
        t.TopPadding = t.BottomPadding = Unit.FromMillimeter(1.1);
        foreach (var x in w) t.AddColumn(Unit.FromMillimeter(x));

        string[] heads = ["Sıra", "Ürün / Hizmet Kodu", "Açıklama", "Miktar", "Birim", $"Birim Fiyat ({sym})", "İskonto (%/Tutar)", "KDV Oranı", $"KDV Tutarı ({sym})", $"Satır Toplamı ({sym})"];
        var hr = t.AddRow();
        hr.HeadingFormat = true;   // her sayfada tekrar
        hr.Shading.Color = AccentSoft;
        hr.VerticalAlignment = VerticalAlignment.Center;
        for (var i = 0; i < heads.Length; i++)
        {
            var p = hr.Cells[i].AddParagraph();
            p.Format.Alignment = i is 2 ? ParagraphAlignment.Left : ParagraphAlignment.Center;
            var f = p.AddFormattedText(heads[i], TextFormat.Bold); f.Size = 7; f.Color = Accent;
        }

        foreach (var l in m.Lines)
        {
            var r = t.AddRow();
            r.VerticalAlignment = VerticalAlignment.Top;
            void Cellf(int i, string s, ParagraphAlignment a, bool bold = false, Color? color = null)
            {
                var p = r.Cells[i].AddParagraph();
                p.Format.Alignment = a;
                var f = p.AddFormattedText(Breakable(s), bold ? TextFormat.Bold : TextFormat.NotBold);
                f.Color = color ?? Ink;
            }
            Cellf(0, l.No.ToString(), ParagraphAlignment.Center);
            Cellf(1, l.Code ?? "", ParagraphAlignment.Left);
            Cellf(2, l.Description, ParagraphAlignment.Left);
            Cellf(3, PrintFormat.Qty(l.Quantity), ParagraphAlignment.Right);
            Cellf(4, l.Unit ?? "", ParagraphAlignment.Center);
            Cellf(5, PrintFormat.Price(l.UnitPrice), ParagraphAlignment.Right);
            if (l.DiscountRate > 0)
            {
                Cellf(6, PrintFormat.Percent(l.DiscountRate), ParagraphAlignment.Right);
                Cellf(6, "-" + PrintFormat.Money(l.DiscountAmount), ParagraphAlignment.Right, color: Muted);
            }
            else Cellf(6, "–", ParagraphAlignment.Center, color: Muted);
            Cellf(7, PrintFormat.Percent(l.VatRate), ParagraphAlignment.Center);
            Cellf(8, PrintFormat.Money(l.VatAmount), ParagraphAlignment.Right);
            Cellf(9, PrintFormat.Money(l.LineTotal), ParagraphAlignment.Right, bold: true);
        }
        var note = section.AddParagraph("Birim fiyatlar ve satır toplamları KDV hariçtir; iskonto satır tutarına uygulanmıştır.");
        note.Format.Font.Size = 6.5;
        note.Format.Font.Color = Muted;
        note.Format.SpaceBefore = Unit.FromMillimeter(1);
        note.Format.SpaceAfter = Unit.FromMillimeter(2);
    }

    /// <summary>Sağda toplamlar (ara toplam, iskonto, matrah, oran bazında KDV, genel toplam, para birimi); solda yazıyla tutar. Blok bir bütün olarak aynı sayfada kalır.</summary>
    private static void AddSummary(Section section, DocumentPrintModel m)
    {
        var sym = PrintFormat.Symbol(m.Currency);
        var tt = m.Totals;
        var t = NewTable(section, 98, 50, 42);
        t.LeftPadding = t.RightPadding = Unit.FromMillimeter(1.8);
        t.TopPadding = t.BottomPadding = Unit.FromMillimeter(0.8);

        var rows = new List<(string Label, string Value, bool Bold, bool Grand)>();
        rows.Add(("Ara Toplam (KDV hariç)", $"{PrintFormat.Money(tt.Subtotal)} {sym}", false, false));
        if (tt.Discount > 0) rows.Add(("Toplam İskonto", $"-{PrintFormat.Money(tt.Discount)} {sym}", false, false));
        rows.Add(("KDV Matrahı Toplamı", $"{PrintFormat.Money(tt.NetBase)} {sym}", false, false));
        foreach (var g in tt.VatGroups)
        {
            rows.Add(($"{PrintFormat.Percent(g.Rate)} KDV Matrahı", $"{PrintFormat.Money(g.Base)} {sym}", false, false));
            rows.Add(($"{PrintFormat.Percent(g.Rate)} KDV", $"{PrintFormat.Money(g.Vat)} {sym}", false, false));
        }
        rows.Add(("Toplam KDV", $"{PrintFormat.Money(tt.Vat)} {sym}", true, false));
        rows.Add(("GENEL TOPLAM", $"{PrintFormat.Money(tt.Grand)} {sym}", true, true));

        for (var i = 0; i < rows.Count; i++)
        {
            var (label, value, bold, grand) = rows[i];
            var r = t.AddRow();
            r.KeepWith = rows.Count - 1 - i;   // blok bölünmesin
            r.VerticalAlignment = VerticalAlignment.Center;
            var lc = r.Cells[1];
            var vc = r.Cells[2];
            if (grand) { lc.Shading.Color = AccentSoft; vc.Shading.Color = AccentSoft; }
            SetBorders(lc, Rule, 0.4, bottom: true);
            SetBorders(vc, Rule, 0.4, bottom: true);
            Text(lc, label, grand ? 9 : 8, bold: bold, color: grand ? Accent : Ink);
            Text(vc, value, grand ? 10 : 8.5, bold: bold, color: grand ? Accent : Ink, align: ParagraphAlignment.Right);
        }
        // sol: yazıyla tutar (satırların tamamına yayılır)
        var words = t.Rows[0].Cells[0];
        words.MergeDown = rows.Count - 1;
        words.VerticalAlignment = VerticalAlignment.Top;
        Text(words, "Yazıyla Tutar", 7, bold: true, color: Muted, spaceAfter: 0.8);
        Text(words, Wolvox.Invoice.Edm.Ubl.TurkishAmountInWords.Sentence(tt.Grand, m.Currency), 8, bold: true);
        Spacer(section, 3);
    }

    /// <summary>Notlar ve koşullar: belge notu, ödeme / teslimat koşulları, teklif geçerlilik şartları. Boş olanlar hiç gösterilmez.</summary>
    private static void AddTerms(Section section, DocumentPrintModel m)
    {
        var blocks = new List<(string Title, string Text)>();
        if (Has(m.Note)) blocks.Add(("Notlar", m.Note!.Trim()));
        if (Has(m.Company.PaymentTerms)) blocks.Add(("Ödeme Koşulları", m.Company.PaymentTerms!.Trim()));
        if (Has(m.Company.DeliveryTerms)) blocks.Add(("Teslimat Koşulları", m.Company.DeliveryTerms!.Trim()));
        if (m.Kind == DocumentPrintKind.Quote)
        {
            var validity = new List<string>();
            if (m.SecondDate is { } until) validity.Add($"Bu teklif {PrintFormat.Date(until)} tarihine kadar geçerlidir.");
            if (Has(m.Company.ValidityTerms)) validity.Add(m.Company.ValidityTerms!.Trim());
            if (validity.Count > 0) blocks.Add(("Teklif Geçerlilik Şartları", string.Join("\n", validity)));
        }
        if (blocks.Count == 0) return;
        var t = NewTable(section, 40, 150);
        t.LeftPadding = t.RightPadding = Unit.FromMillimeter(1.8);
        t.TopPadding = t.BottomPadding = Unit.FromMillimeter(1.2);
        for (var i = 0; i < blocks.Count; i++)
        {
            var r = t.AddRow();
            r.KeepWith = blocks.Count - 1 - i;
            r.VerticalAlignment = VerticalAlignment.Top;
            SetBorders(r.Cells[0], Rule, 0.4, bottom: true);
            SetBorders(r.Cells[1], Rule, 0.4, bottom: true);
            Text(r.Cells[0], blocks[i].Title, 7.5, bold: true, color: Muted);
            Multi(r.Cells[1], blocks[i].Text, 8);
        }
        Spacer(section, 4);
    }

    private static void AddSignatures(Section section, DocumentPrintModel m)
    {
        var (a, b) = m.Kind == DocumentPrintKind.Quote ? ("Teklifi Hazırlayan (Kaşe / İmza)", "Müşteri Onayı (Kaşe / İmza)") : ("Siparişi Alan (Kaşe / İmza)", "Siparişi Veren (Kaşe / İmza)");
        var t = NewTable(section, 92, 6, 92);
        var r = t.AddRow();
        r.HeightRule = RowHeightRule.AtLeast;
        r.Height = Unit.FromMillimeter(24);
        foreach (var i in new[] { 0, 2 })
        {
            var c = r.Cells[i];
            c.VerticalAlignment = VerticalAlignment.Top;
            c.Format.LeftIndent = Unit.FromMillimeter(0);
            SetBorders(c, Rule, 0.5, top: true, bottom: true, left: true, right: true);
            Text(c, i == 0 ? a : b, 7.5, bold: true, color: Muted);
        }
    }
}
