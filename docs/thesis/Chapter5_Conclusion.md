# Chapter 5 — Conclusion

> Draft.

## 5.1 Answer to the research question

The thesis asked to what extent the Strategy design pattern, combined with
dimensional normalisation and freshness-aware weighting, can compose market
indicators from heterogeneous unit spaces into an aggregation architecture
that is measurably **stable**, **extensible**, and **testable**. After
building the system and its measurement apparatus, the answer is precise
rather than rhetorical:

**Extensible — yes, and the evidence is structural.** A novel indicator type
(the Stochastic oscillator) was added to a frozen system: one new file, two
registration lines at the composition roots, and a byte-identical aggregation
engine — the git diff of the engine source across the exercise is empty
(H2, Section 4.3). The eighth indicator flowed through normalization,
freshness weighting, logging, analysis, and the live dashboard, all written
before it existed.

**Testable — yes, demonstrated rather than hypothesized.** The strategy seam
is the test seam: 38 unit tests exercise indicator mathematics, normalization
edge cases, clock-controlled freshness decay, and composition behavior with
fake indicators, with no network and no real time. The same seam supports the
evaluation harness itself — the entire empirical chapter reproduces from two
commands and five fixed seeds.

**Stable — no, and this is the thesis's most instructive result.** The
pre-registered H3 claim — that freshness-weighted composition yields a less
variable consensus than equal weighting — was falsified consistently across
all five seeds (median EW/FW stddev ratio 0.953 against a threshold of 1.05;
Section 4.4). The mechanism is now understood: a stale indicator contributes
a frozen value that damps the composite, so down-weighting staleness trades
smoothness *for* responsiveness. Normalization, by contrast, did deliver its
promised property: a 97-fold disparity in raw scales compressed to a 1.65
ratio of contribution variability (H1, threshold 3.0).

In sum: the pattern-based architecture composes heterogeneous inputs
correctly, extends without modification, and tests in isolation — and one of
the three folklore virtues attached to its weighting extension did not
survive contact with measurement.

## 5.2 Implications beyond the case study

Three observations generalize past market indicators:

1. **Design-pattern claims can be pre-registered and measured.** The
   Open-Closed Principle, usually argued from diagrams, has a mechanical
   formulation in version control (an empty diff under extension) that any
   thesis or code review can adopt. The cost of the measurement was one
   frozen commit and one deliberate exercise.
2. **Borrowed intuitions deserve hypotheses, not assumptions.** "Down-weight
   stale data and the output steadies" sounds self-evident; it encodes a
   confusion between reliability and stability that five seeded runs
   dismantled. Any system that composes asynchronous inputs — telemetry
   scoring, sensor fusion, observability health indices — faces the same
   trade-off, and would do well to name which side of it they want.
3. **The measurement architecture is the readability architecture.** The
   same decomposition that fills the evaluation CSVs (raw value, normalized
   contribution, freshness, weight, per indicator, per cycle) drives a live
   dashboard on which a non-specialist can watch seven incompatible inputs
   become one legible score. Instrumentation designed for hypotheses turned
   out to be the system's best explanation of itself.

## 5.3 Future work

- **A responsiveness metric for freshness weighting.** H3's falsification
  motivates the right follow-up: measure consensus lag after regime
  transitions under both weighting configurations. The metric must be
  pre-registered before the runs, as the stability metric was.
- **Arrival-based normalization windows.** Sizing the rolling window in feed
  arrivals rather than ticks would remove the degenerate flat-at-50 behavior
  observed for slow feeds (Sections 4.2, 3.7).
- **Historical-data replay.** A replay adapter behind `IDataSource` would
  extend external validity beyond synthetic regimes while preserving
  reproducibility (a recorded stream is as replayable as a seed).
- **Independent replication of H2.** The extension exercise performed by a
  developer unfamiliar with the codebase would measure the architecture's
  extension surface as experienced, not as designed.
- **Adaptive weights.** Static configuration weights are the obvious next
  seam: performance-based or regime-conditional weighting, evaluated against
  the same apparatus.

## 5.4 Closing remark

The version of this thesis that merely *demonstrated* a working dashboard
would have answered "I built a thing that works." The version defended here
answers a harder question: which of the architecture's promised properties
survive measurement, and what exactly did the one that failed teach us. The
apparatus — virtual clock, seeded regimes, paired configurations, frozen
baselines — outlived every individual result it produced, which is perhaps
the most honest definition of engineering research the author knows.
