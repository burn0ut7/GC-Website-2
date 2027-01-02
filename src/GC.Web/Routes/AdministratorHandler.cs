using System.Security.Claims;
using GC.Infrastructure;
using Microsoft.AspNetCore.Authorization;
using Npgsql;

namespace GC.Web;

public class AdministratorRequirement(string? roleSetting = null, string? alternate = null, bool exact = false) : IAuthorizationRequirement
{
    public string? Alternate { get; } = alternate;
    public bool Exact { get; } = exact;
    public string? RoleSetting { get; } = roleSetting;
}

public sealed class AdminMenuRequirement : AdministratorRequirement { public const string Policy = "admin-menu"; }
public sealed class ReportReadRequirement : AdministratorRequirement { public const string Policy = "read-reports"; }
public sealed class ReportWriteRequirement : AdministratorRequirement { public const string Policy = "write-reports"; }

public sealed class SessionReadRequirement : AdministratorRequirement
{
    public const string Policy = "session-read";
    public const string Message = "The website could not verify a Member, Admin, Developer or Arma GM role in the Global Conflicts Discord.";
}

public sealed class MapManagementRequirement : AdministratorRequirement
{
    public const string Policy = "manage-maps";
    public const string Message = "Adding map packages requires the Admin or Developer role in the Global Conflicts Discord.";
}

public sealed class MapReadRequirement : AdministratorRequirement { public const string Policy = "read-maps"; }

public sealed class SessionDeletionRequirement : AdministratorRequirement { public const string Policy = "delete-sessions"; }

public sealed class EventManagementRequirement : AdministratorRequirement { public const string Policy = "manage-events"; }

public sealed class ManualMissionRequirement : AdministratorRequirement { }

public sealed class MissionLaunchRequirement : AdministratorRequirement { }

// Resolve authority on every request; no privileged role is cached in the login cookie.
public sealed class AdministratorHandler(IServiceProvider services, DiscordDeveloperAccess access)
    : AuthorizationHandler<AdministratorRequirement>
{
    protected override async Task HandleRequirementAsync(AuthorizationHandlerContext context, AdministratorRequirement requirement)
    {
        if (context.User.Identity?.IsAuthenticated != true ||
            !Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var user)) return;
        var database = services.GetService<NpgsqlDataSource>();
        if (database is null) return;
        var cancellation = (context.Resource as HttpContext)?.RequestAborted ?? CancellationToken.None;
        var identity = await Accounts.DiscordIdentity(database, user, cancellation);
        var fresh = requirement.RoleSetting is not null && context.Resource is HttpContext http && HttpMethods.IsPost(http.Request.Method);
        if (identity is not { } discord) return;
        if (requirement is AdminMenuRequirement)
        {
            var ids=await services.GetRequiredService<AccountRoles>().AdminMenuIds(cancellation);
            if(await access.HasAnyRole(discord.Subject,ids,cancellation,false))context.Succeed(requirement);
            return;
        }
        if (requirement is ReportReadRequirement or ReportWriteRequirement or SessionDeletionRequirement
            or MissionLaunchRequirement or ManualMissionRequirement)
        {
            var roles=services.GetRequiredService<AccountRoles>();
            var refresh=requirement is not ReportReadRequirement && context.Resource is HttpContext request &&
                !HttpMethods.IsGet(request.Request.Method) && !HttpMethods.IsHead(request.Request.Method);
            // Staff can launch existing missions. Editing and manual creation still require writers.
            var ids=requirement is ReportReadRequirement or MissionLaunchRequirement
                ? await roles.ReportReaderIds(cancellation,fresh:refresh)
                : await roles.ReportWriterIds(refresh,cancellation);
            if(await access.HasAnyRole(discord.Subject,ids,cancellation,refresh))context.Succeed(requirement);
            return;
        }
        if (requirement is SessionReadRequirement or MapReadRequirement)
        {
            var ids=await services.GetRequiredService<AccountRoles>().SessionReadIds(cancellation);
            if (requirement is MapReadRequirement)
                ids=ids.Union(await services.GetRequiredService<AccountRoles>().EventManagerIds(false,cancellation)).ToArray();
            if (await access.HasAnyRole(discord.Subject,ids,cancellation,false)) context.Succeed(requirement);
            return;
        }
        if (requirement is EventManagementRequirement)
        {
            var refresh = context.Resource is HttpContext request && !HttpMethods.IsGet(request.Request.Method);
            var ids = await services.GetRequiredService<AccountRoles>().EventManagerIds(refresh, cancellation);
            if (await access.HasAnyRole(discord.Subject, ids, cancellation, refresh)) context.Succeed(requirement);
            return;
        }
        if (requirement.RoleSetting is null)
        {
            var refresh = context.Resource is HttpContext request && !HttpMethods.IsGet(request.Request.Method)
                && !HttpMethods.IsHead(request.Request.Method);
            var ids = await services.GetRequiredService<AccountRoles>().AdministratorIds(refresh, cancellation);
            if (await access.HasAnyRole(discord.Subject, ids, cancellation, refresh)) context.Succeed(requirement);
            return;
        }
        if (await access.HasRole(discord.Subject, cancellation, requirement.RoleSetting, fresh, requirement.Exact) ||
            (requirement.Alternate is { } other && await access.HasRole(discord.Subject, cancellation, other, fresh, true)))
            context.Succeed(requirement);
    }
}
