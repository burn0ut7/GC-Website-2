using System.Diagnostics;
using Npgsql;
using NpgsqlTypes;

namespace GC.Worker;

// The dedicated process is sampled independently of A2S and frame logging.
internal sealed record ServerResources(DateTime Started,DateTime Measured,TimeSpan Cpu,long Bytes)
{
    // Percent of total logical CPU capacity during this interval. Discard
    // discontinuities instead of splicing two launches or a monitoring outage.
    internal double? CpuPercent(ServerResources? previous,int processors)
    {
        if(previous is null || previous.Started!=Started || Cpu<previous.Cpu || processors<1)return null;
        var seconds=(Measured-previous.Measured).TotalSeconds;
        if(seconds is <1 or >30)return null;
        return Math.Min(100,100*(Cpu-previous.Cpu).TotalSeconds/seconds/processors);
    }

    internal static (DateTime? Started,ServerResources? Resources) Read()
    {
        var servers=Process.GetProcessesByName("ArmaReforgerServer");
        try
        {
            // Do not attribute a second server's process to the delivery profile.
            if(servers.Length!=1)return (null,null);
            var process=servers[0];
            var start=process.StartTime.ToUniversalTime();
            try { return (start,new(start,DateTime.UtcNow,process.TotalProcessorTime,process.WorkingSet64)); }
            catch(Exception ex) when(ex is System.ComponentModel.Win32Exception or InvalidOperationException)
            {
                // A metrics permission failure must not interrupt presence or log collection.
                return (start,null);
            }
        }
        finally { foreach(var process in servers)process.Dispose(); }
    }

    internal async Task Write(NpgsqlDataSource db,Guid server,ServerResources? previous,int? players,CancellationToken ct)
    {
        if(server==Guid.Empty)return;
        await using var insert=db.CreateCommand("""
            INSERT INTO gc.server_resource_samples(server_id,process_started_at,measured_at,cpu_percent,working_set_bytes,players)
            VALUES ($1,$2,$3,$4,$5,$6) ON CONFLICT DO NOTHING
            """);
        insert.Parameters.AddWithValue(server);
        insert.Parameters.AddWithValue(Started);
        insert.Parameters.AddWithValue(Measured);
        insert.Parameters.AddWithValue(NpgsqlDbType.Double,(object?)CpuPercent(previous,Environment.ProcessorCount) ?? DBNull.Value);
        insert.Parameters.AddWithValue(Bytes);
        insert.Parameters.AddWithValue(NpgsqlDbType.Integer,(object?)players ?? DBNull.Value);
        insert.CommandTimeout=5;
        await insert.ExecuteNonQueryAsync(ct);
    }
}
