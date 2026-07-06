# Chapter 2 — Background and Related Work

> Draft. Citation keys are indicated in brackets; complete the bibliography
> entries against the actual editions used before submission. All works
> referenced here are canonical and verifiable; no claim below depends on a
> specific page number.

This chapter is deliberately compact. Its job is to establish three things:
what the Strategy pattern and the Open-Closed Principle claim (2.1), what the
composed financial indicators actually measure (2.2), and how composite
scoring and data-fusion systems have approached heterogeneous inputs (2.3) —
so that Chapter 3 can derive the architecture and Chapter 4 can measure it
against those claims.

## 2.1 Design patterns and the Open-Closed Principle

The Strategy pattern was catalogued by Gamma, Helm, Johnson and Vlissides
[GoF94] as one of the original twenty-three design patterns: *define a family
of algorithms, encapsulate each one, and make them interchangeable*. The
pattern's stated consequences include the elimination of conditional logic in
the client and the ability to add new algorithm variants without modifying
the context that uses them. That second consequence is a specialization of
the **Open-Closed Principle**, formulated by Meyer [Meyer88] — software
entities should be *open for extension but closed for modification* — and
later reframed by Martin [Martin03] around abstract interfaces: the way to
add behavior to a system without changing existing code is to depend on
abstractions and extend by substitution.

Two observations from this literature shape the thesis. First, the benefits
are stated as *design arguments*, not measurements; the catalogue form of
[GoF94] offers consequences and trade-offs, not experiments. Empirical
software-engineering work on design patterns exists — most prominently the
controlled experiments of Prechelt et al. on pattern comprehension and
maintenance [Prechelt01] — but its focus is developer performance on
maintenance tasks, not machine-checkable structural properties of a running
system. Second, the Open-Closed Principle has a naturally *verifiable*
formulation in the era of ubiquitous version control: if a system was
extended and the engine's source did not change, the diff is empty. Chapter 4
uses exactly that formulation for H2. The thesis therefore does not claim
novelty for the pattern itself — it claims novelty for treating the pattern's
advertised properties as pre-registered, falsifiable hypotheses on a concrete
system.

## 2.2 Technical indicators

The seven indicator strategies implemented in Chapter 3, and the eighth added
for the H2 experiment, are standard constructions from the technical-analysis
literature; Murphy [Murphy99] provides the consolidated reference. The
primary sources are:

- **RSI** — Wilder's Relative Strength Index [Wilder78], a momentum
  oscillator bounded 0–100 by construction, computed from the ratio of
  average gains to average losses over a lookback window (14 in this thesis).
- **MACD** — Appel's Moving Average Convergence/Divergence [Appel05], the
  difference between a fast and a slow exponential moving average (12/26).
  Unlike RSI it is *unbounded*, and its magnitude scales with the price
  level — a property this thesis exploits deliberately as a source of
  dimensional heterogeneity.
- **Bollinger %B** — derived from Bollinger's volatility bands [Bollinger01]:
  the position of the current price within ±2 standard deviations around a
  20-period moving average, expressed on a 0–100-style scale.
- **Momentum / rate of change** — the percentage change of price over a fixed
  lookback; folklore-old, documented in [Murphy99].
- **Stochastic oscillator** — Lane's %K/%D construction (as presented in
  [Murphy99]): the position of the current price within the high–low range of
  a lookback window, smoothed. Chosen as the H2 novel indicator for its
  non-trivial windowed computation.
- **VIX, P/E ratio, and market breadth** stand in for the *external-feed*
  class: values that do not derive from the instrument's own price series,
  arrive on slow and irregular cadences, and — for VIX and P/E — carry
  inverse semantics (higher readings are conventionally bearish).

It bears repeating that this thesis makes no claim about the *predictive*
power of any of these indicators — a contested question that the evaluation
deliberately avoids by using synthetic data. The indicators serve as a
naturally heterogeneous input population: bounded and unbounded, fast and
slow, direct and inverse.

## 2.3 Composite scoring and data fusion

Combining many imperfect signals into one score is an old idea with parallel
traditions. In finance, composite sentiment indices — CNN's Fear & Greed
Index is the best-known popular example — average a fixed basket of
indicators after normalizing each to a common scale, which is precisely the
shape of the aggregator built here; published descriptions of such indices,
however, say little about their software architecture, extension mechanisms,
or behavior under stale inputs. In the systems literature, multisensor data
fusion (surveyed by Hall and Llinas [Hall97]) addresses the same three
heterogeneity dimensions with heavier machinery — state estimators such as
the Kalman filter maintain explicit uncertainty models and handle
asynchronous, delayed observations natively. Ensemble methods in machine
learning combine heterogeneous predictors through learned or performance-
based weights [Dietterich00].

Against these traditions, the composition mechanism studied here is
deliberately lightweight: rolling Min-Max normalization to a shared 0–100
scale, metadata-driven semantic inversion, and a multiplicative freshness
decay on the weights. The thesis's H3 result (Chapter 4) is best read in this
context: the fusion literature weights inputs by *estimated reliability*,
and reliability-weighting is usually motivated by accuracy, not smoothness.
The naive expectation that freshness-weighting would also *stabilize* the
composite — the folklore H3 encodes — is exactly the kind of borrowed
intuition that measurement can correct.

## 2.4 Position of this thesis

The gap this thesis occupies is narrow and explicit: design-pattern
literature asserts architectural virtues qualitatively (2.1); composite
indices exercise those virtues without measuring them (2.3). This thesis
builds the smallest system in which the virtues matter, pre-registers
numeric or structural criteria for three of them, and reports the outcomes —
two supported, one falsified — with the apparatus published for reproduction.

---

**Bibliography stubs** (complete before submission):

- [GoF94] E. Gamma, R. Helm, R. Johnson, J. Vlissides. *Design Patterns:
  Elements of Reusable Object-Oriented Software.* Addison-Wesley, 1994.
- [Meyer88] B. Meyer. *Object-Oriented Software Construction.* Prentice
  Hall, 1988.
- [Martin03] R. C. Martin. *Agile Software Development: Principles,
  Patterns, and Practices.* Prentice Hall, 2003.
- [Prechelt01] L. Prechelt, B. Unger, W. F. Tichy, P. Brössler, L. G. Votta.
  "A Controlled Experiment in Maintenance Comparing Design Patterns to
  Simpler Solutions." *IEEE Transactions on Software Engineering*, 27(12),
  2001.
- [Wilder78] J. W. Wilder. *New Concepts in Technical Trading Systems.*
  Trend Research, 1978.
- [Appel05] G. Appel. *Technical Analysis: Power Tools for Active
  Investors.* FT Press, 2005.
- [Bollinger01] J. Bollinger. *Bollinger on Bollinger Bands.* McGraw-Hill,
  2001.
- [Murphy99] J. J. Murphy. *Technical Analysis of the Financial Markets.*
  New York Institute of Finance, 1999.
- [Hall97] D. L. Hall, J. Llinas. "An Introduction to Multisensor Data
  Fusion." *Proceedings of the IEEE*, 85(1), 1997.
- [Dietterich00] T. G. Dietterich. "Ensemble Methods in Machine Learning."
  *Multiple Classifier Systems*, LNCS 1857, Springer, 2000.
