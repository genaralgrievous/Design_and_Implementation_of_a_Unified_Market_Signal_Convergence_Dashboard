# Defense Q&A Preparation

Questions an examiner is likely to ask, with two-to-three-sentence answers.
Sources: decisions_log.md entries and Chapter 4. Rehearse these aloud; do not
read them.

## Architecture

**Why these seven indicators specifically?**
They were chosen as a *heterogeneity population*, not for predictive merit:
bounded (RSI) and unbounded (MACD) scales, direct and inverse semantics
(breadth vs VIX/P-E), tick-rate and slow jittered cadences. Any seven inputs
with those contrasts would test the same architectural claims; these have the
advantage of being standard and well-documented.

**Why Min-Max normalization instead of Z-scores?**
Min-Max needs no distributional assumption, adapts at window speed, and lands
directly on the 0–100 composition scale. Z-scores assume approximate
stationarity and normality within the window and still need a second mapping
to a bounded scale. The trade-off — sensitivity to window extremes and the
degenerate flat-window case — is measured and discussed openly (Section 4.2).

**Why the 0.2 freshness floor and the 3-cadence decay slope?**
Design constants, not fitted values: the floor encodes the position that old
information is degraded but not worthless (a total mute would make the
consensus jump discontinuously when a feed dies), and three cadences is the
point where data is unambiguously old. The evaluation measures the
mechanism's effect, not the optimality of these constants — tuning them is
future work.

**Isn't the aggregator trivially open-closed because you wrote it that way?**
The design intends it; the experiment *verifies* it, which is not the same
thing. Plenty of codebases intend an interface seam and still require a
switch-statement edit per new type. The evidence is mechanical — a frozen
baseline commit, one new indicator, an empty diff on the engine source
(blob hash unchanged) — and the exercise also proved the whole downstream
pipeline (logging, analysis, dashboard) absorbed an eighth indicator unseen.

## Evaluation methodology

**Why synthetic data instead of historical market data?**
Reproducibility and control. An examiner can re-run every number in Chapter 4
from a seed; historical data adds licensing friction and no experimental
control over regimes and feed timing. The cost is external validity, which
the thesis states rather than hides — the claims are about composition
architecture, not trading performance.

**Why is standard deviation the stability metric? A flat line has zero
variance and no information.**
True in general, bounded here: both configurations see identical inputs in
the same pass, so their stddev *ratio* isolates the weighting effect. The
deeper problem — that stability was the wrong virtue to demand of freshness
weighting — is exactly what the experiment surfaced, and it is discussed as a
construct-validity finding, not buried.

**Your H3 failed. Why should we trust the rest?**
Because the same pre-registered machinery produced both outcomes. Thresholds
were fixed before the runs, all five seeds are reported, and the analysis
pipeline refuses post-hoc-friendly inputs (fewer than five runs, mixed
indicator sets, duplicate seeds). A falsified hypothesis under that regime is
evidence the regime works.

**Why did freshness weighting increase variance?**
A stale indicator's contribution is frozen — ballast that damps the
composite. Down-weighting it re-concentrates weight on fast-moving
price-derived indicators, which track tick noise. Reliability-weighting buys
responsiveness, not smoothness; the two were conflated in the original
hypothesis and the data separated them.

**Why a virtual clock — isn't that unrealistic?**
The opposite: it is what makes temporal behavior *testable at all*. In a
tight loop, wall-clock time barely advances, so nothing ever goes stale and
freshness code is dead code under test. The clock defaults to system UTC in
production paths; the harness substitutes simulated time so that a
15-second cadence unfolds identically on every run.

**Could you have gotten H1 to pass by picking a friendly window size?**
The window (50), the thresholds (3.0, 1.05), and the regime schedule were
committed in writing before any run, and the decisions log records the
refusal to retrofit the normalizer after the VIX degeneracy was observed.
Per-run H1 ratios (1.61–1.70) are far from the threshold, so no plausible
tuning story is needed to explain the margin.

**What would change at production scale?**
Three things first: the price buffer and normalizers would need lock-free or
sharded structures under real tick volumes; external feeds would need real
adapters with authentication, retry, and gap-fill; and weights should become
adaptive. The composition pipeline itself — normalize, invert,
freshness-weight, compose — is O(indicators) per cycle and is not the
bottleneck.

## Implementation details worth owning proactively

**The locale bug.** Culture-sensitive `double.Parse` on a Turkish-locale
machine read Binance's `"62244.87"` as ~6.2 trillion (dot taken as a
thousands separator). Fixed by pinning `CultureInfo.InvariantCulture` at
every parse and format boundary; the CSV pipeline was already
invariant-culture. Worth telling because it shows the difference between
"works on my machine" and reproducibility discipline.

**Terminology erratum.** The approval documents say "variance ratio"; the
pre-registered code computes a standard-deviation ratio. Results fail the
threshold under both readings (0.953 stddev ratio ≡ 0.909 variance ratio),
so no verdict depends on it; the thesis standardizes on stddev and footnotes
the erratum rather than silently rewriting the pre-registered document.

**Why is the dashboard evidence and not decoration?**
It renders the identical `ConsensusDetailed` decomposition the evaluation
logs — no math in the browser — so it is a live view of the measured system,
not a simulation of it. In the defense it serves one scripted moment: watch a
slow feed's freshness decay and the FW/EW divergence move away from zero.

## Logistics for the defense

- Live demo: `dotnet run -- --simulated --web` → http://localhost:5088
  (no network needed). Backup: pre-recorded video (to do) and the standalone
  HTML report's embedded simulation as last resort.
- The one-command evidence chain: `git diff 1731efa..166a0d7 --
  src/SignalConvergence/SignalConvergence.cs` (empty) for H2;
  `python analyze_evaluation.py ../runs --output ../figures` for H1/H3.
