# QuestDB Persistence Tier (U3)

Optional tick persistence for the SignalConvergence pipeline: record the live
(or replayed) tick stream into QuestDB over InfluxDB line protocol (ILP) via
HTTP, and replay it back through the exact same aggregation pipeline later.
Implemented in `src/SignalConvergence/QuestDbPersistence.cs`; grounded in the
project's time-series database research notebook (QuestDB for market data at
research scale: single-node vertical scaling, native out-of-order handling in
the WAL, dictionary-encoded `SYMBOL` type instead of tag cardinality,
ILP-over-HTTP for error reporting and retry semantics).

The tier is an **observer, never a participant**: the recorder receives ticks
from `DataService.TickReceived` through its own bounded drop-oldest buffer, so
a slow or unreachable database sheds rows (counted, reported at exit) and can
never stall the engine loop — the same contract as the ingestion channel.

---

## Getting a QuestDB instance

```bash
# Docker (any platform)
docker run -p 9000:9000 -p 8812:8812 questdb/questdb

# or download the Windows binary from https://questdb.com/download/
```

Port 9000 serves the web console, the ILP `/write` endpoint, and the `/exp`
CSV export endpoint — the only port this tier needs. Port 8812 speaks the
PostgreSQL wire protocol if you want to query with psql/DBeaver/Grafana.

## Recording ticks

```bash
cd src/SignalConvergence

# Record real Binance ticks while running the live demo
dotnet run -- --live --record-questdb

# Offline: record the committed real-tick sample through the replay path
dotnet run -- --replay ../../data/sample_btcusdt_ticks.csv --pace fast --record-questdb

# Options (with defaults)
#   --questdb-url   http://localhost:9000
#   --questdb-table ticks
```

On first write, QuestDB auto-creates the table from the ILP schema
(`symbol` → SYMBOL, `price` → DOUBLE, designated timestamp, daily
partitions, WAL enabled). Rows arrive batched (1,000 rows or a 1 s linger,
whichever first); QuestDB's WAL buffers and sorts out-of-order arrivals
server-side, so the client never reorders. At exit the app prints
`rows written / shed / failed batches`.

To create the table explicitly instead (identical shape, plus retention —
run in the web console at http://localhost:9000):

```sql
CREATE TABLE IF NOT EXISTS ticks (
  timestamp TIMESTAMP,
  symbol    SYMBOL,
  price     DOUBLE
) TIMESTAMP(timestamp) PARTITION BY DAY WAL
  TTL 90 DAYS;
```

`TTL 90 DAYS` implements the retention policy: whole partitions of raw ticks
are dropped at the file-system level once they age out — no row-level
deletes. If the table already exists without a TTL:

```sql
ALTER TABLE ticks SET TTL 90 DAYS;
```

## Downsampling: long-term aggregates

Raw ticks are short-lived (TTL); derived 1-minute bars are kept long-term in
an incrementally-maintained materialized view — QuestDB updates it as rows
arrive, so dashboards and backtests never rescan raw ticks:

```sql
CREATE MATERIALIZED VIEW IF NOT EXISTS ticks_1m AS (
  SELECT
    timestamp,
    symbol,
    first(price) AS open,
    max(price)   AS high,
    min(price)   AS low,
    last(price)  AS close,
    count()      AS tick_count
  FROM ticks
  SAMPLE BY 1m
) PARTITION BY MONTH;
```

Ad-hoc downsampling works without the view via `SAMPLE BY`, and the most
recent tick per symbol via `LATEST ON timestamp PARTITION BY symbol`.

## Replaying from the database

```bash
# Replay everything recorded for BTCUSDT through the live pipeline
dotnet run -- --replay-questdb BTCUSDT --pace original

# Composable exactly like file replay
dotnet run -- --replay-questdb BTCUSDT --pace fast --speed 60 --web
```

The source exports the table once through `/exp` (CSV), then delegates
parsing, warmup-prefix consumption, and pacing to the existing
`FileReplayDataSource` — one replay implementation, two storage backends.
Avoid combining `--replay-questdb X --record-questdb` against the same table:
it re-inserts the rows it reads (duplicates, not corruption).

## Verification status

- The ILP format, batching, order preservation, failure counting,
  non-blocking shedding under backpressure, and the export→warmup→stream
  replay path are covered by `tests/SignalConvergence.Tests/QuestDbTests.cs`
  against a real in-process HTTP server standing in for QuestDB.
- End-to-end against a live QuestDB instance requires Docker or the Windows
  binary (not present on the development machine at the time of writing):
  run the two commands under *Recording* and *Replaying* above and check
  `select count() from ticks` in the web console between them.

## If this becomes an evaluation appendix

Benchmark with the Time Series Benchmark Suite (TSBS) methodology: ingestion
throughput (rows/s) while scaling symbol cardinality, `lastpoint` and
group-by query latencies (P99), hot vs cold runs documented separately, plus
storage footprint per million ticks.
