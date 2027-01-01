using System.Globalization;
using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using System.Text.Json;
using Npgsql;
using NpgsqlTypes;

namespace GC.Infrastructure;

// Runs only on the game host worker. A session ID or a web request never
// supplies a file name. Never modify the engine's own directories.
public static class ServerLogArchive
{
    private sealed record Source(string Relative,long Length,DateTime Written);
    private static string Archive(string root,Guid server,Guid log)
    {
        if(!Path.IsPathFullyQualified(root) || server==Guid.Empty || log==Guid.Empty)
            throw new InvalidDataException("Invalid private log location.");
        return Path.Combine(root,"server-logs",$"{server:N}-{log:N}.zip");
    }

    internal static FileStream Open(string root,Guid server,Guid log,long bytes)
    {
        var path=Archive(root,server,log);
        CaptureCleanup.RejectLinks(path);
        var stream=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous);
        if(stream.Length==bytes)return stream;
        stream.Dispose();
        throw new InvalidDataException("Incomplete log archive.");
    }

    private static List<Source> Snapshot(DirectoryInfo folder)
    {
        var files=new List<Source>();
        void Visit(DirectoryInfo directory)
        {
            CaptureCleanup.RejectLinks(directory.FullName);
            foreach(var item in directory.EnumerateFileSystemInfos())
            {
                if((item.Attributes&FileAttributes.ReparsePoint)!=0 || item.Name.IndexOfAny(['\\','/',':'])>=0)
                    throw new InvalidDataException("Unsafe engine log entry.");
                if(item is DirectoryInfo child)Visit(child);
                else if(item is FileInfo file)
                    files.Add(new(Path.GetRelativePath(folder.FullName,file.FullName).Replace('\\','/'),file.Length,file.LastWriteTimeUtc));
            }
        }
        Visit(folder);
        return files.OrderBy(f=>f.Relative,StringComparer.Ordinal).ToList();
    }

    // The client and Workbench can share a parent logs directory. A folder
    // name alone is not evidence that these are dedicated-server files.
    private static readonly Regex dedicated=new(
        @"^\d\d:\d\d:\d\d\.\d{3}\s+ENGINE\s*:\s*CLI Params:[^\n]*\s-(?:server|config)(?:\s|=)",
        RegexOptions.CultureInvariant|RegexOptions.IgnoreCase|RegexOptions.NonBacktracking|RegexOptions.Multiline);

    private static async Task<bool> Matches(NpgsqlDataSource db,Guid server,FileInfo console,DateTime opened,DateTime closed,CancellationToken ct)
    {
        await using var check=db.CreateCommand("""
            SELECT EXISTS(SELECT FROM gc.mission_batches b WHERE b.server_id=$1 AND b.started_at BETWEEN $2 AND $3)
            """);
        check.Parameters.AddWithValue(server);
        check.Parameters.AddWithValue(new DateTimeOffset(opened).ToUnixTimeSeconds()-1);
        check.Parameters.AddWithValue(new DateTimeOffset(closed).ToUnixTimeSeconds()+1);
        if(await check.ExecuteScalarAsync(ct) is not true)return false;
        var start=new byte[65536];
        await using var input=new FileStream(console.FullName,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous);
        var count=await input.ReadAtLeastAsync(start,start.Length,false,ct);
        return dedicated.IsMatch(Encoding.UTF8.GetString(start,0,count).TrimStart('\uFEFF'));
    }

    public static async Task<(int Added,int Deferred)> Collect(NpgsqlDataSource db,string archive,Guid server,
        IEnumerable<string> roots,DateTime? runningSince,CancellationToken ct)
    {
        CaptureCleanup.RejectLinks(archive);
        var now=DateTime.UtcNow;
        var known=new HashSet<DateTime>();
        await using(var command=db.CreateCommand("""
            SELECT opened_at FROM gc.server_log_sets WHERE server_id=$1 AND closed_at>now()-interval '61 days'
            """))
        {
            command.Parameters.AddWithValue(server);
            await using var r=await command.ExecuteReaderAsync(ct);
            while(await r.ReadAsync(ct))known.Add(r.GetDateTime(0));
        }
        int added=0,deferred=0;
        foreach(var root in roots.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if(!Directory.Exists(root))continue;
            CaptureCleanup.RejectLinks(root);
            var folders=new DirectoryInfo(root).EnumerateDirectories("logs_*").Where(d=>
                DateTime.TryParseExact(d.Name,"'logs_'yyyy-MM-dd_HH-mm-ss",CultureInfo.InvariantCulture,DateTimeStyles.None,out _));
            foreach(var folder in folders.OrderByDescending(d=>d.Name,StringComparer.Ordinal))
            {
                ct.ThrowIfCancellationRequested();
                if(added==2)return (added,deferred);
                try
                {
                    CaptureCleanup.RejectLinks(folder.FullName);
                    var console=new FileInfo(Path.Combine(folder.FullName,"console.log"));
                    if(!console.Exists)continue;
                    CaptureCleanup.RejectLinks(console.FullName);
                    // Match the same creation timestamp as ServerSample, at PostgreSQL precision.
                    var opened=new DateTime(console.CreationTimeUtc.Ticks/10*10,DateTimeKind.Utc);
                    if(known.Contains(opened) || console.LastWriteTimeUtc<=now.AddDays(-60) ||
                        opened>now.AddMinutes(-1) || (runningSince.HasValue && opened>=runningSince.Value.AddSeconds(-1)))continue;
                    var files=Snapshot(folder);
                    var closed=files.Max(x=>x.Written);
                    if(closed<opened || closed>now.AddMinutes(-1) || closed<=now.AddDays(-60))continue;
                    if(!await Matches(db,server,console,opened,closed,ct))continue;
                    if(await Save(db,archive,server,folder,files,opened,closed,ct))added++;
                    known.Add(opened);
                }
                catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException)
                { deferred++; }
            }
        }
        return (added,deferred);
    }

    private static async Task<bool> Save(NpgsqlDataSource db,string archive,Guid server,DirectoryInfo folder,
        List<Source> files,DateTime opened,DateTime closed,CancellationToken ct)
    {
        var log=Guid.NewGuid();
        var path=Archive(archive,server,log);
        var parent=Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        CaptureCleanup.RejectLinks(parent.FullName);
        var console=new ServerConsole(opened);
        var staged=path+".partial";
        try
        {
            byte[] digest;
            long size;
            await using(var output=new FileStream(staged,FileMode.CreateNew,FileAccess.ReadWrite,FileShare.None,65536,FileOptions.Asynchronous))
            {
                using(var zip=new ZipArchive(output,ZipArchiveMode.Create,true))
                foreach(var source in files)
                {
                    var file=Path.Combine(folder.FullName,source.Relative);
                    CaptureCleanup.RejectLinks(file);
                    await using var input=new FileStream(file,FileMode.Open,FileAccess.Read,FileShare.Read,65536,FileOptions.Asynchronous|FileOptions.SequentialScan);
                    if(input.Length!=source.Length)throw new IOException("Engine log changed.");
                    var entry=zip.CreateEntry(source.Relative,CompressionLevel.Fastest);
                    if(source.Written.Year is >=1980 and <=2107)entry.LastWriteTime=source.Written.ToLocalTime();
                    await using var dest=entry.Open();
                    if(source.Relative.Equals("console.log",StringComparison.OrdinalIgnoreCase))
                        await ServerConsole.Read(input,dest,console.Observe,ct);
                    else await input.CopyToAsync(dest,65536,ct);
                }
                output.Position=0;
                digest=await SHA256.HashDataAsync(output,ct);
                size=output.Length;
            }
            if(!files.SequenceEqual(Snapshot(folder)))throw new IOException("Engine log folder changed.");
            await using var connection=await db.OpenConnectionAsync(ct);
            await using var tx=await connection.BeginTransactionAsync(ct);
            await using var write=new NpgsqlCommand("""
                WITH saved AS (
                    INSERT INTO gc.server_log_sets(server_id,log_id,opened_at,closed_at,expires_at,file_count,source_bytes,
                        zip_bytes,console_lines,warnings,errors,crash_log,sha256,reasons_indexed)
                    VALUES($1,$2,$3,$4,$4+interval '1440 hours',$5,$6,$7,$8,$9,$10,$11,$12,true)
                    ON CONFLICT(server_id,opened_at) DO NOTHING RETURNING server_id,log_id
                ), departures AS (
                    INSERT INTO gc.server_disconnects(server_id,log_id,line_number,observed_at,player_name,reason_group,reason_code)
                    SELECT s.server_id,s.log_id,d.line,d.at,d.player,d."group",d.code
                    FROM saved s CROSS JOIN jsonb_to_recordset($13::jsonb)
                        AS d(line int,at timestamptz,player text,"group" int,code int)
                )
                SELECT count(*) FROM saved
                """,connection,tx);
            foreach(var value in new object[]{server,log,opened,closed,files.Count,files.Sum(x=>x.Length),size,
                console.Lines,console.Warnings,console.Errors,
                files.Any(f=>f.Length>0 && Path.GetFileName(f.Relative).Equals("crash.log",StringComparison.OrdinalIgnoreCase)),digest})
                write.Parameters.AddWithValue(value);
            write.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(console.Departures,JsonSerializerOptions.Web));
            if((long)(await write.ExecuteScalarAsync(ct))! !=1)return false;
            ct.ThrowIfCancellationRequested();
            File.Move(staged,path);
            await tx.CommitAsync(CancellationToken.None);
            return true;
        }
        finally { if(File.Exists(staged))File.Delete(staged); }
    }

    // Existing ZIPs are immutable. Fill missing causes by matching the exact
    // NETWORK line retained before the newer server event was recognized.
    // Keep captured times, names and all previously recorded reasons intact.
    public static async Task<int> RecoverReasons(NpgsqlDataSource db,string archive,Guid server,CancellationToken ct)
    {
        var pending=new List<(Guid Id,DateTime Opened,long Bytes,byte[] Hash)>();
        await using(var query=db.CreateCommand("""
            SELECT log_id,opened_at,zip_bytes,sha256 FROM gc.server_log_sets
            WHERE server_id=$1 AND NOT reasons_indexed AND removed_at IS NULL AND expires_at>now()
            ORDER BY expires_at LIMIT 2
            """))
        {
            query.Parameters.AddWithValue(server);
            await using var rows=await query.ExecuteReaderAsync(ct);
            while(await rows.ReadAsync(ct))pending.Add((rows.GetGuid(0),rows.GetDateTime(1),rows.GetInt64(2),rows.GetFieldValue<byte[]>(3)));
        }
        int deferred=0;
        foreach(var item in pending)
        {
            try
            {
                await using var file=Open(archive,server,item.Id,item.Bytes);
                if(!(await SHA256.HashDataAsync(file,ct)).SequenceEqual(item.Hash)){deferred++;continue;}
                file.Position=0;
                using var zip=new ZipArchive(file,ZipArchiveMode.Read,true);
                var entry=zip.Entries.FirstOrDefault(e=>e.FullName.Equals("console.log",StringComparison.OrdinalIgnoreCase));
                if(entry==null){deferred++;continue;}
                var console=new ServerConsole(item.Opened);
                await using(var input=entry.Open())await ServerConsole.Read(input,null,console.Observe,ct);
                await using var enrich=db.CreateCommand("""
                    WITH claimed AS (
                        UPDATE gc.server_log_sets SET reasons_indexed=true
                        WHERE server_id=$1 AND log_id=$2 AND NOT reasons_indexed AND removed_at IS NULL AND expires_at>now()
                        RETURNING server_id,log_id
                    )
                    INSERT INTO gc.server_disconnects AS stored
                        (server_id,log_id,line_number,observed_at,player_name,reason_group,reason_code)
                    SELECT s.server_id,s.log_id,coalesce(old.line_number,d.line),d.at,d.player,d."group",d.code
                    FROM claimed s CROSS JOIN jsonb_to_recordset($3) AS d(
                        line int,at timestamptz,player text,"group" int,code int,"networkLine" int)
                    LEFT JOIN gc.server_disconnects old ON old.server_id=s.server_id AND old.log_id=s.log_id
                        AND old.line_number=d."networkLine" AND old.reason_group IS NULL
                    WHERE d."group" IS NOT NULL
                    ON CONFLICT(server_id,log_id,line_number) DO UPDATE
                        SET reason_group=EXCLUDED.reason_group,reason_code=EXCLUDED.reason_code
                        WHERE stored.reason_group IS NULL
                    """);
                enrich.Parameters.AddWithValue(server);
                enrich.Parameters.AddWithValue(item.Id);
                enrich.Parameters.AddWithValue(NpgsqlDbType.Jsonb,JsonSerializer.Serialize(console.Departures,JsonSerializerOptions.Web));
                await enrich.ExecuteNonQueryAsync(ct);
            }
            catch(Exception e) when(e is IOException or UnauthorizedAccessException or InvalidDataException){deferred++;}
        }
        return deferred;
    }

    // Only generated archives named by an expired row and matching its digest
    // may be removed. Never cascade into game, replay, or incident data.
    public static async Task<(int Removed,int Deferred)> Expire(NpgsqlDataSource db,string archive,CancellationToken ct)
    {
        CaptureCleanup.RejectLinks(archive);
        var due=new List<(Guid Server,Guid Log,byte[] Hash)>();
        await using(var select=db.CreateCommand("""
            SELECT server_id,log_id,sha256 FROM gc.server_log_sets
            WHERE removed_at IS NULL AND expires_at<=now() ORDER BY expires_at LIMIT 64
            """))
        await using(var rows=await select.ExecuteReaderAsync(ct))
            while(await rows.ReadAsync(ct))due.Add((rows.GetGuid(0),rows.GetGuid(1),rows.GetFieldValue<byte[]>(2)));
        int removed=0;
        foreach(var item in due)
        {
            ct.ThrowIfCancellationRequested();
            var path=Archive(archive,item.Server,item.Log);
            try
            {
                CaptureCleanup.RejectLinks(path);
                await using var file=new FileStream(path,FileMode.Open,FileAccess.Read,FileShare.Delete,65536,FileOptions.Asynchronous);
                if(!(await SHA256.HashDataAsync(file,ct)).SequenceEqual(item.Hash))continue;
                File.Delete(path);
            }
            catch(FileNotFoundException) {}
            catch(Exception ex) when(ex is IOException or UnauthorizedAccessException or InvalidDataException){continue;}
            await using var mark=db.CreateCommand("""
                UPDATE gc.server_log_sets SET removed_at=now() WHERE server_id=$1 AND log_id=$2
                    AND removed_at IS NULL AND expires_at<=now()
                """);
            mark.Parameters.AddWithValue(item.Server);mark.Parameters.AddWithValue(item.Log);
            removed+=await mark.ExecuteNonQueryAsync(ct);
        }
        return (removed,due.Count-removed);
    }
}
