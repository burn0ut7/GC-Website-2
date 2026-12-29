using System.Net;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Xml;
using System.Xml.Linq;

namespace GC.Web;

internal sealed record MediaVideo(string Id,string Title,DateTime Published,bool Live);
internal sealed record MediaSnapshot(MediaVideo[] Videos, bool LiveChecked, string? Login=null,
    string[]? Unavailable=null);

internal sealed class MediaProviders(IHttpClientFactory clients, IConfiguration config)
{
    internal bool TwitchEnabled => !string.IsNullOrWhiteSpace(config["Media:TwitchClientId"])
        && !string.IsNullOrWhiteSpace(config["Media:TwitchClientSecret"]);
    internal bool YouTubeLive => !string.IsNullOrWhiteSpace(config["Media:YouTubeApiKey"]);
    string? twitchToken;
    DateTime tokenUntil;
    static readonly Regex Reforger = new(@"\b(?:arma[\s:._-]*)?reforger\b",
        RegexOptions.IgnoreCase|RegexOptions.CultureInvariant|RegexOptions.NonBacktracking);
    internal static bool Matches(string title) => Reforger.IsMatch(title.Replace('_',' '));

    internal async Task<MediaSnapshot> Read(MediaChannel channel, CancellationToken ct, MediaVideo[]? older=null)
    {
        using var client=clients.CreateClient("media-providers");
        older??=[];
        if (channel.Provider=="youtube") return await YouTube(client,channel,older,ct);
        if (!TwitchEnabled) throw new InvalidOperationException("Twitch unavailable");
        await TwitchAuth(client,ct);
        var user=await Get(client,$"https://api.twitch.tv/helix/users?id={channel.Key}",ct);
        var profile=user.GetProperty("data").EnumerateArray().Single();
        var login=profile.GetProperty("login").GetString()!;
        if (profile.GetProperty("id").GetString()!=channel.Key || !Regex.IsMatch(login,@"\A[a-z0-9_]{1,25}\z"))
            throw new InvalidDataException();
        var streams=await Get(client,$"https://api.twitch.tv/helix/streams?user_id={channel.Key}",ct);
        var videos=await Get(client,$"https://api.twitch.tv/helix/videos?user_id={channel.Key}&type=upload&first=30",ct);
        List<MediaVideo> rows=[];
        foreach (var stream in streams.GetProperty("data").EnumerateArray())
        {
            if (MediaDiscord.Text(stream,"user_id")!=channel.Key || MediaDiscord.Text(stream,"type")!="live" ||
                !string.Equals(MediaDiscord.Text(stream,"game_name"),"Arma Reforger",StringComparison.OrdinalIgnoreCase) ||
                !ulong.TryParse(MediaDiscord.Text(stream,"id"),out var id)) continue;
            rows.Add(new("live-"+id,MediaDiscord.Short(MediaDiscord.Text(stream,"title")??"Arma Reforger",200),
                stream.GetProperty("started_at").GetDateTimeOffset().UtcDateTime,true));
        }
        var review=older.Select(v=>v.Id).Where(x=>ulong.TryParse(x,out _)).ToHashSet();
        void AddVideos(JsonElement page)
        {
            foreach (var video in page.GetProperty("data").EnumerateArray())
            {
                if (MediaDiscord.Text(video,"user_id")!=channel.Key || MediaDiscord.Text(video,"type")!="upload" ||
                    MediaDiscord.Text(video,"viewable")!="public" ||
                    !ulong.TryParse(MediaDiscord.Text(video,"id"),out var id) ||
                    MediaDiscord.Text(video,"title") is not string title || !Matches(title)) continue;
                rows.Add(new(id.ToString(),MediaDiscord.Short(title,200),
                    video.GetProperty("published_at").GetDateTimeOffset().UtcDateTime,false));
                review.Remove(id.ToString());
            }
        }
        AddVideos(videos);
        if (review.Count>0)
            AddVideos(await Get(client,"https://api.twitch.tv/helix/videos?id="+string.Join("&id=",review),ct));
        return new(rows.DistinctBy(v=>v.Id).ToArray(),true,login,review.ToArray());
    }

    async Task TwitchAuth(HttpClient client,CancellationToken ct)
    {
        if (twitchToken is null || tokenUntil<=DateTime.UtcNow)
        {
            using var form=new FormUrlEncodedContent(new Dictionary<string,string>
            {
                ["client_id"]=config["Media:TwitchClientId"]!,
                ["client_secret"]=config["Media:TwitchClientSecret"]!,
                ["grant_type"]="client_credentials"
            });
            using var result=await client.PostAsync("https://id.twitch.tv/oauth2/token",form,ct);
            result.EnsureSuccessStatusCode();
            var token=await result.Content.ReadFromJsonAsync<JsonElement>(ct);
            twitchToken=token.GetProperty("access_token").GetString();
            tokenUntil=DateTime.UtcNow.AddSeconds(Math.Min(3500,token.GetProperty("expires_in").GetInt32()-60));
        }
        client.DefaultRequestHeaders.Authorization=new AuthenticationHeaderValue("Bearer",twitchToken);
        client.DefaultRequestHeaders.Add("Client-Id",config["Media:TwitchClientId"]);
    }

    async Task<JsonElement> Get(HttpClient client,string url,CancellationToken ct)
    {
        using var response=await client.GetAsync(url,ct);
        if (response.StatusCode==HttpStatusCode.Unauthorized) twitchToken=null;
        response.EnsureSuccessStatusCode();
        return await response.Content.ReadFromJsonAsync<JsonElement>(ct);
    }

    internal static MediaVideo[] Feed(string xml,string channel)
    {
        using var source=new StringReader(xml);
        using var reader=XmlReader.Create(source,new XmlReaderSettings {
            DtdProcessing=DtdProcessing.Prohibit,XmlResolver=null,MaxCharactersInDocument=2*1024*1024
        });
        var feed=XDocument.Load(reader).Root ?? throw new InvalidDataException();
        XNamespace atom="http://www.w3.org/2005/Atom", yt="http://www.youtube.com/xml/schemas/2015";
        // Public feeds can omit the UC prefix at the root. Entries always
        // carry the full, independently checked channel ID.
        var owner=feed.Element(yt+"channelId")?.Value;
        if (feed.Name!=atom+"feed" || (owner!=channel && "UC"+owner!=channel))
            throw new InvalidDataException("Unexpected channel");
        List<MediaVideo> rows=[];
        foreach (var item in feed.Elements(atom+"entry").Take(30))
        {
            if (item.Element(yt+"channelId")?.Value!=channel ||
                item.Element(yt+"videoId")?.Value is not string key || !ValidVideo(key) ||
                item.Element(atom+"title")?.Value is not string title ||
                !DateTimeOffset.TryParse(item.Element(atom+"published")?.Value,out var date)) continue;
            rows.Add(new(key,MediaDiscord.Short(title,200),date.UtcDateTime,false));
        }
        return rows.ToArray();
    }

    static bool ValidVideo(string id) => Regex.IsMatch(id,@"\A[A-Za-z0-9_-]{11}\z");
    internal async Task<bool> ProbeFeed(CancellationToken ct)
    {
        // Public Google Developers metadata. Never subscribe, import, or post a probe.
        const string sample="UC_x5XG1OV2P6uZZ5FSM9Ttw";
        using var client=clients.CreateClient("media-providers");
        try
        {
            var xml=await client.GetStringAsync($"https://www.youtube.com/feeds/videos.xml?channel_id={sample}",ct);
            return Feed(xml,sample).Length>0;
        }
        catch(Exception) when (!ct.IsCancellationRequested) { return false; }
    }
    async Task<MediaSnapshot> YouTube(HttpClient client,MediaChannel channel,MediaVideo[] older,CancellationToken ct)
    {
        var xml=await client.GetStringAsync($"https://www.youtube.com/feeds/videos.xml?channel_id={channel.Key}",ct);
        var feed=Feed(xml,channel.Key);
        if (YouTubeLive)
        {
            var keys=feed.Concat(older).Select(v=>v.Id).Distinct().Take(50).ToArray();
            var videos=await YouTubeDetails(client,channel.Key,keys,ct);
            return new(videos,true,Unavailable:keys.Except(videos.Select(v=>v.Id)).ToArray());
        }
        var matches=feed.Where(v=>Matches(v.Title)).ToList();
        var unavailable=feed.Where(v=>!Matches(v.Title)).Select(v=>v.Id).ToList();
        // A public feed only contains recent videos. For uploads that have
        // rolled off it, refresh a bounded number of previously verified IDs.
        foreach (var video in older.Where(v=>ValidVideo(v.Id) && !feed.Any(f=>f.Id==v.Id)).Take(2))
        {
            var url="https://www.youtube.com/oembed?format=json&url="+
                Uri.EscapeDataString("https://www.youtube.com/watch?v="+video.Id);
            try
            {
                using var response=await client.GetAsync(url,ct);
                if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Unauthorized)
                { unavailable.Add(video.Id); continue; }
                if (!response.IsSuccessStatusCode) continue;
                var data=await response.Content.ReadFromJsonAsync<JsonElement>(ct);
                if (MediaDiscord.Text(data,"title") is not string title) continue;
                if (Matches(title)) matches.Add(video with {Title=MediaDiscord.Short(title,200)});
                else unavailable.Add(video.Id);
            }
            catch(Exception) when (!ct.IsCancellationRequested) { /* Retry without delaying new uploads. */ }
        }
        return new(matches.ToArray(),false,Unavailable:unavailable.ToArray());
    }

    internal async Task<MediaVideo[]> YouTubeDetails(HttpClient client,string channel,IEnumerable<string> ids,CancellationToken ct)
    {
        var keys=ids.Where(ValidVideo).Distinct().Take(50).ToArray();
        if (keys.Length==0) return [];
        var result=await Get(client,"https://www.googleapis.com/youtube/v3/videos?part=snippet,status,liveStreamingDetails&id="+
            string.Join(',',keys)+"&key="+Uri.EscapeDataString(config["Media:YouTubeApiKey"]!),ct);
        List<MediaVideo> rows=[];
        foreach (var item in result.GetProperty("items").EnumerateArray())
        {
            var info=item.GetProperty("snippet");
            if (MediaDiscord.Text(item,"id") is not string id || !keys.Contains(id) ||
                MediaDiscord.Text(info,"channelId")!=channel || MediaDiscord.Text(info,"title") is not string title ||
                !Matches(title) || MediaDiscord.Text(item.GetProperty("status"),"privacyStatus")!="public" ||
                MediaDiscord.Text(info,"liveBroadcastContent")=="upcoming") continue;
            var live=MediaDiscord.Text(info,"liveBroadcastContent")=="live";
            var time=info.GetProperty("publishedAt").GetDateTimeOffset().UtcDateTime;
            if (live && item.TryGetProperty("liveStreamingDetails",out var details) &&
                details.TryGetProperty("actualStartTime",out var started)) time=started.GetDateTimeOffset().UtcDateTime;
            rows.Add(new(id,MediaDiscord.Short(title,200),time,live));
        }
        return rows.ToArray();
    }
}
