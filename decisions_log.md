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
