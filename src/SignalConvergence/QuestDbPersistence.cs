using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Text;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SignalConvergence.Data
{
    /// <summary>
    /// Persists the live tick stream to QuestDB over InfluxDB line protocol
    /// (ILP) via HTTP — the ingestion path and transport the time-series
    /// database literature recommends for market data (ILP for throughput;
    /// HTTP over TCP for error reporting and transaction control). See
    /// docs/QuestDB_Persistence.md for the schema, retention (TTL), and
    /// downsampling (materialized view) that complete the tier.
    ///
    /// Concurrency contract mirrors the ingestion boundary in DataService:
    /// Record() only ever hands the tick to a bounded channel and returns —
    /// a slow or unreachable database sheds ticks (oldest first, counted)
    /// instead of ever stalling the engine loop. A background loop batches
    /// rows (size- or interval-triggered) and POSTs them; QuestDB's WAL
    /// sorts out-of-order arrivals server-side, so no client-side ordering
    /// is attempted. Flush failures are counted and reported, never thrown:
    /// persistence is an observer of the pipeline, not a participant.
    /// </summary>
    public sealed class QuestDbTickRecorder : IAsyncDisposable
    {
        private readonly string _table;
        private readonly int _batchSize;
        private readonly TimeSpan _linger;
        private readonly HttpClient _http;
        private readonly bool _ownsHttp;
        private readonly Uri _writeUri;
        private readonly Channel<Tick> _pending;
        private readonly Task _flushLoop;

        private long _shed;
        private long _written;
        private long _failedBatches;
        private bool _lastFlushFailed;

        /// <summary>Ticks dropped because the buffer was full (database slow
        /// or unreachable). Zero in normal operation.</summary>
        public long ShedTickCount => Interlocked.Read(ref _shed);

        /// <summary>Rows acknowledged by the database.</summary>
        public long WrittenTickCount => Interlocked.Read(ref _written);

        /// <summary>Batches that failed to POST after the request completed
        /// or faulted; their rows are dropped, not retried.</summary>
        public long FailedBatchCount => Interlocked.Read(ref _failedBatches);

        public QuestDbTickRecorder(
            string baseUrl,
            string table = "ticks",
            int batchSize = 1000,
            TimeSpan? linger = null,
            int capacity = 65536,
            HttpClient? http = null)
        {
            _table = table;
            _batchSize = Math.Max(1, batchSize);
            _linger = linger ?? TimeSpan.FromSeconds(1);
            _ownsHttp = http is null;
            _http = http ?? new HttpClient { Timeout = TimeSpan.FromSeconds(10) };
            _writeUri = new Uri(new Uri(baseUrl), "/write?precision=n");
            _pending = Channel.CreateBounded<Tick>(
                new BoundedChannelOptions(capacity)
                {
                    SingleReader = true,
                    FullMode = BoundedChannelFullMode.DropOldest,
                },
                _ => Interlocked.Increment(ref _shed));
            _flushLoop = Task.Run(FlushLoopAsync);
        }

        /// <summary>Non-blocking handoff; safe to call from the engine loop.</summary>
        public void Record(Tick tick) => _pending.Writer.TryWrite(tick);

        private async Task FlushLoopAsync()
        {
            var batch = new List<Tick>(_batchSize);
            while (await _pending.Reader.WaitToReadAsync())
            {
                while (_pending.Reader.TryRead(out var tick))
                {
                    batch.Add(tick);
                    if (batch.Count >= _batchSize) await FlushAsync(batch);
                }
                if (batch.Count > 0)
                {
                    // Linger briefly so a trickle fills a fuller batch, then
                    // flush whatever accumulated.
                    await Task.Delay(_linger);
                    while (_pending.Reader.TryRead(out var tick))
                    {
                        batch.Add(tick);
                        if (batch.Count >= _batchSize) await FlushAsync(batch);
                    }
                    await FlushAsync(batch);
                }
            }
            await FlushAsync(batch);   // writer completed: final drain flush
        }

        private async Task FlushAsync(List<Tick> batch)
        {
            if (batch.Count == 0) return;

            var body = new StringBuilder(batch.Count * 64);
            foreach (var tick in batch)
            {
                // ILP tag values take no spaces/commas; symbols are exchange
                // codes or file names, so a defensive replace suffices.
                var symbol = tick.Symbol.Replace(' ', '_').Replace(',', '_');
                var ns = (tick.Timestamp - DateTime.UnixEpoch).Ticks * 100;
                body.Append(_table).Append(",symbol=").Append(symbol)
                    .Append(" price=")
                    .Append(tick.Price.ToString("R", CultureInfo.InvariantCulture))
                    .Append(' ').Append(ns).Append('\n');
            }

            var count = batch.Count;
            batch.Clear();
            try
            {
                using var response = await _http.PostAsync(_writeUri,
                    new StringContent(body.ToString(), Encoding.UTF8, "text/plain"));
                if (response.IsSuccessStatusCode)
                {
                    Interlocked.Add(ref _written, count);
                    _lastFlushFailed = false;
                    return;
                }
                RecordFailure(count, $"HTTP {(int)response.StatusCode}");
            }
            catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException)
            {
                RecordFailure(count, ex.Message);
            }
        }

        private void RecordFailure(int rows, string reason)
        {
            Interlocked.Increment(ref _failedBatches);
            if (!_lastFlushFailed)   // report once per failure streak, not per batch
                Console.Error.WriteLine(
                    $"[questdb] flush of {rows} rows failed ({reason}); "
                    + "dropping batch, further failures muted until recovery");
            _lastFlushFailed = true;
        }

        public async ValueTask DisposeAsync()
        {
            _pending.Writer.TryComplete();
            await _flushLoop;
            if (_ownsHttp) _http.Dispose();
        }
    }

    /// <summary>
    /// Replays previously recorded ticks straight out of QuestDB — the fourth
    /// acquisition strategy beside the live WebSocket, REST polling, and file
    /// replay. The table is exported once through QuestDB's /exp CSV endpoint
    /// into a temp file, and parsing, warmup-prefix consumption, and pacing
    /// are then delegated verbatim to FileReplayDataSource — one replay
    /// implementation, two storage backends.
    /// </summary>
    public sealed class QuestDbReplayDataSource : IDataSource, IDisposable
    {
        private readonly string _baseUrl;
        private readonly string _table;
        private readonly string _symbol;
        private readonly ReplayPacing _pacing;
        private readonly double _speed;
        private readonly HttpClient _http;
        private readonly bool _ownsHttp;

        private FileReplayDataSource? _inner;
        private string? _tempFile;

        public string ProviderName => "QuestDB";

        public long EmittedTickCount => _inner?.EmittedTickCount ?? 0;
        public long MalformedLineCount => _inner?.MalformedLineCount ?? 0;

        public QuestDbReplayDataSource(
            string baseUrl,
            string table,
            string symbol,
            ReplayPacing pacing = ReplayPacing.Original,
            double speedMultiplier = 1.0,
            HttpClient? http = null)
        {
            _baseUrl = baseUrl;
            _table = table;
            _symbol = symbol;
            _pacing = pacing;
            _speed = speedMultiplier;
            _ownsHttp = http is null;
            _http = http ?? new HttpClient { Timeout = TimeSpan.FromMinutes(2) };
        }

        public async Task<IReadOnlyList<HistoricalBar>> GetHistoricalAsync(
            string symbol, TimeSpan lookback, CancellationToken ct = default)
            => await (await EnsureExportedAsync(ct)).GetHistoricalAsync(symbol, lookback, ct);

        public async Task SubscribeAsync(string symbol, Action<Tick> onTick, CancellationToken ct)
            => await (await EnsureExportedAsync(ct)).SubscribeAsync(symbol, onTick, ct);

        private async Task<FileReplayDataSource> EnsureExportedAsync(CancellationToken ct)
        {
            if (_inner is not null) return _inner;

            var query = "SELECT timestamp, symbol, price FROM " + _table
                        + " WHERE symbol = '" + _symbol.Replace("'", "''") + "'"
                        + " ORDER BY timestamp";
            var uri = new Uri(new Uri(_baseUrl),
                "/exp?query=" + Uri.EscapeDataString(query));

            _tempFile = Path.Combine(Path.GetTempPath(),
                $"questdb_replay_{Guid.NewGuid():N}.csv");

            using var response = await _http.GetAsync(uri,
                HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using (var reader = new StreamReader(await response.Content.ReadAsStreamAsync(ct)))
            using (var writer = new StreamWriter(_tempFile))
            {
                // /exp quotes string columns; this schema contains no embedded
                // quotes or commas, so stripping quotes yields plain CSV that
                // FileReplayDataSource's parser accepts. The header line is
                // tolerated by the parser as the one allowed unparseable line.
                string? line;
                while ((line = await reader.ReadLineAsync(ct)) is not null)
                    await writer.WriteLineAsync(line.Replace("\"", ""));
            }

            _inner = new FileReplayDataSource(_tempFile, _pacing, _speed);
            return _inner;
        }

        public void Dispose()
        {
            if (_ownsHttp) _http.Dispose();
            if (_tempFile is not null && File.Exists(_tempFile))
            {
                try { File.Delete(_tempFile); }
                catch (IOException) { }   // temp cleanup is best-effort
            }
        }
    }
}
