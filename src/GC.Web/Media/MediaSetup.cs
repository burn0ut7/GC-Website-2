using Discord;
using Discord.WebSocket;
using Npgsql;
using System.Text.Json;
using static GC.Web.MediaRooms;

namespace GC.Web;

// Only the signed production workflow can provision media. #media is the
// existing server channel. Its members, topic and history remain in place.
internal static class MediaSetup
{
    internal const string AlertsTopic="Arma Reforger videos and live streams · new.globalconflicts.net/media";

    internal static string? Available(string name,IEnumerable<string> names)
    {
        var used=names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(name)) return name;
        var fallback=name=="Media"?"GC Media":"gc-"+name;
        return used.Contains(fallback)?null:fallback;
    }

    static async Task<string> Create(HttpClient client,string resource,object payload,CancellationToken ct)
    {
        using var response=await client.PostAsJsonAsync($"guilds/{GameChat.Guild}/{resource}",payload,ct);
        response.EnsureSuccessStatusCode();
        var result=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return ulong.Parse(result.GetProperty("id").GetString()!).ToString();
    }

    static async Task<MediaSpace> Provision(HttpClient client,NpgsqlDataSource db,MediaStore store,
        SocketGuild guild,SocketTextChannel target,string role,string alerts,CancellationToken ct)
    {
        await using var saved=db.CreateCommand("SELECT role_id FROM gc.media_spaces WHERE guild_id=$1");
        saved.Parameters.AddWithValue(store.Guild);
        if (await saved.ExecuteScalarAsync(ct) is not string roleId)
        {
            roleId=await Create(client,"roles",new {name=role,permissions="0",mentionable=false,hoist=false},ct);
            await using var pin=db.CreateCommand("INSERT INTO gc.media_spaces(guild_id,role_id,after_message) VALUES($1,$2,$2)");
            pin.Parameters.AddWithValue(store.Guild);
            pin.Parameters.AddWithValue(roleId);
            await pin.ExecuteNonQueryAsync(CancellationToken.None);
        }
        var rules=new[] {
            new {id=store.Guild,type=0,allow=((1UL<<10)|(1UL<<16)).ToString(),deny=NoPosting.ToString()},
            new {id=guild.CurrentUser.Id.ToString(),type=1,allow=Bot.ToString(),deny="0"}
        };
        var alertsId=await Create(client,"channels",new {
            name=alerts,topic=AlertsTopic,type=0,parent_id=target.CategoryId?.ToString(),permission_overwrites=rules
        },ct);
        await using var enable=db.CreateCommand("""
            UPDATE gc.media_spaces SET channel_id=$2,alerts_id=$3,after_message=$4
            WHERE guild_id=$1 AND alerts_id IS NULL
            """);
        enable.Parameters.AddWithValue(store.Guild);
        enable.Parameters.AddWithValue(target.Id.ToString());
        enable.Parameters.AddWithValue(alertsId);
        enable.Parameters.AddWithValue(SnowflakeUtils.ToSnowflake(DateTimeOffset.UtcNow).ToString());
        await enable.ExecuteNonQueryAsync(CancellationToken.None);
        return (await store.Space(ct))!;
    }

    internal static async Task<IResult> Operation(HttpContext http,DiscordRoleGateway gateway,GameChat chat,
        IServiceProvider services,CancellationToken ct)
    {
        var guild=gateway.PollGuild;
        if (guild?.Id!=GameChat.Guild || services.GetService<MediaStore>() is not {} store ||
            store.Guild!=GameChat.Guild.ToString())
            return Results.Conflict(new {error="GC Discord gateway unavailable"});
        var db=services.GetRequiredService<NpgsqlDataSource>();
        var discord=services.GetRequiredService<MediaDiscord>();
        var providers=services.GetRequiredService<MediaProviders>();
        var moderators=await services.GetRequiredService<AccountRoles>().MediaModeratorIds(true,ct);
        var staffPin=services.GetRequiredService<IConfiguration>()["Discord:StaffRoleId"];
        var staffRoles=guild.Roles.Where(r=>!r.IsManaged && !r.IsEveryone &&
            (string.IsNullOrWhiteSpace(staffPin)?r.Name.Trim().Equals("Staff",StringComparison.OrdinalIgnoreCase):
                r.Id.ToString()==staffPin)).ToArray();
        var staff=staffRoles is [var match]?match:null;
        var staffId=staff?.Id.ToString();
        var staffWeb=staffId is not null && moderators.Contains(staffId);
        var me=guild.CurrentUser;
        var bot=me.Id.ToString();
        var setup=HttpMethods.IsPost(http.Request.Method);
        var space=await store.Space(ct);
        var commands=await guild.GetApplicationCommandsAsync();
        var candidates=guild.Channels.Where(c=>c.Name.Equals("media",StringComparison.OrdinalIgnoreCase)
            && c is not SocketCategoryChannel).ToArray();
        var target=candidates is [SocketTextChannel room]?room:null;
        if (target is null)
            return Results.Conflict(new {error="Expected one #media text channel",
                matches=candidates.Select(c=>new {c.Name,kind=c.GetType().Name})});
        var targetId=target.Id.ToString();
        using var client=discord.Bot();
        client.DefaultRequestHeaders.Add("X-Audit-Log-Reason","GC%20website%20media");
        var current=await ReadRoom(client,targetId,ct);
        if (current is not {} source || source.GetProperty("type").GetInt32() is not (0 or 5))
            return Results.Conflict(new {error="Cannot use #media for attachments"});
        var topic=Topic(MediaDiscord.Text(source,"topic"));
        var moving=space is not null && space.Uploads!=targetId;
        var oldEmpty=!moving || await EmptyOriginal(client,space!,space!.Uploads,ct);
        var canSetup=me.GuildPermissions.ManageChannels && me.GuildPermissions.ManageRoles && chat.ContentEnabled
            && topic.Length<=1024 && oldEmpty && staffWeb && staffId!=space?.Role;
        if (setup && !canSetup)
            return Results.Conflict(new {error="Cannot safely configure #media",staffWeb,oldEmpty,topicFits=topic.Length<=1024});
        if (setup && space is null)
        {
            var role=Available("Media",guild.Roles.Select(r=>r.Name));
            var alerts=Available("media-alerts",guild.Channels.Select(c=>c.Name));
            if (role is null || alerts is null || commands.Any(c=>c.Name==MediaCommands.Slash || c.Name==MediaCommands.Menu))
                return Results.Conflict(new {error="Media resources need review",role,alerts});
            space=await Provision(client,db,store,guild,target,role,alerts,ct);
            for (var i=0;i<20 && guild.GetRole(ulong.Parse(space.Role)) is null;i++) await Task.Delay(250,ct);
        }
        var contributor=space is null?null:guild.GetRole(ulong.Parse(space.Role));
        var roleSafe=contributor is {IsManaged:false,IsEveryone:false} && contributor.Permissions.RawValue==0 &&
            me.GuildPermissions.ManageRoles && contributor.Position<me.Hierarchy;
        var news=space is null?null:await ReadRoom(client,space.Alerts,ct);
        if (setup && space is not null)
        {
            if (!roleSafe || news is not {} alerts || MediaDiscord.Text(alerts,"topic")!=AlertsTopic || space.Alerts==targetId)
                return Results.Conflict(new {error="Check the pinned Media role and alert channel"});
            // Only change these three targets. The existing @everyone and all
            // unrelated role and member overwrites remain exactly as configured.
            await Ensure(client,source,bot,1,Bot,ct);
            await Ensure(client,source,space.Role,0,Publish,ct);
            await Ensure(client,source,staffId!,0,Moderate,ct);
            await Ensure(client,alerts,staffId!,0,Moderate,ct);
            if (topic!=MediaDiscord.Text(source,"topic"))
            {
                using var patch=await client.PatchAsJsonAsync($"channels/{targetId}",new {topic},ct);
                patch.EnsureSuccessStatusCode();
            }
            source=(await ReadRoom(client,targetId,ct))!.Value;
            news=await ReadRoom(client,space.Alerts,ct);
            if (!Has(source,space.Role,0,Publish) || !Has(source,staffId!,0,Moderate) || !Has(source,bot,1,Bot) ||
                MediaDiscord.Text(source,"topic")!=topic)
                return Results.Conflict(new {error="Discord did not confirm #media permissions"});
            foreach (var command in MediaCommands.Commands()) await guild.CreateApplicationCommandAsync(command);
            commands=await guild.GetApplicationCommandsAsync();
            if (moving)
            {
                if (!await Switch(db,space,targetId,DateTimeOffset.UtcNow,ct))
                    return Results.Conflict(new {error="There is still media in the original channel"});
                space=await store.Space(ct);
            }
            await discord.Load(ct);
            if (space?.Uploads==targetId && !await Retire(client,db,space,ct))
                return Results.Conflict(new {error="#media is active but the old channel needs review"});
        }
        var registered=commands.Any(c=>c.Name==MediaCommands.Slash && c.Type==ApplicationCommandType.Slash &&
            c.Options.Any(o=>o.Name=="mission" && o.IsAutocomplete==true)) &&
            commands.Any(c=>c.Name==MediaCommands.Menu && c.Type==ApplicationCommandType.Message);
        var staffChannels=staffId is not null && Has(source,staffId,0,Moderate) &&
            news is {} alertRoom && Has(alertRoom,staffId,0,Moderate);
        var intake=space?.Uploads==targetId && Has(source,space.Role,0,Publish) &&
            Has(source,bot,1,Bot) && MediaDiscord.Text(source,"topic")==topic;
        var notifications=news is {} n && MediaDiscord.Text(n,"topic")==AlertsTopic &&
            Override(n,store.Guild,0).Deny==NoPosting && Has(n,bot,1,Bot);
        var retired=await Retired(db,store.Guild,ct) is null;
        var missions=await store.Choices(null,ct);
        var visible=await store.Browse(null,null,null,null,null,0,24,ct);
        var youtubeFeed=await providers.ProbeFeed(ct);
        await using var totals=db.CreateCommand("""
            SELECT (SELECT count(*) FROM gc.media_deletions),
                   (SELECT count(*) FROM gc.media_channels WHERE disconnected_at IS NULL),
                   (SELECT count(*) FROM gc.media_gallery WHERE provider='discord')
            """);
        await using var reader=await totals.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return Results.Ok(new {
            verified=roleSafe && intake && notifications && registered && chat.ContentEnabled && staffWeb && staffChannels && retired,
            configured=space is not null,canSetup,oldEmpty,retired,topicFits=topic.Length<=1024,
            role=contributor?.Name,uploads=space is null?null:guild.GetTextChannel(ulong.Parse(space.Uploads))?.Name,
            alerts=news is {} data?MediaDiscord.Text(data,"name"):null,
            mediaUrl=$"https://discord.com/channels/{store.Guild}/{targetId}",
            roleSafe,intake,notifications,registered,chat.ContentEnabled,moderators=moderators.Length,
            staff=staff?.Name,staffWeb,staffChannels,staffMatches=staffRoles.Length,
            staffAlternatives=staffWeb?[]:guild.Roles.Where(r=>r.Name.Contains("staff",StringComparison.OrdinalIgnoreCase))
                .Select(r=>r.Name).ToArray(),
            youtubeFeed,youtubeLive=providers.YouTubeLive,twitch=providers.TwitchEnabled,
            missions=missions.Length,recent=missions.Count(m=>m.LastPlayed is not null),gallery=visible.Items.Count,
            pendingDeletes=reader.GetInt64(0),channels=reader.GetInt64(1),discordFiles=reader.GetInt64(2)
        });
    }
}
