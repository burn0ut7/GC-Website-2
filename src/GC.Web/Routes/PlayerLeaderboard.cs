using System.IO.Compression;
using System.Text.Json;
using GC.Infrastructure;
using Microsoft.Extensions.Caching.Memory;
using Npgsql;

namespace GC.Web;

// Cache only the public gameplay snapshot. Sorts, comparisons, stat choices and
// name searches operate on this one dataset and never compete with game intake.
public sealed class PlayerLeaderboard : IDisposable
{
    private readonly MemoryCache cache=new(new MemoryCacheOptions { SizeLimit=16*1024*1024 });
    private readonly SemaphoreSlim build=new(1);
    private readonly record struct Window(long? Since,long? Before,long Published,bool Gzip);

    public static async Task<IResult> Read(long? since,long? before,HttpContext http,PlayerLeaderboard board,
        NpgsqlDataSource db,CancellationToken ct)
    {
        if (since is <0 or >253402300799 || before is <0 or >253402300799 || since>=before)
            return Results.BadRequest();
        // A late Discord confirmation or a removal must invalidate the cached ranking.
        await using var count=db.CreateCommand("""
            SELECT coalesce(bit_xor(hashtextextended(server_id::text||mission_id::text,0)),0)
            FROM gc.reported_missions
            """);
        var published=(long)(await count.ExecuteScalarAsync(ct))!;
        var gzip=http.Request.GetTypedHeaders().AcceptEncoding?.Any(e=>
            e.Value.Equals("gzip",StringComparison.OrdinalIgnoreCase) && (e.Quality??1)>0)==true;
        var key=new Window(since,before,published,gzip);
        var bytes=await board.Snapshot(db,key,ct);
        http.Response.Headers.Vary="Accept-Encoding";
        if (gzip)http.Response.Headers.ContentEncoding="gzip";
        return Results.Bytes(bytes,"application/json; charset=utf-8");
    }

    private async Task<byte[]> Snapshot(NpgsqlDataSource db,Window window,CancellationToken ct)
    {
        if (cache.TryGetValue(window,out byte[]? hit) && hit!=null)return hit;
        await build.WaitAsync(ct);
        try
        {
            if (cache.TryGetValue(window,out hit) && hit!=null)return hit;
            using var buffer=new MemoryStream();
            var data=new {players=GameRecords.Standings(db,window.Since,window.Before,ct)};
            if(window.Gzip)
            {
                await using var compressed=new GZipStream(buffer,CompressionLevel.Fastest,leaveOpen:true);
                await JsonSerializer.SerializeAsync(compressed,data,JsonSerializerOptions.Web,ct);
            }
            else await JsonSerializer.SerializeAsync(buffer,data,JsonSerializerOptions.Web,ct);
            var bytes=buffer.ToArray();
            cache.Set(window,bytes,new MemoryCacheEntryOptions {
                Size=bytes.Length+128,AbsoluteExpirationRelativeToNow=TimeSpan.FromMinutes(1)
            });
            return bytes;
        }
        finally { build.Release(); }
    }

    public void Dispose()
    {
        cache.Dispose();
        build.Dispose();
    }
}
