namespace Wolvox.Invoice.Api.Web;

/// <summary>Atölye uçları (web + PHP geçidi aynı servisi çağırır; WOLVOX'a yazılmaz). Hepsi <c>/production</c> önekinde: Üretim modülü pasifse 423.</summary>
public static class ShopFloorEndpoints
{
    public static void Map(IEndpointRouteBuilder b, Func<HttpContext, string> user, Func<HttpContext, string?> ip, Func<RouteHandlerBuilder, RouteHandlerBuilder> post)
    {
        b.MapGet("/production/shop/setup", (HttpContext ctx, ShopFloorService svc) => Results.Json(svc.Setup(user(ctx))));
        b.MapGet("/production/shop/orders", (string? state, string? q, int? limit, int? offset, ShopFloorService svc) => Results.Json(svc.List(state, q, limit, offset)));
        b.MapGet("/production/shop/orders/{id}", (string id, HttpContext ctx, ShopFloorService svc) => Results.Json(svc.Get(id, user(ctx))));
        b.MapGet("/production/shop/resolve", (string? code, HttpContext ctx, ShopFloorService svc) => Results.Json(svc.Resolve(code, user(ctx))));
        b.MapGet("/production/shop/orders/{id}/pdf", (string id, HttpContext ctx, ShopFloorService svc) =>
        {
            var (content, name, error) = svc.Pdf(id, user(ctx), ip(ctx));
            if (content is null) return Results.Json(error, statusCode: 404);
            ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
            return Results.File(content, "application/pdf", name);
        });
        post(b.MapPost("/production/shop/orders", (ShopInput i, HttpContext ctx, ShopFloorService svc) => Results.Json(svc.Dispatch(null, "save", i, user(ctx), ip(ctx)))));
        post(b.MapPost("/production/shop/orders/{id}/{action}", (string id, string action, ShopInput i, HttpContext ctx, ShopFloorService svc) =>
            Results.Json(svc.Dispatch(id, action, i, user(ctx), ip(ctx)))));
        post(b.MapPost("/production/shop/work-centers", (ShopInput i, HttpContext ctx, ShopFloorService svc) => Results.Json(svc.SaveWorkCenter(i, user(ctx), ip(ctx)))));
        post(b.MapPost("/production/shop/op-types", (ShopInput i, HttpContext ctx, ShopFloorService svc) => Results.Json(svc.AddOpTypes(i, false, user(ctx), ip(ctx)))));
        post(b.MapPost("/production/shop/op-types/defaults", (ShopInput i, HttpContext ctx, ShopFloorService svc) => Results.Json(svc.AddOpTypes(i, true, user(ctx), ip(ctx)))));
        post(b.MapPost("/production/shop/imports/preview", (ShopImportRowsInput i, ShopFloorService svc) => Results.Json(svc.ImportPreview(i))));
        post(b.MapPost("/production/shop/imports/commit", (ShopImportRowsInput i, HttpContext ctx, ShopFloorService svc) => Results.Json(svc.ImportCommit(i, user(ctx), ip(ctx)))));
    }
}
