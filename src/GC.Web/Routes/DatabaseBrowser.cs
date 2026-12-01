using Npgsql;
using NpgsqlTypes;

namespace GC.Web;

public static class DatabaseBrowser
{
    // Explicit projections keep credentials and future, unreviewed columns out of the viewer.
    private sealed record Grid(string Name,string Group,string Title,string KeyList,string ColumnList,string Extra="",string? Source=null)
    {
        public string[] Keys => KeyList.Split(' ');
        public string[] Columns => ColumnList.Split(' ');
        public string[] Fields => (ColumnList+" "+Extra+" "+KeyList).Split(' ',StringSplitOptions.RemoveEmptyEntries).Distinct().ToArray();
    }
    private static readonly Grid[] Grids = [
        new("catalog_missions","Game","Missions","id","name author max_players available updated_at","repository scenario_guid world_guid scenario_path description tags metadata source_hash first_seen_at listed"),
        new("catalog_sessions","Game","Plays","server_id mission_id","mission_name started_at link_status","catalog_id metadata",
            "(SELECT s.*,coalesce(m.name,s.metadata->>'missionName') mission_name FROM gc.catalog_sessions s LEFT JOIN gc.catalog_missions m ON m.id=s.catalog_id)"),
        new("mission_players","Game","Player appearances","server_id mission_id identity","name identity revision","counters details"),
        new("session_events","Game","Session events","server_id mission_id sequence","sequence session_seconds event_type actor target","detail"),
        new("catalog_sources","Game","Mission sources","repository","repository branch checked_at succeeded_at","error commit_sha issues"),
        new("mission_launch_requests","Game","Mission launches","request_id","requested_at status requester_identity finished_at","catalog_id server_id claimed_at outcome manifest"),
        new("users","Accounts","Accounts","id","display_name created_at id","",
            "(SELECT u.*,coalesce(nullif(p.display_name,''),(SELECT i.display_name FROM gc.external_identities i WHERE i.user_id=u.id ORDER BY i.linked_at,i.provider LIMIT 1)) display_name FROM gc.users u LEFT JOIN gc.account_preferences p ON p.user_id=u.id)"),
        new("external_identities","Accounts","Linked identities","provider subject","display_name provider subject linked_at","user_id avatar_hash"),
        new("account_preferences","Accounts","Account preferences","user_id","display_name time_zone clock_format video_volume reduce_motion"),
        new("donation_preferences","Accounts","Donation preferences","user_id","user_id anonymous show_amount"),
        new("patreon_connections","Accounts","Patreon connections","user_id","subject support_status checked_at","campaign_id next_check_at"),
        new("game_identity_observations","Accounts","Game identities","identity steam_id server_id","identity steam_id last_seen_at","mission_id first_seen_at"),
        new("ingest_receipts","Capture","Received files","server_id stream recording_id revision","received_at stream status byte_count revision","recording_id server_id sha256 archive_name attempts next_attempt_at error_code processed_at"),
        new("mission_batches","Capture","Mission batches","server_id mission_id stream revision","world stream revision started_at finished","source_complete dropped_records first_sequence last_sequence first_seconds last_seconds header"),
        new("telemetry_batches","Capture","Telemetry batches","server_id recording_id revision","revision record_count from_ms until_ms closed","mission_id header first_sequence dropped_records type_counts spawned_entities"),
        new("delivery_failures","Capture","Delivery failures","server_id stream filename","filename stream attempts error_code next_attempt_at"),
        new("worker_heartbeat","Operations","Worker heartbeat","name","name last_seen_at"),
        new("patreon_campaign_members","Donations","Campaign members","campaign_id subject","subject monthly_cents supporting_since campaign_id"),
        new("patreon_campaign_sync","Donations","Campaign updates","campaign_id","campaign_id checked_at currency")
    ];
    private sealed record Link(string Parent,string Child,string ParentKeys,string ChildKeys,string? ReceiptStream=null);
    private static readonly Link[] Links = [
        new("catalog_sources","catalog_missions","repository","repository"),
        new("catalog_missions","catalog_sessions","id","catalog_id"),
        new("catalog_missions","mission_launch_requests","id","catalog_id"),
        new("catalog_sessions","mission_players","server_id mission_id","server_id mission_id"),
        new("catalog_sessions","session_events","server_id mission_id","server_id mission_id"),
        new("catalog_sessions","mission_batches","server_id mission_id","server_id mission_id"),
        new("catalog_sessions","telemetry_batches","server_id mission_id","server_id mission_id"),
        new("catalog_sessions","game_identity_observations","server_id mission_id","server_id mission_id"),
        new("users","external_identities","id","user_id"),new("users","account_preferences","id","user_id"),
        new("users","donation_preferences","id","user_id"),new("users","patreon_connections","id","user_id"),
        new("patreon_campaign_sync","patreon_campaign_members","campaign_id","campaign_id"),
        new("patreon_connections","patreon_campaign_members","campaign_id subject","campaign_id subject"),
        new("ingest_receipts","telemetry_batches","server_id recording_id revision","server_id recording_id revision","telemetry"),
        new("ingest_receipts","mission_batches","server_id recording_id stream revision","server_id mission_id stream revision")
    ];

    public static void Map(RouteGroupBuilder routes)
    {
        var browser=routes.MapGroup("/database");
        browser.MapGet("",()=>new {tables=Grids.Select(g=>new {g.Name,g.Group,g.Title,g.Keys,g.Columns,g.Fields}),links=Links});
        browser.MapGet("/{table}",Read);
    }

    private static async Task<IResult> Read(HttpContext context,string table,string? search,string? column,string? sort,string? direction,int? offset,bool? detail)
    {
        var grid=Grids.FirstOrDefault(g=>g.Name==table);
        if(grid is null)return Results.NotFound();
        int skip=offset??0;
        if(skip<0 || search?.Length>200 || (column!=null && !grid.Columns.Contains(column)) ||
            (sort!=null && !grid.Columns.Contains(sort)) || direction is not (null or "asc" or "desc"))return Results.BadRequest();
        var db=context.RequestServices.GetService<NpgsqlDataSource>();
        if(db is null)return Results.StatusCode(503);
        await using var query=db.CreateCommand();
        query.CommandTimeout=15;
        var conditions=new List<string>();
        var exact=new HashSet<string>();
        foreach(var filter in context.Request.Query.Where(p=>p.Key.StartsWith("eq.",StringComparison.Ordinal)))
        {
            var field=filter.Key[3..];
            if(!grid.Fields.Contains(field)||filter.Value.Count!=1||filter.Value[0]!.Length>2048)return Results.BadRequest();
            query.Parameters.AddWithValue(NpgsqlDbType.Unknown,filter.Value.ToString());
            conditions.Add($"{field}=${query.Parameters.Count}");
            exact.Add(field);
        }
        if(detail==true && !exact.SetEquals(grid.Keys))return Results.BadRequest();
        if(!string.IsNullOrWhiteSpace(search))
        {
            var fields=column==null?grid.Columns:[column];
            query.Parameters.AddWithValue(search.Trim());
            conditions.Add($"strpos(lower(concat_ws(' ',{string.Join(',',fields)})),lower(${query.Parameters.Count}))>0");
        }
        var projected=detail==true?grid.Fields:grid.Columns.Concat(grid.Keys).Distinct().ToArray();
        var where=conditions.Count==0?"":" WHERE "+string.Join(" AND ",conditions);
        var order=sort==null?"":"t."+sort+(direction=="desc"?" DESC":" ASC")+" NULLS LAST,";
        query.Parameters.AddWithValue(skip);
        // Text preserves bigint precision and exact key values for relationship filters.
        query.CommandText=$"SELECT {string.Join(',',projected.Select(f=>f+"::text"))} FROM {grid.Source??"gc."+grid.Name} t{where} ORDER BY {order}{string.Join(',',grid.Keys.Select(k=>"t."+k))} LIMIT {(detail==true?1:21)} OFFSET ${query.Parameters.Count}";
        var rows=new List<Dictionary<string,string?>>();
        bool more=false;
        try
        {
            await using var reader=await query.ExecuteReaderAsync(context.RequestAborted);
            while(await reader.ReadAsync(context.RequestAborted))
            {
                if(rows.Count==20){more=true;break;}
                var row=new Dictionary<string,string?>();
                for(int i=0;i<projected.Length;i++)row[projected[i]]=reader.IsDBNull(i)?null:reader.GetString(i);
                rows.Add(row);
            }
        }
        catch(PostgresException ex) when(ex.SqlState.StartsWith("22",StringComparison.Ordinal)){return Results.BadRequest();}
        return Results.Ok(new {rows,nextOffset=more?(int?)(skip+20):null});
    }
}
