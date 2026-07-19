using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using SignalConvergence.Evaluation;
using SignalConvergence.Regime;
using Xunit;

namespace SignalConvergence.Tests
{
    // U1 — regime-conditioned weighting. These tests pin the statistical
    // machinery (deterministic HMM fit, causal filtering), the weight policy's
    // use of the aggregator's public SetWeight seam (engine untouched), and
    // the reproducibility of the paired experiment end-to-end.

    public class GaussianHmmTests
    {
        // Two clearly separated feature clusters: a calm block (small returns,
        // low volatility) followed by a turbulent block. Random(7) makes the
        // sequence varied but fixed — the same determinism convention the
        // evaluation harness uses.
        private static List<double[]> TwoRegimeFeatures()
        {
            var rng = new Random(7);
            var obs = new List<double[]>();
            for (int i = 0; i < 300; i++)
                obs.Add(new[]
                {
                    (rng.NextDouble() - 0.5) * 0.1,
                    0.05 + rng.NextDouble() * 0.02,
                });
            for (int i = 0; i < 300; i++)
                obs.Add(new[]
                {
                    (rng.NextDouble() - 0.5) * 1.6,
                    0.80 + rng.NextDouble() * 0.20,
                });
            return obs;
        }

        [Fact]
        public void Filtered_Probabilities_Form_A_Distribution()
        {
            var obs = TwoRegimeFeatures();
            var filter = GaussianHmm.Fit(obs, states: 3).CreateFilter();

            foreach (var x in obs)
            {
                var p = filter.Observe(x);
                Assert.Equal(1.0, p.Sum(), precision: 9);
                Assert.All(p, v => Assert.InRange(v, 0.0, 1.0));
            }
        }

        [Fact]
        public void Fit_Separates_Volatility_Regimes()
        {
            var obs = TwoRegimeFeatures();
            var filter = GaussianHmm.Fit(obs, states: 3).CreateFilter();

            var probs = obs.Select(filter.Observe).ToList();
            var calmSegment = probs.Take(300).ToList();
            var turbulentSegment = probs.Skip(300).ToList();

            // State indices are volatility-ordered, so regardless of how EM
            // splits three states over two clusters: the most turbulent state
            // must live in the turbulent block and the calmest state must
            // not fire there.
            Assert.True(Median(turbulentSegment.Select(p => p[2]))
                        > Median(calmSegment.Select(p => p[2])));
            Assert.True(turbulentSegment.Average(p => p[0]) < 0.1);
            Assert.True(calmSegment.Average(p => p[2]) < 0.1);
        }

        [Fact]
        public void Fit_Is_Deterministic()
        {
            var obs = TwoRegimeFeatures();
            var a = GaussianHmm.Fit(obs, states: 3);
            var b = GaussianHmm.Fit(obs, states: 3);

            Assert.Equal(a.TrainLogLikelihood, b.TrainLogLikelihood);
            Assert.Equal(a.FitIterations, b.FitIterations);
            for (int k = 0; k < a.StateCount; k++)
            {
                Assert.Equal(a.Means[k], b.Means[k]);
                Assert.Equal(a.Variances[k], b.Variances[k]);
                Assert.Equal(a.Transitions[k], b.Transitions[k]);
            }
            Assert.Equal(a.InitialDistribution, b.InitialDistribution);

            var fa = a.CreateFilter();
            var fb = b.CreateFilter();
            foreach (var x in obs)
                Assert.Equal(fa.Observe(x), fb.Observe(x));
        }

        [Fact]
        public void More_Iterations_Do_Not_Decrease_LogLikelihood()
        {
            var obs = TwoRegimeFeatures();
            var one = GaussianHmm.Fit(obs, states: 3, maxIterations: 1);
            var many = GaussianHmm.Fit(obs, states: 3, maxIterations: 60);

            // EM guarantees monotone non-decreasing likelihood.
            Assert.True(many.TrainLogLikelihood >= one.TrainLogLikelihood - 1e-9);
        }

        [Fact]
        public void States_Are_Ordered_By_Volatility()
        {
            var model = GaussianHmm.Fit(TwoRegimeFeatures(), states: 3);

            for (int k = 1; k < model.StateCount; k++)
                Assert.True(model.Means[k][^1] >= model.Means[k - 1][^1]);
        }

        [Fact]
        public void Filtering_Is_Causal_Prefix_Consistent()
        {
            // The filtered probability at step t must depend only on
            // observations 1..t: a filter fed a prefix produces exactly the
            // same outputs as the first steps of a filter fed the full stream.
            var obs = TwoRegimeFeatures();
            var model = GaussianHmm.Fit(obs, states: 3);

            var full = model.CreateFilter();
            var fullOutputs = obs.Select(full.Observe).ToList();

            var prefix = model.CreateFilter();
            for (int t = 0; t < 250; t++)
                Assert.Equal(fullOutputs[t], prefix.Observe(obs[t]));
        }

        private static double Median(IEnumerable<double> values)
        {
            var sorted = values.OrderBy(v => v).ToList();
            var mid = sorted.Count / 2;
            return sorted.Count % 2 == 1
                ? sorted[mid]
                : (sorted[mid - 1] + sorted[mid]) / 2;
        }
    }

    public class RegimeFeatureExtractorTests
    {
        [Fact]
        public void Warms_After_One_Price_Plus_Full_Return_Window()
        {
            var extractor = new RegimeFeatureExtractor(window: 20);

            for (int i = 0; i < 20; i++)
                Assert.Null(extractor.OnPrice(100 + i));
            Assert.NotNull(extractor.OnPrice(120));
        }

        [Fact]
        public void Computes_Percent_Log_Return_And_Sample_StdDev()
        {
            // Window of 3 keeps the arithmetic hand-checkable.
            var extractor = new RegimeFeatureExtractor(window: 3);
            extractor.OnPrice(100);
            extractor.OnPrice(101);
            extractor.OnPrice(102);
            var features = extractor.OnPrice(103)!;

            var r1 = Math.Log(101.0 / 100.0) * 100;
            var r2 = Math.Log(102.0 / 101.0) * 100;
            var r3 = Math.Log(103.0 / 102.0) * 100;
            var mean = (r1 + r2 + r3) / 3;
            var std = Math.Sqrt(
                ((r1 - mean) * (r1 - mean) + (r2 - mean) * (r2 - mean)
                 + (r3 - mean) * (r3 - mean)) / 2);

            Assert.Equal(r3, features[0], precision: 12);
            Assert.Equal(std, features[1], precision: 12);
        }
    }

    public class RegimeWeightPolicyTests
    {
        private static readonly string[] Names = { "A", "B" };

        private static readonly double[][] StateWeights =
        {
            new[] { 50.0, 50.0 },   // calm
            new[] { 50.0, 50.0 },   // neutral
            new[] { 90.0, 10.0 },   // turbulent
        };

        [Fact]
        public void Pure_State_Probability_Yields_That_States_Row()
        {
            var policy = new RegimeWeightPolicy(Names, StateWeights);

            var blended = policy.Blend(new[] { 0.0, 0.0, 1.0 });

            Assert.Equal(new[] { 90.0, 10.0 }, blended);
        }

        [Fact]
        public void Blend_Is_Convex_And_Preserves_The_Total()
        {
            var policy = new RegimeWeightPolicy(Names, StateWeights);

            var blended = policy.Blend(new[] { 0.25, 0.25, 0.5 });

            Assert.Equal(100.0, blended.Sum(), precision: 9);
            Assert.Equal(70.0, blended[0], precision: 9);   // 0.5·50 + 0.5·90
            Assert.Equal(30.0, blended[1], precision: 9);
        }

        // Scripted indicator: each Compute returns the next value of a
        // monotone ramp, so a rising script normalizes to 100 (every value is
        // the window max) and a falling one to 0 — making the consensus a
        // direct readout of the weight split between them.
        private sealed class ScriptIndicator : IndicatorBase
        {
            private double _value;
            private readonly double _step;

            public ScriptIndicator(string name, double start, double step)
            {
                Name = name;
                IsInverse = false;
                Cadence = TimeSpan.FromMilliseconds(250);
                _value = start;
                _step = step;
            }

            public override double Compute(IReadOnlyList<double> prices)
            {
                MarkUpdated();
                _value += _step;
                return _value;
            }
        }

        [Fact]
        public void Apply_Steers_Consensus_Through_The_Public_Weight_Seam()
        {
            var aggregator = new SignalAggregator();
            aggregator.Register(new ScriptIndicator("A", 0, +1), weight: 50);
            aggregator.Register(new ScriptIndicator("B", 0, -1), weight: 50);
            var prices = new List<double> { 100.0 };

            for (int i = 0; i < 5; i++) aggregator.ConsensusDetailed(prices);
            var balanced = aggregator.ConsensusDetailed(prices).EqualWeighted;

            var policy = new RegimeWeightPolicy(Names, StateWeights);
            policy.Apply(aggregator, new[] { 0.0, 0.0, 1.0 });
            var steered = aggregator.ConsensusDetailed(prices).EqualWeighted;

            Assert.Equal(50.0, balanced, precision: 6);   // 100·50 + 0·50 over 100
            Assert.Equal(90.0, steered, precision: 6);    // 100·90 + 0·10 over 100
        }
    }

    public class RegimeExperimentTests
    {
        private static string TempCsv()
            => Path.Combine(Path.GetTempPath(), $"regime_test_{Guid.NewGuid():N}.csv");

        private static void Cleanup(string csvPath)
        {
            if (File.Exists(csvPath)) File.Delete(csvPath);
            var sidecar = Path.ChangeExtension(csvPath, ".meta.json");
            if (File.Exists(sidecar)) File.Delete(sidecar);
        }

        [Fact]
        public void Experiment_Is_Deterministic_Including_Artifacts()
        {
            var pathA = TempCsv();
            var pathB = TempCsv();
            try
            {
                var a = RegimeExperiment.Run(300, 400, seed: 99, pathA);
                var b = RegimeExperiment.Run(300, 400, seed: 99, pathB);

                Assert.Equal(a.EwStdDevRatio, b.EwStdDevRatio);
                Assert.Equal(a.FwStdDevRatio, b.FwStdDevRatio);
                Assert.Equal(a.StaticEwStdDev, b.StaticEwStdDev);
                Assert.Equal(a.RegimeEwStdDev, b.RegimeEwStdDev);
                Assert.Equal(a.HmmLogLikelihood, b.HmmLogLikelihood);
                Assert.Equal(a.StateMeanVolatility, b.StateMeanVolatility);

                // Nothing in the artifact depends on the wall clock, so the
                // whole file — data rows and summary trailer — reproduces.
                Assert.Equal(File.ReadAllText(pathA), File.ReadAllText(pathB));
            }
            finally
            {
                Cleanup(pathA);
                Cleanup(pathB);
            }
        }

        [Fact]
        public void Writes_Csv_Rows_And_Exploratory_Sidecar()
        {
            var path = TempCsv();
            try
            {
                var summary = RegimeExperiment.Run(300, 400, seed: 42, path);

                var lines = File.ReadAllLines(path);
                Assert.StartsWith("tick,timestamp_utc,price,regime,p_calm", lines[0]);
                Assert.Equal(300, summary.MeasuredTicks);
                Assert.Equal(300, lines.Count(
                    l => l.Length > 0 && char.IsDigit(l[0])));

                using var sidecar = JsonDocument.Parse(
                    File.ReadAllText(Path.ChangeExtension(path, ".meta.json")));
                Assert.Equal("regime_experiment_exploratory",
                    sidecar.RootElement.GetProperty("variant").GetString());
                Assert.Equal(300,
                    sidecar.RootElement.GetProperty("measured_ticks").GetInt32());
            }
            finally
            {
                Cleanup(path);
            }
        }

        [Fact]
        public void Hmm_Tracks_The_Synthetic_Volatile_Blocks()
        {
            var path = TempCsv();
            try
            {
                // train 1000 covers trend_up/choppy/volatile blocks; the
                // measurement window then contains both volatile and
                // non-volatile blocks, so both diagnostic shares are defined.
                var summary = RegimeExperiment.Run(1000, 1000, seed: 42, path);

                Assert.True(summary.TurbulentShareInVolatileBlocks
                            > summary.TurbulentShareElsewhere,
                    $"turbulent share in volatile blocks ({summary.TurbulentShareInVolatileBlocks:F3}) "
                    + $"should exceed elsewhere ({summary.TurbulentShareElsewhere:F3})");
            }
            finally
            {
                Cleanup(path);
            }
        }
    }
}
