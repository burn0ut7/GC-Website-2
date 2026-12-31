using System.Net;
using System.Text.Json;
using GC.Web;

internal sealed class ProviderFixture : HttpMessageHandler, IHttpClientFactory
{
    internal const string YouTube="UCabcdefghij0123456789AB";
    internal const string Video="o0123456789";
    internal string Subject="11";
    internal bool CanPublish=true;
    internal bool CanAdmin=true;
    internal int AdminReads,RoleReads;
    internal bool RolesOffline;
    internal bool Live=true;
    internal bool Deleted,Failed,FailDelete,Throttle,Private;
    internal int Posts,Lookups;
    internal List<string> ReminderMessages=[];
    internal bool BlockDM;
    internal List<string> Deletes=[];
    internal HashSet<string> Nonces=[];
    internal string Message=Discord.SnowflakeUtils.ToSnowflake(DateTimeOffset.UtcNow.AddMinutes(-1)).ToString();
    internal DateTime Published=DateTime.UtcNow.AddMinutes(1);
    internal string Channel="33";
    internal string Member="11";
    internal bool Unverified;
    internal bool Retired;
    internal string OriginalName="gc-media";
    internal string Signature="test-one";
    public HttpClient CreateClient(string name)=>new(this,false){BaseAddress=new Uri("https://discord.com/api/v10/")};
    internal JsonElement Upload()
    {
        object File(string id,string name,string type,string? url=null) => new {id,filename=name,content_type=type,
            description="A & B <b>photo</b>",url=url??$"https://cdn.discordapp.com/attachments/{Channel}/{id}/{name}?ex={DateTimeOffset.UtcNow.AddHours(2).ToUnixTimeSeconds():x}&is=a&hm={Signature}"};
        return JsonSerializer.SerializeToElement(new {id=Message,channel_id=Channel,author=new {id=Member,username="Original"},
            member=new {nick="Field reporter"},attachments=new[]{
                File(Member=="14"?"601":"501","test.jpg","image/jpeg"),File(Member=="14"?"602":"502","test.mp4","video/mp4"),
                File("503","SPOILER_hide.png","image/png"),File("504","vector.svg","image/svg+xml"),
                File("505","other.png","image/png","https://example.org/a.png"),
                File("506","bad.png","text/html"),File("507","bad.png","image/png","https://cdn.discordapp.com/attachments/22/507/a.png?ex=7fffffff&hm=a"),
                File("508","expired.png","image/png","https://cdn.discordapp.com/attachments/33/508/a.png?ex=123&hm=a")
            }});
    }

    internal string Xml => $$"""
        <feed xmlns="http://www.w3.org/2005/Atom" xmlns:yt="http://www.youtube.com/xml/schemas/2015">
            <yt:channelId>{{YouTube[2..]}}</yt:channelId>
            <entry><yt:channelId>{{YouTube}}</yt:channelId><yt:videoId>{{Video}}</yt:videoId>
                <title>Arma Reforger | Patrol</title><published>{{Published:O}}</published></entry>
            <entry><yt:channelId>{{YouTube}}</yt:channelId><yt:videoId>aaaaaaaaaaa</yt:videoId>
                <title>Other game</title><published>{{Published:O}}</published></entry>
            <entry><yt:channelId>UCaaaaaaaaaaaaaaaaaaaaaa</yt:channelId><yt:videoId>bbbbbbbbbbb</yt:videoId>
                <title>Reforger elsewhere</title><published>{{Published:O}}</published></entry>
        </feed>
        """;
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request,CancellationToken ct)
    {
        static HttpResponseMessage Json(object result,HttpStatusCode code=HttpStatusCode.OK) =>
            new(code){Content=JsonContent.Create(result)};
        var uri=request.RequestUri!;
        var path=uri.AbsolutePath;
        if (uri.Host=="discord.com")
        {
            if (path=="/api/oauth2/token") return Json(new {access_token="fixture-only",token_type="Bearer",expires_in=60});
            if (path=="/api/users/@me") return Json(new {id=Subject,username="Test"+Subject});
            if (path=="/api/v10/users/@me/connections")
            {
                if (request.Headers.Authorization?.Scheme!="Bearer")throw new Exception("Missing user token");
                return Json(new object[]{
                    new {type="youtube",id="UC0000000000000000000000",name="Imposter",verified=false},
                    new {type="youtube",id=YouTube,name="GC Videos",verified=!Unverified},
                    new {type="youtube",id="UC0000000000000000000001",name="Other channel",verified=true,revoked=true},
                    new {type="twitch",id="521",name="Player11",verified=true}
                });
            }
            if (request.Headers.Authorization?.Scheme!="Bot")throw new Exception("Missing bot token");
            if (path=="/api/v10/users/@me/channels")
            {
                if ((await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("recipient_id").GetString()!="11")
                    throw new Exception("Wrong DM recipient");
                return Json(new {id="8123",type=1});
            }
            if (path=="/api/v10/channels/8123/messages")
            {
                if (BlockDM) return new(HttpStatusCode.Forbidden);
                ReminderMessages.Add((await request.Content!.ReadFromJsonAsync<JsonElement>(ct)).GetProperty("content").GetString()!);
                return Json(new { id="8124" });
            }
            if (request.Method==HttpMethod.Delete)
            {
                if (FailDelete)return Json(new {error="unavailable"},HttpStatusCode.Forbidden);
                Deletes.Add(path);
                if (path=="/api/v10/guilds/1/members/11/roles/22")CanPublish=false;
                if (path=="/api/v10/channels/33")Retired=true;
                return new(HttpStatusCode.NoContent);
            }
            if (path.StartsWith("/api/v10/guilds/1/members/") || path=="/api/v10/guilds/1/roles")
            {
                Interlocked.Increment(ref RoleReads);
                if (RolesOffline) return Json(new {},HttpStatusCode.ServiceUnavailable);
            }
            if (path.StartsWith("/api/v10/guilds/1/members/"))
            {
                if(Failed)return Json(new {},HttpStatusCode.ServiceUnavailable);
                var subject=path.Split('/').Last();
                if(subject=="88")AdminReads++;
                var roles=subject switch {"11" when CanPublish=>new[]{"22"},"99"=>["97"],"77"=>["96"],"78"=>["94"],"79"=>["95"],"14"=>["22"],"88" when CanAdmin=>["93"],_=>[]};
                return Json(new {user=new {id=subject,username="Test"+subject},roles});
            }
            if (path=="/api/v10/guilds/1/roles")return Json(new[]{
                new {id="22",name="Media",color=0,position=1},new {id="97",name="PR",color=0,position=3},
                new {id="94",name="Arma GM",color=0,position=5},new {id="95",name="Developer",color=0,position=6},
                new {id="96",name="Staff",color=0,position=2},new {id="93",name="Admin",color=0,position=4}
            });
            if (path=="/api/v10/channels/33")
            {
                if (Retired) return Json(new {code=10003},HttpStatusCode.NotFound);
                return Json(new {
                    id="33",guild_id=GameChat.Guild.ToString(),name=OriginalName,type=0,topic=MediaRooms.OriginalTopic,
                    permission_overwrites=new[]{
                        new {id="1",type=0,allow="66560",deny=MediaRooms.NoPosting.ToString()},
                        new {id="22",type=0,allow=MediaRooms.Publish.ToString(),deny="0"}
                    }
                });
            }
            if (path=="/api/v10/channels/33/messages")return Json(Deleted?Array.Empty<JsonElement>():[Upload()]);
            if (path=="/api/v10/channels/33/messages/"+Message)
            {
                Lookups++;
                if (Throttle) { Throttle=false;return Json(new {retry_after=0.1},HttpStatusCode.TooManyRequests); }
                if(Deleted)return Json(new {code=10008},HttpStatusCode.NotFound);
                if(Failed)return Json(new {},HttpStatusCode.ServiceUnavailable);
                return Json(Upload());
            }
            if (path=="/api/v10/channels/44/messages" && request.Method==HttpMethod.Post)
            {
                var body=await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
                if (body.GetProperty("allowed_mentions").GetProperty("parse").GetArrayLength()!=0 ||
                    !body.GetProperty("enforce_nonce").GetBoolean() || !Nonces.Add(body.GetProperty("nonce").GetString()!))
                    throw new Exception("Duplicate alert or unrestricted mentions");
                Posts++;
                return Json(new {id=(800+Posts).ToString(),channel_id="44"});
            }
        }
        if (uri.Host=="www.youtube.com" && path=="/feeds/videos.xml")
            return new(HttpStatusCode.OK){Content=new StringContent(Xml)};
        if (uri.Host=="www.youtube.com" && path=="/oembed")
            return Private?Json(new {},HttpStatusCode.Unauthorized):Json(new {title="Reforger | Updated title"});
        if (uri.Host=="www.googleapis.com")
        {
            var details=new {id=Video,snippet=new {channelId=YouTube,title="Arma Reforger | Patrol",publishedAt=Published,
                liveBroadcastContent=Live?"live":"none"},status=new {privacyStatus=Private?"private":"public"}};
            return Json(new {items=new[]{details}});
        }
        if (uri.Host=="id.twitch.tv")return Json(new {access_token="twitch-test",expires_in=7200});
        if (uri.Host=="api.twitch.tv")
        {
            if(request.Headers.Authorization?.Parameter!="twitch-test")throw new Exception("Missing Twitch token");
            if(path=="/helix/users")return Json(new {data=new[]{new {id="521",login="player11"}}});
            if(path=="/helix/streams")return Json(new {data=Live?new object[]{
                new {id="123",user_id="521",game_name="Arma Reforger",type="live",title="Skirmish",started_at=Published.AddHours(-1)},
                new {id="124",user_id="521",game_name="Other",type="live",title="Reforger",started_at=Published}
            }:[]});
            if(path=="/helix/videos")return Json(new {data=new object[]{
                new {id="130",user_id="521",type="upload",viewable="public",title="#ArmaReforger",published_at=Published},
                new {id="131",user_id="521",type="upload",viewable="public",title="Other",published_at=Published},
                new {id="132",user_id="521",type="upload",viewable="public",title="Arma Reforger",published_at=Published.AddDays(-1)}
            }});
        }
        throw new Exception("Unmatched test endpoint "+uri.Host+path);
    }
}
