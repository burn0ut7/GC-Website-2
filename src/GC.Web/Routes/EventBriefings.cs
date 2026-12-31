using System.Security.Claims;
using System.Text.Json;
using System.Text.Json.Nodes;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Mvc;
using Npgsql;
using NpgsqlTypes;

namespace GC.Web;

internal static class EventBriefings
{
    internal sealed record Slot(int Index, string Faction, string Name, string Callsign);
    internal sealed record Holder(Guid ClaimId,string Name,bool Linked=false);
    internal sealed record Page(int Order,string Title,string Content);
    internal sealed record Board(int Revision, int? Commander, int[] Grants, Mark[] Markers, Stroke[] Shapes,
        Page[]? Pages=null,Guid[]? Invitations=null)
    {
        internal static readonly Board Empty = new(0,null,[],[],[]);
    }
    internal sealed record Mark(string IconResource,string IconName,string Label,double[] Position,double Rotation,
        double Size,double MinSize,bool WorldScale,long Color);
    internal sealed record Stroke(string Source,double[] Points,double Width,bool WorldWidth,bool Closed,bool Inverted,long LineColor,long FillColor);
    internal sealed record Edit(Guid MissionId,int EventRevision,int Revision,string Faction,Mark[] Markers,Stroke[] Shapes,JsonElement[]? MarkerEdits=null,Page[]? Pages=null);
    internal sealed record SlotGrant(int Slot,int EventRevision,bool Granted,Guid? ClaimId);
    internal sealed record Assignment(Guid MissionId,int EventRevision,int Revision,string Faction,int Slot);

    internal sealed record Context(Guid MissionId,string Title,int Revision,string World,string Terrain,List<Slot> Slots,
        int Mine,bool Staff,JsonObject Boards,JsonArray? Initial,JsonArray? Roster,Dictionary<int,Holder> Holders,string Scenario="",string EventTitle="")
    {
        internal IEnumerable<string> Factions => Slots.Select(s=>s.Faction).Where(f=>f.Length>0).Distinct();
        internal IEnumerable<JsonObject> Seed(string faction) =>
            Initial?.OfType<JsonObject>().Where(x=>x["factions"] is JsonArray keys &&
                (keys.Count==0 || keys.Any(k=>(string?)k==faction))) ?? [];

        internal IEnumerable<JsonObject> SeedMarkers(string faction)
        {
            foreach(var entry in Seed(faction).Where(x=>(string?)x["kind"]=="marker"))
            {
                if(entry["item"] is not JsonObject item) continue;
                var marker=item.DeepClone().AsObject();
                marker["sourceName"]=(string?)entry["sourceName"] ?? "";
                marker["textColor"]=(long?)entry["textColor"] ?? 0xff000000L;
                marker["alignText"]=(bool?)entry["alignText"] ?? false;
                var yaw=(double?)marker["rotation"] ?? 0;
                marker["rotation"]=((yaw-90)%360+360)%360;
                yield return marker;
            }
        }
        internal IEnumerable<Page> SeedPages(string faction) =>
            Seed(faction).Where(x=>(string?)x["kind"]=="page").Select(x=>x["item"]!.Deserialize<Page>(JsonSerializerOptions.Web)!)
                .GroupBy(p=>p.Order).Where(g=>g.Count()==1).Select(g=>g.First()).OrderBy(p=>p.Order);
        internal int[] Grants(string faction)
        {
            var board=Get(faction);
            return Slots.Where(s=>s.Faction==faction && (board.Grants.Contains(s.Index) ||
                Holders.TryGetValue(s.Index,out var h) && board.Invitations?.Contains(h.ClaimId)==true)).Select(s=>s.Index).ToArray();
        }
        private readonly Dictionary<string,Board> parsed=new();
        internal Board Get(string faction)
        {
            if(!parsed.TryGetValue(faction,out var result))
                parsed[faction]=result=Boards[faction]?.Deserialize<Board>(JsonSerializerOptions.Web) ?? Board.Empty;
            return result;
        }
        internal int? Commander(string faction) => Get(faction).Commander is int index &&
            Slots.Any(s=>s.Faction==faction && s.Index==index) ? index : CatalogCommander(faction);
        internal int? CatalogCommander(string faction)
        {
            foreach(var names in new[] { new[]{"CO","Commanding Officer","Force Commander","Company Commander"},
                new[]{"Platoon Commander","Platoon Leader","Naval Infantry Platoon Leader"} })
            {
                var matches=Slots.Where(s=>s.Faction==faction && names.Contains(s.Name,StringComparer.OrdinalIgnoreCase)).ToArray();
                if(matches.Length>0) return matches.Length==1 ? matches[0].Index : null;
            }
            return null;
        }
        internal bool CanEdit(string faction) => Mine>=0 && Mine<Slots.Count && Slots[Mine].Faction==faction && Commander(faction)==Mine;
        internal bool CanRead(string faction) => Staff || CanEdit(faction) || (Mine>=0 && Mine<Slots.Count &&
            Slots[Mine].Faction==faction && Grants(faction).Contains(Mine));
    }

    internal static async Task<Context?> Load(HttpContext http,Guid id,NpgsqlConnection conn,NpgsqlTransaction? tx,bool staff,bool server=false,bool accessOnly=false)
    {
        Guid user=Guid.Empty;
        if (!server && !Guid.TryParse(http.User.FindFirstValue(ClaimTypes.NameIdentifier),out user)) return null;
        await using var query=new NpgsqlCommand("""
            SELECT e.roster_mission,e.roster_title,e.revision,e.roster::text,
                CASE WHEN $3 THEN (SELECT coalesce(jsonb_object_agg(key,value-'markers'-'shapes'-'pages'),'{}') FROM jsonb_each(e.briefings))
                     ELSE e.briefings END::text,
                m.metadata #>> '{data,world}',m.metadata #>> '{repositoryFacts,terrain,name}',
                CASE WHEN NOT $3 THEN m.metadata #>> '{snapshot,briefingLayers}' END,coalesce(r.slot_no,-1),coalesce(m.world_guid,''),(m.metadata #> '{data,generated,playerSlots}')::text,
                (SELECT coalesce(jsonb_object_agg(c.slot_no,jsonb_build_object('claimId',c.claim_id,'name',
                    coalesce(p.display_name,gc.member_name(c.user_id)))),'{}')::text
                    FROM gc.event_reservations c LEFT JOIN gc.account_preferences p ON p.user_id=c.user_id WHERE c.event_id=e.id),
                coalesce(m.scenario_guid,''),e.title
            FROM gc.community_events e JOIN gc.catalog_missions m ON m.id=e.roster_mission
            LEFT JOIN gc.event_reservations r ON r.event_id=e.id AND r.user_id=$2 WHERE e.id=$1
            """+(tx is null ? "" : " FOR UPDATE OF e"),conn,tx);
        query.Parameters.AddWithValue(id);
        query.Parameters.AddWithValue(user);
        query.Parameters.AddWithValue(accessOnly);
        await using var row=await query.ExecuteReaderAsync(http.RequestAborted);
        if(!await row.ReadAsync(http.RequestAborted)) return null;
        var roster=RosterMetadata.Resolve(row.GetString(3),row.GetString(9),"{}","{}",row.IsDBNull(10)?null:row.GetString(10));
        var slots=ReadSlots(roster);
        return new(row.GetGuid(0),row.GetString(1),row.GetInt32(2),row.IsDBNull(5)?"":row.GetString(5),
            row.IsDBNull(6)?"":row.GetString(6),slots,row.GetInt32(8),staff,JsonNode.Parse(row.GetString(4))!.AsObject(),
            row.IsDBNull(7)?null:JsonNode.Parse(row.GetString(7)) as JsonArray,roster,
            JsonSerializer.Deserialize<Dictionary<int,Holder>>(row.GetString(11),JsonSerializerOptions.Web)!,row.GetString(12),row.GetString(13));
    }

    internal static (string[] Visible,string? Editable,int[] Grants) Access(JsonArray roster,string boards,int mine,bool staff,Dictionary<int,Holder> holders)
    {
        if(!staff && mine<0) return ([],null,[]);
        var slots=ReadSlots(roster);
        var c=new Context(Guid.Empty,"",0,"","",slots,mine,staff,JsonNode.Parse(boards)!.AsObject(),null,roster,holders);
        var editable=c.Factions.FirstOrDefault(c.CanEdit);
        return (c.Factions.Where(c.CanRead).ToArray(),editable,editable==null?[]:c.Grants(editable));
    }

    private static List<Slot> ReadSlots(JsonArray roster) => roster.Select((s,i)=>
        new Slot(i,RosterMetadata.SquadKey(s!).Faction,(string?)s!["name"]??"", (string?)s["callsign"]??"")).ToList();

    internal static async Task<bool> HasAccess(HttpContext http, Guid id,NpgsqlDataSource db,bool staff)
    {
        if(http.User.Identity?.IsAuthenticated!=true) return false;
        await using var conn=await db.OpenConnectionAsync(http.RequestAborted);
        var state=await Load(http,id,conn,null,staff,accessOnly:true);
        return state!=null && state.Factions.Any(state.CanRead);
    }

    internal static void Map(WebApplication app)
    {
        var folder=Path.Combine(AppContext.BaseDirectory,"Pages");
        var page=File.ReadAllText(Path.Combine(folder,"playback.html"));
        var tools=File.ReadAllText(Path.Combine(folder,"briefing-tools.html"));
        page=page.Replace("<title>Playback","<title>Faction briefing").Replace("</head>","<link rel=\"stylesheet\" href=\"/event-briefing.css\"><link rel=\"stylesheet\" href=\"/event-controls.css\"></head>")
            .Replace("field playback-page","field playback-page briefing-page").Replace(">Playback</h1>",">Faction briefing</h1>"+tools);
        app.MapGet("/events/{id:guid}/briefing",async (Guid id,HttpContext http,[FromServices] NpgsqlDataSource db,IAuthorizationService auth)=>{
            http.Response.Headers.CacheControl="private, no-store";
            var staff=(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded;
            if(!await HasAccess(http,id,db,staff)) return Results.Forbid();
            return Results.Content(page,"text/html");
        }).RequireAuthorization();
        app.MapGet("/api/events/{id:guid}/briefing",async (Guid id,string? faction,bool? accessOnly,HttpContext http,[FromServices] NpgsqlDataSource db,IAuthorizationService auth)=>{
            http.Response.Headers.CacheControl="private, no-store";
            var staff=(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded;
            await using var conn=await db.OpenConnectionAsync(http.RequestAborted);
            var context=await Load(http,id,conn,null,staff,accessOnly:accessOnly==true);
            if(context==null) return Results.NotFound();
            var factions=context.Factions.Where(context.CanRead).ToArray();
            faction??=factions.FirstOrDefault(context.CanEdit) ?? factions.FirstOrDefault();
            if(faction==null || !factions.Contains(faction)) return Results.Forbid();
            var board=context.Get(faction);
            var canGrant=context.CanEdit(faction) || staff;
            var allowed=context.Grants(faction);
            var members=context.Slots.Where(s=>s.Faction==faction).Select(s=>new {s.Index,s.Faction,s.Callsign,s.Name,
                holder=context.Holders.GetValueOrDefault(s.Index)?.Name,
                claimId=canGrant?context.Holders.GetValueOrDefault(s.Index)?.ClaimId:null,granted=canGrant && allowed.Contains(s.Index)});
            if(accessOnly==true) return Results.Ok(new {context.MissionId,eventRevision=context.Revision,board.Revision,
                canEdit=context.CanEdit(faction),canGrant,canAssign=staff,commander=context.Commander(faction),slots=canGrant?members:null});
            return Results.Ok(new {context.MissionId,context.Title,eventRevision=context.Revision,context.World,context.Terrain,
                faction,factionName=(string?)context.Roster?[context.Slots.First(s=>s.Faction==faction).Index]?["factionName"] ?? faction,factions,canEdit=context.CanEdit(faction),canAssign=staff,canGrant,
                commander=context.Commander(faction),catalogCommander=context.CatalogCommander(faction),
                slots=canGrant?members:null,
                board.Revision,board.Markers,board.Shapes,initialPages=context.SeedPages(faction),pages=board.Pages??[],
                initialAvailable=context.Initial!=null,
                initialMarkers=context.SeedMarkers(faction),
                initialShapes=context.Seed(faction).Where(x=>(string?)x["kind"]=="shape").Select(x=>x["item"])});
        }).RequireAuthorization();
        app.MapPut("/api/events/{id:guid}/briefing", (Guid id,Edit edit,HttpContext http,[FromServices] NpgsqlDataSource db,
            IAuthorizationService auth,IAntiforgery csrf)=>Save(http,id,db,auth,csrf,edit,null)).RequireAuthorization()
            .WithMetadata(new RequestSizeLimitAttribute(512*1024));
        app.MapPut("/api/events/{id:guid}/roster/{slot:int}/briefing-access",(Guid id,int slot,int revision,bool granted,Guid? claimId,HttpContext http,
            [FromServices] NpgsqlDataSource db,IAuthorizationService auth,IAntiforgery csrf)=>
            Save(http,id,db,auth,csrf,null,null,new SlotGrant(slot,revision,granted,claimId))).RequireAuthorization();
        app.MapPut("/api/events/{id:guid}/briefing/commander",(Guid id,Assignment assignment,HttpContext http,[FromServices] NpgsqlDataSource db,
            IAuthorizationService auth,IAntiforgery csrf)=>Save(http,id,db,auth,csrf,null,assignment)).RequireAuthorization(EventManagementRequirement.Policy);
    }

    private static bool ValidSymbol(string? resource,string? name) => name is {Length:>0 and <=80} && name.All(ch=>char.IsAsciiLetterOrDigit(ch)||ch is '-' or '_')
            && resource is "UI/Textures/Icons/icons_mapMarkersUI.imageset" or "imagesets/Soviet_Tactical_Graphics.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsBlufor.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsCivilian.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsIndfor.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsOpfor.imageset"
                or "UI/Textures/GroupManagement/FlagIcons/GroupFlagsShared.imageset";

    private static bool Valid(Edit e)
    {
        bool Coordinate(double v)=>double.IsFinite(v) && Math.Abs(v)<=1_000_000;
        bool Color(long v)=>v>=int.MinValue && v<=uint.MaxValue;
        static bool Plain(string? text,int bytes) => !string.IsNullOrWhiteSpace(text) &&
            System.Text.Encoding.UTF8.GetByteCount(text)<=bytes && !text.Any(ch=>ch is '<' or '>' || (char.IsControl(ch) && ch is not ('\n' or '\t')));
        if(e.Pages!=null && (e.Pages.Length>41 || e.Pages.Any(p=>p==null || p.Order is not (>=0 and <=32 or >=100 and <=107) ||
            !Plain(p.Title,128) || p.Title.Contains('\n') || !Plain(p.Content,16384)) ||
            e.Pages.Select(p=>p.Order).Distinct().Count()!=e.Pages.Length ||
            e.Pages.Sum(p=>System.Text.Encoding.UTF8.GetByteCount(p.Content))>65536)) return false;
        return e.Markers is {Length:<=512} && e.Markers.All(m=>m!=null && m.Position is {Length:3} && m.Position.All(Coordinate)
            && m.Label is {Length:<=160} && ValidSymbol(m.IconResource,m.IconName)
            && m.Size is >=1 and <=2048 && m.MinSize is >=0 and <=512 && m.Rotation is >=-360 and <=360 && Color(m.Color))
            && e.Shapes is {Length:<=384} && e.Shapes.All(s=>s!=null && s.Source=="tilw" && s.Points is {Length:>=4 and <=8192}
            && s.Points.Length%2==0 && (!s.Closed || s.Points.Length>=6) && s.Points.All(Coordinate) && s.Width is >=0 and <=112.5 && Color(s.LineColor) && Color(s.FillColor));
    }

    private static async Task<IResult> Save(HttpContext http,Guid id,NpgsqlDataSource db,IAuthorizationService auth,IAntiforgery csrf,Edit? edit,Assignment? assignment,SlotGrant? grant=null)
    {
        try { await csrf.ValidateRequestAsync(http); }
        catch(AntiforgeryValidationException) { return Results.BadRequest(); }
        var staff=(await auth.AuthorizeAsync(http.User,http,EventManagementRequirement.Policy)).Succeeded;
        await using var conn=await db.OpenConnectionAsync(http.RequestAborted);
        await using var tx=await conn.BeginTransactionAsync(http.RequestAborted);
        await using var guard=new NpgsqlCommand("SELECT id FROM gc.community_events WHERE id=$1 FOR UPDATE",conn,tx);
        guard.Parameters.AddWithValue(id);
        await guard.ExecuteScalarAsync(http.RequestAborted);
        var c=await Load(http,id,conn,tx,staff);
        if(c==null) return Results.NotFound();
        if(grant!=null && (grant.Slot<0 || grant.Slot>=c.Slots.Count)) return Results.BadRequest();
        var faction=grant!=null ? c.Slots[grant.Slot].Faction : edit?.Faction ?? assignment?.Faction;
        if(faction==null || !c.Factions.Contains(faction) || (assignment!=null ? !staff : !c.CanEdit(faction) && !(grant!=null && staff))) return Results.Forbid();
        var board=c.Get(faction);
        if((edit?.EventRevision ?? assignment?.EventRevision ?? grant!.EventRevision)!=c.Revision ||
            (grant==null && ((edit?.MissionId??assignment!.MissionId)!=c.MissionId || (edit?.Revision??assignment!.Revision)!=board.Revision))) return Results.Conflict(new {error="The briefing or roster changed. Reload to review the current version."});
        if(edit!=null)
        {
            if(!Valid(edit)) return Results.BadRequest(new {error="Invalid briefing."});
            if(edit.MarkerEdits is {Length:>0}) return Results.BadRequest(new {error="Mission-placed markers are read-only. Reload the briefing."});
            if(edit.Pages?.Any(p=>p.Order<100 && !c.SeedPages(faction).Any(seed=>seed.Order==p.Order))==true)
                return Results.Conflict(new {error="A mission page changed. Reload before editing."});
            board=board with {Markers=edit.Markers,Shapes=edit.Shapes,Pages=edit.Pages??board.Pages};
        }
        else if(grant!=null)
        {
            if(grant.Slot==c.Commander(faction)) return Results.BadRequest(new {error="The CO already has briefing access."});
            var holder=c.Holders.GetValueOrDefault(grant.Slot);
            if(grant.ClaimId!=holder?.ClaimId)
                return Results.Conflict(new {error="That player moved. Refresh the roster."});
            if(grant.Granted && holder==null) return Results.Conflict(new {error="Choose a reserved slot."});
            var current=c.Holders.Values.Select(h=>h.ClaimId).ToHashSet();
            var invitations=(board.Invitations??[]).Where(current.Contains).ToHashSet();
            if(grant.Granted) invitations.Add(holder!.ClaimId);
            else if(holder!=null) invitations.Remove(holder.ClaimId);
            board=board with {Grants=board.Grants.Where(i=>i!=grant.Slot).ToArray(),Invitations=invitations.ToArray()};
        }
        else
        {
            if(assignment!.Slot!=-1 && !c.Slots.Any(s=>s.Index==assignment.Slot && s.Faction==faction)) return Results.BadRequest();
            board=board with {Commander=assignment.Slot==-1 ? null : assignment.Slot};
        }
        if(grant==null) board=board with {Revision=board.Revision+1};
        c.Boards[faction]=JsonSerializer.SerializeToNode(board,JsonSerializerOptions.Web);
        await using var update=new NpgsqlCommand("UPDATE gc.community_events SET briefings=$2 WHERE id=$1",conn,tx);
        update.Parameters.AddWithValue(id);
        update.Parameters.AddWithValue(NpgsqlDbType.Jsonb,c.Boards.ToJsonString());
        await update.ExecuteNonQueryAsync(http.RequestAborted);
        await tx.CommitAsync(http.RequestAborted);
        EventRosterChanges.Publish(id);
        return Results.Ok(new {board.Revision});
    }
}
