using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using SignalConvergence.Data;
using SignalConvergence.Evaluation;
using SignalConvergence.Web;

namespace SignalConvergence
{
    /// <summary>
    /// Runnable console demo that wires the full signal convergence pipeline:
    ///   data source → data service → aggregator → seven indicators → console UI.
    ///
    /// Four run modes:
    ///   --live          connects to Binance WebSocket for real BTC/USDT ticks
    ///   --simulated     generates synthetic ticks locally (no network needed)
    ///   --replay F      replays recorded ticks from a CSV or InfluxDB
    ///                   line-protocol file through the same live pipeline
    ///                   (--pace original|fixed|fast, --speed N; a real
    ///                   recorded sample ships in data/)
    ///   --replay-questdb SYM  replays ticks previously recorded in QuestDB
    ///                   for symbol SYM through the same pipeline
    ///                   (--questdb-url, --questdb-table, --pace, --speed)
    ///   --evaluate      runs the thesis evaluation harness and writes a CSV
    ///                   (--ticks N --seed S --output path; add --regime for
    ///                   the exploratory regime-weighting experiment, U1)
    ///
    /// Add --record-questdb to --live or --replay modes to persist the tick
    /// stream to QuestDB over ILP/HTTP (--questdb-url, default
    /// http://localhost:9000; --questdb-table, default "ticks"). Schema,
    /// retention, and downsampling: docs/QuestDB_Persistence.md.
    ///
    /// Add --web [--port N] to --live or --simulated to serve the browser
    /// dashboard (default http://localhost:5088). The page renders the real
    /// aggregator output pushed over a WebSocket — no math in the browser.
    ///
    /// Defaults to simulated so this runs on any machine without internet access
    /// and never hits an external rate limit during a thesis demo.
    /// </summary>
    public class Program
    {
        // Display metadata per registered indicator, captured at registration
        // for the dashboard payload. Holding the IIndicator reference lets
        // BuildFrame read LastUpdate for the freshness-clock display without
        // touching the engine.
        private sealed record IndicatorRegistration(
            IIndicator Indicator, string Unit, bool IsExtension);

        private static readonly Dictionary<string, IndicatorRegistration>
            IndicatorMeta = new();

        // Defense-demo fault injection: feeds listed here can be stalled from
        // the dashboard; a stalled feed simply produces no new observations
        // until the deadline, which is indistinguishable (to the engine) from
        // its normal between-arrival silence.
        private static readonly System.Collections.Concurrent
            .ConcurrentDictionary<string, DateTime> StallUntil = new();
        // Concurrent because it is written at registration and read from
        // WebSocket handler threads (stall commands).
        private static readonly System.Collections.Concurrent
            .ConcurrentDictionary<string, byte> StallableFeeds = new();

        public static async Task Main(string[] args)
        {
            if (args.Length > 0 && args[0] == "--evaluate")
            {
                RunEvaluateMode(args);
                return;
            }

            var replayPath = StringArg(args, "--replay", "");
            var replayDbSymbol = StringArg(args, "--replay-questdb", "");
            var mode = replayPath.Length > 0 ? "replay"
                : replayDbSymbol.Length > 0 ? "replay-questdb"
                : args.Contains("--live") ? "live" : "simulated";
            var symbol = mode switch
            {
                "live" => "BTCUSDT",
                "replay" => Path.GetFileName(replayPath),
                "replay-questdb" => replayDbSymbol,
                _ => "DEMO",
            };

            // U3: persistence is an optional observer on the real acquisition
            // modes — it subscribes to the tick stream and can never stall it.
            QuestDbTickRecorder? recorder = null;
            if (args.Contains("--record-questdb"))
            {
                if (mode == "simulated")
                {
                    Console.WriteLine(
                        "--record-questdb needs --live, --replay, or --replay-questdb; ignoring.");
                }
                else
                {
                    var url = StringArg(args, "--questdb-url", "http://localhost:9000");
                    var table = StringArg(args, "--questdb-table", "ticks");
                    recorder = new QuestDbTickRecorder(url, table);
                    Console.WriteLine($"Recording ticks to QuestDB at {url} (table: {table})");
                }
            }

            DashboardServer? server = null;
            if (args.Contains("--web"))
            {
                server = new DashboardServer(IntArg(args, "--port", 5088));
                // Fault injection from the dashboard: only feeds registered as
                // stallable (the cadenced mock feeds) are honored, so the
                // command channel cannot touch price-derived indicators.
                server.StallRequested += (name, seconds) =>
                {
                    if (StallableFeeds.ContainsKey(name))
                        StallUntil[name] = SignalClock.Now().AddSeconds(seconds);
                };
                await server.StartAsync();
            }

            Console.WriteLine("=================================================");
            Console.WriteLine("  Unified Signal Convergence Dashboard");
            Console.WriteLine($"  Mode: {mode}    Symbol: {symbol}");
            if (server is not null)
                Console.WriteLine($"  Web dashboard: http://localhost:{server.Port}");
            Console.WriteLine("=================================================");
            Console.WriteLine();

            var aggregator = BuildAggregator();
            using var cts = new CancellationTokenSource();
            Console.CancelKeyPress += (_, e) => { e.Cancel = true; cts.Cancel(); };

            if (mode == "live")
                await RunLiveMode(aggregator, symbol, server, recorder, cts.Token);
            else if (mode == "replay")
                await RunReplayMode(aggregator, replayPath, args, server, recorder, cts.Token);
            else if (mode == "replay-questdb")
                await RunQuestDbReplayMode(aggregator, replayDbSymbol, args, server, recorder, cts.Token);
            else
                await RunSimulatedMode(aggregator, server, cts.Token);

            if (recorder is not null)
            {
                await recorder.DisposeAsync();
                Console.WriteLine(FormattableString.Invariant(
                    $"QuestDB recording: {recorder.WrittenTickCount} rows written, {recorder.ShedTickCount} shed, {recorder.FailedBatchCount} failed batches."));
            }

            if (server is not null) await server.DisposeAsync();

            Console.WriteLine();
            Console.WriteLine("Shutdown complete.");
        }

        private static SignalAggregator BuildAggregator()
        {
            var aggregator = new SignalAggregator();

            // Price-derived indicators — refresh on every tick
            Register(aggregator, new RsiIndicator(period: 14), weight: 15, unit: "idx");
            Register(aggregator, new MacdIndicator(12, 26), weight: 20, unit: "pts");
            Register(aggregator, new BollingerIndicator(20), weight: 15, unit: "%B");
            Register(aggregator, new MomentumIndicator(10), weight: 10, unit: "%");

            // H2 exercise: the eighth, novel indicator — registered here with
            // zero changes to SignalAggregator (see docs/H2_Evidence.md)
            Register(aggregator, new StochasticIndicator(14, 3), weight: 10,
                unit: "%K", isExtension: true);

            // External-feed indicators — slower cadences, inverse semantics
            // for VIX and P/E, direct semantics for market breadth.
            // Feeds arrive intermittently (cadence x jitter up to 3x), so
            // freshness decay — and the FW/EW divergence it causes — is
            // actually observable in the demo, mirroring real feed behavior.
            Register(aggregator, new CadencedFeedIndicator(
                "VIX", isInverse: true, TimeSpan.FromSeconds(15),
                Intermittent("VIX", MockVixFeed(), TimeSpan.FromSeconds(15)),
                initialValue: 18.0), weight: 15, unit: "pts");
            Register(aggregator, new CadencedFeedIndicator(
                "P/E ratio", isInverse: true, TimeSpan.FromSeconds(10),
                Intermittent("P/E ratio", MockPeFeed(), TimeSpan.FromSeconds(10)),
                initialValue: 22.0), weight: 10, unit: "×");
            Register(aggregator, new CadencedFeedIndicator(
                "Breadth (adv/dec)", isInverse: false, TimeSpan.FromSeconds(5),
                Intermittent("Breadth (adv/dec)", MockBreadthValue(), TimeSpan.FromSeconds(5)),
                initialValue: 50.0), weight: 15, unit: "%");

            // U2 extension: a sentiment-family feed added purely by
            // configuration — no new indicator type, no engine change (the
            // third extension mechanism beside the H2 new-type exercise).
            // The put/call ratio reads as a fear gauge (high = defensive
            // positioning), so it is inverse like VIX. Its 45 s demo cadence
            // is the slowest in the system (the production cadence is daily),
            // which stresses the freshness mechanism hardest: this row lives
            // mid-decay and recovers slowest from an injected outage.
            // Contrarian-at-extremes semantics are future work; the monotone
            // inverse mapping mirrors how VIX is treated.
            Register(aggregator, new CadencedFeedIndicator(
                "Put/Call ratio", isInverse: true, TimeSpan.FromSeconds(45),
                Intermittent("Put/Call ratio", MockPutCallFeed(), TimeSpan.FromSeconds(45)),
                initialValue: 0.9), weight: 10, unit: "p/c", isExtension: true);

            Console.WriteLine("Registered indicators:");
            foreach (var (name, isStale, freshness) in aggregator.StalenessReport())
                Console.WriteLine($"  - {name,-20} fresh: {freshness:P0}");
            Console.WriteLine();

            return aggregator;
        }

        private static void Register(SignalAggregator aggregator, IIndicator indicator,
            double weight, string unit, bool isExtension = false)
        {
            aggregator.Register(indicator, weight);
            IndicatorMeta[indicator.Name] =
                new IndicatorRegistration(indicator, unit, isExtension);
            if (indicator is CadencedFeedIndicator) StallableFeeds[indicator.Name] = 1;
        }

        // Freshness (SignalConvergence.cs) is pinned at 1.0 until 1x cadence,
        // then decays linearly, reaching the 0.2 floor at 1 + 0.8*3 = 3.4x
        // cadence. The dashboard's decay track spans exactly [0, 3.4x cadence]
        // so its marker touches the right edge at the instant the floor is hit.
        private const double DecaySpanCadences = 3.4;

        // Display-side shadow of each indicator's rolling normalization window.
        // The engine's RollingMinMaxNormalizer state is private to
        // SignalAggregator and SignalConvergence.cs must stay untouched (its
        // diff is the H2 evidence artifact), but BuildFrame sees the same raw
        // values in the same order — one ConsensusDetailed pass fires exactly
        // one BreakdownUpdated — so replaying them through an identical
        // 50-sample window reproduces the engine's min/max. WindowValid
        // asserts that per frame: the min/max are only shown when rescaling
        // the raw value through them reproduces the engine's own normalized
        // output, so the dashboard can never display window bounds the engine
        // didn't actually use.
        private const int NormalizerWindowSize = 50;   // mirrors RollingMinMaxNormalizer's default
        private static readonly Dictionary<string, Queue<double>> RawWindows = new();

        private static DashboardFrame BuildFrame(
            string mode, string symbol, double price, string regime, ConsensusBreakdown b)
        {
            var now = SignalClock.Now();

            // Denominators of the two weighting configurations — the same sums
            // the engine's ConsensusDetailed uses, recomputed here from its own
            // per-indicator snapshot output (weight, freshness) for display.
            double ewTotal = 0, fwTotal = 0;
            foreach (var s in b.Indicators)
            {
                ewTotal += s.Weight;
                fwTotal += s.Weight * s.Freshness;
            }

            var indicators = b.Indicators.Select(s =>
            {
                var meta = IndicatorMeta.TryGetValue(s.Name, out var m) ? m : null;
                var isInverse = meta?.Indicator.IsInverse ?? false;
                var cadenceMs = meta?.Indicator.Cadence.TotalMilliseconds ?? 0.0;

                var lastUpdate = meta?.Indicator.LastUpdate ?? DateTime.MinValue;
                var msSince = lastUpdate == DateTime.MinValue
                    ? -1.0 : (now - lastUpdate).TotalMilliseconds;
                var decayPhase = cadenceMs <= 0 || msSince < 0
                    ? 0.0
                    : Math.Clamp(msSince / (cadenceMs * DecaySpanCadences), 0.0, 1.0);

                var shareEw = ewTotal > 0 ? s.Weight / ewTotal * 100 : 0;
                var fwFraction = fwTotal > 0 ? s.Weight * s.Freshness / fwTotal : 0;

                var outageMs = StallUntil.TryGetValue(s.Name, out var until)
                    ? Math.Max(0, (until - now).TotalMilliseconds) : 0;

                if (!RawWindows.TryGetValue(s.Name, out var window))
                    RawWindows[s.Name] = window = new Queue<double>();
                window.Enqueue(s.Raw);
                while (window.Count > NormalizerWindowSize) window.Dequeue();
                var winMin = window.Min();
                var winMax = window.Max();
                var span = winMax - winMin;
                var preInversion = isInverse ? 100 - s.Normalized : s.Normalized;
                var rescaled = span < 1e-9 ? 50.0 : (s.Raw - winMin) / span * 100;
                var windowValid = Math.Abs(rescaled - preInversion) < 0.01;

                return new DashboardIndicator(
                    s.Name, s.Raw, s.Normalized, s.Freshness, s.Weight,
                    isInverse, cadenceMs,
                    Unit: meta?.Unit ?? "",
                    IsExtension: meta?.IsExtension ?? false,
                    // Snapshot Normalized is post-inversion; undo it for display
                    // so the semantic flip is visible (mirror around 50).
                    NormalizedPreInversion: preInversion,
                    WindowMin: winMin,
                    WindowMax: winMax,
                    WindowCount: window.Count,
                    WindowValid: windowValid,
                    ShareEqualWeighted: shareEw,
                    ShareFreshnessWeighted: fwFraction * 100,
                    // Signed pull on the FW consensus in points vs the 50-neutral
                    // baseline; contributions sum exactly to (consensus - 50).
                    Contribution: fwFraction * (s.Normalized - 50),
                    MsSinceUpdate: msSince,
                    DecayPhase: decayPhase,
                    ForcedOutageMsRemaining: outageMs,
                    CanStall: StallableFeeds.ContainsKey(s.Name));
            }).ToList();

            var staleCount = b.Indicators.Count(s => s.Freshness < 0.999);

            return new DashboardFrame(
                DateTime.UtcNow, mode, symbol, price, regime,
                b.FreshnessWeighted, b.EqualWeighted,
                Divergence: b.FreshnessWeighted - b.EqualWeighted,
                StaleCount: staleCount,
                indicators);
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

        private static Func<double> MockPutCallFeed()
        {
            // Simulates a CBOE-style equity put/call ratio drifting around its
            // ~0.65–0.9 historical baseline; >1.0 reads as fear, <0.7 as
            // complacency. Replace with a CBOE data adapter in production.
            var rng = new Random();
            var current = 0.9;
            return () =>
            {
                current += (rng.NextDouble() - 0.5) * 0.12;
                current = Math.Max(0.4, Math.Min(1.5, current));
                return current;
            };
        }

        private static Func<double> MockBreadthValue()
        {
            var rng = new Random();
            var current = 50.0;
            return () =>
            {
                current += (rng.NextDouble() - 0.5) * 4;
                current = Math.Max(5, Math.Min(95, current));
                return current;
            };
        }

        /// <summary>
        /// Wraps a value generator as an intermittently-arriving feed: a new
        /// observation is produced only after the nominal cadence times a
        /// random jitter in [1, 3] has elapsed. Between arrivals the indicator
        /// serves its cached value and its freshness decays — making the
        /// freshness mechanism visible in the live/simulated demo.
        /// A dashboard-requested stall (fault injection) simply suppresses
        /// arrivals until the deadline — from the engine's perspective this is
        /// identical to the feed's ordinary between-arrival silence.
        /// </summary>
        private static Func<(double, bool)> Intermittent(
            string feedName, Func<double> nextValue, TimeSpan nominalCadence)
        {
            var rng = new Random();
            var nextArrival = SignalClock.Now();   // first observation arrives immediately
            return () =>
            {
                var now = SignalClock.Now();
                if (StallUntil.TryGetValue(feedName, out var stalledUntil)
                    && now < stalledUntil)
                    return (0, false);
                if (now < nextArrival) return (0, false);
                nextArrival = now + TimeSpan.FromMilliseconds(
                    nominalCadence.TotalMilliseconds * (1 + rng.NextDouble() * 2));
                return (nextValue(), true);
            };
        }

        private static void RunEvaluateMode(string[] args)
        {
            if (args.Contains("--regime"))
            {
                RunRegimeMode(args);
                return;
            }

            var ticks = IntArg(args, "--ticks", 3000);
            var seed = IntArg(args, "--seed", 42);
            var h2 = args.Contains("--h2");
            var output = StringArg(args, "--output",
                h2 ? $"runs_h2/run_h2_seed{seed}.csv" : $"runs/run_seed{seed}.csv");

            var fullPath = Path.GetFullPath(output);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            Console.WriteLine("=================================================");
            Console.WriteLine("  Evaluation harness (thesis H1/H3 apparatus)");
            Console.WriteLine($"  ticks: {ticks}    seed: {seed}" + (h2 ? "    [H2: +Stochastic]" : ""));
            Console.WriteLine("=================================================");
            Console.WriteLine();

            var summary = EvaluationRunner.Run(ticks, seed, fullPath, includeStochastic: h2);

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

        /// <summary>U1 exploratory apparatus — regime-conditioned weighting.
        /// --ticks is the MEASURED segment length; --train the HMM training
        /// segment that precedes it. See RegimeExperiment for the protocol.</summary>
        private static void RunRegimeMode(string[] args)
        {
            var ticks = IntArg(args, "--ticks", 1500);
            var train = IntArg(args, "--train", 1500);
            var seed = IntArg(args, "--seed", 42);
            var output = StringArg(args, "--output",
                $"runs_regime/run_regime_seed{seed}.csv");

            var fullPath = Path.GetFullPath(output);
            var dir = Path.GetDirectoryName(fullPath);
            if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);

            Console.WriteLine("=================================================");
            Console.WriteLine("  Regime-weighting experiment (U1, exploratory)");
            Console.WriteLine($"  train: {train}    measure: {ticks}    seed: {seed}");
            Console.WriteLine("=================================================");
            Console.WriteLine();

            var s = RegimeExperiment.Run(ticks, train, seed, fullPath);

            var inv = FormattableString.Invariant;
            Console.WriteLine(inv($"HMM fit: {s.HmmIterations} EM iterations over {s.TrainingObservations} observations (LL {s.HmmLogLikelihood:F1})"));
            Console.WriteLine("State mean volatility (percent/tick): " + string.Join("  ",
                s.StateMeanVolatility.Select(v => v.ToString("F3", CultureInfo.InvariantCulture))));
            Console.WriteLine(inv($"Turbulent-state share: {s.TurbulentShareInVolatileBlocks:P1} in volatile blocks vs {s.TurbulentShareElsewhere:P1} elsewhere"));
            Console.WriteLine();
            Console.WriteLine(inv($"Consensus stddev, static weights (EW): {s.StaticEwStdDev:F3}"));
            Console.WriteLine(inv($"Consensus stddev, regime weights (EW): {s.RegimeEwStdDev:F3}"));
            Console.WriteLine(inv($"U1 stddev ratio static/regime (EW):    {s.EwStdDevRatio:F3}"));
            Console.WriteLine(inv($"Consensus stddev, static weights (FW): {s.StaticFwStdDev:F3}"));
            Console.WriteLine(inv($"Consensus stddev, regime weights (FW): {s.RegimeFwStdDev:F3}"));
            Console.WriteLine(inv($"U1 stddev ratio static/regime (FW):    {s.FwStdDevRatio:F3}"));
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

        private static double DoubleArg(string[] args, string name, double fallback)
        {
            var i = Array.IndexOf(args, name);
            return i >= 0 && i + 1 < args.Length
                && double.TryParse(args[i + 1], NumberStyles.Float,
                    CultureInfo.InvariantCulture, out var v)
                ? v : fallback;
        }

        private static async Task RunLiveMode(
            SignalAggregator aggregator, string symbol, DashboardServer? server,
            QuestDbTickRecorder? recorder, CancellationToken ct)
        {
            using var http = new HttpClient();
            var source = new BinanceDataSource(http);
            var service = new DataService(source, aggregator,
                aggregationInterval: TimeSpan.FromMilliseconds(250));

            var lastPrice = 0.0;
            service.TickReceived += tick =>
            {
                lastPrice = tick.Price;
                Console.Write(FormattableString.Invariant($"\r[tick] {tick.Symbol} {tick.Price,12:F2}  "));
            };
            if (recorder is not null) service.TickReceived += recorder.Record;

            service.ConsensusUpdated += score =>
                Console.WriteLine($"  → consensus: {FormatScore(score)}");

            if (server is not null)
                service.BreakdownUpdated += breakdown =>
                    server.Broadcast(BuildFrame("live", symbol, lastPrice, "live", breakdown));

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

        private static ReplayPacing ParsePacing(string[] args)
            => StringArg(args, "--pace", "original").ToLowerInvariant() switch
            {
                "fixed" => ReplayPacing.Fixed,
                "fast" => ReplayPacing.Fast,
                _ => ReplayPacing.Original,
            };

        private static async Task RunReplayMode(
            SignalAggregator aggregator, string path, string[] args,
            DashboardServer? server, QuestDbTickRecorder? recorder, CancellationToken ct)
        {
            if (!File.Exists(path))
            {
                Console.WriteLine($"Replay file not found: {Path.GetFullPath(path)}");
                return;
            }

            var pacing = ParsePacing(args);
            var speed = DoubleArg(args, "--speed", 1.0);

            var source = new FileReplayDataSource(path, pacing, speed);
            var service = new DataService(source, aggregator,
                aggregationInterval: TimeSpan.FromMilliseconds(250));

            var lastPrice = 0.0;
            var lastSymbol = Path.GetFileName(path);
            service.TickReceived += tick =>
            {
                lastPrice = tick.Price;
                lastSymbol = tick.Symbol;
                Console.Write(FormattableString.Invariant($"\r[tick] {tick.Symbol} {tick.Price,12:F2}  "));
            };
            if (recorder is not null) service.TickReceived += recorder.Record;

            service.ConsensusUpdated += score =>
                Console.WriteLine($"  → consensus: {FormatScore(score)}");

            if (server is not null)
                service.BreakdownUpdated += breakdown =>
                    server.Broadcast(BuildFrame("replay", lastSymbol, lastPrice, "replay", breakdown));

            Console.WriteLine(FormattableString.Invariant(
                $"Replaying {path} (pace: {pacing}, speed: {speed}x). Press Ctrl+C to stop."));
            Console.WriteLine();

            try
            {
                // Warmup zero: the window fills organically from the replay
                // itself; consensus starts once 30 prices have accumulated.
                await service.StartAsync("REPLAY", warmupLookback: TimeSpan.Zero, ct);
            }
            catch (OperationCanceledException) { }

            Console.WriteLine();
            Console.WriteLine(FormattableString.Invariant(
                $"Replay finished: {source.EmittedTickCount} ticks replayed, {source.MalformedLineCount} malformed lines skipped, {service.DroppedTickCount} ticks shed by the ingestion buffer."));
        }

        private static async Task RunQuestDbReplayMode(
            SignalAggregator aggregator, string symbol, string[] args,
            DashboardServer? server, QuestDbTickRecorder? recorder, CancellationToken ct)
        {
            var pacing = ParsePacing(args);
            var speed = DoubleArg(args, "--speed", 1.0);
            var url = StringArg(args, "--questdb-url", "http://localhost:9000");
            var table = StringArg(args, "--questdb-table", "ticks");

            using var source = new QuestDbReplayDataSource(url, table, symbol, pacing, speed);
            var service = new DataService(source, aggregator,
                aggregationInterval: TimeSpan.FromMilliseconds(250));

            var lastPrice = 0.0;
            var lastSymbol = symbol;
            service.TickReceived += tick =>
            {
                lastPrice = tick.Price;
                lastSymbol = tick.Symbol;
                Console.Write(FormattableString.Invariant($"\r[tick] {tick.Symbol} {tick.Price,12:F2}  "));
            };
            if (recorder is not null) service.TickReceived += recorder.Record;

            service.ConsensusUpdated += score =>
                Console.WriteLine($"  → consensus: {FormatScore(score)}");

            if (server is not null)
                service.BreakdownUpdated += breakdown =>
                    server.Broadcast(BuildFrame("replay", lastSymbol, lastPrice, "replay", breakdown));

            Console.WriteLine(FormattableString.Invariant(
                $"Replaying {symbol} from QuestDB at {url} table {table} (pace: {pacing}, speed: {speed}x). Press Ctrl+C to stop."));
            Console.WriteLine();

            try
            {
                await service.StartAsync(symbol, warmupLookback: TimeSpan.Zero, ct);
            }
            catch (OperationCanceledException) { }
            catch (HttpRequestException ex)
            {
                Console.WriteLine();
                Console.WriteLine($"QuestDB replay failed: {ex.Message}");
                Console.WriteLine($"Is QuestDB running at {url}?");
                return;
            }

            Console.WriteLine();
            Console.WriteLine(FormattableString.Invariant(
                $"Replay finished: {source.EmittedTickCount} ticks replayed, {source.MalformedLineCount} malformed lines skipped, {service.DroppedTickCount} ticks shed by the ingestion buffer."));
        }

        private static async Task RunSimulatedMode(
            SignalAggregator aggregator, DashboardServer? server, CancellationToken ct)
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
                    var breakdown = aggregator.ConsensusDetailed(prices);
                    Console.WriteLine($"  → consensus: {FormatScore(breakdown.FreshnessWeighted)}");
                    server?.Broadcast(BuildFrame(
                        "simulated", "DEMO", next, RegimeLabel(trend, vol), breakdown));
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

        private static string RegimeLabel(double trend, double vol)
        {
            if (vol > 0.008) return "volatile";
            if (trend > 0.0005) return "trend_up";
            if (trend < -0.0005) return "trend_down";
            return "choppy";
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
