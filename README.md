# SQL Server performance lab

Five query patterns that show up in real ASP.NET applications, each one measured on a
seeded database rather than described. The harness builds the data, runs the slow
version, applies the fix, runs it again, and prints the difference.

The last case is in here because the fix makes the query **slower**. That one is the
point of the repo.

```bash
dotnet run --project src/PerfLab
```

Needs a reachable SQL Server. Set `PERFLAB_SERVER` to point somewhere other than
`localhost`. It creates a `PerfLab` database and drops and rebuilds its tables on every
run, so give it a development instance.

## Results

Measured on SQL Server 2025 against 40,000 customers, 400,000 orders and 1,600,000 order
lines. Every figure below is produced by the run, not typed in.

| Case | Before | After | Change | Logical reads | CPU | Plan |
| --- | ---: | ---: | ---: | --- | --- | --- |
| Missing index | 16 ms | <1 ms | **>16x faster** | 336 → 2 | 9 ms · → 1 ms · | Clustered Index Scan → Index Seek |
| Non-SARGable predicate | 254 ms | 16 ms | **16x faster** | 1,740 → 105 | 254 ms · → 18 ms · | Clustered Index Scan → Index Seek |
| Implicit conversion | 16 ms | <1 ms | **>16x faster** | 278 → 2 | 18 ms · → 1 ms · | Index Scan → Index Seek |
| Sort without a supporting index | 64 ms | 10 ms | **7x faster** | 1,828 → 4 | 174 ms ∥ → 1 ms · | Clustered Index Scan + Sort → Index Seek |
| Aggregate — where the fix backfires | 84 ms | 579 ms | **6.9x slower** | 8,666 → 1,834 | 455 ms ∥ → 573 ms · | Clustered Index Scan → Index Seek |

`∥` parallel plan · `·` serial plan. CPU above elapsed time means the work was spread
across cores, which is the only way to tell the two apart from timings alone.

## The cases

**Missing index.** Filtering on a column with no index reads all 40,000 rows to return
one. A covering index takes it to two logical reads.

**Non-SARGable predicate.** `WHERE YEAR(PlacedOn) = 2026 AND MONTH(PlacedOn) = 8` cannot
use an index on `PlacedOn`, because the column is wrapped in a function before the
comparison. Rewritten as a half-open range, `>= '2026-08-01' AND < '2026-09-01'`, the same
index becomes a seek. Nothing about the schema changed.

**Implicit conversion.** An `nvarchar` parameter compared against a `varchar` column. SQL
Server resolves the type mismatch by converting the *column*, once per row, which makes
the index on it unusable. The fix is to declare the parameter as `varchar` — no schema
change, no new index, one word in the application code. This is the one that hides best:
the index exists, the plan looks reasonable at a glance, and the query is still scanning.

**Sort without a supporting index.** Twenty-five newest rows inside a status filter, with
nothing to read the order from, so the server sorts the whole matching set to return 25
rows. A composite index in the query's own order — equality column first, then the sort
column descending — removes the sort operator entirely.

## The case that backfires

The obvious fix for summing over a wide table is a narrow covering index, so the scan
reads a fraction of the pages. It works: logical reads fall from 8,666 to 1,834.

The query still gets about seven times slower.

The reason is in the CPU column. The clustered index scan ran **in parallel** — 455 ms of
CPU inside 84 ms of elapsed time means the work was spread across cores. Adding the index
gave the optimiser a cheaper-looking option, it costed the seek below the threshold where
parallelism is considered, and the new plan ran on a single core. Less work, done serially,
took longer than more work done four ways at once.

At 40% selectivity a seek is the wrong shape anyway: it is a range covering 640,000 rows,
which is a scan wearing a seek's name.

The general point is the one worth taking away: **fewer logical reads is not the same as
faster.** Reads are a good proxy most of the time, which is exactly why this case is worth
keeping — it is the situation where following the proxy produces a regression, and it will
not show up unless the change is measured rather than reasoned about.

## How it is measured

- **Median of five runs.** A single run measures whatever else the machine was doing.
- **Cold caches.** `DROPCLEANBUFFERS` and `FREEPROCCACHE` before each run. A warm data
  cache measures memory speed; a warm plan cache hides the compile cost of the plan the
  pattern actually produces.
- **Timed on the server.** Both clocks start and stop inside the batch, so neither the
  round trip nor the cache-clearing DBCC lands on the query's number. Measured from the
  client, a four-logical-read query reported 78 ms.
- **CPU from `sys.dm_exec_requests`.** `SET STATISTICS TIME` was tried first and dropped:
  its figures arrive as info messages that are not reliably delivered before the command
  returns, and it reported zero against queries that were plainly working.
- **One case at a time.** Every non-clustered index is dropped between cases. Without
  that, the sort case looked instant because the non-SARGable case had already built an
  index on `PlacedOn` that the optimiser could walk backwards — a case measuring another
  case's leftovers.
- **Sub-millisecond results are reported as `<1 ms`**, not as a number the server clock
  cannot support.

## Layout

```
src/PerfLab/
  Schema.cs    table definitions, set-based seeding, index reset
  Case.cs      the five cases: problem, fix, slow query, DDL, fast query
  Measure.cs   timing, logical reads, plan operator, parallelism detection
  Program.cs   runs them and writes results.md
```
