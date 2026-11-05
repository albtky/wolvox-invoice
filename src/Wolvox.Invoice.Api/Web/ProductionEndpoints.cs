namespace Wolvox.Invoice.Api.Web;

/// <summary>Üretim modülü uçları (web arayüzü ve PHP geçidi aynı servisi çağırır; WOLVOX'a yazılmaz). Eylemler yol sonundaki ada göre.</summary>
public static class ProductionEndpoints
{
    public static void Map(IEndpointRouteBuilder b, Func<HttpContext, string> user, Func<HttpContext, string?> ip, Func<RouteHandlerBuilder, RouteHandlerBuilder> post)
    {
        b.MapGet("/production/requests", (string? status, string? q, ProductionService svc) => Results.Json(svc.ListRequests(status, q)));
        b.MapGet("/production/requests/{id}", (string id, HttpContext ctx, ProductionService svc) => Results.Json(svc.GetRequest(id, user(ctx))));
        post(b.MapPost("/production/requests", async (ProdInput i, HttpContext ctx, ProductionService svc, CancellationToken ct) =>
            Results.Json(await svc.DispatchRequestAsync(null, "save", i, user(ctx), ip(ctx), ct))));
        post(b.MapPost("/production/requests/{id}/{action}", async (string id, string action, ProdInput i, HttpContext ctx, ProductionService svc, CancellationToken ct) =>
            Results.Json(await svc.DispatchRequestAsync(id, action, i, user(ctx), ip(ctx), ct))));

        b.MapGet("/production/work-orders", (string? status, string? q, ProductionService svc) => Results.Json(svc.ListWorkOrders(status, q)));
        b.MapGet("/production/work-orders/{id}", async (string id, HttpContext ctx, ProductionService svc, CancellationToken ct) =>
            Results.Json(await svc.GetWorkOrderAsync(id, user(ctx), ct)));
        post(b.MapPost("/production/work-orders/{id}/{action}", async (string id, string action, ProdInput i, HttpContext ctx, ProductionService svc, CancellationToken ct) =>
            Results.Json(await svc.DispatchWorkOrderAsync(id, action, i, user(ctx), ip(ctx), ct))));
    }
}
