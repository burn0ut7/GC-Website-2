using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

/// <summary>Server-only admin catalogue and durable requests consumed by the dedicated launch worker.</summary>
public static class MissionSelection
{
    public sealed record Query(string Search, int Offset);
    public sealed record Launch(Guid RequestId, Guid MissionId, string RequesterIdentity);
    public sealed record VoteWinner(Guid RequestId, Guid MissionId);
    private const string VoteRequester = "server:postgame-vote";
    // Each string is an independently bounded reliable game RPC unit; never split a surrogate pair.
    public static object Envelope(object value)
    {
        var json = JsonSerializer.Serialize(value);
        var chunks = new List<string>();
        for (var start = 0; start < json.Length;)
        {
            var length = Math.Min(800, json.Length - start);
            if (char.IsHighSurrogate(json[start + length - 1])) length--;
            chunks.Add(json.Substring(start, length));
            start += length;
        }
        return new { version = 1, chunks };
    }

    public static async Task<object> Browse(NpgsqlDataSource db, Query filter, CancellationToken ct)
    {
        if (filter.Search is null || filter.Search.Length > 200 || filter.Offset < 0 || filter.Offset > 100000)
            throw new ArgumentException("Invalid filter");
        await using var query = db.CreateCommand("""
            SELECT id,name,max_players,metadata->'data'->>'minPlayers',tags,available,listed
            FROM gc.catalog_missions
            WHERE $1='' OR strpos(lower(name||' '||array_to_string(tags,' ')||' '||coalesce(max_players::text,'')||' '||coalesce(metadata->'data'->>'minPlayers','')),lower($1))>0
            ORDER BY name,id LIMIT 26 OFFSET $2
            """);
        query.Parameters.AddWithValue(filter.Search.Trim()); query.Parameters.AddWithValue(filter.Offset);
        var rows = new List<string>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (rows.Count == 25) return Envelope(new { rows, nextOffset = filter.Offset + 25 });
            rows.Add(JsonSerializer.Serialize(new {
                id = reader.GetGuid(0), name = reader.GetString(1),
                maxPlayers = reader.IsDBNull(2) ? 0 : reader.GetInt32(2),
                minPlayers = !reader.IsDBNull(3) && int.TryParse(reader.GetString(3), out var minimum) ? minimum : 0,
                tags = string.Join(" · ", reader.GetFieldValue<string[]>(4)),
                available = reader.GetBoolean(5), listed = reader.GetBoolean(6)
            }));
        }
        return Envelope(new { rows, nextOffset = -1 });
    }

    public static async Task<object?> Detail(NpgsqlDataSource db, Guid id, CancellationToken ct)
    {
        var detail = await MissionCatalog.Detail(db, id, ct);
        if (detail is null) return null;
        var value = JsonSerializer.SerializeToElement(detail);
        var metadata = value.GetProperty("metadata");
        return Envelope(new {
            id, name = value.GetProperty("name").GetString(), description = value.GetProperty("description").GetString(),
            tags = string.Join(" · ", value.GetProperty("tags").Deserialize<string[]>() ?? []),
            available = value.GetProperty("available").GetBoolean(),
            thumbnail = metadata.TryGetProperty("previewResource", out var preview) ? preview.GetString() : "",
            addons = metadata.TryGetProperty("requiredAddonIds", out var addons) ? string.Join(", ", addons.Deserialize<string[]>() ?? []) : ""
        });
    }

    public static async Task<object> Queue(NpgsqlDataSource db, Guid server, Launch request, CancellationToken ct, bool managedLauncher)
        => Envelope(new { status = await QueueStatus(db, server, request, ct, managedLauncher), requestId = request.RequestId });

    public static Task<string> QueueVoteWinner(NpgsqlDataSource db, Guid server, VoteWinner winner, CancellationToken ct, bool managedLauncher)
        => QueueStatus(db, server, new(winner.RequestId, winner.MissionId, VoteRequester), ct, managedLauncher, fromVote: true);

    public static async Task<string?> VoteStatus(NpgsqlDataSource db, Guid server, Guid requestId, CancellationToken ct)
    {
        await using var query = db.CreateCommand("""
            SELECT status FROM gc.mission_launch_requests
            WHERE server_id=$1 AND request_id=$2 AND requester_identity=$3
            """);
        query.Parameters.AddWithValue(server);
        query.Parameters.AddWithValue(requestId);
        query.Parameters.AddWithValue(VoteRequester);
        return await query.ExecuteScalarAsync(ct) as string;
    }

    public static async Task<string> QueueStatus(NpgsqlDataSource db, Guid server, Launch request, CancellationToken ct, bool managedLauncher=false, bool fromVote=false, bool? postToDiscord=null,Guid? eventId=null,
        Func<NpgsqlConnection,NpgsqlTransaction,Task<string>>? eventSnapshot=null, LaunchMods? modSelection=null)
    {
        if (fromVote!=(request.RequesterIdentity==VoteRequester) || request.RequestId == Guid.Empty || request.MissionId == Guid.Empty ||
            string.IsNullOrWhiteSpace(request.RequesterIdentity) || request.RequesterIdentity.Length > 128)
            throw new ArgumentException("Invalid request");
        await using var connection = await db.OpenConnectionAsync(ct);
        await using var transaction = await connection.BeginTransactionAsync(ct);
        // Serialize this server's queue and retries without cancelling an execution already claimed by a worker.
        await using (var gate = new NpgsqlCommand("SELECT pg_advisory_xact_lock(hashtextextended($1,0))", connection, transaction))
        { gate.Parameters.AddWithValue(server.ToString()); await gate.ExecuteNonQueryAsync(ct); }
        await using (var prior = new NpgsqlCommand("SELECT server_id,catalog_id,requester_identity,status,briefing_snapshot->>'eventId',manifest->'requestedMods' FROM gc.mission_launch_requests WHERE request_id=$1", connection, transaction))
        {
            prior.Parameters.AddWithValue(request.RequestId);
            await using var previous = await prior.ExecuteReaderAsync(ct);
            if (await previous.ReadAsync(ct))
            {
                var priorMods=previous.IsDBNull(5)?null:JsonSerializer.Deserialize<LaunchMods>(previous.GetString(5));
                if (JsonSerializer.Serialize(priorMods)!=JsonSerializer.Serialize(modSelection) || previous.GetGuid(0) != server || previous.GetGuid(1) != request.MissionId || previous.GetString(2) != request.RequesterIdentity ||
                    (previous.IsDBNull(4)?null:previous.GetString(4))!=eventId?.ToString())
                    throw new InvalidOperationException("Request identity conflict");
                return previous.GetString(3);
            }
        }
        if (fromVote)
        {
            await using var busy = new NpgsqlCommand("""
                SELECT EXISTS(SELECT 1 FROM gc.mission_launch_requests WHERE server_id=$1 AND status IN ('queued','running'))
                """, connection, transaction);
            busy.Parameters.AddWithValue(server);
            if ((bool)(await busy.ExecuteScalarAsync(ct))!)
                throw new InvalidOperationException("A launch is already pending");
        }
        string scenario, metadata, repository, sourceHash;
        string? resolvedWorld,terrainAddon,owner;
        string[] dependencies;
        var eligibility = fromVote ? MissionVoting.Eligible : "m.available";
        await using (var mission = new NpgsqlCommand($"""
            SELECT scenario_guid,scenario_path,metadata->'data',repository,source_hash,
                metadata->'repositoryFacts'->>'resolvedWorld',metadata->'repositoryFacts'->'terrain'->>'addonId',
                {MissionCatalog.VerifiedRuntimeSql},metadata->'repositoryFacts'->>'ownerId',
                metadata->'repositoryFacts'->'packDependencies'
            FROM gc.catalog_missions m WHERE id=$1 AND {eligibility} FOR SHARE
            """, connection, transaction))
        {
            mission.Parameters.AddWithValue(request.MissionId);
            await using var reader = await mission.ExecuteReaderAsync(ct);
            if (!await reader.ReadAsync(ct)) throw new ArgumentException("Mission unavailable");
            if (reader.IsDBNull(0)) throw new ArgumentException("Mission has no valid scenario");
            var guid = reader.GetString(0); var path = reader.GetString(1);
            if (guid.Length != 16 || !guid.All(Uri.IsHexDigit) || !path.EndsWith(".conf", StringComparison.OrdinalIgnoreCase))
                throw new ArgumentException("Mission has no valid scenario");
            scenario = "{" + guid + "}" + path; metadata = reader.GetString(2);
            repository = reader.GetString(3); sourceHash = reader.GetString(4);
            if (repository.Equals(MissionVoting.LocalRepository, StringComparison.OrdinalIgnoreCase) && !reader.GetBoolean(7))
                throw new ArgumentException("The runtime addon list has not been verified for this mission.");
            resolvedWorld=reader.IsDBNull(5)?null:reader.GetString(5);
            terrainAddon=reader.IsDBNull(6)?null:reader.GetString(6);
            owner = reader.IsDBNull(8) ? null : reader.GetString(8);
            dependencies = reader.IsDBNull(9) ? [] : JsonSerializer.Deserialize<string[]>(reader.GetString(9)) ?? [];
        }
        if(managedLauncher && resolvedWorld is not null)
        {
            // The importer verified this on-disk path against the header's world GUID.
            var fields=System.Text.Json.Nodes.JsonNode.Parse(metadata)!.AsObject();
            fields["world"]=resolvedWorld;
            metadata=fields.ToJsonString();
        }
        using var parsed = JsonDocument.Parse(metadata);
        if (parsed.RootElement.TryGetProperty("missionType", out var type) && type.GetString() == "BROKEN")
            throw new ArgumentException("Mission is marked broken");
        var addons = parsed.RootElement.TryGetProperty("requiredAddonIds", out var declared)
            ? declared.Deserialize<string[]>() ?? [] : [];
        if(managedLauncher && terrainAddon is not null) addons=addons.Append(terrainAddon).Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
        if (!repository.Equals(MissionVoting.LocalRepository, StringComparison.OrdinalIgnoreCase))
        {
            if (owner is { Length: > 0 }) addons = addons.Append(owner).ToArray();
            addons = addons.Concat(dependencies).Distinct(StringComparer.OrdinalIgnoreCase)
                .Where(id => id?.ToUpperInvariant() is not ("5614BBCCBB55ED1C" or "58D0FB3206B6F859" or "6566A2D70498DA6B")).ToArray();
        }
        if (addons.Length > 128 || addons.Any(x => x is null || x.Length != 16 || !x.All(Uri.IsHexDigit)))
            throw new ArgumentException("Invalid addon metadata");
        var gc=repository.Equals(MissionVoting.LocalRepository,StringComparison.OrdinalIgnoreCase);
        var locked=LaunchMods.Protected(gc,owner,terrainAddon,dependencies);
        var profile=ManualMissions.Read(repository,parsed.RootElement);
        var effective=modSelection;
        var shared = managedLauncher ? await LaunchMods.SharedVersions.Read(connection,transaction,server,ct) : null;
        if (effective == null && profile == null && shared?.Pins.Count > 0)
            effective = new LaunchMods(gc,[],[],[]);
        var library=profile!=null || effective!=null ? await LaunchMods.Library(connection,transaction,ct) : null;
        if(profile!=null)
        {
            if(server!=MissionLaunchQueue.LocalLobby)
                throw new ArgumentException("Game modes require the shared website launcher.");
            locked=addons;
            if(modSelection!=null)
            {
                if(modSelection.Revision!=sourceHash) throw new ArgumentException("This profile changed. Reopen Load mission.");
                scenario=profile.Maps.SingleOrDefault(m=>m.ScenarioId==modSelection.ScenarioId)?.ScenarioId
                    ?? throw new ArgumentException("Choose a map from this profile.");
            }
            else
            {
                var key=profile.DefaultPack;
                var extra=key=="mission" ? [] : library!.Choices[key].Mods.Keys.ToArray();
                effective=new LaunchMods(key=="standard",extra,[],[]);
            }
        }
        else if(modSelection?.ScenarioId!=null || modSelection?.Revision!=null)
            throw new ArgumentException("This mission has no map selector.");
        var selection=effective?.Resolve(addons,locked,library!.Ids,library.Baseline?.Keys,shared);
        if (shared != null && modSelection?.VersionRevision != null)
            await shared.Save(connection,transaction,server,request.RequestId,ct);
        if(profile!=null)
        {
            var baseline=effective!.Standard ? library!.Baseline?.Keys.ToArray() ?? [] : [];
            var blocked=baseline.Concat(effective.Include).Except(effective.Exclude,StringComparer.OrdinalIgnoreCase)
                .Intersect(profile.Incompatible,StringComparer.OrdinalIgnoreCase).ToArray();
            if(blocked.Length>0) throw new ArgumentException("Remove incompatible mods: "+string.Join(", ",blocked));
        }
        var manifest = JsonSerializer.Serialize(new {
            requestedMods=modSelection, modSelection=selection,
            scenario, requiredAddonIds = addons.Select(x => x.ToUpperInvariant()).Distinct().ToArray(),
            dependencyResolution = parsed.RootElement.TryGetProperty("generated", out var generated) && generated.TryGetProperty("resourceCoverage", out var coverage)
                ? coverage.GetString() : "declared-only", metadata = parsed.RootElement,
            source = new { repository, sourceHash }, execution = "pending-worker"
        });
        string? snapshot=null;
        if(eventId.HasValue)
        {
            if(eventSnapshot==null) throw new ArgumentException("Event briefing unavailable.");
            snapshot=await eventSnapshot(connection,transaction);
            var json=System.Text.Json.Nodes.JsonNode.Parse(manifest)!.AsObject();
            json["briefingLaunchId"]=request.RequestId.ToString();
            manifest=json.ToJsonString();
        }
        await using (var cancel = new NpgsqlCommand("UPDATE gc.mission_launch_requests SET status='cancelled' WHERE server_id=$1 AND status='queued'", connection, transaction))
        { cancel.Parameters.AddWithValue(server); await cancel.ExecuteNonQueryAsync(ct); }
        await using (var insert = new NpgsqlCommand("INSERT INTO gc.mission_launch_requests(request_id,server_id,catalog_id,requester_identity,manifest,briefing_snapshot) VALUES($1,$2,$3,$4,$5,$6)", connection, transaction))
        {
            insert.Parameters.AddWithValue(request.RequestId); insert.Parameters.AddWithValue(server);
            insert.Parameters.AddWithValue(request.MissionId); insert.Parameters.AddWithValue(request.RequesterIdentity);
            insert.Parameters.AddWithValue(NpgsqlDbType.Jsonb, manifest);
            insert.Parameters.AddWithValue(NpgsqlDbType.Jsonb,(object?)snapshot ?? DBNull.Value); await insert.ExecuteNonQueryAsync(ct);
        }
        if (postToDiscord.HasValue)
        {
            // Keep the last thread across midnight when launches are at most four hours apart.
            // A launch without a post can extend an existing session.
            await using var session = new NpgsqlCommand("""
                WITH previous AS (
                    SELECT aar_day,requested_at FROM gc.mission_launch_requests
                    WHERE server_id=$2 AND requester_identity LIKE 'website:%' AND request_id<>$1
                    ORDER BY requested_at DESC LIMIT 1
                )
                UPDATE gc.mission_launch_requests r SET
                    aar_day=coalesce((SELECT aar_day FROM previous WHERE aar_day=(r.requested_at AT TIME ZONE 'UTC')::date
                        OR r.requested_at-previous.requested_at<=interval '4 hours'),
                        CASE WHEN $3 THEN (r.requested_at AT TIME ZONE 'UTC')::date END),
                    aar_status=CASE WHEN $3 THEN 'pending' END
                WHERE r.request_id=$1
                """, connection, transaction);
            session.Parameters.AddWithValue(request.RequestId);
            session.Parameters.AddWithValue(server);
            session.Parameters.AddWithValue(postToDiscord.Value);
            await session.ExecuteNonQueryAsync(ct);
        }
        await transaction.CommitAsync(ct);
        return "queued";
    }
}
