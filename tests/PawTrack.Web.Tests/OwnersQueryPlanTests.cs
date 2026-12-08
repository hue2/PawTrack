using System.Data.Common;
using System.Diagnostics;
using System.Text.Json;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Npgsql;
using PawTrack.Web.Data;
using PawTrack.Web.Queries;
using Xunit.Abstractions;

namespace PawTrack.Web.Tests;

// Regression tests for the Owners directory's query (VetVisitQueries.GetOwnerSummariesAsync).
//
// Intent: "the Owners page is slow" is hard to test reliably by timing alone, because how long a query takes depends on
// the machine, what else is running, and whether the data is already in memory. So most of these tests check the cause
// instead of the symptom: they ask Postgres how much work it did to build one page, and whether it did that work in a
// way that gets worse as the data grows. One test times the page as well, with a limit far from both the slow and the
// fixed timings, so it shows the speed change without flaking.
//
// How: run the page through the app's own method, record the exact SQL EF Core sends (not a hand-written copy, so if
// someone later edits the LINQ and brings the problem back, the tests see the new SQL), then run each statement again
// under EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) and read the plan Postgres reports.
//
// Terms:
//   EXPLAIN (ANALYZE, BUFFERS)  EXPLAIN shows the steps Postgres chose; ANALYZE actually runs them and adds real row
//                               counts and times; BUFFERS adds how much data each step touched. FORMAT JSON makes the
//                               report readable from code.
//   Plan, node                  The plan is a tree of steps (scan a table, sort rows, join, keep the first N). Data
//                               flows from the bottom up. Each node's buffer counts include everything beneath it.
//   Buffer (block, page)        Postgres stores tables and indexes in 8 KB pages; a buffer is one page being read.
//                               "Shared hit" = already in Postgres's memory, "shared read" = fetched from the OS or disk.
//                               Hit + read is the total data touched, and it's the same whether the cache is warm or
//                               cold, which is why it's asserted instead of time.
//   Seq Scan                    Reads a whole table, start to finish. Expensive when you need a few rows out of millions.
//   Index Scan / Bitmap scan    Use an index to jump to matching rows. An index scan also returns them in index order,
//                               so no sort is needed; a bitmap scan finds them quickly but in no useful order.
//   Sort, top-N sort            Puts rows in order. To return the first 500 in name order, Postgres must look at every
//                               candidate first, unless an index already holds them in that order. A top-N sort only
//                               keeps the best N as it goes, but it still reads every candidate.
//   Nested Loop                 Joins two inputs by looking up the second once per row of the first. Cheap per lookup,
//                               expensive when the first input is large: the original query looks up visits once for
//                               each of 628,000 pets.
//   GroupAggregate              Turns many joined rows into one row per owner (counts, sums). Needs its input sorted.
//   Limit                       Keeps the first N rows. At the top of the tree, above grouping and sorting, it means all
//                               that work was done for every owner before 500 were kept.
public class OwnersQueryPlanTests(ITestOutputHelper output)
{
    // The slow query can take many seconds on a 2-CPU database; don't let Npgsql's default 30 s timeout cut it short.
    private const string ConnectionString =
        "Host=localhost;Port=5432;Database=pawtrack;Username=pawtrack;Password=pawtrack;Command Timeout=300";
    private const int PageSize = 500;
    // The most 8 KB pages one page load may touch. Measured on the 50x dataset: the original reads 3,686,453 (all cities)
    // and 392,651 (Austin); the fixed page reads about 9,000-10,000. 20,000 is about 2x the fixed figure and 20x below the
    // smallest original one, so ordinary variation between runs can't flip the result.
    private const long BufferBudget = 20_000;
    // The slowest the all-cities page may load, as the median of several warm runs. Measured: about 3,800 ms before the
    // fix, about 13 ms after. 500 ms sits far from both, so machine load can't flip it either way.
    private static readonly TimeSpan TimeBudget = TimeSpan.FromMilliseconds(500);

    // "How long does the page take?" The symptom staff notice, on the page they land on: the Owners directory with no
    // city filter. (A single city's page was already about 250 ms before the fix, so timing it wouldn't show the problem;
    // the plan checks below still cover it.) Runs the page once to warm caches and EF Core's query compilation, then
    // times five runs and takes the median, so one slow run doesn't decide the result.
    [Fact]
    public async Task Owners_page_loads_within_time_budget()
    {
        var factory = new Factory(new CommandRecorder());
        await RequireFullDatasetAsync(factory);
        var queries = new VetVisitQueries(factory);

        await queries.GetOwnerSummariesAsync(1, PageSize, null);
        var timings = new List<TimeSpan>();
        for (var i = 0; i < 5; i++)
        {
            var stopwatch = Stopwatch.StartNew();
            await queries.GetOwnerSummariesAsync(1, PageSize, null);
            timings.Add(stopwatch.Elapsed);
        }
        timings.Sort();
        var median = timings[timings.Count / 2];

        output.WriteLine($"median {median.TotalMilliseconds:N0} ms; runs " +
            string.Join(", ", timings.Select(t => $"{t.TotalMilliseconds:N0}")));
        Assert.True(median < TimeBudget, $"Median {median.TotalMilliseconds:N0} ms; the budget is {TimeBudget.TotalMilliseconds:N0} ms.");
    }

    // The plan checks below run for page 1 of all cities and of one city, because the two generate different SQL and
    // need different indexes.

    // "Does loading a page do a page's worth of work?" Catches a query that reads far more than the 500 rows it returns:
    // the original joins every owner to every pet and looks up visits for all 628,000 pets to build one page.
    [Theory]
    [InlineData(null)]
    [InlineData("Austin")]
    public async Task Owners_page_stays_under_buffer_budget(string? city)
    {
        var plans = await PagePlansAsync(city);
        // The top node's counts include every step beneath it, so this adds up each statement's whole data touched.
        var buffers = plans.Sum(p =>
            p.Plan.GetProperty("Shared Hit Blocks").GetInt64() + p.Plan.GetProperty("Shared Read Blocks").GetInt64());
        Assert.True(buffers < BufferBudget, $"Read {buffers:N0} buffers; the budget is {BufferBudget:N0}.");
    }

    // "Does the page's work grow with the number of owners, or stay the size of one page?" This isn't a speed check:
    // after the query rewrite, the sort it catches is fast (measured: 8 ms for Austin's 25,750 owners, 43 ms for all
    // 250,000). The sort is the sign of which kind of query this is:
    //   - With a sort, Postgres must read EVERY matching owner, put them all in name order, then keep 500. 25,750 owners
    //     means reading 25,750; 250,000 means reading 250,000. Same page, more work as the clinic grows.
    //   - With an index that already stores owners in name order, Postgres reads the first 500 and stops, however many
    //     owners there are.
    // Like finding the first 500 names in a city: with a phone book already sorted by name you read the first pages;
    // without one you have to collect every name in the city and alphabetize them first.
    // The budget test asks "is the page doing too much work right now?"; this one asks "will its work keep growing?",
    // so a page can pass the budget today and still fail here.
    [Theory]
    [InlineData(null)]
    [InlineData("Austin")]
    public async Task Owners_page_reads_owners_in_index_order(string? city)
    {
        foreach (var (command, plan) in await PagePlansAsync(city))
        {
            Assert.False(SortsUsers(plan), $"Sorts the Users table instead of reading it in order:\n{command.Sql}");
        }
    }

    // "Is the faster page still the same page?" A rewrite that's fast but returns different numbers is a new bug, so this
    // passes before the fix and must keep passing after it. The reference is plain SQL written to be obviously correct;
    // its speed doesn't matter.
    [Fact]
    public async Task Owners_page_matches_reference_query()
    {
        var factory = new Factory(new CommandRecorder());
        await RequireFullDatasetAsync(factory);

        var page = await new VetVisitQueries(factory).GetOwnerSummariesAsync(1, PageSize, "Austin");

        var expected = new List<(int, int, int, decimal, DateTime?)>();
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var reference = new NpgsqlCommand("""
            SELECT u."Id", count(DISTINCT p."Id")::int, count(v."Id")::int, coalesce(sum(v."Cost"), 0), max(v."VisitDate")
            FROM "Users" u
            LEFT JOIN "Pets" p ON p."UserId" = u."Id"
            LEFT JOIN "VetVisits" v ON v."PetId" = p."Id"
            WHERE u."City" = 'Austin'
            GROUP BY u."Id", u."LastName", u."FirstName"
            ORDER BY u."LastName", u."FirstName", u."Id"
            LIMIT 500
            """, conn);
        await using var reader = await reference.ExecuteReaderAsync();
        while (await reader.ReadAsync())
        {
            expected.Add((reader.GetInt32(0), reader.GetInt32(1), reader.GetInt32(2), reader.GetDecimal(3),
                reader.IsDBNull(4) ? null : reader.GetDateTime(4)));
        }

        Assert.Equal(expected, page.Items.Select(r => (r.UserId, r.PetCount, r.VisitCount, r.TotalSpend, r.LastVisit)));
    }

    // Loads page 1 through the app's own method, recording the SQL it sends, then replays each statement under EXPLAIN
    // and returns its plan. Each check calls this separately, so each runs on its own and reports its own failure.
    private async Task<List<(RecordedCommand Command, JsonElement Plan)>> PagePlansAsync(string? city)
    {
        var recorder = new CommandRecorder();
        var factory = new Factory(recorder);
        await RequireFullDatasetAsync(factory);
        recorder.Commands.Clear();

        await new VetVisitQueries(factory).GetOwnerSummariesAsync(1, PageSize, city);

        var plans = new List<(RecordedCommand Command, JsonElement Plan)>();
        foreach (var command in recorder.Commands)
        {
            var plan = await ExplainAsync(command);
            output.WriteLine($"{plan.GetProperty("Node Type").GetString()}: " +
                $"{plan.GetProperty("Shared Hit Blocks").GetInt64() + plan.GetProperty("Shared Read Blocks").GetInt64():N0} buffers, " +
                $"{plan.GetProperty("Temp Written Blocks").GetInt64():N0} temp written, " +
                $"{plan.GetProperty("Actual Total Time").GetDouble():N0} ms\n{command.Sql}\n");
            plans.Add((command, plan));
        }
        return plans;
    }

    // "Would a pass mean anything?" On a small database every query is fast and Postgres picks simple plans, so these
    // tests would pass even with the original slow code. Refuse to run below production-like volume.
    private static async Task RequireFullDatasetAsync(Factory factory)
    {
        await using var db = factory.CreateDbContext();
        Assert.True(await db.Users.CountAsync() >= 200_000, "Needs the 50x dataset (docker compose with PAWTRACK_SCALE=50).");
    }

    // Runs a recorded statement again, with the same parameter values, and returns the top node of Postgres's plan.
    // ANALYZE really executes it, which is fine here: the Owners query only reads.
    private static async Task<JsonElement> ExplainAsync(RecordedCommand command)
    {
        await using var conn = new NpgsqlConnection(ConnectionString);
        await conn.OpenAsync();
        await using var explain = new NpgsqlCommand("EXPLAIN (ANALYZE, BUFFERS, FORMAT JSON) " + command.Sql, conn);
        explain.Parameters.AddRange(command.Parameters.Select(p => p.Clone()).ToArray());
        var json = (await explain.ExecuteScalarAsync())!.ToString()!;
        return JsonDocument.Parse(json).RootElement[0].GetProperty("Plan");
    }

    // A Sort with a scan of Users beneath it means Postgres read every matching owner and ordered them itself, instead of
    // reading them already in order from an index. Sorts over other tables are allowed: totalling 500 owners' pets needs
    // a small sort over just those owners' rows, which doesn't grow with the number of owners.
    private static bool SortsUsers(JsonElement node) =>
        (node.GetProperty("Node Type").GetString() is "Sort" or "Incremental Sort" && ReadsUsers(node))
        || Children(node).Any(SortsUsers);

    private static bool ReadsUsers(JsonElement node) =>
        (node.TryGetProperty("Relation Name", out var relation) && relation.GetString() == "Users")
        || Children(node).Any(ReadsUsers);

    private static IEnumerable<JsonElement> Children(JsonElement node) =>
        node.TryGetProperty("Plans", out var plans) ? plans.EnumerateArray() : [];

    private sealed record RecordedCommand(string Sql, NpgsqlParameter[] Parameters);

    // An EF Core interceptor sees every SQL command just before it's sent. This one keeps a copy of each command's text
    // and parameters so the test can replay exactly what the app ran.
    private sealed class CommandRecorder : DbCommandInterceptor
    {
        public List<RecordedCommand> Commands { get; } = [];

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken cancellationToken = default)
        {
            Commands.Add(new RecordedCommand(command.CommandText,
                command.Parameters.Cast<NpgsqlParameter>().Select(p => p.Clone()).ToArray()));
            return base.ReaderExecutingAsync(command, eventData, result, cancellationToken);
        }
    }

    // Gives VetVisitQueries the same kind of factory the app uses, with the recorder attached.
    private sealed class Factory(CommandRecorder recorder) : IDbContextFactory<PawTrackDbContext>
    {
        public PawTrackDbContext CreateDbContext() => new(new DbContextOptionsBuilder<PawTrackDbContext>()
            .UseNpgsql(ConnectionString).AddInterceptors(recorder).Options);
    }
}
