using System.Diagnostics;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Nodes;
using GC.Infrastructure;
using Microsoft.Extensions.FileProviders;
using Npgsql;

namespace GC.Web;

internal static class AarReplayRenderer
{
    private const int UploadBytes=20_000_000;

    internal static string? EncoderBrowser(IConfiguration config) =>
        new[]{config["Replay:BrowserPath"],Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),"Google","Chrome","Application","chrome.exe"),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),"Microsoft","Edge","Application","msedge.exe")}
        .FirstOrDefault(path=>!string.IsNullOrEmpty(path) && Path.IsPathFullyQualified(path) && File.Exists(path));

    internal static async Task<byte[]> Render(NpgsqlDataSource db,IConfiguration config,Guid server,Guid recording,CancellationToken ct,int? diagnosticRevision=null,bool viewerCheck=false)
    {
        var browser=EncoderBrowser(config)??throw new FileNotFoundException("Install Edge or configure Replay:BrowserPath on the website host.");
        var archive=config["Ingest:ArchivePath"]??throw new InvalidOperationException("Missing recording archive.");
        var info=await Recordings.Summary(db,server,recording,ct,includeRevisions:true)??throw new InvalidDataException("Recording is unavailable.");
        var summary=JsonSerializer.SerializeToNode(info)!.AsObject();
        JsonElement? sample=null;
        if(diagnosticRevision.HasValue)
        {
            var rows=await Recordings.ExportBatch(db,archive,server,recording,diagnosticRevision.Value,ct);
            var start=rows[0].GetProperty("timeMs").GetDouble();
            sample=JsonSerializer.SerializeToElement(rows.EnumerateArray().TakeWhile(r=>r.GetProperty("timeMs").GetDouble()<=start+30000));
            var count=sample.Value.GetArrayLength();
            var end=sample.Value[count-1].GetProperty("timeMs").GetDouble();
            summary["revisions"]=new JsonArray(diagnosticRevision.Value);summary["validatedBatches"]=1;summary["recordCount"]=count;
            summary["fromMs"]=start;summary["untilMs"]=end;summary["durationMs"]=end-start;
        }
        var webRoot=Path.Combine(AppContext.BaseDirectory,"dist");
        var template=await File.ReadAllTextAsync(Path.Combine(AppContext.BaseDirectory,"Pages","playback.html"),ct);
        var maps=MapPackages.FromConfiguration(config);
        using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromMinutes(60));
        var token=deadline.Token;
        var key=Convert.ToHexString(RandomNumberGenerator.GetBytes(32));
        var cookie="aar_"+key[..12];
        var complete=new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);

        // The encoder has its own ephemeral origin, one recording, and no Discord or member credentials.
        var builder=WebApplication.CreateEmptyBuilder(new WebApplicationOptions {ApplicationName=typeof(AarReplayRenderer).Assembly.FullName});
        builder.WebHost.UseKestrelCore().ConfigureKestrel(o=>{
            o.Listen(IPAddress.Loopback,0);
            o.Limits.MaxRequestBodySize=UploadBytes;
        });
        builder.Services.AddRouting();
        await using var host=builder.Build();
        host.Use(async (h,next)=>{
            if(h.Request.Host.Host!="127.0.0.1"){h.Response.StatusCode=404;return;}
            h.Response.Headers.ContentSecurityPolicy="default-src 'self'; script-src 'self' 'wasm-unsafe-eval'; style-src 'self' 'unsafe-inline'; img-src 'self' data: blob:; worker-src 'self' blob:; connect-src 'self'; frame-ancestors 'none'; base-uri 'none'";
            h.Response.Headers["Referrer-Policy"]="no-referrer";
            if(h.Request.Path=="/start/"+key)
            {
                h.Response.Cookies.Append(cookie,key,new CookieOptions{HttpOnly=true,SameSite=SameSiteMode.Strict,Path="/"});
                h.Response.Redirect($"/playback?server={server}&recording={recording}");return;
            }
            if(h.Request.Cookies[cookie]!=key){h.Response.StatusCode=404;return;}
            await next();
        });
        using var files=new PhysicalFileProvider(webRoot);
        host.UseStaticFiles(new StaticFileOptions{FileProvider=files});
        host.MapGet("/playback",()=>Results.Content(template.Replace("<body ",viewerCheck?"<body data-viewer-check ":"<body data-aar-render ",StringComparison.Ordinal),"text/html"));
        host.MapGet("/api/session-data/recordings",()=>Results.Ok(new {recordings=Array.Empty<object>()}));
        host.MapGet($"/api/session-data/recordings/{server}/{recording}",()=>Results.Ok(summary));
        host.MapGet("/api/playback/maps",async ()=>Results.Json(await maps.PlaybackMaps(webRoot,db,token)));
        host.MapGet("/map-previews/{file}",maps.ReadPreview);
        host.MapGet("/map-packages/{id}/{revision}/{**asset}",maps.ReadAsset);
        host.MapGet("/render/batches/{revision:int}",async(int revision)=>Results.Json(sample??await Recordings.ExportBatch(db,archive,server,recording,revision,token)));
        if(viewerCheck)
        {
            host.MapGet($"/api/session-data/recordings/{server}/{recording}/batches/{{revision:int}}",
                async(int revision)=>Results.Json(await Recordings.ExportBatch(db,archive,server,recording,revision,token)));
            host.MapPost("/render/check",async (HttpContext h)=>{
                if(h.Request.ContentLength is not (>0 and <=8192))return Results.BadRequest();
                using var report=new MemoryStream();
                await h.Request.Body.CopyToAsync(report,token);
                complete.TrySetResult(report.ToArray());
                return Results.NoContent();
            });
        }
        host.MapPost("/render/error",async(HttpContext h)=>{
            using var reader=new StreamReader(h.Request.Body);
            var buffer=new char[512];var size=await reader.ReadBlockAsync(buffer,token);
            complete.TrySetException(new InvalidDataException("Replay encoder: "+new string(buffer,0,size)));
            return Results.NoContent();
        });
        host.MapPost("/render/video",async(HttpContext h)=>{
            if(h.Request.ContentLength is not (>12 and <=UploadBytes) || h.Request.ContentType!="video/mp4")return Results.BadRequest();
            using var bytes=new MemoryStream((int)h.Request.ContentLength.Value);
            await h.Request.Body.CopyToAsync(bytes,token);
            if(!bytes.GetBuffer().AsSpan(4,4).SequenceEqual("ftyp"u8))return Results.BadRequest();
            complete.TrySetResult(bytes.ToArray());
            return Results.NoContent();
        });
        await host.StartAsync(token);
        var profile=Directory.CreateTempSubdirectory("gc-aar-render-");
        try
        {
            var start=new ProcessStartInfo(browser){UseShellExecute=false,CreateNoWindow=true};
            foreach(var argument in new[]{"--headless","--disable-extensions","--disable-background-networking","--no-first-run",
                "--no-default-browser-check","--disable-background-timer-throttling","--disable-renderer-backgrounding",
                "--enable-unsafe-swiftshader","--window-size=1280,720","--user-data-dir="+profile.FullName,host.Urls.Single()+"/start/"+key})
                start.ArgumentList.Add(argument);
            using var process=Process.Start(start)??throw new InvalidOperationException("Could not start replay encoder.");
            try
            {
                var exited=process.WaitForExitAsync(token);
                await Task.WhenAny(complete.Task,exited).WaitAsync(token);
                token.ThrowIfCancellationRequested();
                if(!complete.Task.IsCompleted)throw new InvalidOperationException($"Replay encoder exited with code {process.ExitCode} without producing a video.");
                return await complete.Task;
            }
            finally
            {
                if(!process.HasExited)process.Kill(entireProcessTree:true);
                await process.WaitForExitAsync(CancellationToken.None);
            }
        }
        finally
        {
            await host.StopAsync(CancellationToken.None);
            try { profile.Delete(true); } catch(IOException) { } catch(UnauthorizedAccessException) { }
        }
    }
}
