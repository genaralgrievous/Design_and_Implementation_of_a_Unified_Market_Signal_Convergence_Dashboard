"""
Thesis evaluation analysis pipeline.

Consumes CSV files produced by the C# EvaluationLogger and produces:
  - Per-hypothesis numerical results
  - Figures suitable for direct inclusion in the thesis evaluation chapter
  - A summary JSON file with all metrics for cross-reference

Usage:
    python analyze_evaluation.py <input_csv_dir> [--output <output_dir>]

Example:
    python analyze_evaluation.py ./runs --output ./figures

Expected input: CSV files following the schema documented in EvaluationLogger.cs
(columns: tick, timestamp_utc, price, regime, <indicator>_raw, <indicator>_normalized,
<indicator>_freshness, consensus_freshness_weighted, consensus_equal_weighted).

The script processes each CSV file as a separate experimental run (different
random seeds) and aggregates results across runs for statistical robustness.
"""

import argparse
import json
import math
import re
import sys
from datetime import datetime, timezone
from pathlib import Path
from statistics import mean, median, stdev

import pandas as pd
import matplotlib.pyplot as plt
import numpy as np


# ============================================================================
# Configuration
# ============================================================================

# H1 threshold: max/min ratio of per-indicator normalized stddev.
# A ratio below this means normalization successfully equalized indicator scales.
H1_RATIO_THRESHOLD = 3.0

# H3 threshold: ratio of equal-weighted to freshness-weighted consensus stddev.
# A ratio above 1.0 means freshness weighting produces a lower stddev.
# 1.05 is the minimum we consider "meaningfully more stable" — anything smaller
# is within run-to-run noise. NOTE: this is a ratio of standard deviations,
# not variances (the equivalent variance-ratio threshold would be 1.1025).
H3_MEANINGFUL_IMPROVEMENT = 1.05

# The pre-committed protocol requires at least this many independent seeds
# before an H3 verdict may be declared. Fewer runs -> INCONCLUSIVE, never
# SUPPORTED/NOT SUPPORTED.
MIN_RUNS = 5

# H2 is structural, not statistical — mirrors PreRegisteredProtocol.H2Criterion
# in EvaluationLogger.cs; the evidence document is docs/H2_Evidence.md.
H2_CRITERION = (
    "empty git diff on the aggregation engine (SignalConvergence.cs) "
    "after registering a novel indicator at the composition root"
)

# Version of the evaluation_summary.json schema this script emits. 2.0 is a
# strict superset of the original (unversioned) schema: every pre-existing
# key keeps its meaning and value; new top-level keys are additive.
SUMMARY_SCHEMA_VERSION = "2.0"

# Absolute tolerance when cross-checking this script's statistics against the
# harness-computed values in a run's .meta.json sidecar (sidecar values are
# rounded to 6 decimals, so genuine agreement lands well inside 1e-5).
SIDECAR_STAT_TOLERANCE = 1e-5

# Plot styling — matches the navy-and-gold thesis aesthetic
COLOR_FRESHNESS_WEIGHTED = "#185FA5"
COLOR_EQUAL_WEIGHTED = "#D85A30"
COLOR_GRID = "#E8E5DD"
COLOR_TEXT = "#14213D"

plt.rcParams.update({
    "font.family": "serif",
    "font.size": 10,
    "axes.titlesize": 11,
    "axes.labelsize": 10,
    "axes.edgecolor": COLOR_TEXT,
    "axes.linewidth": 0.6,
    "grid.color": COLOR_GRID,
    "grid.linewidth": 0.5,
    "figure.facecolor": "white",
    "axes.facecolor": "white",
})


# ============================================================================
# Loading
# ============================================================================

def load_run(csv_path: Path) -> pd.DataFrame:
    """Load a single experimental run, skipping the trailing comment block."""
    rows = []
    with open(csv_path, "r", encoding="utf-8") as f:
        for line in f:
            line = line.rstrip("\n")
            if line.startswith("#") or not line.strip():
                continue
            rows.append(line)
    from io import StringIO
    df = pd.read_csv(StringIO("\n".join(rows)))
    df["_source"] = csv_path.name
    return df


def discover_indicators(df: pd.DataFrame) -> list[str]:
    """Identify indicator names by inspecting *_normalized columns."""
    return sorted(
        col[:-len("_normalized")]
        for col in df.columns
        if col.endswith("_normalized")
    )


def load_run_meta(csv_path: Path) -> dict:
    """Parse the trailing '# key=value' comment block the C# logger appends."""
    meta = {}
    with open(csv_path, "r", encoding="utf-8") as f:
        for line in f:
            if line.startswith("#") and "=" in line:
                key, value = line[1:].split("=", 1)
                meta[key.strip()] = value.strip()
    return meta


def load_sidecar(csv_path: Path) -> dict | None:
    """
    Load the .meta.json sidecar the C# harness writes beside each CSV
    (schema documented in EvaluationLogger.cs). Returns None for legacy
    artifacts generated before sidecars existed — those fall back to the
    CSV trailer comments.
    """
    sidecar_path = csv_path.with_suffix(".meta.json")
    if not sidecar_path.exists():
        return None
    # utf-8-sig: tolerate a BOM from hand-editing (e.g. Notepad); the C#
    # harness itself writes BOM-less UTF-8.
    with open(sidecar_path, "r", encoding="utf-8-sig") as f:
        return json.load(f)


def check_sidecar_protocol(sidecar: dict, fname: str) -> list[str]:
    """
    Look-ahead guard: every run artifact carries the protocol it was
    generated under. If the thresholds this script would apply differ from
    the thresholds committed into the artifact, the analysis must fail
    loudly — the goalposts cannot move after the data has been seen.
    """
    errors = []
    proto = sidecar.get("pre_registered_protocol", {})
    expected = {
        "h1_max_min_std_dev_ratio_threshold": H1_RATIO_THRESHOLD,
        "h3_std_dev_ratio_threshold": H3_MEANINGFUL_IMPROVEMENT,
        "min_runs_for_verdict": MIN_RUNS,
    }
    for key, script_value in expected.items():
        artifact_value = proto.get(key)
        if artifact_value is None or float(artifact_value) != float(script_value):
            errors.append(
                f"{fname}: pre-registered {key} in sidecar is "
                f"{artifact_value!r} but this script would apply "
                f"{script_value!r} — protocol drift between data generation "
                "and analysis (look-ahead guard)")
    return errors


def check_sidecar_statistics(df: pd.DataFrame, sidecar: dict, fname: str) -> list[str]:
    """
    Artifact integrity: the harness computed summary statistics from the data
    it wrote; recompute them here and require agreement. A mismatch means the
    CSV and its manifest no longer describe the same run.
    """
    errors = []
    s = sidecar.get("summary", {})

    def close(a, b):
        return math.isclose(a, b, rel_tol=0.0, abs_tol=SIDECAR_STAT_TOLERANCE)

    checks = [
        ("consensus_fw_std_dev", float(df["consensus_freshness_weighted"].std())),
        ("consensus_ew_std_dev", float(df["consensus_equal_weighted"].std())),
    ]
    for key, computed in checks:
        if key in s and not close(float(s[key]), computed):
            errors.append(
                f"{fname}: sidecar {key}={s[key]} but recomputed value is "
                f"{computed:.6f} — CSV and manifest disagree")

    for ind, declared in s.get("per_indicator_normalized_std_dev", {}).items():
        col = f"{ind}_normalized"
        if col not in df.columns:
            errors.append(f"{fname}: sidecar lists indicator '{ind}' absent from CSV")
            continue
        computed = float(df[col].std())
        if not close(float(declared), computed):
            errors.append(
                f"{fname}: sidecar stddev for '{ind}'={declared} but "
                f"recomputed value is {computed:.6f} — CSV and manifest disagree")
    return errors


def validate_runs(runs: list[pd.DataFrame],
                  csv_files: list[Path],
                  sidecars: list[dict | None]):
    """
    Enforce the pre-committed experimental protocol before any statistics
    are computed. A contaminated runs directory (duplicate seeds, leftover
    smoke-test runs, mixed indicator sets) must fail loudly, not silently
    shift the medians. Runs with .meta.json sidecars additionally get the
    look-ahead guard (protocol match) and an integrity cross-check.
    """
    errors = []

    run_ids = [load_run_meta(f).get("run_id", f.name) for f in csv_files]
    if len(set(run_ids)) != len(run_ids):
        errors.append(f"duplicate run_id among input CSVs: {run_ids}")

    tick_counts = {len(r) for r in runs}
    if len(tick_counts) > 1:
        errors.append(
            f"inconsistent tick counts across runs: {sorted(tick_counts)} "
            "— remove smoke-test or partial runs from the input directory")

    indicator_sets = {tuple(discover_indicators(r)) for r in runs}
    if len(indicator_sets) > 1:
        errors.append(
            f"runs contain different indicator sets: {indicator_sets} "
            "— do not mix pre- and post-H2 experiment data in one analysis")

    # Sidecar-carried checks (new artifacts; legacy runs fall back to trailers).
    seeds = [s["seed"] for s in sidecars if s is not None and "seed" in s]
    if len(set(seeds)) != len(seeds):
        errors.append(f"duplicate seeds among sidecar-bearing runs: {seeds}")

    variants = {s.get("variant") for s in sidecars if s is not None}
    if len(variants) > 1:
        errors.append(
            f"runs mix experiment variants {sorted(variants)} "
            "— baseline and h2_extension data must be analyzed separately")

    for df, f, sidecar in zip(runs, csv_files, sidecars):
        if sidecar is None:
            print(
                f"WARNING: {f.name} has no .meta.json sidecar (legacy "
                "artifact) — metadata taken from CSV trailer comments; "
                "protocol and integrity checks skipped for this run.",
                file=sys.stderr)
            continue
        errors.extend(check_sidecar_protocol(sidecar, f.name))
        errors.extend(check_sidecar_statistics(df, sidecar, f.name))

    if errors:
        for e in errors:
            print(f"ERROR: {e}", file=sys.stderr)
        sys.exit(1)

    if len(runs) < MIN_RUNS:
        print(
            f"WARNING: only {len(runs)} run(s) supplied; the pre-committed "
            f"protocol requires >= {MIN_RUNS} seeds. Hypothesis verdicts "
            "will be reported as INCONCLUSIVE.", file=sys.stderr)


def run_manifest_entries(csv_files: list[Path],
                         sidecars: list[dict | None]) -> list[dict]:
    """Per-run provenance for the summary JSON: sidecar-sourced when
    available, otherwise reconstructed from the CSV trailer comments."""
    entries = []
    for f, sidecar in zip(csv_files, sidecars):
        if sidecar is not None:
            entries.append({
                "file": f.name,
                "metadata_source": "sidecar",
                "run_id": sidecar.get("run_id"),
                "seed": sidecar.get("seed"),
                "variant": sidecar.get("variant"),
                "recorded_ticks": sidecar.get("recorded_ticks"),
                "warmup_ticks": sidecar.get("warmup_ticks"),
                "tick_interval_ms": sidecar.get("tick_interval_ms"),
                "started_at_utc": sidecar.get("started_at_utc"),
            })
        else:
            meta = load_run_meta(f)
            run_id = meta.get("run_id", f.name)
            seed_match = re.search(r"seed(\d+)", run_id)
            entries.append({
                "file": f.name,
                "metadata_source": "csv_trailer (legacy artifact)",
                "run_id": run_id,
                "seed": int(seed_match.group(1)) if seed_match else None,
                "started_at_utc": meta.get("started_at"),
                "tick_count": int(meta["tick_count"]) if "tick_count" in meta else None,
            })
    return entries


# ============================================================================
# H1 — Normalization effectiveness
# ============================================================================

def analyze_h1(runs: list[pd.DataFrame]) -> dict:
    """
    Per-indicator stddev of normalized contributions across the whole run.
    H1 is supported if max/min ratio < H1_RATIO_THRESHOLD across indicators.
    """
    indicators = discover_indicators(runs[0])

    per_run_stddevs = []  # list of {indicator: stddev} dicts, one per run
    for df in runs:
        stddevs = {ind: df[f"{ind}_normalized"].std() for ind in indicators}
        per_run_stddevs.append(stddevs)

    # Aggregate across runs: median stddev per indicator
    aggregated = {
        ind: float(median(d[ind] for d in per_run_stddevs))
        for ind in indicators
    }

    max_stddev = max(aggregated.values())
    min_stddev = min(aggregated.values())
    ratio = max_stddev / min_stddev if min_stddev > 0 else float("inf")

    n = len(runs)
    conclusive = n >= MIN_RUNS
    if not conclusive:
        verdict = (
            f"H1 INCONCLUSIVE — only {n} run(s); the pre-committed protocol "
            f"requires >= {MIN_RUNS} seeds"
        )
    else:
        verdict = (
            f"H1 {'SUPPORTED' if ratio < H1_RATIO_THRESHOLD else 'NOT SUPPORTED'} — "
            f"max/min ratio {ratio:.2f} "
            f"({'below' if ratio < H1_RATIO_THRESHOLD else 'above'} "
            f"threshold {H1_RATIO_THRESHOLD})"
        )

    return {
        "hypothesis": "H1 — Normalization Effectiveness",
        "threshold": H1_RATIO_THRESHOLD,
        "runs": n,
        "per_indicator_stddev_median": aggregated,
        "max_stddev": float(max_stddev),
        "min_stddev": float(min_stddev),
        "max_to_min_ratio": float(ratio),
        "supported": bool(conclusive and ratio < H1_RATIO_THRESHOLD),
        "conclusive": conclusive,
        "verdict": verdict,
    }


def plot_h1(runs: list[pd.DataFrame], output_path: Path):
    """Boxplot of per-indicator normalized values across all runs."""
    indicators = discover_indicators(runs[0])
    combined = pd.concat(runs, ignore_index=True)

    data = [combined[f"{ind}_normalized"].dropna().values for ind in indicators]

    fig, ax = plt.subplots(figsize=(7, 4))
    bp = ax.boxplot(
        data,
        tick_labels=indicators,
        patch_artist=True,
        widths=0.6,
        medianprops={"color": COLOR_TEXT, "linewidth": 1.2},
    )
    for patch in bp["boxes"]:
        patch.set_facecolor("#B5D4F4")
        patch.set_edgecolor(COLOR_FRESHNESS_WEIGHTED)
        patch.set_linewidth(0.6)

    ax.set_ylabel("Normalized contribution (0–100)")
    ax.set_title("H1 — Normalized contribution distributions across indicators")
    ax.axhline(50, color=COLOR_GRID, linestyle="--", linewidth=0.5)
    ax.set_ylim(-5, 105)
    ax.grid(True, axis="y", linewidth=0.4)
    ax.set_axisbelow(True)
    plt.xticks(rotation=30, ha="right")
    plt.tight_layout()
    plt.savefig(output_path, dpi=200, bbox_inches="tight")
    plt.close()


# ============================================================================
# H2 — Extensibility (handled in thesis prose; pipeline reports the git evidence)
# ============================================================================

def analyze_h2(runs: list[pd.DataFrame]) -> dict:
    """
    H2 is verified structurally, not statistically. The pipeline confirms that
    the experimental data includes a novel indicator (the Stochastic Oscillator,
    or whatever was added during the H2 experiment) by inspecting columns.
    """
    indicators = discover_indicators(runs[0])
    novel_indicators_in_data = [
        ind for ind in indicators
        if ind.lower() not in {"rsi", "macd", "bb", "mom",
                                "adv", "pe", "vix"}
    ]

    return {
        "hypothesis": "H2 — Architectural Extensibility",
        "indicators_in_evaluation": indicators,
        "novel_indicators_detected": novel_indicators_in_data,
        "supported_by_data": len(novel_indicators_in_data) > 0,
        "verdict": (
            "H2 evidence requires version-control diff of SignalAggregator.cs "
            "before and after adding a new indicator. The pipeline can confirm "
            f"the evaluation data includes {len(novel_indicators_in_data)} novel "
            "indicator(s) beyond the original seven, which is necessary but not "
            "sufficient evidence — the diff inspection itself is documented in "
            "the thesis evaluation chapter, Section 4.3."
        ),
    }


# ============================================================================
# H3 — Composition stability
# ============================================================================

def analyze_h3(runs: list[pd.DataFrame]) -> dict:
    """
    Compare consensus_freshness_weighted vs consensus_equal_weighted variance.
    Supported if equal-weighted stddev / freshness-weighted stddev > threshold.
    """
    per_run_stddevs = []
    for df in runs:
        fw_std = float(df["consensus_freshness_weighted"].std())
        ew_std = float(df["consensus_equal_weighted"].std())
        per_run_stddevs.append({
            "run": df["_source"].iloc[0],
            "fw_stddev": fw_std,
            "ew_stddev": ew_std,
            "ratio": ew_std / fw_std if fw_std > 0 else float("inf"),
        })

    median_fw = float(median(r["fw_stddev"] for r in per_run_stddevs))
    median_ew = float(median(r["ew_stddev"] for r in per_run_stddevs))
    median_ratio = float(median(r["ratio"] for r in per_run_stddevs))
    range_ratio = (
        float(min(r["ratio"] for r in per_run_stddevs)),
        float(max(r["ratio"] for r in per_run_stddevs)),
    )

    n = len(per_run_stddevs)
    conclusive = n >= MIN_RUNS
    if not conclusive:
        verdict = (
            f"H3 INCONCLUSIVE — only {n} run(s); the pre-committed protocol "
            f"requires >= {MIN_RUNS} seeds before a verdict may be declared"
        )
    else:
        verdict = (
            f"H3 {'SUPPORTED' if median_ratio > H3_MEANINGFUL_IMPROVEMENT else 'NOT SUPPORTED'} — "
            f"median EW/FW consensus stddev ratio {median_ratio:.3f} across {n} runs "
            f"(range: {range_ratio[0]:.3f}–{range_ratio[1]:.3f}; "
            f"threshold for meaningful improvement: {H3_MEANINGFUL_IMPROVEMENT})"
        )

    return {
        "hypothesis": "H3 — Composition Stability",
        "threshold": H3_MEANINGFUL_IMPROVEMENT,
        "runs": n,
        "per_run": per_run_stddevs,
        "median_freshness_weighted_stddev": median_fw,
        "median_equal_weighted_stddev": median_ew,
        "median_stddev_ratio_ew_over_fw": median_ratio,
        "ratio_range_across_runs": range_ratio,
        "supported": bool(conclusive and median_ratio > H3_MEANINGFUL_IMPROVEMENT),
        "conclusive": conclusive,
        "verdict": verdict,
    }


def plot_h3_paired_traces(runs: list[pd.DataFrame], output_path: Path):
    """
    Side-by-side traces of freshness-weighted vs equal-weighted consensus
    for the first run in the set. The thesis chapter uses this to visualize
    the variance difference qualitatively.
    """
    df = runs[0].copy()
    fig, ax = plt.subplots(figsize=(8, 3.5))

    ax.plot(
        df["tick"], df["consensus_equal_weighted"],
        label="Equal-weighted (baseline)",
        color=COLOR_EQUAL_WEIGHTED, linewidth=1.2, alpha=0.8,
    )
    ax.plot(
        df["tick"], df["consensus_freshness_weighted"],
        label="Freshness-weighted (proposed)",
        color=COLOR_FRESHNESS_WEIGHTED, linewidth=1.4,
    )

    ax.set_xlabel("Tick")
    ax.set_ylabel("Consensus score")
    ax.set_title("H3 — Consensus traces under both weighting configurations (run 1)")
    ax.set_ylim(0, 100)
    ax.axhline(50, color=COLOR_GRID, linestyle="--", linewidth=0.5)
    ax.grid(True, linewidth=0.4)
    ax.set_axisbelow(True)
    ax.legend(loc="upper right", framealpha=0.95)

    # Annotate regime transitions if present
    if "regime" in df.columns:
        prev_regime = None
        for i, row in df.iterrows():
            if row["regime"] != prev_regime:
                if prev_regime is not None:
                    ax.axvline(row["tick"], color=COLOR_GRID,
                                linestyle=":", linewidth=0.5)
                prev_regime = row["regime"]

    plt.tight_layout()
    plt.savefig(output_path, dpi=200, bbox_inches="tight")
    plt.close()


def plot_h3_variance_comparison(h3_result: dict, output_path: Path):
    """Bar chart comparing per-run stddev for both weighting configurations."""
    per_run = h3_result["per_run"]
    runs = [f"R{i+1}" for i in range(len(per_run))]
    fw = [r["fw_stddev"] for r in per_run]
    ew = [r["ew_stddev"] for r in per_run]

    x = np.arange(len(runs))
    width = 0.35

    fig, ax = plt.subplots(figsize=(7, 4))
    ax.bar(x - width/2, ew, width,
            label="Equal-weighted", color=COLOR_EQUAL_WEIGHTED, alpha=0.85)
    ax.bar(x + width/2, fw, width,
            label="Freshness-weighted", color=COLOR_FRESHNESS_WEIGHTED, alpha=0.85)

    ax.set_xlabel("Experimental run")
    ax.set_ylabel("Consensus standard deviation")
    ax.set_title("H3 — Consensus standard deviation per run, by weighting configuration")
    ax.set_xticks(x)
    ax.set_xticklabels(runs)
    ax.grid(True, axis="y", linewidth=0.4)
    ax.set_axisbelow(True)
    ax.legend(loc="upper right", framealpha=0.95)

    plt.tight_layout()
    plt.savefig(output_path, dpi=200, bbox_inches="tight")
    plt.close()


# ============================================================================
# Pipeline
# ============================================================================

def main():
    parser = argparse.ArgumentParser(
        description="Analyze EvaluationLogger CSV output for thesis hypotheses"
    )
    parser.add_argument(
        "input_dir",
        type=Path,
        help="Directory containing one or more CSV files from EvaluationLogger"
    )
    parser.add_argument(
        "--output",
        type=Path,
        default=Path("./figures"),
        help="Output directory for figures and summary JSON (default: ./figures)"
    )
    args = parser.parse_args()

    # Discover CSV files
    csv_files = sorted(args.input_dir.glob("*.csv"))
    if not csv_files:
        print(f"ERROR: no CSV files found in {args.input_dir}", file=sys.stderr)
        sys.exit(1)

    print(f"Loading {len(csv_files)} experimental run(s)...")
    runs = [load_run(f) for f in csv_files]
    sidecars = [load_sidecar(f) for f in csv_files]
    validate_runs(runs, csv_files, sidecars)
    n_sidecars = sum(1 for s in sidecars if s is not None)
    print(f"  Total ticks across all runs: {sum(len(r) for r in runs):,}")
    print(f"  Indicators detected: {discover_indicators(runs[0])}")
    print(f"  Run manifests: {n_sidecars} sidecar(s), "
          f"{len(csv_files) - n_sidecars} legacy trailer(s)")
    print()

    args.output.mkdir(parents=True, exist_ok=True)

    # H1
    print("=" * 70)
    print("Analyzing H1 — Normalization Effectiveness")
    print("=" * 70)
    h1 = analyze_h1(runs)
    print(h1["verdict"])
    print(f"  Per-indicator stddev (median across runs):")
    for ind, std in h1["per_indicator_stddev_median"].items():
        print(f"    {ind:20s} {std:.3f}")
    plot_h1(runs, args.output / "h1_normalization_distributions.png")
    print(f"  Figure saved: {args.output / 'h1_normalization_distributions.png'}")
    print()

    # H2
    print("=" * 70)
    print("Analyzing H2 — Architectural Extensibility")
    print("=" * 70)
    h2 = analyze_h2(runs)
    print(h2["verdict"])
    if h2["novel_indicators_detected"]:
        print(f"  Novel indicators in evaluation data: {h2['novel_indicators_detected']}")
    print()

    # H3
    print("=" * 70)
    print("Analyzing H3 — Composition Stability")
    print("=" * 70)
    h3 = analyze_h3(runs)
    print(h3["verdict"])
    print(f"  Median FW consensus stddev: {h3['median_freshness_weighted_stddev']:.3f}")
    print(f"  Median EW consensus stddev: {h3['median_equal_weighted_stddev']:.3f}")
    plot_h3_paired_traces(runs, args.output / "h3_consensus_traces.png")
    plot_h3_variance_comparison(h3, args.output / "h3_variance_comparison.png")
    print(f"  Figures saved:")
    print(f"    {args.output / 'h3_consensus_traces.png'}")
    print(f"    {args.output / 'h3_variance_comparison.png'}")
    print()

    # Aggregate summary — schema 2.0: a strict superset of the original
    # schema (input_files/total_runs/total_ticks/H1/H2/H3 keep their exact
    # meaning and values); versioning, protocol provenance, and per-run
    # manifests are additive.
    h2["pre_registered_criterion"] = H2_CRITERION
    h2["evidence_document"] = "docs/H2_Evidence.md"
    summary = {
        "schema_version": SUMMARY_SCHEMA_VERSION,
        "generated_at_utc": datetime.now(timezone.utc).isoformat(),
        "pre_registered_protocol": {
            "h1_max_min_stddev_ratio_threshold": H1_RATIO_THRESHOLD,
            "h3_stddev_ratio_threshold": H3_MEANINGFUL_IMPROVEMENT,
            "min_runs_for_verdict": MIN_RUNS,
            "h2_criterion": H2_CRITERION,
            "source": (
                "committed before data generation (README, thesis §4.1; "
                "PreRegisteredProtocol in EvaluationLogger.cs); carried by "
                "each run's .meta.json sidecar and cross-checked at load time"
            ),
        },
        "runs": run_manifest_entries(csv_files, sidecars),
        "input_files": [str(f.name) for f in csv_files],
        "total_runs": len(runs),
        "total_ticks": sum(len(r) for r in runs),
        "H1": h1,
        "H2": h2,
        "H3": h3,
    }
    summary_path = args.output / "evaluation_summary.json"
    with open(summary_path, "w", encoding="utf-8") as f:
        json.dump(summary, f, indent=2, default=str)
    print(f"Summary JSON saved: {summary_path}")

    # Final verdict
    print()
    print("=" * 70)
    print("Final hypothesis status")
    print("=" * 70)
    def status(result: dict) -> str:
        if not result["conclusive"]:
            return "INCONCLUSIVE (fewer than MIN_RUNS seeds)"
        return "SUPPORTED" if result["supported"] else "NOT SUPPORTED"

    print(f"  H1 (normalization):  {status(h1)}")
    print(f"  H2 (extensibility):  Requires diff inspection (see thesis Section 4.3)")
    print(f"  H3 (stability):      {status(h3)}")


if __name__ == "__main__":
    main()
