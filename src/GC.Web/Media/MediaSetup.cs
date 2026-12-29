using Discord;
using Discord.WebSocket;
using Npgsql;
using System.Text.Json;

namespace GC.Web;

// Only the production site-operations workflow can provision these resources.
// Never adopt a channel by name, rewrite unrelated permissions or grant a user a role.
internal static class MediaSetup
{
    const ulong Read = (1UL<<10)|(1UL<<16);
    const ulong Write = (1UL<<11)|(1UL<<15)|(1UL<<38)|(1UL<<35)|(1UL<<36);
    const ulong Publish = Read|(1UL<<11)|(1UL<<15)|(1UL<<31);
    const ulong Bot = Read|(1UL<<11)|(1UL<<13)|(1UL<<14);
    internal const string UploadTopic="Photos and videos posted here appear publicly on new.globalconflicts.net/media · /media or Apps → Tag mission";
    internal const string AlertsTopic="Arma Reforger videos and live streams · new.globalconflicts.net/media";

    internal static string? Available(string name,IEnumerable<string> names)
    {
        var used=names.ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (!used.Contains(name)) return name;
        var fallback=name=="Media"?"GC Media":"gc-"+name;
        return used.Contains(fallback)?null:fallback;
    }

    internal static object[] Rules(string guild,string contributor,string bot,bool uploads)
    {
        List<object> rules=[new {id=guild,type=0,allow=Read.ToString(),deny=Write.ToString()},
            new {id=bot,type=1,allow=Bot.ToString(),deny="0"}];
        if (uploads) rules.Add(new {id=contributor,type=0,allow=Publish.ToString(),deny="0"});
        return rules.ToArray();
    }

    static async Task<string> Create(HttpClient client,string resource,object payload,CancellationToken ct)
    {
        using var response=await client.PostAsJsonAsync($"guilds/{GameChat.Guild}/{resource}",payload,ct);
        response.EnsureSuccessStatusCode();
        var result=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
        return ulong.Parse(result.GetProperty("id").GetString()!).ToString();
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
        var me=guild.CurrentUser;
        var setup=HttpMethods.IsPost(http.Request.Method);
        var space=await store.Space(ct);
        var commands=await guild.GetApplicationCommandsAsync();
        var names=guild.Channels.Select(c=>c.Name).ToArray();
        var uploads=Available("media",names);
        var alerts=Available("media-alerts",names);
        var role=Available("Media",guild.Roles.Select(r=>r.Name));
        var categories=guild.CategoryChannels.Where(c=>string.Concat(c.Name.Where(char.IsLetterOrDigit))
            .Contains("ArmaReforger",StringComparison.OrdinalIgnoreCase)).ToArray();
        var canSetup=me.GuildPermissions.ManageChannels && me.GuildPermissions.ManageRoles && chat.ContentEnabled;
        string? savedRole=null,savedSource=null;
        if (space is null)
        {
            await using var q=db.CreateCommand("SELECT role_id,channel_id FROM gc.media_spaces WHERE guild_id=$1");
            q.Parameters.AddWithValue(store.Guild);
            await using var r=await q.ExecuteReaderAsync(ct);
            if (await r.ReadAsync(ct))
            {
                savedRole=r.GetString(0);
                savedSource=r.IsDBNull(1)?null:r.GetString(1);
                role=guild.GetRole(ulong.Parse(savedRole))?.Name;
                if (savedSource is not null) uploads=guild.GetTextChannel(ulong.Parse(savedSource))?.Name;
            }
        }
        if (setup && space is null)
        {
            if (!canSetup || role is null || uploads is null || alerts is null || categories.Length!=1 ||
                commands.Any(c=>c.Name==MediaCommands.Slash || c.Name==MediaCommands.Menu))
                return Results.Conflict(new {error="Media resources need review",canSetup,role,uploads,alerts,categories=categories.Length});
            using var client=discord.Bot();
            client.DefaultRequestHeaders.Add("X-Audit-Log-Reason","GC%20website%20media");
            async Task Pin(string sql,string id)
            {
                await using var command=db.CreateCommand(sql);
                command.Parameters.AddWithValue(store.Guild);
                command.Parameters.AddWithValue(id);
                if (await command.ExecuteNonQueryAsync(CancellationToken.None)!=1)
                    throw new InvalidOperationException("Media setup changed");
            }
            if (savedRole is null)
            {
                savedRole=await Create(client,"roles",new {name=role,permissions="0",mentionable=false,hoist=false},ct);
                await Pin("INSERT INTO gc.media_spaces(guild_id,role_id,after_message) VALUES($1,$2,$2)",savedRole);
            }
            Task<string> Room(string name,string topic,bool contributions)=>Create(client,"channels",new {
                name,topic,type=0,parent_id=categories[0].Id.ToString(),
                permission_overwrites=Rules(store.Guild,savedRole,me.Id.ToString(),contributions)
            },ct);
            if (savedSource is null)
                await Pin("UPDATE gc.media_spaces SET channel_id=$2,after_message=$2 WHERE guild_id=$1 AND channel_id IS NULL",
                    await Room(uploads,UploadTopic,true));
            await Pin("UPDATE gc.media_spaces SET alerts_id=$2 WHERE guild_id=$1 AND alerts_id IS NULL",
                await Room(alerts,AlertsTopic,false));
            space=await store.Space(ct);
        }
        if (setup && space is not null)
        {
            await discord.Load(ct);
            foreach (var command in MediaCommands.Commands()) await guild.CreateApplicationCommandAsync(command);
            commands=await guild.GetApplicationCommandsAsync();
            for (int i=0;i<20 && guild.GetTextChannel(ulong.Parse(space.Alerts)) is null;i++)
                await Task.Delay(250,ct);
        }
        var registered=commands.Any(c=>c.Name==MediaCommands.Slash && c.Type==ApplicationCommandType.Slash &&
            c.Options.Any(o=>o.Name=="mission" && o.IsAutocomplete==true)) &&
            commands.Any(c=>c.Name==MediaCommands.Menu && c.Type==ApplicationCommandType.Message);
        var contributor=space is null?null:guild.GetRole(ulong.Parse(space.Role));
        var source=space is null?null:guild.GetTextChannel(ulong.Parse(space.Uploads));
        var news=space is null?null:guild.GetTextChannel(ulong.Parse(space.Alerts));
        bool Correct(SocketTextChannel? room,bool upload)
        {
            if (room is null || contributor is null || room.Topic!=(upload?UploadTopic:AlertsTopic)) return false;
            var everyone=room.GetPermissionOverwrite(guild.EveryoneRole);
            var posting=room.GetPermissionOverwrite(contributor);
            var actual=me.GetPermissions(room);
            return everyone?.DenyValue==Write && everyone?.AllowValue==Read &&
                (upload?posting?.AllowValue==Publish:posting is null) &&
                actual.ViewChannel && actual.ReadMessageHistory && actual.SendMessages && actual.EmbedLinks &&
                actual.ManageMessages;
        }
        var roleSafe=contributor is {IsManaged:false} && contributor.Permissions.RawValue==0 &&
            me.GuildPermissions.ManageRoles && contributor.Position<me.Hierarchy;
        var intake=Correct(source,true);
        var notifications=Correct(news,false);
        var missions=await store.Choices(null,ct);
        var visible=await store.Browse(null,null,null,null,null,0,24,ct);
        var moderators=await services.GetRequiredService<AccountRoles>().MediaModeratorIds(true,ct);
        var youtubeFeed=await providers.ProbeFeed(ct);
        await using var totals=db.CreateCommand("""
            SELECT (SELECT count(*) FROM gc.media_deletions),
                   (SELECT count(*) FROM gc.media_channels WHERE disconnected_at IS NULL),
                   (SELECT count(*) FROM gc.media_gallery WHERE provider='discord')
            """);
        await using var reader=await totals.ExecuteReaderAsync(ct);
        await reader.ReadAsync(ct);
        return Results.Ok(new {
            verified=roleSafe && intake && notifications && registered && chat.ContentEnabled && moderators.Length>0,
            configured=space is not null,partial=space is null && savedRole is not null,canSetup,categoryMatches=categories.Length,
            role=contributor?.Name??role,uploads=source?.Name??uploads,alerts=news?.Name??alerts,
            roleSafe,intake,notifications,registered,chat.ContentEnabled,moderators=moderators.Length,
            youtubeFeed,youtubeLive=providers.YouTubeLive,twitch=providers.TwitchEnabled,
            missions=missions.Length,recent=missions.Count(m=>m.LastPlayed is not null),gallery=visible.Items.Count,
            pendingDeletes=reader.GetInt64(0),channels=reader.GetInt64(1),discordFiles=reader.GetInt64(2)
        });
    }
}
