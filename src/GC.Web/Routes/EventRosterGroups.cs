using System.Text.Json;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace GC.Web;

internal static class EventRosterGroups
{
    internal sealed record Group(Guid Id,string Name,string Faction,List<int> Slots);
    internal sealed record Change(string Action,string Faction,int Revision,string? Name,Guid? Group,int? Slot,Guid? From);

    internal static void Map(WebApplication app) =>
        app.MapPost("/api/events/{id:guid}/roster/groups", Apply).RequireAuthorization()
            .WithMetadata(new RequestSizeLimitAttribute(4096));

    private static async Task<IResult> Apply(Guid id,Change change,HttpContext http,[FromServices] NpgsqlDataSource db,
        IAuthorizationService auth,IAntiforgery csrf)
    {
        try { await csrf.ValidateRequestAsync(http); }
        catch(AntiforgeryValidationException) { return Results.BadRequest(); }
        var ct=http.RequestAborted;
        var staff=(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded;
        await using var conn=await db.OpenConnectionAsync(ct);
        await using var tx=await conn.BeginTransactionAsync(ct);
        await using var query=new NpgsqlCommand("SELECT roster_groups::text FROM gc.community_events WHERE id=$1 FOR UPDATE",conn,tx);
        query.Parameters.AddWithValue(id);
        if(await query.ExecuteScalarAsync(ct) is not string json) return Results.NotFound();
        var context=await EventBriefings.Load(http,id,conn,tx,staff);
        if(context==null) return Results.NotFound();
        if(!context.Slots.Any(s=>s.Faction==change.Faction) || !(staff || context.CanEdit(change.Faction))) return Results.Forbid();
        if(context.Revision!=change.Revision) return Results.Conflict(new {error="The event changed. Review the refreshed roster."});
        var groups=JsonSerializer.Deserialize<List<Group>>(json,JsonSerializerOptions.Web)!;
        var factionGroups=groups.Where(g=>g.Faction==change.Faction);
        var target=factionGroups.FirstOrDefault(g=>g.Id==change.Group);
        if(change.Group.HasValue && target==null) return Results.Conflict(new {error="That group is no longer available."});
        switch(change.Action)
        {
            case "create":
                var name=change.Name?.Trim();
                if(name is not {Length:>0 and <=80} || factionGroups.Count()>=128)
                    return Results.BadRequest(new {error="Use a name of up to 80 characters. Each faction can have up to 128 groups."});
                if(factionGroups.Any(g=>string.Equals(g.Name,name,StringComparison.OrdinalIgnoreCase)))
                    return Results.Conflict(new {error="This faction already has a group with that name."});
                groups.Add(new(Guid.NewGuid(),name,change.Faction,[]));
                break;
            case "move":
                if(change.Slot is not int slot || !context.Slots.Any(s=>s.Index==slot && s.Faction==change.Faction)) return Results.BadRequest();
                var source=factionGroups.FirstOrDefault(g=>g.Slots.Contains(slot));
                if(source?.Id==target?.Id) return Results.NoContent();
                if(source?.Id!=change.From) return Results.Conflict(new {error="This slot moved. Review its current group."});
                source?.Slots.Remove(slot);
                target?.Slots.Add(slot);
                break;
            case "remove" when target!=null:
                if(target.Slots.Count!=0) return Results.Conflict(new {error="Move the slots out before removing this group."});
                groups.Remove(target);
                break;
            default: return Results.BadRequest();
        }
        await using var update=new NpgsqlCommand("UPDATE gc.community_events SET roster_groups=$2 WHERE id=$1",conn,tx);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(groups,JsonSerializerOptions.Web));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        EventRosterChanges.Publish(id);
        return Results.NoContent();
    }
}
