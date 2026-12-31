using Discord;
using Discord.WebSocket;
using Npgsql;
using System.Text.RegularExpressions;

namespace GC.Web;

internal static class DiscordPlayers
{
    internal const string Name = "players";
    const string Description = "Privately list players on the GC game server";
    internal const string Unavailable = "The live player list is unavailable. Try again in 30 seconds.";

    internal static async Task Register(SocketGuild guild)
    {
        var commands = await guild.GetApplicationCommandsAsync();
        if (!commands.Any(c => c.Type == ApplicationCommandType.Slash && c.Name == Name && c.Description == Description))
            await guild.CreateApplicationCommandAsync(new SlashCommandBuilder().WithName(Name).WithDescription(Description).Build());
        if (!commands.Any(c => c.Type == ApplicationCommandType.Slash && c.Name == DiscordReviews.Name && c.Description == DiscordReviews.Description))
            await guild.CreateApplicationCommandAsync(DiscordReviews.Command());
    }

    internal static async Task Reply(SocketSlashCommand command, NpgsqlDataSource db, Guid? session,
        ILogger logger, CancellationToken stopping)
    {
        try
        {
            await command.DeferAsync(ephemeral:true);
            string[] pages;
            try
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                deadline.CancelAfter(TimeSpan.FromSeconds(5));
                pages = await Read(db, await GamePresence.Snapshot(db, deadline.Token, session), deadline.Token);
            }
            catch (Exception e)
            {
                logger.LogWarning("Player lookup failed ({Cause})", e.GetType().Name);
                pages = [Unavailable];
            }
            await command.ModifyOriginalResponseAsync(p => { p.Content = pages[0]; p.AllowedMentions = AllowedMentions.None; });
            foreach (var page in pages.Skip(1))
                await command.FollowupAsync(page, ephemeral:true, allowedMentions:AllowedMentions.None);
        }
        catch (Exception e) { logger.LogWarning("Private player response failed ({Cause})", e.GetType().Name); }
    }

    internal static Task<string[]> Read(NpgsqlDataSource db, ServerStatus status, CancellationToken ct)
        => status.Names is {Length:>0} names && status.Presence.Players==names.Length
            ? Task.FromResult(Format(names.ToList(),names.Length)) : Read(db,status.Presence,ct);

    internal static async Task<string[]> Read(NpgsqlDataSource db, GamePresence presence, CancellationToken ct)
    {
        if (presence == GamePresence.Offline) return ["The GC server is offline."];
        if (presence.Players == 0) return ["No players are on the GC server."];
        if (presence.Session is not Guid session || presence.Players is not int count) return [Unavailable];

        return Format(await Names(db,session,ct),count);
    }

    internal static async Task<List<string>> Names(NpgsqlDataSource db,Guid session,CancellationToken ct)
    {
        // Only assignments reaching the end of the latest statistics snapshot are active.
        await using var query = db.CreateCommand("""
            WITH latest AS (
                SELECT b.server_id,b.mission_id,b.revision,b.finished,
                       (b.header::jsonb->>'durationSeconds')::float8 AS duration
                FROM gc.game_host_status h JOIN gc.mission_batches b USING(server_id)
                WHERE b.mission_id=$1 AND b.stream='stats'
                ORDER BY b.revision DESC LIMIT 1
            )
            SELECT p.name FROM latest b
            JOIN gc.mission_players p USING(server_id,mission_id,revision)
            JOIN gc.ingest_receipts r ON r.server_id=b.server_id AND r.recording_id=b.mission_id
                AND r.stream='stats' AND r.revision=b.revision
            WHERE NOT b.finished AND r.received_at>now()-interval '100 seconds'
              AND EXISTS (SELECT FROM jsonb_array_elements(p.details->'assignments') a
                          WHERE (a->>'untilSeconds')::float8 >= b.duration)
            """);
        query.Parameters.AddWithValue(session);
        await using var rows = await query.ExecuteReaderAsync(ct);
        var names = new List<string>();
        while (await rows.ReadAsync(ct)) names.Add(rows.GetString(0));
        return names;
    }

    internal static string[] Format(List<string> names, int count)
    {
        if (names.Count != count) return [Unavailable];
        var pages = new List<string>();
        var page = $"**GC server · {count} {(count == 1 ? "player" : "players")}**";
        foreach (var raw in names.Order(StringComparer.OrdinalIgnoreCase))
        {
            var name = Regex.Replace(raw, @"[\p{Cc}\p{Cf}\s]+", " ").Trim().Replace('`','ˋ');
            if (name.Length is 0 or > 1900) return [Unavailable];
            var line = $"`{name}`";
            if (page.Length + 1 + line.Length > 2000)
            {
                pages.Add(page);
                page = "**GC server · continued**";
            }
            page += "\n" + line;
        }
        pages.Add(page);
        return pages.ToArray();
    }
}
