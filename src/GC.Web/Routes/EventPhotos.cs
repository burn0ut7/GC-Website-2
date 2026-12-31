using System.Buffers.Binary;
using System.Text.Json;
using Microsoft.AspNetCore.Mvc;
using Npgsql;

namespace GC.Web;

internal static class EventPhotos
{
    internal sealed record Input(Guid? Id,string? Alt,byte[]? Image=null,byte[]? Preview=null);
    internal sealed record Photo(Guid Id,string Alt);
    internal const int UploadLimit=5*1024*1024;
    // The schedule and details carry the references only, never the photo bytes.
    internal const string References="""
        (SELECT coalesce(jsonb_agg(jsonb_build_object('id',p.id,'alt',p.alt) ORDER BY p.position),'[]')::text
         FROM gc.event_photos p WHERE p.event_id=e.id)
        """;
    internal static Photo[] Read(NpgsqlDataReader reader,int ordinal)=>
        JsonSerializer.Deserialize<Photo[]>(reader.GetString(ordinal),JsonSerializerOptions.Web)!;

    internal static void Map(WebApplication app)
    {
        app.MapGet("/api/events/photos/{id:guid}",async (Guid id,bool? preview,HttpContext http,
            [FromServices] NpgsqlDataSource db,CancellationToken ct)=>{
            await using var cmd=db.CreateCommand(preview==true
                ? "SELECT preview FROM gc.event_photos WHERE id=$1"
                : "SELECT image FROM gc.event_photos WHERE id=$1");
            cmd.Parameters.AddWithValue(id);
            if(await cmd.ExecuteScalarAsync(ct) is not byte[] bytes) return Results.NotFound();
            http.Response.Headers.CacheControl="public, max-age=300";
            http.Response.Headers.XContentTypeOptions="nosniff";
            http.Response.Headers.ContentSecurityPolicy="default-src 'none'; sandbox";
            return Results.Bytes(bytes,"image/jpeg");
        });
    }

    internal static async Task<IResult?> Save(Guid eventId,Input[] photos,NpgsqlConnection conn,NpgsqlTransaction tx,CancellationToken ct)
    {
        if(photos.Length>4 || photos.Any(p=>p==null || p.Alt is {Length:>120}))
            return Results.BadRequest(new {error="Choose up to four photos with captions of 120 characters or less."});
        var keep=photos.Where(p=>p.Id.HasValue).Select(p=>p.Id!.Value).ToArray();
        if(keep.Distinct().Count()!=keep.Length) return Results.BadRequest(new {error="A photo is repeated."});
        await using var remove=new NpgsqlCommand("DELETE FROM gc.event_photos WHERE event_id=$1 AND NOT(id=ANY($2))",conn,tx);
        remove.Parameters.AddWithValue(eventId);
        remove.Parameters.AddWithValue(keep);
        await remove.ExecuteNonQueryAsync(ct);
        for(short i=0;i<photos.Length;i++)
        {
            var photo=photos[i];
            await using var cmd=new NpgsqlCommand(photo.Id.HasValue
                ? "UPDATE gc.event_photos SET position=$2,alt=$3 WHERE event_id=$1 AND id=$4"
                : "INSERT INTO gc.event_photos(event_id,position,alt,image,preview) VALUES($1,$2,$3,$4,$5)",conn,tx);
            cmd.Parameters.AddWithValue(eventId);
            cmd.Parameters.AddWithValue(i);
            cmd.Parameters.AddWithValue(photo.Alt?.Trim()??"");
            if(photo.Id is Guid id)
            {
                if(photo.Image!=null || photo.Preview!=null) return Results.BadRequest();
                cmd.Parameters.AddWithValue(id);
            }
            else
            {
                if(!Jpeg(photo.Image,716800,1920) || !Jpeg(photo.Preview,102400,640))
                    return Results.BadRequest(new {error="Could not read that photo. Try another image."});
                cmd.Parameters.AddWithValue(photo.Image!);
                cmd.Parameters.AddWithValue(photo.Preview!);
            }
            if(await cmd.ExecuteNonQueryAsync(ct)!=1) return Results.Conflict(new {error="The gallery changed. Reload this event."});
        }
        return null;
    }

    // The editor resizes and strips camera metadata before upload. Accept only
    // standalone, bounded baseline/progressive JPEG frames, never remote URLs or SVG.
    internal static bool Jpeg(byte[]? bytes,int limit,int dimension)
    {
        if(bytes==null || bytes.Length is <32 || bytes.Length>limit || bytes[0]!=0xff || bytes[1]!=0xd8 ||
            bytes[^2]!=0xff || bytes[^1]!=0xd9) return false;
        bool frame=false;
        for(int i=2;i+4<bytes.Length;)
        {
            if(bytes[i++]!=0xff) return false;
            byte marker=bytes[i++];
            int n=BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i));
            if(n<2 || i+n>bytes.Length-2) return false;
            if(marker==0xda) return frame && n>=6 && i+n<bytes.Length-2;
            if(marker==0xc0 || marker==0xc2)
            {
                if(frame || n<11 || bytes[i+2]!=8) return false;
                var height=BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i+3));
                var width=BinaryPrimitives.ReadUInt16BigEndian(bytes.AsSpan(i+5));
                if(height==0 || width==0 || height>dimension || width>dimension) return false;
                frame=true;
            }
            else if(marker is not (0xe0 or 0xe2 or 0xee or 0xdb or 0xc4 or 0xdd)) return false;
            i+=n;
        }
        return false;
    }
}
