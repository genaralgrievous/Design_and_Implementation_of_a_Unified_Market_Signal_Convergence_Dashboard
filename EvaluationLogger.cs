using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Threading;

namespace SignalConvergence.Evaluation
{
    /// <summary>
    /// Captures per-tick measurements during an aggregator run for offline
    /// statistical analysis. Designed to produce the empirical data that
    /// supports or falsifies hypotheses H1 (normalization effectiveness)
    /// and H3 (composition stability) in the thesis evaluation chapter.
    ///
    /// Logging is intentionally synchronous and writes only on Dispose to
    /// keep the runtime overhead negligible during the experimental run.
    /// </summary>
    public class EvaluationLogger : IDisposable
    {
        private readonly string _outputPath;
        private readonly List<TickRecord> _records = new();
        private readonly DateTime _startedAt = DateTime.UtcNow;
        private readonly string _runId;

        public EvaluationLogger(string outputPath, string runId)
        {
            _outputPath = outputPath;
            _runId = runId;
        }

        public void Record(
            long tickIndex,
            DateTime timestamp,
            double price,
            string regime,
            IReadOnlyDictionary<string, IndicatorMeasurement> indicators,
            double consensusFreshnessWeighted,
            double consensusEqualWeighted)
        {
            _records.Add(new TickRecord(
                tickIndex, timestamp, price, regime,
                indicators.ToDictionary(kv => kv.Key, kv => kv.Value),
                consensusFreshnessWeighted,
                consensusEqualWeighted));
        }

        public EvaluationSummary ComputeSummary()
        {
            return EvaluationSummary.From(_records);
        }

        /// <summary>
        /// Writes the captured data as a CSV file suitable for statistical
        /// analysis in Python, R, or Excel. Schema is documented in the
        /// thesis evaluation chapter, Section 4.1.
        /// </summary>
        public void Dispose()
        {
            if (_records.Count == 0) return;

            using var writer = new StreamWriter(_outputPath);
            var culture = CultureInfo.InvariantCulture;

            // Header
            var indicatorNames = _records[0].Indicators.Keys.OrderBy(n => n).ToList();
            var header = new List<string> { "tick", "timestamp_utc", "price", "regime" };
            foreach (var name in indicatorNames)
            {
                header.Add($"{name}_raw");
                header.Add($"{name}_normalized");
                header.Add($"{name}_freshness");
            }
            header.Add("consensus_freshness_weighted");
            header.Add("consensus_equal_weighted");
            writer.WriteLine(string.Join(",", header));

            // Rows
            foreach (var r in _records)
            {
                var row = new List<string>
                {
                    r.Tick.ToString(culture),
                    r.Timestamp.ToString("O", culture),
                    r.Price.ToString("F6", culture),
                    r.Regime
                };
                foreach (var name in indicatorNames)
                {
                    var m = r.Indicators[name];
                    row.Add(m.Raw.ToString("F6", culture));
                    row.Add(m.Normalized.ToString("F6", culture));
                    row.Add(m.Freshness.ToString("F4", culture));
                }
                row.Add(r.ConsensusFreshnessWeighted.ToString("F4", culture));
                row.Add(r.ConsensusEqualWeighted.ToString("F4", culture));
                writer.WriteLine(string.Join(",", row));
            }

            // Append summary as a comment block for quick inspection
            var summary = ComputeSummary();
            writer.WriteLine();
            writer.WriteLine($"# run_id={_runId}");
            writer.WriteLine($"# started_at={_startedAt:O}");
            writer.WriteLine($"# tick_count={_records.Count}");
            writer.WriteLine($"# duration_seconds={(DateTime.UtcNow - _startedAt).TotalSeconds:F1}");
            writer.WriteLine($"# consensus_fw_stddev={summary.ConsensusFreshnessWeightedStdDev:F4}");
            writer.WriteLine($"# consensus_ew_stddev={summary.ConsensusEqualWeightedStdDev:F4}");
            writer.WriteLine($"# h3_variance_ratio={summary.H3VarianceRatio:F4}");
        }

        private record TickRecord(
            long Tick,
            DateTime Timestamp,
            double Price,
            string Regime,
            Dictionary<string, IndicatorMeasurement> Indicators,
            double ConsensusFreshnessWeighted,
            double ConsensusEqualWeighted);
    }

    public record IndicatorMeasurement(double Raw, double Normalized, double Freshness);

    /// <summary>
    /// Statistical summary of an evaluation run. The properties exposed here
    /// correspond directly to the metrics defined in the thesis evaluation
    /// chapter for testing H1 and H3.
    /// </summary>
    public class EvaluationSummary
    {
        public int TickCount { get; init; }

        // H1 — normalization effectiveness
        public Dictionary<string, double> PerIndicatorContributionStdDev { get; init; } = new();
        public double H1MaxToMinStdDevRatio { get; init; }

        // H3 — composition stability
        public double ConsensusFreshnessWeightedStdDev { get; init; }
        public double ConsensusEqualWeightedStdDev { get; init; }
        public double H3VarianceRatio { get; init; }
            // > 1.0 means freshness-weighted is MORE stable than equal-weighted

        internal static EvaluationSummary From(IReadOnlyList<dynamic> records)
        {
            if (records.Count == 0) return new EvaluationSummary();

            var fwScores = records.Select(r => (double)r.ConsensusFreshnessWeighted).ToList();
            var ewScores = records.Select(r => (double)r.ConsensusEqualWeighted).ToList();
            var fwStdDev = StdDev(fwScores);
            var ewStdDev = StdDev(ewScores);

            var indicatorNames = ((Dictionary<string, IndicatorMeasurement>)records[0].Indicators)
                .Keys.OrderBy(n => n).ToList();

            var perIndicatorStdDevs = indicatorNames.ToDictionary(
                name => name,
                name => StdDev(records.Select(r =>
                    (double)((Dictionary<string, IndicatorMeasurement>)r.Indicators)[name].Normalized)
                    .ToList()));

            var maxStd = perIndicatorStdDevs.Values.Max();
            var minStd = perIndicatorStdDevs.Values.Min();
            var ratio = minStd > 0 ? maxStd / minStd : double.PositiveInfinity;

            return new EvaluationSummary
            {
                TickCount = records.Count,
                PerIndicatorContributionStdDev = perIndicatorStdDevs,
                H1MaxToMinStdDevRatio = ratio,
                ConsensusFreshnessWeightedStdDev = fwStdDev,
                ConsensusEqualWeightedStdDev = ewStdDev,
                H3VarianceRatio = fwStdDev > 0 ? ewStdDev / fwStdDev : double.PositiveInfinity
            };
        }

        private static double StdDev(IReadOnlyList<double> values)
        {
            if (values.Count < 2) return 0;
            var mean = values.Average();
            var variance = values.Sum(v => (v - mean) * (v - mean)) / values.Count;
            return Math.Sqrt(variance);
        }
    }

    /// <summary>
    /// Drives a paired-comparison experiment: runs the aggregator over
    /// identical synthetic input in two configurations (freshness-weighted
    /// and equal-weighted) and logs both consensus series for offline analysis.
    /// This is the experimental apparatus for H3.
    /// </summary>
    public class PairedComparisonExperiment
    {
        private readonly SignalAggregator _freshnessWeighted;
        private readonly SignalAggregator _equalWeighted;
        private readonly Func<long, (double price, string regime)> _tickGenerator;
        private readonly long _tickCount;

        public PairedComparisonExperiment(
            SignalAggregator freshnessWeighted,
            SignalAggregator equalWeighted,
            Func<long, (double, string)> tickGenerator,
            long tickCount)
        {
            _freshnessWeighted = freshnessWeighted;
            _equalWeighted = equalWeighted;
            _tickGenerator = tickGenerator;
            _tickCount = tickCount;
        }

        public void Run(EvaluationLogger logger)
        {
            var prices = new List<double>();
            for (long t = 0; t < _tickCount; t++)
            {
                var (price, regime) = _tickGenerator(t);
                prices.Add(price);
                if (prices.Count > 200) prices.RemoveAt(0);
                if (prices.Count < 30) continue;

                var fwScore = _freshnessWeighted.Consensus(prices);
                var ewScore = _equalWeighted.Consensus(prices);

                // Indicator measurements come from the freshness-weighted
                // aggregator since both have identical raw inputs.
                var report = _freshnessWeighted.StalenessReport()
                    .ToDictionary(
                        r => r.Name,
                        r => new IndicatorMeasurement(0, 0, r.Freshness));

                logger.Record(t, DateTime.UtcNow, price, regime, report, fwScore, ewScore);
            }
        }
    }
}
