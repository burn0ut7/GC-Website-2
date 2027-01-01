using System.Diagnostics;
using System.Net.NetworkInformation;
using Npgsql;
using NpgsqlTypes;

namespace GC.Worker;

// The dedicated process is sampled independently of A2S and frame logging.
internal sealed record ServerResources(DateTime Started,DateTime Measured,TimeSpan Cpu,long Bytes)
{
    internal sealed record Traffic(string Adapter,long Received,long Sent);
    internal Traffic[]? Network {get;init;}

    // Host traffic includes services such as Workshop and the website. Read OS
    // counters at the existing cadence. Discard resets and adapter changes.
    internal static Traffic[]? ReadNetwork()
    {
        try
        {
            var rows=new List<Traffic>();
            foreach(var nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if(nic.OperationalStatus!=OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel ||
                    nic.GetIPProperties().GatewayAddresses.Count==0)continue;
                var counters=nic.GetIPStatistics();
                rows.Add(new(nic.Id,counters.BytesReceived,counters.BytesSent));
            }
            return rows.OrderBy(r=>r.Adapter,StringComparer.Ordinal).ToArray();
        }
        catch(Exception e) when(e is NetworkInformationException or NotSupportedException or UnauthorizedAccessException
            or InvalidOperationException or System.ComponentModel.Win32Exception){return null;}
    }

    internal (double? Receive,double? Send) Rates(ServerResources? previous)
    {
        if(previous?.Started!=Started || previous.Network is not {Length:>0} prior ||
            Network==null || prior.Length!=Network.Length)return default;
        var seconds=(Measured-previous.Measured).TotalSeconds;
        if(seconds is <1 or >30)return default;
        double down=0,up=0;
        for(int i=0;i<Network.Length;i++)
        {
            var a=prior[i];var b=Network[i];
            if(a.Adapter!=b.Adapter || b.Received<a.Received || b.Sent<a.Sent || a.Received<0 || a.Sent<0)return default;
            down+=b.Received-a.Received;
            up+=b.Sent-a.Sent;
        }
        return (down*8/seconds/1e6,up*8/seconds/1e6);
    }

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
            try { return (start,new(start,DateTime.UtcNow,process.TotalProcessorTime,process.WorkingSet64){Network=ReadNetwork()}); }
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
            INSERT INTO gc.server_resource_samples(server_id,process_started_at,measured_at,cpu_percent,working_set_bytes,players,receive_mbps,send_mbps)
            VALUES ($1,$2,$3,$4,$5,$6,$7,$8) ON CONFLICT DO NOTHING
            """);
        insert.Parameters.AddWithValue(server);
        insert.Parameters.AddWithValue(Started);
        insert.Parameters.AddWithValue(Measured);
        insert.Parameters.AddWithValue(NpgsqlDbType.Double,(object?)CpuPercent(previous,Environment.ProcessorCount) ?? DBNull.Value);
        insert.Parameters.AddWithValue(Bytes);
        insert.Parameters.AddWithValue(NpgsqlDbType.Integer,(object?)players ?? DBNull.Value);
        var rates=Rates(previous);
        insert.Parameters.AddWithValue(NpgsqlDbType.Double,(object?)rates.Receive ?? DBNull.Value);
        insert.Parameters.AddWithValue(NpgsqlDbType.Double,(object?)rates.Send ?? DBNull.Value);
        insert.CommandTimeout=5;
        await insert.ExecuteNonQueryAsync(ct);
    }
}
