using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using System.Xml.Linq;

namespace Wolvox.Invoice.Edm;

/// <summary>e-İrsaliye servisi ayarları. Kullanıcı / şifre ve gönderim bayrakları fatura servisiyle ortaktır (<see cref="EdmOptions"/>).</summary>
public sealed record EdmDespatchOptions(Uri Url, string? Series = null, string? SenderAlias = null)
{
    /// <summary>Adres: <c>EDM_DESPATCH_URL</c>, boşsa <c>EFaturaEDM.svc</c> → <c>EIrsaliyeEDM.svc</c>. Adres bulunamazsa null.</summary>
    public static EdmDespatchOptions? FromEnv(IReadOnlyDictionary<string, string> env, EdmOptions edm)
    {
        var raw = env.GetValueOrDefault("EDM_DESPATCH_URL", "").Trim();
        if (raw.Length == 0)
        {
            var main = edm.Url.ToString();
            if (!main.EndsWith("/EFaturaEDM.svc", StringComparison.OrdinalIgnoreCase)) return null;
            raw = main[..^"EFaturaEDM.svc".Length] + "EIrsaliyeEDM.svc";
        }
        var url = new Uri(raw);
        if (url.Scheme != Uri.UriSchemeHttps || url.UserInfo.Length > 0) throw new InvalidOperationException("EDM_DESPATCH_URL https olmalı (kullanıcı / şifre içeremez).");
        var alias = env.GetValueOrDefault("EDM_DESPATCH_SENDER_ALIAS", "").Trim();
        if (alias.Length > 0 && !Regex.IsMatch(alias, "^urn:mail:[A-Za-z0-9._-]{1,64}@[A-Za-z0-9.-]{3,100}$", RegexOptions.CultureInvariant))
            throw new InvalidOperationException(".env EDM_DESPATCH_SENDER_ALIAS urn:mail:<ad>@<alan adı> biçiminde olmalı.");
        return new EdmDespatchOptions(url, EdmOptions.ParseSeries("EDM_SERIES_DESPATCH", env.GetValueOrDefault("EDM_SERIES_DESPATCH")),
            alias.Length > 0 ? alias : null);
    }
}

public sealed record EdmDespatchRecord(string? Id, string? Uuid, byte[]? Content, string? StatusText)
{
    public bool Cancelled => StatusText is { } t && Regex.IsMatch(t.ToUpperInvariant(), "(İPTAL|IPTAL|CANCEL)");
}

/// <summary>EDM çağrısı başarısız (ağ, SOAP hatası ya da RETURN_CODE ≠ 0). İleti kullanıcıya gösterilebilir; şifre / oturum içermez.</summary>
public sealed class EdmDespatchException(string message) : Exception(message);

/// <summary>
/// EDM e-İrsaliye servisi (SOAP 1.1, document/literal; kök eleman tempuri.org alanında, alt elemanlar alansız).
/// Yapılanlar: Login / Logout, LoadDespatch (yalnızca TASLAK), GetDespatch (salt okunur). SendDespatch ve MarkDespatch kodda YOK:
/// GİB'e gönderim EDM portalından yapılır, okundu bilgisi değişmez.
/// </summary>
public sealed class EdmDespatchClient : IAsyncDisposable
{
    private static readonly XNamespace Soap = "http://schemas.xmlsoap.org/soap/envelope/";
    private static readonly XNamespace Tns = "http://tempuri.org/";
    private readonly HttpClient _http;
    private readonly Uri _url;
    private string? _session;

    private EdmDespatchClient(HttpClient http, Uri url) { _http = http; _url = url; }

    public static async Task<EdmDespatchClient> LoginAsync(EdmOptions o, EdmDespatchOptions d, HttpMessageHandler? handler = null, CancellationToken ct = default)
    {
        var http = handler is null ? new HttpClient(new HttpClientHandler { AllowAutoRedirect = false }) : new HttpClient(handler, disposeHandler: false);
        http.Timeout = TimeSpan.FromSeconds(60);
        http.MaxResponseContentBufferSize = 64 * 1024 * 1024;
        var client = new EdmDespatchClient(http, d.Url);
        try
        {
            var xml = await client.CallAsync("Login", "0", ct, new XElement("USER_NAME", o.User), new XElement("PASSWORD", o.Password));
            client._session = First(xml, "SESSION_ID");
            if (string.IsNullOrEmpty(client._session))
                throw new EdmDespatchException("EDM oturumu açılamadı (kullanıcı adı / şifre ya da e-İrsaliye adresi hatalı olabilir).");
            return client;
        }
        catch
        {
            http.Dispose();
            throw;
        }
    }

    /// <summary>UBL'i TASLAK olarak yükler. Koşul: EDM_SEND_ENABLED=true ve EDM_DRAFT_ONLY=true; aksi halde istisna.</summary>
    public async Task<(string? Id, string? Warnings)> LoadDraftAsync(EdmOptions o, EdmDespatchOptions d, byte[] ubl, string senderId, string receiverId,
        CancellationToken ct = default)
    {
        if (!o.SendEnabled) throw new InvalidOperationException("EDM_SEND_ENABLED=false: EDM'ye yükleme kapalı.");
        if (!o.DraftOnly) throw new InvalidOperationException("Yalnızca taslak yükleme destekleniyor (EDM_DRAFT_ONLY=true olmalı).");
        var despatch = new XElement("DESPATCH",
            d.Series is null ? null : new XElement("HEADER", new XElement("DESPATCHSERIAL_REQUESTED", d.Series)),
            new XElement("CONTENT", Convert.ToBase64String(ubl)));
        var sender = new XElement("SENDER", new XAttribute("vkn", senderId));
        if (d.SenderAlias is not null) sender.Add(new XAttribute("alias", d.SenderAlias));
        var xml = await CallAsync("LoadDespatch", _session!, ct, despatch, sender, new XElement("RECEIVER", new XAttribute("vkn", receiverId)),
            new XElement("GENERATEDESPATCHIDONLOAD", "true"));
        var code = First(xml, "RETURN_CODE");
        var warnings = First(xml, "WARNINGS");
        if (code != "0")
            throw new EdmDespatchException($"EDM irsaliye taslağı yüklenemedi: RETURN_CODE={code ?? "?"} {Cut(warnings)}".TrimEnd());
        var node = xml.Descendants().FirstOrDefault(e => e.Name.LocalName == "DESPATCH");
        var id = node?.Attribute("ID")?.Value ?? node?.Elements().FirstOrDefault(e => e.Name.LocalName == "ID")?.Value;
        return (string.IsNullOrWhiteSpace(id) ? null : id.Trim(), string.IsNullOrWhiteSpace(warnings) ? null : warnings);
    }

    /// <summary>İrsaliyeleri okur. UUID verilirse tek kayıt, yoksa tarih aralığı.</summary>
    public async Task<List<EdmDespatchRecord>> FindAsync(string direction, string? uuid, DateOnly? from, DateOnly? to, string contentType,
        bool headerOnly, int limit, CancellationToken ct = default)
    {
        var key = new XElement("DESPATCH_SEARCH_KEY", new XElement("LIMIT", limit.ToString(CultureInfo.InvariantCulture)));
        if (uuid is not null) key.Add(new XElement("UUID", uuid));
        if (from is { } f && to is { } t)
            key.Add(new XElement("START_DATE", f.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
                new XElement("END_DATE", t.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)));
        key.Add(new XElement("READ_INCLUDED", "true"), new XElement("DIRECTION", direction));
        var xml = await CallAsync("GetDespatch", _session!, ct, key, new XElement("HEADER_ONLY", headerOnly ? "Y" : "N"),
            new XElement("DESPATCH_CONTENT_TYPE", contentType));
        var list = new List<EdmDespatchRecord>();
        foreach (var node in xml.Descendants().Where(e => e.Name.LocalName == "DESPATCH"))
        {
            string? Get(string name) => node.Attribute(name)?.Value ?? node.Elements().FirstOrDefault(e => e.Name.LocalName == name)?.Value;
            var id = Get("ID");
            var u = Get("UUID");
            if (string.IsNullOrWhiteSpace(id) && string.IsNullOrWhiteSpace(u)) continue;
            var header = node.Elements().FirstOrDefault(e => e.Name.LocalName == "HEADER");
            var status = new[] { "STATUS", "STATUS_DESCRIPTION", "GIB_STATUS_DESCRIPTION", "RESPONSE_DESCRIPTION" }
                .Select(k => header?.Elements().FirstOrDefault(e => e.Name.LocalName == k)?.Value.Trim())
                .Where(v => !string.IsNullOrEmpty(v)).Distinct().ToList();
            byte[]? content = null;
            if (node.Elements().FirstOrDefault(e => e.Name.LocalName == "CONTENT")?.Value is { Length: > 0 } b64)
            {
                try { content = Convert.FromBase64String(b64.Trim()); }
                catch (FormatException) { content = null; }
            }
            var text = status.Count == 0 ? null : string.Join(" · ", status);
            list.Add(new EdmDespatchRecord(string.IsNullOrWhiteSpace(id) ? null : id.Trim(), string.IsNullOrWhiteSpace(u) ? null : u.Trim().ToUpperInvariant(),
                content, text is { Length: > 200 } ? text[..200] : text));
        }
        return list;
    }

    private async Task<XDocument> CallAsync(string operation, string session, CancellationToken ct, params object[] fields)
    {
        var header = new XElement("REQUEST_HEADER",
            new XElement("SESSION_ID", session),
            new XElement("CLIENT_TXN_ID", Guid.NewGuid().ToString()),
            new XElement("ACTION_DATE", DateTime.Now.ToString("yyyy-MM-ddTHH:mm:ss", CultureInfo.InvariantCulture)),
            new XElement("REASON", "Fatura entegrasyonu"),
            new XElement("APPLICATION_NAME", EdmOptions.ApplicationName),
            new XElement("HOSTNAME", Environment.MachineName),
            new XElement("CHANNEL_NAME", EdmOptions.ChannelName));
        var envelope = new XElement(Soap + "Envelope", new XAttribute(XNamespace.Xmlns + "s", Soap.NamespaceName),
            new XElement(Soap + "Body",
                new XElement(Tns + (operation + "Request"), new XAttribute(XNamespace.Xmlns + "tns", Tns.NamespaceName), header, fields)));
        using var request = new HttpRequestMessage(HttpMethod.Post, _url)
        {
            Content = new StringContent(envelope.ToString(SaveOptions.DisableFormatting), Encoding.UTF8, "text/xml"),
        };
        request.Headers.TryAddWithoutValidation("SOAPAction", "\"" + operation + "Request\"");
        HttpResponseMessage response;
        string body;
        try
        {
            response = await _http.SendAsync(request, ct);
            body = await response.Content.ReadAsStringAsync(ct);
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException && !ct.IsCancellationRequested)
        {
            throw new EdmDespatchException("EDM'ye ulaşılamadı. Biraz sonra tekrar deneyin.");
        }
        XDocument doc;
        try { doc = XDocument.Parse(body); }
        catch (System.Xml.XmlException) { throw new EdmDespatchException($"EDM'den geçersiz yanıt (HTTP {(int)response.StatusCode})."); }
        var fault = doc.Descendants().FirstOrDefault(e => e.Name.LocalName == "Fault")?.Elements().FirstOrDefault(e => e.Name.LocalName == "faultstring")?.Value;
        if (fault is not null) throw new EdmDespatchException("EDM hatası: " + Cut(fault));
        if (!response.IsSuccessStatusCode) throw new EdmDespatchException($"EDM yanıtı beklenmedik (HTTP {(int)response.StatusCode}).");
        return doc;
    }

    private static string? First(XDocument doc, string name) => doc.Descendants().FirstOrDefault(e => e.Name.LocalName == name)?.Value.Trim();
    private static string Cut(string? s) => s is null ? "" : s.Length > 300 ? s[..300] : s;

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (_session is not null) await CallAsync("Logout", _session, CancellationToken.None);
        }
        catch (EdmDespatchException) { /* oturum sunucuda kendiliğinden düşer */ }
        finally { _http.Dispose(); }
    }
}
