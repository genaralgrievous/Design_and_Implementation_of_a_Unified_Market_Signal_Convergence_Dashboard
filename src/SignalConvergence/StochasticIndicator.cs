using System;
using System.Collections.Generic;

namespace SignalConvergence
{
    /// <summary>
    /// Stochastic Oscillator — the novel indicator added for the H2
    /// extensibility experiment (thesis Section 4.3).
    ///
    /// This file was created AFTER the pre-registered baseline commit and is
    /// deliberately a NEW file: the Open-Closed Principle claim is that the
    /// system extends through addition, not modification. The H2 evidence is
    /// the git diff of SignalConvergence.cs (which contains SignalAggregator)
    /// across the experiment — it must be empty.
    ///
    /// Math: the close-price variant of the Fast Stochastic. For a lookback
    /// window of N observations,
    ///     %K(t) = (close(t) − min(N)) / (max(N) − min(N)) × 100
    /// and the reported value is the %D smoothing — the arithmetic mean of
    /// the last S values of %K (Lane's standard S = 3). Values near 100 mean
    /// price sits at the top of its recent range (overbought pressure),
    /// near 0 at the bottom.
    /// </summary>
    public class StochasticIndicator : IndicatorBase
    {
        private readonly int _period;
        private readonly int _smoothing;

        public StochasticIndicator(int period = 14, int smoothing = 3)
        {
            _period = period;
            _smoothing = smoothing;
            Name = $"Stochastic ({period}/{smoothing})";
            IsInverse = false;
            Cadence = TimeSpan.FromMilliseconds(250);
        }

        public override double Compute(IReadOnlyList<double> prices)
        {
            MarkUpdated();
            if (prices.Count < _period + _smoothing - 1) return 50;

            double sum = 0;
            for (int s = 0; s < _smoothing; s++)
                sum += PercentK(prices, prices.Count - 1 - s);
            return sum / _smoothing;
        }

        private double PercentK(IReadOnlyList<double> prices, int endIndex)
        {
            double lo = double.MaxValue, hi = double.MinValue;
            for (int i = endIndex - _period + 1; i <= endIndex; i++)
            {
                if (prices[i] < lo) lo = prices[i];
                if (prices[i] > hi) hi = prices[i];
            }
            if (hi - lo < 1e-9) return 50;
            return (prices[endIndex] - lo) / (hi - lo) * 100;
        }
    }
}
