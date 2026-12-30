using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace GC.Web;

public static class MissionEditor
{
    public static void Map(WebApplication app)
    {
        var group=app.MapGroup("/api/mission-editor").RequireAuthorization();
        group.AddEndpointFilter(async (context,next)=>{
            var http=context.HttpContext;
            http.Response.Headers.CacheControl="no-store";
            if(!Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out var user))return Results.Unauthorized();
            var db=http.RequestServices.GetService<NpgsqlDataSource>();
            if(db==null)return Results.StatusCode(503);
            var write=HttpMethods.IsPost(http.Request.Method);
            if(write && !await http.RequestServices.GetRequiredService<IAntiforgery>().IsRequestValidAsync(http))
                return Results.BadRequest(new {error="Refresh the page and try again."});
            var discord=await Accounts.DiscordIdentity(db,user,http.RequestAborted);
            if(discord==null)return Results.StatusCode(403);
            var roles=http.RequestServices.GetRequiredService<AccountRoles>();
            var ids=await roles.MissionEditorIds(write,http.RequestAborted);
            var access=http.RequestServices.GetRequiredService<DiscordDeveloperAccess>();
            if(!await access.HasAnyRole(discord.Value.Subject,ids,http.RequestAborted,write))return Results.StatusCode(403);
            return await next(context);
        });
        group.MapGet("/access",()=>Results.NoContent());
        group.MapGet("/{id:guid}",async (HttpContext http,Guid id,CancellationToken ct)=>
            await MissionEdits.Read(http.RequestServices.GetRequiredService<NpgsqlDataSource>(),id,ct) is {} data
                ? Results.Ok(data) : Results.NotFound());
        group.MapPost("/{id:guid}",async Task<IResult> (HttpContext http,Guid id,MissionEdits.Input input,CancellationToken ct)=>{
            try
            {
                var user=Guid.Parse(http.User.FindFirstValue(ClaimTypes.NameIdentifier)!);
                return await MissionEdits.Save(http.RequestServices.GetRequiredService<NpgsqlDataSource>(),id,user,input,ct)
                    ? Results.NoContent() : Results.Conflict(new {error="This mission changed. Reopen the editor to review the latest version."});
            }
            catch(ArgumentException ex){return Results.BadRequest(new {error=ex.Message});}
        });
    }
}
