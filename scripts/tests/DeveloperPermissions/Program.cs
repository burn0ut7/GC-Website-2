using GC.Web;
using System.Text.Json;

var config = new ConfigurationBuilder().AddInMemoryCollection(new Dictionary<string,string?>
    { ["Discord:GuildId"]=Fake.Guild, ["Discord:BotToken"]="test" }).Build();
using var api = new Fake();
foreach (var method in new[] { "GET", "POST", "POST", "GET" })
{
    var context = new DefaultHttpContext();
    context.Request.Method = method;
    var result = (IValueHttpResult)await DeveloperPermissions.Run(context,config,api,default);
    var state = JsonSerializer.SerializeToElement(result.Value);
    if (!state.GetProperty("post").GetBoolean() || !state.GetProperty("manageRoles").GetBoolean() ||
        !state.GetProperty("otherPermissionsPreserved").GetBoolean() ||
        state.GetProperty("verified").GetBoolean() != (api.Writes == 1))
        throw new Exception(state.ToString());
}
if (api.Writes != 1) throw new Exception("Expected one channel edit");
Console.WriteLine("Channel-only role mentions, preserved overrides, readback and idempotence passed.");
using var server=new Fake();
foreach (var method in new[]{"GET","POST","POST","GET"})
{
    var context=new DefaultHttpContext();
    context.Request.Method=method;
    context.Request.QueryString=new QueryString("?scope=mentions");
    var result=(IValueHttpResult)await DeveloperPermissions.Run(context,config,server,default);
    var state=JsonSerializer.SerializeToElement(result.Value);
    if (state.GetProperty("verified").GetBoolean()!=server.Patched ||
        state.GetProperty("channelsChecked").GetInt32()!=4 ||
        !state.GetProperty("otherPermissionsPreserved").GetBoolean()) throw new Exception(state.ToString());
}
if (!server.Patched || !server.Category || server.Writes!=1) throw new Exception("Missing mention edits");
Console.WriteLine("Server mentions, inherited permissions, category sync, independent denies and repeat checks passed.");

using var moderation=new Fake(true);
foreach (var method in new[]{"GET","POST","POST","GET"})
{
    var context=new DefaultHttpContext();
    context.Request.Method=method;
    context.Request.QueryString=new QueryString("?scope=messages");
    var result=(IValueHttpResult)await DeveloperPermissions.Run(context,config,moderation,default);
    var state=JsonSerializer.SerializeToElement(result.Value);
    if (state.GetProperty("verified").GetBoolean()!=moderation.Patched ||
        state.GetProperty("blocked").GetInt32()!=(moderation.Patched?0:5) ||
        !state.GetProperty("otherPermissionsPreserved").GetBoolean()) throw new Exception(state.ToString());
}
if (!moderation.Patched || !moderation.Category || !moderation.Hidden || moderation.Writes!=1) throw new Exception("Missing moderation edits");
Console.WriteLine("Message moderation, category sync, explicit denies and repeat checks passed.");

sealed class Fake(bool messages=false) : HttpMessageHandler, IHttpClientFactory
{
    public const string Guild = "635885194288562206";
    public int Writes;
    public bool Patched,Category,Hidden;
    int Permission => messages ? 8192 : 1 << 17;
    int Other => messages ? 1 << 17 : 8192;
    int Grant => Permission;
    public HttpClient CreateClient(string name) => new(this,false) { BaseAddress=new Uri("https://example.invalid/") };
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method==HttpMethod.Patch && path=="/guilds/"+Guild+"/roles/2")
        {
            var body=await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (Patched || body.GetProperty("permissions").GetString()!=(268435456|Grant).ToString())
                throw new Exception("Unexpected role change");
            Patched=true;
            return new(System.Net.HttpStatusCode.OK);
        }
        if (request.Method==HttpMethod.Put && path=="/channels/5/permissions/2")
        {
            var body=await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (!Patched || Category || body.GetProperty("allow").GetString()!=Permission.ToString() ||
                body.GetProperty("deny").GetString()!="0") throw new Exception("Unexpected category change");
            Category=true;
            return new(System.Net.HttpStatusCode.NoContent);
        }
        if (request.Method == HttpMethod.Put && path == "/channels/3/permissions/2")
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (body.GetProperty("allow").GetString() != (Permission | 4096).ToString() ||
                body.GetProperty("deny").GetString() != Other.ToString() || body.GetProperty("type").GetInt32()!=0)
                throw new Exception("Changed unrelated permissions");
            Writes++;
            return new(System.Net.HttpStatusCode.NoContent);
        }
        if (messages && request.Method==HttpMethod.Put && path=="/channels/8/permissions/2")
        {
            var body=await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (Hidden || body.GetProperty("allow").GetString()!="65536" ||
                body.GetProperty("deny").GetString()!="3072") throw new Exception("Admin privacy edit");
            Hidden=true;
            return new(System.Net.HttpStatusCode.NoContent);
        }
        if (request.Method != HttpMethod.Get) throw new Exception("Unexpected write");
        var room = new { id="3", name="announcements", type=5, permission_overwrites=new[] {
            new { id="2", type=0, allow=(4096 | (Writes==0 ? 0 : Permission)).ToString(),
                deny=(Other | (Writes==0 ? Permission : 0)).ToString() } } };
        object Synced(string id,int type)=>new {id,type,name="test",permission_overwrites=new[]{
            new {id=Guild,type=0,allow="0",deny=Permission.ToString()},
            new {id="2",type=0,allow=Category?Permission.ToString():"0",deny="0"}}};
        object data = path switch {
            "/guilds/"+Guild+"/roles" => new[] {
                new { id=Guild, name="@everyone", position=0, permissions="3072", managed=false },
                new { id="2", name="Developer", position=1, permissions=(268435456|(Patched?Grant:0)).ToString(), managed=false } },
            "/users/@me" => new { id="4" },
            "/guilds/"+Guild+"/members/4" => new { roles=Array.Empty<string>() },
            "/guilds/"+Guild+"/channels" => new object[] {room,Synced("6",0),Synced("5",4),
                new {id="7",name="inherited",type=2,permission_overwrites=Array.Empty<object>()}}
                .Concat(messages ? new object[]{
                    new {id="8",name="Admin-Talk",type=0,permission_overwrites=new[]{
                        new {id="2",type=0,allow=Hidden?"65536":"66560",deny=Hidden?"3072":"2048"}}},
                    new {id="9",name="general-admin",type=0,permission_overwrites=new[]{
                        new {id=Guild,type=0,allow="0",deny="1024"}}},
                    new {id="10",name="private",type=0,permission_overwrites=new[]{
                        new {id=Guild,type=0,allow="0",deny="9216"}}}
                } : []).ToArray(),
            "/channels/3" => room,
            _ => throw new Exception(path)
        };
        return new() { Content=JsonContent.Create(data) };
    }
}
