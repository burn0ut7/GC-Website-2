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

sealed class Fake : HttpMessageHandler, IHttpClientFactory
{
    public const string Guild = "635885194288562206";
    public int Writes;
    const int Mention = 1 << 17;
    public HttpClient CreateClient(string name) => new(this,false) { BaseAddress=new Uri("https://example.invalid/") };
    protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
    {
        var path = request.RequestUri!.AbsolutePath;
        if (request.Method == HttpMethod.Put && path == "/channels/3/permissions/2")
        {
            var body = await request.Content!.ReadFromJsonAsync<JsonElement>(ct);
            if (body.GetProperty("allow").GetString() != (Mention | 4096).ToString() ||
                body.GetProperty("deny").GetString() != "8192" || body.GetProperty("type").GetInt32()!=0)
                throw new Exception("Changed unrelated permissions");
            Writes++;
            return new(System.Net.HttpStatusCode.NoContent);
        }
        if (request.Method != HttpMethod.Get) throw new Exception("Unexpected write");
        var room = new { id="3", name="announcements", type=5, permission_overwrites=new[] {
            new { id="2", type=0, allow=(4096 | (Writes==0 ? 0 : Mention)).ToString(),
                deny=(8192 | (Writes==0 ? Mention : 0)).ToString() } } };
        object data = path switch {
            "/guilds/"+Guild+"/roles" => new[] {
                new { id=Guild, name="@everyone", position=0, permissions="3072", managed=false },
                new { id="2", name="Developer", position=1, permissions="268435456", managed=false } },
            "/users/@me" => new { id="4" },
            "/guilds/"+Guild+"/members/4" => new { roles=Array.Empty<string>() },
            "/guilds/"+Guild+"/channels" => new[] {room},
            "/channels/3" => room,
            _ => throw new Exception(path)
        };
        return new() { Content=JsonContent.Create(data) };
    }
}
