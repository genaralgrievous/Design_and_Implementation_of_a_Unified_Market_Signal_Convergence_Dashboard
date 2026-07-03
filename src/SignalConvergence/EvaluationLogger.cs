using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;

namespace SignalConvergence.Evaluation
{
    /// <summary>
    /// One captured aggregation cycle. The indicator dictionary is keyed by
    /// short CSV-safe keys (rsi, macd, bb, mom, vix, pe, adv) rather than
    /// display names so the column headers match what the Python analysis
    /// pipeline expects.
    /// </summary>
    public record TickRecord(
        long Tick,
        DateTime Timestamp,
        double Price,
        string Regime,
        IReadOnlyDictionary<string, IndicatorMeasurement> Indicators,
        double ConsensusFreshnessWeighted,
        double ConsensusEqualWeighted);

    public record IndicatorMeasurement(double Raw, double Normalized, double Freshness);

    /// <summary>
    /// Captures per-tick measurements during an aggregator run for offline
    /// statistical analysis. Produces the empirical data that supports or
    /// falsifies hypotheses H1 (normalization effectiveness) and H3
    /// (composition stability) in the thesis evaluation chapter.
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
                indicators,
                consensusFreshnessWeighted,
                consensusEqualWeighted));
        }

        public EvaluationSummary ComputeSummary() => EvaluationSummary.From(_records);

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

            // Append summary as a comment block for quick inspection.
            // Invariant culture throughout — string interpolation would
            // otherwise use the OS locale (e.g. decimal commas on tr-TR).
            var summary = ComputeSummary();
            var inv = FormattableString.Invariant;
            writer.WriteLine();
            writer.WriteLine(inv($"# run_id={_runId}"));
            writer.WriteLine(inv($"# started_at={_startedAt:O}"));
            writer.WriteLine(inv($"# tick_count={_records.Count}"));
            writer.WriteLine(inv($"# duration_seconds={(DateTime.UtcNow - _startedAt).TotalSeconds:F1}"));
            writer.WriteLine(inv($"# consensus_fw_stddev={summary.ConsensusFreshnessWeightedStdDev:F4}"));
            writer.WriteLine(inv($"# consensus_ew_stddev={summary.ConsensusEqualWeightedStdDev:F4}"));
            writer.WriteLine(inv($"# h1_max_min_stddev_ratio={summary.H1MaxToMinStdDevRatio:F4}"));
            writer.WriteLine(inv($"# h3_stddev_ratio={summary.H3StdDevRatio:F4}"));
        }
    }

    /// <summary>
    /// Statistical summary of an evaluation run. The properties exposed here
    /// correspond directly to the metrics defined in the thesis evaluation
    /// chapter for testing H1 and H3. Standard deviations are sample stddev
    /// (N−1 denominator) to match the pandas default used by the Python
    /// analysis pipeline.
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

        /// <summary>EW stddev / FW stddev — a ratio of standard deviations,
        /// NOT of variances (the equivalent variance ratio is this squared).
        /// > 1.0 means freshness-weighted is MORE stable than equal-weighted.</summary>
        public double H3StdDevRatio { get; init; }

        internal static EvaluationSummary From(IReadOnlyList<TickRecord> records)
        {
            if (records.Count == 0) return new EvaluationSummary();

            var fwStdDev = StdDev(records.Select(r => r.ConsensusFreshnessWeighted).ToList());
            var ewStdDev = StdDev(records.Select(r => r.ConsensusEqualWeighted).ToList());

            var indicatorNames = records[0].Indicators.Keys.OrderBy(n => n).ToList();
            var perIndicatorStdDevs = indicatorNames.ToDictionary(
                name => name,
                name => StdDev(records.Select(r => r.Indicators[name].Normalized).ToList()));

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
                H3StdDevRatio = fwStdDev > 0 ? ewStdDev / fwStdDev : double.PositiveInfinity
            };
        }

        private static double StdDev(IReadOnlyList<double> values)
        {
            if (values.Count < 2) return 0;
            var mean = values.Average();
            var variance = values.Sum(v => (v - mean) * (v - mean)) / (values.Count - 1);
            return Math.Sqrt(variance);
        }
    }
}
