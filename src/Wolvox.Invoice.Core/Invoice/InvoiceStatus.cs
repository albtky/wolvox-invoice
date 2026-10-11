namespace Wolvox.Invoice.Core.Invoice;

/// <summary>SKILL.md durum makinesi.</summary>
public enum InvoiceStatus
{
    Received,
    Validating,
    CustomerCheck,
    StockCheck,
    Ready,
    ApprovalRequired,
    Approved,
    SendingToWolvox,
    Created,
    EInvoicePending,
    Completed,
    Failed,

    /// <summary>WOLVOX'a yazılmadan kaynak sistem tarafından iptal edildi.</summary>
    Cancelled,
}

public static class ErrorCodes
{
    public const string ValidationError = "VALIDATION_ERROR";
    public const string DuplicateRequest = "DUPLICATE_REQUEST";
    public const string CustomerNotFound = "CUSTOMER_NOT_FOUND";
    public const string DuplicateCustomer = "DUPLICATE_CUSTOMER";
    public const string CustomerMismatch = "CUSTOMER_MISMATCH";
    public const string StockNotFound = "STOCK_NOT_FOUND";
    public const string TotalMismatch = "TOTAL_MISMATCH";

    /// <summary>Cari kartının e-belge türü GİB listesi veya sayaçla çelişiyor (onayda tespit edilir).</summary>
    public const string DocumentTypeMismatch = "DOCUMENT_TYPE_MISMATCH";

    /// <summary>Kayıt WOLVOX'a yazılmış / gönderilmiş / iptal edilmiş; revizyon veya iptal yapılamaz.</summary>
    public const string RevisionNotAllowed = "REVISION_NOT_ALLOWED";

    public const string NotFound = "NOT_FOUND";

    /// <summary>Entegrasyonun kendi deposu (SQLite) erişilemiyor.</summary>
    public const string DbUnavailable = "DB_UNAVAILABLE";

    /// <summary>WOLVOX Firebird veritabanı erişilemiyor.</summary>
    public const string WolvoxUnavailable = "WOLVOX_UNAVAILABLE";

    /// <summary>Alış faturası yazımı kapalı (.env WOLVOX_ALLOW_PURCHASE_WRITE=false).</summary>
    public const string PurchaseWriteDisabled = "PURCHASE_WRITE_DISABLED";
}
