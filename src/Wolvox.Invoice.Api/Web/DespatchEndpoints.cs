using Wolvox.Invoice.Core.Despatches;

namespace Wolvox.Invoice.Api.Web;

public sealed record DespatchImportDto(string? Direction, string? Xml);
public sealed record DespatchSyncDto(string? From, string? To);

/// <summary>e-İrsaliye uçları: web arayüzü ve PHP geçidi aynı eşlemeyi kullanır.</summary>
public static class DespatchEndpoints
{
    /// <param name="user">İşlem kaydındaki kullanıcı adı.</param>
    /// <param name="write">Yazma uçlarına eklenen süzgeç (web: CSRF).</param>
    public static void Map(RouteGroupBuilder g, Func<HttpContext, string> user, Func<HttpContext, string?> ip, Action<RouteHandlerBuilder> write)
    {
        g.MapGet("/despatches", (string? direction, string? from, string? to, DespatchService svc) => Results.Json(svc.List(direction, from, to)));
        g.MapGet("/despatches/defaults", (DespatchService svc) => Results.Json(svc.Defaults()));
        g.MapGet("/despatches/open", (string? customer, DespatchService svc) => Results.Json(svc.Open(customer)));
        g.MapGet("/despatches/{id:long}", (long id, DespatchService svc) => Results.Json(svc.Get(id)));
        g.MapGet("/despatches/{key}/xml", (string key, DespatchService svc) => File(svc.Xml(key)));
        g.MapGet("/despatches/{key}/xlsx", (string key, DespatchService svc) => File(svc.Excel(key)));
        g.MapGet("/despatches/{key}/pdf", async (string key, DespatchService svc, CancellationToken ct) => File(await svc.PdfAsync(key, ct)));

        write(g.MapPost("/despatches/defaults", (DespatchDefaults d, HttpContext ctx, DespatchService svc) =>
            Results.Json(svc.SaveDefaults(d, user(ctx), ip(ctx)))));
        write(g.MapPost("/despatches/preview", async (DespatchInput i, DespatchService svc, CancellationToken ct) =>
            Results.Json(await svc.PreviewAsync(i, ct))));
        write(g.MapPost("/despatches", async (DespatchInput i, HttpContext ctx, DespatchService svc, CancellationToken ct) =>
            Results.Json(await svc.SubmitAsync(i, user(ctx), ip(ctx), ct))));
        write(g.MapPost("/despatches/import", (DespatchImportDto d, HttpContext ctx, DespatchService svc) =>
            Results.Json(svc.Import(d.Direction, d.Xml, user(ctx), ip(ctx)))));
        write(g.MapPost("/despatches/sync", async (DespatchSyncDto d, HttpContext ctx, DespatchService svc, CancellationToken ct) =>
            Results.Json(await svc.SyncAsync(d.From, d.To, user(ctx), ip(ctx), ct))));
        write(g.MapPost("/despatches/{id:long}/update", async (long id, DespatchInput i, HttpContext ctx, DespatchService svc, CancellationToken ct) =>
            Results.Json(await svc.UpdateAsync(id, i, user(ctx), ip(ctx), ct))));
        write(g.MapPost("/despatches/{id:long}/cancel", (long id, HttpContext ctx, DespatchService svc) =>
            Results.Json(svc.Cancel(id, user(ctx), ip(ctx)))));
        write(g.MapPost("/despatches/{id:long}/edm-retry", async (long id, HttpContext ctx, DespatchService svc, CancellationToken ct) =>
            Results.Json(await svc.RetryAsync(id, user(ctx), ip(ctx), ct))));
        write(g.MapPost("/despatches/{key}/delete", (string key, HttpContext ctx, DespatchService svc) =>
            Results.Json(svc.Delete(key, user(ctx), ip(ctx)))));
    }

    private static IResult File(DespatchFile f) => f.Content is null
        ? Results.Json(new { error_code = f.ErrorCode, errors = new[] { f.Error } }, statusCode: f.Status)
        : Results.File(f.Content, f.ContentType, f.Name);
}
