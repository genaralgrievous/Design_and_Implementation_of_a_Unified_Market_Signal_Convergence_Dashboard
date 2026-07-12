using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Text.Json;

namespace SignalConvergence.Evaluation
{
    /// <summary>
    /// The pre-registered evaluation protocol — thresholds committed in
    /// writing before any experiment was run (README "Three falsifiable
    /// hypotheses"; thesis Section 4.1). Defined in the apparatus itself so
    /// every run artifact carries the protocol it was generated under: the
    /// Python analysis cross-checks its own constants against each run's
    /// sidecar and fails loudly on any mismatch, so the goalposts cannot
    /// silently move after the data has been seen (look-ahead guard).
    /// </summary>
    public static class PreRegisteredProtocol
    {
        /// <summary>H1 supported if max/min per-indicator normalized stddev ratio is below this.</summary>
        public const double H1MaxToMinStdDevRatioThreshold = 3.0;

        /// <summary>H3 supported if median EW/FW consensus stddev ratio exceeds this
        /// (a ratio of standard deviations, not variances).</summary>
        public const double H3StdDevRatioThreshold = 1.05;

        /// <summary>Minimum independent seeds before any H1/H3 verdict may be declared.</summary>
        public const int MinRunsForVerdict = 5;

        /// <summary>H2 is structural, not statistical.</summary>
        public const string H2Criterion =
            "empty git diff on the aggregation engine (SignalConvergence.cs) "
            + "after registering a novel indicator at the composition root";
    }

    /// <summary>
    /// Machine-readable identity of one evaluation run, emitted as a
    /// .meta.json sidecar beside the CSV so downstream analysis gets run
    /// parameters and the pre-registered protocol from the artifact itself
    /// rather than from comment-trailer parsing or hardcoded assumptions.
    /// </summary>
    public sealed record RunManifest(
        int Seed,
        int RecordedTicks,
        int WarmupTicks,
        double TickIntervalMs,
        string Variant);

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
        private readonly RunManifest? _manifest;

        private static readonly JsonSerializerOptions SidecarJson = new()
        {
            WriteIndented = true,
            PropertyNamingPolicy = JsonNamingPolicy.SnakeCaseLower,
        };

        public EvaluationLogger(string outputPath, string runId,
                                RunManifest? manifest = null)
        {
            _outputPath = outputPath;
            _runId = runId;
            _manifest = manifest;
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

            // Byte-identical to the original writer (the committed runs/ CSVs
            // are the pre-registered evidence), but allocation-conscious: one
            // reused row builder, values formatted straight into a stack
            // buffer (no intermediate strings), one large write buffer. The
            // run loop itself is never touched by I/O — everything is
            // buffered in memory during the run and written here, once.
            using var writer = new StreamWriter(_outputPath, append: false,
                new UTF8Encoding(encoderShouldEmitUTF8Identifier: false),   // no BOM, like StreamWriter's default
                bufferSize: 1 << 20);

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
            var row = new StringBuilder(256);
            foreach (var r in _records)
            {
                row.Clear();
                row.Append(r.Tick).Append(',');
                AppendInvariant(row, r.Timestamp);
                row.Append(',');
                AppendInvariant(row, r.Price, "F6");
                row.Append(',').Append(r.Regime);
                foreach (var name in indicatorNames)
                {
                    var m = r.Indicators[name];
                    row.Append(',');
                    AppendInvariant(row, m.Raw, "F6");
                    row.Append(',');
                    AppendInvariant(row, m.Normalized, "F6");
                    row.Append(',');
                    AppendInvariant(row, m.Freshness, "F4");
                }
                row.Append(',');
                AppendInvariant(row, r.ConsensusFreshnessWeighted, "F4");
                row.Append(',');
                AppendInvariant(row, r.ConsensusEqualWeighted, "F4");
                writer.WriteLine(row);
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

            if (_manifest is not null)
                WriteSidecar(summary, indicatorNames);
        }

        /// <summary>
        /// Emits the .meta.json sidecar beside the CSV: run identity, the
        /// synthetic-data parameters, the pre-registered protocol, and the
        /// harness-computed summary statistics. Additive only — the CSV
        /// itself (the pre-registered artifact format) is never altered.
        /// </summary>
        private void WriteSidecar(EvaluationSummary summary, List<string> indicatorNames)
        {
            var sidecar = new
            {
                SchemaVersion = "1.0",
                Artifact = Path.GetFileName(_outputPath),
                RunId = _runId,
                _manifest!.Seed,
                _manifest.RecordedTicks,
                _manifest.WarmupTicks,
                _manifest.TickIntervalMs,
                _manifest.Variant,
                Indicators = indicatorNames,
                StartedAtUtc = _startedAt.ToString("O", CultureInfo.InvariantCulture),
                PreRegisteredProtocol = new
                {
                    H1MaxMinStdDevRatioThreshold = PreRegisteredProtocol.H1MaxToMinStdDevRatioThreshold,
                    H3StdDevRatioThreshold = PreRegisteredProtocol.H3StdDevRatioThreshold,
                    MinRunsForVerdict = PreRegisteredProtocol.MinRunsForVerdict,
                    H2Criterion = PreRegisteredProtocol.H2Criterion,
                },
                Summary = new
                {
                    TickCount = summary.TickCount,
                    PerIndicatorNormalizedStdDev = summary.PerIndicatorContributionStdDev
                        .ToDictionary(kv => kv.Key, kv => Math.Round(kv.Value, 6)),
                    ConsensusFwStdDev = Math.Round(summary.ConsensusFreshnessWeightedStdDev, 6),
                    ConsensusEwStdDev = Math.Round(summary.ConsensusEqualWeightedStdDev, 6),
                    H1MaxMinStdDevRatio = Math.Round(summary.H1MaxToMinStdDevRatio, 6),
                    H3StdDevRatio = Math.Round(summary.H3StdDevRatio, 6),
                },
            };

            File.WriteAllText(
                Path.ChangeExtension(_outputPath, ".meta.json"),
                JsonSerializer.Serialize(sidecar, SidecarJson));
        }

        /// <summary>Format a double straight into a stack buffer — no
        /// intermediate string allocation per value.</summary>
        private static void AppendInvariant(StringBuilder sb, double value, string format)
        {
            Span<char> buf = stackalloc char[32];
            if (value.TryFormat(buf, out var written, format, CultureInfo.InvariantCulture))
                sb.Append(buf[..written]);
            else
                sb.Append(value.ToString(format, CultureInfo.InvariantCulture));
        }

        private static void AppendInvariant(StringBuilder sb, DateTime value)
        {
            Span<char> buf = stackalloc char[40];   // "O" round-trip is 28–33 chars
            if (value.TryFormat(buf, out var written, "O", CultureInfo.InvariantCulture))
                sb.Append(buf[..written]);
            else
                sb.Append(value.ToString("O", CultureInfo.InvariantCulture));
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
