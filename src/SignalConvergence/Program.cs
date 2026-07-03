using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SignalConvergence.Data;
using SignalConvergence.Evaluation;

namespace SignalConvergence
{
    /// <summary>
    /// Runnable console demo that wires the full signal convergence pipeline:
    ///   data source → data service → aggregator → seven indicators → console UI.
    ///
    /// Three run modes:
    ///   --live          connects to Binance WebSocket for real BTC/USDT ticks
    ///   --simulated     generates synthetic ticks locally (no network needed)
    ///   --evaluate      runs the thesis evaluation harness and writes a CSV
    ///                   (--ticks N --seed S --output path)
    ///
    /// Defaults to simulated so this runs on any machine without internet access
    /// and never hits an external rate limit during a thesis demo.
    /// </summary>
    public class Program
    {
        public static async Task Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--evaluate")
            {
                RunEvaluateMode(args);
                return;
            }

            var mode = args.Length > 0 && args[0] == "--live" ? "live" : "simulated";
            var symbol = mode == "live" ? "BTCUSDT" : "DEMO";

            Console.WriteLine("=================================================");
            Console.WriteLine("  Unified Signal Convergence Dashboard");
            Console.WriteLine($"  Mode: {mode}    Symbol: {symbol}");
            Console.WriteLine("=================================================");
            Console.WriteLine();

            var aggregator = BuildAggregator();
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            if (mode == "live")
                await RunLiveMode(aggregator, symbol, cts.Token);
            else
                await RunSimulatedMode(aggregator, cts.Token);

            Console.WriteLine();
            Console.WriteLine("Shutdown complete.");
        }

        private static SignalAggregator BuildAggregator()
        {
            var aggregator = new SignalAggregator();

            // Price-derived indicators — refresh on every tick
            aggregator.Register(new RsiIndicator(period: 14), weight: 15);
            aggregator.Register(new MacdIndicator(12, 26), weight: 20);
            aggregator.Register(new BollingerIndicator(20), weight: 15);
            aggregator.Register(new MomentumIndicator(10), weight: 10);

            // External-feed indicators — slower cadences, inverse semantics
            // for VIX and P/E, direct semantics for market breadth
            aggregator.Register(new VixIndicator(MockVixFeed()), weight: 15);
            aggregator.Register(new PriceEarningsIndicator(MockPeFeed()), weight: 10);
            aggregator.Register(new CadencedFeedIndicator(
                "Breadth (adv/dec)", isInverse: false, TimeSpan.FromSeconds(5),
                MockBreadthFeed(), initialValue: 50.0), weight: 15);

            Console.WriteLine("Registered indicators:");
            foreach (var (name, isStale, freshness) in aggregator.StalenessReport())
                Console.WriteLine($"  - {name,-20} fresh: {freshness:P0}");
            Console.WriteLine();

            return aggregator;
        }

        private static Func<double> MockVixFeed()
        {
            // Simulates a VIX feed that drifts within a realistic range.
            // Replace with a real CBOE data adapter in production.
            var rng = new Random();
            var current = 18.0;
            return () =>
            {
                current += (rng.NextDouble() - 0.5) * 0.8;
                current = Math.Max(9, Math.Min(70, current));
                return current;
            };
        }

        private static Func<double> MockPeFeed()
        {
            var rng = new Random();
            var current = 22.0;
            return () =>
            {
                current += (rng.NextDouble() - 0.5) * 0.2;
                current = Math.Max(8, Math.Min(45, current));
                return current;
            };
        }

        private static Func<(double, bool)> MockBreadthFeed()
        {
            var rng = new Random();
            var current = 50.0;
            return () =>
            {
                current += (rng.NextDouble() - 0.5) * 4;
                current = Math.Max(5, Math.Min(95, current));
                return (current, true);
            };
        }

        private static void RunEvaluateMode(string[] args)
        {
            var ticks = IntArg(args, "--ticks", 3000);
            var seed = IntArg(args, "--seed", 42);
            var output = StringArg(args, "--output", $"runs/run_seed{seed}.csv");

            var fullPath = Path.GetFullPath(output);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            Console.WriteLine("=================================================");
            Console.WriteLine("  Evaluation harness (thesis H1/H3 apparatus)");
            Console.WriteLine($"  ticks: {ticks}    seed: {seed}");
            Console.WriteLine("=================================================");
            Console.WriteLine();

            var summary = EvaluationRunner.Run(ticks, seed, fullPath);

            // Invariant culture so quoted numbers match the CSV regardless
            // of the OS locale (e.g. decimal commas on tr-TR).
            var inv = FormattableString.Invariant;
            Console.WriteLine(inv($"Recorded ticks:          {summary.TickCount}"));
            Console.WriteLine();
            Console.WriteLine("Per-indicator normalized stddev (H1):");
            foreach (var (name, std) in summary.PerIndicatorContributionStdDev.OrderBy(kv => kv.Key))
                Console.WriteLine(inv($"  {name,-6} {std,8:F3}"));
            Console.WriteLine(inv($"H1 max/min stddev ratio: {summary.H1MaxToMinStdDevRatio:F3}"));
            Console.WriteLine();
            Console.WriteLine(inv($"Consensus stddev, freshness-weighted: {summary.ConsensusFreshnessWeightedStdDev:F3}"));
            Console.WriteLine(inv($"Consensus stddev, equal-weighted:     {summary.ConsensusEqualWeightedStdDev:F3}"));
            Console.WriteLine(inv($"H3 stddev ratio (EW/FW):              {summary.H3StdDevRatio:F3}"));
            Console.WriteLine();
            Console.WriteLine($"CSV written: {fullPath}");
        }

        private static int IntArg(string[] args, string name, int fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length && int.TryParse(args[i + 1], out var v)
                ? v : fallback;
        }

        private static string StringArg(string[] args, string name, string fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length ? args[i + 1] : fallback;
        }

        private static async Task RunLiveMode(
            SignalAggregator aggregator, string symbol, CancellationToken ct)
        {
            using var http = new HttpClient();
            var source = new BinanceDataSource(http);
            var service = new DataService(source, aggregator,
                aggregationInterval: TimeSpan.FromMilliseconds(250));

            service.TickReceived += tick =>
                Console.Write(FormattableString.Invariant($"\r[tick] {tick.Symbol} {tick.Price,12:F2}  "));

            service.ConsensusUpdated += score =>
                Console.WriteLine($"  → consensus: {FormatScore(score)}");

            Console.WriteLine($"Connecting to {source.ProviderName} for {symbol}...");
            Console.WriteLine("Press Ctrl+C to stop.");
            Console.WriteLine();

            try
            {
                await service.StartAsync(symbol,
                    warmupLookback: TimeSpan.FromHours(2), ct);
            }
            catch (OperationCanceledException) { }
        }

        private static async Task RunSimulatedMode(
            SignalAggregator aggregator, CancellationToken ct)
        {
            Console.WriteLine("Generating synthetic ticks (250ms cadence).");
            Console.WriteLine("Press Ctrl+C to stop.");
            Console.WriteLine();

            var rng = new Random();
            var prices = new List<double> { 100 };
            var trend = 0.0008;
            var vol = 0.004;
            var tickCount = 0;
            var lastConsensusTime = DateTime.UtcNow;

            while (!ct.IsCancellationRequested)
            {
                var last = prices[^1];
                var noise = (rng.NextDouble() - 0.5) * 2 * vol;
                var next = last * (1 + trend + noise);
                prices.Add(next);
                if (prices.Count > 500) prices.RemoveAt(0);
                tickCount++;

                Console.Write(FormattableString.Invariant($"\r[tick {tickCount,4}] price: {next,8:F2}  "));

                if ((DateTime.UtcNow - lastConsensusTime).TotalMilliseconds >= 250
                    && prices.Count >= 30)
                {
                    var score = aggregator.Consensus(prices);
                    Console.WriteLine($"  → consensus: {FormatScore(score)}");
                    lastConsensusTime = DateTime.UtcNow;
                }

                // Regime shifts every ~120 ticks for visual variety in the demo
                if (tickCount % 120 == 0)
                {
                    trend = (rng.NextDouble() - 0.5) * 0.002;
                    vol = 0.003 + rng.NextDouble() * 0.01;
                    Console.WriteLine();
                    Console.WriteLine($"--- regime shift: trend={trend:F4} vol={vol:F4} ---");
                }

                try { await Task.Delay(250, ct); }
                catch (OperationCanceledException) { break; }
            }
        }

        private static string FormatScore(double score)
        {
            var rounded = (int)Math.Round(score);
            var label = score switch
            {
                >= 70 => "Bullish",
                >= 55 => "Lean bull",
                >= 45 => "Neutral",
                >= 30 => "Lean bear",
                _ => "Bearish"
            };
            var bar = new string('█', rounded / 5) + new string('░', 20 - rounded / 5);
            return $"{rounded,3} [{bar}] {label}";
        }
    }
}
