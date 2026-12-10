using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace GC.Web;

// Restricted to the signed site-operations workflow. No caller-supplied guild,
// role, channel or permission masks. Discord records both edits in its audit log.
internal static class DeveloperPermissions
{
    const ulong ManageRoles = 1UL << 28, Administrator = 1UL << 3;
    const ulong Announce = (1UL << 10) | (1UL << 11);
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
    static ulong ChannelPermissions(ulong permissions,JsonElement channel,string role)
    {
        if ((permissions & Administrator)!=0) return ulong.MaxValue;
        foreach (var id in new[]{Guild,role})
        {
            var rule=Override(channel,id);
            permissions=(permissions & ~Bits(rule,"deny")) | Bits(rule,"allow");
        }
        return permissions;
    }

    internal static async Task<IResult> Run(HttpContext http, IConfiguration config, IHttpClientFactory clients, CancellationToken ct)
    {
        if (config["Discord:GuildId"]!=Guild || string.IsNullOrWhiteSpace(config["Discord:BotToken"]))
            return Results.Conflict(new { error="Unexpected guild or missing bot." });
        using var client=clients.CreateClient("discord-aar");
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bot",config["Discord:BotToken"]);
        client.DefaultRequestHeaders.Add("X-Audit-Log-Reason",Uri.EscapeDataString("GC Developer role management, announcements and role mentions"));
        var apply=HttpMethods.IsPost(http.Request.Method);
        var path=$"guilds/{Guild}";
        var roles=await client.GetFromJsonAsync<JsonElement[]>(path+"/roles",ct) ?? [];
        var pin=config["Discord:DeveloperRoleId"];
        var matches=roles.Where(r=>Name(r).Trim().Equals("Developer",StringComparison.OrdinalIgnoreCase)
            && (string.IsNullOrWhiteSpace(pin)||Id(r)==pin) && !r.GetProperty("managed").GetBoolean()).ToArray();
        if (matches.Length!=1) return Results.Conflict(new {error="Developer role could not be uniquely resolved."});
        var role=matches[0];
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
