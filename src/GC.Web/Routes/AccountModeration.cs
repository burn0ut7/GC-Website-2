using System.Security.Claims;
using Microsoft.AspNetCore.Antiforgery;
using Npgsql;

namespace GC.Web;

public static class AccountModeration
{
    internal sealed class RestrictedAccountException : Exception { }

    internal static async Task<long?> SessionVersion(HttpContext context, Guid id)
    {
        var db = context.RequestServices.GetRequiredService<NpgsqlDataSource>();
        await using var query = db.CreateCommand("""
            SELECT session_version FROM gc.users WHERE id=$1 AND moderation_state IN ('active','hidden')
            """);
        query.Parameters.AddWithValue(id);
        return await query.ExecuteScalarAsync(context.RequestAborted) as long?;
    }

    public sealed record Change(string Action, string ExpectedStatus, string? Reason=null, string? Revision=null);

    public static void Map(RouteGroupBuilder routes) =>
        routes.MapPost("/accounts/{id:guid}/moderation", async Task<IResult> (
            Guid id, Change change, HttpContext context, IAntiforgery csrf, NpgsqlDataSource db, CancellationToken ct) =>
        {
            try { await csrf.ValidateRequestAsync(context); }
            catch (AntiforgeryValidationException) { return Results.BadRequest(); }
            if (!Guid.TryParse(context.User.FindFirstValue(ClaimTypes.NameIdentifier), out var actor))
                return Results.Unauthorized();
            if (id == actor) return Results.BadRequest(new { error = "self_moderation" });
            if (change.Reason is {Length:>500} || change.Reason?.Contains('\0')==true ||
                change.Revision is {Length:>32} || change.Revision?.Contains('\0')==true)
                return Results.BadRequest();
            var status = change.Action switch {
                "hide" when change.ExpectedStatus=="active" => "hidden",
                "ban" when change.ExpectedStatus is "active" or "hidden" => "banned",
                "remove" when change.ExpectedStatus!="removed" => "removed",
                "sign-out" when change.ExpectedStatus is "active" or "hidden" => change.ExpectedStatus,
                "restore" => "active", "reset-name" => change.ExpectedStatus, _ => null
            };
            if (status is null || change.ExpectedStatus is not ("active" or "hidden" or "banned" or "removed"))
                return Results.BadRequest();
            await using var connection = await db.OpenConnectionAsync(ct);
            await using var tx = await connection.BeginTransactionAsync(ct);
            await using var update = new NpgsqlCommand("""
                UPDATE gc.users SET moderation_state=$2, session_version=session_version +
                    CASE WHEN $4 OR ($2 IN ('banned','removed') AND moderation_state<>$2) THEN 1 ELSE 0 END
                WHERE id=$1 AND moderation_state=$3 AND ($5='' OR xmin::text=$5)
                """, connection, tx);
            update.Parameters.AddWithValue(id);
            update.Parameters.AddWithValue(status);
            update.Parameters.AddWithValue(change.ExpectedStatus);
            update.Parameters.AddWithValue(change.Action=="sign-out");
            update.Parameters.AddWithValue(change.Revision??"");
            if (await update.ExecuteNonQueryAsync(ct) != 1) return Results.Conflict();
            if (change.Action is "reset-name" or "remove" or "restore")
            {
                await using var reset = new NpgsqlCommand("""
                    UPDATE gc.account_preferences SET name_moderated=$2 WHERE user_id=$1
                    """, connection, tx);
                reset.Parameters.AddWithValue(id);
                reset.Parameters.AddWithValue(change.Action != "restore");
                await reset.ExecuteNonQueryAsync(ct);
            }
            await using var audit = new NpgsqlCommand("""
                INSERT INTO gc.account_moderation_log(actor,target,action,reason) VALUES ($1,$2,$3,nullif($4,''))
                """, connection, tx);
            audit.Parameters.AddWithValue(actor);
            audit.Parameters.AddWithValue(id);
            audit.Parameters.AddWithValue(change.Action);
            audit.Parameters.AddWithValue(change.Reason?.Trim()??"");
            await audit.ExecuteNonQueryAsync(ct);
            await tx.CommitAsync(ct);
            return Results.NoContent();
        });
}
