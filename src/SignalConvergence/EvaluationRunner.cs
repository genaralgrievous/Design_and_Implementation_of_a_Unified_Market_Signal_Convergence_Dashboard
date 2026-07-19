using System;
using System.Collections.Generic;
using System.Linq;

namespace SignalConvergence.Evaluation
{
    /// <summary>
    /// The experimental apparatus for the thesis evaluation (Phase B/C of the
    /// continuation plan). Drives the full seven-indicator aggregator over a
    /// deterministic synthetic tick stream under a virtual clock, and logs
    /// per-tick measurements for both weighting configurations via
    /// EvaluationLogger.
    ///
    /// ── Synthetic data specification (committed before any experiment was
    ///    run; reproduced in thesis Section 4.1) ──────────────────────────
    ///
    ///  • Tick interval: 250 ms of simulated time per tick.
    ///  • Virtual clock epoch: 2026-01-01T00:00:00Z.
    ///  • Warmup: 200 ticks fed to the pipeline but not recorded (covers the
    ///    50-observation normalizer window and the slowest indicator warmup).
    ///  • Recorded ticks: the --ticks parameter (default 3000).
    ///  • Regime schedule: deterministic, seed-independent, cycling blocks of
    ///    500 ticks — trend_up, choppy, volatile, trend_down, choppy, volatile.
    ///  • Price path: p(t+1) = p(t) · (1 + drift + (U−0.5)·2·vol), p(0) = 100,
    ///    driven by Random(seed).
    ///  • External feeds (VIX / P/E / Breadth): each has its own RNG derived
    ///    from the seed. New observations arrive at the nominal cadence times
    ///    a jitter factor drawn uniformly from [1.0, 3.0]; each scheduled
    ///    arrival has a 10% chance of being dropped entirely. Between
    ///    arrivals the indicator serves stale data and its freshness decays.
    ///  • Indicator weights: rsi 15, macd 20, bb 15, mom 10, vix 15, pe 10,
    ///    adv 15 (sums to 100).
    ///
    /// Determinism: all randomness derives from the run seed; the regime
    /// schedule and virtual clock are seed-independent. Two runs with the
    /// same seed produce byte-identical data rows.
    /// </summary>
    public static class EvaluationRunner
    {
        public const int WarmupTicks = 200;
        public const int RegimeBlockTicks = 500;
        public static readonly TimeSpan TickInterval = TimeSpan.FromMilliseconds(250);

        internal static readonly DateTime Epoch =
            new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);

        private const double ArrivalJitterMin = 1.0;
        private const double ArrivalJitterMax = 3.0;
        private const double ArrivalDropoutProbability = 0.10;

        internal sealed record Regime(string Name, double Drift, double Volatility);

        internal static readonly Regime[] Schedule =
        {
            new("trend_up",  +0.0012, 0.004),
            new("choppy",     0.0,    0.003),
            new("volatile",   0.0,    0.012),
            new("trend_down", -0.0012, 0.004),
            new("choppy",     0.0,    0.003),
            new("volatile",   0.0,    0.012),
        };

        internal sealed class RunState
        {
            public long Tick;
            public Regime Current = Schedule[0];
        }

        /// <summary>
        /// The pre-registered seven-indicator apparatus — indicators, feeds,
        /// and weights exactly as specified above. Shared with the exploratory
        /// regime experiment (RegimeExperiment.cs) so both experiments run the
        /// identical synthetic specification through one code path, not a copy.
        /// </summary>
        internal static (IIndicator Indicator, double Weight)[] CreateBaselineIndicators(
            int seed, RunState state)
        {
            // Cadences in ticks: VIX 15 s → 60, P/E 10 s → 40, Breadth 5 s → 20.
            var vixFeed = MakeCadencedFeed(new Random(seed + 1000), state, 60, 18.0,
                (rng, prev, regime) => Clamp(
                    0.7 * prev + 0.3 * (regime.Volatility * 3500)
                        + (rng.NextDouble() - 0.5) * 3.0, 9, 70));

            var peFeed = MakeCadencedFeed(new Random(seed + 2000), state, 40, 22.0,
                (rng, prev, _) => Clamp(
                    prev + (rng.NextDouble() - 0.5) * 0.6, 8, 45));

            var advFeed = MakeCadencedFeed(new Random(seed + 3000), state, 20, 50.0,
                (rng, _, regime) => Clamp(
                    50 + regime.Drift * 15000 + (rng.NextDouble() - 0.5) * 20, 5, 95));

            return new (IIndicator, double)[]
            {
                (new RsiIndicator(14), 15),
                (new MacdIndicator(12, 26), 20),
                (new BollingerIndicator(20), 15),
                (new MomentumIndicator(10), 10),
                (new CadencedFeedIndicator(
                    "VIX", isInverse: true, TimeSpan.FromSeconds(15), vixFeed, 18.0), 15),
                (new CadencedFeedIndicator(
                    "P/E ratio", isInverse: true, TimeSpan.FromSeconds(10), peFeed, 22.0), 10),
                (new CadencedFeedIndicator(
                    "Breadth (adv/dec)", isInverse: false, TimeSpan.FromSeconds(5), advFeed, 50.0), 15),
            };
        }

        /// <param name="includeStochastic">
        /// H2 exercise only: additionally registers the novel Stochastic
        /// indicator (weight 10). Defaults to false so the pre-registered
        /// seven-indicator specification used for the H1/H3 runs is
        /// untouched. H2 runs must be written to their own directory —
        /// analyze_evaluation.py refuses mixed indicator sets by design.
        /// </param>
        public static EvaluationSummary Run(
            int ticks, int seed, string outputPath, bool includeStochastic = false)
        {
            var state = new RunState();
            var priceRng = new Random(seed);

            var aggregator = new SignalAggregator();
            foreach (var (indicator, weight) in CreateBaselineIndicators(seed, state))
                aggregator.Register(indicator, weight);

            if (includeStochastic)
                aggregator.Register(new StochasticIndicator(14, 3), weight: 10);

            // Display name → short CSV-safe key expected by analyze_evaluation.py.
            var keyMap = new Dictionary<string, string>
            {
                ["RSI (14)"] = "rsi",
                ["MACD (12/26)"] = "macd",
                ["Bollinger %B (20)"] = "bb",
                ["Momentum (10)"] = "mom",
                ["VIX"] = "vix",
                ["P/E ratio"] = "pe",
                ["Breadth (adv/dec)"] = "adv",
                ["Stochastic (14/3)"] = "stoch",   // H2 novel indicator
            };

            var simNow = Epoch;
            SignalClock.Now = () => simNow;
            try
            {
                using var logger = new EvaluationLogger(
                    outputPath, $"seed{seed}_ticks{ticks}",
                    new RunManifest(
                        seed, ticks, WarmupTicks, TickInterval.TotalMilliseconds,
                        includeStochastic ? "h2_extension" : "baseline"));

                var prices = new List<double> { 100.0 };
                long total = WarmupTicks + ticks;

                for (long t = 0; t < total; t++)
                {
                    state.Tick = t;
                    state.Current = Schedule[(int)(t / RegimeBlockTicks) % Schedule.Length];
                    simNow = Epoch + TimeSpan.FromTicks(TickInterval.Ticks * t);

                    var noise = (priceRng.NextDouble() - 0.5) * 2 * state.Current.Volatility;
                    var next = prices[^1] * (1 + state.Current.Drift + noise);
                    prices.Add(next);
                    if (prices.Count > 500) prices.RemoveAt(0);

                    var breakdown = aggregator.ConsensusDetailed(prices);

                    if (t >= WarmupTicks)
                    {
                        var measurements = breakdown.Indicators.ToDictionary(
                            s => keyMap.TryGetValue(s.Name, out var key) ? key : SanitizeKey(s.Name),
                            s => new IndicatorMeasurement(s.Raw, s.Normalized, s.Freshness));

                        logger.Record(
                            t - WarmupTicks, simNow, next, state.Current.Name,
                            measurements,
                            breakdown.FreshnessWeighted,
                            breakdown.EqualWeighted);
                    }
                }

                return logger.ComputeSummary();
            }
            finally
            {
                SignalClock.Reset();
            }
        }

        /// <summary>
        /// Builds a feed with realistic asynchronous arrival behavior. The feed
        /// produces a new observation only when the run reaches the next
        /// scheduled arrival tick; arrivals are jittered and occasionally
        /// dropped. All randomness comes from the feed's own RNG, so the
        /// arrival pattern is fully determined by the seed.
        /// </summary>
        internal static Func<(double, bool)> MakeCadencedFeed(
            Random rng, RunState state, int nominalTicks, double initialValue,
            Func<Random, double, Regime, double> nextValue)
        {
            var value = initialValue;
            long nextArrival = 0;   // first observation arrives on the first tick

            return () =>
            {
                if (state.Tick < nextArrival) return (value, false);

                var jitter = ArrivalJitterMin
                             + rng.NextDouble() * (ArrivalJitterMax - ArrivalJitterMin);
                nextArrival = state.Tick + Math.Max(1, (long)Math.Round(nominalTicks * jitter));

                if (rng.NextDouble() < ArrivalDropoutProbability)
                    return (value, false);   // scheduled arrival dropped: feed stays quiet

                value = nextValue(rng, value, state.Current);
                return (value, true);
            };
        }

        internal static double Clamp(double v, double lo, double hi)
            => Math.Max(lo, Math.Min(hi, v));

        /// <summary>
        /// Fallback CSV key for indicators not in the display-name map — e.g.
        /// a novel indicator added during the H2 exercise. Lowercase
        /// alphanumerics with underscores; anything outside the original seven
        /// keys is then correctly detected as "novel" by analyze_evaluation.py.
        /// </summary>
        private static string SanitizeKey(string name)
        {
            var chars = name.ToLowerInvariant()
                .Select(c => char.IsLetterOrDigit(c) ? c : '_')
                .ToArray();
            return new string(chars).Trim('_');
        }
    }
}
