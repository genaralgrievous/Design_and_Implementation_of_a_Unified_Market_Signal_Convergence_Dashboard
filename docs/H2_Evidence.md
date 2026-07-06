# H2 Evidence — Architectural Extensibility

**Hypothesis (pre-committed):** The Strategy Pattern implementation satisfies
the Open-Closed Principle as a verifiable property. *Supported if:* the git
diff of the aggregator source across the add-a-novel-indicator exercise is
empty.

**Verdict: SUPPORTED.** The aggregator source is byte-identical before and
after the experiment.

---

## Protocol

1. All prior work was committed, freezing the baseline. The novel indicator —
   a Stochastic Oscillator, chosen per the continuation plan for its
   non-trivial computation — did not exist anywhere in the codebase at the
   baseline (verifiable: `git grep -i stochastic 1731efa -- src` returns
   nothing).
2. The indicator was implemented **in a new file**
   (`src/SignalConvergence/StochasticIndicator.cs`), subclassing the existing
   `IndicatorBase` and touching only the public extension surface.
3. It was registered with the aggregator in the demo composition root
   (`Program.cs`) and behind an explicit `--h2` flag in the evaluation
   harness (`EvaluationRunner.cs`), leaving the pre-registered
   seven-indicator specification as the default.
4. The full system was run (38/38 unit tests; a 3,000-tick evaluation run
   with the eighth indicator active), then the diff was measured.

## The measurement

| | |
|---|---|
| Baseline commit | `1731efad00681f3b7007b5272ac3b70d6abd333f` |
| Experiment commit | `166a0d7` |
| Diff command | `git diff 1731efa..166a0d7 -- src/SignalConvergence/SignalConvergence.cs` |
| Diff output | **empty** |
| Aggregator blob hash (baseline) | `7ed3cc738979313c19068b943a191e6c12154580` |
| Aggregator blob hash (after) | `7ed3cc738979313c19068b943a191e6c12154580` |

`SignalConvergence.cs` contains `SignalAggregator` plus the `IIndicator`
contract, `IndicatorBase`, and the normalizer — none of it changed. The files
that did change are exactly the ones the Open-Closed Principle predicts:
the new indicator file, the two composition roots that *choose* what to
register, and the test suite.

## What "run the system" produced

- `dotnet test` — 38/38 passing, including
  `Novel_Indicator_Registers_And_Contributes_Without_Aggregator_Changes`,
  which registers the real `StochasticIndicator` and asserts it contributes
  to the consensus through the unmodified aggregator.
- `dotnet run -- --evaluate --ticks 3000 --seed 42 --h2` — a full evaluation
  run with the eighth indicator active (`runs_h2/run_h2_seed42.csv`). The
  Python pipeline detects exactly one indicator key outside the original
  seven (`stoch`) and — by design — reports that single off-protocol run as
  INCONCLUSIVE for H1/H3 rather than mixing it into the pre-registered
  five-seed dataset.

## Threats to validity (for the thesis text)

- The exercise was performed by someone familiar with the codebase; it
  measures the *architecture's* extension surface, not a newcomer's effort.
- One indicator type was added; the claim generalizes only to indicators
  expressible through `IIndicator`'s contract (price series in, scalar out,
  cadence metadata). An indicator needing, say, order-book depth would
  require a contract change — that boundary belongs in Section 3.7.
