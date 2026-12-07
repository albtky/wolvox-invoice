namespace Wolvox.Invoice.Core.Partner;

/// <summary>Carinin silinmemiş bir hareketi (CARIHR). Debit / Credit TL tutarlarıdır (KPB_BTUT / KPB_ATUT).</summary>
/// <param name="Link">CARIHR.ENTEGRASYON: "FTO_&lt;fatura&gt;" faturanın kendisi, "FTK_&lt;fatura&gt;" kapalı fatura ödemesi.</param>
/// <param name="Currency">null = carinin TL hesabındaki hareket (DOVIZ_HES_ISLE ≠ 1). Döviz hesabındaki harekette
/// CARIHR.DOVIZ_BIRIMI (boş olabilir) ve döviz tutarları CurrencyDebit / CurrencyCredit (DVZ_BTUT / DVZ_ATUT).</param>
public sealed record CariMovement(long Id, DateTime Date, string? Link, decimal Debit, decimal Credit,
    string? Currency = null, decimal CurrencyDebit = 0, decimal CurrencyCredit = 0);

public static class UzdPaymentStates
{
    public const string Paid = "paid";
    public const string Partial = "partial";
    public const string Unpaid = "unpaid";
    public const string Unknown = "unknown";
    public const string NotApplicable = "not_applicable";
}

public static class UzdPaymentBases
{
    /// <summary>Kapalı (peşin) fatura: ödeme faturaya WOLVOX'ta bağlı.</summary>
    public const string ClosedInvoice = "closed_invoice";

    /// <summary>Cari bakiyesi: tahsilatlar en eski borçtan başlayarak düşülür (hesap, WOLVOX'ta bağlantı yok).</summary>
    public const string AccountBalance = "account_balance";

    public const string None = "none";
}

public sealed record UzdPayment(string State, string Basis, long? PaidKurus, long? RemainingKurus)
{
    public static readonly UzdPayment Unknown = new(UzdPaymentStates.Unknown, UzdPaymentBases.None, null, null);
}

/// <summary>
/// Satış faturasının ödeme durumu. WOLVOX tahsilatı faturaya bağlamıyor ("tahsilat yap" da bağlantı yazmıyor, 2026-12-05),
/// bu yüzden: önce kapalı fatura ödemeleri (FTK_) kendi faturasına sayılır, kalan alacaklar en eski borçtan başlayarak düşülür
/// (kullanıcı kararı 2026-12-05). Çek için ayrı kural yoktur: cari hareketinde alacak olarak görünen her tutar sayılır.
/// Carinin TL hesabı ve döviz hesapları ayrıdır (DOVIZ_HES_ISLE; WOLVOX ekran bakiyesiyle doğrulandı, 2026-12-05):
/// fatura hangi hesaba işlendiyse yalnız o hesabın hareketleri, o hesabın biriminde karşılaştırılır.
/// </summary>
public static class UzdPaymentCalculator
{
    private const string InvoicePrefix = "FTO_";
    private const string ClosedPrefix = "FTK_";

    private sealed class Open
    {
        public required long Id;
        public required DateTime Date;
        public required string? Link;
        public decimal Amount;
    }

    /// <param name="ledger">Faturanın carisine ait silinmemiş hareketlerin TAMAMI.</param>
    public static UzdPayment Calculate(long invoiceId, IReadOnlyList<CariMovement> ledger)
    {
        var target = InvoicePrefix + invoiceId;
        var own = ledger.Where(m => Same(m.Link, target) && m.Debit > 0).ToList();
        var totalTl = own.Sum(m => m.Debit);
        // Borç satırı yoksa (cariye işlenmemiş fatura) ya da fatura birden çok hesaba işlenmişse karar verilmez
        if (totalTl <= 0 || own.Select(m => Account(m)).Distinct().Count() > 1) return UzdPayment.Unknown;

        var account = Account(own[0]);
        var foreign = account is not null;
        // Birimi boş döviz hareketi hangi döviz hesabına ait olduğunu söylemez
        if (foreign && ledger.Any(m => Account(m) is { Length: 0 })) return UzdPayment.Unknown;
        // Kapalı fatura ödemesi başka hesaba işlenmişse hesaplanamaz
        var closed = ClosedPrefix + invoiceId;
        if (ledger.Any(m => Same(m.Link, closed) && Account(m) != account)) return UzdPayment.Unknown;

        var total = own.Sum(m => foreign ? m.CurrencyDebit : m.Debit);
        if (total <= 0) return UzdPayment.Unknown;

        var debits = new List<Open>();
        var credits = new List<Open>();
        foreach (var m in ledger.Where(m => Account(m) == account))
        {
            var b = foreign ? m.CurrencyDebit : m.Debit;
            var a = foreign ? m.CurrencyCredit : m.Credit;
            // Eksi tutar karşı yöne sayılır
            var debit = Math.Max(b, 0) + Math.Max(-a, 0);
            var credit = Math.Max(a, 0) + Math.Max(-b, 0);
            if (debit > 0) debits.Add(new Open { Id = m.Id, Date = m.Date, Link = m.Link?.Trim(), Amount = debit });
            if (credit > 0) credits.Add(new Open { Id = m.Id, Date = m.Date, Link = m.Link?.Trim(), Amount = credit });
        }

        // Kapalı faturalar: ödeme yalnız kendi faturasını kapatır (satışta borç FTO_, alışta alacak FTO_)
        Match(debits, credits);
        Match(credits, debits);

        var closedRemaining = debits.Where(d => Same(d.Link, target)).Sum(d => d.Amount);
        if (Kurus(closedRemaining) == 0) return Result(totalTl, total, 0, UzdPaymentBases.ClosedInvoice);

        var pool = credits.Sum(c => c.Amount);
        foreach (var d in debits.OrderBy(d => d.Date).ThenBy(d => d.Id))
        {
            var take = Math.Min(pool, d.Amount);
            d.Amount -= take;
            pool -= take;
        }

        return Result(totalTl, total, debits.Where(d => Same(d.Link, target)).Sum(d => d.Amount), UzdPaymentBases.AccountBalance);
    }

    private static string? Account(CariMovement m) => m.Currency?.Trim();

    private static void Match(List<Open> invoices, List<Open> payments)
    {
        foreach (var invoice in invoices.Where(i => i.Link?.StartsWith(InvoicePrefix, StringComparison.Ordinal) == true))
        {
            var closed = ClosedPrefix + invoice.Link![InvoicePrefix.Length..];
            foreach (var payment in payments.Where(p => Same(p.Link, closed)))
            {
                var take = Math.Min(invoice.Amount, payment.Amount);
                invoice.Amount -= take;
                payment.Amount -= take;
            }
        }
    }

    /// <param name="total">Faturanın hesabın biriminde tutarı; <paramref name="remaining"/> aynı birimde kalan.</param>
    private static UzdPayment Result(decimal totalTl, decimal total, decimal remaining, string basis)
    {
        var totalKurus = Kurus(totalTl);
        // Döviz hesabında kalan, faturanın TL tutarına oranla bildirilir (güncel kur kullanılmaz)
        var remainingKurus = Kurus(remaining) == 0 ? 0
            : total == totalTl ? Kurus(remaining)
            : Kurus(totalTl * remaining / total);
        var state = remainingKurus == 0 ? UzdPaymentStates.Paid
            : remainingKurus >= totalKurus ? UzdPaymentStates.Unpaid
            : UzdPaymentStates.Partial;
        return new UzdPayment(state, basis, totalKurus - remainingKurus, remainingKurus);
    }

    private static bool Same(string? link, string expected) => string.Equals(link?.Trim(), expected, StringComparison.Ordinal);

    private static long Kurus(decimal amount) => UzdContract.Kurus(amount);
}
