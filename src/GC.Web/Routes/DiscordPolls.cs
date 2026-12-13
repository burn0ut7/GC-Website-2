using Discord;
using Discord.WebSocket;
using Npgsql;

namespace GC.Web;

internal sealed class DiscordPolls(NpgsqlDataSource db, DiscordSocketClient client, ulong guildId,
    ILogger logger, CancellationToken stopping)
{
    internal const string Action = "Count votes";
    internal static ApplicationCommandProperties[] Commands() =>
    [
        new SlashCommandBuilder().WithName("count").WithDescription("Count a Discord poll by role in this channel")
            .AddOption("messageid", ApplicationCommandOptionType.String, "Poll message ID", isRequired:true)
            .AddOption("ephemeral", ApplicationCommandOptionType.Boolean, "Only show me the results")
            .AddOption("weighted", ApplicationCommandOptionType.Boolean, "Include weighted scores and winner").Build(),
        new MessageCommandBuilder().WithName(Action).Build()
    ];

    internal Task Slash(SocketSlashCommand command)
    {
        if (command.CommandName != "count" || command.GuildId != guildId) return Task.CompletedTask;
        object? Option(string key) => command.Data.Options.FirstOrDefault(x => x.Name == key)?.Value;
        ulong.TryParse(Option("messageid") as string, out var id);
        _ = Reply(command, null, id, Option("ephemeral") is true, Option("weighted") is true);
        return Task.CompletedTask;
    }

    internal Task Menu(SocketMessageCommand command)
    {
        if (command.CommandName == Action && command.GuildId == guildId)
            _ = Reply(command, command.Data.Message as IUserMessage, command.Data.Message.Id, true, true);
        return Task.CompletedTask;
    }

    async Task Reply(SocketCommandBase command, IUserMessage? selected, ulong id, bool hidden, bool weighted)
    {
        try
        {
            await command.DeferAsync(ephemeral:hidden);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(stopping);
            timeout.CancelAfter(TimeSpan.FromMinutes(3));
            var options = new RequestOptions { CancelToken=timeout.Token };
            if (command.User is not SocketGuildUser caller || command.Channel is not SocketGuildChannel channel
                || !caller.GetPermissions(channel).ReadMessageHistory)
                throw new PollError("You need permission to read channel history.");
            var message = selected ?? (id == 0 ? null : await command.Channel.GetMessageAsync(id, options:options) as IUserMessage);
            if (message?.Poll is null)
                throw new PollError("No readable poll found in this channel. Try Apps → Count votes on the poll itself.");
            var rows = await Count(db, client.GetGuild(guildId), message, timeout.Token);
            var embed = new EmbedBuilder().WithTitle("Poll results").WithUrl(message.GetJumpUrl())
                .WithDescription(Format(rows, weighted))
                .WithFooter("Members are informational only • Current Discord roles").Build();
            await command.ModifyOriginalResponseAsync(p => { p.Embed=embed; p.AllowedMentions=AllowedMentions.None; });
        }
        catch (Exception ex)
        {
            logger.LogWarning("Poll count failed ({Cause})",ex.GetType().Name);
            try
            {
                await command.FollowupAsync(ex is PollError ? ex.Message :
                    "Could not verify the poll or its voters. Check the message ID and bot permissions, then retry.", ephemeral:true);
                await command.DeleteOriginalResponseAsync();
            }
            catch (Exception failure) { logger.LogWarning("Poll response failed ({Cause})",failure.GetType().Name); }
        }
    }

    internal sealed class PollError(string message) : Exception(message);
    internal sealed record Roles(ulong Admin, ulong Moderator, ulong Member, ulong Voter);
    internal static async Task<Roles> Resolve(NpgsqlDataSource db, SocketGuild guild, CancellationToken ct)
    {
        await using var query = db.CreateCommand("SELECT voter_id FROM gc.playtime_roles WHERE guild_id=$1");
        query.Parameters.AddWithValue(guild.Id.ToString());
        if (!ulong.TryParse(await query.ExecuteScalarAsync(ct) as string, out var voter)
            || guild.GetRole(voter)?.Name.Trim() != "Voter")
            throw new PollError("The website's Voter role is unavailable.");
        ulong Role(ulong id, string name) => guild.GetRole(id)?.Id ??
            throw new PollError($"The {name} role is unavailable.");
        return new(Role(635885925003690006,"Admin"), Role(1212840904394809424,"Arma GM"),
            Role(746545788930359358,"Member"), voter);
    }

    internal sealed class Row(string label)
    {
        internal string Label { get; } = label;
        internal int Admins, Moderators, Members, Voters;
        internal void Add(Roles roles, IReadOnlyCollection<ulong> ids)
        {
            if (ids.Contains(roles.Admin)) Admins++;
            else if (ids.Contains(roles.Moderator)) Moderators++;
            else if (ids.Contains(roles.Voter)) Voters++;
            else if (ids.Contains(roles.Member)) Members++;
        }
    }

    internal static async Task<List<Row>> Count(NpgsqlDataSource db, SocketGuild guild, IUserMessage message, CancellationToken ct)
    {
        var roles = await Resolve(db,guild,ct);
        var options = new RequestOptions { CancelToken=ct };
        var rows = new List<Row>();
        var members = new Dictionary<ulong,IGuildUser?>();
        foreach (var answer in message.Poll!.Value.Answers)
        {
            var row = new Row(answer.PollMedia.Text ?? answer.PollMedia.Emoji?.ToString() ?? $"Option {answer.AnswerId}");
            rows.Add(row);
            var seen = new HashSet<ulong>();
            ulong? after = null;
            while (true)
            {
                var page = (await message.GetPollAnswerVotersAsync(answer.AnswerId,100,after,options).FlattenAsync()).ToArray();
                foreach (var user in page)
                {
                    if (user.IsBot || !seen.Add(user.Id)) continue;
                    if (!members.TryGetValue(user.Id,out var member))
                        members[user.Id] = member = await ((IGuild)guild).GetUserAsync(user.Id,options:options);
                    if (member != null) row.Add(roles,member.RoleIds);
                }
                if (page.Length < 100) break;
                var next = page.Max(x=>x.Id);
                if (next <= after) throw new PollError("Incomplete voter list. Try again later.");
                after=next;
            }
        }
        return rows;
    }

    internal static string Format(List<Row> rows, bool weighted)
    {
        var gm = rows.Sum(x=>x.Moderators);
        var voters = rows.Sum(x=>x.Voters);
        int Score(Row x) => x.Admins + (x.Moderators > gm/2 ? 1 : 0) + (x.Voters > voters/2 ? 1 : 0);
        var lines = rows.Select((x,i) => $"**{i+1}. {FormatLabel(x.Label)}**" +
            (weighted ? $" · {Score(x)} pts" : "") +
            $"\nAdmins {x.Admins} | Game Moderators {x.Moderators} | Members {x.Members} | Voters {x.Voters}").ToList();
        if (weighted)
        {
            var best = rows.Max(Score);
            var winners = rows.Where(x=>Score(x)==best).ToArray();
            lines.Add(best==0 ? "No winner · no weighted points" : winners.Length>1 ? $"Tie · {best} pts each" :
                $"**Winner · {FormatLabel(winners[0].Label)}**");
        }
        return string.Join("\n\n",lines);
    }
    static string FormatLabel(string text) => Discord.Format.Sanitize(text.Replace('\n',' '));
}
