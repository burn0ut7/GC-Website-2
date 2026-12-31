using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Serialization;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace GC.Web;

internal static class MissionReviewRoutes
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    sealed record Choice(string? Vote,string? Comment=null);
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    sealed record GameRequest(string Scenario,string SteamId,string Vote,string? Comment=null);

    static async Task<T?> Body<T>(HttpRequest request, CancellationToken ct) where T:class
    {
        // Dedicated servers can send chunked JSON with no Content-Length.
        if (!request.HasJsonContentType() || request.ContentLength > 4096) return null;
        var body = new byte[4097];
        var count = await request.Body.ReadAtLeastAsync(body, body.Length, false, ct);
        if (count == body.Length) return null;
        try { return JsonSerializer.Deserialize<T>(body.AsSpan(0,count), JsonSerializerOptions.Web); }
        catch (JsonException) { return null; }
    }

    static Guid? User(HttpContext http) =>
        http.User.Identity?.IsAuthenticated == true &&
        Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier), out var id) ? id : null;

    internal static void Map(WebApplication app)
    {
        const string route = "/api/catalog/{id:guid}/reviews";
        app.MapGet(route, async Task<IResult> (Guid id, HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            if (http.RequestServices.GetService<NpgsqlDataSource>() is not { } db) return Results.StatusCode(503);
            var result = await MissionReviews.Website(db,id,User(http),null,ct);
            return result == null ? Results.NotFound() : Results.Ok(result.Summary);
        });
        app.MapGet(route+"/comments", async Task<IResult> (Guid id,int? offset,HttpContext http,
            IAuthorizationService auth,CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="private, no-store";
            if (offset is <0 or >100000) return Results.BadRequest();
            if (http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            var user=User(http);
            var moderator=user!=null && (await auth.AuthorizeAsync(http.User,http,SiteNavigation.AdminPolicy)).Succeeded;
            var page=await MissionReviewComments.Read(db,id,user,moderator,offset??0,ct);
            return page==null ? Results.NotFound() : Results.Ok(page);
        });
        app.MapDelete(route+"/comments/{comment:guid}",async Task<IResult> (Guid id,Guid comment,HttpContext http,
            IAntiforgery csrf,IAuthorizationService auth,CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl="private, no-store";
            if (User(http) is not Guid user) return Results.Unauthorized();
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new {error="csrf_required"}); }
            if (http.RequestServices.GetService<NpgsqlDataSource>() is not {} db) return Results.StatusCode(503);
            if (await MissionReviewComments.Remove(db,id,comment,user,false,ct)) return Results.NoContent();
            if (!(await auth.AuthorizeAsync(http.User,http,SiteNavigation.AdminPolicy)).Succeeded)
                return Results.Forbid();
            return await MissionReviewComments.Remove(db,id,comment,user,true,ct) ? Results.NoContent() : Results.NotFound();
        }).RequireAuthorization();
        app.MapPost(route, async Task<IResult> (Guid id, HttpContext http, IAntiforgery csrf, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "private, no-store";
            if (User(http) is not Guid user) return Results.Unauthorized();
            try { await csrf.ValidateRequestAsync(http); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(new { error="csrf_required" }); }
            var input = await Body<Choice>(http.Request,ct);
            if (input is null || !MissionReviews.Valid(input.Vote,input.Comment)) return Results.BadRequest();
            if (http.RequestServices.GetService<NpgsqlDataSource>() is not { } db) return Results.StatusCode(503);
            var result = await MissionReviews.Website(db,id,user,input.Vote,ct,input.Comment);
            if (result == null) return Results.NotFound();
            return Results.Json(result.Summary,statusCode:result.Created ? 201 : result.Summary.State=="reviewed" ? 409 : 403);
        }).RequireAuthorization();
    }

    internal static void MapGame(WebApplication app, Func<HttpContext,IResult?> authorize)
    {
        app.MapPost("/api/v1/catalog/reviews", async Task<IResult> (HttpContext http, CancellationToken ct) =>
        {
            http.Response.Headers.CacheControl = "no-store";
            if (authorize(http) is { } denial) return denial;
            var request = await Body<GameRequest>(http.Request,ct);
            if (request?.Scenario is not { Length:16 } || !request.Scenario.All(Uri.IsHexDigit) ||
                !SteamAccounts.ValidId(request.SteamId) || (request.Vote=="status" ? request.Comment!=null :
                !MissionReviews.Valid(request.Vote,request.Comment)))
                return Results.BadRequest();
            if (http.RequestServices.GetService<NpgsqlDataSource>() is not { } db) return Results.StatusCode(503);
            var result = await MissionReviews.Game(db,request.Scenario,request.SteamId,
                request.Vote=="status" ? null : request.Vote,ct,request.Comment);
            // Reforger only exposes response bodies on successful HTTP requests.
            return Results.Ok(result?.Summary ?? new MissionReviews.Summary(0,0,"unlisted",null));
        }).RequireRateLimiting("game-reviews");
    }
}
