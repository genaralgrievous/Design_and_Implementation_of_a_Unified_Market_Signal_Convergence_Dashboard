using System;
using System.Collections.Generic;
using System.Linq;

namespace SignalConvergence
{
    /// <summary>
    /// Ambient clock used by all time-dependent components. Defaults to the
    /// system UTC clock. The evaluation harness substitutes a virtual clock so
    /// that cadence and staleness dynamics are reproducible and can be driven
    /// faster than real time — a wall clock would make every indicator appear
    /// permanently fresh inside a tight experimental loop.
    /// </summary>
    public static class SignalClock
    {
        public static Func<DateTime> Now { get; set; } = () => DateTime.UtcNow;

        public static void Reset() => Now = () => DateTime.UtcNow;
    }

    /// <summary>
    /// Contract for any market indicator that contributes to the consensus score.
    /// Implementers are responsible for producing a raw value from price history
    /// and declaring their semantic direction and refresh cadence.
    /// </summary>
    public interface IIndicator
    {
        /// <summary>Display name shown in the UI.</summary>
        string Name { get; }

        /// <summary>
        /// True if higher raw values indicate bearish sentiment.
        /// The aggregator inverts the normalized score for inverse indicators
        /// (e.g. VIX, P/E ratio) so all contributions point in the same direction.
        /// </summary>
        bool IsInverse { get; }

        /// <summary>
        /// Minimum interval at which this indicator's underlying data refreshes
        /// in production. RSI on tick data is 250ms; VIX from CBOE is 15s.
        /// Used by the aggregator to compute the freshness factor.
        /// </summary>
        TimeSpan Cadence { get; }

        /// <summary>Timestamp of the most recent successful Compute() call.</summary>
        DateTime LastUpdate { get; }

        /// <summary>
        /// Compute the raw indicator value from the provided price series.
        /// Implementers should update LastUpdate before returning.
        /// </summary>
        double Compute(IReadOnlyList<double> prices);

        /// <summary>
        /// True if the indicator hasn't refreshed within its declared cadence.
        /// </summary>
        bool IsStale();

        /// <summary>
        /// Multiplier (0..1) reflecting how recently the indicator updated
        /// relative to its cadence. Fresh = 1.0; fully stale = 0.2 (floor).
        /// </summary>
        double FreshnessFactor();
    }

    public abstract class IndicatorBase : IIndicator
    {
        public string Name { get; protected set; } = string.Empty;
        public bool IsInverse { get; protected set; }
        public TimeSpan Cadence { get; protected set; }
        public DateTime LastUpdate { get; protected set; } = DateTime.MinValue;

        public abstract double Compute(IReadOnlyList<double> prices);

        public bool IsStale()
        {
            if (LastUpdate == DateTime.MinValue) return true;
            return SignalClock.Now() - LastUpdate > Cadence;
        }

        public double FreshnessFactor()
        {
            if (LastUpdate == DateTime.MinValue) return 0.2;
            var elapsed = SignalClock.Now() - LastUpdate;
            if (elapsed <= Cadence) return 1.0;
            var overdueRatio = (elapsed - Cadence).TotalMilliseconds
                               / (Cadence.TotalMilliseconds * 3);
            return Math.Max(0.2, 1.0 - overdueRatio);
        }

        protected void MarkUpdated() => LastUpdate = SignalClock.Now();
    }

    public class RsiIndicator : IndicatorBase
    {
        private readonly int _period;

        public RsiIndicator(int period = 14)
        {
            _period = period;
            Name = $"RSI ({period})";
            IsInverse = false;
            Cadence = TimeSpan.FromMilliseconds(250);
        }

        public override double Compute(IReadOnlyList<double> prices)
        {
            MarkUpdated();
            if (prices.Count < _period + 1) return 50;
            double gains = 0, losses = 0;
            for (int i = prices.Count - _period; i < prices.Count; i++)
            {
                var diff = prices[i] - prices[i - 1];
                if (diff > 0) gains += diff;
                else losses -= diff;
            }
            if (losses == 0) return 100;
            var rs = (gains / _period) / (losses / _period);
            return 100 - (100 / (1 + rs));
        }
    }

    public class VixIndicator : IndicatorBase
    {
        private readonly Func<double> _vixSource;

        public VixIndicator(Func<double> vixSource)
        {
            _vixSource = vixSource;
            Name = "VIX";
            IsInverse = true;
            Cadence = TimeSpan.FromSeconds(15);
        }

        public override double Compute(IReadOnlyList<double> prices)
        {
            MarkUpdated();
            return _vixSource();
        }
    }

    public class PriceEarningsIndicator : IndicatorBase
    {
        private readonly Func<double> _peSource;

        public PriceEarningsIndicator(Func<double> peSource)
        {
            _peSource = peSource;
            Name = "P/E ratio";
            IsInverse = true;
            Cadence = TimeSpan.FromSeconds(10);
        }

        public override double Compute(IReadOnlyList<double> prices)
        {
            MarkUpdated();
            return _peSource();
        }
    }

    public class MacdIndicator : IndicatorBase
    {
        private readonly int _fast;
        private readonly int _slow;

        public MacdIndicator(int fast = 12, int slow = 26)
        {
            _fast = fast;
            _slow = slow;
            Name = $"MACD ({fast}/{slow})";
            IsInverse = false;
            Cadence = TimeSpan.FromMilliseconds(250);
        }

        public override double Compute(IReadOnlyList<double> prices)
        {
            MarkUpdated();
            if (prices.Count < _slow) return 0;
            return Ema(prices, _fast) - Ema(prices, _slow);
        }

        private static double Ema(IReadOnlyList<double> prices, int period)
        {
            var k = 2.0 / (period + 1);
            var ema = prices[0];
            for (int i = 1; i < prices.Count; i++)
                ema = prices[i] * k + ema * (1 - k);
            return ema;
        }
    }

    public class BollingerIndicator : IndicatorBase
    {
        private readonly int _period;
        private readonly double _stdDevs;

        public BollingerIndicator(int period = 20, double stdDevs = 2.0)
        {
            _period = period;
            _stdDevs = stdDevs;
            Name = $"Bollinger %B ({period})";
            IsInverse = false;
            Cadence = TimeSpan.FromMilliseconds(250);
        }

        public override double Compute(IReadOnlyList<double> prices)
        {
            MarkUpdated();
            if (prices.Count < _period) return 50;

            double sum = 0;
            for (int i = prices.Count - _period; i < prices.Count; i++)
                sum += prices[i];
            var sma = sum / _period;

            double varSum = 0;
            for (int i = prices.Count - _period; i < prices.Count; i++)
                varSum += (prices[i] - sma) * (prices[i] - sma);
            var sigma = Math.Sqrt(varSum / _period);
            if (sigma < 1e-9) return 50;

            var lower = sma - _stdDevs * sigma;
            var upper = sma + _stdDevs * sigma;
            return (prices[^1] - lower) / (upper - lower) * 100;
        }
    }

    public class MomentumIndicator : IndicatorBase
    {
        private readonly int _lookback;

        public MomentumIndicator(int lookback = 10)
        {
            _lookback = lookback;
            Name = $"Momentum ({lookback})";
            IsInverse = false;
            Cadence = TimeSpan.FromMilliseconds(250);
        }

        public override double Compute(IReadOnlyList<double> prices)
        {
            MarkUpdated();
            if (prices.Count < _lookback + 1) return 0;
            var past = prices[prices.Count - 1 - _lookback];
            if (Math.Abs(past) < 1e-9) return 0;
            return (prices[^1] / past - 1) * 100;
        }
    }

    /// <summary>
    /// External-feed indicator that models realistic data-arrival behavior:
    /// the feed delivers a new observation only at its own (possibly jittered)
    /// cadence. Between arrivals the indicator serves the cached value WITHOUT
    /// refreshing LastUpdate, so FreshnessFactor decays exactly as it would for
    /// a production feed that has gone quiet. The feed returns (value, isNew);
    /// isNew=false means "no new observation since the last poll".
    /// </summary>
    public class CadencedFeedIndicator : IndicatorBase
    {
        private readonly Func<(double Value, bool IsNew)> _feed;
        private double _cached;

        public CadencedFeedIndicator(
            string name, bool isInverse, TimeSpan cadence,
            Func<(double Value, bool IsNew)> feed, double initialValue = 0)
        {
            Name = name;
            IsInverse = isInverse;
            Cadence = cadence;
            _feed = feed;
            _cached = initialValue;
        }

        public override double Compute(IReadOnlyList<double> prices)
        {
            var (value, isNew) = _feed();
            if (isNew)
            {
                _cached = value;
                MarkUpdated();
            }
            return _cached;
        }
    }

    public class RollingMinMaxNormalizer
    {
        private readonly int _window;
        private readonly Queue<double> _history = new();

        public RollingMinMaxNormalizer(int window = 50) => _window = window;

        public double Normalize(double value)
        {
            _history.Enqueue(value);
            while (_history.Count > _window) _history.Dequeue();
            var min = _history.Min();
            var max = _history.Max();
            if (max - min < 1e-9) return 50;
            return ((value - min) / (max - min)) * 100;
        }
    }

    /// <summary>Per-indicator decomposition of a single aggregation pass.</summary>
    public record IndicatorSnapshot(
        string Name, double Raw, double Normalized, double Freshness, double Weight);

    /// <summary>
    /// Result of one aggregation pass: the per-indicator breakdown plus the
    /// consensus under both weighting configurations. Both scores derive from
    /// the same Compute/Normalize pass, so the paired comparison used for H3
    /// is guaranteed to see identical inputs in both configurations.
    /// </summary>
    public record ConsensusBreakdown(
        IReadOnlyList<IndicatorSnapshot> Indicators,
        double FreshnessWeighted,
        double EqualWeighted);

    public class SignalAggregator
    {
        private readonly List<IIndicator> _indicators = new();
        private readonly Dictionary<string, double> _weights = new();
        private readonly Dictionary<string, RollingMinMaxNormalizer> _normalizers = new();

        public void Register(IIndicator indicator, double weight = 1.0)
        {
            _indicators.Add(indicator);
            _weights[indicator.Name] = weight;
            _normalizers[indicator.Name] = new RollingMinMaxNormalizer();
        }

        public void SetWeight(string name, double weight)
        {
            if (_weights.ContainsKey(name)) _weights[name] = weight;
        }

        public double Consensus(IReadOnlyList<double> prices)
            => ConsensusDetailed(prices).FreshnessWeighted;

        /// <summary>
        /// Full aggregation pass exposing the per-indicator decomposition.
        /// "Equal-weighted" keeps the configured indicator weights but forces
        /// every freshness factor to 1.0 — the baseline configuration against
        /// which freshness-weighted composition is compared (H3).
        /// </summary>
        public ConsensusBreakdown ConsensusDetailed(IReadOnlyList<double> prices)
        {
            var snapshots = new List<IndicatorSnapshot>(_indicators.Count);
            double fwSum = 0, fwWeight = 0;
            double ewSum = 0, ewWeight = 0;

            foreach (var ind in _indicators)
            {
                var raw = ind.Compute(prices);
                var normalized = _normalizers[ind.Name].Normalize(raw);
                if (ind.IsInverse) normalized = 100 - normalized;

                var freshness = ind.FreshnessFactor();
                var weight = _weights[ind.Name];

                fwSum += normalized * weight * freshness;
                fwWeight += weight * freshness;
                ewSum += normalized * weight;
                ewWeight += weight;

                snapshots.Add(new IndicatorSnapshot(
                    ind.Name, raw, normalized, freshness, weight));
            }

            return new ConsensusBreakdown(
                snapshots,
                fwWeight > 0 ? fwSum / fwWeight : 50,
                ewWeight > 0 ? ewSum / ewWeight : 50);
        }

        public IEnumerable<(string Name, bool IsStale, double Freshness)> StalenessReport()
            => _indicators.Select(i => (i.Name, i.IsStale(), i.FreshnessFactor()));
    }
}
