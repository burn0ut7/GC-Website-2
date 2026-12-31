using System.Net;
using System.Net.Http.Json;
using System.Security.Claims;
using System.Text.Json;
using GC.Web;
using GC.Worker;
using Microsoft.AspNetCore.Antiforgery;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;
using Npgsql;

internal static class WorkshopApiTest
{
    internal static async Task Run(NpgsqlDataSource db)
    {
        if(!db.ConnectionString.Contains("Username=publisher_test"))throw new Exception("Use a disposable publisher_test database.");
        var builder=WebApplication.CreateBuilder();
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(db);
        builder.Services.AddAntiforgery(o=>o.HeaderName="X-CSRF-TOKEN");
        builder.Services.AddAuthorization(o=>o.AddPolicy(SiteNavigation.AdminPolicy,p=>p.RequireAuthenticatedUser()));
        await using var app=builder.Build();
        var subject=Guid.NewGuid();
        app.Use(async (http,next)=>{
            http.User=new ClaimsPrincipal(new ClaimsIdentity([new Claim(ClaimTypes.NameIdentifier,subject.ToString())],"test"));
            await next();
        });
        app.UseAuthorization();
        app.MapGet("/token",(IAntiforgery csrf,HttpContext http)=>Results.Text(csrf.GetAndStoreTokens(http).RequestToken!));
        WorkshopAdmin.Map(app,app.MapGroup("/api/admin").RequireAuthorization(SiteNavigation.AdminPolicy));
        app.Urls.Add("http://127.0.0.1:0");
        await app.StartAsync();
        using var client=new HttpClient{BaseAddress=new Uri(app.Urls.First())};
        const string path="/api/admin/workshop";
        Guid id=Guid.Empty;
        var sha=new string('a',40);
        async Task Post(string action,HttpStatusCode expected)
        {
            var result=await client.PostAsJsonAsync(path,new {id,mod="Workshop",action,revision=sha,notes="Test release"});
            if(result.StatusCode!=expected)throw new Exception(action+" "+result.StatusCode+" "+await result.Content.ReadAsStringAsync());
        }
        await Post("prepare",HttpStatusCode.BadRequest);
        client.DefaultRequestHeaders.Add("X-CSRF-TOKEN",await client.GetStringAsync("/token"));
        await Post("prepare",HttpStatusCode.OK);
        await Post("prepare",HttpStatusCode.Conflict);
        var status=await client.GetFromJsonAsync<JsonElement>(path);
        id=status.GetProperty("status").GetProperty("jobs")[0].GetProperty("id").GetGuid();
        await ReleaseQueue.Tick(db,default);
        var row=(await client.GetFromJsonAsync<JsonElement>(path)).GetProperty("status").GetProperty("jobs")[0];
        Console.WriteLine(row);
        if(row.GetProperty("state").GetString()!="draft")throw new Exception("Missing draft");
        sha=row.GetProperty("revision").GetString()!;
        await Post("publish",HttpStatusCode.Conflict);
        await using var insert=db.CreateCommand("INSERT INTO gc.workshop_publisher VALUES(true,gen_random_uuid(),now(),false)");
        await insert.ExecuteNonQueryAsync();
        await Post("publish",HttpStatusCode.Conflict);
        await Post("test",HttpStatusCode.OK);
        await Post("cancel",HttpStatusCode.OK);
        await app.StopAsync();
        Console.WriteLine("Verified CSRF, duplicate exclusion, GitHub preparation, offline & test-only gates, cancellation.");
    }
}
