# Chapter 3 — Architecture

> **Reconstruction note.** The original Chapter 3 draft predates the
> repository consolidation and was not recovered from disk or version
> control. This chapter was re-derived from the implemented system itself
> (`src/SignalConvergence/`), which is arguably the more reliable source —
> every mechanism described below is inspectable in code, and Section 3.7
> already incorporates what the Chapter 4 evaluation revealed (per the
> continuation plan, the limitations section must reflect measured
> outcomes, not design hopes).

## 3.1 Overview

The system is a three-tier pipeline. Tier 1 acquires data: live exchange
ticks over a WebSocket, historical bars over REST, or deterministic synthetic
ticks from the evaluation harness. Tier 2 is a family of *indicator
strategies* — interchangeable computations that each reduce the price history
(or an external feed) to one scalar reading. Tier 3 is a single
*aggregator* that normalizes, direction-corrects, freshness-weights, and
composes those readings into a consensus score on a 0–100 scale.

The design bet of the whole architecture is that the three heterogeneity
dimensions identified in Chapter 1 can each be neutralized by **one explicit,
separately-inspectable mechanism**, and that the Strategy pattern provides
the seam along which all three mechanisms attach without the aggregator ever
knowing a concrete indicator type.

## 3.2 The problem, made concrete

The seven indicators of the reference configuration disagree in every way
that matters:

| Indicator | Native space | Direction | Refresh cadence |
|---|---|---|---|
| RSI (14) | bounded 0–100 | higher = bullish | every tick (250 ms) |
| MACD (12/26) | unbounded, price-scaled | higher = bullish | every tick |
| Bollinger %B (20) | ≈0–100, can overshoot | higher = bullish | every tick |
| Momentum (10) | unbounded % | higher = bullish | every tick |
| VIX | ≈9–70 index points | **higher = bearish** | ~15 s, jittered |
| P/E ratio | ≈8–45 ratio | **higher = bearish** | ~10 s, jittered |
| Breadth (adv/dec) | ≈5–95 % | higher = bullish | ~5 s, jittered |

Measured on the evaluation data (Chapter 4), the raw per-indicator standard
deviations span a 97-fold range. Averaging raw values would let Bollinger %B
drown out the P/E ratio entirely; ignoring direction would let a rising VIX
*raise* a bullish score; ignoring cadence would let a fifteen-second-old
volatility reading vote with the authority of a fresh tick. These are the
three failure modes the architecture must close off — dimensional, semantic,
temporal.

## 3.3 The strategy contract

Every indicator implements one interface:

```csharp
public interface IIndicator
{
    string   Name       { get; }
    bool     IsInverse  { get; }   // semantic dimension
    TimeSpan Cadence    { get; }   // temporal dimension
    DateTime LastUpdate { get; }   // temporal dimension
    double   Compute(IReadOnlyList<double> prices);
    bool     IsStale();
    double   FreshnessFactor();
}
```

The contract is deliberately metadata-rich: **each property exists to service
exactly one heterogeneity dimension.** `IsInverse` declares direction so the
aggregator can reconcile semantics without knowing what a "VIX" is. `Cadence`
and `LastUpdate` let the aggregator judge temporal trustworthiness without
knowing why a feed is slow. The dimensional dimension is intentionally *not*
in the contract — raw scale is neutralized downstream by the normalizer
(3.5.1), so indicators remain free to return values in whatever unit space is
natural to them. That freedom is what keeps new indicator types cheap to add.

An abstract base class (`IndicatorBase`) supplies the temporal machinery —
staleness, freshness decay, and update stamping against an injectable ambient
clock (`SignalClock`, 3.6.2) — so a concrete strategy implements only its
mathematics. The aggregator (3.5.3) depends exclusively on `IIndicator`;
concrete types appear only at the composition root. This is the Open-Closed
Principle made structural, and Chapter 4 (H2) measures it: an eighth
indicator type was added after the system was frozen, and the aggregator
source was byte-identical afterwards.

Two families of concrete strategies exist. *Price-derived* indicators (RSI,
MACD, Bollinger %B, Momentum, Stochastic) recompute from the price window on
every call and are therefore always fresh. *External-feed* indicators wrap a
feed through `CadencedFeedIndicator`, which caches the last observation and
marks itself updated **only when the feed delivers a new one** — between
arrivals it serves stale data and honestly reports decaying freshness. This
distinction matters: an earlier design in which external indicators stamped
themselves fresh on every poll made the entire freshness mechanism inert
(nothing was ever stale), which would have rendered H3 unmeasurable.

## 3.4 The composition pipeline

Each aggregation cycle applies four operations per indicator, in order.

**(1) Rolling Min-Max normalization** — dimensional heterogeneity. For raw
value *v* and a sliding window *W* of that indicator's 50 most recent raw
readings:

```
normalized(v) = (v − min(W)) / (max(W) − min(W)) × 100
```

Each indicator gets its own normalizer instance, so scales never mix. A
degenerate window (max ≈ min) returns 50 by convention — a choice whose
consequences for slow feeds are examined honestly in 3.7 and Chapter 4.
Rolling Min-Max was chosen over z-scores because it needs no distributional
assumption, adapts to regime changes at window speed, and lands directly on
the 0–100 scale the composition uses; the trade-off is sensitivity to window
extremes.

**(2) Semantic inversion** — semantic heterogeneity:

```
contribution = IsInverse ? 100 − normalized : normalized
```

After this step, "higher" means the same thing for every contribution.

**(3) Freshness weighting** — temporal heterogeneity. Freshness is 1.0
within the declared cadence and decays linearly past it, reaching a floor of
0.2 at three cadences overdue:

```
freshness = max(0.2, 1 − max(0, elapsed − cadence) / (3 × cadence))
```

The floor keeps a stale indicator from vanishing entirely — the design
position is that old information is degraded, not worthless. Both the slope
and the floor are stated design parameters, not fitted values.

**(4) Weighted composition:**

```
consensus = Σ(contribution_i × weight_i × freshness_i) / Σ(weight_i × freshness_i)
```

The aggregator also computes, in the same pass, the same composition with all
freshness factors forced to 1.0 (the *equal-weighted baseline*). Exposing
both from one pass (`ConsensusDetailed`) is what makes the H3 comparison
perfectly paired, and it doubles as the observability payload for the
dashboard.

## 3.5 Supporting infrastructure

**Data acquisition (Tier 1).** An `IDataSource` contract splits acquisition
into historical warmup (REST) and live subscription (WebSocket or polling),
with Binance and Alpha Vantage adapters. A `DataService` bridges sources to
the aggregator: it buffers ticks under a lock, recomputes consensus on a
throttled 250 ms timer rather than per tick (backpressure), and raises events
for consumers. One implementation note earned its place in the decisions log:
all feed parsing pins `CultureInfo.InvariantCulture` — on a Turkish-locale
machine, culture-sensitive parsing silently read Binance's `"62244.87"` as
six trillion by treating the dot as a thousands separator.

**The virtual clock.** All temporal logic reads `SignalClock.Now`, an
injectable ambient clock defaulting to system UTC. The evaluation harness
substitutes a simulated clock advancing exactly 250 ms per tick, which makes
staleness dynamics both reproducible and fast — under a wall clock, a tight
experimental loop never lets anything go stale, and tests of freshness
behavior would need real-time sleeps.

**Observability.** A `--web` mode serves a browser dashboard fed by the real
engine over a WebSocket: per-indicator raw values beside their normalized
contributions, live freshness factors, and both consensus configurations.
The browser performs no indicator mathematics — it renders the same
`ConsensusDetailed` decomposition the evaluation logs. The dashboard is thus
the human-readability counterpart of the thesis's measurement story: the
architecture that makes properties measurable is the same one that makes
heterogeneous data legible.

**Testability.** The strategy seam is also the test seam: 38 unit tests
cover indicator mathematics against deterministic inputs, normalizer edge
cases, freshness decay under a controlled clock, aggregator composition with
fake indicators, and byte-level determinism of the evaluation harness. No
test touches the network.

## 3.6 Limitations (informed by measurement)

This section reflects what the Chapter 4 evaluation *found*, not what the
design intended.

1. **Freshness weighting does not stabilize the consensus.** H3 was not
   supported: across all five seeded runs the freshness-weighted consensus
   was ~5% *more* variable than the equal-weighted baseline. The mechanism
   is understood (a stale indicator's frozen contribution acts as ballast;
   down-weighting it shifts weight onto fast-moving indicators), and the
   honest reading is that freshness weighting buys *responsiveness and
   graceful degradation*, not smoothness. The architecture keeps the
   mechanism; the claim attached to it changes.
2. **Rolling Min-Max degenerates for feeds slower than the window.** When a
   feed's arrival gap exceeds the 50-observation window, the window fills
   with one constant, and the normalizer parks at 50 with transient spikes
   at each arrival (visible for VIX in Figure 4.1). The stddev-based H1
   metric survives this, but the distribution shape is qualitatively
   different; arrival-based normalization windows are future work.
3. **The contract bounds extensibility.** H2's empty diff generalizes only
   to indicators expressible as *price series in, scalar out, cadence
   metadata attached*. An indicator needing order-book depth or cross-asset
   inputs would force a contract change.
4. **Static weights.** Indicator weights are configuration, not learned or
   adaptive; the architecture says nothing about *choosing* weights well.
5. **Single-instrument scope.** One price stream, one consensus; portfolio-
   level composition (many instruments, correlated feeds) is out of scope.
6. **Freshness parameters are stipulated.** The 0.2 floor and 3-cadence
   decay horizon are defensible but unfitted design constants; the
   evaluation measures the mechanism's effect, not the optimality of its
   parameters.
