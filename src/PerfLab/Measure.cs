using Microsoft.Data.SqlClient;

namespace PerfLab;

/// <param name="Milliseconds">Wall-clock time: what the user waits.</param>
/// <param name="CpuMilliseconds">
/// Total CPU across all workers. When it exceeds elapsed time the plan ran in parallel,
/// which is the only way to tell a parallel plan from a serial one by timing alone.
/// </param>
public record Reading(double Milliseconds, double CpuMilliseconds, long LogicalReads, string Operator)
{
    /// <summary>
    /// The server clock resolves to about a millisecond, so anything under that is reported
    /// as "&lt;1 ms" rather than a number the measurement cannot actually support.
    /// </summary>
    public bool BelowClockResolution => Milliseconds < 1;

    public string Elapsed => BelowClockResolution ? "<1 ms" : $"{Milliseconds:N0} ms";

    /// <summary>
    /// CPU above elapsed means the work was spread across cores. The floor matters: on a
    /// sub-millisecond query, 1 ms of CPU against 0.0 ms elapsed satisfies any ratio and
    /// would report parallelism that is not there.
    /// </summary>
    public bool RanInParallel => Milliseconds >= 5 && CpuMilliseconds > Milliseconds * 1.3;
}

public static class Measure
{
    /// <summary>
    /// Runs a query several times and keeps the median. A single run measures whatever
    /// else the machine was doing at that moment; the median of five is stable enough
    /// to compare against.
    /// </summary>
    private const int Runs = 5;

    public static async Task<Reading> RunAsync(string connectionString, string sql)
    {
        var times = new List<double>(Runs);
        var cpus = new List<double>(Runs);
        long reads = 0;

        for (var run = 0; run < Runs; run++)
        {
            await using var connection = new SqlConnection(connectionString);
            await connection.OpenAsync();

            // Both caches are cleared before every run. Leaving the data cache warm would
            // measure memory speed; leaving the plan cache warm would hide the compile
            // cost of a plan the optimiser only produces because of the pattern under test.
            await ExecuteAsync(connection, "CHECKPOINT; DBCC DROPCLEANBUFFERS WITH NO_INFOMSGS; DBCC FREEPROCCACHE WITH NO_INFOMSGS;");

            long runReads = 0;
            connection.InfoMessage += (_, e) => runReads += ParseLogicalReads(e.Message);

            await ExecuteAsync(connection, "SET STATISTICS IO ON;");

            var (elapsed, cpu) = await TimedAsync(connection, sql);

            times.Add(elapsed);
            cpus.Add(cpu);
            reads = runReads;
        }

        times.Sort();
        cpus.Sort();

        return new Reading(
            times[times.Count / 2],
            cpus[cpus.Count / 2],
            reads,
            await PlanOperatorAsync(connectionString, sql));
    }

    /// <summary>
    /// Pulls the access method out of the estimated plan — "Index Seek", "Table Scan" and
    /// so on. It is the part of the plan that explains the number next to it.
    /// </summary>
    private static async Task<string> PlanOperatorAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();

        await ExecuteAsync(connection, "SET SHOWPLAN_XML ON;");

        await using var command = new SqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync();

        var plan = "";
        while (await reader.ReadAsync()) plan += reader.GetString(0);

        foreach (var physical in new[]
        {
            "Clustered Index Scan", "Clustered Index Seek", "Index Seek",
            "Index Scan", "Table Scan"
        })
        {
            if (plan.Contains($"PhysicalOp=\"{physical}\"", StringComparison.Ordinal))
            {
                return plan.Contains("PhysicalOp=\"Sort\"", StringComparison.Ordinal)
                    ? $"{physical} + Sort"
                    : physical;
            }
        }

        return "—";
    }

    /// <summary>
    /// STATISTICS IO reports per table as text. Logical reads are the honest unit here:
    /// unlike elapsed time they do not move with what else the machine is doing.
    /// </summary>
    private static long ParseLogicalReads(string message)
    {
        const string marker = "logical reads ";
        var at = message.IndexOf(marker, StringComparison.Ordinal);
        if (at < 0) return 0;

        var digits = message[(at + marker.Length)..].TakeWhile(char.IsDigit).ToArray();
        return digits.Length > 0 ? long.Parse(new string(digits)) : 0;
    }

    /// <summary>
    /// Runs the query and returns the CPU milliseconds it consumed, measured on the server.
    ///
    /// SET STATISTICS TIME was tried first and rejected: its figures arrive as info messages
    /// that are not reliably delivered before ExecuteNonQuery returns, which produced
    /// timings of zero against queries that were plainly doing work. Reading cpu_time from
    /// sys.dm_exec_requests for this session, before and after, is authoritative instead.
    /// </summary>
    private static async Task<(double Elapsed, double Cpu)> TimedAsync(SqlConnection connection, string sql)
    {
        const string cpuNow = "(SELECT cpu_time FROM sys.dm_exec_requests WHERE session_id = @@SPID)";

        // Both clocks start and stop inside the batch, so neither the round trip nor the
        // cache-clearing DBCC before it lands on the query's number. On the small cases
        // that overhead is larger than the query, and measuring it client-side made a
        // four-logical-read query look like 78 ms.
        var batch = $"""
            DECLARE @cpu0 bigint = {cpuNow};
            DECLARE @t0 datetime2(7) = SYSUTCDATETIME();

            {sql}

            SELECT
                CAST(DATEDIFF(microsecond, @t0, SYSUTCDATETIME()) / 1000.0 AS float) AS ElapsedMs,
                CAST({cpuNow} - @cpu0 AS float) AS CpuMs;
            """;

        await using var command = new SqlCommand(batch, connection) { CommandTimeout = 300 };
        await using var reader = await command.ExecuteReaderAsync();

        // Step past whatever the query itself returned; the timings are the last result set.
        do
        {
            while (await reader.ReadAsync())
            {
                if (reader.FieldCount == 2 && reader.GetName(0) == "ElapsedMs")
                {
                    return (reader.GetDouble(0), reader.GetDouble(1));
                }
            }
        }
        while (await reader.NextResultAsync());

        return (0, 0);
    }

    public static async Task ExecuteAsync(SqlConnection connection, string sql)
    {
        await using var command = new SqlCommand(sql, connection) { CommandTimeout = 300 };
        await command.ExecuteNonQueryAsync();
    }

    public static async Task ExecuteAsync(string connectionString, string sql)
    {
        await using var connection = new SqlConnection(connectionString);
        await connection.OpenAsync();
        await ExecuteAsync(connection, sql);
    }
}
