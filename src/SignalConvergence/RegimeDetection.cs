using System;
using System.Collections.Generic;
using System.Linq;

namespace SignalConvergence.Regime
{
    /// <summary>
    /// Minimal K-state Gaussian Hidden Markov Model with diagonal covariance,
    /// built for the regime-conditioned weighting experiment (the exploratory
    /// follow-up to the falsified H3; see docs/Progress_Plan_2026-07.md, U1).
    ///
    /// Two deliberate constraints shape the design:
    ///
    ///  • Deterministic. Initialization is quantile-based (observations ranked
    ///    by their LAST feature — put the volatility-like feature last), with
    ///    no RNG anywhere in fitting or inference, so the same observations
    ///    always produce the same parameters. This is the same reproducibility
    ///    contract the evaluation harness makes.
    ///
    ///  • Filtered-only inference. HmmFilter exposes P(state | observations up
    ///    to t) and nothing else. Smoothed probabilities — which condition on
    ///    FUTURE observations — exist only inside the offline fitting pass, so
    ///    a live weight decision cannot leak look-ahead information. This is
    ///    the mistake the regime-detection literature warns against most
    ///    explicitly.
    ///
    /// After fitting, states are relabeled in ascending order of their mean
    /// last-feature value, so index 0 is always the calmest regime and index
    /// K−1 the most turbulent.
    /// </summary>
    public sealed class GaussianHmm
    {
        /// <summary>Variances are floored here so a degenerate cluster cannot
        /// produce infinite densities (features are on percent scale, so this
        /// is far below any real observation noise).</summary>
        public const double VarianceFloor = 1e-6;

        private const double DensityFloor = 1e-300;
        private const double ConvergenceTolerance = 1e-6;

        public int StateCount { get; }
        public int FeatureCount { get; }

        /// <summary>Per-state feature means, [state][feature]. Read-only by convention.</summary>
        public double[][] Means { get; }

        /// <summary>Per-state diagonal variances, [state][feature]. Read-only by convention.</summary>
        public double[][] Variances { get; }

        /// <summary>Row-stochastic transition matrix, [from][to]. Read-only by convention.</summary>
        public double[][] Transitions { get; }

        /// <summary>Initial state distribution. Read-only by convention.</summary>
        public double[] InitialDistribution { get; }

        /// <summary>Scaled-forward log-likelihood of the training data under
        /// the final parameters (computed in the last E-step).</summary>
        public double TrainLogLikelihood { get; }

        /// <summary>EM iterations actually executed before convergence or cap.</summary>
        public int FitIterations { get; }

        private GaussianHmm(double[] pi, double[][] a, double[][] means,
            double[][] variances, double logLikelihood, int iterations)
        {
            InitialDistribution = pi;
            Transitions = a;
            Means = means;
            Variances = variances;
            StateCount = means.Length;
            FeatureCount = means[0].Length;
            TrainLogLikelihood = logLikelihood;
            FitIterations = iterations;
        }

        /// <summary>
        /// Fits the model by Baum–Welch EM with scaled forward–backward
        /// recursions. Initialization: observations are ranked by their last
        /// feature and split into K contiguous rank groups; each group's
        /// moments seed one state. Transition matrix starts sticky (0.9
        /// self-transition) reflecting regime persistence; EM refines it.
        /// </summary>
        public static GaussianHmm Fit(
            IReadOnlyList<double[]> observations, int states = 3, int maxIterations = 50)
        {
            if (states < 2)
                throw new ArgumentOutOfRangeException(nameof(states), "Need at least 2 states.");
            if (observations.Count < states * 2)
                throw new ArgumentException(
                    $"Need at least {states * 2} observations to fit {states} states.",
                    nameof(observations));

            int T = observations.Count, K = states, D = observations[0].Length;

            // ── Deterministic moment-based initialization ────────────────────
            var ranked = observations.OrderBy(o => o[D - 1]).ToArray();
            var means = new double[K][];
            var vars = new double[K][];
            for (int k = 0; k < K; k++)
            {
                int from = k * T / K, to = (k + 1) * T / K;
                means[k] = new double[D];
                vars[k] = new double[D];
                for (int t = from; t < to; t++)
                    for (int d = 0; d < D; d++)
                        means[k][d] += ranked[t][d];
                for (int d = 0; d < D; d++) means[k][d] /= to - from;
                for (int t = from; t < to; t++)
                    for (int d = 0; d < D; d++)
                    {
                        var diff = ranked[t][d] - means[k][d];
                        vars[k][d] += diff * diff;
                    }
                for (int d = 0; d < D; d++)
                    vars[k][d] = Math.Max(VarianceFloor, vars[k][d] / (to - from));
            }

            var pi = Enumerable.Repeat(1.0 / K, K).ToArray();
            var a = new double[K][];
            for (int i = 0; i < K; i++)
            {
                a[i] = new double[K];
                for (int j = 0; j < K; j++)
                    a[i][j] = i == j ? 0.9 : 0.1 / (K - 1);
            }

            // ── Baum–Welch EM ────────────────────────────────────────────────
            var b = new double[T][];        // emission densities per tick/state
            var alpha = new double[T][];    // scaled forward
            var beta = new double[T][];     // scaled backward
            var gamma = new double[T][];    // state posteriors
            var scale = new double[T];
            for (int t = 0; t < T; t++)
            {
                b[t] = new double[K]; alpha[t] = new double[K];
                beta[t] = new double[K]; gamma[t] = new double[K];
            }

            double logLikelihood = double.NegativeInfinity;
            double previous = double.NegativeInfinity;
            int iteration = 0;

            while (iteration < maxIterations)
            {
                iteration++;

                for (int t = 0; t < T; t++)
                    for (int k = 0; k < K; k++)
                        b[t][k] = Math.Max(DensityFloor,
                            DiagonalGaussianDensity(observations[t], means[k], vars[k]));

                // Forward pass (scaled), accumulating the log-likelihood.
                logLikelihood = 0;
                for (int k = 0; k < K; k++) alpha[0][k] = pi[k] * b[0][k];
                logLikelihood += NormalizeInPlace(alpha[0], out scale[0]);
                for (int t = 1; t < T; t++)
                {
                    for (int j = 0; j < K; j++)
                    {
                        double s = 0;
                        for (int i = 0; i < K; i++) s += alpha[t - 1][i] * a[i][j];
                        alpha[t][j] = s * b[t][j];
                    }
                    logLikelihood += NormalizeInPlace(alpha[t], out scale[t]);
                }

                // Backward pass, scaled with the forward pass's factors.
                for (int k = 0; k < K; k++) beta[T - 1][k] = 1.0;
                for (int t = T - 2; t >= 0; t--)
                    for (int i = 0; i < K; i++)
                    {
                        double s = 0;
                        for (int j = 0; j < K; j++)
                            s += a[i][j] * b[t + 1][j] * beta[t + 1][j];
                        beta[t][i] = s / scale[t + 1];
                    }

                // State posteriors.
                for (int t = 0; t < T; t++)
                {
                    for (int k = 0; k < K; k++) gamma[t][k] = alpha[t][k] * beta[t][k];
                    NormalizeInPlace(gamma[t], out _);
                }

                // M-step: transitions from pairwise posteriors, emissions from
                // posterior-weighted moments.
                for (int i = 0; i < K; i++)
                {
                    double occupancy = 0;
                    for (int t = 0; t < T - 1; t++) occupancy += gamma[t][i];
                    for (int j = 0; j < K; j++)
                    {
                        double flow = 0;
                        for (int t = 0; t < T - 1; t++)
                            flow += alpha[t][i] * a[i][j] * b[t + 1][j] * beta[t + 1][j]
                                    / scale[t + 1];
                        a[i][j] = occupancy > 0 ? flow / occupancy : 1.0 / K;
                    }
                    NormalizeInPlace(a[i], out _);
                }

                for (int k = 0; k < K; k++)
                {
                    double weight = 0;
                    for (int t = 0; t < T; t++) weight += gamma[t][k];
                    if (weight <= 0) continue;   // dead state: keep previous params

                    for (int d = 0; d < D; d++)
                    {
                        double m = 0;
                        for (int t = 0; t < T; t++) m += gamma[t][k] * observations[t][d];
                        means[k][d] = m / weight;
                    }
                    for (int d = 0; d < D; d++)
                    {
                        double v = 0;
                        for (int t = 0; t < T; t++)
                        {
                            var diff = observations[t][d] - means[k][d];
                            v += gamma[t][k] * diff * diff;
                        }
                        vars[k][d] = Math.Max(VarianceFloor, v / weight);
                    }
                }

                pi = (double[])gamma[0].Clone();

                if (Math.Abs(logLikelihood - previous)
                    < ConvergenceTolerance * (1 + Math.Abs(logLikelihood)))
                    break;
                previous = logLikelihood;
            }

            // ── Relabel states in ascending mean-volatility order ────────────
            var order = Enumerable.Range(0, K)
                .OrderBy(k => means[k][D - 1]).ToArray();
            var rMeans = order.Select(k => means[k]).ToArray();
            var rVars = order.Select(k => vars[k]).ToArray();
            var rPi = order.Select(k => pi[k]).ToArray();
            var rA = new double[K][];
            for (int i = 0; i < K; i++)
            {
                rA[i] = new double[K];
                for (int j = 0; j < K; j++)
                    rA[i][j] = a[order[i]][order[j]];
            }

            return new GaussianHmm(rPi, rA, rMeans, rVars, logLikelihood, iteration);
        }

        /// <summary>New online filter over this model. State indices follow
        /// the fitted ordering: 0 = calmest, StateCount−1 = most turbulent.</summary>
        public HmmFilter CreateFilter() => new(this);

        internal double EmissionDensity(int state, double[] features)
            => Math.Max(DensityFloor,
                DiagonalGaussianDensity(features, Means[state], Variances[state]));

        private static double DiagonalGaussianDensity(
            double[] x, double[] mean, double[] variance)
        {
            double logDensity = 0;
            for (int d = 0; d < x.Length; d++)
            {
                var diff = x[d] - mean[d];
                logDensity += -0.5 * (Math.Log(2 * Math.PI * variance[d])
                                      + diff * diff / variance[d]);
            }
            return Math.Exp(logDensity);
        }

        /// <summary>Normalizes a vector to sum 1 in place; falls back to
        /// uniform when the mass underflowed to zero. Returns log of the
        /// pre-normalization sum (the scaled-forward log-likelihood term).</summary>
        private static double NormalizeInPlace(double[] v, out double sum)
        {
            sum = 0;
            for (int k = 0; k < v.Length; k++) sum += v[k];
            if (sum <= 0)
            {
                for (int k = 0; k < v.Length; k++) v[k] = 1.0 / v.Length;
                sum = DensityFloor;
            }
            else
            {
                for (int k = 0; k < v.Length; k++) v[k] /= sum;
            }
            return Math.Log(sum);
        }
    }

    /// <summary>
    /// Online filtered inference over a fitted GaussianHmm: each Observe(x)
    /// advances the belief by one predict–update step and returns
    /// P(state | all observations so far). Strictly causal by construction —
    /// there is no API that looks at an observation before it is passed in.
    /// </summary>
    public sealed class HmmFilter
    {
        private readonly GaussianHmm _model;
        private double[]? _belief;

        internal HmmFilter(GaussianHmm model) => _model = model;

        /// <summary>Filtered state distribution after incorporating
        /// <paramref name="features"/>. The returned array is a copy.</summary>
        public double[] Observe(double[] features)
        {
            if (features.Length != _model.FeatureCount)
                throw new ArgumentException(
                    $"Expected {_model.FeatureCount} features, got {features.Length}.",
                    nameof(features));

            int k = _model.StateCount;
            var next = new double[k];
            for (int j = 0; j < k; j++)
            {
                double prior = 0;
                if (_belief is null)
                {
                    prior = _model.InitialDistribution[j];
                }
                else
                {
                    for (int i = 0; i < k; i++)
                        prior += _belief[i] * _model.Transitions[i][j];
                }
                next[j] = prior * _model.EmissionDensity(j, features);
            }

            double sum = next.Sum();
            if (sum <= 0)
                for (int j = 0; j < k; j++) next[j] = 1.0 / k;
            else
                for (int j = 0; j < k; j++) next[j] /= sum;

            _belief = next;
            return (double[])next.Clone();
        }
    }

    /// <summary>
    /// Turns a raw price stream into the HMM observation vector the regime
    /// literature recommends as the minimum: percent log return and rolling
    /// sample standard deviation of returns (realized volatility proxy).
    /// The volatility feature is deliberately LAST — GaussianHmm ranks its
    /// initialization and its state ordering by the last feature.
    /// Returns null until one price plus a full return window have been seen.
    /// </summary>
    public sealed class RegimeFeatureExtractor
    {
        public const int DefaultWindow = 20;

        private readonly int _window;
        private readonly Queue<double> _returns = new();
        private double? _previousPrice;

        public RegimeFeatureExtractor(int window = DefaultWindow)
        {
            if (window < 2)
                throw new ArgumentOutOfRangeException(nameof(window));
            _window = window;
        }

        public double[]? OnPrice(double price)
        {
            if (_previousPrice is null)
            {
                _previousPrice = price;
                return null;
            }

            var r = Math.Log(price / _previousPrice.Value) * 100;   // percent log return
            _previousPrice = price;
            _returns.Enqueue(r);
            while (_returns.Count > _window) _returns.Dequeue();
            if (_returns.Count < _window) return null;

            var mean = _returns.Average();
            var variance = _returns.Sum(x => (x - mean) * (x - mean)) / (_returns.Count - 1);
            return new[] { r, Math.Sqrt(variance) };
        }
    }

    /// <summary>
    /// Maps a filtered regime distribution to indicator weights and applies
    /// them through SignalAggregator's public SetWeight — the aggregation
    /// engine itself is never modified (the same Open-Closed seam the H2
    /// experiment demonstrated, exercised here for behavior rather than for
    /// a new indicator type). Blending is probability-weighted: with each
    /// per-state row summing to the same total, the blended weights preserve
    /// that total for any probability vector.
    /// </summary>
    public sealed class RegimeWeightPolicy
    {
        private readonly string[] _indicatorNames;
        private readonly double[][] _stateWeights;   // [state][indicator]

        public RegimeWeightPolicy(string[] indicatorNames, double[][] stateWeights)
        {
            if (stateWeights.Any(row => row.Length != indicatorNames.Length))
                throw new ArgumentException(
                    "Every state row must have one weight per indicator.",
                    nameof(stateWeights));
            _indicatorNames = indicatorNames;
            _stateWeights = stateWeights;
        }

        public IReadOnlyList<string> IndicatorNames => _indicatorNames;

        public double[] Blend(IReadOnlyList<double> stateProbabilities)
        {
            if (stateProbabilities.Count != _stateWeights.Length)
                throw new ArgumentException(
                    $"Expected {_stateWeights.Length} state probabilities, "
                    + $"got {stateProbabilities.Count}.", nameof(stateProbabilities));

            var blended = new double[_indicatorNames.Length];
            for (int s = 0; s < _stateWeights.Length; s++)
                for (int i = 0; i < blended.Length; i++)
                    blended[i] += stateProbabilities[s] * _stateWeights[s][i];
            return blended;
        }

        public void Apply(SignalAggregator aggregator, IReadOnlyList<double> stateProbabilities)
        {
            var blended = Blend(stateProbabilities);
            for (int i = 0; i < _indicatorNames.Length; i++)
                aggregator.SetWeight(_indicatorNames[i], blended[i]);
        }
    }
}
