using MigraDoc.DocumentObjectModel;
using MigraDoc.DocumentObjectModel.Tables;
using MigraDoc.Rendering;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Production;

namespace Wolvox.Invoice.Api.Print;

/// <summary>
/// Barkodlu A4 üretim iş emri (atölye çıktısı): firma + emir bilgileri + emir barkodu (Code 128), operasyon tablosu (sıra, operasyon, iş merkezi, plan süre, her satırda
/// operasyon barkodu, operatör / başla / bitir / onay alanları), imza alanı, çıktı zamanı + yetkilisi. Kurumsal tasarım (fiziksel formun mantığı; birebir kopya değil).
/// Barkodlar yalnızca opak emir / operasyon numarası taşır (kişisel veri, fiyat yok). Motor ve yazı tipi <see cref="DocumentPrintTemplate"/> ile aynı (Noto Sans gömülü).
/// </summary>
public static class ShopOrderPrintTemplate
{
    private static readonly object RenderLock = new();
    private static readonly Color Ink = new(30, 41, 59), Muted = new(100, 116, 139), Rule = new(203, 213, 225), Accent = new(22, 101, 52), Panel = new(246, 248, 250);

    public sealed record Model(string CompanyName, SfOrder Order, IReadOnlyList<SfOp> Ops, DateTimeOffset PrintedAt, string PrintedBy);

    /// <summary>Operasyon barkodu: "UE-2026-0001/10" (emir no + "/" + sıra).</summary>
    public static string OpCode(string orderNo, int seq) => $"{orderNo}/{seq}";

    public static byte[] Render(Model m)
    {
        PdfFonts.EnsureRegistered();
        lock (RenderLock)
        {
            var doc = Build(m);
            var renderer = new PdfDocumentRenderer { Document = doc };
            renderer.RenderDocument();
            using var ms = new MemoryStream();
            renderer.PdfDocument.Save(ms, false);
            return ms.ToArray();
        }
    }

    private static string Img(string code, int scale, int height) => "base64:" + Convert.ToBase64String(Code128.Png(code, scale, height));

    private static void Txt(Cell c, string text, double size, bool bold = false, Color? color = null, ParagraphAlignment align = ParagraphAlignment.Left)
    {
        var p = c.AddParagraph();
        p.Format.Alignment = align;
        var t = p.AddFormattedText(text, bold ? TextFormat.Bold : TextFormat.NotBold);
        t.Size = size; t.Color = color ?? Ink;
    }

    private static Document Build(Model m)
    {
        var o = m.Order;
        var doc = new Document { Info = { Title = $"Üretim İş Emri {o.No}", Author = m.CompanyName } };
        var st = doc.Styles[StyleNames.Normal]!;
        st.Font.Name = PdfFonts.Family; st.Font.Size = 9; st.Font.Color = Ink;
        var sec = doc.AddSection();
        sec.PageSetup.PageFormat = PageFormat.A4; sec.PageSetup.Orientation = Orientation.Portrait;
        sec.PageSetup.LeftMargin = sec.PageSetup.RightMargin = Unit.FromMillimeter(10);
        sec.PageSetup.TopMargin = Unit.FromMillimeter(10); sec.PageSetup.BottomMargin = Unit.FromMillimeter(16);

        // alt bilgi: çıktı zamanı + yetkilisi + sayfa
        var fp = sec.Footers.Primary.AddParagraph();
        fp.Format.Alignment = ParagraphAlignment.Left;
        var ft = fp.AddFormattedText($"Çıktı: {m.PrintedAt.ToLocalTime():dd.MM.yyyy HH:mm} · {m.PrintedBy} · {o.No}    Sayfa ", TextFormat.NotBold); ft.Size = 7; ft.Color = Muted;
        fp.AddPageField(); fp.AddText("/"); fp.AddNumPagesField();

        // üst: firma + başlık + emir barkodu
        var head = sec.AddTable(); head.Borders.Width = 0;
        head.AddColumn(Unit.FromMillimeter(110)); head.AddColumn(Unit.FromMillimeter(80));
        var hr = head.AddRow();
        Txt(hr.Cells[0], m.CompanyName, 11, true, Accent);
        Txt(hr.Cells[0], "ÜRETİM İŞ EMRİ", 16, true);
        Txt(hr.Cells[0], o.No, 13, true);
        var bp = hr.Cells[1].AddParagraph(); bp.Format.Alignment = ParagraphAlignment.Right;
        var bi = bp.AddImage(Img(o.No, 2, 44)); bi.Width = Unit.FromMillimeter(70); bi.LockAspectRatio = false; bi.Height = Unit.FromMillimeter(14);
        Txt(hr.Cells[1], o.No, 8, false, Muted, ParagraphAlignment.Right);
        sec.AddParagraph().Format.SpaceAfter = Unit.FromMillimeter(2);

        // bilgi tablosu (boş alan gösterilmez)
        var info = new List<(string, string?)>
        {
            ("Müşteri", o.CustomerName), ("Müşteri sipariş no", o.SalesOrderNo), ("Sipariş tarihi", o.OrderDate?.ToString("dd.MM.yyyy")), ("Termin", o.DueDate?.ToString("dd.MM.yyyy")),
            ("Ürün / iş tanımı", o.ProductName), ("Ürün kodu", o.ProductCode), ("Teknik resim", string.Join(" ", new[] { o.Drawing, o.DrawingRev is { Length: > 0 } rev ? $"(rev. {rev})" : null }.Where(x => !string.IsNullOrWhiteSpace(x)))),
            ("Üst iş emri", o.ParentNo), ("Miktar", $"{o.TargetQty:0.####} {o.Unit}".Trim()),
        };
        var t = sec.AddTable(); t.Borders.Color = Rule; t.Borders.Width = 0.5;
        t.AddColumn(Unit.FromMillimeter(32)); t.AddColumn(Unit.FromMillimeter(63)); t.AddColumn(Unit.FromMillimeter(32)); t.AddColumn(Unit.FromMillimeter(63));
        var shown = info.Where(x => !string.IsNullOrWhiteSpace(x.Item2)).ToList();
        for (var i = 0; i < shown.Count; i += 2)
        {
            var row = t.AddRow();
            for (var k = 0; k < 2; k++)
            {
                var lc = row.Cells[k * 2]; var vc = row.Cells[k * 2 + 1];
                lc.Shading.Color = Panel;
                if (i + k < shown.Count) { Txt(lc, shown[i + k].Item1, 7.5, false, Muted); Txt(vc, shown[i + k].Item2!, 9, true); }
            }
        }
        if (!string.IsNullOrWhiteSpace(o.Note))
        {
            var nr = t.AddRow(); nr.Cells[0].Shading.Color = Panel; Txt(nr.Cells[0], "Açıklama", 7.5, false, Muted);
            nr.Cells[1].MergeRight = 2; Txt(nr.Cells[1], o.Note!, 9);
        }
        sec.AddParagraph().Format.SpaceAfter = Unit.FromMillimeter(3);

        // operasyon tablosu
        var ot = sec.AddTable(); ot.Borders.Color = Rule; ot.Borders.Width = 0.5;
        double[] w = { 10, 34, 26, 16, 44, 20, 20, 20 };
        foreach (var x in w) ot.AddColumn(Unit.FromMillimeter(x));
        var hdr = ot.AddRow(); hdr.HeadingFormat = true; hdr.Shading.Color = Panel;
        string[] heads = { "Sıra", "Operasyon", "İş merkezi", "Plan (dk)", "Barkod", "Operatör", "Başla / Bitir", "Onay" };
        for (var i = 0; i < heads.Length; i++) Txt(hdr.Cells[i], heads[i], 7.5, true, Muted);
        foreach (var op in m.Ops)
        {
            var orow = ot.AddRow(); orow.Height = Unit.FromMillimeter(15); orow.VerticalAlignment = VerticalAlignment.Center;
            Txt(orow.Cells[0], op.Seq.ToString(), 9, true);
            Txt(orow.Cells[1], op.OpType, 9, true);
            Txt(orow.Cells[2], op.WorkCenterName ?? "", 8);
            Txt(orow.Cells[3], op.PlannedMinutes?.ToString() ?? "", 8, false, null, ParagraphAlignment.Right);
            var code = OpCode(o.No, op.Seq);
            var p = orow.Cells[4].AddParagraph();
            var im = p.AddImage(Img(code, 2, 36)); im.Width = Unit.FromMillimeter(40); im.LockAspectRatio = false; im.Height = Unit.FromMillimeter(8);
            Txt(orow.Cells[4], code, 6.5, false, Muted);
        }
        if (m.Ops.Count == 0) { var er = ot.AddRow(); er.Cells[0].MergeRight = 7; Txt(er.Cells[0], "Operasyon rotası tanımlanmamış.", 9, false, Muted); }

        // imza
        sec.AddParagraph().Format.SpaceAfter = Unit.FromMillimeter(8);
        var sg = sec.AddTable(); sg.Borders.Width = 0;
        sg.AddColumn(Unit.FromMillimeter(63)); sg.AddColumn(Unit.FromMillimeter(63)); sg.AddColumn(Unit.FromMillimeter(64));
        var sr = sg.AddRow(); sr.Height = Unit.FromMillimeter(20);
        foreach (var (i, label) in new[] { (0, "Hazırlayan"), (1, "Kalite onayı"), (2, "Teslim alan") })
        {
            sr.Cells[i].Borders.Top.Color = Rule; sr.Cells[i].Borders.Top.Width = 0.5;
            Txt(sr.Cells[i], label, 7.5, false, Muted);
        }
        return doc;
    }
}
