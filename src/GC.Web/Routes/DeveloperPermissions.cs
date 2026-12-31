using Discord;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GC.Web;

// Restricted to the signed site-operations workflow. No caller-supplied guild,
// role, channel or permission masks. Discord records edits in its audit log.
internal static class DeveloperPermissions
{
    const ulong ManageRoles = 1UL << 28, Administrator = 1UL << 3;
    const ulong Announce = (1UL << 10) | (1UL << 11);
    internal const ulong PollAccess = Announce | MentionAllRoles | (ulong)(ChannelPermission.ReadMessageHistory
        | ChannelPermission.UseApplicationCommands | ChannelPermission.SendPolls
        | ChannelPermission.AttachFiles | ChannelPermission.EmbedLinks);
    // Discord groups all-role mentions with @everyone and @here. Channel only.
    const ulong MentionAllRoles = 1UL << 17;
    const string Guild = "635885194288562206";

    static string Id(JsonElement item) => item.GetProperty("id").GetString()!;
    static string Name(JsonElement item) => item.GetProperty("name").GetString()!;
    static ulong Bits(JsonElement item,string key) => item.ValueKind == JsonValueKind.Undefined
        ? 0 : ulong.Parse(item.GetProperty(key).GetString()!);
    static JsonElement Override(JsonElement channel,string role) =>
        channel.GetProperty("permission_overwrites").EnumerateArray().SingleOrDefault(o =>
            o.GetProperty("type").GetInt32()==0 && Id(o)==role);
    internal static ulong ChannelPermissions(ulong permissions,JsonElement channel,string role)
    {
        if ((permissions & Administrator)!=0) return ulong.MaxValue;
        foreach (var id in new[]{Guild,role})
        {
            var rule=Override(channel,id);
            permissions=(permissions & ~Bits(rule,"deny")) | Bits(rule,"allow");
        }
        return permissions;
    }

    internal static async Task<IResult> Polls(HttpContext http, IConfiguration config, IHttpClientFactory clients,
        DiscordRoleGateway gateway, IServiceProvider services, CancellationToken ct)
    {
        var guild=gateway.PollGuild;
        if (guild?.Id.ToString()!=Guild || config["Discord:GuildId"]!=Guild)
            return Results.Conflict(new {error="Production Discord gateway unavailable."});
        var pin=config["Discord:DeveloperRoleId"];
        var roles=guild.Roles.Where(r=>!r.IsManaged && r.Name.Trim().Equals("Developer",StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(pin)||r.Id.ToString()==pin)).ToArray();
        var rooms=guild.TextChannels.Where(c=>Regex.IsMatch(c.Name,@"^[^\p{L}\p{N}]*polls?[^\p{L}\p{N}]*$",
            RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)).ToArray();
        if (roles.Length!=1 || rooms.Length!=1)
            return Results.Conflict(new {error="Cannot uniquely resolve Developer or polls.",roles=roles.Length,
                channels=guild.Channels.Where(c=>c.Name.Contains("poll",StringComparison.OrdinalIgnoreCase)).Select(c=>c.Name)});
        var room=rooms[0];
        var role=roles[0];
        var id=role.Id.ToString();
        using var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
        client.DefaultRequestHeaders.Add("X-Audit-Log-Reason",Uri.EscapeDataString("Developer access to polls"));
        var path=$"channels/{room.Id}";
        var before=await client.GetFromJsonAsync<JsonElement>(path,ct);
        var rule=Override(before,id);
        var baseline=role.Permissions.RawValue | guild.EveryoneRole.Permissions.RawValue;
        var missing=PollAccess & ~ChannelPermissions(baseline,before,id);
        if (HttpMethods.IsPost(http.Request.Method))
        {
            if (missing!=0)
            {
                using var edit=await client.PutAsJsonAsync($"{path}/permissions/{id}",new {type=0,
                    allow=(Bits(rule,"allow")|missing).ToString(),deny=(Bits(rule,"deny")&~missing).ToString()},ct);
                if (!edit.IsSuccessStatusCode) return Results.Conflict(new {error="Discord denied polls access update.",edit.StatusCode});
            }
            foreach (var command in DiscordPolls.Commands()) await guild.CreateApplicationCommandAsync(command);
        }
        var live=await client.GetFromJsonAsync<JsonElement>(path,ct);
        var after=Override(live,id);
        var preserved=(Bits(after,"allow") & ~missing)==(Bits(rule,"allow") & ~missing)
            && (Bits(after,"deny") & ~missing)==(Bits(rule,"deny") & ~missing);
        var effective=ChannelPermissions(baseline,live,id);
        var developerAccess=(effective&PollAccess)==PollAccess;
        var commands=await guild.GetApplicationCommandsAsync();
        var registered=commands.Any(c=>c.Name=="count") && commands.Any(c=>c.Name==DiscordPolls.Action);
        var db=services.GetRequiredService<Npgsql.NpgsqlDataSource>();
        string? error=null;
        int? answers=null;
        try
        {
            var resolved=await DiscordPolls.Resolve(db,guild,ct);
            var badges=await services.GetRequiredService<AccountRoles>().Lobby(ct);
            if (badges.ArmaGm?.Id!=resolved.Moderator.ToString())
                throw new DiscordPolls.PollError("The player badge and poll use different Arma GM roles.");
            var staff=new DiscordPolls.Row("Staff");
            staff.Add(resolved,[resolved.Moderator,resolved.Voter,resolved.Member]);
            var voters=new DiscordPolls.Row("Eligible");
            voters.Add(resolved,[resolved.Voter,resolved.Member]);
            voters.Add(resolved,[resolved.Member]);
            voters.Add(resolved,[resolved.Admin,resolved.Member]);
            if (staff is not { Moderators:1, Voters:0, Members:0, Admins:0 } ||
                voters is not { Moderators:0, Voters:1, Members:1, Admins:1 } ||
                !DiscordPolls.Format([staff,voters],true).Contains("Winner · Eligible"))
                throw new DiscordPolls.PollError("Production role scoring failed.");
            var messages=await room.GetMessagesAsync(100).FlattenAsync();
            var poll=messages.OfType<IUserMessage>().FirstOrDefault(m=>m.Poll!=null);
            if (poll!=null)
            {
                var rows=await DiscordPolls.Count(db,guild,poll,ct);
                _=DiscordPolls.Format(rows,true);
                answers=rows.Count;
            }
        }
        catch (DiscordPolls.PollError e) { error=e.Message; }
        catch (Exception e) { error=e.GetType().Name; }
        return Results.Ok(new {channel=room.Name,developerAccess,preserved,registered,answers,error,
            mentionAllRoles=(effective & MentionAllRoles)!=0,
            attachFiles=(effective & (ulong)ChannelPermission.AttachFiles)!=0,
            embedLinks=(effective & (ulong)ChannelPermission.EmbedLinks)!=0,
            roleMatches=guild.Roles.Where(r=>Regex.IsMatch(r.Name,@"^(admin|game moderator|arma gm|member|voter)s?$",RegexOptions.IgnoreCase))
                .Select(r=>new {r.Name,id=r.Id.ToString()}),
            verified=developerAccess && preserved && registered && error==null});
    }
    static async Task<IResult> AllChannels(HttpClient client, string path, JsonElement[] roles,
        JsonElement role, bool messages, bool apply, CancellationToken ct)
    {
        const ulong view=(ulong)ChannelPermission.ViewChannel;
        var required=messages ? (ulong)ChannelPermission.ManageMessages : MentionAllRoles;
        var id=Id(role);
        var original=Bits(role,"permissions");
        var everyone=Bits(roles.Single(r=>Id(r)==Guild),"permissions");
        bool Enabled(ulong bits) => (bits & Administrator)!=0 || (bits & required)==required;
        async Task<JsonElement[]> Channels() =>
            await client.GetFromJsonAsync<JsonElement[]>(path+"/channels",ct) ?? [];
        var before=await Channels();
        if (before.Length==0) return Results.Conflict(new {error="No guild channels returned."});
        static string Key(JsonElement c)=>Regex.Replace(Name(c).ToLowerInvariant(),@"[^a-z0-9]","");
        var adminCategories=before.Where(c=>c.GetProperty("type").GetInt32()==4 && Key(c).Contains("admin"))
            .Select(Id).ToHashSet();
        bool AdminChat(JsonElement c)
        {
            if (!messages || c.GetProperty("type").GetInt32()==4) return false;
            var key=Key(c);
            return key is "admintalk" or "adminchat" or "generaladmin" or "admingeneral" or "adminlounge"
                or "adminstalk" or "adminschat" or "generaladmins" or "adminsgeneral"
                || (key is "general" or "talk" or "chat" && c.TryGetProperty("parent_id",out var parent)
                    && parent.GetString() is string category && adminCategories.Contains(category));
        }
        var current=original;
        // A role-level deny keeps admin discussions private without affecting actual Admin role allows.
        ulong Changes(JsonElement c)
        {
            var effective=ChannelPermissions(current|everyone,c,id);
            if (AdminChat(c)) return effective & view;
            if (messages && (effective & view)==0) return 0;
            return required & ~effective;
        }
        var channels=before;
        int writes=0;
        if (apply)
        {
            if (!Enabled(original))
            {
                using var edit=await client.PatchAsJsonAsync($"{path}/roles/{id}",
                    new {permissions=(original|required).ToString()},ct);
                if (!edit.IsSuccessStatusCode)
                    return Results.Conflict(new {error="Discord denied Developer role update.",edit.StatusCode});
            }
            var live=await client.GetFromJsonAsync<JsonElement[]>(path+"/roles",ct) ?? [];
            current=Bits(live.Single(r=>Id(r)==id),"permissions");
            if (!Enabled(current)) return Results.Conflict(new {error="Developer server permissions missing."});
            // Edit categories first so synchronized children inherit the fix.
            foreach (var category in new[]{true,false})
            {
                var previous=writes;
                foreach (var channel in channels)
                {
                    if ((channel.GetProperty("type").GetInt32()==4)!=category) continue;
                    var missing=Changes(channel);
                    if (missing==0) continue;
                    var rule=Override(channel,id);
                    var allow=Bits(rule,"allow");
                    var deny=Bits(rule,"deny");
                    var hide=AdminChat(channel);
                    using var edit=await client.PutAsJsonAsync($"channels/{Id(channel)}/permissions/{id}",new {
                        type=0,allow=(hide ? allow & ~missing : allow | missing).ToString(),
                        deny=(hide ? deny | missing : deny & ~missing).ToString()},ct);
                    if (!edit.IsSuccessStatusCode)
                        return Results.Conflict(new {error="Discord denied channel update.",channel=Id(channel),edit.StatusCode});
                    writes++;
                }
                if (writes!=previous) channels=await Channels();
            }
        }
        var final=channels.ToDictionary(Id);
        var preserved=(current & ~required)==(original & ~required) && before.All(c=>
            final.TryGetValue(Id(c),out var after) && new[]{"allow","deny"}.All(key=>
                ((Bits(Override(c,id),key)^Bits(Override(after,id),key)) & ~(AdminChat(c) ? view : required))==0));
        var blocked=channels.Count(c=>Changes(c)!=0);
        var adminChats=channels.Where(AdminChat).Select(c=>new {channel=Key(c),
            visible=(ChannelPermissions(current|everyone,c,id)&view)!=0}).ToArray();
        var otherAdminRooms=channels.Where(c=>messages && !AdminChat(c) && Key(c).Contains("admin")
            && Regex.IsMatch(Key(c),"talk|general|chat")).Select(c=>new {channel=Key(c),type=c.GetProperty("type").GetInt32()});
        return Results.Ok(new {roleId=id,serverMentions=(current & (MentionAllRoles|Administrator))!=0,
            serverManageMessages=(current & ((ulong)ChannelPermission.ManageMessages|Administrator))!=0,channelsChecked=channels.Length,
            adminChats,otherAdminRooms,blocked,writes,otherPermissionsPreserved=preserved,
            verified=Enabled(current)&&blocked==0&&preserved&&(!messages||adminChats.Length>0)});
    }

    internal static async Task<IResult> Run(HttpContext http, IConfiguration config, IHttpClientFactory clients, CancellationToken ct)
    {
        if (config["Discord:GuildId"]!=Guild || string.IsNullOrWhiteSpace(config["Discord:BotToken"]))
            return Results.Conflict(new { error="Unexpected guild or missing bot." });
        using var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
        var scope=http.Request.Query["scope"].ToString();
        if (scope is not ("" or "mentions" or "messages")) return Results.BadRequest();
        var messages=scope=="messages";
        var mentions=scope=="mentions";
        client.DefaultRequestHeaders.Add("X-Audit-Log-Reason",Uri.EscapeDataString(messages
            ? "GC Developer moderation in visible channels and admin chat privacy" : mentions
            ? "GC Developer role mentions in all channels" : "GC Developer role management, announcements and role mentions"));
        var apply=HttpMethods.IsPost(http.Request.Method);
        var path=$"guilds/{Guild}";
        var roles=await client.GetFromJsonAsync<JsonElement[]>(path+"/roles",ct) ?? [];
        var pin=config["Discord:DeveloperRoleId"];
        var matches=roles.Where(r=>Name(r).Trim().Equals("Developer",StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(pin)||Id(r)==pin) && !r.GetProperty("managed").GetBoolean()).ToArray();
        if (matches.Length!=1) return Results.Conflict(new {error="Developer role could not be uniquely resolved."});
        var role=matches[0];
        if (mentions || messages) return await AllChannels(client,path,roles,role,messages,apply,ct);
        var id=Id(role);
        var bot=await client.GetFromJsonAsync<JsonElement>("users/@me",ct);
        var self=await client.GetFromJsonAsync<JsonElement>($"{path}/members/{Id(bot)}",ct);
        var ids=self.GetProperty("roles").EnumerateArray().Select(r=>r.GetString()).ToHashSet();
        var highest=roles.Where(r=>ids.Contains(Id(r)) || Id(r)==Guild)
            .MaxBy(r=>r.GetProperty("position").GetInt32());
        var channels=await client.GetFromJsonAsync<JsonElement[]>(path+"/channels",ct) ?? [];
        var rooms=channels.Where(c=>c.GetProperty("type").GetInt32() is 0 or 5 &&
            Regex.IsMatch(Name(c),@"^[^\p{L}\p{N}]*announcements?[^\p{L}\p{N}]*$",RegexOptions.IgnoreCase|RegexOptions.CultureInvariant)).ToArray();
        if (rooms.Length!=1) return Results.Conflict(new {error="Announcements channel could not be uniquely resolved.",
            matches=channels.Where(c=>Name(c).Contains("announce",StringComparison.OrdinalIgnoreCase)).Select(Name)});
        var room=rooms[0];
        var channel=Id(room);
        var everyone=Bits(roles.Single(r=>Id(r)==Guild),"permissions");
        var original=Bits(role,"permissions");
        var needsRole=((original|everyone)&(ManageRoles|Administrator))==0;
        var missing=(Announce|MentionAllRoles) & ~ChannelPermissions(original|everyone,room,id);
        var rule=Override(room,id);
        var allow=Bits(rule,"allow")|missing;
        var deny=Bits(rule,"deny")&~missing;
        int? roleWrite=null,channelWrite=null;
        if (apply && needsRole)
        {
            using var edit=await client.PatchAsJsonAsync($"{path}/roles/{id}",new {permissions=(original|ManageRoles).ToString()},ct);
            roleWrite=(int)edit.StatusCode;
        }
        if (apply && missing!=0)
        {
            using var edit=await client.PutAsJsonAsync($"channels/{channel}/permissions/{id}",
                new {type=0,allow=allow.ToString(),deny=deny.ToString()},ct);
            channelWrite=(int)edit.StatusCode;
        }
        if (apply)
        {
            var live=await client.GetFromJsonAsync<JsonElement[]>(path+"/roles",ct) ?? [];
            role=live.Single(r=>Id(r)==id);
            room=await client.GetFromJsonAsync<JsonElement>($"channels/{channel}",ct);
        }
        var current=Bits(role,"permissions");
        var manageRoles=((current|everyone)&(ManageRoles|Administrator))!=0;
        var effective=ChannelPermissions(current|everyone,room,id);
        var post=(effective & Announce)==Announce;
        var mentionAllRoles=(effective & MentionAllRoles)!=0;
        var unchanged=current==(roleWrite is null ? original : original|ManageRoles);
        var after=Override(room,id);
        var preserved=(Bits(after,"allow") & ~missing)==(allow & ~missing) &&
                      (Bits(after,"deny") & ~missing)==deny;
        return Results.Ok(new {role=Name(role),roleId=id,position=role.GetProperty("position").GetInt32(),
            botRole=Name(highest),botPosition=highest.GetProperty("position").GetInt32(),
            channel=Name(room),channelId=channel,manageRoles,post,mentionAllRoles,roleWrite,channelWrite,
            otherPermissionsPreserved=unchanged&&preserved,verified=manageRoles&&post&&mentionAllRoles&&unchanged&&preserved});
    }
}
