# Project Continuation Plan — From Application to Defense

A concrete roadmap for what to do next, organized by phase rather than calendar date so you can adapt the timing to your actual academic schedule.

---

## Where you are right now

You have completed more groundwork than most undergraduate thesis students have at this stage. Specifically: a working architectural prototype with seven indicators, two normalization layers, freshness-weighted composition, and a unit test suite that proves the Strategy Pattern's testability claims; an interactive simulation demonstrating the engine end-to-end; a draft Chapter 3 covering the architecture; an academic skeleton with a research question and three falsifiable hypotheses; a logging extension capable of producing the empirical data those hypotheses need; and a revised application form ready for supervisor approval.

What you have *not* yet done is treat any of this as data. The simulation runs. The tests pass. But you have not yet generated a single number that supports or refutes H1, H2, or H3 in a form you could put in a thesis chapter. That gap is what the next several phases close.

---

## Phase A — Lock in the academic framing

**Goal:** Get the revised research question and hypotheses confirmed by your supervisor before doing any more implementation work.

**Why this comes first:** Everything downstream depends on Marcin Paprzycki agreeing that the three hypotheses are the right ones to investigate. If he wants you to drop H3, refine H1, or add a fourth hypothesis about (say) performance under high tick rates, you need to know that *before* you build experimental infrastructure aimed at the current three.

**Actions:**

Send the supervisor email I drafted, attaching the revised application form. Wait for his response before proceeding. If he confirms the framing, you proceed to Phase B with confidence. If he wants changes, revise the hypotheses and only then proceed.

If his response is positive but contains additional refinements, incorporate them into the academic skeleton document and treat that document as the source of truth for the rest of the project. Update Chapter 3 and the application form accordingly.

If his response is silent or non-committal for more than a week, follow up politely with a brief message asking whether he had a chance to review. Academic supervisors are busy and sometimes need a gentle reminder.

**Exit criterion:** You have an email from your supervisor confirming the research question and the three hypotheses (with or without modifications) as the academic frame for the thesis.

---

## Phase B — Build the evaluation infrastructure

**Goal:** Turn the simulation from an interactive demonstration into an automated experimental apparatus that produces reproducible empirical data.

**Why this matters:** Your three hypotheses are claims about measurable properties of the system. To support or refute them, you need to *measure*. The simulation in its current form shows behavior visually — you need infrastructure that records behavior numerically.

**Actions:**

Integrate the `EvaluationLogger.cs` file into the project. It is designed to drop into your existing `SignalAggregator` workflow without changes to the aggregator itself.

Extend `Program.cs` with a third run mode beyond `--live` and `--simulated`: a new `--evaluate` mode that takes parameters for tick count, regime sequence, and output path. This is the apparatus that produces the CSV files your evaluation chapter will analyze.

Decide on the *synthetic data specification* you will use throughout the evaluation. This means committing in writing to: how many ticks per run, what the trending/choppy/volatile regime mix is, what the random seed range is (multiple seeds matter — single-seed runs are not reproducible evidence), and what the indicator weight configuration is. The specification should be documented in the thesis evaluation chapter so a reviewer could in principle reproduce your results.

Implement the paired comparison harness — two `SignalAggregator` instances running over identical input, one with freshness weighting active and one with all freshness factors forced to 1.0. The `PairedComparisonExperiment` class in `EvaluationLogger.cs` is the skeleton for this.

**Exit criterion:** You can run a single command and produce a CSV file containing per-tick measurements across at least 3,000 ticks, including per-indicator raw values, normalized values, freshness factors, and consensus scores under both weighting configurations.

---

## Phase C — Run the experiments and gather data

**Goal:** Produce the actual empirical evidence that supports or refutes each hypothesis.

**Why this is a distinct phase:** Running the experiments and analyzing them are different activities. The first is mechanical (executing the harness with documented parameters); the second is interpretive (deciding what the numbers mean). Separating them prevents the temptation to run experiments only until the result looks favorable.

**Actions:**

For H1 (normalization effectiveness), run the evaluation harness over the synthetic regime sequence and compute the per-indicator standard deviation of normalized contributions. Document the standard deviations. Compute the ratio between the largest and smallest. The threshold for H1 support (factor of 3 was the proposed value) is something you commit to *before* running, not after looking at results.

For H2 (extensibility), implement one new indicator from scratch — the Stochastic Oscillator is a good choice because it has non-trivial computation and clear semantic meaning. Register it with the aggregator. Run the system. Use git diff to verify that `SignalAggregator.cs` was not modified during this exercise. Document the diff (or its absence) as the H2 evidence.

For H3 (composition stability), run the paired comparison experiment over identical input with both weighting configurations. Compute the standard deviation of each consensus series. Compute the ratio. The hypothesis is supported if the freshness-weighted variance is meaningfully lower; report the actual numbers either way.

Run each experiment with at least five different random seeds to demonstrate that the results are not artifacts of a particular noise sequence. Aggregate the results across seeds. Report median and range, not just single-run values.

**Exit criterion:** You have a directory of CSV files plus a small analysis script (Python or C# is fine) that computes the H1, H2, and H3 metrics across all runs. You have actual numbers — not predictions — for each hypothesis.

---

## Phase D — Write the evaluation chapter

**Goal:** Convert the empirical data from Phase C into Chapter 4 of the thesis.

**Actions:**

Follow the chapter outline in `Thesis_Academic_Skeleton.md` Part III as the structural template. Each section maps to a specific hypothesis and reports specific numbers.

Generate the figures that the chapter will reference. At minimum: a chart showing per-indicator normalized contribution distributions for H1; a code snippet plus git diff for H2; and a chart comparing freshness-weighted and equal-weighted consensus traces over time for H3.

Write the threats-to-validity section honestly. If any hypothesis was not supported, *say so* and discuss what that implies for the architectural decisions. Examiners respect this far more than they respect overstated conclusions.

Write the summary section last. It should connect the empirical findings back to the research question stated in Chapter 1.

**Exit criterion:** Chapter 4 is complete, referencing the actual data you collected, with figures and a clear verdict on each hypothesis.

---

## Phase E — Revise Chapter 3 to the academic voice

**Goal:** Bring the architecture chapter into alignment with the new academic framing.

**Why this comes after evaluation:** Once you have empirical results, you know which architectural claims are supported and which are not. The architecture chapter can then describe the design decisions in terms that anticipate the evaluation outcomes, rather than asserting properties that the evaluation may have refuted.

**Actions:**

Replace the current Section 3.2 of the architecture chapter with the academic version drafted in `Thesis_Academic_Skeleton.md` Part II. The replacement leads with the engineering problem (dimensional, semantic, temporal heterogeneity) rather than the trader's-eye view.

Add a Section 3.3 that derives the architectural decisions from the heterogeneity properties — this is also drafted in the skeleton.

Sections 3.4 through 3.6 of the previous draft survive with minor revisions. They were already academically framed.

Section 3.7 (limitations) needs to be updated to incorporate anything the evaluation revealed. If H3 was not supported, for example, Section 3.7 must acknowledge that freshness weighting did not produce measurable benefit and discuss what that means for the architecture.

**Exit criterion:** Chapter 3 reads as the design rationale of a system whose properties were measured, not the feature description of a product being demonstrated.

---

## Phase F — Write the introduction, related work, and conclusion

**Goal:** Frame the entire thesis around the research question.

**Actions:**

Write Chapter 1 (Introduction). Open with the engineering problem from Section 3.2. State the research question explicitly in Chapter 1. List the three hypotheses with brief explanations. Outline the chapter structure. Two to three pages, no more.

Write Chapter 2 (Related Work / Background). Cover the design pattern literature briefly (Gamma et al.), the financial indicator literature briefly (Wilder for RSI, Bollinger, Appel for MACD), and any prior work on multi-indicator signal aggregation if you find it. The chapter does not need to be exhaustive; it needs to demonstrate that you know what came before. Three to five pages.

Write Chapter 5 (Conclusion). Restate the research question. For each hypothesis, state the outcome and what it implies. Discuss the broader implications for software engineering — what does this thesis suggest about applying the Strategy Pattern to heterogeneous data composition in general? Outline future work briefly. Two to three pages.

**Exit criterion:** The thesis reads end-to-end as a coherent investigation, with every chapter contributing to answering the research question.

---

## Phase G — Defense preparation

**Goal:** Be ready to defend each architectural decision and each empirical finding under examination.

**Actions:**

Build the defense presentation slide deck (10-11 slides as originally discussed, navy-and-gold aesthetic). The deck structure should mirror the thesis: problem, approach, architecture, evaluation, conclusions. Each slide should contain exactly one claim. The slides exist to anchor what you say verbally, not to convey the argument independently.

Include the live simulation in the defense, but use it for one specific moment: showing the regime-shift behavior that produced the H3 data. The simulation is the *experimental apparatus*, not the deliverable.

Prepare a defense Q&A document for yourself. List the questions you would ask if you were an examiner reviewing your thesis. For each, write the answer in two or three sentences. Common categories: why these indicators specifically, why Min-Max instead of Z-score, why the 0.2 freshness floor, why synthetic data instead of historical, what would change at production scale.

Record a backup video of the live simulation in case the demo fails during the actual defense. Practice the entire presentation aloud at least three times — alone first, then once with a colleague who has no context, then once with someone who knows software engineering.

**Exit criterion:** You can walk through the entire thesis verbally in 15 minutes without notes, and you have prepared answers for the obvious examination questions.

---

## How to use this plan

Do not try to compress phases. Each phase has a specific deliverable and a specific exit criterion. Moving to the next phase before completing the current one's exit criterion is how thesis projects accumulate hidden technical debt that surfaces during the defense.

Do not skip Phase A. The temptation will be strong — you have momentum, you have ideas, you want to build. But if Marcin Paprzycki has a fundamentally different vision for the thesis, every line of code or prose you write before hearing back is potentially wasted effort. Wait for his confirmation.

Do not over-engineer the evaluation infrastructure. The `EvaluationLogger` I drafted is deliberately minimal — it produces CSV output that any analysis tool can consume. Resist the urge to build dashboards, interactive plots, or visualization frameworks inside the evaluation harness. That is product thinking again. The thesis chapter contains the analysis; the infrastructure just produces data.

Track what you decide. Keep a running document — call it `decisions_log.md` — where you record every meaningful choice with three lines: what you chose, what alternatives you considered, why you chose this. When your examiner asks "why did you...?" during the defense, you will have the answer ready because you wrote it down at the time, not because you are improvising under pressure.

---

## Final note on what this gives you

The transformation from product-oriented to academically framed is not just about passing your supervisor's review. It is about being able to defend the thesis to an examination committee that includes faculty members who have never seen your code and have no particular interest in trading dashboards. Those examiners will ask "what did you investigate, what did you find, and how do you know?" — and the academic frame puts you in a position to answer all three questions in concrete terms.

The product version of the thesis would have answered "I built a thing that works." The academic version answers "I investigated whether a known design pattern can effectively compose heterogeneous data sources, and the evidence shows that it can [or cannot] under these specific conditions, with these specific limitations." The first answer is what a junior engineer would give. The second answer is what a thesis defends.
