using GC.Infrastructure;
using GC.Worker;
using Quartz;

if (args is ["--workshop" or "--workshop-once", var mode, var workbench, var addons])
{
    await using var db = Database.Open(Environment.GetEnvironmentVariable("ConnectionStrings__Gc")
        ?? throw new InvalidOperationException("Use Start-Workshop.cmd on the website host."));
    Environment.SetEnvironmentVariable("ConnectionStrings__Gc",null);
    if(args[0]=="--workshop-once")await DesktopPublisher.Website(db,workbench,addons,Guid.ParseExact(mode,"N"));
    else if(mode is "test" or "publish")await DesktopPublisher.Run(db,workbench,addons,mode=="publish");
    else throw new ArgumentException("Invalid Workshop mode.");
    return;
}

if (args is ["--retire-server-builds"])
{
    if(!OperatingSystem.IsWindows() || !LobbyLauncherInstall.IsGameHost)return;
    await using var db=Database.Open(Environment.GetEnvironmentVariable("ConnectionStrings__Gc")!);
    try
    {
        await ServerAddonInstall.Retire(db,@"C:\Users\Administrator\Documents\My Games\ArmaReforger\addons");
    }
    catch(Exception e)
    {
        var reason=e switch
        {
            Npgsql.PostgresException pg=>"PostgreSQL "+pg.SqlState,
            DirectoryNotFoundException=>"Original directory missing",
            FileNotFoundException=>"Original file missing",
            UnauthorizedAccessException=>"Backup read permission denied",
            InvalidOperationException when e.Message.StartsWith("The game")=>"Game or Workbench open",
            _=>e.GetType().Name
        };
        Console.WriteLine("Workshop retirement paused: "+reason);
        try
        {
            await using var status=db.CreateCommand("""
                UPDATE gc.server_addon_state SET detail=$1 WHERE state='idle'
                """);
            var frame=new System.Diagnostics.StackTrace(e,true).GetFrames()
                .FirstOrDefault(f=>f.GetFileName()?.EndsWith("ServerAddonInstall.cs")==true);
            status.Parameters.AddWithValue(reason+" · restore step "+frame?.GetFileLineNumber());
            await status.ExecuteNonQueryAsync();
        }
        catch(Exception problem){Console.WriteLine("Status unavailable: "+problem.GetType().Name);}
    }
    return;
}

if (args is ["--prepare-lobby-launcher"])
{
    if (!OperatingSystem.IsWindows() || !LobbyLauncherInstall.IsGameHost) return;
    var updated = await LobbyLauncherInstall.Ensure(LocalLobbyLauncher.Batch, CancellationToken.None);
    Console.WriteLine($"GC Lobby launcher {(updated ? "installed" : "verified")} at revision {LobbyLauncherInstall.Revision}.");
    return;
}

var builder = Host.CreateApplicationBuilder(args);
builder.Configuration.AddJsonFile("appsettings.Worker.Local.json",optional:true,reloadOnChange:false).AddEnvironmentVariables().AddCommandLine(args);
if (OperatingSystem.IsWindows() && LobbyLauncherInstall.IsGameHost &&
    Path.IsPathFullyQualified(builder.Configuration["Ingest:ArchivePath"] ?? ""))
{
    builder.Configuration["Delivery:ProfilePath"] ??= LocalLobbyLauncher.DefaultCaptureProfile;
    builder.Configuration["Delivery:Enabled"] ??= "true";
    builder.Configuration["Missions:Enabled"] ??= "true";
    builder.Configuration["Telemetry:Enabled"] ??= "true";
}
var connection = builder.Configuration.GetConnectionString("Gc")
    ?? throw new InvalidOperationException("ConnectionStrings__Gc is required. The worker never falls back to an in-memory database.");
if (args is ["--reconcile-backup", var manifest])
{
    if (!builder.Configuration.GetValue<bool>("Delivery:Enabled")) { Console.WriteLine("Profile delivery disabled."); return; }
    await using var database = Database.Open(connection);
    var configuredId = builder.Configuration["Ingest:ServerId"];
    var removed = await CaptureCleanup.Run(database, builder.Configuration["Delivery:ProfilePath"]!,
        builder.Configuration["Ingest:ArchivePath"]!, string.IsNullOrEmpty(configuredId) ? null : Guid.Parse(configuredId),
        manifest, CancellationToken.None);
    Console.WriteLine($"Reconciled {removed} backed-up profile payloads.");
    return;
}
builder.Services.AddWindowsService(options => options.ServiceName = "GC Worker");
builder.Services.AddSingleton(_ => Database.Open(connection));
var telemetryEnabled = builder.Configuration.GetValue<bool>("Telemetry:Enabled");
var missionsEnabled = builder.Configuration.GetValue<bool>("Missions:Enabled");
var deliveryEnabled = builder.Configuration.GetValue<bool>("Delivery:Enabled");
if ((telemetryEnabled || missionsEnabled || deliveryEnabled) && (!Path.IsPathFullyQualified(builder.Configuration["Ingest:ArchivePath"] ?? "")))
    throw new InvalidOperationException("Data processing requires an absolute private Ingest:ArchivePath.");
if(deliveryEnabled && (!Path.IsPathFullyQualified(builder.Configuration["Delivery:ProfilePath"]??"") ||
    (builder.Configuration["Ingest:ServerId"] is {Length: >0} id && (!Guid.TryParse(id,out var server)||server==Guid.Empty))))
    throw new InvalidOperationException("Delivery requires an absolute server profile path and a valid server ID when configured.");
builder.Services.AddQuartz("GC", options =>
{
    options.UseDefaultThreadPool(pool => pool.MaxConcurrency = 2);
    options.UsePersistentStore(store =>
    {
        store.ConfigureStore(settings =>
        {
            settings.StoreJobDataAsStrings = true;
            settings.TablePrefix = "gc_jobs.qrtz_";
        });
        store.UsePostgres(postgres =>
        {
            postgres.ConnectionString = connection;
        });
        store.UseSystemTextJsonSerializer();
        store.UseClustering();
    });
    var key = new JobKey("heartbeat");
    var catalog=new JobKey("mission-catalog");
    options.AddJob<CatalogJob>(job=>job.WithIdentity(catalog));
    options.AddTrigger(trigger=>trigger.WithIdentity("catalog-every-10-minutes").ForJob(catalog).StartNow()
        .WithSimpleSchedule(schedule=>schedule.WithInterval(TimeSpan.FromMinutes(10)).RepeatForever()));
    options.AddJob<HeartbeatJob>(job => job.WithIdentity(key));
    options.AddTrigger(trigger => trigger.WithIdentity("heartbeat-every-30-seconds")
        .ForJob(key).WithSimpleSchedule(schedule => schedule.WithInterval(TimeSpan.FromSeconds(30))
            .RepeatForever()));
    if (telemetryEnabled)
    {
        var retention = new JobKey("replay-retention");
        options.AddJob<ReplayRetentionJob>(job => job.WithIdentity(retention));
        options.AddTrigger(trigger => trigger.WithIdentity("expire-replays-hourly").ForJob(retention)
            .WithSimpleSchedule(schedule => schedule.WithInterval(TimeSpan.FromHours(1)).RepeatForever()));
        var telemetry = new JobKey("telemetry-projection");
        options.AddJob<TelemetryJob>(job => job.WithIdentity(telemetry));
        options.AddTrigger(trigger => trigger.WithIdentity("telemetry-every-5-seconds").ForJob(telemetry)
            .WithSimpleSchedule(schedule => schedule.WithInterval(TimeSpan.FromSeconds(5)).RepeatForever()));
    }
    if(missionsEnabled)
    {
        var missions=new JobKey("mission-projection");
        options.AddJob<MissionJob>(job=>job.WithIdentity(missions));
        options.AddTrigger(trigger=>trigger.WithIdentity("missions-every-5-seconds").ForJob(missions)
            .WithSimpleSchedule(schedule=>schedule.WithInterval(TimeSpan.FromSeconds(5)).RepeatForever()));
    }
    if(deliveryEnabled)
    {
        var delivery=new JobKey("outbox-delivery");
        options.AddJob<DeliveryJob>(job=>job.WithIdentity(delivery));
        options.AddTrigger(trigger=>trigger.WithIdentity("delivery-every-5-seconds").ForJob(delivery)
            .WithSimpleSchedule(schedule=>schedule.WithInterval(TimeSpan.FromSeconds(5)).RepeatForever()));
    }
});
builder.Services.AddQuartzHostedService(options => options.WaitForJobsToComplete = true);
builder.Services.AddHostedService<CatalogRefreshListener>();
builder.Services.AddHostedService<ReleaseQueue>();
if(OperatingSystem.IsWindows())builder.Services.AddHostedService<LocalLobbyLauncher>();
if (OperatingSystem.IsWindows() && LobbyLauncherInstall.IsGameHost && deliveryEnabled)
{
    builder.Services.AddHostedService<GameHostMonitor>();
    builder.Services.AddHostedService<ServerLogJob>();
    builder.Services.AddHostedService<ServerAddonInstall>();
}
var host = builder.Build();
var source = host.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
var startup = System.Diagnostics.Stopwatch.StartNew();
while (true)
{
    try
    {
        if (!await Database.IsReady(source, default))
            throw new InvalidOperationException("Apply database migrations before starting the worker.");
        break;
    }
    catch (Npgsql.NpgsqlException error) when (error.IsTransient && startup.Elapsed < TimeSpan.FromMinutes(5))
    {
        Console.Error.WriteLine("Waiting for the website database to accept worker connections.");
        await Task.Delay(TimeSpan.FromSeconds(5));
    }
}
if(args.Contains("--catalog-once"))
{
    var database=host.Services.GetRequiredService<Npgsql.NpgsqlDataSource>();
    await CatalogJob.Refresh(database, builder.Configuration, host.Services.GetRequiredService<ILogger<CatalogJob>>(), default);
    if(builder.Configuration.GetValue<bool>("Missions:Enabled"))await MissionDetails.Backfill(database,builder.Configuration["Ingest:ArchivePath"]!,default);
    Console.WriteLine("Mission catalogue updated.");return;
}
await host.RunAsync();

