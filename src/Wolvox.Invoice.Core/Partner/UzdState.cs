using System.Text.RegularExpressions;
using Wolvox.Invoice.Core.Idempotency;
using Wolvox.Invoice.Core.Invoice;

namespace Wolvox.Invoice.Core.Partner;

/// <summary>Panele bildirilen durum adları.</summary>
public static class UzdStates
{
    public const string PendingApproval = "pending_approval";
    public const string Processing = "processing";
    public const string Rejected = "rejected";
    public const string Failed = "failed";
    public const string WrittenNoNumber = "written_no_number";

    /// <summary>Resmi numara var ama gönderildiği doğrulanmadı (EDM'de taslak, silinmiş taslak ya da belirsiz).</summary>
    public const string NumberedNotSent = "numbered_not_sent";

    /// <summary>Resmi numara var ve EDM "gönderildi" (ya da alıcı reddetti: gönderilmiş sayılır, uyarıyla).</summary>
    public const string Invoiced = "invoiced";
    public const string Voided = "voided";
}

public static class UzdWolvox
{
    public const string None = "none";
    public const string Present = "present";
    public const string Cancelled = "cancelled";
    public const string Deleted = "deleted";
}

public static class UzdEdm
{
    public const string None = "none";
    public const string Draft = "draft";
    public const string Cancelled = "cancelled";
    public const string NotFound = "not_found";
    public const string Sent = "sent";
    public const string Rejected = "rejected";
    public const string Unknown = "unknown";

    /// <summary>
    /// EDM başlık durumundan sınıf. Yalnız gerçek kayıtlarda görülen değerler tanınır (001/WEB EDM hesabı, 2026-10-13..11-27, salt okunur):
    /// "LOAD - SUCCEED" taslak · "CANCELLED - SUCCEED" iptal / portalda silinmiş · "SEND - SUCCEED" gönderilmiş ·
    /// "ACCEPTED - SUCCEED" ticari faturada alıcı kabulü (gönderilmiş sayılır) · "REJECTED - SUCCEED" alıcı reddi.
    /// Diğer her şey "unknown". Başlıktaki GİB kodu hepsinde -1 geldiği için kullanılmaz.
    /// </summary>
    public static string Classify(IReadOnlyList<string?> statuses)
    {
        if (statuses.Count == 0) return NotFound;
        var all = statuses.Select(s => (s ?? "").Trim().ToUpperInvariant()).ToList();
        if (all.All(s => s == "CANCELLED - SUCCEED")) return Cancelled;
        if (all.All(s => s == "LOAD - SUCCEED")) return Draft;
        if (all.All(s => s is "SEND - SUCCEED" or "ACCEPTED - SUCCEED")) return Sent;
        if (all.All(s => s == "REJECTED - SUCCEED")) return Rejected;
        return Unknown;
    }
}

public static class UzdAlerts
{
    public const string EdmDraftRemovedWolvoxPresent = "EDM_DRAFT_REMOVED_WOLVOX_PRESENT";
    public const string WolvoxRemovedEdmPresent = "WOLVOX_REMOVED_EDM_PRESENT";
    public const string AmountChangedInWolvox = "AMOUNT_CHANGED_IN_WOLVOX";
    public const string NumberChanged = "NUMBER_CHANGED";
    public const string EdmUploadFailed = "EDM_UPLOAD_FAILED";
    public const string EdmRejected = "EDM_REJECTED";
}

/// <summary>Depodaki panel kaydı + son bilinen WOLVOX/EDM bilgisi.</summary>
public sealed record UzdRecord
{
    public required string ExternalId { get; init; }
    public required string Period { get; init; }
    public required long PanelCustomerId { get; init; }
    public required int Sequence { get; init; }
    public required int Revision { get; init; }
    public required string BodyHash { get; init; }
    public required string BodyJson { get; init; }

    /// <summary>processing | accepted | failed</summary>
    public required string Intake { get; init; }
    public string? IntakeErrorCode { get; init; }
    public IReadOnlyList<string> IntakeErrors { get; init; } = Array.Empty<string>();
    public DateTimeOffset IntakeStartedAt { get; init; }
    public IReadOnlyList<string> Warnings { get; init; } = Array.Empty<string>();

    public string? CustomerCode { get; init; }
    public string? CustomerName { get; init; }
    public long? NetKurus { get; init; }
    public long? VatKurus { get; init; }
    public long? GrossKurus { get; init; }
    public decimal? VatRate { get; init; }

    /// <summary>Döviz takipli caride carinin dövizi ("$"): fatura TL, onayda kur zorunlu. Takipsizde null.</summary>
    public string? CurrencySymbol { get; init; }

    /// <summary>Muhasebeci onaya bastı (yazım denenmiş olabilir): bu andan sonra FAILED "yazım aşaması"dır.</summary>
    public DateTimeOffset? ApprovalStartedAt { get; init; }
    public string? ApprovalError { get; init; }
    public DateTimeOffset? RejectedAt { get; init; }
    public string? RejectedBy { get; init; }
    public string? RejectReason { get; init; }

    /// <summary>Daha yeni revizyon kabul edildi: bu kayıt bir daha değerlendirilmez / onaylanmaz.</summary>
    public DateTimeOffset? ClosedAt { get; init; }

    public string? WolvoxState { get; init; }
    public DateTimeOffset? WolvoxCheckedAt { get; init; }
    public bool WolvoxCheckFailed { get; init; }
    public string? WolvoxEInvoiceNo { get; init; }
    public string? WolvoxEInvoiceGuid { get; init; }
    public DateOnly? InvoiceDate { get; init; }
    public long? InvoiceNetKurus { get; init; }
    public long? InvoiceGrossKurus { get; init; }

    public string? EdmState { get; init; }
    public string? EdmRaw { get; init; }
    public DateTimeOffset? EdmCheckedAt { get; init; }
    public bool EdmCheckFailed { get; init; }

    public string? FirstOfficialNo { get; init; }
    public DateTimeOffset CreatedAt { get; init; }

    /// <summary>Son hesaplanan ödeme durumu (hiç hesaplanmadıysa null).</summary>
    public UzdPayment? Payment { get; init; }
    public DateTimeOffset? PaymentCheckedAt { get; init; }
    public bool PaymentCheckFailed { get; init; }
}

public sealed record UzdView(
    string State, string? FailureStage, bool Releasable, string? OfficialNo, string WolvoxState, string EdmState, IReadOnlyList<string> Alerts,
    bool CustomerPending = false);

/// <summary>Durum ve "serbest" kuralı (sözleşme 5.1). Kaydedilmez, her seferinde türetilir.</summary>
public static partial class UzdStatus
{
    public const string StageIntake = "intake";
    public const string StageWrite = "write";

    [GeneratedRegex(@"^[A-Z0-9]{3}\d{13}$", RegexOptions.CultureInvariant)]
    private static partial Regex OfficialNoPattern();

    public static bool IsOfficialNo(string? no) => no is not null && OfficialNoPattern().IsMatch(no.Trim());

    public static UzdView Derive(UzdRecord p, SubmissionRecord? s, DateTimeOffset now)
    {
        var written = s?.WolvoxInvoiceId is not null;
        if (!written)
        {
            if (p.RejectedAt is not null) return Plain(UzdStates.Rejected, null, true);
            // Daha yeni revizyonla kapatılan kayıt bir daha fatura olamaz
            if (p.ClosedAt is not null) return Plain(UzdStates.Failed, StageIntake, true);
            // Cari bekleyen kayıt serbest DEĞİL: cari açılınca aynı kayıt onaya düşer; vazgeçilecekse Mila'da reddedilir
            if (UzdContract.IsCustomerPending(p)) return Plain(UzdStates.Failed, StageIntake, false) with { CustomerPending = true };
            if (p.Intake == "failed") return Plain(UzdStates.Failed, StageIntake, true);
            if (p.Intake == "processing")
                return now - p.IntakeStartedAt > UzdContract.IntakeStaleAfter
                    ? Plain(UzdStates.Failed, StageIntake, true)
                    : Plain(UzdStates.Processing, null, false);
            return s?.Status switch
            {
                InvoiceStatus.ApprovalRequired or InvoiceStatus.Ready => Plain(UzdStates.PendingApproval, null, false),
                // Yazım denendi ve başarısız: sonucu kesin bilinemeyebilir, insan kararı olmadan serbest değil
                InvoiceStatus.Failed => Plain(UzdStates.Failed, StageWrite, false),
                _ => Plain(UzdStates.Processing, null, false),
            };
        }

        var wolvox = p.WolvoxState ?? UzdWolvox.Present;   // hiç sorulamadıysa yazdığımız hali
        var uploaded = s!.EdmUuid is not null || !string.IsNullOrWhiteSpace(p.WolvoxEInvoiceGuid);
        var edm = !uploaded ? UzdEdm.None : p.EdmState ?? UzdEdm.Unknown;
        var official = new[] { s.EdmInvoiceNo, p.WolvoxEInvoiceNo }.Select(n => n?.Trim()).FirstOrDefault(IsOfficialNo);
        var alerts = new List<string>();

        if (wolvox is UzdWolvox.Deleted or UzdWolvox.Cancelled)
        {
            var edmGone = !uploaded || (p.EdmState is UzdEdm.Cancelled or UzdEdm.NotFound && p.EdmCheckedAt is not null);
            var releasable = edmGone && !p.WolvoxCheckFailed && !(uploaded && p.EdmCheckFailed);
            if (uploaded && !edmGone) alerts.Add(UzdAlerts.WolvoxRemovedEdmPresent);
            return new UzdView(UzdStates.Voided, null, releasable, official, wolvox, edm, alerts);
        }

        if (uploaded && edm is UzdEdm.Cancelled or UzdEdm.NotFound) alerts.Add(UzdAlerts.EdmDraftRemovedWolvoxPresent);
        if (p.InvoiceNetKurus is { } net && p.NetKurus is { } sent && net != sent) alerts.Add(UzdAlerts.AmountChangedInWolvox);
        if (p.FirstOfficialNo is { } first && official is not null && first != official) alerts.Add(UzdAlerts.NumberChanged);
        if (official is null && s.Status == InvoiceStatus.EInvoicePending && s.ErrorCode == "EDM_ERROR") alerts.Add(UzdAlerts.EdmUploadFailed);
        if (edm == UzdEdm.Rejected) alerts.Add(UzdAlerts.EdmRejected);
        // "Faturalandı" yalnız gönderim EDM'den doğrulanınca (kullanıcı kararı 2026-11-27): numaralı taslak henüz fatura değil
        var state = official is null ? UzdStates.WrittenNoNumber
            : edm is UzdEdm.Sent or UzdEdm.Rejected ? UzdStates.Invoiced
            : UzdStates.NumberedNotSent;
        return new UzdView(state, null, false, official, wolvox, edm, alerts);
    }

    private static UzdView Plain(string state, string? stage, bool releasable) =>
        new(state, stage, releasable, null, UzdWolvox.None, UzdEdm.None, Array.Empty<string>());
}
