# Progress Plan — July 2026

Successor to `Project_Continuation_Plan.md` (whose Phases A–G are now largely
executed). Grounded in two research passes run on 2026-07-17:

- **SignalConvergence notebook** (`bc77df75…`) — 56 sources on regime
  detection (HMM), on-chain metrics, order flow imbalance, sentiment,
  factor models, and ensemble signal combination.
- **TSDB/OpenMetal notebook** (`e7a9c0c9…`) — time-series database
  selection, ingestion patterns, retention, and benchmarking methodology.

---

## Where the project stands (2026-07-17)

**Done and evidenced:**

- Engine, 8 indicators, 55-test suite covering both the signal engine and
  the infrastructure seams (bounded ingestion channel, file replay source,
  history ring, WebSocket backfill).
- Evaluation complete with pre-committed thresholds: **H1 supported**
  (ratio 1.65 < 3.0), **H2 supported** (empty aggregator diff),
  **H3 not supported** (EW/FW stddev ratio 0.953 < 1.05).
- All five thesis chapters drafted; Defense_QA drafted.
- Live dashboard with replay/backfill, regime chip, fault injection.

**Outstanding (from README Phase 06/07):**

1. Supervisor confirmation of the framing (Phase A exit criterion never
   closed).
2. Author revision pass over the five chapters.
3. Defence slide deck.
4. Demo recording (backup video) + rehearsals.

---

## Track 1 — Critical path to defence (do these, in order)

### T1.1 Close Phase A: supervisor confirmation

Send `Supervisor_Email_Draft.md` (or a follow-up if already sent). Nothing
in Track 2 should merge into the thesis text before this lands.
**Exit:** written confirmation of the framing, including how the falsified
H3 is presented.

### T1.2 Strengthen the H3 discussion with the literature

The SignalConvergence sources give a principled, citable explanation for
*why* freshness weighting alone failed — this converts H3 from "a negative
result" into the thesis's most defensible analytical section:

- **Multicollinearity:** technical indicators are heavily correlated, so
  any linear weighting scheme (equal or freshness) produces unstable
  composite behaviour; tree ensembles sidestep this via regularisation and
  implicit down-weighting of redundant inputs (ensemble-HMM voting
  framework, AIMS Press; LightGBM factor-aggregation paper).
- **Regime dependence:** a signal can be *fresh but structurally
  uninformative* in the current volatility state — freshness is a
  temporal-quality proxy, not an informational-quality proxy. Signal
  efficacy varies by regime (OFI regime-dependence literature; HMM
  sources).
- **What the field does instead:** filtered-probability HMM regime
  controllers modulating weights; contest mechanisms scoring signals on
  realized historical utility (ContestTrade); hybrid voting (ensembles for
  fast signals, HMM for slow macro context).

Apply to: Chapter 4 (interpretation of H3), Chapter 5 (future work),
Defense_QA (the inevitable "why did H3 fail?" question).
**Exit:** Chapter 4/5 revision cites at least the multicollinearity and
regime-dependence arguments; Defense_QA has a 3-sentence H3 answer.

### T1.3 Author revision pass over all five chapters

Chapter-by-chapter read for voice, cross-references, verbatim numbers
against `figures/evaluation_summary.json`. Incorporate any Phase A
feedback. **Exit:** chapters read end-to-end; numbers verified against the
recorded runs.

### T1.4 Defence materials

Slide deck (10–11 slides, one claim per slide: problem → approach →
architecture → evaluation → conclusions), demo recording as backup, three
rehearsals (alone → naive listener → engineer). The dashboard's
freeze-and-inspect and outage-injection features are the demo moments:
they show freshness decay and influence drain live without touching the
engine. **Exit:** deck done, video recorded, 15-minute walkthrough without
notes.

---

## Track 2 — Research-grounded engineering updates (optional, strictly after T1.1)

> **Status 2026-07-17: U1, U2, and U3 are built, tested (73/73), and
> documented** — see the three dated entries in `decisions_log.md` for the
> full decision record. U1 five-seed results: turbulent-state occupancy
> 98–100% in volatile blocks vs ~2% elsewhere; static/regime EW σ-ratio
> 1.006–1.018 (median 1.015) — regime weighting more stable on every seed,
> consistent direction, magnitude below H3's 1.05 bar. The engine file's
> diff remains empty. U3's live-instance verification awaits a running
> QuestDB (steps in `docs/QuestDB_Persistence.md`). Track 1 (supervisor,
> chapters, defence) is being handled by the author.

Ranked by thesis value per unit of effort. Each is deliberately scoped so
it either strengthens a chapter or is honestly labelled "future work" —
none is required to defend.

### U1. Regime-conditioned weighting experiment (highest thesis value)

The direct, literature-backed answer to the falsified H3. A minimal
3-state Gaussian HMM over (returns, rolling stddev) — the observation
features the sources recommend at minimum — emitting **filtered
probabilities** (never smoothed: smoothed probabilities leak future data
and would invalidate the experiment). The probabilities act as a weight
controller on top of the existing aggregator; the Strategy interface means
this is *another* zero-diff extension at the composition layer.

- Frame as an exploratory **H4** only if the supervisor agrees; otherwise
  a "future work" prototype with a paired-comparison run (regime-weighted
  vs equal) using the existing harness and seeds.
- The dashboard already has a regime chip — wiring a real HMM behind it is
  a contained change.
- Fit offline on evaluation-run data first; live fitting is out of scope.

### U2. A daily-cadence sentiment indicator (extends the H2/temporal story)

A put/call-ratio-style indicator (inverse semantics at extremes, daily
cadence) is the cheapest new *family*: it stresses the freshness system
far harder than the current 5–15 s mock feeds (cadence measured in hours,
not seconds) and gives a second H2-style zero-diff extension data point.
Mock-fed like VIX/P/E — no scraping infrastructure. FinBERT-based news
sentiment is explicitly **out of scope** (requires scraping + model
serving; the sources flag the compute cost).

### U3. QuestDB persistence tier (infrastructure track)

The TSDB notebook's recommendations map almost one-to-one onto what the
repo already has (ILP replay format, bounded ingestion, tick recordings):

- **QuestDB** for tick storage at research scale: single-node vertical
  scaling, no coordination services, purpose-built for market data, ILP
  ingestion the repo already speaks.
- **Ingestion:** ILP over **HTTP** (error reporting, retries, transaction
  control); batch flushes rather than per-tick writes; out-of-order
  handling is native via the WAL, so the replay/live sources need no
  reordering logic.
- **Schema:** plain relational table, `SYMBOL` type for the ticker column,
  designated timestamp, `PARTITION BY DAY WAL`.
- **Retention:** TTL to drop raw-tick partitions after N days;
  materialized views / `SAMPLE BY` for 1-minute consensus and indicator
  aggregates kept long-term.
- **Evaluation hook:** if this becomes a thesis appendix, benchmark with
  the TSBS methodology (ingestion throughput vs cardinality, lastpoint and
  group-by query latencies, hot vs cold runs documented).

Scope: a `QuestDbSink` implementing the existing recording seam, plus a
`--replay` source that reads from the DB. Engine untouched (preserves H2
evidence).

### Explicitly rejected (with reasons, for the decisions log)

- **Order flow imbalance indicator** — requires lossless Level 2/3 order
  book data; the sources warn that missing messages or timestamp drift can
  *invert* the inferred signal. Data requirements exceed bachelor scope.
- **On-chain metrics (NVT, active addresses)** — daily/block cadence suits
  medium-term positioning, not a 250 ms aggregation loop; would add an API
  dependency for marginal architectural insight beyond what U2 provides.
- **Tree-ensemble aggregation (XGBoost/LightGBM)** — replaces the
  aggregation layer the thesis is *about*; belongs in future work prose,
  not in the codebase.

---

## Sequencing

```
T1.1 supervisor ──► T1.2 H3 discussion ──► T1.3 revision ──► T1.4 defence
      │
      └─(after confirmation, if time permits)─► U1 ─► U2 ─► U3
```

Track 2 items are independent of each other and can be dropped without
harming the defence. If exactly one is done, do **U1** — it converts the
project's one falsified hypothesis into its strongest discussion section.

---

## Exit criteria summary

| Item | Exit criterion |
|---|---|
| T1.1 | Supervisor email confirming framing incl. H3 presentation |
| T1.2 | Ch4/Ch5 cite multicollinearity + regime-dependence; Defense_QA updated |
| T1.3 | All chapters revised; numbers verified against `evaluation_summary.json` |
| T1.4 | Deck + backup video + 3 rehearsals done |
| U1 | Paired run (regime-weighted vs EW) with recorded σ-ratios, zero aggregator diff |
| U2 | New indicator registered, zero aggregator diff, freshness decay visible on dashboard |
| U3 | Ticks recorded to and replayed from QuestDB; TTL + 1-min materialized view in place |
