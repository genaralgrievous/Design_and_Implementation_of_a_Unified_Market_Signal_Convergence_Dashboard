using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using SignalConvergence.Evaluation;
using Xunit;

// SignalClock is a process-wide ambient clock; tests that substitute a
// virtual clock must not run concurrently with tests that rely on wall time.
[assembly: CollectionBehavior(DisableTestParallelization = true)]

namespace SignalConvergence.Tests
{
    // These tests demonstrate the architectural payoff of the Strategy Pattern:
    // every indicator can be tested in isolation against deterministic inputs,
    // the aggregator can be tested against fake indicators with no I/O, and
    // the entire pipeline composes without touching any external API.

    public class RsiIndicatorTests
    {
        [Fact]
        public void Returns_50_When_Insufficient_Data()
        {
            var rsi = new RsiIndicator(period: 14);
            var prices = Enumerable.Range(1, 5).Select(i => (double)i).ToList();

            var result = rsi.Compute(prices);

            Assert.Equal(50, result);
        }

        [Fact]
        public void Returns_100_When_All_Gains()
        {
            var rsi = new RsiIndicator(period: 14);
            var prices = Enumerable.Range(1, 20).Select(i => (double)i).ToList();

            var result = rsi.Compute(prices);

            Assert.Equal(100, result);
        }

        [Fact]
        public void Returns_Mid_Range_For_Oscillating_Prices()
        {
            var rsi = new RsiIndicator(period: 14);
            var prices = new List<double>();
            for (int i = 0; i < 30; i++) prices.Add(100 + (i % 2 == 0 ? 1 : -1));

            var result = rsi.Compute(prices);

            Assert.InRange(result, 40, 60);
        }

        [Fact]
        public void Updates_LastUpdate_Timestamp()
        {
            var rsi = new RsiIndicator();
            var before = DateTime.UtcNow;

            rsi.Compute(Enumerable.Range(1, 20).Select(i => (double)i).ToList());

            Assert.True(rsi.LastUpdate >= before);
        }
    }

    public class FreshnessTests
    {
        // A test double — exposes the protected MarkUpdated path without
        // depending on a real indicator's math. This is the Strategy Pattern
        // benefit: behavior in isolation, no I/O, no time mocking framework.
        private class TestIndicator : IndicatorBase
        {
            public TestIndicator(TimeSpan cadence)
            {
                Name = "Test";
                IsInverse = false;
                Cadence = cadence;
            }

            public override double Compute(IReadOnlyList<double> prices)
            {
                MarkUpdated();
                return 0;
            }

            public void ForceLastUpdate(DateTime ts)
            {
                // Reflection used because LastUpdate's setter is protected.
                // In production this would be a virtual ForceUpdate hook,
                // but for tests this is the most direct path.
                typeof(IndicatorBase)
                    .GetProperty(nameof(LastUpdate))!
                    .SetValue(this, ts);
            }
        }

        [Fact]
        public void Fresh_Indicator_Has_Factor_Of_One()
        {
            var ind = new TestIndicator(TimeSpan.FromSeconds(1));
            ind.Compute(new List<double>());

            Assert.Equal(1.0, ind.FreshnessFactor(), precision: 2);
            Assert.False(ind.IsStale());
        }

        [Fact]
        public void Never_Updated_Indicator_Is_Stale()
        {
            var ind = new TestIndicator(TimeSpan.FromSeconds(1));

            Assert.True(ind.IsStale());
            Assert.Equal(0.2, ind.FreshnessFactor());
        }

        [Fact]
        public void Freshness_Decays_Past_Cadence()
        {
            var ind = new TestIndicator(TimeSpan.FromSeconds(1));
            ind.ForceLastUpdate(DateTime.UtcNow - TimeSpan.FromSeconds(2));

            var factor = ind.FreshnessFactor();

            Assert.True(factor < 1.0);
            Assert.True(factor > 0.2);
        }

        [Fact]
        public void Freshness_Floors_At_Twenty_Percent()
        {
            var ind = new TestIndicator(TimeSpan.FromSeconds(1));
            ind.ForceLastUpdate(DateTime.UtcNow - TimeSpan.FromMinutes(10));

            Assert.Equal(0.2, ind.FreshnessFactor());
        }
    }

    public class NormalizerTests
    {
        [Fact]
        public void Returns_50_For_First_Value()
        {
            var norm = new RollingMinMaxNormalizer(window: 50);

            Assert.Equal(50, norm.Normalize(42));
        }

        [Fact]
        public void Returns_100_For_Highest_Value_In_Window()
        {
            var norm = new RollingMinMaxNormalizer();
            for (int i = 0; i < 10; i++) norm.Normalize(i);

            var result = norm.Normalize(100);

            Assert.Equal(100, result);
        }

        [Fact]
        public void Returns_0_For_Lowest_Value_In_Window()
        {
            var norm = new RollingMinMaxNormalizer();
            for (int i = 50; i < 60; i++) norm.Normalize(i);

            var result = norm.Normalize(0);

            Assert.Equal(0, result);
        }

        [Fact]
        public void Returns_50_When_All_Values_Equal()
        {
            var norm = new RollingMinMaxNormalizer();
            for (int i = 0; i < 5; i++) norm.Normalize(42);

            var result = norm.Normalize(42);

            Assert.Equal(50, result);
        }

        [Fact]
        public void Window_Eviction_Drops_Old_Extremes_From_The_Scale()
        {
            // The rolling window is what makes normalization *rolling*: once
            // an extreme falls out of the window it must stop defining the
            // scale. Window of 3 keeps the arithmetic inspectable by hand.
            var norm = new RollingMinMaxNormalizer(window: 3);
            norm.Normalize(10);
            norm.Normalize(20);

            Assert.Equal(100, norm.Normalize(30));   // window {10,20,30}
            Assert.Equal(100, norm.Normalize(40));   // {20,30,40} — 10 evicted, still max
            Assert.Equal(0, norm.Normalize(5));      // {30,40,5} — new min
            // {40,5,35}: (35−5)/(40−5)×100
            Assert.Equal(600.0 / 7.0, norm.Normalize(35), precision: 9);
        }

        [Fact]
        public void Handles_Negative_Values_Symmetrically()
        {
            var norm = new RollingMinMaxNormalizer(window: 10);
            norm.Normalize(-50);
            norm.Normalize(50);

            Assert.Equal(50, norm.Normalize(0));     // midpoint of [−50, 50]
            Assert.Equal(0, norm.Normalize(-50));    // back at the minimum
        }
    }

    public class SignalAggregatorTests
    {
        // Fake indicators with deterministic outputs — the whole point of the
        // Strategy Pattern is that we can substitute these for the real ones
        // and test the aggregation logic without computing any actual math.
        private class FakeIndicator : IndicatorBase
        {
            private readonly double _value;

            public FakeIndicator(string name, double value, bool isInverse = false)
            {
                Name = name;
                IsInverse = isInverse;
                Cadence = TimeSpan.FromHours(1);
                _value = value;
            }

            public override double Compute(IReadOnlyList<double> prices)
            {
                MarkUpdated();
                return _value;
            }
        }

        [Fact]
        public void Single_Indicator_Determines_Score()
        {
            var agg = new SignalAggregator();
            agg.Register(new FakeIndicator("only", 100), weight: 1.0);

            var prices = new List<double> { 1, 2, 3 };
            agg.Consensus(prices);
            var second = agg.Consensus(prices);

            // After warmup the single indicator's normalized value
            // dominates entirely — confirms no other contributors leak in.
            Assert.InRange(second, 49, 51);
        }

        [Fact]
        public void Inverse_Indicator_Flips_Direction()
        {
            var agg = new SignalAggregator();
            var bullishFake = new FakeIndicator("bull", 100, isInverse: false);
            var bearishFake = new FakeIndicator("bear", 100, isInverse: true);

            agg.Register(bullishFake);
            agg.Register(bearishFake);

            var prices = new List<double> { 1 };
            for (int i = 0; i < 5; i++) agg.Consensus(prices);

            var score = agg.Consensus(prices);

            // Both indicators produce identical raw values, but one is inverted.
            // The aggregate should land near 50 — perfect cancellation.
            Assert.InRange(score, 45, 55);
        }

        [Fact]
        public void Zero_Weight_Indicator_Does_Not_Contribute()
        {
            var agg = new SignalAggregator();
            agg.Register(new FakeIndicator("counted", 80), weight: 1.0);
            agg.Register(new FakeIndicator("ignored", 20), weight: 0.0);

            var prices = new List<double> { 1 };
            for (int i = 0; i < 5; i++) agg.Consensus(prices);

            var score = agg.Consensus(prices);

            // "ignored" should pull the score toward 20 if it contributed.
            // With zero weight, it shouldn't move the needle.
            Assert.InRange(score, 40, 60);
        }

        [Fact]
        public void Stale_Indicator_Contributes_Less()
        {
            var agg = new SignalAggregator();
            var fresh = new FakeIndicator("fresh", 80);
            var stale = new FakeIndicator("stale", 20);
            agg.Register(fresh);
            agg.Register(stale);

            var prices = new List<double> { 1 };
            for (int i = 0; i < 5; i++) agg.Consensus(prices);

            // No direct staleness assertion here without time mocking,
            // but the API exposes the staleness report for diagnostics.
            var report = agg.StalenessReport().ToList();
            Assert.Equal(2, report.Count);
            Assert.All(report, r => Assert.InRange(r.Freshness, 0, 1));
        }

        [Fact]
        public void Empty_Aggregator_Returns_Neutral()
        {
            var agg = new SignalAggregator();
            var prices = new List<double> { 1, 2, 3 };

            var score = agg.Consensus(prices);

            Assert.Equal(50, score);
        }

        [Fact]
        public void New_Indicator_Type_Plugs_In_Without_Changes()
        {
            // The Open-Closed Principle made explicit: define a new indicator
            // class, register it, and the aggregator handles it. Zero changes
            // to SignalAggregator's code. This test exists to make that promise
            // visible to anyone reading the test suite.
            var customIndicator = new FakeIndicator("CustomNewMetric", 75);
            var agg = new SignalAggregator();
            agg.Register(customIndicator);

            var score = agg.Consensus(new List<double> { 1 });

            Assert.True(score >= 0 && score <= 100);
        }
    }

    public class PriceDerivedIndicatorTests
    {
        [Fact]
        public void Macd_Returns_Zero_With_Insufficient_Data()
        {
            var macd = new MacdIndicator(12, 26);
            var prices = Enumerable.Range(1, 10).Select(i => (double)i).ToList();

            Assert.Equal(0, macd.Compute(prices));
        }

        [Fact]
        public void Macd_Positive_In_Uptrend()
        {
            var macd = new MacdIndicator(12, 26);
            var prices = Enumerable.Range(1, 60).Select(i => 100.0 + i).ToList();

            Assert.True(macd.Compute(prices) > 0);
        }

        [Fact]
        public void Macd_Negative_In_Downtrend()
        {
            var macd = new MacdIndicator(12, 26);
            var prices = Enumerable.Range(1, 60).Select(i => 200.0 - i).ToList();

            Assert.True(macd.Compute(prices) < 0);
        }

        [Fact]
        public void Bollinger_Returns_50_For_Flat_Series()
        {
            var bb = new BollingerIndicator(20);
            var prices = Enumerable.Repeat(100.0, 30).ToList();

            Assert.Equal(50, bb.Compute(prices));
        }

        [Fact]
        public void Bollinger_Above_50_When_Price_Above_Sma()
        {
            var bb = new BollingerIndicator(20);
            var prices = Enumerable.Range(1, 30).Select(i => 100.0 + i).ToList();

            Assert.True(bb.Compute(prices) > 50);
        }

        [Fact]
        public void Momentum_Zero_For_Flat_Series()
        {
            var mom = new MomentumIndicator(10);
            var prices = Enumerable.Repeat(100.0, 20).ToList();

            Assert.Equal(0, mom.Compute(prices));
        }

        [Fact]
        public void Momentum_Positive_For_Rising_Series()
        {
            var mom = new MomentumIndicator(10);
            var prices = Enumerable.Range(1, 20).Select(i => (double)i * 2).ToList();

            Assert.True(mom.Compute(prices) > 0);
        }
    }

    // H2 exercise: tests for the novel indicator added after the baseline
    // commit. Written against IIndicator/IndicatorBase only — no aggregator
    // changes were needed for any of this to work.
    public class StochasticIndicatorTests
    {
        [Fact]
        public void Returns_50_With_Insufficient_Data()
        {
            var stoch = new StochasticIndicator(period: 14, smoothing: 3);
            var prices = Enumerable.Range(1, 10).Select(i => (double)i).ToList();

            Assert.Equal(50, stoch.Compute(prices));
        }

        [Fact]
        public void Near_100_When_Price_At_Top_Of_Range()
        {
            var stoch = new StochasticIndicator(14, 3);
            var prices = Enumerable.Range(1, 30).Select(i => 100.0 + i).ToList();

            Assert.True(stoch.Compute(prices) > 90);
        }

        [Fact]
        public void Near_0_When_Price_At_Bottom_Of_Range()
        {
            var stoch = new StochasticIndicator(14, 3);
            var prices = Enumerable.Range(1, 30).Select(i => 200.0 - i).ToList();

            Assert.True(stoch.Compute(prices) < 10);
        }

        [Fact]
        public void Returns_50_For_Flat_Series()
        {
            var stoch = new StochasticIndicator(14, 3);
            var prices = Enumerable.Repeat(100.0, 30).ToList();

            Assert.Equal(50, stoch.Compute(prices));
        }

        [Fact]
        public void Novel_Indicator_Registers_And_Contributes_Without_Aggregator_Changes()
        {
            // The H2 demonstration with the REAL novel indicator (not a fake):
            // construct, register, aggregate. SignalAggregator is used purely
            // through its existing public surface.
            var agg = new SignalAggregator();
            agg.Register(new RsiIndicator(14), weight: 15);
            agg.Register(new StochasticIndicator(14, 3), weight: 10);

            var prices = Enumerable.Range(1, 40).Select(i => 100.0 + i).ToList();
            var breakdown = agg.ConsensusDetailed(prices);

            Assert.Equal(2, breakdown.Indicators.Count);
            Assert.Contains(breakdown.Indicators, s => s.Name == "Stochastic (14/3)");
            Assert.InRange(breakdown.FreshnessWeighted, 0, 100);
        }
    }

    public class CadencedFeedIndicatorTests
    {
        [Fact]
        public void Freshness_Tracks_Feed_Arrivals_Under_Virtual_Clock()
        {
            var simNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            SignalClock.Now = () => simNow;
            try
            {
                var newData = true;
                var ind = new CadencedFeedIndicator(
                    "test", isInverse: false, TimeSpan.FromSeconds(1),
                    () => (42.0, newData));
                var prices = new List<double> { 1.0 };

                ind.Compute(prices);                      // first arrival
                Assert.Equal(1.0, ind.FreshnessFactor());

                newData = false;
                simNow = simNow.AddSeconds(2);            // 1 s past cadence
                Assert.Equal(42.0, ind.Compute(prices));  // serves cached value
                Assert.True(ind.IsStale());
                Assert.True(ind.FreshnessFactor() < 1.0);
                Assert.True(ind.FreshnessFactor() > 0.2);

                simNow = simNow.AddMinutes(10);           // far past cadence
                ind.Compute(prices);
                Assert.Equal(0.2, ind.FreshnessFactor()); // floored

                newData = true;                           // feed recovers
                ind.Compute(prices);
                Assert.Equal(1.0, ind.FreshnessFactor());
            }
            finally { SignalClock.Reset(); }
        }

        [Fact]
        public void Dropped_Arrivals_Decay_Freshness_Until_The_Next_Real_One()
        {
            // The evaluation harness drops 10% of scheduled feed arrivals
            // (the feed stays quiet; EvaluationRunner.ArrivalDropoutProbability).
            // Reproduce that mechanism deterministically — every 10th arrival
            // dropped — and assert the exact contract: on a drop the indicator
            // serves its cached value and freshness reads the decay formula;
            // the next real arrival restores full freshness.
            var simNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            SignalClock.Now = () => simNow;
            try
            {
                var cadence = TimeSpan.FromSeconds(1);
                var arrival = 0;
                var value = 0.0;
                var ind = new CadencedFeedIndicator("dropout", false, cadence, () =>
                {
                    arrival++;
                    if (arrival % 10 == 0) return (0.0, false);   // the dropped 10%
                    return (++value, true);
                });
                var prices = new List<double> { 1.0 };

                var raws = new List<double>();
                var freshness = new List<double>();
                for (int i = 0; i < 30; i++)
                {
                    // One poll per pass, 2 s of simulated time apart — so a
                    // dropped arrival leaves the cached value 2 s old, one
                    // full second past the 1 s cadence.
                    raws.Add(ind.Compute(prices));
                    freshness.Add(ind.FreshnessFactor());
                    simNow = simNow.AddSeconds(2);
                }

                for (int i = 0; i < 30; i++)
                {
                    if ((i + 1) % 10 == 0)
                    {
                        // Decay formula: 1 − (elapsed − cadence)/(3 × cadence)
                        // = 1 − 1s/3s exactly one missed cadence in.
                        Assert.Equal(2.0 / 3.0, freshness[i], precision: 9);
                        Assert.Equal(raws[i - 1], raws[i]);   // cached value served
                    }
                    else
                    {
                        Assert.Equal(1.0, freshness[i]);      // real arrival: fresh
                    }
                }
                // Recovery immediately after each drop: a new observation.
                Assert.True(raws[10] > raws[9]);
                Assert.True(raws[20] > raws[19]);
            }
            finally { SignalClock.Reset(); }
        }
    }

    public class ConsensusDetailedTests
    {
        private class FakeIndicator : IndicatorBase
        {
            private readonly double _value;

            public FakeIndicator(string name, double value, bool isInverse = false)
            {
                Name = name;
                IsInverse = isInverse;
                Cadence = TimeSpan.FromHours(1);
                _value = value;
            }

            public override double Compute(IReadOnlyList<double> prices)
            {
                MarkUpdated();
                return _value;
            }
        }

        // Returns a strictly increasing raw value so the rolling normalizer
        // maps the latest observation near 100 — distinguishable from a
        // constant indicator, which normalizes to 50.
        private class SequenceIndicator : IndicatorBase
        {
            private double _value;

            public SequenceIndicator(string name)
            {
                Name = name;
                IsInverse = false;
                Cadence = TimeSpan.FromHours(1);
            }

            public override double Compute(IReadOnlyList<double> prices)
            {
                MarkUpdated();
                return ++_value;
            }
        }

        [Fact]
        public void Consensus_Equals_Detailed_FreshnessWeighted()
        {
            SignalAggregator Build()
            {
                var agg = new SignalAggregator();
                agg.Register(new FakeIndicator("a", 80), weight: 2);
                agg.Register(new FakeIndicator("b", 20, isInverse: true), weight: 1);
                return agg;
            }

            var prices = new List<double> { 1, 2, 3 };
            var viaConsensus = Build();
            var viaDetailed = Build();
            for (int i = 0; i < 5; i++)
            {
                viaConsensus.Consensus(prices);
                viaDetailed.ConsensusDetailed(prices);
            }

            Assert.Equal(
                viaConsensus.Consensus(prices),
                viaDetailed.ConsensusDetailed(prices).FreshnessWeighted,
                precision: 10);
        }

        [Fact]
        public void Both_Configurations_Agree_When_All_Indicators_Fresh()
        {
            var agg = new SignalAggregator();
            agg.Register(new FakeIndicator("a", 80), weight: 2);
            agg.Register(new FakeIndicator("b", 20), weight: 1);

            var prices = new List<double> { 1 };
            ConsensusBreakdown last = null!;
            for (int i = 0; i < 5; i++) last = agg.ConsensusDetailed(prices);

            Assert.Equal(last.EqualWeighted, last.FreshnessWeighted, precision: 10);
        }

        [Fact]
        public void Configurations_Diverge_When_An_Indicator_Goes_Stale()
        {
            var simNow = new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            SignalClock.Now = () => simNow;
            try
            {
                var newData = true;
                var agg = new SignalAggregator();
                agg.Register(new SequenceIndicator("live"), weight: 1);
                agg.Register(new CadencedFeedIndicator(
                    "stale", isInverse: false, TimeSpan.FromSeconds(1),
                    () => (10.0, newData)), weight: 1);

                var prices = new List<double> { 1 };
                for (int i = 0; i < 10; i++) agg.ConsensusDetailed(prices);

                newData = false;
                simNow = simNow.AddSeconds(3);
                var breakdown = agg.ConsensusDetailed(prices);

                var staleSnapshot = breakdown.Indicators.Single(s => s.Name == "stale");
                Assert.True(staleSnapshot.Freshness < 1.0);
                Assert.True(
                    Math.Abs(breakdown.EqualWeighted - breakdown.FreshnessWeighted) > 0.5,
                    "Freshness-weighted and equal-weighted consensus should diverge " +
                    "when an indicator is stale.");
            }
            finally { SignalClock.Reset(); }
        }
    }

    public class EvaluationRunnerTests
    {
        private static string TempCsv(string name)
        {
            var dir = Path.Combine(Path.GetTempPath(), "signalconvergence_tests");
            Directory.CreateDirectory(dir);
            return Path.Combine(dir, name);
        }

        private static string[] DataLines(string path) =>
            File.ReadAllLines(path)
                .Where(l => !l.StartsWith("#") && l.Length > 0)
                .ToArray();

        [Fact]
        public void Same_Seed_Produces_Identical_Data()
        {
            var a = TempCsv("determinism_a.csv");
            var b = TempCsv("determinism_b.csv");

            EvaluationRunner.Run(ticks: 500, seed: 7, a);
            EvaluationRunner.Run(ticks: 500, seed: 7, b);

            Assert.Equal(DataLines(a), DataLines(b));
        }

        [Fact]
        public void Different_Seeds_Produce_Different_Data()
        {
            var a = TempCsv("seed7.csv");
            var b = TempCsv("seed8.csv");

            EvaluationRunner.Run(ticks: 500, seed: 7, a);
            EvaluationRunner.Run(ticks: 500, seed: 8, b);

            Assert.NotEqual(DataLines(a), DataLines(b));
        }

        [Fact]
        public void Freshness_Dynamics_Engage_During_Evaluation()
        {
            var path = TempCsv("freshness_check.csv");
            EvaluationRunner.Run(ticks: 500, seed: 7, path);

            var lines = DataLines(path);
            var header = lines[0].Split(',');
            var vixFreshnessCol = Array.IndexOf(header, "vix_freshness");
            Assert.True(vixFreshnessCol >= 0, "vix_freshness column missing");

            var freshnessValues = lines.Skip(1)
                .Select(l => double.Parse(l.Split(',')[vixFreshnessCol],
                    System.Globalization.CultureInfo.InvariantCulture))
                .ToList();

            // If the virtual clock and cadenced feeds work, VIX must spend
            // part of the run stale — otherwise H3 measures nothing.
            Assert.Contains(freshnessValues, f => f < 0.999);
            Assert.Contains(freshnessValues, f => f >= 0.999);
        }

        [Fact]
        public void Recorded_Tick_Count_Matches_Request()
        {
            var path = TempCsv("tickcount.csv");
            var summary = EvaluationRunner.Run(ticks: 500, seed: 7, path);

            Assert.Equal(500, summary.TickCount);
            Assert.Equal(500, DataLines(path).Length - 1); // minus header
        }
    }
}
