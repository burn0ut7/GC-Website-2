using Discord;
using Discord.WebSocket;
using Npgsql;

namespace GC.Web;

internal sealed class DiscordReviews(NpgsqlDataSource db, MediaStore missions, ulong guild, ILogger log, CancellationToken stopping)
{
    internal const string Name = "review";
    internal const string Description = "Give a mission a permanent thumbs up or thumbs down";
    const string Prefix = "gc:review:";
    const string Account = "https://new.globalconflicts.net/account.html#connections";

    internal static SlashCommandProperties Command() => new SlashCommandBuilder()
        .WithName(Name).WithDescription(Description)
        .AddOption("mission",ApplicationCommandOptionType.String,"Recent missions or search by name or map",
            isRequired:true,isAutocomplete:true,maxLength:100).Build();

    // The public buttons only open private confirmations. Never update the shared message.
    internal static object[] Buttons(Guid id) => [new {
        type=1, components=new[] {
            new { type=2, style=2, emoji=new { name="👍" }, custom_id=$"{Prefix}{id:N}:up" },
            new { type=2, style=2, emoji=new { name="👎" }, custom_id=$"{Prefix}{id:N}:down" }
        }
    }];

    internal void Listen(DiscordSocketClient client)
    {
        client.AutocompleteExecuted += input =>
        {
            if (input.GuildId == guild && input.Data.CommandName == Name) _ = Complete(input);
            return Task.CompletedTask;
        };
        client.SlashCommandExecuted += input =>
        {
            if (input.GuildId == guild && input.CommandName == Name)
                _ = Reply(input,input.Data.Options.FirstOrDefault(x=>x.Name=="mission")?.Value as string ?? "","choose");
            return Task.CompletedTask;
        };
        client.ButtonExecuted += input =>
        {
            if (input.GuildId == guild && input.Message.Author.Id == client.CurrentUser.Id &&
                Parse(input.Data.CustomId,input.User.Id) is { } request)
                _ = Reply(input,request.Id.ToString(),request.Action);
            return Task.CompletedTask;
        };
    }

    internal static (Guid Id, string Action)? Parse(string value, ulong user)
    {
        if (!value.StartsWith(Prefix,StringComparison.Ordinal)) return null;
        var parts=value[Prefix.Length..].Split(':');
        if (parts.Length is <2 or >3 || !Guid.TryParseExact(parts[0],"N",out var id)) return null;
        if (parts.Length==2 && parts[1] is "up" or "down") return (id,parts[1]);
        return parts.Length==3 && parts[2]==user.ToString() && parts[1] is "pick-up" or "pick-down" or "save-up" or "save-down" or "cancel"
            ? (id,parts[1]) : null;
    }

    async Task Complete(SocketAutocompleteInteraction input)
    {
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(1800);
            var list=await missions.Choices(input.Data.Current.Value as string,deadline.Token);
            await input.RespondAsync(list.Select(m=>new AutocompleteResult(MediaCommands.Label(m,DateTime.UtcNow),m.Id.ToString())));
        }
        catch (Exception e)
        {
            log.LogWarning("Review suggestions unavailable ({Cause})",e.GetType().Name);
            if (!input.HasResponded) try { await input.RespondAsync(Array.Empty<AutocompleteResult>()); } catch { /* expired */ }
        }
    }

    internal static (string Text, MessageComponent Controls) Prompt(Guid id, ulong user, string action, MissionReviews.Result result)
    {
        string Key(string verb) => $"{Prefix}{id:N}:{verb}:{user}";
        var buttons = new ComponentBuilder();
        var summary = result.Summary;
        var name = MediaDiscord.Short(result.Title.Replace('\n',' ').Replace('\r',' ').Replace('\u0060','ˋ'),150);
        var title = $"\u0060{name}\u0060  ·  👍 {summary.Up}   👎 {summary.Down}  ·  [Mission](https://new.globalconflicts.net/missions?id={id})\n";
        string text;
        if (summary.State=="link") text=$"[Connect Discord and Steam]({Account}) to review.";
        else if (summary.State=="restricted") text="Reviews are unavailable for this account.";
        else if (summary.State=="reviewed")
        {
            var icon=summary.Mine switch { "up"=>"👍 ", "down"=>"👎 ", _=>"" };
            text=icon+(result.Created ? "Review saved." : "Already reviewed.");
        }
        else if (action=="choose")
        {
            text="Review this mission";
            buttons.WithButton(customId:Key("pick-up"),emote:new Emoji("👍"),style:ButtonStyle.Secondary)
                .WithButton(customId:Key("pick-down"),emote:new Emoji("👎"),style:ButtonStyle.Secondary);
        }
        else
        {
            var up = action is "up" or "pick-up";
            text="This review is permanent.";
            buttons.WithButton("Confirm",Key(up ? "save-up" : "save-down"),ButtonStyle.Primary,new Emoji(up ? "👍" : "👎"))
                .WithButton("Cancel",Key("cancel"),ButtonStyle.Secondary);
        }
        return (title+text, buttons.Build());
    }

    async Task Reply(SocketInteraction input,string mission,string action)
    {
        Task Show(string text,MessageComponent? buttons=null) => input.ModifyOriginalResponseAsync(p=>{
            p.Content=text;
            p.Components=buttons ?? new ComponentBuilder().Build();
            p.AllowedMentions=AllowedMentions.None;
        });
        try
        {
            if (input is SocketMessageComponent component)
            {
                if (action is "up" or "down") await component.DeferLoadingAsync(ephemeral:true);
                else await component.DeferAsync();
            }
            else await input.DeferAsync(ephemeral:true);
            if (action=="cancel") { await Show("Review cancelled."); return; }
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(stopping);
            deadline.CancelAfter(TimeSpan.FromSeconds(5));
            var vote=action switch { "save-up"=>"up", "save-down"=>"down", _=>null };
            if (await missions.ResolveMission(mission,deadline.Token) is not Guid id ||
                await MissionReviews.Discord(db,id,input.User.Id,vote,deadline.Token) is not {} result)
            {
                await Show("Choose a listed mission with /review.");
                return;
            }
            var prompt=Prompt(id,input.User.Id,action,result);
            await Show(prompt.Text,prompt.Controls);
        }
        catch (Exception e)
        {
            log.LogWarning("Private mission review unavailable ({Cause})",e.GetType().Name);
            if (input.HasResponded) try { await Show("Couldn’t verify the review. Check with /review."); }
                catch { /* interaction expired */ }
        }
    }
}
