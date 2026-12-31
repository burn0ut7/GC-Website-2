using System.Text.Json;
using System.Text.Json.Nodes;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

public sealed record CatalogMission(string ScenarioGuid, string WorldGuid, string ScenarioPath,
    string Name, string Author, string Description, string[] Tags, int? MaxPlayers, JsonElement Metadata, string SourceHash, RepositoryMissionFacts? RepositoryFacts=null, JsonArray? BriefingLayers=null, string? BriefingHash=null);

public sealed record MissionDownload(int Count, long? Bytes);
public sealed record MissionModpackSize(long? Bytes, bool Complete, MissionDownload? BeyondCore = null, bool Estimated = false);

public sealed record SessionMapIdentity(string Name, string WorldSuffix);

public static class MissionCatalog
{
    public const string VerifiedRuntimeSql = "coalesce(m.metadata->'data'->>'addonCoverage' = 'runtime', false)";

    public sealed record MediaMission(Guid Id, string Name, string? Map, long? LastPlayed);

    // GC headers carry their launch roots. Native missions also require their
    // owning project, terrain and declared project dependencies.
    public const string AddonRootsSql = $$"""
        ARRAY(
            SELECT DISTINCT upper(root) FROM (
                SELECT jsonb_array_elements_text(nullif(m.metadata->'data'->'requiredAddonIds','null')) AS root
                UNION ALL
                SELECT native.root FROM (
                    SELECT m.metadata->'repositoryFacts'->>'ownerId' AS root
                    UNION ALL SELECT m.metadata->'repositoryFacts'->'terrain'->>'addonId'
                    UNION ALL SELECT jsonb_array_elements_text(nullif(m.metadata->'repositoryFacts'->'packDependencies','null'))
                ) native WHERE lower(m.repository)<>'global-conflicts-arma/gc-reforger-missions'
            ) roots
            WHERE (lower(m.repository)<>'global-conflicts-arma/gc-reforger-missions' OR {{VerifiedRuntimeSql}})
                AND root<>'' AND upper(root) NOT IN ('5614BBCCBB55ED1C','58D0FB3206B6F859','6566A2D70498DA6B')
        )
        """;

    private const string MissionModePrefix = "^(CO[_ -]?TVT|CO[ -]?OP|TVT|TRNG|LOL|TEST|BROKEN)[[:space:]]*";
    private static readonly string DisplayName = $"""
        coalesce(nullif(btrim(regexp_replace(m.name,
            '{MissionModePrefix}(\(([0-9]+([[:space:]]*[-â€“â€”][[:space:]]*[0-9]+)?|âˆž)\)|[0-9]+)[[:space:]]+', '', 'i')), ''), m.name)
        """;

    // Older missions often put their intended group size in the title alone.
    internal static readonly string PlayerRangeFields = $$"""
        CROSS JOIN LATERAL (
            SELECT (m.metadata->'data'->>'minPlayers')::int configured_min,
                regexp_match(m.name,'{{MissionModePrefix}}\(([0-9]{1,5})[[:space:]]*[-â€“â€”][[:space:]]*([0-9]{1,5})\)[[:space:]]+[^[:space:]]','i') title_range
        ) capacity
        CROSS JOIN LATERAL (
            SELECT capacity.title_range[2]::int title_min,
                least(capacity.title_range[3]::int,m.max_players) title_max
        ) slots
        CROSS JOIN LATERAL (
            SELECT capacity.configured_min IS NULL AND capacity.title_range[3]::int <= 10000
                AND slots.title_min BETWEEN 1 AND slots.title_max use_title
        ) legacy
        CROSS JOIN LATERAL (
            SELECT CASE WHEN legacy.use_title THEN slots.title_min ELSE capacity.configured_min END min_players,
                CASE WHEN legacy.use_title THEN slots.title_max ELSE m.max_players END max_players
        ) player_range
        """;

    // Read the categorized metadata alongside legacy tags already stored by the importer.
    internal static readonly string BrowseFields = $$"""
        CROSS JOIN LATERAL (SELECT m.metadata->'data' AS data, m.metadata->'repositoryFacts' AS facts) meta
        CROSS JOIN LATERAL (
            SELECT coalesce(nullif(meta.data->>'map',''),nullif(meta.facts->'terrain'->>'name',''),
                CASE WHEN count(DISTINCT item->>'Name')=1 THEN min(item->>'Name') END) name
            FROM jsonb_array_elements($1::jsonb) item
            WHERE right(lower(replace(meta.data->>'world',chr(92),'/')),length(item->>'WorldSuffix'))=
                lower(replace(item->>'WorldSuffix',chr(92),'/'))
        ) terrain
        CROSS JOIN LATERAL (SELECT {{AddonRootsSql}} AS ids) launch_addons
        CROSS JOIN LATERAL (
            SELECT ARRAY(
                SELECT DISTINCT coalesce(nullif(addon->>'title',''), fallback.name, nullif(addon->>'id',''), declared.name)
                FROM (
                    SELECT jsonb_object_agg(lower(value->>'guid'),value ORDER BY ordinal DESC) AS by_guid
                    FROM jsonb_array_elements(coalesce(nullif(meta.data->'generated'->'loadedAddons','null'),'[]'))
                        WITH ORDINALITY AS addons(value,ordinal)
                    WHERE value->>'guid' IS NOT NULL
                ) addon_labels
                CROSS JOIN LATERAL unnest(launch_addons.ids) AS declared(name)
                CROSS JOIN LATERAL (
                    SELECT addon_labels.by_guid->lower(declared.name) AS addon
                ) label
                LEFT JOIN LATERAL (
                    SELECT CASE upper(declared.name)
                        WHEN '62D55563549DA97C' THEN 'Global Conflicts Missions Dev'
                        ELSE CASE WHEN lower(declared.name)=lower(meta.facts->'terrain'->>'addonId') THEN terrain.name END
                    END AS name
                ) fallback ON true
            ) AS names
        ) mods
        CROSS JOIN LATERAL (
            SELECT coalesce(array_agg(DISTINCT label ORDER BY label), ARRAY[]::text[]) AS names,
                coalesce(array_agg(DISTINCT label ORDER BY label) FILTER (WHERE is_faction), ARRAY[]::text[]) AS factions
            FROM (
                SELECT unnest(m.tags) AS raw, false AS is_faction
                UNION ALL
                SELECT faction, true FROM (
                    SELECT jsonb_array_elements_text(coalesce(nullif(meta.data->'generated'->'factions','null'),'[]')) AS faction
                    UNION SELECT jsonb_object_keys(coalesce(nullif(meta.data->'factionNames','null'),'{}'))
                    UNION SELECT force->>'faction' FROM jsonb_array_elements(coalesce(nullif(meta.data->'forces','null'),'[]')) force
                    UNION SELECT unnest(ARRAY[slot->>'faction',slot->>'loadoutFaction'])
                        FROM jsonb_array_elements(coalesce(nullif(meta.data->'generated'->'playerSlots','null'),'[]')) slot
                ) observed
            ) tag
            CROSS JOIN LATERAL (
                SELECT coalesce(
                    CASE WHEN meta.data->'factionNames'->>raw NOT LIKE '#%' THEN meta.data->'factionNames'->>raw END,
                    $2::jsonb->>(meta.data->'factionNames'->>raw),$2::jsonb->>raw,raw) AS label
            ) translated
            WHERE left(label,1)<>'#' AND lower(label) NOT IN ('','unknown faction','coop','co-op','tvt','cotvt','trng','training','lol','test','testing','broken')
                AND raw !~* '^[a-f0-9]{16}$'
                AND lower(raw) <> lower(coalesce(terrain.name,''))
                AND NOT EXISTS (SELECT 1 FROM unnest(mods.names) mod WHERE lower(mod)=lower(raw))
                AND NOT EXISTS (
                    SELECT 1 FROM jsonb_array_elements_text(coalesce(nullif(meta.data->'mods','null'),'[]')) declared_mod
                    WHERE lower(trim(declared_mod))=lower(trim(raw))
                )
        ) labels
        """;

    public static async Task<object> List(NpgsqlDataSource db, string? search, string? tag, int offset, CancellationToken ct,
        string? sort, bool descending, SessionMapIdentity[] maps, CatalogFilters filters)
    {
        if (offset is < 0 or > 100000 || tag?.Length > 80 || filters.Players is < 1 or > 10000 ||
            new[] {search,filters.Name,filters.Type,filters.Map,filters.Author,filters.Label,filters.Mod}.Any(term=>term?.Length>200))
            throw new ArgumentException("Invalid filter");
        var order = sort switch {
            null or "" => "m.available DESC,lower(display_name)", "name" => "lower(display_name)", "type" => "meta.data->>'missionType'",
            "map" => "terrain.name", "author" => "lower(m.author)", "players" => "m.max_players",
            "plays" => "play_count", "duration" => "plays.average_seconds", "last" => "last_play", _ => throw new ArgumentException("Invalid column")
        };
        var direction=descending?"DESC":"ASC";
        await using var q = db.CreateCommand($"""
            {MissionHistory.Totals}
            SELECT m.id,m.name,m.author,m.tags,m.max_players,m.available,(m.metadata->'data') ||
                jsonb_build_object('repositoryFacts',meta.facts,'requiredAddonIds',launch_addons.ids,'mods',mods.names),m.updated_at,
                coalesce(plays.play_count,0) AS play_count, plays.last_play,
                coalesce(m.scenario_guid,''),m.scenario_path,m.world_guid,m.description,plays.average_seconds,
                title.display_name,terrain.name,labels.names,plays.last_day,coalesce(plays.legacy_plays,0),
                coalesce(plays.native_records,0),coalesce(plays.chart_samples,0)
            FROM gc.catalog_missions m LEFT JOIN plays ON plays.catalog_id=m.id
            {BrowseFields}
            CROSS JOIN LATERAL (SELECT {DisplayName} AS display_name) title
            WHERE m.listed AND ($3='' OR strpos(lower(concat_ws(' ',m.name,m.author,terrain.name,meta.data->>'missionType',
                    CASE meta.data->>'missionType' WHEN 'TRNG' THEN 'Training' WHEN 'TEST' THEN 'Testing' WHEN 'COOP' THEN 'CO-OP' END,
                    array_to_string(m.tags,' '),m.max_players)),lower($3))>0)
                AND ($4='' OR $4=ANY(m.tags))
                AND ($5='' OR strpos(lower(title.display_name),lower($5))>0)
                AND ($6='' OR meta.data->>'missionType'=upper($6))
                AND ($7='' OR CASE WHEN $13 THEN lower(btrim(terrain.name))=lower($7) ELSE strpos(lower(terrain.name),lower($7))>0 END)
                AND ($8='' OR CASE WHEN $13 THEN lower(btrim(m.author))=lower($8) ELSE strpos(lower(m.author),lower($8))>0 END)
                AND ($9 IS NULL OR ($9<=m.max_players AND $9>=coalesce((meta.data->>'minPlayers')::int,1)))
                AND ($10='' OR EXISTS (SELECT 1 FROM unnest(labels.names) label WHERE CASE WHEN $13 THEN lower(btrim(label))=lower($10) ELSE strpos(lower(label),lower($10))>0 END))
                AND ($11='' OR EXISTS (SELECT 1 FROM unnest(mods.names) mod WHERE CASE WHEN $13 THEN lower(btrim(mod))=lower($11) ELSE strpos(lower(mod),lower($11))>0 END))
            ORDER BY {order} {direction} NULLS LAST,m.id LIMIT 51 OFFSET $12
            """);
        AddBrowseParameters(q,maps);
        foreach (var term in new[] {search,tag,filters.Name,filters.Type,filters.Map,filters.Author})
            q.Parameters.AddWithValue(term?.Trim() ?? "");
        q.Parameters.AddWithValue(NpgsqlDbType.Integer,(object?)filters.Players ?? DBNull.Value);
        q.Parameters.AddWithValue(filters.Label?.Trim() ?? "");
        q.Parameters.AddWithValue(filters.Mod?.Trim() ?? "");
        q.Parameters.AddWithValue(offset);
        q.Parameters.AddWithValue(filters.Exact);
        var rows = new List<object>();
        await using var r = await q.ExecuteReaderAsync(ct);
        while (await r.ReadAsync(ct)) {
            if (rows.Count == 50) return new { missions=rows, nextOffset=(int?)(offset+50) };
            rows.Add(new { id=r.GetGuid(0),name=r.GetString(1),author=r.GetString(2),tags=r.GetFieldValue<string[]>(3),
                maxPlayers=r.IsDBNull(4)?(int?)null:r.GetInt32(4),available=r.GetBoolean(5),metadata=DisplayMetadata(r.GetString(6)),
                updatedAt=r.GetDateTime(7),playCount=r.GetInt64(8),lastPlayedAt=r.IsDBNull(9)?(long?)null:r.GetInt64(9),
                scenarioId=r.GetString(10)==""?null:"{"+r.GetString(10)+"}"+r.GetString(11),worldGuid=r.GetString(12),
                description=r.GetString(13),averageSeconds=r.IsDBNull(14)?(double?)null:r.GetDouble(14),displayName=r.GetString(15),
                map=r.IsDBNull(16)?null:r.GetString(16),browseTags=r.GetFieldValue<string[]>(17),
                lastPlayedDay=r.IsDBNull(18)?null:r.GetString(18),legacyPlayCount=r.GetInt64(19),
                nativeRecords=r.GetInt64(20),chartSamples=r.GetInt64(21) });
        }
        return new { missions=rows,nextOffset=(int?)null };
    }

    // Walk only the small row keys between rebuilds. Imports change them at commit.
    public static async Task<string> BrowseRevision(NpgsqlDataSource db, CancellationToken ct)
    {
        await using var query = db.CreateCommand("""
            SELECT md5(coalesce(string_agg(concat_ws(':',m.id,m.source_hash,m.updated_at,m.mission_changed_at,m.available), ',' ORDER BY m.id),''))
            FROM gc.catalog_missions m WHERE m.listed
            """);
        return (string)(await query.ExecuteScalarAsync(ct))!;
    }

    public static async Task<object> Browse(NpgsqlDataSource db, SessionMapIdentity[] maps, CancellationToken ct,
        IReadOnlyDictionary<Guid, MissionModpackSize>? packSizes = null, List<MediaMission>? media = null)
    {
        await using var query = db.CreateCommand($"""
            {MissionHistory.Totals}
            SELECT m.id,title.display_name,
                CASE WHEN char_length(m.description)>360 THEN left(m.description,359)||'â€¦' ELSE m.description END,
                m.author,coalesce(nullif(meta.data->>'missionType',''),
                    CASE WHEN lower(m.repository)='global-conflicts-arma/gc-reforger-training' THEN 'TRNG'
                         WHEN meta.data->>'kind'='test' THEN 'TEST' END),terrain.name,
                player_range.min_players,m.max_players,labels.names,mods.names,
                CASE WHEN m.available OR meta.data->>'kind'='test' THEN NULL
                    WHEN meta.data->>'missingScenarioIdentity'='true' THEN 'Missing scenario ID' ELSE 'Archived' END,
                coalesce(plays.play_count,0),plays.last_play,plays.average_seconds,player_range.max_players,
                meta.data->>'era',labels.factions,meta.data->>'startTime',plays.last_active,
                plays.last_day,coalesce(plays.legacy_plays,0),coalesce(plays.native_records,0),
                coalesce(plays.chart_samples,0),plays.legacy_id,m.first_seen_at,
                coalesce(({MissionVoting.Eligible}) AND lower(m.repository)='global-conflicts-arma/gc-reforger-missions'
                    AND lower(m.scenario_path)<>'missions/templateheader.conf' AND coalesce(meta.data->>'missionType','') NOT IN ('TRNG','SEED','TEST')
                    AND NOT coalesce(plays.legacy_special,false),false),
                m.first_seen_at>baseline.initial_import,m.mission_changed_at
            FROM gc.catalog_missions m LEFT JOIN plays ON plays.catalog_id=m.id
            -- A source's initial transaction timestamps its entire back catalogue
            -- together. Include retired rows so removals cannot move the baseline.
            JOIN (SELECT repository,min(first_seen_at) initial_import FROM gc.catalog_missions GROUP BY repository)
                baseline ON baseline.repository=m.repository
            {BrowseFields}
            {PlayerRangeFields}
            CROSS JOIN LATERAL (SELECT {DisplayName} AS display_name) title
            WHERE m.listed
            ORDER BY m.available DESC,lower(title.display_name),m.id
            """);
        AddBrowseParameters(query,maps);
        var modNames = new List<string>();
        var modIndices = new Dictionary<string,int>(StringComparer.OrdinalIgnoreCase);
        var missions = new List<object>();
        await using var row = await query.ExecuteReaderAsync(ct);
        while (await row.ReadAsync(ct))
        {
            var mods = new List<int>();
            foreach (var value in row.GetFieldValue<string[]>(9))
            {
                var name = value.Trim();
                if (name.Length == 0) continue;
                if (!modIndices.TryGetValue(name,out var index))
                {
                    index = modNames.Count;
                    modIndices.Add(name,index);
                    modNames.Add(name);
                }
                mods.Add(index);
            }

            media?.Add(new(row.GetGuid(0),row.GetString(1),row.IsDBNull(5)?null:row.GetString(5),
                row.IsDBNull(18)?null:row.GetInt64(18)));
            missions.Add(new
            {
                id = row.GetGuid(0), displayName = row.GetString(1), description = row.GetString(2), author = row.GetString(3),
                type = row.IsDBNull(4) ? null : row.GetString(4), map = row.IsDBNull(5) ? null : row.GetString(5),
                minPlayers = row.IsDBNull(6) ? (int?)null : row.GetInt32(6), maxPlayers = row.IsDBNull(7) ? (int?)null : row.GetInt32(7),
                modpackSize = packSizes?.GetValueOrDefault(row.GetGuid(0)),
                tags = row.GetFieldValue<string[]>(8), mods, availability = row.IsDBNull(10) ? null : row.GetString(10),
                playCount = row.GetInt64(11), lastPlayedAt = row.IsDBNull(12) ? (long?)null : row.GetInt64(12),
                averageSeconds = row.IsDBNull(13) ? (double?)null : row.GetDouble(13),
                rangeMaxPlayers = row.IsDBNull(14) ? (int?)null : row.GetInt32(14),
                era = row.IsDBNull(15) ? null : row.GetString(15), factions = row.GetFieldValue<string[]>(16),
                startTime = row.IsDBNull(17) ? null : row.GetString(17),
                lastPlayedDay=row.IsDBNull(19)?null:row.GetString(19),legacyPlayCount=row.GetInt64(20),
                nativeRecords=row.GetInt64(21),chartSamples=row.GetInt64(22),hasLegacyEntry=!row.IsDBNull(23),
                catalogSince=row.GetDateTime(24),regularMission=row.GetBoolean(25),afterInitialSync=row.GetBoolean(26),
                lastUpdated=row.IsDBNull(27)?(DateTime?)null:row.GetDateTime(27)
            });
        }
        return new { missions, modNames };
    }

    public static async Task<object> FilterOptions(NpgsqlDataSource db, SessionMapIdentity[] maps, CancellationToken ct)
    {
        await using var query=db.CreateCommand($"""
            WITH catalog AS MATERIALIZED (
                SELECT terrain.name AS map,m.author,labels.names AS tags,mods.names AS mods
                FROM gc.catalog_missions m {BrowseFields} WHERE m.listed
            )
            SELECT ARRAY(SELECT DISTINCT map FROM catalog WHERE map<>'' ORDER BY map),
                ARRAY(SELECT DISTINCT author FROM catalog WHERE author<>'' ORDER BY author),
                ARRAY(SELECT DISTINCT unnest(tags) AS tag FROM catalog ORDER BY tag),
                ARRAY(SELECT DISTINCT unnest(mods) AS mod FROM catalog ORDER BY mod)
            """);
        AddBrowseParameters(query,maps);
        await using var reader=await query.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new {maps=reader.GetFieldValue<string[]>(0),authors=reader.GetFieldValue<string[]>(1),
            tags=reader.GetFieldValue<string[]>(2),mods=reader.GetFieldValue<string[]>(3)};
    }

    internal static void AddBrowseParameters(NpgsqlCommand query, SessionMapIdentity[] maps)
    {
        query.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(maps));
        query.Parameters.AddWithValue(NpgsqlDbType.Jsonb,EnglishFactionNames);
    }

    public static async Task<object?> Detail(NpgsqlDataSource db, Guid id, CancellationToken ct)
    {
        await using var q=db.CreateCommand($"""
            SELECT repository,coalesce(scenario_guid,''),world_guid,scenario_path,m.name,author,description,tags,m.max_players,
                (coalesce(nullif(meta.data,'null'),jsonb_build_object()) - 'capturedAddonIds')
                || jsonb_build_object('repositoryFacts',meta.facts,'requiredAddonIds',launch_addons.ids,'mods',mods.names)
                || CASE WHEN lower(repository)='global-conflicts-arma/gc-reforger-missions' THEN
                    jsonb_build_object('addonCoverage',CASE WHEN {VerifiedRuntimeSql} THEN 'runtime' ELSE 'unverified' END)
                    ELSE jsonb_build_object() END,available,updated_at,{DisplayName},
                player_range.min_players,player_range.max_players
            FROM gc.catalog_missions m {BrowseFields} {PlayerRangeFields} WHERE m.id=$3
            """);
        AddBrowseParameters(q, []);
        q.Parameters.AddWithValue(id); await using var r=await q.ExecuteReaderAsync(ct);
        if (!await r.ReadAsync(ct)) return null;
        return new { id,repository=r.GetString(0),scenarioGuid=r.GetString(1),worldGuid=r.GetString(2),scenarioId=r.GetString(1)==""?null:"{"+r.GetString(1)+"}"+r.GetString(3),
            scenarioPath=r.GetString(3),name=r.GetString(4),author=r.GetString(5),description=r.GetString(6),tags=r.GetFieldValue<string[]>(7),
            maxPlayers=r.IsDBNull(8)?(int?)null:r.GetInt32(8),metadata=DisplayMetadata(r.GetString(9)),available=r.GetBoolean(10),
            updatedAt=r.GetDateTime(11),displayName=r.GetString(12),
            minPlayers=r.IsDBNull(13)?(int?)null:r.GetInt32(13),rangeMaxPlayers=r.IsDBNull(14)?(int?)null:r.GetInt32(14) };
    }

    public static async Task<object> Status(NpgsqlDataSource db,CancellationToken ct)
    {
        await using var q=db.CreateCommand("SELECT repository,branch,commit_sha,checked_at,succeeded_at,error,issues FROM gc.catalog_sources s WHERE s.repository NOT LIKE 'local/%' OR EXISTS(SELECT 1 FROM gc.catalog_missions m WHERE m.repository=s.repository AND m.listed) ORDER BY repository");
        var sources=new List<object>(); await using(var r=await q.ExecuteReaderAsync(ct))
            while(await r.ReadAsync(ct)) sources.Add(new { repository=r.GetString(0),branch=r.GetString(1),commit=r.IsDBNull(2)?null:r.GetString(2),
                checkedAt=r.IsDBNull(3)?(DateTime?)null:r.GetDateTime(3),succeededAt=r.IsDBNull(4)?(DateTime?)null:r.GetDateTime(4),error=r.IsDBNull(5)?null:r.GetString(5),issues=MissionIssues(r.GetString(0),r.GetString(6)) });
        await using var tags=db.CreateCommand("SELECT DISTINCT unnest(tags) tag FROM gc.catalog_missions WHERE listed ORDER BY tag");
        var values=new List<string>();await using(var r=await tags.ExecuteReaderAsync(ct)) while(await r.ReadAsync(ct))values.Add(r.GetString(0));
        return new { sources,tags=values };
    }

    // Older workers also recorded an invalid-header issue for the non-playable base template.
    private static JsonElement[] MissionIssues(string repository,string json) =>
        (JsonSerializer.Deserialize<JsonElement[]>(json) ?? []).Where(issue =>
            !issue.TryGetProperty("path", out var path) || !CatalogSync.IsLobbyTemplate(repository,path.GetString())).ToArray();

    private static readonly string EnglishFactionNames = ReadFactionNames();
    private static readonly Dictionary<string,string> FactionLabels = new(
        JsonSerializer.Deserialize<Dictionary<string,string>>(EnglishFactionNames)!, StringComparer.OrdinalIgnoreCase);

    private static JsonObject DisplayMetadata(string json)
    {
        var metadata = JsonNode.Parse(json)!.AsObject();
        var labels = metadata["factionNames"] as JsonObject ?? new JsonObject();
        var generated = metadata["generated"];
        void Label(JsonNode? value)
        {
            if (value?.GetValue<string>() is not {Length: > 0} key) return;
            string? name = labels[key]?.GetValue<string>();
            if (!string.IsNullOrWhiteSpace(name) && !name.StartsWith('#') && name != key) return;
            labels[key] = FactionLabels.GetValueOrDefault(name ?? "") ?? FactionLabels.GetValueOrDefault(key) ?? "Unknown faction";
        }
        foreach (var key in generated?["factions"]?.AsArray() ?? []) Label(key);
        foreach (var slot in generated?["playerSlots"]?.AsArray() ?? []) { Label(slot?["faction"]); Label(slot?["loadoutFaction"]); }
        foreach (var force in metadata["forces"]?.AsArray() ?? []) Label(force?["faction"]);
        if (labels.Parent is null) metadata["factionNames"] = labels;
        return metadata;
    }
    private static string ReadFactionNames()
    {
        using var stream=typeof(MissionCatalog).Assembly.GetManifestResourceStream("FactionNames.en.json")!;
        using var reader=new StreamReader(stream);
        return reader.ReadToEnd();
    }

    public static async Task<object> PlaySummary(NpgsqlDataSource db, Guid id, CancellationToken ct)
    {
        await using var query = db.CreateCommand($"""
            {MissionHistory.Totals}
            SELECT coalesce(play_count,0),average_seconds,
                (SELECT count(DISTINCT p.identity) FROM native_records r JOIN gc.mission_players p USING(server_id,mission_id)
                 WHERE r.catalog_id=$1),
                coalesce(legacy_plays,0),coalesce(native_records,0),last_play,last_day,coalesce(chart_samples,0),
                legacy_id
            FROM (SELECT $1::uuid AS catalog_id) a LEFT JOIN plays USING(catalog_id)
            """);
        query.Parameters.AddWithValue(id);
        await using var reader = await query.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return new { plays = reader.GetInt64(0), averageSeconds = reader.IsDBNull(1) ? (double?)null : reader.GetDouble(1),
            recordedPlayers=reader.GetInt64(2),legacyPlayCount=reader.GetInt64(3),nativeRecords=reader.GetInt64(4),
            lastPlayedAt=reader.IsDBNull(5)?(long?)null:reader.GetInt64(5),lastPlayedDay=reader.IsDBNull(6)?null:reader.GetString(6),
            chartSamples=reader.GetInt64(7),legacyId=reader.IsDBNull(8)?null:reader.GetString(8) };
    }

    public static async Task<object> PublicPlays(NpgsqlDataSource db, Guid id, int offset, CancellationToken ct,
        string? status = null, long? since = null, bool includeLinks = false, string? search=null, string? sort=null, bool descending=true)
    {
        if (offset is < 0 or > 100000 || since < 0 || status is not (null or "" or "running" or "completed" or "interrupted" or "crashed" or "incomplete" or "idle" or "recorded" or "legacy"))
            throw new ArgumentException("Invalid play filter");
        if (search?.Length>200) throw new ArgumentException("Invalid search");
        var order = sort switch { null or "" or "date" => "started_at", "duration" => "seconds::double precision",
            "players" => "players", "status" => "state", "outcome" => "coalesce(winners->0->>'team',outcome)",
            _ => throw new ArgumentException("Invalid column") };
        var direction=descending?"DESC":"ASC";
        await using var query = db.CreateCommand($"""
            WITH legacy AS (SELECT * FROM gc.visible_legacy WHERE catalog_id=$1 AND $3 IN ('','legacy')),
            plays AS (SELECT s.started_at,s.metadata->>'observedSeconds' seconds,s.play_status state,s.metadata->>'outcome' outcome,
                s.server_id,s.mission_id,
                CASE WHEN EXISTS (SELECT 1 FROM gc.mission_batches b WHERE b.server_id=s.server_id AND b.mission_id=s.mission_id AND b.stream='stats')
                     THEN (SELECT count(*) FROM gc.mission_players p WHERE p.server_id=s.server_id AND p.mission_id=s.mission_id) END players,
                (SELECT jsonb_agg(jsonb_build_object('team',coalesce($6::jsonb->>f.name,nullif(f.name,''),$6::jsonb->>w.key,w.key,'Unknown faction'),'commander',c.name))
                 FROM jsonb_array_elements_text(s.metadata->'winningFactions') w(key)
                 LEFT JOIN LATERAL (SELECT CASE WHEN value->>'name' LIKE '#%' THEN $6::jsonb->>(value->>'name') ELSE value->>'name' END AS name FROM jsonb_array_elements(s.metadata->'factions')
                     WHERE value->>'key'=w.key LIMIT 1) f ON true
                 LEFT JOIN LATERAL (SELECT value->>'name' AS name FROM jsonb_array_elements(s.metadata->'commanders')
                     WHERE value->>'faction'=w.key AND (value->>'untilSeconds' IS NULL OR (value->>'untilSeconds')::double precision >= (s.metadata->>'observedSeconds')::double precision)
                     ORDER BY (value->>'fromSeconds')::double precision DESC NULLS LAST LIMIT 1) c ON true) winners,
                NULL::text AS day_only,CASE WHEN counted THEN 1 ELSE 0 END AS credit,NULL::text AS event_id,false AS timing_review
            FROM ({MissionHistory.Records}) s WHERE catalog_id=$1 AND $3<>'legacy'
                AND ($3='' OR play_status=$3) AND ($4::bigint IS NULL OR started_at >= $4)
            UNION ALL
            SELECT floor(extract(epoch FROM p.played_at))::bigint,
                CASE WHEN NOT p.timing_review AND p.session_end>p.session_start
                     THEN extract(epoch FROM p.session_end-p.session_start)::text END,
                'legacy',p.outcome,NULL,NULL,NULL,NULL,NULL,1,p.event_id,p.timing_review
            FROM legacy l JOIN gc.legacy_mission_plays p USING(game,source_id)
            WHERE ($4 IS NULL OR extract(epoch FROM p.played_at)>=$4)
                AND ('legacy/'||p.source_id||'/'||p.event_id)<>ALL(l.hidden_plays)
            UNION ALL
            -- A prior total has only a last-known day. Never assign the entire
            -- group's credit to a rolling date window.
            SELECT extract(epoch FROM prior_last_day::timestamp AT TIME ZONE 'UTC')::bigint,
                NULL,'legacy',NULL,NULL,NULL,NULL,NULL,to_char(prior_last_day,'YYYY-MM-DD'),prior_plays,NULL,false
            FROM legacy WHERE prior_plays>0 AND $4 IS NULL
            )
            SELECT * FROM plays WHERE $5='' OR strpos(lower(concat_ws(' ',to_char(to_timestamp(started_at) AT TIME ZONE 'UTC','YYYY-MM-DD Mon DD YYYY HH24:MI'),
                CASE state WHEN 'running' THEN 'In progress' ELSE state END,outcome,players,
                round(seconds::numeric/60)||' min',winners::text)),lower($5))>0
            ORDER BY {order} {direction} NULLS LAST,server_id,mission_id,event_id LIMIT 11 OFFSET $2
            """);
        query.Parameters.AddWithValue(id);
        query.Parameters.AddWithValue(offset);
        query.Parameters.AddWithValue(status ?? "");
        query.Parameters.AddWithValue(NpgsqlDbType.Bigint,(object?)since ?? DBNull.Value);
        query.Parameters.AddWithValue(search ?? "");
        query.Parameters.AddWithValue(NpgsqlDbType.Jsonb,EnglishFactionNames);
        var plays = new List<object>();
        await using var reader = await query.ExecuteReaderAsync(ct);
        while (await reader.ReadAsync(ct))
        {
            if (plays.Count == 10) return new { plays, nextOffset = (int?)(offset + 10) };
            var state = reader.GetString(2);
            plays.Add(new { startedAt = reader.IsDBNull(0) ? (long?)null : reader.GetInt64(0),
                seconds = reader.IsDBNull(1) ? null : reader.GetString(1), running = state == "running", status = state,
                outcome = reader.IsDBNull(3) ? null : reader.GetString(3), recordedPlayers = reader.IsDBNull(6) ? (long?)null : reader.GetInt64(6),
                winners = reader.IsDBNull(7) ? JsonSerializer.SerializeToElement(Array.Empty<object>()) : JsonSerializer.Deserialize<JsonElement>(reader.GetString(7)),
                day=reader.IsDBNull(8)?null:reader.GetString(8),credit=reader.GetInt32(9),timingReview=reader.GetBoolean(11),
                recordUrl = includeLinks && !reader.IsDBNull(4) ? $"/sessions/{reader.GetGuid(4)}/{reader.GetGuid(5)}" : null });
        }
        return new { plays, nextOffset = (int?)null };
    }

    public static async Task<object> Statistics(NpgsqlDataSource db,Guid catalog,Guid? server,CancellationToken ct)
    {
        await using var q=db.CreateCommand($"""
            WITH sessions AS (SELECT * FROM ({MissionSessionLinks.Query}) s WHERE catalog_id=$1 AND ($2::uuid IS NULL OR server_id=$2)),
            players AS (SELECT p.* FROM gc.mission_players p JOIN sessions s USING(server_id,mission_id))
            SELECT (SELECT count(*) FROM sessions),(SELECT count(DISTINCT identity) FROM players),
                (SELECT count(DISTINCT (t.server_id,t.recording_id)) FROM gc.telemetry_batches t JOIN sessions s USING(server_id,mission_id)),
                (SELECT sum((counters::jsonb->>'playSeconds')::double precision) FROM players),
                (SELECT sum((counters::jsonb->>'kills')::bigint) FROM players),
                (SELECT sum((counters::jsonb->>'deaths')::bigint) FROM players)
            """);
        q.Parameters.AddWithValue(catalog);q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)server??DBNull.Value);
        await using var r=await q.ExecuteReaderAsync(ct);await r.ReadAsync(ct);
        return new{sessions=r.GetInt64(0),players=r.GetInt64(1),recordings=r.GetInt64(2),
            playerSeconds=r.IsDBNull(3)?(double?)null:r.GetDouble(3),kills=r.IsDBNull(4)?(decimal?)null:r.GetFieldValue<decimal>(4),deaths=r.IsDBNull(5)?(decimal?)null:r.GetFieldValue<decimal>(5)};
    }

    public static async Task<object> Sessions(NpgsqlDataSource db,Guid? catalog,Guid? server,int offset,CancellationToken ct, string search = "", string sort = "time", bool ascending = false, Guid? user = null, SessionMapIdentity[]? maps = null, long? since = null, long? before = null, string? status = null, bool replayOnly = false)
    {
        var order = sort switch { "time" => "started", "players" => "players", "mission" => "lower(coalesce(m.name,s.metadata->>'missionName'))", "map" => "lower(coalesce(map_identity.name,nullif(m.metadata->'data'->>'map','')))", "outcome" => "lower(coalesce(winner.teams,s.metadata->>'outcome'))", "duration" => "(s.metadata->>'observedSeconds')::double precision", _ => throw new ArgumentException("Invalid sort") };
        if (search.Length > 200) throw new ArgumentException("Invalid search");
        if(offset<0||offset>100000)throw new ArgumentException("Invalid page");
        await using var q=db.CreateCommand($"""
            WITH linked_sessions AS ({MissionSessionLinks.Query}), ids AS (
                SELECT server_id,mission_id FROM linked_sessions WHERE ($1::uuid IS NULL OR catalog_id=$1) AND ($2::uuid IS NULL OR server_id=$2)
                UNION SELECT server_id,mission_id FROM gc.mission_batches WHERE $1 IS NULL AND ($2 IS NULL OR server_id=$2)
                UNION SELECT server_id,mission_id FROM gc.telemetry_batches WHERE $1 IS NULL AND mission_id IS NOT NULL AND ($2 IS NULL OR server_id=$2)
            )
            SELECT i.server_id,i.mission_id,coalesce(s.started_at,b.started_at) AS started,s.metadata,coalesce(s.link_status,'unlinked'),
                ARRAY(SELECT DISTINCT recording_id FROM gc.telemetry_batches t WHERE t.server_id=i.server_id AND t.mission_id=i.mission_id ORDER BY recording_id LIMIT 50),
                m.id,m.name,coalesce(map_identity.name,nullif(m.metadata->'data'->>'map','')),s.play_status,
                CASE WHEN EXISTS (SELECT 1 FROM gc.mission_batches b WHERE b.server_id=i.server_id AND b.mission_id=i.mission_id AND b.stream='stats')
                     THEN (SELECT count(*) FROM gc.mission_players p WHERE p.server_id=i.server_id AND p.mission_id=i.mission_id) END AS players
            FROM ids i LEFT JOIN linked_sessions s USING(server_id,mission_id)
            LEFT JOIN LATERAL (SELECT min(started_at) AS started_at,min(world) AS world FROM gc.mission_batches b WHERE b.server_id=i.server_id AND b.mission_id=i.mission_id) b ON true
            LEFT JOIN gc.catalog_missions m ON m.id=s.catalog_id AND m.listed
            LEFT JOIN LATERAL (
                SELECT CASE WHEN count(DISTINCT entry->>'Name')=1 THEN min(entry->>'Name') END AS name
                FROM jsonb_array_elements($6::jsonb) entry
                WHERE right(lower(replace(coalesce(nullif(s.world_resource,''),m.metadata->'data'->>'world',b.world,''),chr(92),'/')),length(entry->>'WorldSuffix'))=lower(replace(entry->>'WorldSuffix',chr(92),'/'))
            ) map_identity ON true
            LEFT JOIN LATERAL (
                SELECT string_agg(coalesce(CASE WHEN f.name NOT LIKE '#%' THEN nullif(f.name,'') END,
                    $11::jsonb->>f.name,$11::jsonb->>w.key,w.key),' & ' ORDER BY w.position) || ' won' AS teams
                FROM jsonb_array_elements_text(s.metadata->'winningFactions') WITH ORDINALITY w(key,position)
                LEFT JOIN LATERAL (SELECT value->>'name' AS name FROM jsonb_array_elements(s.metadata->'factions')
                    WHERE value->>'key'=w.key LIMIT 1) f ON true
            ) winner ON true
            WHERE ($4='' OR strpos(lower(coalesce(m.name,s.metadata->>'missionName','') || ' ' || coalesce(map_identity.name,nullif(m.metadata->'data'->>'map',''),'') || ' ' || coalesce(s.metadata->>'outcome','') || ' ' || coalesce(winner.teams,'')),lower($4))>0)
                AND ($7::bigint IS NULL OR coalesce(s.started_at,b.started_at)>=$7)
                AND ($8::bigint IS NULL OR coalesce(s.started_at,b.started_at)<$8)
                AND ($9::text IS NULL OR s.play_status=$9)
                AND (NOT $10 OR EXISTS (SELECT 1 FROM gc.telemetry_batches t WHERE t.server_id=i.server_id AND t.mission_id=i.mission_id))
                AND ($5::uuid IS NULL OR EXISTS (
                    SELECT 1 FROM gc.mission_players p
                    JOIN gc.verified_game_identities g ON g.identity::text=p.identity
                    JOIN gc.external_identities e ON e.provider='steam' AND e.subject=g.steam_id
                    WHERE p.server_id=i.server_id AND p.mission_id=i.mission_id AND e.user_id=$5))
            ORDER BY {order} {(ascending ? "ASC" : "DESC")} NULLS LAST,i.server_id,i.mission_id LIMIT 51 OFFSET $3
            """);
        q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)catalog??DBNull.Value);q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)server??DBNull.Value);q.Parameters.AddWithValue(offset);
        q.Parameters.AddWithValue(search);q.Parameters.AddWithValue(NpgsqlDbType.Uuid,(object?)user??DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(maps??[]));
        q.Parameters.AddWithValue(NpgsqlDbType.Bigint,(object?)since??DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlDbType.Bigint,(object?)before??DBNull.Value);
        q.Parameters.AddWithValue(NpgsqlDbType.Text,(object?)status??DBNull.Value);
        q.Parameters.AddWithValue(replayOnly);
        q.Parameters.AddWithValue(NpgsqlDbType.Jsonb,EnglishFactionNames);
        var rows=new List<object>();await using var r=await q.ExecuteReaderAsync(ct);
        while(await r.ReadAsync(ct)) {
            if(rows.Count==50)return new {sessions=rows,nextOffset=(int?)(offset+50)};
            rows.Add(new{serverId=r.GetGuid(0),missionId=r.GetGuid(1),startedAt=r.IsDBNull(2)?(long?)null:r.GetInt64(2),metadata=r.IsDBNull(3)?(JsonElement?)null:JsonSerializer.Deserialize<JsonElement>(r.GetString(3)),linkStatus=r.GetString(4),recordingIds=r.GetFieldValue<Guid[]>(5),
                catalogId=r.IsDBNull(6)?(Guid?)null:r.GetGuid(6),missionName=r.IsDBNull(7)?null:r.GetString(7),map=r.IsDBNull(8)?null:r.GetString(8),status=r.IsDBNull(9)?null:r.GetString(9),recordedPlayers=r.IsDBNull(10)?(long?)null:r.GetInt64(10)});
        }
        return new{sessions=rows,nextOffset=(int?)null};
    }
}
