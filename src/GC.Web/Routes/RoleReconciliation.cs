using System.Collections.Concurrent;
using System.Text.Json;
using GC.Infrastructure;
using Npgsql;

namespace GC.Web;

// Keep Discord's gateway dispatch thread independent of PostgreSQL availability.
// Socket lookups serve current roles. PostgreSQL is the durable display snapshot.
internal sealed class RoleReconciliation(IServiceProvider services,IConfiguration config,DiscordRoleGateway gateway,
    ILogger<RoleReconciliation> logger) : BackgroundService
{
    readonly ConcurrentDictionary<string,DiscordMemberRoles.Observation> pending=new();
    readonly SemaphoreSlim wake=new(0,1);
    int full=1;

    internal void Request()
    {
        Interlocked.Exchange(ref full,1);
        Signal();
    }

    internal void Observe(DiscordMemberRoles.Observation member)
    {
        pending[member.Subject]=member;
        Signal();
    }

    void Signal()
    {
        try { wake.Release(); }
        catch (SemaphoreFullException) { /* a batch is already scheduled */ }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        if (services.GetService<NpgsqlDataSource>() is not { } db ||
            config["Discord:GuildId"] is not { Length:>0 } guild) return;
        var next=DateTime.UtcNow;
        while (!ct.IsCancellationRequested)
        {
            var delay=next-DateTime.UtcNow;
            if (delay>TimeSpan.Zero) await wake.WaitAsync(delay,ct);
            await Task.Delay(250,ct);
            if (!gateway.Connected)
            {
                pending.Clear();
                Interlocked.Exchange(ref full,1);
                next=DateTime.UtcNow.AddMinutes(1);
                continue;
            }
            var all=Interlocked.Exchange(ref full,0)!=0 || DateTime.UtcNow>=next;
            var observed=DateTime.UtcNow;
            try
            {
                var batch=new Dictionary<string,DiscordMemberRoles.Observation>();
                foreach (var key in pending.Keys)
                    if (pending.TryRemove(key,out var item)) batch[key]=item;
                if (all)
                {
                    if (gateway.LiveCatalog(guild) is { Length:>0 } roles)
                        await StoreCatalog(db,guild,roles,observed,ct);
                    await using var links=db.CreateCommand("SELECT subject FROM gc.external_identities WHERE provider='discord'");
                    await using var rows=await links.ExecuteReaderAsync(ct);
                    while (await rows.ReadAsync(ct))
                    {
                        var subject=rows.GetString(0);
                        if (!batch.ContainsKey(subject) && gateway.LiveMember(guild,subject) is {} current)
                            batch[subject]=current;
                    }
                    next=observed.AddMinutes(15);
                }
                foreach (var members in batch.Values.Chunk(250))
                    await DiscordMemberRoles.SaveMany(db,guild,members,observed,ct);
            }
            catch (Exception e) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning("Role display sync delayed ({Cause})",e.GetType().Name);
                Interlocked.Exchange(ref full,1);
                await Task.Delay(TimeSpan.FromSeconds(5),ct);
                next=DateTime.UtcNow;
            }
        }
    }

    internal static async Task StoreCatalog(NpgsqlDataSource db,string guild,AccountRoles.Role[] roles,DateTime now,CancellationToken ct)
    {
        await using var save=db.CreateCommand("""
            INSERT INTO gc.discord_role_display AS d(guild_id,roles,observed_at) VALUES($1,$2::jsonb,$3)
            ON CONFLICT(guild_id) DO UPDATE SET roles=excluded.roles,observed_at=excluded.observed_at
            WHERE d.observed_at<=excluded.observed_at
            """);
        save.Parameters.AddWithValue(guild);
        save.Parameters.AddWithValue(JsonSerializer.Serialize(roles));
        save.Parameters.AddWithValue(now);
        await save.ExecuteNonQueryAsync(ct);
    }

    internal static async Task<AccountRoles.Role[]?> Catalog(NpgsqlDataSource db,string guild,CancellationToken ct)
    {
        await using var query=db.CreateCommand("""
            SELECT roles::text FROM gc.discord_role_display WHERE guild_id=$1 AND observed_at>=now()-interval '1 day'
            """);
        query.Parameters.AddWithValue(guild);
        return await query.ExecuteScalarAsync(ct) is string data ? JsonSerializer.Deserialize<AccountRoles.Role[]>(data) : null;
    }
}
