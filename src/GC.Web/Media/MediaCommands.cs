using Discord;
using Discord.WebSocket;
using GC.Infrastructure;

namespace GC.Web;

internal sealed class MediaCommands(MediaStore store,MediaDiscord discord,DiscordDeveloperAccess access,
    AccountRoles roles,ILogger<MediaCommands> log)
{
    internal const string Slash="media", Menu="Tag mission", Prefix="gc:mission:";
    internal static ApplicationCommandProperties[] Commands() =>
    [
        new SlashCommandBuilder().WithName(Slash).WithDescription("Tag your latest media post with a mission")
            .AddOption("mission",ApplicationCommandOptionType.String,"Recent missions or search by name or map",
                isRequired:true,isAutocomplete:true,maxLength:100)
            .AddOption("post",ApplicationCommandOptionType.String,"Message link, or leave blank for your latest post",
                maxLength:150).Build(),
        new MessageCommandBuilder().WithName(Menu).Build()
    ];

    internal static string Label(MissionCatalog.MediaMission mission, DateTime today)
    {
        var played=mission.LastPlayed is long time && time is >0 and <=253402300799
            ? DateTimeOffset.FromUnixTimeSeconds(time).UtcDateTime : (DateTime?)null;
        var when=played is not {} date ? "" : date.Date==today.Date ?
            $"Today {date:HH:mm} UTC · " : $"{date:dd MMM yyyy} · ";
        return MediaDiscord.Short(when+mission.Name+(string.IsNullOrWhiteSpace(mission.Map)?"":" · "+mission.Map),100);
    }

    internal static string? MessageId(string? value,MediaSpace space)
    {
        var text=value?.Trim()??"";
        var prefix=$"https://discord.com/channels/{space.Guild}/{space.Uploads}/";
        if (text.StartsWith(prefix,StringComparison.Ordinal)) text=text[prefix.Length..];
        return ulong.TryParse(text,out var number) && number>0 && text==number.ToString()?text:null;
    }

    internal void Listen(DiscordSocketClient client,CancellationToken ct)
    {
        client.GuildMemberUpdated+=(before,user)=>
        {
            if (discord.Current is {} space && user.Guild.Id.ToString()==space.Guild && before.HasValue &&
                before.Value.Roles.Any(r=>r.Id.ToString()==space.Role) && !user.Roles.Any(r=>r.Id.ToString()==space.Role))
                _=RoleRemoved(user.Id,ct);
            return Task.CompletedTask;
        };
        client.UserLeft+=(guild,user)=>
        {
            if (discord.Current?.Guild==guild.Id.ToString()) _=RoleRemoved(user.Id,ct);
            return Task.CompletedTask;
        };
        client.MessageReceived+=msg=>
        {
            if (msg.Source==MessageSource.User && msg.Attachments.Count>0)
                discord.Changed(msg.Channel.Id,msg.Id,false,ct);
            return Task.CompletedTask;
        };
        client.MessageUpdated+=(_,msg,channel)=>{discord.Changed(channel.Id,msg.Id,false,ct);return Task.CompletedTask;};
        client.MessageDeleted+=(msg,channel)=>{discord.Changed(channel.Id,msg.Id,true,ct);return Task.CompletedTask;};
        client.MessagesBulkDeleted+=(messages,channel)=>
        {
            foreach (var msg in messages) discord.Changed(channel.Id,msg.Id,true,ct);
            return Task.CompletedTask;
        };
        client.AutocompleteExecuted+=command=>
        {
            if (command.Data.CommandName==Slash) _=Complete(command,ct);
            return Task.CompletedTask;
        };
        client.SlashCommandExecuted+=command=>
        {
            if (command.CommandName==Slash)
            {
                string? Read(string key)=>command.Data.Options.FirstOrDefault(x=>x.Name==key)?.Value as string;
                _=Reply(command,Read("post"),Read("mission")??"",ct);
            }
            return Task.CompletedTask;
        };
        client.MessageCommandExecuted+=command=>
        {
            if (command.CommandName==Menu) _=Reply(command,command.Data.Message.Id.ToString(),null,ct);
            return Task.CompletedTask;
        };
        client.SelectMenuExecuted+=input=>
        {
            if (input.Data.CustomId.StartsWith(Prefix,StringComparison.Ordinal))
                _=Reply(input,input.Data.CustomId[Prefix.Length..],input.Data.Values.FirstOrDefault()??"",ct);
            return Task.CompletedTask;
        };
    }

    async Task RoleRemoved(ulong user,CancellationToken ct)
    {
        try
        {
            if (await store.Creator(user.ToString(),null,ct) is Guid creator) await store.Pause(creator,ct);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        { log.LogWarning("Media role change deferred ({Cause})",ex.GetType().Name); }
    }

    MediaSpace? Room(SocketInteraction input) => discord.Current is {} space &&
        input.GuildId?.ToString()==space.Guild && input.ChannelId?.ToString()==space.Uploads ? space : null;

    async Task Complete(SocketAutocompleteInteraction input,CancellationToken ct)
    {
        try
        {
            using var deadline=CancellationTokenSource.CreateLinkedTokenSource(ct);
            deadline.CancelAfter(1800);
            var choices=Room(input) is null ? [] : await store.Choices(input.Data.Current.Value as string,deadline.Token);
            await input.RespondAsync(choices.Select(m=>new AutocompleteResult(Label(m,DateTime.UtcNow),m.Id.ToString())));
        }
        catch (Exception ex)
        {
            log.LogWarning("Media autocomplete unavailable ({Cause})",ex.GetType().Name);
            if (!input.HasResponded) try { await input.RespondAsync(Array.Empty<AutocompleteResult>()); }
                catch (Exception) { /* expired interaction */ }
        }
    }

    async Task Reply(SocketInteraction input,string? requested,string? mission,CancellationToken ct)
    {
        Task Respond(string content,MessageComponent? components=null) => input.ModifyOriginalResponseAsync(p=>
        {
            p.Content=content;
            p.Components=components??new ComponentBuilder().Build();
            p.AllowedMentions=AllowedMentions.None;
        });
        try
        {
            if (input is SocketMessageComponent component) await component.DeferAsync();
            else await input.DeferAsync(ephemeral:true);
            if (Room(input) is not {} space)
            {
                await Respond(discord.Current is {} active && input.GuildId?.ToString()==active.Guild?
                    $"Only available in <#{active.Uploads}>.":"Media unavailable.");
                return;
            }
            var subject=input.User.Id.ToString();
            var assigned=await access.ReadRoles(subject,ct);
            var moderator=assigned is not null && assigned.Overlaps(await roles.MediaModeratorIds(true,ct));
            if (assigned is null || !assigned.Contains(space.Role) && !moderator)
            { await Respond("Media role required."); return; }
            var message=MessageId(requested,space);
            if (requested is null)
            {
                await discord.CatchUp(space,ct);
                message=await store.Latest(subject,ct);
            }
            if (message is null) { await Respond("No media post found in this channel."); return; }
            var link=$"[Post](https://discord.com/channels/{space.Guild}/{space.Uploads}/{message})";
            if (mission is null)
            {
                var rows=await store.Choices(null,ct);
                if (rows.Length==0) { await Respond("No missions found."); return; }
                var menu=new SelectMenuBuilder().WithCustomId(Prefix+message).WithPlaceholder("Recent missions · search with /media");
                foreach (var row in rows) menu.AddOption(Label(row,DateTime.UtcNow),row.Id.ToString());
                await Respond(link,new ComponentBuilder().WithSelectMenu(menu).Build());
                return;
            }
            if (await store.ResolveMission(mission,ct) is not Guid id)
            { await Respond("Choose a mission from the list."); return; }
            if (requested is not null) await discord.CatchPost(space,message,ct);
            if (await store.Tag(null,message,id,subject,moderator,ct)==0)
            { await Respond("No editable media found for this post."); return; }
            var name=await store.MissionName(id,ct)??"Mission tagged";
            await Respond($"{link} · [{Discord.Format.Sanitize(MediaDiscord.Short(name,100))}](https://new.globalconflicts.net/missions?id={id}) ✓");
        }
        catch (Exception ex)
        {
            log.LogWarning("Discord media tag failed ({Cause})",ex.GetType().Name);
            try { await Respond("Tag failed. Try again."); } catch (Exception) { /* expired interaction */ }
        }
    }
}
