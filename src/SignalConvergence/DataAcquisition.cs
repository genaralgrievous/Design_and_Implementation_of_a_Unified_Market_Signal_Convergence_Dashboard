using System;
using System.Collections.Generic;
using System.Globalization;
using System.Net.Http;
using System.Net.WebSockets;
using System.Text;
using System.Text.Json;
using System.Threading;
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

    /// <summary>
    /// Bridges a live data source to the SignalAggregator. Holds the rolling
    /// price buffer, fires consensus recomputation on a throttled timer rather
    /// than every tick (backpressure handling), and exposes events for the UI.
    /// </summary>
    public class DataService
    {
        private readonly IDataSource _source;
        private readonly SignalAggregator _aggregator;
        private readonly List<double> _prices = new();
        private readonly object _lock = new();
        private readonly Timer _aggregationTimer;
        private const int MaxBuffer = 500;

        public event Action<double>? ConsensusUpdated;
        public event Action<Tick>? TickReceived;

        /// <summary>Full per-indicator decomposition of each aggregation
        /// cycle — consumed by the web dashboard. Fired alongside
        /// ConsensusUpdated from the same pass, so both always agree.</summary>
        public event Action<ConsensusBreakdown>? BreakdownUpdated;

        public DataService(IDataSource source, SignalAggregator aggregator,
                           TimeSpan aggregationInterval)
        {
            _source = source;
            _aggregator = aggregator;
            _aggregationTimer = new Timer(_ => RecomputeConsensus(),
                null, aggregationInterval, aggregationInterval);
        }

        public async Task StartAsync(string symbol, TimeSpan warmupLookback, CancellationToken ct)
        {
            var history = await _source.GetHistoricalAsync(symbol, warmupLookback, ct);
            lock (_lock)
            {
                foreach (var bar in history) _prices.Add(bar.Close);
            }

            await _source.SubscribeAsync(symbol, OnTick, ct);
        }

        private void OnTick(Tick tick)
        {
            lock (_lock)
            {
                _prices.Add(tick.Price);
                if (_prices.Count > MaxBuffer) _prices.RemoveAt(0);
            }
            TickReceived?.Invoke(tick);
        }

        private void RecomputeConsensus()
        {
            double[] snapshot;
            lock (_lock)
            {
                if (_prices.Count < 30) return;
                snapshot = _prices.ToArray();
            }
            var breakdown = _aggregator.ConsensusDetailed(snapshot);
            ConsensusUpdated?.Invoke(breakdown.FreshnessWeighted);
            BreakdownUpdated?.Invoke(breakdown);
        }
    }
}
