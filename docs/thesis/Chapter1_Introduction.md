# Chapter 1 — Introduction

> Draft. Verify against the supervisor-approved framing before submission
> (the research question and hypotheses below match the approval application
> and README verbatim).

## 1.1 The engineering problem

Modern software systems routinely compose data sources that were never
designed to be composed. A monitoring platform merges request latencies,
error ratios, and queue depths into one health score; a sensor-fusion stack
merges gyroscope, GPS, and vision estimates into one pose. The composition
problem is general, and it is harder than it looks, because the inputs
disagree in three independent ways:

1. **Dimensional heterogeneity** — the inputs live in incompatible unit
   spaces. One value is bounded 0–100 by construction, another is an
   unbounded difference whose magnitude depends on context, a third is a
   ratio around 20. Averaging them raw is numerically legal and semantically
   meaningless.
2. **Semantic heterogeneity** — the inputs disagree about direction. For
   some, higher means "good" (or, in this thesis's domain, bullish); for
   others, higher means the opposite. Any composition must reconcile
   direction before magnitude.
3. **Temporal heterogeneity** — the inputs refresh at different, and
   irregular, cadences. Some update on every tick; others arrive every
   fifteen seconds on a good day, with jitter and dropouts. At any given
   composition instant, some inputs are fresh and others are stale.

This thesis investigates whether a classical object-oriented design
technique — the **Strategy pattern** — combined with two explicit
counter-measures for the heterogeneity dimensions (rolling dimensional
normalization and freshness-aware weighting) yields a composition
architecture whose desirable properties are not merely asserted but
**measurable**. Financial market indicators are used as the experimental
domain because they exhibit all three heterogeneity dimensions in pronounced,
well-documented forms; the architectural findings are not claims about
trading.

## 1.2 Research question

> **To what extent can the Strategy design pattern, combined with dimensional
> normalisation and freshness-aware weighting, compose market indicators from
> heterogeneous unit spaces into an aggregation architecture that is
> measurably stable, extensible, and testable?**

The operative word is *measurably*. Design-pattern literature typically
argues benefits qualitatively ("the pattern promotes extensibility"). This
thesis treats three such claims as falsifiable hypotheses with numeric or
structural success criteria committed before any experiment was run.

## 1.3 Hypotheses

| | Claim | Pre-committed criterion |
|---|---|---|
| **H1** — Normalization effectiveness | Rolling Min-Max scaling produces contribution magnitudes of comparable scale across indicators with incompatible native units. | max/min ratio of per-indicator stddev of normalized contributions < 3.0 |
| **H2** — Architectural extensibility | The Strategy implementation satisfies the Open-Closed Principle as a verifiable property. | Empty version-control diff on the aggregation engine after adding a novel indicator type |
| **H3** — Composition stability | Freshness-weighted composition yields lower consensus variability than equal-weight averaging under asynchronous cadences. | Median consensus stddev ratio (EW/FW) > 1.05 across ≥ 5 seeded runs |

The thesis reports the outcome the evidence produced for each hypothesis,
including the one it falsified: H1 and H2 are supported; H3 is not, and
Chapter 4 argues that the *reason* it fails is itself an architectural
finding.

## 1.4 Method

The investigation follows a build-and-measure design. A working aggregation
engine was implemented in C# (.NET): an `IIndicator` strategy contract, seven
concrete indicator strategies spanning price-derived and external-feed types,
a rolling Min-Max normalizer, and a freshness-weighted aggregator. Around it,
an experimental apparatus was built: a virtual clock making temporal dynamics
reproducible, a deterministic synthetic-data harness with a pre-registered
specification (regime schedule, feed cadences with jitter and dropout, five
fixed seeds), per-tick CSV capture, and a Python analysis pipeline that
enforces the experimental protocol mechanically. H2 was measured as a
version-control experiment against a frozen baseline commit. All data,
figures, code, and a running log of design decisions are version-controlled
for examiner reproduction.

## 1.5 Contributions

1. A composition architecture for heterogeneous signal aggregation in which
   each heterogeneity dimension is addressed by one explicit, inspectable
   mechanism (contract metadata, rolling normalization, freshness decay).
2. An experimental apparatus — virtual clock, seeded synthetic regimes,
   paired dual-configuration measurement — that makes design-pattern claims
   testable and the entire evaluation reproducible from two commands.
3. Empirical results for the three hypotheses, including a falsification:
   freshness weighting traded stability *away* for responsiveness, refining
   the folklore claim that down-weighting stale data stabilizes composite
   outputs.
4. A live observability layer (a browser dashboard rendering the real
   engine's per-indicator decomposition) demonstrating that the same
   architecture that enables measurement also enables human readability of
   heterogeneous data.

## 1.6 Thesis structure

Chapter 2 situates the work in the design-pattern and technical-indicator
literature. Chapter 3 derives the architecture from the three heterogeneity
dimensions and states its limitations. Chapter 4 defines the experimental
apparatus and reports the empirical results for H1–H3. Chapter 5 concludes,
answers the research question, and outlines future work.
