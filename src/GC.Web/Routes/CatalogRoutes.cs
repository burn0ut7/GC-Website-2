using GC.Infrastructure;
using Npgsql;
namespace GC.Web;

public static class CatalogRoutes
{
    public static void Map(WebApplication app)
    {
        app.MapGet("/aar", () => Results.File(Path.Combine(AppContext.BaseDirectory,"Pages","aar.html"),"text/html"));
        app.MapGet("/missions", () => Results.File(Path.Combine(app.Environment.WebRootPath,"missions.html"),"text/html"));
        WebMissionLaunch.Map(app);
        MapRead(app.MapGroup("/api/catalog"));
        var admin = app.MapGroup("/api/admin/catalog").RequireAuthorization(SiteNavigation.AdminPolicy);
        MapSessions(admin, _=>null);
        MapPlays(admin, true);
        var member=app.MapGroup("/api/session-data/catalog").RequireAuthorization(SessionReadRequirement.Policy);
        Guard(member);
        MapPlays(member,true);
    }
    public static void MapRead(RouteGroupBuilder group)
    {
        Guard(group);
        group.MapGet("", async (HttpContext context, IConfiguration config, IWebHostEnvironment environment,
            string? search, string? tag, int? offset, string? sort, string? direction, string? name,
            string? type, string? map, string? author, int? players, string? label, string? mod, bool? exact, CancellationToken ct) =>
            Results.Ok(await MissionCatalog.List(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), search, tag, offset ?? 0, ct, sort, direction == "desc",
                CatalogMaps(config, environment), new CatalogFilters(name, type, map, author, players, label, mod, exact == true))));
        group.MapGet("/browse", async (HttpContext context, IConfiguration config, IWebHostEnvironment environment, CancellationToken ct) =>
        {
            var data = await MissionCatalog.Browse(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),
                CatalogMaps(config, environment), ct);
            context.Response.Headers.CacheControl = "public, max-age=60";
            return Results.Ok(data);
        }).CacheOutput(policy => policy.SetVaryByQuery(Array.Empty<string>()).Expire(TimeSpan.FromMinutes(1)));
        group.MapGet("/filters", async (HttpContext context, IConfiguration config, IWebHostEnvironment environment, CancellationToken ct) =>
            Results.Ok(await MissionCatalog.FilterOptions(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), CatalogMaps(config, environment), ct)));
        group.MapGet("/{id:guid}/mods", (HttpContext context, MissionMods mods, Guid id, CancellationToken ct) =>
            mods.List(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), id, ct));
        MapPlays(group, false);
        group.MapGet("/{id:guid}/play-summary", async (HttpContext context, Guid id, CancellationToken ct) =>
            Results.Ok(await MissionCatalog.PlaySummary(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), id, ct)));
        group.MapGet("/status",async(HttpContext context,CancellationToken ct)=>Results.Ok(await MissionCatalog.Status(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),ct)));
        group.MapGet("/{id:guid}",async(HttpContext context,Guid id,CancellationToken ct)=>await MissionCatalog.Detail(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),id,ct) is {} item?Results.Ok(item):Results.NotFound());
    }
    private static SessionMapIdentity[] CatalogMaps(IConfiguration config, IWebHostEnvironment environment) =>
        MapPackages.FromConfiguration(config).AvailableMaps(environment.WebRootPath)
            .Select(map => new SessionMapIdentity((string)map!["name"]!, (string)map["worldSuffix"]!)).ToArray();

    private static void MapPlays(RouteGroupBuilder group, bool includeLinks) =>
        group.MapGet("/{id:guid}/plays", async (HttpContext context, Guid id, int? offset, string? status, long? since,string? search,string? sort,string? direction, CancellationToken ct) =>
            Results.Ok(await MissionCatalog.PublicPlays(context.RequestServices.GetRequiredService<NpgsqlDataSource>(), id,
                offset ?? 0, ct, status, since, includeLinks,search,sort,direction!="asc")));

    public static void MapSessions(RouteGroupBuilder group,Func<HttpContext,Guid?> server)
    {
        Guard(group);
        group.MapGet("/{id:guid}/statistics",async(HttpContext context,Guid id,CancellationToken ct)=>Results.Ok(await MissionCatalog.Statistics(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),id,server(context),ct)));
        group.MapGet("/{id:guid}/sessions",async(HttpContext context,Guid id,int? offset,CancellationToken ct)=>Results.Ok(await MissionCatalog.Sessions(context.RequestServices.GetRequiredService<NpgsqlDataSource>(),id,server(context),offset??0,ct)));
    }
    private static void Guard(RouteGroupBuilder group)=>group.AddEndpointFilter(async(context,next)=>{
        context.HttpContext.Response.Headers.CacheControl="no-store";
        if(context.HttpContext.RequestServices.GetService<NpgsqlDataSource>() is null)return Results.StatusCode(503);
        try{return await next(context);}catch(ArgumentException){return Results.BadRequest(new{error="invalid_filter"});}
    });
}
