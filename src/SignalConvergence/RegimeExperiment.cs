using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using SignalConvergence.Regime;

namespace SignalConvergence.Evaluation
{
    /// <summary>Result of one regime-weighting experiment run. Ratios are
    /// σ(static)/σ(regime): values above 1.0 mean the regime-conditioned
    /// configuration produced the more stable consensus.</summary>
    public sealed record RegimeExperimentSummary(
        int MeasuredTicks,
        int TrainingObservations,
        int HmmIterations,
        double HmmLogLikelihood,
        IReadOnlyList<double> StateMeanVolatility,
        double StaticEwStdDev,
        double RegimeEwStdDev,
        double EwStdDevRatio,
        double StaticFwStdDev,
        double RegimeFwStdDev,
        double FwStdDevRatio,
        double TurbulentShareInVolatileBlocks,
        double TurbulentShareElsewhere);

    /// <summary>
    /// The regime-conditioned weighting experiment — the exploratory follow-up
    /// to the falsified H3 (docs/Progress_Plan_2026-07.md, U1). H3 found that
    /// freshness weighting alone does not reduce consensus variability; the
    /// regime-detection literature's diagnosis is that freshness is a
    /// temporal-quality proxy, not an informational-quality proxy — a signal
    /// can be fresh but structurally uninformative in the current volatility
    /// state. This apparatus tests the literature's remedy: let the filtered
    /// state probabilities of a Hidden Markov Model modulate the indicator
    /// weights.
    ///
    /// NOT part of the pre-registered H1–H3 protocol. Runs are written to
    /// their own directory (runs_regime/ by default) in their own schema;
    /// analyze_evaluation.py never sees them.
    ///
    /// ── Protocol ─────────────────────────────────────────────────────────
    ///  • Synthetic data: the exact H1/H3 specification, shared as code via
    ///    EvaluationRunner.CreateBaselineIndicators / Schedule — same regime
    ///    blocks, price recursion, feed jitter and dropout, virtual clock.
    ///  • Two aggregators over the SAME indicator instances. The first
    ///    ConsensusDetailed pass per tick triggers any due feed arrival; the
    ///    second serves the identical cached observation with the identical
    ///    LastUpdate at the identical virtual instant, so both aggregators
    ///    see byte-identical inputs and freshness. Only the weights differ.
    ///  • Phases: warmup (200 ticks, nothing recorded) → training
    ///    (baseline weights everywhere; HMM observation features collected)
    ///    → fit (3-state Gaussian HMM, deterministic, offline on the training
    ///    features only; the filter is then warmed through those same
    ///    features) → measurement (filtered probabilities set the regime
    ///    aggregator's weights each tick BEFORE its pass; both consensus
    ///    series recorded).
    ///  • No look-ahead: weights at tick t derive from filtered probabilities
    ///    over observations up to and including tick t — the same prices the
    ///    aggregator itself sees at t. Fitting never touches measurement data.
    ///  • Metric mirrors H3: ratio of consensus standard deviations,
    ///    σ(static)/σ(regime). The equal-freshness (EW) pair is primary — it
    ///    isolates the weighting effect from freshness dynamics; the FW pair
    ///    is reported alongside. ≥ 5 seeds and a median, as for H1/H3.
    ///
    /// ── Weight policy (a demonstration fixture, not an optimized
    ///    allocation) ─────────────────────────────────────────────────────
    /// Calm and neutral states keep the pre-registered baseline weights.
    /// The turbulent state rotates weight away from trend-followers
    /// (MACD 20→10, Momentum 10→5) toward mean-reversion oscillators
    /// (RSI 15→20, Bollinger %B 15→20) and the risk gauge (VIX 15→20),
    /// per the regime literature's standard prescription. Each row sums to
    /// 100, so blended weights always sum to 100. The experiment measures
    /// whether regime-conditioned weighting changes composition stability —
    /// not whether this particular rotation is optimal.
    /// </summary>
    public static class RegimeExperiment
    {
        public const int HmmStates = 3;

        private static readonly Dictionary<string, double> TurbulentWeights = new()
        {
            ["RSI (14)"] = 20,
            ["MACD (12/26)"] = 10,
            ["Bollinger %B (20)"] = 20,
            ["Momentum (10)"] = 5,
            ["VIX"] = 20,
            ["P/E ratio"] = 10,
            ["Breadth (adv/dec)"] = 15,
        };

        public static RegimeExperimentSummary Run(
            int measureTicks, int trainTicks, int seed, string outputPath)
        {
            if (measureTicks < 1)
                throw new ArgumentOutOfRangeException(nameof(measureTicks));
            if (trainTicks < 100)
                throw new ArgumentOutOfRangeException(nameof(trainTicks),
                    "Need enough training ticks to warm the feature window and fit the HMM.");

            var state = new EvaluationRunner.RunState();
            var priceRng = new Random(seed);
            var indicators = EvaluationRunner.CreateBaselineIndicators(seed, state);

            var aggStatic = new SignalAggregator();
            var aggRegime = new SignalAggregator();
            foreach (var (indicator, weight) in indicators)
            {
                aggStatic.Register(indicator, weight);
                aggRegime.Register(indicator, weight);
            }

            var names = indicators.Select(i => i.Indicator.Name).ToArray();
            var baseline = indicators.Select(i => i.Weight).ToArray();
            var turbulent = names.Select(n => TurbulentWeights[n]).ToArray();
            var policy = new RegimeWeightPolicy(names, new[]
            {
                baseline,    // state 0: calm
                baseline,    // state 1: neutral
                turbulent,   // state 2: turbulent
            });

            var extractor = new RegimeFeatureExtractor();
            var trainingFeatures = new List<double[]>();
            GaussianHmm? model = null;
            HmmFilter? filter = null;
            var probs = Enumerable.Repeat(1.0 / HmmStates, HmmStates).ToArray();

            var rows = new List<Row>(measureTicks);
            long volatileTicks = 0, volatileTurbulent = 0;
            long otherTicks = 0, otherTurbulent = 0;

            var simNow = EvaluationRunner.Epoch;
            SignalClock.Now = () => simNow;
            try
            {
                var prices = new List<double> { 100.0 };
                long warmup = EvaluationRunner.WarmupTicks;
                long measureStart = warmup + trainTicks;
                long total = measureStart + measureTicks;

                for (long t = 0; t < total; t++)
                {
                    state.Tick = t;
                    state.Current = EvaluationRunner.Schedule[
                        (int)(t / EvaluationRunner.RegimeBlockTicks)
                        % EvaluationRunner.Schedule.Length];
                    simNow = EvaluationRunner.Epoch
                             + TimeSpan.FromTicks(EvaluationRunner.TickInterval.Ticks * t);

                    var noise = (priceRng.NextDouble() - 0.5) * 2 * state.Current.Volatility;
                    var next = prices[^1] * (1 + state.Current.Drift + noise);
                    prices.Add(next);
                    if (prices.Count > 500) prices.RemoveAt(0);

                    var features = extractor.OnPrice(next);

                    if (t >= warmup && t < measureStart && features is not null)
                        trainingFeatures.Add(features);

                    if (t == measureStart)
                    {
                        model = GaussianHmm.Fit(trainingFeatures, HmmStates);
                        filter = model.CreateFilter();
                        // Warm the belief through the training history so the
                        // measurement segment starts properly conditioned
                        // (still causal: training strictly precedes measurement).
                        foreach (var f in trainingFeatures) filter.Observe(f);
                    }

                    if (filter is not null && features is not null)
                    {
                        probs = filter.Observe(features);
                        policy.Apply(aggRegime, probs);
                    }

                    var breakdownStatic = aggStatic.ConsensusDetailed(prices);
                    var breakdownRegime = aggRegime.ConsensusDetailed(prices);

                    if (t >= measureStart)
                    {
                        rows.Add(new Row(
                            t - measureStart, simNow, next, state.Current.Name,
                            (double[])probs.Clone(),
                            breakdownStatic.EqualWeighted,
                            breakdownStatic.FreshnessWeighted,
                            breakdownRegime.EqualWeighted,
                            breakdownRegime.FreshnessWeighted));

                        var isTurbulent = ArgMax(probs) == HmmStates - 1;
                        if (state.Current.Name == "volatile")
                        {
                            volatileTicks++;
                            if (isTurbulent) volatileTurbulent++;
                        }
                        else
                        {
                            otherTicks++;
                            if (isTurbulent) otherTurbulent++;
                        }
                    }
                }
            }
            finally
            {
                SignalClock.Reset();
            }

            var staticEw = StdDev(rows.Select(r => r.StaticEw));
            var regimeEw = StdDev(rows.Select(r => r.RegimeEw));
            var staticFw = StdDev(rows.Select(r => r.StaticFw));
            var regimeFw = StdDev(rows.Select(r => r.RegimeFw));

            var summary = new RegimeExperimentSummary(
                MeasuredTicks: rows.Count,
                TrainingObservations: trainingFeatures.Count,
                HmmIterations: model!.FitIterations,
                HmmLogLikelihood: model.TrainLogLikelihood,
                StateMeanVolatility: model.Means.Select(m => m[^1]).ToArray(),
                StaticEwStdDev: staticEw,
                RegimeEwStdDev: regimeEw,
                EwStdDevRatio: regimeEw > 0 ? staticEw / regimeEw : double.PositiveInfinity,
                StaticFwStdDev: staticFw,
                RegimeFwStdDev: regimeFw,
                FwStdDevRatio: regimeFw > 0 ? staticFw / regimeFw : double.PositiveInfinity,
                TurbulentShareInVolatileBlocks:
                    volatileTicks > 0 ? (double)volatileTurbulent / volatileTicks : 0,
                TurbulentShareElsewhere:
                    otherTicks > 0 ? (double)otherTurbulent / otherTicks : 0);

            WriteCsv(outputPath, seed, trainTicks, rows, summary);
            WriteSidecar(outputPath, seed, trainTicks, summary);
            return summary;
        }

        private sealed record Row(
            long Tick, DateTime Timestamp, double Price, string Regime,
            double[] Probs, double StaticEw, double StaticFw,
            double RegimeEw, double RegimeFw);

        private static void WriteCsv(string path, int seed, int trainTicks,
            List<Row> rows, RegimeExperimentSummary s)
        {
            var inv = FormattableString.Invariant;
            using var writer = new StreamWriter(path, append: false);
            writer.WriteLine(
                "tick,timestamp_utc,price,regime,p_calm,p_neutral,p_turbulent,"
                + "consensus_static_ew,consensus_static_fw,"
                + "consensus_regime_ew,consensus_regime_fw");
            foreach (var r in rows)
                writer.WriteLine(inv($"{r.Tick},{r.Timestamp:O},{r.Price:F6},{r.Regime},{r.Probs[0]:F6},{r.Probs[1]:F6},{r.Probs[2]:F6},{r.StaticEw:F4},{r.StaticFw:F4},{r.RegimeEw:F4},{r.RegimeFw:F4}"));

            writer.WriteLine();
            writer.WriteLine(inv($"# run_id=regime_seed{seed}_train{trainTicks}_ticks{rows.Count}"));
            writer.WriteLine("# variant=regime_experiment (exploratory; NOT pre-registered)");
            writer.WriteLine(inv($"# hmm_states={HmmStates}"));
            writer.WriteLine(inv($"# hmm_iterations={s.HmmIterations}"));
            writer.WriteLine(inv($"# hmm_train_observations={s.TrainingObservations}"));
            writer.WriteLine(inv($"# hmm_log_likelihood={s.HmmLogLikelihood:F4}"));
            writer.WriteLine("# state_mean_volatility="
                + string.Join(";", s.StateMeanVolatility.Select(
                    v => v.ToString("F4", CultureInfo.InvariantCulture))));
            writer.WriteLine(inv($"# sigma_static_ew={s.StaticEwStdDev:F4}"));
            writer.WriteLine(inv($"# sigma_regime_ew={s.RegimeEwStdDev:F4}"));
            writer.WriteLine(inv($"# u1_ew_stddev_ratio={s.EwStdDevRatio:F4}"));
            writer.WriteLine(inv($"# sigma_static_fw={s.StaticFwStdDev:F4}"));
            writer.WriteLine(inv($"# sigma_regime_fw={s.RegimeFwStdDev:F4}"));
            writer.WriteLine(inv($"# u1_fw_stddev_ratio={s.FwStdDevRatio:F4}"));
            writer.WriteLine(inv($"# turbulent_share_volatile_blocks={s.TurbulentShareInVolatileBlocks:F4}"));
            writer.WriteLine(inv($"# turbulent_share_elsewhere={s.TurbulentShareElsewhere:F4}"));
        }

        private static void WriteSidecar(string path, int seed, int trainTicks,
            RegimeExperimentSummary s)
        {
            var sidecar = new
            {
                SchemaVersion = "regime-1.0",
                Artifact = Path.GetFileName(path),
                Seed = seed,
                TrainTicks = trainTicks,
                MeasuredTicks = s.MeasuredTicks,
                WarmupTicks = EvaluationRunner.WarmupTicks,
                TickIntervalMs = EvaluationRunner.TickInterval.TotalMilliseconds,
                Variant = "regime_experiment_exploratory",
                Note = "Exploratory follow-up to the falsified H3 — NOT part of "
                       + "the pre-registered H1–H3 protocol.",
                HmmStates,
                Summary = new
                {
                    s.TrainingObservations,
                    s.HmmIterations,
                    HmmLogLikelihood = Math.Round(s.HmmLogLikelihood, 6),
                    StateMeanVolatility =
                        s.StateMeanVolatility.Select(v => Math.Round(v, 6)).ToArray(),
                    StaticEwStdDev = Math.Round(s.StaticEwStdDev, 6),
                    RegimeEwStdDev = Math.Round(s.RegimeEwStdDev, 6),
                    EwStdDevRatio = Math.Round(s.EwStdDevRatio, 6),
                    StaticFwStdDev = Math.Round(s.StaticFwStdDev, 6),
                    RegimeFwStdDev = Math.Round(s.RegimeFwStdDev, 6),
                    FwStdDevRatio = Math.Round(s.FwStdDevRatio, 6),
                    TurbulentShareInVolatileBlocks =
                        Math.Round(s.TurbulentShareInVolatileBlocks, 6),
                    TurbulentShareElsewhere = Math.Round(s.TurbulentShareElsewhere, 6),
                },
            };

            File.WriteAllText(
                Path.ChangeExtension(path, ".meta.json"),
                JsonSerializer.Serialize(sidecar, new JsonSerializerOptions
                {
                    WriteIndented = true,
                    PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
                }));
        }

        private static int ArgMax(double[] values)
        {
            int best = 0;
            for (int i = 1; i < values.Length; i++)
                if (values[i] > values[best]) best = i;
            return best;
        }

        private static double StdDev(IEnumerable<double> source)
        {
            var values = source.ToList();
            if (values.Count < 2) return 0;
            var mean = values.Average();
            var variance = values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
            return Math.Sqrt(variance);
        }
    }
}
