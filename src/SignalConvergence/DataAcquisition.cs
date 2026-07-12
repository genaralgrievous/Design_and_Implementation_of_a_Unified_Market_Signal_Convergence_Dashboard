using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Channels;
using System.Threading.Tasks;

namespace SignalConvergence.Data
{
    /// <summary>
    /// Represents a single market data tick.
    /// </summary>
    public record Tick(string Symbol, double Price, DateTime Timestamp);

    /// <summary>
    /// Represents a historical OHLC bar for indicator warmup.
    /// </summary>
    public record HistoricalBar(
        DateTime Timestamp, double Open, double High, double Low, double Close, double Volume);

    /// <summary>
    /// Contract for any market data provider. Splits into two responsibilities:
    /// pulling historical bars to warm up indicators, and subscribing to a live
    /// tick stream for real-time updates. Implementations decide REST vs WebSocket
    /// per their own provider's API.
    /// </summary>
    public interface IDataSource
    {
        /// <summary>Provider name shown in diagnostics.</summary>
        string ProviderName { get; }

        /// <summary>
        /// Fetch historical OHLC bars to warm up indicators before going live.
        /// Returns oldest-first.
        /// </summary>
        Task<IReadOnlyList<HistoricalBar>> GetHistoricalAsync(
            string symbol, TimeSpan lookback, CancellationToken ct = default);

        /// <summary>
        /// Subscribe to live ticks. The callback fires once per received tick
        /// and must be non-blocking. The returned task completes when the
        /// cancellation token is signaled or the connection closes.
        /// </summary>
        Task SubscribeAsync(string symbol, Action<Tick> onTick, CancellationToken ct);
    }

    /// <summary>
    /// Binance crypto market data — free, no API key required for public endpoints.
    /// REST for historical bars, WebSocket for live trade ticks.
    /// </summary>
    public class BinanceDataSource : IDataSource
    {
        private readonly HttpClient _http;
        private const string RestBase = "https://api.binance.com";
        private const string WsBase = "wss://stream.binance.com:9443/ws";

        public string ProviderName => "Binance";

        public BinanceDataSource(HttpClient http) => _http = http;

        public async Task<IReadOnlyList<HistoricalBar>> GetHistoricalAsync(
            string symbol, TimeSpan lookback, CancellationToken ct = default)
        {
            var interval = ChooseInterval(lookback);
            var limit = Math.Min(1000, (int)(lookback.TotalMinutes / IntervalMinutes(interval)));
            var url = $"{RestBase}/api/v3/klines?symbol={symbol.ToUpper()}&interval={interval}&limit={limit}";

            var response = await _http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(response);

            var bars = new List<HistoricalBar>();
            foreach (var k in doc.RootElement.EnumerateArray())
            {
                var ts = DateTimeOffset.FromUnixTimeMilliseconds(k[0].GetInt64()).UtcDateTime;
                bars.Add(new HistoricalBar(
                    ts,
                    double.Parse(k[1].GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(k[2].GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(k[3].GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(k[4].GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(k[5].GetString()!, CultureInfo.InvariantCulture)));
            }
            return bars;
        }

        public async Task SubscribeAsync(string symbol, Action<Tick> onTick, CancellationToken ct)
        {
            using var ws = new ClientWebSocket();
            var stream = $"{symbol.ToLower()}@trade";
            await ws.ConnectAsync(new Uri($"{WsBase}/{stream}"), ct);

            var buffer = new byte[8192];
            while (!ct.IsCancellationRequested && ws.State == WebSocketState.Open)
            {
                var result = await ws.ReceiveAsync(buffer, ct);
                if (result.MessageType == WebSocketMessageType.Close) break;

                var json = Encoding.UTF8.GetString(buffer, 0, result.Count);
                using var doc = JsonDocument.Parse(json);
                var root = doc.RootElement;
                if (!root.TryGetProperty("p", out var priceEl)) continue;

                var price = double.Parse(priceEl.GetString()!, CultureInfo.InvariantCulture);
                var tsMs = root.GetProperty("T").GetInt64();
                var ts = DateTimeOffset.FromUnixTimeMilliseconds(tsMs).UtcDateTime;
                onTick(new Tick(symbol, price, ts));
            }
        }

        private static string ChooseInterval(TimeSpan lookback) => lookback switch
        {
            { TotalHours: <= 4 } => "1m",
            { TotalDays: <= 1 } => "5m",
            { TotalDays: <= 7 } => "15m",
            _ => "1h"
        };

        private static int IntervalMinutes(string interval) => interval switch
        {
            "1m" => 1, "5m" => 5, "15m" => 15, "1h" => 60, _ => 1
        };
    }

    /// <summary>
    /// Alpha Vantage equities data — free tier, 25 calls per day on the free plan.
    /// REST-only; no native WebSocket, so live mode polls the latest quote.
    /// </summary>
    public class AlphaVantageDataSource : IDataSource
    {
        private readonly HttpClient _http;
        private readonly string _apiKey;
        private const string RestBase = "https://www.alphavantage.co/query";

        public string ProviderName => "Alpha Vantage";

        public AlphaVantageDataSource(HttpClient http, string apiKey)
        {
            _http = http;
            _apiKey = apiKey;
        }

        public async Task<IReadOnlyList<HistoricalBar>> GetHistoricalAsync(
            string symbol, TimeSpan lookback, CancellationToken ct = default)
        {
            var function = lookback.TotalDays > 30 ? "TIME_SERIES_DAILY" : "TIME_SERIES_INTRADAY";
            var interval = function == "TIME_SERIES_INTRADAY" ? "&interval=5min" : "";
            var url = $"{RestBase}?function={function}&symbol={symbol}{interval}&apikey={_apiKey}";

            var response = await _http.GetStringAsync(url, ct);
            using var doc = JsonDocument.Parse(response);
            var seriesProp = function == "TIME_SERIES_INTRADAY"
                ? "Time Series (5min)" : "Time Series (Daily)";

            if (!doc.RootElement.TryGetProperty(seriesProp, out var series))
                return Array.Empty<HistoricalBar>();

            var bars = new List<HistoricalBar>();
            foreach (var entry in series.EnumerateObject())
            {
                var ts = DateTime.Parse(entry.Name, CultureInfo.InvariantCulture);
                var b = entry.Value;
                bars.Add(new HistoricalBar(
                    ts,
                    double.Parse(b.GetProperty("1. open").GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(b.GetProperty("2. high").GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(b.GetProperty("3. low").GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(b.GetProperty("4. close").GetString()!, CultureInfo.InvariantCulture),
                    double.Parse(b.GetProperty("5. volume").GetString()!, CultureInfo.InvariantCulture)));
            }
            bars.Sort((a, b) => a.Timestamp.CompareTo(b.Timestamp));
            return bars;
        }

        public async Task SubscribeAsync(string symbol, Action<Tick> onTick, CancellationToken ct)
        {
            var url = $"{RestBase}?function=GLOBAL_QUOTE&symbol={symbol}&apikey={_apiKey}";
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    var response = await _http.GetStringAsync(url, ct);
                    using var doc = JsonDocument.Parse(response);
                    if (doc.RootElement.TryGetProperty("Global Quote", out var quote)
                        && quote.TryGetProperty("05. price", out var priceEl))
                    {
                        var price = double.Parse(priceEl.GetString()!, CultureInfo.InvariantCulture);
                        onTick(new Tick(symbol, price, DateTime.UtcNow));
                    }
                }
                catch (HttpRequestException) { }

                await Task.Delay(TimeSpan.FromSeconds(15), ct);
            }
        }
    }

    /// <summary>How a FileReplayDataSource paces emitted ticks.</summary>
    public enum ReplayPacing
    {
        /// <summary>Preserve the recorded inter-arrival timing (÷ speed),
        /// anchored to the wall clock so pacing error does not accumulate.
        /// Recording gaps are clamped so a demo never hangs.</summary>
        Original,
        /// <summary>Emit one tick per fixed interval (÷ speed).</summary>
        Fixed,
        /// <summary>Emit as fast as the file parses — the stress-test mode;
        /// under a large file the bounded ingestion buffer will shed.</summary>
        Fast,
    }

    /// <summary>
    /// Replays recorded tick data from a file — the third acquisition strategy
    /// beside the live WebSocket and REST adapters. Two line formats are
    /// auto-detected from the first data line: CSV
    /// (<c>timestamp,symbol,price[,volume]</c>; timestamps ISO-8601 UTC or
    /// unix epoch in s/ms/µs/ns by magnitude) and InfluxDB line protocol
    /// (<c>measurement,symbol=X price=Y[,qty=Z] timestamp</c>; escaped spaces
    /// and commas are not supported — deliberately a thesis-scope parser).
    /// Blank lines, <c>#</c> comments, and one header line are skipped
    /// silently; other unparseable lines are counted in MalformedLineCount
    /// instead of aborting the replay.
    ///
    /// GetHistoricalAsync consumes the warmup prefix of the file (ticks within
    /// [firstTs, firstTs + lookback)) as degenerate O=H=L=C bars, and
    /// SubscribeAsync then streams the remainder — no observation is delivered
    /// twice. The file is read line-by-line and never loaded into memory.
    /// </summary>
    public class FileReplayDataSource : IDataSource
    {
        // Longest wall-clock pause Original pacing will honor; a bigger gap in
        // the recording re-anchors instead, so replay never appears hung.
        private static readonly TimeSpan MaxReplayGap = TimeSpan.FromSeconds(5);

        private readonly string _path;
        private readonly ReplayPacing _pacing;
        private readonly double _speed;
        private readonly TimeSpan _fixedInterval;
        private long _resumeAtLine;     // physical lines consumed by warmup
        private bool _headerSkipped;
        private bool? _isLineProtocol;  // detected once from the first data line

        public string ProviderName => "FileReplay";

        /// <summary>Data lines that parsed with the detected format but were
        /// not usable (beyond the one tolerated header line).</summary>
        public long MalformedLineCount { get; private set; }

        /// <summary>Ticks delivered to the subscriber so far.</summary>
        public long EmittedTickCount { get; private set; }

        public FileReplayDataSource(string path,
            ReplayPacing pacing = ReplayPacing.Original,
            double speedMultiplier = 1.0,
            TimeSpan? fixedInterval = null)
        {
            _path = path;
            _pacing = pacing;
            _speed = speedMultiplier > 0 ? speedMultiplier : 1.0;
            _fixedInterval = fixedInterval ?? TimeSpan.FromMilliseconds(250);
        }

        public Task<IReadOnlyList<HistoricalBar>> GetHistoricalAsync(
            string symbol, TimeSpan lookback, CancellationToken ct = default)
        {
            var bars = new List<HistoricalBar>();
            if (lookback <= TimeSpan.Zero)
                return Task.FromResult<IReadOnlyList<HistoricalBar>>(bars);

            using var reader = new StreamReader(_path);
            long line = 0;
            DateTime? firstTs = null;
            string? raw;
            while ((raw = reader.ReadLine()) is not null)
            {
                ct.ThrowIfCancellationRequested();
                line++;
                if (!TryParseLine(raw, symbol, out var tick, out var volume)) continue;
                firstTs ??= tick.Timestamp;
                if (tick.Timestamp - firstTs.Value >= lookback) break;
                bars.Add(new HistoricalBar(tick.Timestamp,
                    tick.Price, tick.Price, tick.Price, tick.Price, volume));
                _resumeAtLine = line;   // replay resumes after the last consumed tick
            }
            return Task.FromResult<IReadOnlyList<HistoricalBar>>(bars);
        }

        public async Task SubscribeAsync(string symbol, Action<Tick> onTick, CancellationToken ct)
        {
            using var reader = new StreamReader(_path);
            for (long i = 0; i < _resumeAtLine; i++)
                if (reader.ReadLine() is null) return;

            DateTime? anchorData = null;
            var anchorWall = DateTime.UtcNow;
            string? raw;
            while (!ct.IsCancellationRequested && (raw = reader.ReadLine()) is not null)
            {
                if (!TryParseLine(raw, symbol, out var tick, out _)) continue;

                var delay = TimeSpan.Zero;
                if (_pacing == ReplayPacing.Fixed)
                {
                    delay = TimeSpan.FromMilliseconds(
                        _fixedInterval.TotalMilliseconds / _speed);
                }
                else if (_pacing == ReplayPacing.Original)
                {
                    if (anchorData is null)
                    {
                        anchorData = tick.Timestamp;
                        anchorWall = DateTime.UtcNow;
                    }
                    else
                    {
                        var target = anchorWall + TimeSpan.FromMilliseconds(
                            (tick.Timestamp - anchorData.Value).TotalMilliseconds / _speed);
                        delay = target - DateTime.UtcNow;
                        if (delay > MaxReplayGap)
                        {
                            delay = MaxReplayGap;
                            anchorData = tick.Timestamp;
                            anchorWall = DateTime.UtcNow + delay;
                        }
                    }
                }

                if (delay > TimeSpan.Zero)
                {
                    try { await Task.Delay(delay, ct); }
                    catch (OperationCanceledException) { break; }
                }
                if (ct.IsCancellationRequested) break;

                onTick(tick);
                EmittedTickCount++;
            }
        }

        private bool TryParseLine(
            string raw, string fallbackSymbol, out Tick tick, out double volume)
        {
            tick = null!;
            volume = 0;
            var line = raw.Trim();
            if (line.Length == 0 || line[0] == '#') return false;  // silent skip

            _isLineProtocol ??= line.Contains('=');

            var ok = _isLineProtocol.Value
                ? TryParseLineProtocol(line, fallbackSymbol, out tick, out volume)
                : TryParseCsv(line, fallbackSymbol, out tick, out volume);

            if (!ok)
            {
                // One unparseable line before any data is a column header;
                // everything after real data has been seen counts as malformed.
                if (_headerSkipped) MalformedLineCount++;
                else _headerSkipped = true;
                return false;
            }
            _headerSkipped = true;
            return true;
        }

        private static bool TryParseCsv(
            string line, string fallbackSymbol, out Tick tick, out double volume)
        {
            tick = null!;
            volume = 0;
            var parts = line.Split(',');
            string tsField, symbolField, priceField, volumeField;
            if (parts.Length >= 4)
                (tsField, symbolField, priceField, volumeField) = (parts[0], parts[1], parts[2], parts[3]);
            else if (parts.Length == 3)
                (tsField, symbolField, priceField, volumeField) = (parts[0], parts[1], parts[2], "");
            else if (parts.Length == 2)
                (tsField, symbolField, priceField, volumeField) = (parts[0], "", parts[1], "");
            else
                return false;

            if (!TryParseTimestamp(tsField.Trim(), out var ts)) return false;
            if (!double.TryParse(priceField.Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var price)) return false;
            if (volumeField.Length > 0)
                double.TryParse(volumeField.Trim(), NumberStyles.Float,
                    CultureInfo.InvariantCulture, out volume);

            var symbol = symbolField.Trim();
            tick = new Tick(symbol.Length > 0 ? symbol : fallbackSymbol, price, ts);
            return true;
        }

        private static bool TryParseLineProtocol(
            string line, string fallbackSymbol, out Tick tick, out double volume)
        {
            tick = null!;
            volume = 0;
            // measurement[,tag=v...] field=v[,field=v...] timestamp
            var tokens = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (tokens.Length < 3) return false;  // replay requires a timestamp

            var symbol = fallbackSymbol;
            var tagParts = tokens[0].Split(',');
            for (int i = 1; i < tagParts.Length; i++)
            {
                var kv = tagParts[i].Split('=', 2);
                if (kv.Length == 2 && kv[0] == "symbol" && kv[1].Length > 0)
                    symbol = kv[1];
            }

            double? price = null, firstNumeric = null;
            foreach (var field in tokens[1].Split(','))
            {
                var kv = field.Split('=', 2);
                if (kv.Length != 2) continue;
                var v = kv[1].TrimEnd('i');   // ILP integer suffix
                if (!double.TryParse(v, NumberStyles.Float,
                        CultureInfo.InvariantCulture, out var num)) continue;
                firstNumeric ??= num;
                if (kv[0] == "price") price = num;
                else if (kv[0] is "qty" or "volume") volume = num;
            }
            price ??= firstNumeric;
            if (price is null) return false;

            if (!TryParseTimestamp(tokens[^1], out var ts)) return false;
            tick = new Tick(symbol, price.Value, ts);
            return true;
        }

        private static bool TryParseTimestamp(string s, out DateTime ts)
        {
            ts = default;
            if (long.TryParse(s, NumberStyles.None, CultureInfo.InvariantCulture, out var epoch))
            {
                // Unit by magnitude: ns ≥ 1e17, µs ≥ 1e14, ms ≥ 1e11, else s.
                var ms = epoch >= 100_000_000_000_000_000L ? epoch / 1_000_000
                       : epoch >= 100_000_000_000_000L ? epoch / 1_000
                       : epoch >= 100_000_000_000L ? epoch
                       : epoch * 1_000;
                ts = DateTimeOffset.FromUnixTimeMilliseconds(ms).UtcDateTime;
                return true;
            }
            return DateTime.TryParse(s, CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeUniversal | DateTimeStyles.AdjustToUniversal, out ts);
        }
    }

    /// <summary>
    /// Bridges a data source to the SignalAggregator across a lock-free
    /// asynchronous boundary. The source thread's only obligation is a
    /// non-blocking TryWrite into a bounded channel; a single processing loop
    /// owns every piece of mutable state (price window, aggregator, normalizer
    /// windows) and recomputes consensus on the aggregation cadence — so no
    /// aggregation pass, console write, or dashboard broadcast can ever stall
    /// the network/replay thread, and no two aggregation passes can overlap.
    /// </summary>
    public class DataService
    {
        private const int MaxBuffer = 500;             // rolling price window
        private const int MinPricesForConsensus = 30;
        // ~10–40x headroom over observed Binance burst rates at a 250 ms
        // drain cadence; bounded so a burst costs memory, never stability.
        private const int TickBufferCapacity = 4096;

        private readonly IDataSource _source;
        private readonly SignalAggregator _aggregator;
        private readonly TimeSpan _aggregationInterval;
        private readonly Channel<Tick> _ticks;
        private long _droppedTicks;

        // Owned exclusively by ProcessLoopAsync (warmup fills them before the
        // loop starts). Circular buffer + reused snapshot: O(1) eviction and
        // no per-cycle allocation.
        private readonly double[] _window = new double[MaxBuffer];
        private readonly double[] _snapshot = new double[MaxBuffer];
        private int _head;
        private int _count;

        public event Action<double>? ConsensusUpdated;
        public event Action<Tick>? TickReceived;

        /// <summary>Full per-indicator decomposition of each aggregation
        /// cycle — consumed by the web dashboard. Fired alongside
        /// ConsensusUpdated from the same pass, so both always agree.</summary>
        public event Action<ConsensusBreakdown>? BreakdownUpdated;

        /// <summary>Ticks shed (oldest-first) by the bounded ingestion buffer
        /// because the processing loop fell behind. Zero in normal operation;
        /// nonzero shedding is observable here rather than silent.</summary>
        public long DroppedTickCount => Interlocked.Read(ref _droppedTicks);

        public DataService(IDataSource source, SignalAggregator aggregator,
                           TimeSpan aggregationInterval)
        {
            _source = source;
            _aggregator = aggregator;
            _aggregationInterval = aggregationInterval;
            // DropOldest: under a burst the stalest queued tick is shed first —
            // the newest price is the one that matters, and the oldest would be
            // first out of the rolling window anyway (load shedding).
            _ticks = Channel.CreateBounded<Tick>(
                new BoundedChannelOptions(TickBufferCapacity)
                {
                    SingleReader = true,
                    FullMode = BoundedChannelFullMode.DropOldest,
                },
                _ => Interlocked.Increment(ref _droppedTicks));
        }

        public async Task StartAsync(string symbol, TimeSpan warmupLookback, CancellationToken ct)
        {
            var history = await _source.GetHistoricalAsync(symbol, warmupLookback, ct);
            foreach (var bar in history) Append(bar.Close);

            var processing = Task.Run(() => ProcessLoopAsync(ct), CancellationToken.None);
            try
            {
                await _source.SubscribeAsync(symbol, OnTick, ct);
            }
            finally
            {
                // Source finished (file exhausted / connection closed / Ctrl+C):
                // let the loop drain what's queued, then stop.
                _ticks.Writer.TryComplete();
                await processing;
            }
        }

        // Runs on the source's thread: hand off and return, nothing else.
        private void OnTick(Tick tick) => _ticks.Writer.TryWrite(tick);

        private async Task ProcessLoopAsync(CancellationToken ct)
        {
            using var timer = new PeriodicTimer(_aggregationInterval);
            try
            {
                while (await timer.WaitForNextTickAsync(ct))
                {
                    // Drain the burst, capped per cycle so a producer that
                    // outruns the console can't starve the consensus cadence.
                    var drained = 0;
                    while (drained++ < TickBufferCapacity
                           && _ticks.Reader.TryRead(out var tick))
                    {
                        Append(tick.Price);
                        TickReceived?.Invoke(tick);
                    }
                    RecomputeConsensus();
                    // Completion only transitions once the writer completed
                    // AND the channel is empty — i.e. a finished replay is
                    // fully drained before the loop exits.
                    if (_ticks.Reader.Completion.IsCompleted) break;
                }
            }
            catch (OperationCanceledException) { }
        }

        private void Append(double price)
        {
            _window[_head] = price;
            _head = (_head + 1) % MaxBuffer;
            if (_count < MaxBuffer) _count++;
        }

        private void RecomputeConsensus()
        {
            if (_count < MinPricesForConsensus) return;

            var start = (_head - _count + MaxBuffer) % MaxBuffer;
            var firstLen = Math.Min(_count, MaxBuffer - start);
            Array.Copy(_window, start, _snapshot, 0, firstLen);
            if (firstLen < _count)
                Array.Copy(_window, 0, _snapshot, firstLen, _count - firstLen);

            var breakdown = _aggregator.ConsensusDetailed(
                new ArraySegment<double>(_snapshot, 0, _count));
            ConsensusUpdated?.Invoke(breakdown.FreshnessWeighted);
            BreakdownUpdated?.Invoke(breakdown);
        }
    }
}
