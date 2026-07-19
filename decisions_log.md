# Decisions Log

Running record of every meaningful design choice, per the continuation plan:
what was chosen, what alternatives were considered, why. Newest entries last.

---

## 2026-07-02 — Repository consolidation

**Chose:** Moved all source code into this git repository under the layout the
README documents (`src/SignalConvergence/`, `tests/`, `analysis/`, `docs/`,
`forms/`). Previous working copy lived outside git in `C:\Downloads\Thesis_Project`.

**Alternatives:** Keep code and documents in separate locations; create a second repo.

**Why:** H2's evidence *is* a git diff of the aggregator — the code must be
version-controlled for the central extensibility experiment to be possible at
all. One repo also gives the examiner a single reproducible artifact.

## 2026-07-02 — Virtual clock (`SignalClock`) instead of wall clock

**Chose:** All time-dependent code (staleness, freshness decay) reads time from
an injectable ambient clock, defaulting to the system UTC clock. The evaluation
harness substitutes a simulated clock advancing exactly 250 ms per tick.

**Alternatives:** (a) Real-time evaluation runs — 3000 ticks × 250 ms ≈ 12.5
minutes per run × 5 seeds, and still nondeterministic; (b) mocking framework.

**Why:** Inside a tight loop, wall-clock time barely advances, so every
indicator always appears fresh and H3 would measure nothing. The virtual clock
makes temporal dynamics both *reproducible* and *fast*. Documented in thesis
Section 4.1.

## 2026-07-02 — Single-pass paired comparison instead of two aggregators

**Chose:** `SignalAggregator.ConsensusDetailed` computes the freshness-weighted
and the equal-weighted (freshness forced to 1.0) consensus from the *same*
Compute/Normalize pass, and exposes the per-indicator decomposition
(raw, normalized, freshness, weight).

**Alternatives:** The original `PairedComparisonExperiment` skeleton ran two
separate aggregator instances over the same input.

**Why:** Two instances cannot share normalizer state or feed arrival timing, so
the comparison would not be perfectly paired — and the skeleton could not
expose per-indicator values at all (it logged zeros, which would have made the
H1 data meaningless). Deriving both scores from one pass makes the pairing
exact by construction. `Consensus()` now delegates to `ConsensusDetailed()`,
preserving its original semantics (verified by the pre-existing test suite).

## 2026-07-02 — Cadenced feed model with jitter and dropout

**Chose:** `CadencedFeedIndicator` marks itself updated only when the feed
delivers a *new* observation. In the evaluation, external feeds (VIX, P/E,
breadth) deliver at nominal cadence × jitter U[1.0, 3.0], and each scheduled
arrival has a 10% chance of being dropped.

**Alternatives:** (a) Deterministic exact-cadence arrivals — but then elapsed
time never exceeds the cadence and freshness never decays below 1.0;
(b) modeling feed latency distributions from real market data — out of scope.

**Why:** Freshness weighting only *does* anything when data actually goes
stale. Jitter and dropout create realistic staleness episodes while remaining
fully seeded and reproducible. The existing `VixIndicator`/`PriceEarningsIndicator`
mark themselves fresh on every call, which is fine for the demo but would make
H3 vacuous.

## 2026-07-02 — Synthetic data specification (pre-committed)

**Chose:** 250 ms/tick simulated; epoch 2026-01-01T00:00:00Z; 200 warmup ticks
(not recorded); default 3000 recorded ticks; regime schedule = seed-independent
cycling 500-tick blocks (trend_up +0.0012/0.004, choppy 0/0.003, volatile
0/0.012, trend_down −0.0012/0.004, choppy, volatile); price p·(1+drift+noise)
from Random(seed); feed RNGs derived as seed+1000/2000/3000; weights rsi 15,
macd 20, bb 15, mom 10, vix 15, pe 10, adv 15; seeds 42–46.

**Alternatives:** Historical market data (licensing + reproducibility problems,
already ruled out in the README's threats-to-validity); random regime order.

**Why:** The continuation plan requires committing the spec in writing *before*
running experiments. A seed-independent regime schedule means every seed
experiences identical market conditions — differences across seeds isolate
noise sensitivity, which is exactly what "≥ 5 seeds" is meant to demonstrate.

## 2026-07-02 — Sample standard deviation (N−1) in the C# summary

**Chose:** `EvaluationSummary` uses sample stddev.

**Alternatives:** Population stddev (N), which the original skeleton used.

**Why:** pandas' `.std()` defaults to ddof=1 (sample). The C# quick-look
numbers and the Python pipeline numbers must agree exactly or an examiner
comparing them would find an unexplained discrepancy. Verified: both report
identical values on the seed-42 smoke run.

## 2026-07-02 — Short CSV column keys (rsi, macd, bb, mom, vix, pe, adv)

**Chose:** The harness maps display names ("RSI (14)") to short keys before
logging.

**Alternatives:** Display names as column prefixes.

**Why:** `analyze_evaluation.py` treats any indicator key outside
{rsi, macd, bb, mom, adv, pe, vix} as "novel" for the H2 completeness check —
display names would all be misclassified as novel. Short keys are also
CSV/pandas-safe (no spaces, slashes, parentheses).

## 2026-07-02 — Seven indicators completed

**Chose:** Implemented `MacdIndicator` (EMA12−EMA26), `BollingerIndicator`
(%B, 20 periods, 2σ), `MomentumIndicator` (10-tick ROC), and a breadth feed via
`CadencedFeedIndicator`, joining RSI, VIX, and P/E.

**Alternatives:** Run the evaluation with the three existing indicators.

**Why:** The README, the introduction report, and Chapter 3 all claim a
seven-indicator architecture; the evaluation must exercise the architecture the
thesis describes. The Stochastic Oscillator is deliberately NOT implemented —
it is reserved as the novel indicator for the H2 exercise, which must happen
*after* this apparatus is committed so the git diff is clean evidence.

## 2026-07-03 — Observed normalizer degeneracy for slow feeds (documented, not changed)

**Observed:** In the H1 figure, VIX's normalized distribution is nearly
degenerate: most mass at 50, outliers at 0/100. Cause: VIX arrivals are 60–180
ticks apart while the rolling min-max window is 50 observations — between
arrivals the window fills with a single constant value, `max − min ≈ 0`, and
the normalizer returns its tie-break value of 50. Each new arrival becomes the
window max or min, producing a momentary 100 or 0.

**Chose:** Keep the pre-committed specification unchanged and discuss this
property honestly in Chapter 4 (threats to validity / discussion).

**Alternatives:** Normalize on arrival only; size the window in arrivals
instead of ticks. Both were rejected *for this evaluation* because changing the
apparatus after seeing results is exactly the post-hoc tuning the continuation
plan warns against. They are listed as future work.

## 2026-07-03 — Phase C results recorded (5 seeds × 3000 ticks)

**Result:** H1 SUPPORTED — median max/min normalized-stddev ratio 1.65
(threshold < 3.0; per-seed range 1.61–1.70). H3 NOT SUPPORTED — median EW/FW
consensus stddev ratio 0.953 (threshold > 1.05; per-seed range 0.931–0.959).
Freshness weighting consistently *increased* consensus variance by ~5%.

**Mechanistic interpretation (for Chapter 4):** a stale indicator contributes a
*frozen* value, which dampens consensus movement. Down-weighting stale
indicators shifts weight toward the fast-moving price-derived indicators, so
the freshness-weighted consensus tracks short-term noise more closely. Lower
variance is therefore not a property freshness weighting should be expected to
deliver under these conditions; its defensible benefit is *responsiveness*
(faster reaction to regime shifts), which stddev does not measure. The thesis
reports the negative result and discusses the metric choice — it does not
adjust thresholds after the fact.

## 2026-07-03 — Adversarial review outcomes: protocol enforcement + metric naming

**Context:** A multi-agent adversarial review of the apparatus confirmed two
defects (several other raised findings were refuted or are properties already
documented above).

**Fix 1 (major):** `analyze_evaluation.py` accepted any number of CSVs and
would print a SUPPORTED/NOT SUPPORTED verdict even for a single run, despite
the pre-committed "≥ 5 seeds" protocol. It also performed no input hygiene.
Added: `MIN_RUNS = 5` gating (fewer runs → verdicts reported INCONCLUSIVE),
duplicate `run_id` rejection (parsed from the CSV footer), tick-count
consistency check, and indicator-set consistency check (prevents mixing pre-
and post-H2 data in one analysis).

**Fix 2 (minor, naming erratum):** The H3 metric is a ratio of *standard
deviations*, but code labels called it a "variance ratio" (a formally different
quantity: stddev ratio 1.05 ≡ variance ratio 1.1025). Renamed everywhere in
code and living docs (`H3StdDevRatio`, `# h3_stddev_ratio`, verdict strings,
README, pipeline README). The pre-committed introduction report HTML says
"variance ratio" and is deliberately left untouched — the thesis will carry an
erratum footnote stating the pre-registered term denoted the ratio of standard
deviations, and noting the recorded results (median 0.953, range 0.931–0.959)
fail the threshold under either reading, so no verdict is affected.

**Fix 3 (hardening):** The evaluation harness's display-name→CSV-key map would
have thrown `KeyNotFoundException` for any indicator outside the original
seven — i.e. the moment the H2 exercise registers a novel indicator. Unknown
names now fall back to a sanitized lowercase key, which the Python H2 check
then correctly flags as novel.

Also fixed: `evaluation_summary.json` serialized numpy values as strings
("supported": "True"); all metrics are now proper JSON numbers/booleans.
Deprecated `boxplot(labels=)` → `tick_labels` for the pinned matplotlib 3.10.

## 2026-07-03 — Web dashboard connected to the real engine

**Chose:** An in-process Kestrel host (`--web` flag, `DashboardServer.cs`)
pushing each real aggregation cycle over a raw WebSocket to a static
vanilla-JS page. The browser renders per-indicator raw/normalized/freshness/
weight plus both consensus configurations; it performs **no indicator math**.

**Alternatives:** (a) Polishing the standalone JS simulation embedded in the
introduction report — rejected as primary artifact because it reimplements the
math in JavaScript and is therefore a lookalike, not evidence of the real
system (it remains as a defense fallback); (b) SignalR / a JS framework —
rejected as unnecessary dependencies for a one-page evidence display.

**Why:** The thesis claims the architecture makes heterogeneous data readable;
the dashboard makes the two invisible mechanisms visible live: normalization
(seven incompatible native units side-by-side on one 0–100 scale — H1) and
freshness decay causing FW/EW divergence (H3). `SignalAggregator` was not
modified — the server consumes the existing `ConsensusDetailed` output, so
the pre-H2 baseline remains clean.

**Also changed:** demo-mode mock feeds (VIX, P/E, breadth) now arrive
intermittently (nominal cadence × jitter U[1,3], wall clock) instead of every
tick. Before this, demo indicators were permanently fresh, freshness weighting
was inert, and the FW−EW divergence read 0.00 forever — the dashboard would
have showcased nothing. Verified live: divergence and freshness decay are now
observable in the running demo.

## 2026-07-03 — H2 exercise executed: SUPPORTED

**Protocol:** baseline frozen at commit `1731efa`; Stochastic Oscillator
(close-price Fast %K, %D smoothing 3) implemented in a NEW file
`StochasticIndicator.cs`; registered in the demo composition root and behind
`--h2` in the evaluation harness (default off — the pre-registered
seven-indicator spec for H1/H3 is untouched); full system run (38 tests, one
3,000-tick evaluation with 8 indicators into `runs_h2/`).

**Measurement:** `git diff 1731efa..166a0d7 -- src/SignalConvergence/SignalConvergence.cs`
is empty; the aggregator blob hash `7ed3cc7…` is byte-identical before and
after. Full evidence with threats-to-validity notes: `docs/H2_Evidence.md`.

**Choices worth defending:** (a) new file rather than appending to
SignalConvergence.cs — makes the evidence maximally clean and is the honest
reading of "extension without modification"; (b) `--h2` gate rather than
changing the default evaluation spec — adding an eighth indicator changes
relative weights, so mixing it into the H1/H3 dataset would break
comparability (the Python pipeline now rejects such mixing anyway);
(c) Stochastic chosen per the continuation plan — non-trivial windowed
computation, clear semantics.

## 2026-07-04 — All thesis chapters drafted; Chapter 3 reconstructed

**Context:** The original `Chapter3_Architecture.md` and
`Thesis_Academic_Skeleton.md` were never in version control and could not be
found on disk — they predate the repository consolidation and are presumed
lost (possibly on another machine).

**Chose:** Reconstruct Chapter 3 from the implemented system rather than
wait: every mechanism described is inspectable in code, and per the
continuation plan's Phase E the limitations section (3.7) had to be rewritten
around measured outcomes anyway (H3 falsified, normalizer degeneracy).
Chapters 1, 2, and 5 drafted per the continuation plan's Phase F outlines;
`docs/Defense_QA.md` drafted per Phase G. All drafts are explicitly marked
as pending supervisor confirmation of the framing (Phase A) — the plan's
warning about writing ahead of confirmation is acknowledged; the user chose
to proceed and the drafts are structured so the hypotheses/framing sections
can be revised in place if the supervisor requests changes.

**Caveats recorded:** Chapter 2's bibliography entries are stubs pointing at
canonical works and must be completed against the actual editions used;
the multi-agent examiner review of the chapters is still pending (session
limits) and should run before any submission.

## 2026-07-10 — Reconciled indicator count and documented indicator metadata

**Chose:** Fixed the one place where "seven" flatly described something that
actually renders eight rows — the dashboard subtitle (`index.html`, now
"seven baseline indicators + one plugged-in extension (Stochastic, H2)") and
Chapter 5's "watch seven incompatible inputs" (now eight, matching 5.1's own
"the eighth indicator flowed through ... the live dashboard" two paragraphs
above it). Added `StochasticIndicator.cs` to the README repository-structure
tree, annotated "H2 novel indicator, added post-freeze". Added a README
"Indicator registry" table (native scale, inverse, cadence, weight) for all
eight indicators, sourced from `Program.cs`, `EvaluationRunner.cs`, and
`StochasticIndicator.cs` directly rather than trusted from memory — weights
matched the values already on record above (rsi 15, macd 20, bb 15, mom 10,
vix 15, pe 10, adv 15) with Stochastic's weight (10) confirmed from both
composition roots.

**Alternatives:** (a) Say "eight" everywhere — rejected, because "seven" is
correct wherever text describes the pre-registered H1/H3 spec (Chapters 1–4,
Defense_QA, the evaluation weights, which genuinely sum to 100 without
Stochastic); flattening that distinction would blur the H2 story the thesis
is built around. (b) Leave the dashboard subtitle as "eight heterogeneous
inputs" — rejected in favor of wording that names Stochastic as the
plugged-in H2 extension, since the point of the eighth row is extensibility
evidence, not an uncounted indicator.

**Why:** The "seven vs eight" split is intentional — Stochastic is the H2
exercise, added after the pre-registered baseline commit, present in the
live demo and `--h2` evaluation runs but excluded from the H1/H3 dataset by
design. The only bugs were places where prose said "seven" about something
that is observably eight (the running dashboard); everywhere else "seven"
was already correct and was left untouched to avoid churning chapters that
already state the distinction correctly.

**Untouched by design:** `SignalConvergence.cs` (the H2 evidence artifact —
its diff must stay empty) and `docs/Project_Introduction_Report v2.0.html`
(covered by the erratum policy, not live-edited).

## 2026-07-10 — Dashboard readability upgrade (eight features)

**Context:** User request: "add new features to the dashboard, make data more
readable with a suitable approach." A three-lens design panel (thesis
evidence / readability-UX / defense demo) proposed features independently; a
synthesis pass merged them into eight, all verified live before commit.

**Chose (per feature, with the defensible position):**

1. *Influence column* — nominal (EW) vs effective (FW) weight share as paired
   mini-bars per indicator. Makes the step-4 composition denominator visible:
   staleness visibly drains a feed's share into the fresh rows.
2. *Band ribbon + generated headline* — the 30/45/55/70 band thresholds drawn
   as a labeled ribbon (presentation-only, mirrors `FormatScore`), plus a
   one-line headline naming the strongest positive/negative contribution.
   Band label uses 2-point hysteresis so it cannot flicker on a boundary.
3. *Freshness clocks* — age readout + decay track spanning [0, 3.4×cadence]:
   the engine's exact decay geometry (pinned at 1.0 until 1×cadence, floor
   0.2 at 3.4×), demonstrable live.
4. *Chart interaction* — relative time axis, crosshair with keyboard fallback
   (tooltips never gate), right-edge value chips, freeze toggle (Space).
5. *Divergence pane* — FW−EW on a second zero-centered pane sharing the time
   axis (never dual-axis), amber bands wherever a stale feed existed: every
   divergence excursion is visibly anchored to a staleness episode (H3).
6. *Table semantics* — per-indicator units, de-emphasized raw values, 1 Hz
   digit throttle (geometry stays 4 Hz), pre-inversion ghost ring mirrored
   around 50 on VIX/P-E, gold "H2 extension" tag on Stochastic.
7. *Stream watchdog* — the dashboard applies the same staleness honesty to
   itself that the engine applies to feeds: no frames for >2.5 s dims the
   page and says so.
8. *Fault injection* — "inject outage 30s" per mock cadenced feed. The
   browser sends a single whitelisted control command; `Intermittent()`
   suppresses arrivals, which is indistinguishable (to the engine) from
   ordinary between-arrival silence. Explicitly labeled fault injection —
   standard experimental practice, not staging.

**Constraints honored:** `SignalConvergence.cs` (engine) untouched; all
derived metrics (shares, signed contributions, decay phase, age) computed
server-side in `Program.BuildFrame` from the engine's own snapshot, so the
"browser performs no indicator math" claim survives — the browser selects,
formats, and positions. Vanilla JS, no dependencies, light navy/gold theme.

**Alternatives rejected (by the synthesis pass):** per-row sparklines (8
canvases at 4 Hz = jank/memory risk; time dimension already on the main
chart), rolling-σ H3 stat tiles (least readable numbers on the page), event
log ticker (largest new machinery, story already covered), delta-card
sparkline (superseded by the divergence pane), projector-mode toggle (its
wins baked into base styles instead).

**Verification:** series palette validated in-browser with the design-system
validator (FW/EW adjacent CVD ΔE 80.9, all-pairs with the divergence navy
36.1, all ≥ the 12 target; contrast ≥ 3:1); all eight features exercised
live in the preview browser (outage countdown, share redistribution,
crosshair/keyboard, freeze, watchdog banner, inversion mirror 100.0→0.0);
38/38 tests pass.

## 2026-07-10 — Server-side chart-history replay on connect

**Chose:** `DashboardServer` retains the last 480 chart points (t, fw, ew,
divergence, staleCount — the browser ring buffer's exact shape) and sends
them as one `{type:"history"}` bundle to every new WebSocket connection,
before the existing last-frame replay. The client rebuilds its ring from the
bundle and dedupes the seam (the replayed frame duplicates the bundle tail).

**Alternatives:** (a) Client-only buffering (status quo) — a freshly opened
page starts with an empty chart and takes ~2 minutes to fill, which is dead
air in a 10-minute defense demo, and a reconnect leaves a visible gap;
(b) replaying all 480 retained frames as individual messages — 480 full DOM
render passes on connect for no benefit.

**Why:** The chart is the H3 exhibit; it should be full the moment the page
opens. The buffer is bounded (480 points), lock-guarded (broadcast thread vs
connection handshakes), and populated even with zero clients connected so
the first viewer still gets history. Verified: fresh page load showed 73
points spanning 20 s within a second of connect; zero duplicate and zero
out-of-order timestamps at the seam; 38/38 tests pass.

## 2026-07-11 — Normalization pipeline made inspectable ("math" row)

**Context:** Reviewer feedback: the "normalized contribution" bar is a black
box — RSI raw 41.69 → 41.6 looks like nothing happened, while MACD raw
−0.058 → 80.9 is the actual H1 contribution (incompatible units on a shared
scale). The step that does the work was invisible.

**Chose:** A per-indicator expandable "math" row under the normalized-bar
cell showing the live pipeline with substituted numbers:
raw → rolling window [min, max] (last N samples) → (raw − min)/(max − min)
× 100 = scaled → (inverse rows only) 100 − scaled = normalized. Flat windows
display "window is flat — engine defaults to 50".

**The window-bounds problem:** the engine's `RollingMinMaxNormalizer` state
is private and `SignalConvergence.cs` must stay diff-clean (H2 evidence
artifact). Instead of touching it, `Program.BuildFrame` replays the same raw
stream through an identical 50-sample shadow window — sound because one
`ConsensusDetailed` pass fires exactly one `BreakdownUpdated`, so both
windows see identical values in identical order. Honesty guard: each frame
carries `WindowValid`, true only when rescaling raw through the shadow
bounds reproduces the engine's own normalized output to <0.01; the browser
hides the bounds (with an explicit out-of-sync notice) whenever it is false,
so the dashboard can never show window bounds the engine didn't use.

**Alternatives rejected:** (a) exposing min/max from the engine — breaks the
frozen-artifact constraint for a display concern; (b) hover tooltip — gated
on pointer precision, useless on a projector; the expandable row persists on
screen while presenting; (c) recomputing normalization in the browser —
violates "the browser performs no indicator math".

**Verified live:** all 8 indicators reported `WindowValid=true`; an
independent rescale through the transmitted bounds matched the engine's
normalized value exactly, including the edge cases (raw at window min → 0.0,
flat VIX/P-E windows → 50). 38/38 tests pass.

## 2026-07-11 — Editorial reskin (off-white / terracotta / Georgia)

**Context:** Reviewer feedback: the dashboard chrome read as a dark-navy
template while the stated document aesthetic is editorial — off-white,
terracotta accents, serif headings. Apply the same taste to the dashboard.

**Chose:** Light masthead-style header (paper background, 2px ink rule,
Georgia serif title, italic serif subtitle), warm ink text palette
(`#262019` / `#6E6459`) replacing navy, terracotta `#B0472B` (~5:1 on paper)
as the single chrome accent — kicker labels, column headers, H2-extension
tag, freeze button, "math" toggle. Serif italic for the headline, footer,
and pipeline notes; monospaced tabular digits kept everywhere data is shown.
Band ribbon re-tinted as a warm diverging scale (cool bearish → neutral →
terracotta bullish). Influence bars now wear series identity (EW terracotta
at 0.45 opacity vs FW blue) instead of gray-vs-blue.

**Unchanged by design:** the data series palette (FW `#185FA5`, EW
`#D85A30`, divergence `#14213D`) — it matches the Python analysis figures
and passed the palette validator on 2026-07-10 on the same near-white chart
surface; the reskin touches chrome only (grid/axis ink warmed to
`#E7E0D4`/`#6E6459`). Status colors (fresh/aging/stale) untouched. The
inverse tag went neutral ink so terracotta stays reserved for accents, not
semantics that could be misread as the EW series.

**Verified:** served page/CSS/JS confirmed to be the new skin; build clean;
38/38 tests pass.

## 2026-07-11 — Regime chip: colored label + visible one-line reading

**Context:** Reviewer feedback: `REGIME: choppy` in the header was an
unexplained token. Requested a colored visual and a one-line explanation,
ideally noticeable when the regime shifts during a demo.

**Chose:** Display-only. The server already streams the regime string
(`RegimeLabel` in Program.cs: choppy / trend_up / trend_down / volatile;
"live" in live mode — the real feed is not classified). A JS presentation
map adds a glyph, a color class, and a one-line reading shown *below* the
label (e.g. "▲ trend up — sustained upward drift dominates the noise"),
always visible — no hover, per the standing projector rule. Colors follow
market convention: green up, red down, amber volatile, ink choppy — reusing
the status greens/reds is a deliberate trade-off; the directional glyph plus
header context disambiguates, and green-up/red-down is a stronger prior
than internal palette purity. On a regime change the chip pulses once
(1.6s terracotta fade, CSS animation restarted from JS) so shifts register
from across a room; the simulator re-rolls the regime every ~120 ticks, so
this fires naturally during a demo.

**Alternatives rejected:** hover tooltip (useless on a projector); a
full-width regime banner (too heavy for a header fact); classifying the
live feed's regime browser-side (browser computes nothing — the honest
label for live mode is "not classified").

## 2026-07-11 — Consensus band thresholds made numeric (engine's, not guessed)

**Context:** Reviewer feedback: "Lean bear" had no visible boundaries, and
suggested 20/40/60/80 bands. The engine's actual bands (`FormatScore` in
Program.cs, mirrored by the ribbon segment widths and the JS hysteresis
label since the ribbon was built) are **30 / 45 / 55 / 70**.

**Chose:** Show the engine's real thresholds, not the reviewer's guessed
round numbers — the dashboard must not display bands the engine doesn't
use. Added a numeric scale row (0 · 30 · 45 · 55 · 70 · 100) aligned to the
segment boundaries above the ribbon, and active-zone emphasis: the segment
containing the consensus renders at full tint while the others recede to
0.45 opacity, driven by the same hysteresis band label so it cannot flicker
on a boundary. Ribbon tooltip now names the thresholds and their source.

**Verified:** served HTML/CSS/JS carry the new markup; a 45-second WS
capture streamed only known regime labels; sample FW 45.3 sits in the
Neutral zone (≥45) as labeled. Build clean, 38/38 tests pass.


## 2026-07-11 — Ingestion handoff decoupled (bounded channel) + file replay adapter (Step 1 of infra plan)

**Context:** Reference-notebook query (per CLAUDE.md rule) prescribed bounded
lock-free buffers between ingestion and processing, with load shedding that
favors the freshest data. Inspection of the existing handoff found three
defects: (1) console I/O ran on the Binance WebSocket receive thread
(`onTick` → `TickReceived` → `Console.Write`), so a slow terminal could stall
the network read loop; (2) `System.Threading.Timer` could re-enter
`RecomputeConsensus` if a pass exceeded 250 ms — `SignalAggregator` and its
normalizer queues are not thread-safe; (3) `_prices.RemoveAt(0)` was O(n) per
tick. Separately, the live pipeline had never processed anything but
synthetic or ephemeral data (threat to validity).

**Chose:** `DataService` reworked around a bounded `Channel<Tick>` (capacity
4096 ≈ 10–40x Binance burst headroom; `SingleReader`; `DropOldest` load
shedding with an `Interlocked` shed counter surfaced as `DroppedTickCount` —
observable, never silent). The source thread's only obligation is a
non-blocking `TryWrite`. A single `PeriodicTimer`-driven processing loop owns
all mutable state (circular 500-price window + reused snapshot array — O(1)
eviction, no per-cycle allocation), drains the channel (capped per cycle so a
fast producer cannot starve the consensus cadence), recomputes consensus, and
exits only after a completed source is fully drained. Locks eliminated rather
than optimized; timer reentrancy structurally impossible. New
`FileReplayDataSource` (third acquisition strategy): auto-detects CSV
(`timestamp,symbol,price[,volume]`, epoch s/ms/µs/ns or ISO-8601) vs InfluxDB
line protocol; skips `#` comments and one header silently, counts other bad
lines in `MalformedLineCount`; paces `original` (wall-clock-anchored so error
does not accumulate; gaps clamped to 5 s), `fixed`, or `fast` (stress mode);
warmup prefix and replay remainder never overlap. Wired as `--replay <file>
[--pace ...] [--speed N]`, composable with `--web`. Committed a real
recording: 1,000 BTC/USDT trades from the Binance REST API (~299 s of market
activity) as `data/sample_btcusdt_ticks.csv` + a 25-row `.ilp` sibling.

**Alternatives rejected:** Kafka/Redpanda + Protobuf (out of thesis scope per
the infrastructure gap analysis); unbounded channel (unbounded memory under a
burst); `DropWrite`/`Wait` full-modes (would discard the newest price or
reintroduce producer blocking); keeping the lock (still couples source thread
to aggregation latency); any change to `SignalConvergence.cs` (its empty diff
is the H2 evidence artifact) or to the evaluation path.

**Verified:** Build clean; 38/38 tests pass. Fast replay: 1000/1000 ticks, 0
malformed, 0 shed, consensus computed, clean natural shutdown. Original
pacing at `--speed 60`: 5.8 s wall for a 298.8 s recording (≈4.98 s ideal +
startup). ILP replay: 25/25. Evaluation apparatus untouched, proven
empirically: fresh `--evaluate --seed 42` output matches the committed
pre-registered `runs/run_seed42.csv` in the header, all 3000 data rows, and
every trailer statistic (H1 1.6976, H3 0.9390) — the only differing line is
the embedded `started_at` wall-clock stamp.


## 2026-07-11 — Dashboard delivery decoupled: per-client outboxes + lock-free history ring (Step 2 of infra plan)

**Context:** Reference-notebook query (per CLAUDE.md rule) prescribed a
lock-free hot-tier ring so snapshot readers can never block the broadcast
writer, bounded per-consumer queues with load shedding for slow consumers,
and timestamp-keyed dedup for reconnect backfill. Inspection of
`DashboardServer.cs` found the backfill path racy and slow clients
mishandled: (1) a client was registered in `_clients` *before* its history
bundle was sent, so a 250 ms `Broadcast` could call `SendAsync` concurrently
with the bootstrap send on the same socket — WebSockets allow one outstanding
send, so the loser threw and the client was dropped or bootstrapped with a
gap; (2) every broadcast spawned a fire-and-forget send per client, so any
send outliving one cycle collided with the next and got the client
disconnected mid-hiccup instead of buffered; (3) history was a Queue behind a
lock shared by the broadcast path and connect snapshots. The client protocol
(app.js) already had the right dedup shape: a history message *replaces* the
chart ring, and the first live frame pops an exact-timestamp tail duplicate.

**Chose:** Mirror the Step 1 ingestion boundary on the egress side. Broadcast
now never touches a socket: it appends one point to a new `HistoryRing`
(seqlock — two interlocked increments per write, writer never blocks on
readers; readers retry, which at 4 Hz effectively never happens) and
`TryWrite`s the serialized frame into each client's bounded FIFO outbox
(capacity 256 ≈ 64 s, `DropOldest`, sheds observable via `ShedFrameCount`).
One writer task per client drains its outbox serially — exactly one
outstanding `SendAsync` per socket by construction, strict FIFO ordering.
Bootstrap goes through the same outbox: register first, then snapshot; a
frame broadcast in between lands before the history bundle *and* inside it
(history is appended before fan-out), which the client's replace-on-history
protocol renders gapless and duplicate-free. The reverse order would lose
frames irrecoverably. No client-side changes needed.

**Alternatives rejected:** snapshot-then-register (loses frames broadcast in
the window — an unpatchable gap); per-frame sequence numbers in the protocol
(replace-on-history already dedups; would change the wire format for
nothing); keeping the lock on history (writer must never wait on a
connecting client); unbounded outboxes (a stalled browser would grow server
memory without bound); disconnecting slow clients (a laggy viewer should
shed frames, not lose the session — the watchdog + backfill make shedding
invisible anyway).

**Verified:** Build clean; 38/38 tests pass. Live WebSocket probe against
`--simulated --web`: (T1) fresh connection receives the history bundle first
(24 points), then a live frame, then 12 frames in 2.9 s — 4 Hz cadence
intact; (T2) after a hard socket drop and 3 s gap, the reconnect received the
full grown buffer (47 ≥ 24 points) whose newest point was 0.0 s old — gap
patched to now; (T3) a peer that never read from its socket left a healthy
client's stream untouched (12 frames in 2.9 s). Engine files untouched:
`SignalConvergence.cs` diff remains empty (H2 evidence artifact).


## 2026-07-11 — Evaluation artifacts: run-manifest sidecars, look-ahead guard, summary schema v2 (Step 3 of infra plan)

**Context:** Reference-notebook query (per CLAUDE.md rule) on experiment
pipelines: batch in memory and flush once (the logger already did exactly
this — write-on-Dispose was kept); keep GC pressure down in the write path;
and, load-bearing for this step, pre-registered parameters must travel WITH
the run artifacts so analysis cannot drift after seeing data. Inspection
found the thresholds lived only as constants in analyze_evaluation.py, run
metadata only as fragile `# key=value` CSV trailer comments, and
evaluation_summary.json unversioned with no protocol provenance.

**Chose:** (1) `EvaluationLogger.Dispose` rewritten allocation-conscious —
values formatted via `TryFormat` into a stackalloc span through one reused
StringBuilder, 1 MB writer buffer, BOM-less UTF-8 — under a hard byte-
identity constraint, since the committed `runs/` CSVs are the pre-registered
evidence. (2) New `PreRegisteredProtocol` constants in the apparatus itself
(H1 3.0, H3 1.05, ≥5 seeds, H2 criterion) and a `.meta.json` sidecar per run
(seed, spec, variant, protocol, harness-computed summary stats) — additive;
the CSV format is untouched. (3) analyze_evaluation.py ingests sidecars with
three hard-error checks: look-ahead guard (sidecar protocol must equal the
script's), integrity (recomputed stats must match the manifest), consistency
(no duplicate seeds, no mixed variants); legacy CSVs without sidecars load
with a warning via trailer parsing. (4) evaluation_summary.json versioned
(schema 2.0) as a strict superset: all pre-existing keys keep meaning and
value, so Chapter 4 verbatim quotations stay valid; adds protocol block,
per-run provenance, generation timestamp. Committed
figures/evaluation_summary.json and figures_h2/ refreshed under the new
schema after proving value identity.

**Alternatives rejected:** Parquet for run artifacts (notebook recommends it
in general, but changing the artifact format would invalidate the byte-
reproducibility of the pre-registered runs mid-defence-prep — documented as
future work instead); async/streaming writes during the run loop (the
existing buffer-everything-write-once design already never blocks the
harness and is simpler to reason about for determinism); fabricating
sidecars for the committed 2026-07-03 runs (a sidecar stamped today beside
data generated then would be provenance theater — legacy runs stay legacy).

**Verified:** Build clean; 38/38 tests. Fresh `--evaluate --seed 42` CSV
differs from the committed run on exactly one line — the `started_at` wall
clock (even `duration_seconds` matched). Analysis over committed legacy
`runs/`: summary v2 shares every key/value with the committed summary
(deep-compare: zero differences), and all three regenerated PNGs are
byte-identical (pinned matplotlib 3.10.8/pandas 2.3.3/numpy 2.2.6 match
requirements.txt). Five fresh sidecar-bearing runs (seeds 42–46): 5 sidecars
detected, zero warnings, identical shared values. Tamper tests both rejected
with exit 1: threshold 3.0→2.5 tripped the look-ahead guard;
consensus_fw_std_dev 99.9 tripped the integrity check (recomputed 19.62).
BOM robustness fixed in load_sidecar (utf-8-sig) after the tamper harness
itself exposed it. runs_h2 (1 legacy run) still reports INCONCLUSIVE with
identical shared values; figures_h2 refreshed.

## 2026-07-11 — Test suite expanded to the infrastructure boundaries: 38 → 55 (Step 4 of infra plan)

**Context:** Steps 1–3 added three concurrency-bearing seams — the bounded
ingestion channel, the seqlock history ring with per-client outboxes, and
the file replay source — none of which had a single test. The existing 38
tests cover the signal engine (aggregator, normalizer, indicators,
evaluation determinism) but stop at the engine boundary. Step 4 of the
infrastructure plan: assert thread-safety and delivery properties of the
new plumbing, plus the requested normalizer edge cases and the 10%
feed-dropout scenario, without touching the engine.

**Chose:** 17 new tests (14 in a new InfrastructureTests.cs, 3 added to the
existing engine suite), asserting properties rather than timings. Ingestion
boundary (4): tick conservation under a 6000-tick burst (delivered + shed
== produced, newest ticks survive, FIFO order), everything delivered when
within capacity, producer handoff provably non-blocking against a stalled
consumer (50k TryWrites bounded at 1 s — generous on purpose: proves
non-blocking, not fast), and per-producer order preserved across 4
concurrent producers. FileReplayDataSource (5): CSV variants with
malformed-line counting, ILP tags/fields/fallbacks, epoch-unit
disambiguation (s/ms/µs/ns), strict warmup/remainder split at [t0, t0+5s)
with zero lookback, and Original-vs-Fast pacing on a 1 s recording.
HistoryRing (2): wraparound eviction oldest-first, and 200k appends racing
two snapshot readers with a torn-read canary (the same counter written to
Fw/Ew/Delta) — zero torn points, zero torn windows. Dashboard backfill (3):
real in-process Kestrel plus real ClientWebSocket — full-buffer replay on
connect and reconnect, gapless bootstrap seam under concurrent broadcasts
(tail duplicates allowed, skips forbidden), and a stalled client shedding
frames (ShedFrameCount > 0) while a healthy client still bootstraps. Engine
suite (3): normalizer window eviction with hand-checkable window-of-3
arithmetic (old extremes leave the scale), negative-value symmetry, and the
10% dropout scenario as a deterministic mechanism test — every 10th arrival
dropped under a virtual clock, freshness exactly 2/3 at each drop, cached
raw reused, recovery on the next real arrival. One InternalsVisibleTo line
lets the tests exercise HistoryRing directly.

**Alternatives rejected:** reflection into private state (brittle, couples
tests to field names — the InternalsVisibleTo line is honest about the
boundary); mocking the WebSocket layer for backfill tests (the bugs these
guard against — bootstrap ordering, concurrent sends — live in the real
socket path, so the tests boot the real server on a free port); asserting
the 10% dropout statistically over random drops (flaky by construction —
the deterministic every-10th variant pins exact freshness values instead);
tight latency bounds (timing asserts on shared hardware produce false
reds — bounds sit an order of magnitude above expected).

**Verified:** Build clean. 55/55 pass, run twice back-to-back to shake out
timing flakiness (~2 s per full run). Engine untouched: SignalConvergence.cs
diff still empty (H2 evidence artifact). README test counts corrected
(stale 33 → 55 in the repo tree line and Getting Started).

## 2026-07-17 — U1: Regime-conditioned weighting experiment (exploratory follow-up to the falsified H3)

**Context:** H3 found freshness weighting does not reduce consensus
variability (median EW/FW stddev ratio 0.953 < 1.05). A research pass over
the SignalConvergence notebook (56 sources: HMM regime detection, factor
models, ensemble combination) produced a diagnosis: naive weighting schemes
fail under indicator multicollinearity and regime-dependent signal efficacy —
freshness is a temporal-quality proxy, not an informational-quality proxy; a
signal can be fresh but structurally uninformative in the current volatility
state. The literature's remedy is a regime controller: filtered HMM state
probabilities modulating the weights.

**Chose:** New files only; the engine stays untouched. RegimeDetection.cs —
a deterministic 3-state diagonal-Gaussian HMM (Baum–Welch EM, quantile-based
initialization ranked by the volatility feature, states relabeled ascending
by mean volatility so index 2 is always "turbulent"), an online filter
exposing FILTERED probabilities only (smoothed probabilities condition on
future data — the lookahead mistake the literature warns about), a feature
extractor (percent log return + rolling 20-return sample stddev), and a
RegimeWeightPolicy that applies probability-blended weights through the
aggregator's existing public SetWeight seam. RegimeExperiment.cs — the
paired apparatus: the exact H1/H3 synthetic specification shared as code
(CreateBaselineIndicators extracted from EvaluationRunner; several members
widened private→internal, zero behavioral change), TWO aggregators over the
SAME indicator instances (the first pass per tick triggers any due feed
arrival; the second serves the identical cache with identical LastUpdate at
the identical virtual instant — only the weights differ), warmup → train
(HMM fitted offline on training features only) → measure protocol. Own CSV
schema + .meta.json sidecar in runs_regime/, marked exploratory — the
pre-registered analyze_evaluation.py pipeline never sees these runs. CLI:
--evaluate --regime [--train N]. Turbulent-state policy rotation (MACD
20→10, Momentum 10→5, RSI 15→20, %B 15→20, VIX 15→20; rows sum to 100) is a
demonstration fixture, not an optimized allocation.

**Alternatives rejected:** modifying weights inside the aggregator (breaks
the H2 evidence artifact; SetWeight already exists as the public seam);
duplicating the synthetic spec in the new apparatus (two copies drift —
extraction is provably behavior-identical instead); smoothed HMM inference
(lookahead); EM with random restarts (non-reproducible; the volatility
structure is strongly identifiable, quantile init suffices); an order-flow
imbalance indicator (requires lossless L2/L3 book data where feed gaps can
invert the inferred signal — beyond bachelor scope); on-chain metrics
(daily/block cadence suits macro positioning, not a 250 ms loop);
tree-ensemble aggregation (replaces the aggregation layer the thesis is
about — future-work prose only).

**Verified:** SignalConvergence.cs diff empty. The refactored harness
regenerates runs/run_seed42.csv byte-identically (diff over everything but
the two wall-clock trailer lines). 14 new tests: HMM filtered probabilities
form a distribution, regime separation, bitwise-deterministic fit, monotone
log-likelihood, volatility-ordered states, causal prefix-consistency;
extractor arithmetic hand-checked; policy blending + public-seam steering;
experiment determinism including artifact bytes; CSV/sidecar shape;
volatile-block tracking. Five-seed run (42–46, train 1500 / measure 1500):
the HMM tracks the synthetic volatile blocks at 98–100% turbulent-state
occupancy vs ~2% elsewhere; regime weighting is more stable than static on
EVERY seed — EW stddev ratio 1.006–1.018, median 1.015. Direction consistent
(unlike H3's 0.953), magnitude below H3's 1.05 bar; reported honestly as an
exploratory result.

## 2026-07-17 — U2: Put/Call sentiment feed — extension by configuration only

**Context:** The notebook research flagged sentiment as the cheapest new
indicator FAMILY, and its production cadence (daily) makes it the strongest
stress on the freshness mechanism — temporal heterogeneity is the point,
not new math.

**Chose:** No new type. A CadencedFeedIndicator registration at the demo
composition root: "Put/Call ratio", inverse like VIX (high ratio = fear),
45 s demo cadence (slowest in the system; production would be daily),
weight 10, mock CBOE-style drift clamped to [0.4, 1.5], extension-tagged
for the dashboard and automatically stallable for fault injection.
Demo-only — the pre-registered evaluation spec is untouched. Monotone
inverse mapping mirrors VIX; contrarian-at-extremes semantics documented as
future work. This is the third extension-mechanism data point: new type
(H2/Stochastic), new behavior through the public weight seam (U1), new feed
purely by configuration (U2).

**Alternatives rejected:** a PutCallRatioIndicator class (single-use
abstraction over a solved problem — CadencedFeedIndicator IS the strategy
for external feeds); FinBERT news sentiment (scraping + model-serving
infrastructure, flagged as compute-heavy by the sources); registering it in
the evaluation harness (touches the pre-registered spec for no H1/H3
benefit).

**Verified:** Demo startup lists nine indicators including Put/Call ratio;
engine diff still empty; full suite green.

## 2026-07-17 — U3: QuestDB persistence tier (record + replay), observer-only

**Context:** The TSDB notebook's recommendations map one-to-one onto
existing infrastructure: the replay source already speaks ILP, and the
bounded drop-oldest channel pattern is established at the ingestion
boundary. QuestDB at research scale: single node, WAL handles out-of-order
natively, SYMBOL type instead of tag cardinality, ILP-over-HTTP for error
reporting.

**Chose:** QuestDbPersistence.cs, new file. QuestDbTickRecorder subscribes
to DataService.TickReceived through its own bounded drop-oldest channel
(capacity 65536) so persistence can never stall the engine loop — the same
contract as the ingestion buffer; batches flush at 1,000 rows or a 1 s
linger over ILP/HTTP (/write?precision=n, nanosecond timestamps via
Ticks×100); flush failures are counted and reported once per failure streak,
rows dropped, never thrown or retried (an observer of the pipeline, not a
participant). QuestDbReplayDataSource is the fourth acquisition strategy:
one /exp CSV export into a temp file (quotes stripped), then parsing,
warmup-prefix consumption, and pacing delegate verbatim to
FileReplayDataSource — one replay implementation, two storage backends.
CLI: --record-questdb on the live/replay modes, --replay-questdb SYMBOL,
--questdb-url / --questdb-table. Table auto-creates from ILP with daily
partitions + WAL; retention (TTL 90 DAYS) and the 1-minute OHLC
materialized view ship as SQL in docs/QuestDB_Persistence.md.

**Alternatives rejected:** ILP over TCP (HTTP chosen for error reporting,
retry semantics, transaction control — per the sources); client-side
ordering (the WAL sorts out-of-order server-side); durability/retry queues
(research tool — complexity without thesis value); a bespoke parser for the
/exp CSV (delegation reuses the tested replay parser).

**Verified:** 4 new tests against a real in-process Kestrel stub standing in
for QuestDB: ILP line format and size-triggered batch ordering across
requests; unreachable-database failures counted, never thrown; producer
handoff provably non-blocking with a 100-slot buffer under 50k ticks of
backpressure (sheds oldest, counted); export→warmup-split→stream replay
with the symbol-filtered query asserted. 73/73 tests green. End-to-end
against a live QuestDB instance pending Docker/binary availability on this
machine — the two verification commands are documented in
docs/QuestDB_Persistence.md.
