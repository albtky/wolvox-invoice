namespace Wolvox.Invoice.Api.Print;

public enum DocumentPrintKind { Quote, Order }

/// <summary>Çıktıdaki firma bloğu. Boş (null / boşluk) alan çıktıda HİÇ gösterilmez (boş satır bırakılmaz).</summary>
public sealed record PrintCompany(
    string? TradeName, string? Address, string? Phone, string? Email, string? Website, string? TaxOffice, string? TaxNumber, string? Mersis,
    string? BankInfo, string? PaymentTerms, string? DeliveryTerms, string? ValidityTerms, byte[]? Logo);

public sealed record PrintCustomer(string Name, string? Address, string? TaxOffice, string? TaxNumber, string? Phone, string? Email);

/// <summary>Bir kalem. Tutarlar belge para biriminde, KDV HARİÇ ve iskonto sonrası (<see cref="LineTotal"/>); birim fiyat KDV hariçtir.</summary>
public sealed record PrintLine(
    int No, string? Code, string Description, decimal Quantity, string? Unit, decimal UnitPrice, decimal DiscountRate, decimal DiscountAmount,
    decimal VatRate, decimal VatAmount, decimal LineTotal);

public sealed record PrintVatGroup(decimal Rate, decimal Base, decimal Vat);

/// <summary><see cref="Subtotal"/> iskonto öncesi KDV hariç toplam; <see cref="NetBase"/> = <see cref="Subtotal"/> − <see cref="Discount"/>; <see cref="Grand"/> = <see cref="NetBase"/> + <see cref="Vat"/>.</summary>
public sealed record PrintTotals(decimal Subtotal, decimal Discount, decimal NetBase, IReadOnlyList<PrintVatGroup> VatGroups, decimal Vat, decimal Grand);

/// <summary>
/// Teklif ve siparişin TEK ortak çıktı modeli (<see cref="DocumentPrintTemplate"/> ikisini de bundan üretir; yalnızca <see cref="Kind"/> başlık / alan etiketlerini değiştirir).
/// <paramref name="SecondDate"/>: tekliflerde geçerlilik, siparişlerde teslim tarihi.
/// </summary>
public sealed record DocumentPrintModel(
    DocumentPrintKind Kind, string No, DateOnly Date, DateOnly? SecondDate, string Currency, PrintCompany Company, PrintCustomer Customer,
    IReadOnlyList<PrintLine> Lines, PrintTotals Totals, string? Note);
