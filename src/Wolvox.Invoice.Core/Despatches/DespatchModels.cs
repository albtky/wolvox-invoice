namespace Wolvox.Invoice.Core.Despatches;

/// <summary>e-İrsaliye (sevk irsaliyesi) kayıtları. Irsaliye yalnızca belgedir: WOLVOX'a yazılmaz, stok ve cari hareketi oluşturmaz.</summary>
public static class DespatchStatus
{
    public const string Created = "CREATED";
    public const string EdmPending = "EDM_PENDING";
    public const string Completed = "COMPLETED";
    /// <summary>EDM'de artık bulunmayan (portaldan silinmiş) irsaliye.</summary>
    public const string EdmDeleted = "EDM_DELETED";
    public const string EdmCancelled = "EDM_CANCELLED";
    public const string Imported = "IMPORTED";
    public const string FromEdm = "FROM_EDM";
}

public sealed class DespatchInput
{
    public string? ClientId { get; set; }
    public string? CustomerCode { get; set; }
    public string? IssueDate { get; set; }
    public string? DispatchDate { get; set; }
    public string? DispatchTime { get; set; }
    public bool CarrierOwn { get; set; } = true;
    public string? CarrierName { get; set; }
    public string? CarrierTaxId { get; set; }
    public string? VehiclePlate { get; set; }
    public string? DriverName { get; set; }
    public string? DriverTc { get; set; }
    public string? DeliveryAddress { get; set; }
    public string? DeliveryDistrict { get; set; }
    public string? DeliveryCity { get; set; }
    public string? DeliveryPostal { get; set; }
    public string? Note { get; set; }
    public bool SendToEdm { get; set; }
    /// <summary>Siparişten hazırlanan irsaliye: belge kimliği.</summary>
    public string? SourceDocumentId { get; set; }
    public List<DespatchLineInput>? Lines { get; set; }
}

public sealed class DespatchLineInput
{
    public string? StockCode { get; set; }
    public decimal? Quantity { get; set; }
    /// <summary>İrsaliyede görünecek ad (boşsa stok kartındaki ad).</summary>
    public string? Description { get; set; }
}

public sealed record DespatchCustomer(string Code, string Name, string? TaxNumber, string? TcNumber, string? FirstName, string? LastName,
    string? TaxOffice, string? Address, string? District, string? City, string? Phone, string? Email)
{
    /// <summary>VKN, yoksa TCKN.</summary>
    public string TaxId => !string.IsNullOrWhiteSpace(TaxNumber) ? TaxNumber.Trim() : TcNumber?.Trim() ?? "";
}

public sealed record DespatchStock(string Code, string Name, string? Unit);

public sealed record DespatchLine(int No, string StockCode, string StockName, string Name, string Unit, decimal Quantity);

/// <summary>Kolay Fatura'da kesilen (giden) irsaliye. Cari bilgisi kesim anındaki hâliyle saklanır.</summary>
public sealed record DespatchDoc
{
    public long Id { get; init; }
    public string ClientId { get; init; } = "";
    public string LocalNo { get; init; } = "";
    public string Uuid { get; init; } = "";
    public required DespatchCustomer Customer { get; init; }
    public DateOnly IssueDate { get; init; }
    public string IssueTime { get; init; } = "00:00:00";
    public DateTime CreatedAt { get; init; }
    public string CreatedBy { get; init; } = "";
    public string? Note { get; init; }
    public bool CarrierOwn { get; init; } = true;
    public string? CarrierName { get; init; }
    public string? CarrierTaxId { get; init; }
    public string VehiclePlate { get; init; } = "";
    public string DriverName { get; init; } = "";
    public string DriverTc { get; init; } = "";
    public string DeliveryAddress { get; init; } = "";
    public string DeliveryDistrict { get; init; } = "";
    public string DeliveryCity { get; init; } = "";
    public string DeliveryPostal { get; init; } = "";
    public DateOnly DispatchDate { get; init; }
    public string DispatchTime { get; init; } = "00:00:00";
    public List<DespatchLine> Lines { get; init; } = new();
    public string Status { get; init; } = DespatchStatus.Created;
    public string? EdmNo { get; init; }
    public bool Cancelled { get; init; }
    public string? InvoiceExternalId { get; init; }
    public string? InvoiceNo { get; init; }
    public string? SourceDocumentId { get; init; }

    public string Number => string.IsNullOrEmpty(EdmNo) ? LocalNo : EdmNo;

    /// <summary>EDM'ye yüklenmemiş, iptal edilmemiş, faturaya bağlanmamış irsaliye düzenlenebilir.</summary>
    public bool Editable => !Cancelled && InvoiceExternalId is null && string.IsNullOrEmpty(EdmNo)
        && Status is DespatchStatus.Created or DespatchStatus.EdmPending;

    public bool CanSendToEdm => !Cancelled && string.IsNullOrEmpty(EdmNo) && Status is DespatchStatus.Created or DespatchStatus.EdmPending;
}

/// <summary>EDM'den alınan ya da XML olarak içe aktarılan irsaliye (gelen / giden).</summary>
public sealed record DespatchExternal
{
    public long Id { get; init; }
    public string Direction { get; init; } = "IN";
    public string Uuid { get; init; } = "";
    public string? No { get; init; }
    public DateOnly IssueDate { get; init; }
    public string? PartyTaxId { get; init; }
    public string? PartyName { get; init; }
    public string? Plate { get; init; }
    public string? Driver { get; init; }
    public int LineCount { get; init; }
    public string Status { get; init; } = DespatchStatus.Imported;
    public string? EdmStatus { get; init; }
    /// <summary>IMPORT (elle XML) / EDM.</summary>
    public string Source { get; init; } = "IMPORT";
    public string Xml { get; init; } = "";
}

/// <summary>Yeni irsaliyede kendiliğinden gelen araç / sürücü / teslimat bilgisi (şirket başına).</summary>
public sealed record DespatchDefaults(string VehiclePlate = "", string DriverName = "", string DriverTc = "",
    string DeliveryDistrict = "", string DeliveryCity = "", string DeliveryPostal = "");
