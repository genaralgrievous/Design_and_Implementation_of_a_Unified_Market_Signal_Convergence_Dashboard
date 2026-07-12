# Evaluation Pipeline — End-to-end workflow

This is the complete pipeline that turns your simulation into thesis evidence.
Three pieces work together: the C# logger captures data, the Python script
analyzes it, and the resulting figures and statistics go directly into
Chapter 4 of the thesis.

```
┌─────────────────────┐   produces   ┌─────────────────┐   consumed by   ┌──────────────────────────┐
│ SignalAggregator    │ ───────────> │  CSV file(s)    │ ──────────────> │ analyze_evaluation.py    │
│ + EvaluationLogger  │              │  one per run    │                 │ (this directory)         │
│ (C# .NET)           │              │  ./runs/*.csv   │                 │                          │
└─────────────────────┘              └─────────────────┘                 └──────────────────────────┘
                                                                                    │
                                                                                    ▼
                                                                  ┌────────────────────────────────┐
                                                                  │ figures + evaluation_summary.json │
                                                                  │ → thesis Chapter 4                │
                                                                  └────────────────────────────────┘
```

## Step-by-step usage

### 1. Run the C# evaluation harness

In the C# project, add a third mode to `Program.cs` alongside `--simulated`
and `--live`:

```bash
dotnet run -- --evaluate --ticks 3000 --seed 42 --output runs/run_seed42.csv
```

Run this five times with different `--seed` values (42, 43, 44, 45, 46) to
produce five independent experimental runs. Save them all into a `runs/`
directory. This is your raw experimental dataset.

### 2. Set up the Python environment

```bash
python3 -m venv venv
source venv/bin/activate         # on Windows: venv\Scripts\activate
pip install pandas matplotlib numpy
```

You only need to do this once. Future runs reuse the same virtual environment.

### 3. Run the analysis

```bash
python analyze_evaluation.py ./runs --output ./figures
```

This produces:
- `figures/h1_normalization_distributions.png` — boxplot of per-indicator
  normalized contributions across all runs. **Figure 4.1 in the thesis.**
- `figures/h3_consensus_traces.png` — overlaid traces of freshness-weighted
  and equal-weighted consensus from run 1. **Figure 4.2 in the thesis.**
- `figures/h3_variance_comparison.png` — bar chart of consensus standard
  deviation per run, both configurations. **Figure 4.3 in the thesis.**
- `figures/evaluation_summary.json` — all numerical results in
  machine-readable form. Used to populate the tables in Chapter 4.

The console output shows the verdict for each hypothesis. Save this output
to a text file — you will quote specific numbers from it in the thesis.

## Run manifests and the pre-registration guard

Each harness run also writes a machine-readable sidecar beside its CSV —
`run_seed42.csv` gets `run_seed42.meta.json` — containing the run identity
(seed, tick counts, variant), the synthetic-data parameters, the
harness-computed summary statistics, and the **pre-registered protocol**
(the H1/H3 thresholds and the ≥5-seed rule, defined once in
`PreRegisteredProtocol` in `EvaluationLogger.cs`).

The analysis script uses the sidecars for three checks, each a hard error:

1. **Look-ahead guard** — the thresholds in every sidecar must equal the
   thresholds the script is about to apply. The goalposts cannot silently
   move between data generation and analysis.
2. **Integrity** — the script recomputes each run's summary statistics and
   requires agreement with the sidecar; a mismatch means the CSV and its
   manifest no longer describe the same run.
3. **Consistency** — duplicate seeds and mixed variants
   (baseline vs `h2_extension`) are rejected.

CSVs without a sidecar (the original committed runs pre-date sidecars) are
accepted with a "legacy artifact" warning; their metadata comes from the CSV
trailer comments as before.

`evaluation_summary.json` is versioned (`schema_version: "2.0"`) and is a
strict superset of the original schema: every pre-existing key keeps its
meaning and value (Chapter 4 quotations remain valid verbatim), with the
protocol block, per-run provenance, and generation timestamp added.

## Configuration knobs

Three thresholds in `analyze_evaluation.py` you may want to tune *before*
running the analysis (not after, to avoid p-hacking):

| Constant | Default | Meaning |
|---|---|---|
| `H1_RATIO_THRESHOLD` | 3.0 | max/min ratio of per-indicator stddev for H1 support |
| `H3_MEANINGFUL_IMPROVEMENT` | 1.05 | min consensus stddev ratio (EW/FW) for H3 support |

If you change a threshold, document the change *and the reason* in the
thesis evaluation chapter. Examiners notice when thresholds are tuned
after seeing data. Note that the sidecar guard enforces this mechanically:
analysis against existing sidecar-bearing runs fails if the script's
thresholds no longer match the ones the data was generated under — a
changed protocol requires regenerating the runs under the new protocol,
which is exactly the paper trail pre-registration demands.

## What this pipeline does NOT do

The pipeline reports numbers and produces figures. It does not write the
evaluation chapter for you, and it does not interpret edge cases. Three
situations require human judgment:

**Partial H1 support.** If most indicators' stddevs are comparable but one
is wildly different, the pipeline reports the max/min ratio honestly, but
the thesis needs to discuss *why* that indicator is an outlier and what it
means for the normalization claim. The pipeline cannot do this.

**Borderline H3 results.** If the stddev ratio is close to the threshold
(1.03–1.08 range), the pipeline reports "not supported" by the threshold
but the thesis must discuss whether this is a genuine null result or
whether more data would clarify the picture.

**Regime-dependent behavior.** The pipeline aggregates across the whole
run. If freshness weighting helps in volatile regimes but hurts in trending
regimes (a plausible scenario), the aggregate may obscure this. To
investigate, slice the CSV by `regime` column and rerun the analysis on
each subset — the pipeline supports this without modification because each
subset is just another set of CSV files.

## Reproducibility checklist for the thesis chapter

Whatever you report in Chapter 4 should be reproducible by your examiner if
they re-run your code. To make this concrete, document in the chapter:

1. The exact synthetic data parameters (regime durations, volatility levels)
2. The five random seeds used
3. The threshold values used for H1 and H3
4. The Python and library versions (`pip freeze > requirements.txt`)
5. The command line that produced each figure

Examiners rarely actually rerun student code, but having the recipe
*present* is a quality signal that examiners do notice.
