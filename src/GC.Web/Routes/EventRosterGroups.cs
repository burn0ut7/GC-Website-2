using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace GC.Web;

internal static class EventRosterGroups
{
    internal sealed record Group(Guid Id,string Name,string Faction,List<int> Slots);
    internal sealed record Position(string Id,string? Parent);
    internal sealed record Layout(int Version,List<Position> Order);
    internal sealed record Storage(List<Group> Groups,Dictionary<string,Layout> Layouts);
    internal sealed record Formation(string Id,string? Parent,string Kind,string Name,List<int> Slots);
    internal sealed record Tree(int Version,List<Formation> Nodes);
    internal sealed record Change(string Action,string Faction,int Revision,int? Version,string? Name,string? Source,string? Parent,string? Before);

    private static Storage Open(string json) => json.TrimStart().StartsWith('[')
        ? new(JsonSerializer.Deserialize<List<Group>>(json,JsonSerializerOptions.Web)!,new())
        : JsonSerializer.Deserialize<Storage>(json,JsonSerializerOptions.Web)!;

    internal static Dictionary<string,Tree> Read(string json,JsonArray roster)
    {
        var storage=Open(json);
        return roster.Select(s=>RosterMetadata.SquadKey(s!).Faction).Distinct()
            .ToDictionary(f=>f,f=>Build(storage,roster,f));
    }

    private static Tree Build(Storage storage,JsonArray roster,string faction)
    {
        var nodes=new Dictionary<string,Formation>();
        var assigned=new HashSet<int>();
        foreach(var group in storage.Groups.Where(g=>g.Faction==faction))
        {
            var id=group.Id.ToString();
            nodes.Add(id,new(id,null,"group",group.Name,group.Slots));
            assigned.UnionWith(group.Slots);
        }
        static int Index(JsonNode slot,string field) => slot["callsignIndices"]?[field] is JsonValue v &&
            v.TryGetValue<int>(out var n) && n>=0 ? n : int.MaxValue;
        var squads=roster.Select((slot,index)=>(Slot:slot!,Index:index))
            .Where(s=>RosterMetadata.SquadKey(s.Slot).Faction==faction)
            .GroupBy(s=>(int)s.Slot["squadId"]!)
            .OrderBy(g=>Index(g.First().Slot,"company")).ThenBy(g=>Index(g.First().Slot,"platoon")).ThenBy(g=>Index(g.First().Slot,"squad"));
        foreach(var squad in squads)
        {
            var slots=squad.Select(s=>s.Index).Where(i=>!assigned.Contains(i)).ToList();
            if(slots.Count==0) continue;
            var slot=squad.First().Slot;
            var company=Index(slot,"company");
            var platoon=Index(slot,"platoon");
            string? parent=null;
            if(company!=int.MaxValue)
            {
                parent=$"c-{company}";
                nodes.TryAdd(parent,new(parent,null,"company",$"Company {company+1}",[]));
            }
            var p=$"p-{company}-{platoon}";
            nodes.TryAdd(p,new(p,parent,"platoon",platoon==int.MaxValue?"Unassigned platoon":$"{platoon+1} Platoon",[]));
            var id=$"s-{squad.Key}";
            var name=(string?)slot["callsign"];
            if(string.IsNullOrWhiteSpace(name)) name=(string?)slot["group"];
            nodes.Add(id,new(id,p,"squad",string.IsNullOrWhiteSpace(name)?"Ungrouped slots":name,slots));
        }
        if(!storage.Layouts.TryGetValue(faction,out var layout)) return new(0,nodes.Values.ToList());
        // Reconcile saved positions with the current catalog, keeping new formations in mission order.
        var ordered=new List<Formation>();
        var seen=new HashSet<string>();
        foreach(var pos in layout.Order)
        {
            if(!nodes.TryGetValue(pos.Id,out var n) || !seen.Add(n.Id)) continue;
            var parent=pos.Parent!=null && !nodes.ContainsKey(pos.Parent)?null:pos.Parent;
            ordered.Add(n with {Parent=parent});
        }
        ordered.AddRange(nodes.Values.Where(n=>!seen.Contains(n.Id)));
        return new(layout.Version,ordered);
    }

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
        var storage=Open(json);
        var tree=Build(storage,context.Roster!,change.Faction);
        if(context.Revision!=change.Revision || tree.Version!=change.Version)
            return Results.Conflict(new {error="The roster changed. Review the refreshed order."});
        var nodes=tree.Nodes;
        var source=nodes.Find(n=>n.Id==change.Source);
        switch(change.Action)
        {
            case "create":
                var name=change.Name?.Trim();
                var groups=storage.Groups.Where(g=>g.Faction==change.Faction);
                if(name is not {Length:>0 and <=80} || groups.Count()>=128)
                    return Results.BadRequest(new {error="Use a name of up to 80 characters. Each faction can have up to 128 groups."});
                if(groups.Any(g=>string.Equals(g.Name,name,StringComparison.OrdinalIgnoreCase)))
                    return Results.Conflict(new {error="This faction already has a group with that name."});
                var group=new Group(Guid.NewGuid(),name,change.Faction,[]);
                storage.Groups.Add(group);
                nodes.Add(new(group.Id.ToString(),null,"group",name,[]));
                break;
            case "move" when source!=null:
                var parent=nodes.Find(n=>n.Id==change.Parent);
                if(change.Parent!=null && (parent==null || parent.Kind=="squad")) return Results.BadRequest();
                for(var ancestor=parent;ancestor!=null;ancestor=nodes.Find(n=>n.Id==ancestor.Parent))
                    if(ancestor.Id==source.Id) return Results.BadRequest(new {error="A formation cannot contain itself."});
                var before=nodes.Find(n=>n.Id==change.Before);
                if(change.Before!=null && (before==null || before.Parent!=change.Parent || before==source)) return Results.BadRequest();
                nodes.Remove(source);
                nodes.Insert(before==null?nodes.Count:nodes.IndexOf(before),source with {Parent=change.Parent});
                break;
            case "remove" when source?.Kind=="group":
                if(source.Slots.Count!=0 || nodes.Any(n=>n.Parent==source.Id))
                    return Results.Conflict(new {error="Move the contents out before removing this group."});
                storage.Groups.RemoveAll(g=>g.Id.ToString()==source.Id);
                nodes.Remove(source);
                break;
            default: return Results.BadRequest();
        }
        storage.Layouts[change.Faction]=new(tree.Version+1,nodes.Select(n=>new Position(n.Id,n.Parent)).ToList());
        await using var update=new NpgsqlCommand("UPDATE gc.community_events SET roster_groups=$2 WHERE id=$1",conn,tx);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(storage,JsonSerializerOptions.Web));
        await update.ExecuteNonQueryAsync(ct);
        await tx.CommitAsync(ct);
        EventRosterChanges.Publish(id);
        return Results.NoContent();
    }
}
