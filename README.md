# Strategy Pattern for Heterogeneous Market Signal Aggregation

> Bachelor's thesis project investigating whether the Strategy design pattern, combined with dimensional normalisation and freshness-aware weighting, can compose market indicators from heterogeneous unit spaces into an aggregation architecture that is measurably **stable**, **extensible**, and **testable**.

[![Language](https://img.shields.io/badge/language-C%23%20.NET%2010-512BD4)](https://dotnet.microsoft.com/)
[![Analysis](https://img.shields.io/badge/analysis-Python%203.10%2B-3776AB)](https://www.python.org/)
[![License](https://img.shields.io/badge/license-Academic-blue)](#license)
[![Status](https://img.shields.io/badge/status-WIP%20%C2%B7%20pre--evaluation-orange)](#project-status)

---

## Research question

> **To what extent can the Strategy design pattern, combined with dimensional normalisation and freshness-aware weighting, compose data sources from heterogeneous unit spaces into an aggregation architecture that is measurably stable, extensible, and testable?**

This question is investigated in the concrete setting of financial market signal aggregation, where the input data exhibits three distinct forms of heterogeneity (dimensional, semantic, temporal) in pronounced ways. The architectural lessons generalise to any pipeline composing divergent inputs — telemetry aggregation, sensor fusion, distributed observability.

## Three falsifiable hypotheses

The research question decomposes into three sub-claims, each independently testable with a pre-committed success threshold:

| Hypothesis | Claim | Supported if |
|---|---|---|
| **H1** · Normalisation effectiveness | Rolling Min-Max scaling produces contribution magnitudes of comparable scale across indicators with incompatible native units. | Max/min ratio of per-indicator stddev < **3.0** |
| **H2** · Architectural extensibility | The Strategy Pattern satisfies the Open-Closed Principle as a verifiable property. | Empty git diff on `SignalAggregator.cs` after adding a novel indicator |
| **H3** · Composition stability | Freshness-weighted composition produces lower consensus variability than equal-weight averaging under asynchronous cadences. | Median consensus **stddev** ratio (EW/FW) > **1.05** across ≥ 5 seeds |

Thresholds were committed in writing before any experiment was run. The thesis reports whichever outcome the evidence produces, including falsified hypotheses.

---

## Architecture at a glance

```
┌─────────────────────────────────────────────────────────────────┐
│  Tier 1 · Data Acquisition                                      │
│  ┌─────────────────┐  ┌────────────────┐  ┌─────────────────┐   │
│  │  Binance WS     │  │  Alpha Vantage │  │  Mock feeds     │   │
│  │  (live ticks)   │  │  (REST hist.)  │  │  (synthetic)    │   │
│  └────────┬────────┘  └────────┬───────┘  └────────┬────────┘   │
└───────────┼────────────────────┼───────────────────┼────────────┘
            └────────────────────┴───────────────────┘
                                 │
                                 ▼
┌─────────────────────────────────────────────────────────────────┐
│  Tier 2 · Indicator Strategies (IIndicator implementations)     │
│                                                                 │
│  Price-derived ─ Oscillator (RSI) · Momentum (MACD) · BB · Mom  │
│  External-feed ─ Volatility (VIX↑) · Ratio (P/E↑) · Breadth     │
│  (↑ = inverse semantics)                                        │
└────────────────────────────────┬────────────────────────────────┘
                                 │
                                 ▼
┌─────────────────────────────────────────────────────────────────┐
│  Tier 3 · SignalAggregator                                      │
│  normalise · invert · freshness-weight · compose → consensus    │
└─────────────────────────────────────────────────────────────────┘
```

The `IIndicator` interface carries four metadata properties — `Name`, `IsInverse`, `Cadence`, `LastUpdate` — each of which exists to address one of the three heterogeneity dimensions. The aggregator depends only on the interface, never on concrete classes. This is the Open-Closed Principle made structural.

See `docs/Project_Introduction_Report v2.0.html` for the full architectural derivation with embedded UML class, sequence, and hypothesis-flow diagrams.

---

## The four-step composition

The aggregator performs four operations on each tick, in order:

**1. Rolling Min-Max normalisation** — for each raw indicator value `v` and a sliding window `W` of the most recent 50 observations:
```
normalised(v) = ((v − min(W)) / (max(W) − min(W))) × 100
```

**2. Semantic inversion** — for indicators where `IsInverse = true` (e.g. VIX, P/E):
```
contribution(v) = IsInverse ? (100 − normalised(v)) : normalised(v)
```

**3. Freshness factor** — linear decay past the cadence boundary, floored at 0.2:
```
freshness = max(0.2, 1 − max(0, elapsed − cadence) / (3 × cadence))
```

**4. Weighted composition** — freshness-weighted average of contributions:
```
consensus = Σ(contribution_i × weight_i × freshness_i) / Σ(weight_i × freshness_i)
```

---

## Indicator registry

The seven-indicator set below is the pre-registered H1/H3 evaluation spec (weights sum to 100). Stochastic is the H2 extensibility exercise — registered at both composition roots with zero changes to `SignalAggregator`, but deliberately excluded from the H1/H3 runs; it appears in the live/simulated demo (all nine rows) and in `--h2` evaluation runs only.

| Indicator | Native scale | Inverse | Cadence¹ | Weight |
|---|---|---|---|---|
| RSI (14) | 0–100 (bounded oscillator) | No | every tick (250 ms) | 15 |
| MACD (12/26) | Unbounded (EMA spread, price units) | No | every tick (250 ms) | 20 |
| Bollinger %B (20) | 0–100 nominal (can exceed on breakouts) | No | every tick (250 ms) | 15 |
| Momentum (10) | Unbounded (% price change) | No | every tick (250 ms) | 10 |
| VIX | ~9–70 (index points) | Yes | 15 s nominal² | 15 |
| P/E ratio | ~8–45 (ratio) | Yes | 10 s nominal² | 10 |
| Breadth (adv/dec) | ~5–95 (%) | No | 5 s nominal² | 15 |
| Stochastic (14/3) | 0–100 (bounded oscillator) | No | every tick (250 ms) | 10³ |
| Put/Call ratio | ~0.4–1.5 (ratio) | Yes | 45 s nominal² | 10⁴ |

¹ Cadence is the evaluation-harness specification (`EvaluationRunner.cs`); see footnote 2 for how the demo differs.
² External-feed cadences are nominal. The evaluation harness jitters each scheduled arrival ×[1.0, 3.0] and drops 10% of them entirely (feed stays stale). The live/simulated demo (`Program.cs`) jitters arrivals the same way but has no dropout.
³ **Stochastic is the H2 extension**, not part of the pre-registered spec — the seven weights above already sum to 100 without it. It is registered in the demo composition root (always on) and behind the evaluation harness's `--h2` flag (off by default).
⁴ **Put/Call ratio is the U2 extension** — a sentiment-family feed added purely by configuration (no new indicator type, no engine change), demo composition root only. Its production cadence is daily; the 45 s demo cadence makes it the slowest feed in the system, so it exercises freshness decay hardest.

---

## Repository structure

```
.
├── README.md                              ← you are here
├── SignalConvergence.slnx                 ← solution (app + tests)
├── decisions_log.md                       ← running record of design decisions
├── src/
│   └── SignalConvergence/
│       ├── SignalConvergence.cs           ← IIndicator + 7 indicators + aggregator + virtual clock
│       ├── StochasticIndicator.cs         ← H2 novel indicator, added post-freeze
│       ├── RegimeDetection.cs             ← U1: Gaussian HMM + filtered inference + weight policy
│       ├── RegimeExperiment.cs            ← U1: paired regime-vs-static apparatus (exploratory)
│       ├── DataAcquisition.cs             ← IDataSource + Binance/AlphaVantage/file-replay adapters
│       ├── QuestDbPersistence.cs          ← U3: ILP/HTTP tick recorder + QuestDB replay source
│       ├── DashboardServer.cs             ← Kestrel + WebSocket dashboard delivery
│       ├── EvaluationLogger.cs            ← CSV logger + summary statistics
│       ├── EvaluationRunner.cs            ← experimental apparatus (synthetic data spec)
│       └── Program.cs                     ← entry point (live / simulated / replay / evaluate modes)
├── tests/
│   └── SignalConvergence.Tests/           ← xUnit test project (73 tests, including H2 proof)
├── analysis/
│   ├── analyze_evaluation.py              ← Python pipeline: CSVs → figures + JSON summary
│   └── requirements.txt                   ← pinned analysis dependencies
├── data/                                  ← recorded real-tick samples for --replay (CSV + ILP)
├── runs/                                  ← experimental CSV data (one file per seed)
├── runs_regime/                           ← U1 exploratory regime-experiment runs (own schema)
├── figures/                               ← generated figures + evaluation_summary.json
├── docs/
│   ├── thesis/
│   │   ├── Chapter1_Introduction.md       ← research question, hypotheses, contributions
│   │   ├── Chapter2_RelatedWork.md        ← patterns, indicators, fusion literature
│   │   ├── Chapter3_Architecture.md       ← architecture (reconstructed; original lost)
│   │   ├── Chapter4_Evaluation.md         ← empirical results, verbatim numbers
│   │   └── Chapter5_Conclusion.md         ← answer to the research question
│   ├── H2_Evidence.md                     ← extensibility experiment protocol + empty diff
│   ├── Defense_QA.md                      ← examiner Q&A preparation
│   ├── Project_Introduction_Report v2.0.html  ← supervisor-facing report (open in browser)
│   ├── Project_Continuation_Plan.md       ← phase-by-phase roadmap to defence
│   ├── Progress_Plan_2026-07.md           ← July 2026 plan (Track 1 defence / Track 2 U1–U3)
│   ├── QuestDB_Persistence.md             ← U3: schema, TTL, materialized view, CLI usage
│   ├── Evaluation_Pipeline_README.md      ← end-to-end evaluation workflow
│   └── Supervisor_Email_Draft.md          ← Phase A email draft
└── forms/
    ├── Application_thesis.docx            ← official approval application
    └── Application_for_thesis_approval_FILLED.docx
```

---

## Getting started

### Prerequisites

- [.NET 10 SDK](https://dotnet.microsoft.com/download/dotnet) for the implementation and tests
- [Python 3.10+](https://www.python.org/downloads/) for the evaluation analysis pipeline

### Run the simulation (no network required)

```bash
cd src/SignalConvergence
dotnet run -- --simulated
```

This generates synthetic ticks locally and prints per-tick prices alongside a 250 ms consensus update with a console progress bar. Useful for the thesis demonstration when network access is restricted or rate limits are a concern.

### Run against live data (Binance)

```bash
dotnet run -- --live
```

Connects to the Binance WebSocket for real BTC/USDT ticks and runs the same aggregation pipeline.

### Replay recorded ticks (real data, no network required)

```bash
dotnet run -- --replay ../../data/sample_btcusdt_ticks.csv
```

Replays recorded market ticks through the exact live pipeline (same `DataService`, same aggregator). `data/sample_btcusdt_ticks.csv` is a committed recording of 1,000 real BTC/USDT trades (Binance REST API, ~5 minutes of market activity); a line-protocol sibling (`.ilp`) demonstrates the second supported format — CSV (`timestamp,symbol,price[,volume]`) and InfluxDB line protocol are auto-detected. Options: `--pace original|fixed|fast` (default `original` preserves the recorded inter-arrival timing; `fast` is the stress mode that exercises the bounded ingestion buffer's load shedding) and `--speed N` (e.g. `--speed 60` replays a 5-minute recording in ~5 seconds). Composable with `--web`.

Ingestion is decoupled from processing by a bounded lock-free channel (capacity 4096, drop-oldest load shedding, shed count reported at exit): the source thread only ever hands off a tick and returns, so no aggregation pass, console write, or dashboard broadcast can stall the network/replay thread.

### Web dashboard

```bash
dotnet run -- --simulated --web        # or: --live --web
# then open http://localhost:5088     (--port N to change)
```

Serves a browser dashboard rendering the real engine's output, pushed over a
WebSocket every aggregation cycle: consensus under both weighting
configurations (the H3 comparison, live), and per-indicator raw values in
native units beside their normalized 0–100 contributions and decaying
freshness factors (the H1 story, live). The browser performs no indicator
math — it renders exactly what the C# `SignalAggregator` computed. Derived
display metrics (weight shares, signed contributions, decay phase) are
computed server-side in `Program.BuildFrame` from the engine's own
per-indicator snapshot.

What the page makes visible:

- **Plain-language reading** — the 0–100 consensus on a labeled band ribbon
  (thresholds 30/45/55/70, presentation-only), with a generated headline
  naming the strongest positive and negative pulls (e.g. *"Lean bull — lifted
  by Momentum, held back by VIX (stale)"*).
- **Influence column** — each indicator's nominal (equal-weight) vs effective
  (freshness-weighted) share of the consensus as paired bars: when a feed
  goes stale, its effective share visibly drains to the fresh indicators.
  This is the step-4 composition formula, live.
- **Freshness clocks** — per-feed age readout and a decay track spanning
  [0, 3.4 × cadence]: the marker crosses the 1×-cadence tick exactly when
  linear decay begins and reaches the right edge at the 0.2 floor.
- **Inversion trace** — VIX and P/E rows show a hollow ring at the
  pre-inversion percentile mirrored around 50, making the semantic flip
  geometrically obvious.
- **Two-pane history chart** on one shared time axis: FW/EW consensus above,
  zero-centered FW − EW divergence below, amber shading wherever a stale feed
  was present, right-edge value chips, and a crosshair readout (hover, or
  focus + arrow keys). The server retains the last ~2 minutes of points in a
  lock-free ring and replays the full buffer on every connect, so a freshly
  opened page shows a full chart immediately and reconnect gaps are
  backfilled. Delivery is per-client isolated: each connection has its own
  bounded send queue (drop-oldest), so a stalled browser sheds its own frames
  instead of stalling the engine loop or other viewers.
- **Freeze & inspect** — Space (or the header button) freezes the display for
  discussion while the engine keeps computing; frames keep buffering.
- **Stream watchdog** — if frames stop arriving, the page dims itself and
  says so, rather than letting frozen numbers impersonate live data.
- **Demo fault injection** — an *"inject outage 30s"* button on each mock
  cadenced feed (keys 1/2/3) suppresses its arrivals so freshness decays
  through the real pipeline. Control channel only, honored solely for the
  mock feeds — the aggregation engine is untouched and unaware.

### Run the test suite

```bash
dotnet test
```

Seventy-three tests covering indicator math, the rolling normaliser (including window-eviction edge cases), the freshness function, feed-dropout decay/recovery, the aggregator's compositional behaviour, the paired-comparison decomposition, the determinism of the evaluation harness, and the infrastructure boundaries: the bounded ingestion channel (conservation, FIFO ordering, drop-oldest shedding, non-blocking handoff under a 50k-tick burst), the file replay adapter (both formats, epoch-unit disambiguation, warmup/remainder split, pacing), the dashboard's lock-free history ring (snapshot consistency under a concurrent writer), and WebSocket backfill delivery (bootstrap ordering, gapless reconnect patching, slow-client shedding with isolation). U1 adds the regime machinery (HMM filtered probabilities form a distribution, regime separation, bitwise-deterministic fit, monotone EM likelihood, causal prefix-consistent filtering, weight-policy blending through the public seam, experiment reproducibility down to artifact bytes); U3 adds the QuestDB tier (ILP format and batch ordering, unreachable-database failure isolation, non-blocking shedding under backpressure, export→replay) against a real in-process HTTP stub. The `New_Indicator_Type_Plugs_In_Without_Changes` test is the executable proof of H2.

### Run the evaluation pipeline

```bash
# Step 1: produce empirical data (run with multiple seeds)
cd src/SignalConvergence
dotnet run -- --evaluate --ticks 3000 --seed 42 --output ../../runs/run_seed42.csv
# ... repeat for seeds 43, 44, 45, 46

# Step 2: analyse the data
cd ../../analysis
pip install -r requirements.txt
python analyze_evaluation.py ../runs --output ../figures
```

This produces three figures (`h1_normalization_distributions.png`, `h3_consensus_traces.png`, `h3_variance_comparison.png`) and a `evaluation_summary.json` with all numerical results. See `docs/Evaluation_Pipeline_README.md` for the full workflow.

### Run the regime-weighting experiment (U1, exploratory)

```bash
cd src/SignalConvergence
dotnet run -- --evaluate --regime --ticks 1500 --train 1500 --seed 42
# ... repeat for seeds 43, 44, 45, 46 → runs_regime/
```

The exploratory follow-up to the falsified H3: a deterministic 3-state
Gaussian HMM is fitted offline on a training segment, then its **filtered**
(strictly causal) state probabilities modulate the indicator weights through
the aggregator's public `SetWeight` seam — engine untouched. Both consensus
series (static vs regime weights) are computed from identical inputs and
compared by stddev ratio, mirroring the H3 methodology. Results (seeds
42–46): the HMM occupies its turbulent state 98–100% of volatile-block ticks
vs ~2% elsewhere; regime weighting is more stable on every seed (EW σ-ratio
1.006–1.018, median 1.015 — consistent direction, below H3's 1.05 bar).

### Persist and replay ticks with QuestDB (U3, optional)

```bash
dotnet run -- --replay ../../data/sample_btcusdt_ticks.csv --pace fast --record-questdb
dotnet run -- --replay-questdb BTCUSDT --pace original --web
```

Recording is an observer on the tick stream (bounded drop-oldest buffer,
batched ILP over HTTP) and can never stall the engine; replay exports once
via `/exp` and delegates to the file-replay path. Schema, TTL retention, and
the 1-minute materialized view: `docs/QuestDB_Persistence.md`.

---

## Visual preview

The introduction report at `docs/Project_Introduction_Report v2.0.html` is a self-contained HTML document with five embedded visual artefacts:

- **Figure 01** — architecture overview (three-tier data flow)
- **Figure 02** — UML class diagram (interface contract and strategy realisations)
- **Figure 03** — sequence diagram (tick lifecycle with two timing zones)
- **Figure 04** — hypothesis flow (claim → experiment → verdict for H1/H2/H3)
- **Interactive simulation** — paired-comparison apparatus with live σ-ratio for H3

Open the file in any modern browser. No build step, no dependencies beyond Google Fonts.

---

## Project status

Tracked phase-by-phase in `docs/Project_Continuation_Plan.md`. Current state:

- ✅ **Phase 01** — Core architecture & engine (interface, normaliser, aggregator)
- ✅ **Phase 02** — Automated test suite (12 tests, including H2 proof)
- ✅ **Phase 03** — Data acquisition layer (REST + WebSocket adapters)
- ✅ **Phase 04** — Experimental apparatus (evaluation harness + logger + Python analysis pipeline)
- ✅ **Phase 05** — Hypothesis evaluation complete: **H1 SUPPORTED** (ratio 1.65 < 3.0), **H2 SUPPORTED** (empty aggregator diff — `docs/H2_Evidence.md`), **H3 NOT SUPPORTED** (stddev ratio 0.953 < 1.05, reported honestly). Data in `runs/`, `runs_h2/`, `figures/`.
- 🟡 **Phase 06** — All five chapters drafted in `docs/thesis/` (introduction, related work, architecture [reconstructed], evaluation, conclusion) — **pending supervisor confirmation of the framing (Phase A) and author revision**
- 🟡 **Phase 07** — Defence preparation started: `docs/Defense_QA.md` (examiner Q&A); slide deck and demo recording pending
- ✅ **Phase 08** — Post-evaluation exploratory extensions (July 2026, notebook-research-driven; see `docs/Progress_Plan_2026-07.md` and `decisions_log.md`): **U1** regime-conditioned weighting — deterministic 3-state Gaussian HMM, filtered probabilities driving weights through the public seam; 5 seeds: 98–100% turbulent-state occupancy in volatile blocks, static/regime EW σ-ratio median 1.015 (consistent > 1, exploratory). **U2** Put/Call sentiment feed added by configuration only. **U3** QuestDB record/replay tier. Engine diff still empty; 73 tests green.

---

## Threats to validity

The evaluation acknowledges three limitations explicitly rather than concealing them:

1. **Synthetic vs historical data** — controlled experiments use synthetic ticks with regime parameters that can be reproduced exactly. Historical market data was excluded due to licensing constraints and reproducibility concerns. The thesis discusses the trade-off rather than overstating conclusions.
2. **Standard deviation as the stability metric** — captures variability but not signal quality. A perfectly flat consensus has zero variance but no information; the chapter discusses why low variance is the appropriate target in this specific context.
3. **Three-regime synthetic data** — simplifies the continuous spectrum of real market conditions. The chapter documents what extensions would address this and why they lie outside the bachelor's thesis scope.

---

## Author and supervision

**Author** — Can Aydogan · Student ID 34500
**Field** — IT, Application Programming, Group 01/A
**Supervisor** — Prof. Marcin Paprzycki

This work is submitted as a Bachelor's thesis at the Faculty of Engineering and Management.

---

## License

This is an academic project. Source code is provided for thesis demonstration and evaluation purposes. If you want to reuse any portion of this code in your own work, please open an issue first — I'm happy to discuss appropriate reuse and citation.

---

## Acknowledgements

All indicator mathematics (RSI, MACD, Bollinger %B, momentum) are implemented from their standard published definitions (Wilder 1978; Appel; Bollinger) with no external indicator library — the implementations are deliberately minimal because the architectural contribution of this thesis is the normalisation, freshness-weighting, and aggregation layer, not the indicator math itself.
