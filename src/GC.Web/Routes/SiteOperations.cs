using System.Diagnostics;
using System.Text.Json;
using GC.Infrastructure;
using Microsoft.IdentityModel.Tokens;
using Npgsql;

namespace GC.Web;

internal static class SiteOperations
{
    private const string Scheme = "github-operations";
    private const string Audience = "https://new.globalconflicts.net/api/operations";
    private const string Workflow = "burn0ut7/GC-Website-2/.github/workflows/site-operations.yml@refs/heads/main";

    internal static void Configure(WebApplicationBuilder builder)
    {
        builder.Services.AddAuthentication().AddJwtBearer(Scheme, options =>
        {
            options.Authority = "https://token.actions.githubusercontent.com";
            options.Audience = Audience;
            options.MapInboundClaims = false;
            options.TokenValidationParameters.ValidAlgorithms = [SecurityAlgorithms.RsaSha256];
            options.TokenValidationParameters.ClockSkew = TimeSpan.FromSeconds(30);
        });
        builder.Services.AddAuthorizationBuilder().AddPolicy(Scheme, policy => policy
            .AddAuthenticationSchemes(Scheme).RequireAuthenticatedUser()
            .RequireClaim("repository_id", "1442766150").RequireClaim("ref", "refs/heads/main")
            .RequireClaim("workflow_ref", Workflow).RequireClaim("event_name", "workflow_dispatch"));
    }

    // The worker records both handoff timestamps with the same database clock as the queue.
    // Only return aggregates. An absent progress snapshot does not mean no downloads.
    private static async Task<JsonElement> LaunchTimings(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var query = db.CreateCommand("""
            WITH launches AS (
                SELECT requested_at, claimed_at, finished_at,
                    (outcome #>> '{progress,planReady}')::timestamptz AS planned,
                    (outcome #>> '{progress,startupRequested}')::timestamptz AS started,
                    CASE WHEN outcome #> '{progress,startup,mods}' = '[]'::jsonb THEN 'noneObserved'
                         WHEN jsonb_typeof(outcome #> '{progress,startup,mods}') = 'array' THEN 'observed'
                         ELSE 'unknown' END AS downloads
                FROM gc.mission_launch_requests
                WHERE server_id=$1 AND requester_identity LIKE 'website:%' AND status='completed'
                    AND requested_at >= now()-interval '14 days'
                    AND claimed_at >= requested_at AND finished_at >= claimed_at
            ), samples AS (
                SELECT downloads, stage, extract(epoch FROM duration) AS seconds
                FROM launches CROSS JOIN LATERAL (VALUES
                    ('queue',claimed_at-requested_at), ('planning',planned-claimed_at),
                    ('handoff',started-planned), ('startupToReceipt',finished_at-started),
                    ('total',finished_at-requested_at)
                ) AS intervals(stage,duration)
                WHERE duration >= interval '0'
            ), stats AS (
                SELECT coalesce(downloads,'all') AS downloads, stage, count(*) AS runs,
                    round(avg(seconds),2) AS mean,
                    round((percentile_cont(0.5) WITHIN GROUP (ORDER BY seconds))::numeric,2) AS median,
                    round((percentile_cont(0.9) WITHIN GROUP (ORDER BY seconds))::numeric,2) AS p90
                FROM samples GROUP BY GROUPING SETS ((stage),(downloads,stage))
            )
            SELECT coalesce(jsonb_agg(stats ORDER BY downloads,stage),'[]'::jsonb)::text FROM stats
            """);
        query.Parameters.AddWithValue(MissionLaunchQueue.LocalLobby);
        return JsonSerializer.Deserialize<JsonElement>((string)(await query.ExecuteScalarAsync(ct))!);
    }

    internal static void Map(WebApplication app)
    {
        var group = app.MapGroup("/api/operations").RequireAuthorization(Scheme);
        group.MapMethods("/admin-game-chat", ["GET","POST"], AdminGameChat.Setup);
        group.MapMethods("/game-chat", ["GET","POST"], GameChat.Setup);
        group.MapMethods("/server-viewer", ["GET","POST"], ServerViewer.Operation);
        group.MapMethods("/polls", ["GET","POST"], DeveloperPermissions.Polls);
        group.MapMethods("/media", ["GET","POST"], MediaSetup.Operation);
        group.MapMethods("/developer-permissions", ["GET","POST"], DeveloperPermissions.Run);
        group.MapPost("/workshop/resume-timeout/{mod}/{version}",WorkshopAdmin.ResumeTimeout);
        group.MapGet("/diagnostics", Diagnostics.OperationReport);
        group.MapGet("/diagnostics/postgres", PostgresDiagnostics.Report);
        group.MapGet("/diagnostics/administration", AdministrationDiagnostics.Check);
        group.MapGet("/diagnostics/mod-cpu", ModCpuDiagnostics.Sample);
        group.MapGet("/diagnostics/player-status/{hash}", CheckPlayerStatus);
        group.MapGet("/diagnostics/mission-voting", async (NpgsqlDataSource db, GameMissionCatalog catalog, MissionMods mods, CancellationToken ct) =>
        {
            var snapshot = (await catalog.Get(db, null, ct))!;
            var page = JsonSerializer.SerializeToElement(snapshot.Candidates(0));
            var rows = page.GetProperty("rows");
            var ids = new HashSet<Guid>();
            foreach (var row in rows.EnumerateArray())
            {
                var card = JsonSerializer.Deserialize<JsonElement>(row.GetString()!);
                ids.Add(card.GetProperty("id").GetGuid());
            }
            var pinned = await catalog.Get(db, snapshot.Revision, ct);
            // Validate a ballot candidate against the same mod menu and selection rules
            // used for manual launches. Never enqueue or replace a mission in this check.
            object? launchPreview=null;
            if(ids.Count>0 && await mods.Menu(db,ids.First(),ct) is {} menu)
            {
                var library=menu.Mods.Select(m=>m.Id).ToArray();
                var editable=menu.Roots.Except(menu.Locked).ToArray();
                var extra=menu.Packs.Values.SelectMany(p=>p.Mods.Keys).Except(menu.Locked).Except(editable).Distinct().ToArray();
                var other=(menu.Installed??[]).Except(menu.Baseline??[]).Except(menu.Roots).Except(menu.Locked)
                    .Except(menu.Packs.Values.SelectMany(p=>p.Mods.Keys)).ToArray();
                if(other.Length>0)extra=extra.Append(other[0]).ToArray();
                var preview=new LaunchMods(menu.Standard,extra,editable.Take(1).ToArray(),editable.Skip(1).ToArray());
                var sample = menu.Locked.FirstOrDefault() ?? extra.FirstOrDefault();
                if (sample != null) preview = preview with { Versions = new() { [sample]="1.0.19" } };
                var resolved = JsonSerializer.SerializeToElement(preview.Resolve(menu.Roots,menu.Locked,library,menu.Baseline));
                var versionChecked = sample != null && resolved.GetProperty("versions").GetProperty(sample).GetString()=="1.0.19";
                if (sample != null && !versionChecked) throw new InvalidOperationException("Launch version changed during preview.");
                await using var inventory=db.CreateCommand("""
                    SELECT jsonb_array_length(workshop_scenarios) FROM gc.game_host_status
                    WHERE checked_at>now()-interval '2 minutes'
                    """);
                var workshopModes=await inventory.ExecuteScalarAsync(ct) as int?;
                launchPreview=new { versionChecked, sharedVersions=menu.SharedVersions.Pins.Count, missionsVersion=menu.SharedVersions.Pins.GetValueOrDefault("62D55563549DA97C","latest"), workshopModes, packs=menu.Packs.Count, library=library.Length, baseline=menu.Baseline?.Length,
                    installed=menu.Installed?.Length, otherInstalled=other.Length, required=menu.Locked.Length, optional=preview.Optional.Length, excluded=preview.Exclude.Length, added=extra.Length };
            }
            // Only aggregate confirmed website submissions. Preview checks and in-game
            // requests must never count as successful website launches.
            await using var recent=db.CreateCommand("""
                SELECT count(*),count(*) FILTER (WHERE status='completed' AND outcome->>'processId' IS NOT NULL),
                    count(*) FILTER (WHERE status='failed')
                FROM gc.mission_launch_requests
                WHERE requested_at>=now()-interval '24 hours' AND requester_identity LIKE 'website:%'
                    AND jsonb_typeof(manifest->'modSelection')='object'
                """);
            await using var counts=await recent.ExecuteReaderAsync(ct);
            await counts.ReadAsync(ct);
            var websiteLaunches=new { last24Hours=counts.GetInt64(0), completed=counts.GetInt64(1), failed=counts.GetInt64(2) };
            await counts.CloseAsync();
            var launchTimings14Days = await LaunchTimings(db, ct);
            return Results.Ok(new { launchPreview, websiteLaunches, launchTimings14Days, firstPage = rows.GetArrayLength(), distinctMissions = ids.Count,
                pages = snapshot.Pages.Count, bytes = snapshot.Pages.Values.Sum(p => p.Length),
                ballots = snapshot.Ballots.Length, reused = ReferenceEquals(snapshot, pinned) });
        });
        group.MapGet("/diagnostics/capture", async (NpgsqlDataSource db,CancellationToken ct) =>
        {
            await using var retention = db.CreateCommand("SELECT last_seen_at FROM gc.worker_heartbeat WHERE name='replay-retention'");
            var replayRetentionAt = await retention.ExecuteScalarAsync(ct);
            var page = JsonSerializer.SerializeToElement(await MissionCatalog.Sessions(db,null,null,0,ct,status:"incomplete"));
            var sessions = page.GetProperty("sessions");
            if (sessions.GetArrayLength()==0) return Results.Ok(new { incompleteOnPage=0,replayRetentionAt });
            var sample = sessions[0];
            var detail = JsonSerializer.SerializeToElement(await GameRecords.Session(db,sample.GetProperty("serverId").GetGuid(),
                sample.GetProperty("missionId").GetGuid(),ct));
            return Results.Ok(new { incompleteOnPage=sessions.GetArrayLength(),detailStatus=detail.GetProperty("status"),replayRetentionAt });
        });
        group.MapGet("/diagnostics/admin-audit", CheckAdminAudit);
        group.MapGet("/diagnostics/aar-replay", CheckAarReplay);
        group.MapGet("/diagnostics/playback/{server:guid}/{recording:guid}", CheckPlayback);
        group.MapGet("/diagnostics/playback/{server:guid}/{recording:guid}/voice", CheckPlaybackVoice);
        group.MapGet("/diagnostics/session/{server:guid}/{mission:guid}", CheckSession);
        group.MapGet("/admin-action-channel/{receipt:guid}", async (Guid receipt,NpgsqlDataSource db,CancellationToken ct) =>
        {
            await using var query=db.CreateCommand("""
                SELECT message_id,feed_visible,(SELECT max(occurred_at) FROM gc.admin_action_posts
                    WHERE origin='Game' AND feed_visible AND message_id IS NOT NULL)
                FROM gc.admin_action_posts WHERE id=$1
                """);
            query.Parameters.AddWithValue(receipt);
            await using var row=await query.ExecuteReaderAsync(ct);
            if (!await row.ReadAsync(ct)) return Results.NotFound();
            return Results.Ok(new {message=row.IsDBNull(0)?null:row.GetString(0),visible=row.GetBoolean(1),latestPostedGameAction=row.IsDBNull(2)?(DateTime?)null:row.GetDateTime(2)});
        });
        group.MapPost("/admin-action-channel", AdminActionFeed.Provision);
        group.MapPost("/update", (Delegate)((HttpContext http) => Signal(http,110)));
        group.MapPost("/restart", (Delegate)((HttpContext http) => Signal(http,111)));
        group.MapPost("/refresh-missions", async (HttpContext http, NpgsqlDataSource db, CancellationToken ct) =>
        {
            await using var notify = db.CreateCommand("NOTIFY gc_refresh_missions");
            await notify.ExecuteNonQueryAsync(ct);
            await AdminActionFeed.Record(http,"Requested catalog refresh","Mission catalog");
            return Results.Accepted();
        });
    }

    private static async Task<IResult> CheckAarReplay(NpgsqlDataSource db,IConfiguration config,CancellationToken ct)
    {
        if(AarReplayRenderer.EncoderBrowser(config)==null)return Results.Ok(new {error="Missing encoder browser"});
        await using var query=db.CreateCommand("""
            SELECT server_id,recording_id,revision FROM gc.telemetry_batches
            WHERE record_count>0 AND until_ms>from_ms ORDER BY revision,record_count LIMIT 1
            """);
        await using var row=await query.ExecuteReaderAsync(ct);
        if(!await row.ReadAsync(ct))return Results.Ok(new {error="No recording samples available"});
        var server=row.GetGuid(0);var recording=row.GetGuid(1);var revision=row.GetInt32(2);
        await row.CloseAsync();
        try
        {
            using var timeout=CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(85));
            var video=await AarReplayRenderer.Render(db,config,server,recording,timeout.Token,revision);
            return Results.Ok(new {sampledBatches=1,videoBytes=video.Length});
        }
        catch(Exception e) when(!ct.IsCancellationRequested)
        { return Results.Ok(new {error=e.GetType().Name,detail=e.Message}); }
    }

    // Never put player names, account IDs or the list of assigned roles in workflow logs.
    private static async Task<IResult> CheckPlayerStatus(string hash, NpgsqlDataSource db, AccountRoles roles,
        IConfiguration config, CancellationToken ct)
    {
        if (hash=="voter-time")
        {
            // Check the live rolling window without exposing an individual player's hours.
            await using var queryTime=db.CreateCommand("""
                WITH recent AS (
                    SELECT periods * window_range AS gameplay, voting_periods * window_range AS voting
                    FROM gc.eligible_play
                    CROSS JOIN (SELECT tstzmultirange(tstzrange(now()-interval '720 hours',now())) AS window_range) w
                )
                SELECT count(*) FILTER (WHERE voting <> gameplay), bool_and(voting @> gameplay)
                FROM recent WHERE NOT isempty(voting)
                """);
            await using var rowTime=await queryTime.ExecuteReaderAsync(ct);
            await rowTime.ReadAsync(ct);
            var expanded=rowTime.GetInt64(0);
            return Results.Ok(new {expanded,verified=expanded>0 && rowTime.GetBoolean(1)});
        }
        if (hash!="arma-gm" && (hash.Length!=64 || !hash.All(Uri.IsHexDigit))) return Results.BadRequest();
        var guild=config["Discord:GuildId"]??"";
        var lobby=await roles.Lobby(ct);
        if (hash=="arma-gm")
        {
            if (lobby.ArmaGm is not {} gm) return Results.Ok(new { verified=false, reason="role_unavailable" });
            // Prefer an overlapping assignment, without exposing a player's identity.
            await using var sample=db.CreateCommand("""
                SELECT p.identity,d.subject
                FROM gc.discord_member_roles r
                JOIN gc.external_identities d ON d.provider='discord' AND d.user_id=r.user_id AND d.subject=r.subject
                JOIN gc.external_identities s ON s.provider='steam' AND s.user_id=d.user_id
                JOIN gc.verified_game_identities g ON g.steam_id=s.subject
                JOIN gc.mission_players p ON lower(p.identity)=g.identity::text
                LEFT JOIN gc.playtime_roles v ON v.guild_id=r.guild_id
                WHERE r.guild_id=$1 AND r.member AND $2=ANY(r.role_ids)
                  AND EXISTS (SELECT FROM gc.reported_missions x WHERE x.server_id=p.server_id AND x.mission_id=p.mission_id)
                ORDER BY (v.voter_id=ANY(r.role_ids)) DESC, r.observed_at DESC LIMIT 1
                """);
            sample.Parameters.AddWithValue(guild);
            sample.Parameters.AddWithValue(gm.Id);
            string identity,subject;
            await using (var row=await sample.ExecuteReaderAsync(ct))
            {
                if(!await row.ReadAsync(ct)) return Results.Ok(new {verified=false,reason="no_linked_gm",color=gm.Color.ToString("X6")});
                identity=row.GetString(0);
                subject=row.GetString(1);
            }
            var assigned=await roles.Read(db,subject,ct,force:true);
            var badge=(await Participation.Read(db,guild,lobby.Member,identity,null,null,"","Arma GM","status",true,
                0,50,ct,roles.FreshSince,gm.Id,gm.Color)).Players.SingleOrDefault();
            return Results.Ok(new { verified=badge?.Status=="Arma GM" && assigned.Roles.Any(r=>r.Id==gm.Id && r.Color==badge.StatusColor),
                status=badge?.Status,color=badge?.StatusColor?.ToString("X6") });
        }
        await using var query = db.CreateCommand("""
            SELECT DISTINCT identity FROM gc.mission_players JOIN gc.reported_missions USING(server_id,mission_id)
            WHERE encode(sha256(convert_to(regexp_replace(regexp_replace(lower(name),'[^a-z0-9]','','g'),'^the',''),'UTF8')),'hex')=$1
               OR encode(sha256(convert_to(lower(identity),'UTF8')),'hex')=$1
            LIMIT 2
            """);
        query.Parameters.AddWithValue(hash);
        var matches = new List<string>();
        await using (var rows = await query.ExecuteReaderAsync(ct))
            while (await rows.ReadAsync(ct)) matches.Add(rows.GetString(0));
        if (matches.Count!=1) return Results.Ok(new { verified=false, matches=matches.Count });
        async Task<string?> Status() => (await Participation.Read(db,guild,lobby.Member,matches[0],null,null,
            "",null,null,false,0,50,ct,gmId:lobby.ArmaGm?.Id)).Players.SingleOrDefault()?.Status;
        var previous=await Status();
        if (!Guid.TryParse(matches[0],out var id) || await SteamAccounts.Resolve(db,id,ct) is not {} account)
        {
            var reason=id==Guid.Empty ? "invalid_identity" : await SteamAccounts.MissingLinkReason(db,id,ct);
            return Results.Ok(new { verified=previous=="New Guy", linked=false, reason, status=previous });
        }
        var live=await roles.Read(db,account.DiscordId,ct,force:true);
        if (live.Status=="unavailable" || lobby.Member==null)
            return Results.Ok(new { verified=false, linked=true, unavailable=true });
        await using var voter=db.CreateCommand("SELECT voter_id FROM gc.playtime_roles WHERE guild_id=$1");
        voter.Parameters.AddWithValue(guild);
        var voterId=await voter.ExecuteScalarAsync(ct) as string;
        var member=live.Roles.Any(r=>r.Id==lobby.Member);
        var expected=live.Roles.Any(r=>r.Id==lobby.ArmaGm?.Id) ? "Arma GM" :
            live.Roles.Any(r=>r.Id==voterId) ? "Voter" : member ? "Member" : "New Guy";
        var current=await Status();
        return Results.Ok(new { verified=current==expected, linked=true, changed=previous!=current, status=current });
    }

    private static async Task<IResult> CheckAdminAudit(NpgsqlDataSource db,GameWarnings warnings,CancellationToken ct)
    {
        // Operational counts only. Player names, identities, audit details and moderation reasons stay private.
        await using var query=db.CreateCommand("""
            SELECT now(),(SELECT last_seen_at FROM gc.worker_heartbeat WHERE name='scheduler'),
                (SELECT max(received_at) FROM gc.ingest_receipts WHERE stream='session'),
                (SELECT max(processed_at) FROM gc.ingest_receipts WHERE stream='session' AND status='projected'),
                (SELECT count(*) FROM gc.ingest_receipts WHERE stream='session' AND status IN ('failed','rejected')
                    AND received_at>now()-interval '1 day'),
                (SELECT count(*) FROM gc.delivery_failures WHERE stream='session'),
                (SELECT max(occurred_at) FROM gc.admin_action_posts WHERE origin='Game'),
                (SELECT max(occurred_at) FROM gc.admin_action_posts WHERE origin='Game' AND message_id IS NOT NULL);
            SELECT CASE WHEN action IN ('auto-admin','linked-auto-admin','admin-login','admin-tools','session-log','game-master',
                         'gm-take-control','heal','teleport','teleport-result','teleport-group','teleport-group-result',
                         'gear-spawn','vehicle-spawn','gm-spawn','gm-move','gm-repair','gm-resupply')
                        THEN action WHEN action LIKE 'gm-%' THEN 'gm-actions' ELSE 'other' END,
                count(*),count(*) FILTER(WHERE feed_visible),count(*) FILTER(WHERE message_id IS NOT NULL),
                max(occurred_at),count(*) FILTER(WHERE action IN ('auto-admin','linked-auto-admin') AND outcome='accepted')
            FROM gc.admin_action_posts WHERE origin='Game' AND occurred_at>now()-interval '1 day'
            GROUP BY 1 ORDER BY 1
            """);
        await using var rows=await query.ExecuteReaderAsync(ct);
        await rows.ReadAsync(ct);
        DateTime? Time(int index) => rows.IsDBNull(index)?null:rows.GetDateTime(index);
        var pipeline=new {checkedAt=Time(0),workerHeartbeat=Time(1),lastSessionReceived=Time(2),lastSessionProjected=Time(3),
            failedBatchesLastDay=rows.GetInt64(4),sessionDeliveryFailures=rows.GetInt64(5),
            lastGameAudit=Time(6),lastPostedGameAction=Time(7)};
        var actions=new List<object>();
        await rows.NextResultAsync(ct);
        while(await rows.ReadAsync(ct)) actions.Add(new {action=rows.GetString(0),recorded=rows.GetInt64(1),
            eligibleForDiscord=rows.GetInt64(2),posted=rows.GetInt64(3),lastSeen=Time(4),confirmedLegacyGrants=rows.GetInt64(5)});
        await rows.CloseAsync();
        return Results.Ok(new {pipeline,actions,warnings=await warnings.Status(ct)});
    }

    private static async Task<IResult> CheckSession(Guid server, Guid mission, NpgsqlDataSource db, AarReplayPosts replayWorker, CancellationToken ct)
    {
        var summary = await Missions.Summary(db, server, mission, ct);
        if (summary is null) return Results.NotFound();
        var session = JsonSerializer.SerializeToElement(summary);
        await using var query = db.CreateCommand("""
            SELECT 'intake', status, coalesce(error_code,''), count(*) FROM gc.ingest_receipts
              WHERE server_id=$1 AND stream='telemetry' GROUP BY status,error_code
            UNION ALL
            SELECT 'outbox', 'failed', error_code, count(*) FROM gc.delivery_failures
              WHERE server_id=$1 AND stream='telemetry' GROUP BY error_code;
            """);
        query.Parameters.AddWithValue(server);
        await using var reader = await query.ExecuteReaderAsync(ct);
        var serverTelemetry = new List<object>();
        while (await reader.ReadAsync(ct))
            serverTelemetry.Add(new { stage=reader.GetString(0), status=reader.GetString(1), error=reader.GetString(2), batches=reader.GetInt64(3) });
        var recordingFailures = new List<object>();
        await reader.CloseAsync();
        // Only the operator diagnostic scans the server's projected metadata.
        // A cleared delivery queue alone doesn't prove playback has all its records.
        await using var continuity=db.CreateCommand("""
            WITH ordered AS (
                SELECT recording_id, revision, first_sequence, closed,
                    lag(first_sequence::bigint + record_count,1,1) OVER
                        (PARTITION BY recording_id ORDER BY revision) AS expected,
                    type_counts ? 'engine-state' AS engine, type_counts ? 'gap' AS explicit_gap
                FROM gc.telemetry_batches WHERE server_id=$1
            ), replays AS (
                SELECT recording_id, bool_or(closed) AS closed, bool_or(explicit_gap) AS explicit_gap,
                    max(revision)::bigint+1-count(*) AS missing,
                    count(*) FILTER (WHERE first_sequence <> expected) AS breaks,
                    count(*) FILTER (WHERE engine) AS engine_batches
                FROM ordered GROUP BY recording_id
            )
            SELECT count(*), count(*) FILTER (WHERE NOT closed), count(*) FILTER (WHERE missing>0),
                count(*) FILTER (WHERE breaks>0), count(*) FILTER (WHERE explicit_gap),
                count(*) FILTER (WHERE engine_batches>0), coalesce(sum(engine_batches),0)::bigint
            FROM replays
            """);
        continuity.Parameters.AddWithValue(server);
        await using var totals=await continuity.ExecuteReaderAsync(ct);
        await totals.ReadAsync(ct);
        var serverContinuity=new { recordings=totals.GetInt64(0), openRecordings=totals.GetInt64(1),
            withMissingRevisions=totals.GetInt64(2), withSequenceBreaks=totals.GetInt64(3),
            withExplicitGaps=totals.GetInt64(4), withEngineEvents=totals.GetInt64(5), engineBatches=totals.GetInt64(6) };
        await totals.CloseAsync();
        await using var failures=db.CreateCommand("""
            SELECT t.recording_id, f.error_code, count(*), min(f.filename)
            FROM (SELECT DISTINCT recording_id FROM gc.telemetry_batches WHERE server_id=$1 AND mission_id=$2) t
            JOIN gc.delivery_failures f ON f.server_id=$1 AND f.stream='telemetry'
                AND f.filename ~ ('^'||t.recording_id::text||'-telemetry-[0-9]+[.](json|l2t)$')
            GROUP BY t.recording_id,f.error_code ORDER BY t.recording_id,f.error_code
            """);
        failures.Parameters.AddWithValue(server);
        failures.Parameters.AddWithValue(mission);
        await using var rows=await failures.ExecuteReaderAsync(ct);
        while(await rows.ReadAsync(ct))
            recordingFailures.Add(new {recording=rows.GetGuid(0),error=rows.GetString(1),
                batches=rows.GetInt64(2),example=rows.GetString(3)});
        await rows.CloseAsync();
        await using var delivery=db.CreateCommand("""
            SELECT r.aar_status,p.recording_id,p.attempts,p.message_id,r.aar_thread,r.aar_guild,p.last_error,p.first_upload_at
            FROM gc.mission_launch_requests r LEFT JOIN gc.aar_replay_posts p USING(request_id)
            WHERE r.aar_capture_server=$1 AND r.aar_session=$2
            """);
        delivery.Parameters.AddWithValue(server);
        delivery.Parameters.AddWithValue(mission);
        await using var posts=await delivery.ExecuteReaderAsync(ct);
        var replayPosts=new List<object>();
        while(await posts.ReadAsync(ct))
            replayPosts.Add(new {aarStatus=posts.GetString(0),recording=posts.IsDBNull(1)?(Guid?)null:posts.GetGuid(1),
                attempts=posts.IsDBNull(2)?0:posts.GetInt32(2),message=posts.IsDBNull(3)?null:posts.GetString(3),
                thread=posts.IsDBNull(4)?null:posts.GetString(4),guild=posts.IsDBNull(5)?null:posts.GetString(5),renderError=posts.IsDBNull(6)?null:posts.GetString(6),
                uploadStarted= !posts.IsDBNull(7)});
        await posts.CloseAsync();
        await using var launches=db.CreateCommand("""
            SELECT r.status,r.aar_status,r.aar_replay_enabled,r.aar_capture_server=$1,r.aar_session,
                h.started_at-floor(extract(epoch FROM r.claimed_at))::bigint,
                h.started_at-ceil(extract(epoch FROM r.finished_at))::bigint,
                r.manifest->>'scenario',h.header::jsonb->>'scenarioResource',h.header::jsonb->>'scenarioPath',
                r.manifest->'metadata'->>'world',
                (SELECT jsonb_agg(jsonb_build_object('session',other.mission_id,'world',other.world,
                    'resource',other.header::jsonb->>'scenarioResource','path',other.header::jsonb->>'scenarioPath'))
                 FROM gc.mission_batches other WHERE other.server_id=h.server_id AND other.stream='history' AND other.revision=0
                 AND other.started_at BETWEEN floor(extract(epoch FROM r.claimed_at)) AND ceil(extract(epoch FROM r.finished_at))+60)::text
            FROM gc.mission_batches h JOIN gc.mission_launch_requests r ON
                r.claimed_at BETWEEN to_timestamp(h.started_at)-interval '15 minutes' AND to_timestamp(h.started_at)+interval '2 minutes'
            WHERE h.server_id=$1 AND h.mission_id=$2 AND h.stream='history' AND h.revision=0
            ORDER BY r.claimed_at DESC LIMIT 5
            """);
        launches.Parameters.AddWithValue(server);
        launches.Parameters.AddWithValue(mission);
        await using var matches=await launches.ExecuteReaderAsync(ct);
        var nearbyLaunches=new List<object>();
        while(await matches.ReadAsync(ct))
            nearbyLaunches.Add(new {status=matches.GetString(0),aarStatus=matches.IsDBNull(1)?null:matches.GetString(1),
                replayEnabled=matches.GetBoolean(2),serverMatches=!matches.IsDBNull(3)&&matches.GetBoolean(3),
                bound=matches.IsDBNull(4)?(Guid?)null:matches.GetGuid(4),secondsAfterClaim=matches.GetInt64(5),
                secondsAfterFinish=matches.IsDBNull(6)?(long?)null:matches.GetInt64(6),
                scenarioMatches=!matches.IsDBNull(7)&&!matches.IsDBNull(8)&&string.Equals(matches.GetString(7),matches.GetString(8),StringComparison.OrdinalIgnoreCase),
                requestedScenario=matches.IsDBNull(7)?null:matches.GetString(7),requestedWorld=matches.IsDBNull(10)?null:matches.GetString(10),
                startupSessions=matches.IsDBNull(11)?(JsonElement?)null:JsonSerializer.Deserialize<JsonElement>(matches.GetString(11))});
        var history = session.GetProperty("streams").GetProperty("history");
        var phases = new List<string>();
        if (history.TryGetProperty("metadata", out var metadata) && metadata.TryGetProperty("phases", out var entries) &&
            entries.ValueKind == JsonValueKind.Array)
        {
            foreach (var entry in entries.EnumerateArray())
                if (entry.ValueKind == JsonValueKind.Object && entry.TryGetProperty("phase", out var phase) &&
                    phase.ValueKind == JsonValueKind.String && phase.GetString() is { } name)
                    phases.Add(name);
        }
        var latestHeader=history.TryGetProperty("metadata",out var header)?header:default;
        string? HeaderText(string name)=>latestHeader.ValueKind==JsonValueKind.Object &&
            latestHeader.TryGetProperty(name,out var field) && field.ValueKind==JsonValueKind.String ? field.GetString():null;
        return Results.Ok(new { server, mission, phases,replayWorker=replayWorker.State,historyStatus=HeaderText("status"),
            historyScenario=HeaderText("scenarioResource"),historyPath=HeaderText("scenarioPath"),world=HeaderText("world"), recordings=session.GetProperty("recordingIds"),
            sessionReceipts=session.GetProperty("receipts"), recordingFailures, replayPosts, nearbyLaunches, serverTelemetry, serverContinuity });
    }

    private static async Task<IResult> CheckPlayback(Guid server, Guid recording, bool? viewer, bool? catalog, NpgsqlDataSource db,
        IConfiguration configuration, IWebHostEnvironment environment, AccountRoles roles, CancellationToken ct)
    {
        if (catalog == true && viewer == true)
        {
            var sessions = JsonSerializer.SerializeToElement(await MissionCatalog.Sessions(db, recording, server, 0, ct, replayOnly:true));
            var latest = sessions.GetProperty("sessions").EnumerateArray()
                .SelectMany(session => session.GetProperty("recordingIds").EnumerateArray()).FirstOrDefault();
            if (latest.ValueKind != JsonValueKind.String || !latest.TryGetGuid(out recording)) return Results.NotFound();
        }
        var summary = await Recordings.Summary(db, server, recording, ct);
        if (summary is null) return Results.NotFound();
        var info = JsonSerializer.SerializeToElement(summary);
        var archive = configuration["Ingest:ArchivePath"];
        if (string.IsNullOrWhiteSpace(archive) || !Path.IsPathFullyQualified(archive))
            return Results.Problem("Recording archive is unconfigured.", statusCode: 503);
        PrivatePath.EnsureOutsideWebRoot(archive, environment.WebRootPath);
        if(viewer==true)
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(TimeSpan.FromMinutes(4));
            try
            {
                var report=await AarReplayRenderer.Render(db,configuration,server,recording,deadline.Token,viewerCheck:true);
                return Results.Ok(new {recording,viewer=JsonSerializer.Deserialize<JsonElement>(report),expected=info.GetProperty("recordCount"),
                    memberRole=await roles.CheckMemberRole(ct)});
            }
            catch(Exception e) when(!ct.IsCancellationRequested)
            { return Results.Ok(new {error=e.GetType().Name,detail=e.Message}); }
        }
        var sampledRecords = 0;
        if (info.GetProperty("fromMs").ValueKind == JsonValueKind.Number)
        {
            var start = info.GetProperty("fromMs").GetDouble();
            var end = Math.Min(start + 10000, info.GetProperty("untilMs").GetDouble());
            var cursor = 0;
            for (var page = 0; page < 2; page++)
            {
                var sample = await Recordings.Range(db, archive, server, recording, start, end, cursor, 500, ct);
                var window = JsonSerializer.SerializeToElement(sample);
                sampledRecords += window.GetProperty("records").GetArrayLength();
                if (window.GetProperty("nextAfterSequence").ValueKind == JsonValueKind.Null) break;
                cursor = window.GetProperty("nextAfterSequence").GetInt32();
            }
        }
        return Results.Ok(new { status = info.GetProperty("status"), closed = info.GetProperty("closed"),
            recordCount = info.GetProperty("recordCount"), durationMs = info.GetProperty("durationMs"), sampledRecords,
            validatedBatches = info.GetProperty("validatedBatches"), missingBatches = info.GetProperty("missingBatches"),
            sequenceBreaks = info.GetProperty("sequenceBreaks"), droppedRecords = info.GetProperty("droppedRecords"),
            memberRole = await roles.CheckMemberRole(ct) });
    }

    private static async Task<IResult> CheckPlaybackVoice(Guid server, Guid recording, NpgsqlDataSource db,
        IConfiguration configuration, IWebHostEnvironment environment, CancellationToken ct)
    {
        var archive = configuration["Ingest:ArchivePath"];
        if (string.IsNullOrWhiteSpace(archive) || !Path.IsPathFullyQualified(archive))
            return Results.Problem("Recording archive is unconfigured.", statusCode: 503);
        PrivatePath.EnsureOutsideWebRoot(archive, environment.WebRootPath);
        var report = await RecordingVoiceActivity.Read(db, archive, server, recording, ct);
        return report is null ? Results.NotFound() : Results.Ok(report);
    }

    private static async Task<IResult> Signal(HttpContext http,int eventId)
    {
        var source = Environment.GetEnvironmentVariable("GC_IIS_UPDATE_EVENT");
        if (!OperatingSystem.IsWindows() || string.IsNullOrEmpty(source)
            || Environment.GetEnvironmentVariable("GC_MANUAL_UPDATE_EVENT") != "110"
            || (eventId == 111 && Environment.GetEnvironmentVariable("GC_RESTART_EVENT") != "111"))
            return Results.StatusCode(503);
        EventLog.WriteEntry(source, "GitHub operator requested website maintenance", EventLogEntryType.Information, eventId);
        await AdminActionFeed.Record(http,eventId==110 ? "Requested website update" : "Requested website restart","Website");
        return Results.Accepted();
    }
}
