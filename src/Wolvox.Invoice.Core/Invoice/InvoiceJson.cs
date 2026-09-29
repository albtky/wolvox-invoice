using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Wolvox.Invoice.Core.Invoice;

public static class InvoiceJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        DictionaryKeyPolicy = JsonNamingPolicy.SnakeCaseLower,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        // Sayılar string olarak gelirse reddet: tutarlarda belirsizlik istemiyoruz.
        NumberHandling = JsonNumberHandling.Strict,
        // Tanınmayan alan sessizce yok sayılmaz: kaynak sistem desteklenmeyen bir alan gönderirse 400 alır
        UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow,
        WriteIndented = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.SnakeCaseUpper) },
    };

    public static InvoiceRequest Deserialize(string json) =>
        JsonSerializer.Deserialize<InvoiceRequest>(json, Options)
        ?? throw new JsonException("Boş istek.");

    public static string Serialize<T>(T value) => JsonSerializer.Serialize(value, Options);
}
