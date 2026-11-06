using System.ServiceModel;
using Wolvox.Invoice.Edm.Generated;

namespace Wolvox.Invoice.Edm;

/// <summary>
/// EDM web servisi — yalnızca OKUMA: Login, GetInvoice, GetInvoiceStatus, Logout.
/// Gönderim (SendInvoice/LoadInvoice/ArchiveInvoice/CancelInvoice) bilinçli olarak bu sınıfta yok.
/// </summary>
public sealed class EdmReadClient : IAsyncDisposable
{
    private readonly EFaturaEDMPortClient _client;
    private string? _session;

    private EdmReadClient(EFaturaEDMPortClient client) => _client = client;

    public static async Task<EdmReadClient> LoginAsync(EdmOptions o)
    {
        var binding = new BasicHttpsBinding(BasicHttpsSecurityMode.Transport)
        {
            MaxReceivedMessageSize = int.MaxValue,
            MaxBufferSize = int.MaxValue,
            ReaderQuotas = System.Xml.XmlDictionaryReaderQuotas.Max,
            SendTimeout = TimeSpan.FromSeconds(60),
            ReceiveTimeout = TimeSpan.FromSeconds(60),
        };
        var c = new EdmReadClient(new EFaturaEDMPortClient(binding, new EndpointAddress(o.Url)));
        var resp = await c._client.LoginAsync(new LoginRequest
        {
            REQUEST_HEADER = Header("0"),
            USER_NAME = o.User,
            PASSWORD = o.Password,
        });
        c._session = resp.LoginResponse?.SESSION_ID;
        if (string.IsNullOrEmpty(c._session)) throw new InvalidOperationException("EDM oturumu açılamadı (SESSION_ID boş).");
        return c;
    }

    /// <summary>
    /// GİB e-Fatura mükellef sorgusu (EDM <c>CheckUser</c>, salt okunur): VKN/TCKN'nin GİB'de kayıtlı e-Fatura kullanıcısı (posta kutusu etiketi)
    /// olup olmadığı. Dönen kayıtlar kimliğin etiketleridir; boş dizi = mükellef değil. WOLVOX'taki yerel liste (EFATURA_FIRMA) zamanla eskir.
    /// </summary>
    public async Task<GIBUSER[]> CheckUserAsync(string identifier)
    {
        var resp = await _client.CheckUserAsync(new CheckUserRequest
        {
            REQUEST_HEADER = Header(_session!),
            USER = new GIBUSER { IDENTIFIER = identifier },
        });
        return resp.CheckUserResponse ?? Array.Empty<GIBUSER>();
    }

    /// <summary>
    /// <see cref="CheckUserAsync"/> sonucu e-Fatura mükellefi mi: gelen kayıtlardan biri bu kimliğe ait, fatura belge türüne açık (DOCUMENTTYPE boş ya da
    /// "Invoice") ve etiketi kaldırılmamış (ALIAS_REMOVAL_TIME boş / henüz gelmemiş) olmalı.
    /// </summary>
    public static bool IsActiveInvoiceUser(IEnumerable<GIBUSER> users, string identifier, DateTime now) =>
        users.Any(u => string.Equals(u.IDENTIFIER?.Trim(), identifier, StringComparison.Ordinal)
            && (string.IsNullOrWhiteSpace(u.DOCUMENTTYPE) || u.DOCUMENTTYPE.Contains("Invoice", StringComparison.OrdinalIgnoreCase))
            && !(DateTime.TryParse(u.ALIAS_REMOVAL_TIME, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.None, out var removed) && removed <= now));

    /// <summary>
    /// EDM'de tanımlı fatura serileri (<c>GetInvoiceSerial</c>, salt okunur): kod, yıl, son kullanılan fatura tarihi ve sıra no. Yalnızca tanı içindir
    /// (<see cref="EdmSeriesAdvisor"/>): numara üretilemeyen yüklemenin hata iletisine eklenir.
    /// </summary>
    public async Task<INVOICESERIALLIST[]> GetInvoiceSerialsAsync(int year)
    {
        var resp = await _client.GetInvoiceSerialAsync(new GetInvoiceSerialRequest { REQUEST_HEADER = Header(_session!), YEAR = year });
        return resp.GetInvoiceSerialResponse?.Items ?? Array.Empty<INVOICESERIALLIST>();
    }

    /// <summary>Giden faturayı ID (GİB no) veya UUID ile okur.</summary>
    public async Task<INVOICE[]> GetOutgoingInvoiceAsync(string? id, string? uuid, INVOICE_CONTENT_TYPE content, bool headerOnly = false)
    {
        var resp = await _client.GetInvoiceAsync(new GetInvoiceRequest
        {
            REQUEST_HEADER = Header(_session!),
            INVOICE_SEARCH_KEY = new GetInvoiceRequestINVOICE_SEARCH_KEY
            {
                ID = id, UUID = uuid, DIRECTION = "OUT",
                READ_INCLUDED = true, READ_INCLUDEDSpecified = true,
                LIMIT = 10, LIMITSpecified = true,
            },
            HEADER_ONLY = headerOnly ? "Y" : "N",
            INVOICE_CONTENT_TYPE = content,
        });
        return resp.GetInvoiceResponse ?? Array.Empty<INVOICE>();
    }

    /// <summary>
    /// UBL'i EDM'ye TASLAK olarak yükler (LoadInvoice). GİB'e gönderim (SendInvoice) bu sınıfta yok.
    /// Koşul: EDM_SEND_ENABLED=true ve EDM_DRAFT_ONLY=true; aksi halde istisna.
    /// </summary>
    public async Task<LoadInvoiceResponse> LoadDraftAsync(EdmOptions o, byte[] ubl, string senderId, string receiverId,
        bool eArchive, bool generateId, Ubl.UblInternetSale? internetSale = null, string? requestedSeries = null)
    {
        if (!o.SendEnabled) throw new InvalidOperationException("EDM_SEND_ENABLED=false: EDM'ye yükleme kapalı.");
        if (!o.DraftOnly) throw new InvalidOperationException("Yalnızca taslak yükleme destekleniyor (EDM_DRAFT_ONLY=true olmalı).");
        var header = BuildHeader(eArchive, internetSale, requestedSeries);
        var resp = await _client.LoadInvoiceAsync(new LoadInvoiceRequest
        {
            REQUEST_HEADER = Header(_session!),
            SENDER = new LoadInvoiceRequestSENDER { vkn = senderId },
            RECEIVER = new LoadInvoiceRequestRECEIVER { vkn = receiverId },
            INVOICE = new[]
            {
                new INVOICE
                {
                    HEADER = header,
                    CONTENT = new base64Binary { Value = ubl },
                },
            },
            GENERATEINVOICEIDONLOAD = generateId,
        });
        return resp.LoadInvoiceResponse;
    }

    /// <summary>
    /// LoadInvoice başlığı: e-Arşiv bayrağı, internet satışı ayrıntısı ve (varsa) İSTENEN SERİ (<c>INVOICESERIAL_REQUESTED</c>: EDM "Tanımlar → Fatura Seri No"daki seri kodu, ör. YZC).
    /// Seri yalnızca numarayı EDM ürettiğinde (GENERATEINVOICEIDONLOAD) anlamlıdır; boşsa gönderilmez (EDM ana seriyi seçer).
    /// </summary>
    public static INVOICEHEADER BuildHeader(bool eArchive, Ubl.UblInternetSale? internetSale, string? requestedSeries)
    {
        var header = new INVOICEHEADER { EARCHIVE = eArchive, INTERNETSALES = internetSale is not null };
        if (!string.IsNullOrWhiteSpace(requestedSeries)) header.INVOICESERIAL_REQUESTED = requestedSeries.Trim().ToUpperInvariant();
        if (internetSale is { } s)
            header.INTERNETSALESDETAILS = new INVOICEHEADERINTERNETSALESDETAILS
            {
                webAdresi = s.WebAddress,
                odemeSekli = s.PaymentMethod,
                odemeAracisiAdi = s.PaymentIntermediary,
                odemeTarihi = s.PaymentDate.ToDateTime(TimeOnly.MinValue), odemeTarihiSpecified = true,
                gonderiBilgileri = new INVOICEHEADERINTERNETSALESDETAILSGonderiBilgileri
                {
                    gonderimTarihi = s.ShipmentDate.ToDateTime(TimeOnly.MinValue),
                    gonderiTasiyan = new INVOICEHEADERINTERNETSALESDETAILSGonderiBilgileriGonderiTasiyan
                    {
                        tuzelKisi = s.CarrierSchemeId == "VKN" ? new() { vkn = s.CarrierId, unvan = s.CarrierName } : null,
                        gercekKisi = s.CarrierSchemeId == "TCKN" ? new() { tckn = s.CarrierId, adiSoyadi = s.CarrierName } : null,
                    },
                },
            };
        return header;
    }

    /// <summary>Tarih aralığındaki giden faturaların yalnızca başlıkları (içerik yok).</summary>
    public async Task<INVOICE[]> ListOutgoingAsync(DateTime from, DateTime to, int limit)
    {
        var resp = await _client.GetInvoiceAsync(new GetInvoiceRequest
        {
            REQUEST_HEADER = Header(_session!),
            INVOICE_SEARCH_KEY = new GetInvoiceRequestINVOICE_SEARCH_KEY
            {
                DIRECTION = "OUT",
                START_DATE = from.Date, START_DATESpecified = true,
                END_DATE = to.Date, END_DATESpecified = true,
                READ_INCLUDED = true, READ_INCLUDEDSpecified = true,
                LIMIT = limit, LIMITSpecified = true,
            },
            HEADER_ONLY = "Y",
            INVOICE_CONTENT_TYPE = INVOICE_CONTENT_TYPE.XML,
        });
        return resp.GetInvoiceResponse ?? Array.Empty<INVOICE>();
    }

    /// <summary>
    /// Tarih aralığındaki GELEN faturaların başlıkları (Kolay Fatura "Gelen Faturalar"). Okunmuş/okunmamış hepsi (READ_INCLUDED);
    /// okundu bilgisi değiştirilmez: EDM'de okundu işareti yalnızca MarkInvoice ile değişir, bu sınıfta MarkInvoice yok
    /// (WOLVOX'un kendi gelen fatura alımı etkilenmesin). Sayfalı: <paramref name="offset"/>.
    /// </summary>
    public async Task<INVOICE[]> ListIncomingAsync(DateTime from, DateTime to, int limit, int offset = 0)
    {
        var resp = await _client.GetInvoiceAsync(new GetInvoiceRequest
        {
            REQUEST_HEADER = Header(_session!),
            INVOICE_SEARCH_KEY = new GetInvoiceRequestINVOICE_SEARCH_KEY
            {
                DIRECTION = "IN",
                START_DATE = from.Date, START_DATESpecified = true,
                END_DATE = to.Date, END_DATESpecified = true,
                READ_INCLUDED = true, READ_INCLUDEDSpecified = true,
                LIMIT = limit, LIMITSpecified = true,
                OFFSET = offset, OFFSETSpecified = offset > 0,
            },
            HEADER_ONLY = "Y",
            INVOICE_CONTENT_TYPE = INVOICE_CONTENT_TYPE.XML,
        });
        return resp.GetInvoiceResponse ?? Array.Empty<INVOICE>();
    }

    /// <summary>Gelen faturayı UUID (ya da GİB no) ile okur (ör. PDF görüntüsü). Okundu bilgisi değiştirilmez.</summary>
    public async Task<INVOICE[]> GetIncomingInvoiceAsync(string? id, string? uuid, INVOICE_CONTENT_TYPE content)
    {
        var resp = await _client.GetInvoiceAsync(new GetInvoiceRequest
        {
            REQUEST_HEADER = Header(_session!),
            INVOICE_SEARCH_KEY = new GetInvoiceRequestINVOICE_SEARCH_KEY
            {
                ID = id, UUID = uuid, DIRECTION = "IN",
                READ_INCLUDED = true, READ_INCLUDEDSpecified = true,
                LIMIT = 10, LIMITSpecified = true,
            },
            HEADER_ONLY = "N",
            INVOICE_CONTENT_TYPE = content,
        });
        return resp.GetInvoiceResponse ?? Array.Empty<INVOICE>();
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!string.IsNullOrEmpty(_session))
                await _client.LogoutAsync(new LogoutRequest { REQUEST_HEADER = Header(_session) });
        }
        catch { /* oturum zaten kapanmış olabilir */ }
        try { await _client.CloseAsync(); } catch { _client.Abort(); }
    }

    private static REQUEST_HEADERType Header(string session) => new()
    {
        SESSION_ID = session,
        CLIENT_TXN_ID = Guid.NewGuid().ToString(),
        ACTION_DATE = DateTime.Now,
        ACTION_DATESpecified = true,
        APPLICATION_NAME = EdmOptions.ApplicationName,
        CHANNEL_NAME = EdmOptions.ChannelName,
        HOSTNAME = Environment.MachineName,
        REASON = "ERP fatura entegrasyonu",   // EDM zorunlu tutuyor ("REASON verilmeli")
    };
}
