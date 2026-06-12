Subject: Revised thesis application — reframed scope following your feedback

Dear Professor Paprzycki,

Thank you for your detailed feedback on my application form. After reviewing your guidance carefully, I realized that the original framing was indeed too product-oriented and did not sufficiently emphasize the technical analysis and evaluation aspects expected in a bachelor's thesis. I have revised the application accordingly and would like to share the reframed direction before submitting the formal document.

The revised thesis is positioned as an investigation of the Strategy design pattern applied to the composition of heterogeneous data sources, using a multi-indicator aggregation engine as the experimental platform. The research question I propose is:

> *To what extent can the Strategy design pattern, combined with dimensional normalization and freshness-aware weighting, compose market indicators from heterogeneous unit spaces into an aggregation architecture that is measurably stable, extensible, and testable?*

This decomposes into three testable hypotheses that I plan to evaluate empirically:

1. **Normalization effectiveness** — whether rolling Min-Max scaling produces contribution magnitudes of comparable scale across indicators with incompatible native units.

2. **Architectural extensibility** — whether the Strategy Pattern implementation satisfies the Open-Closed Principle as a verifiable property, demonstrated by integrating a new indicator type without modifying the aggregation engine.

3. **Composition stability** — whether freshness-weighted composition produces measurably lower consensus variance than equal-weight averaging when indicator update cadences are asynchronous.

The implementation itself (C#, .NET 8, Strategy Pattern with an IIndicator interface, rolling normalization, freshness-weighted composition) remains as previously discussed, but its role in the thesis is now that of an *experimental apparatus* whose properties are being measured, rather than a product whose features are being demonstrated. The indicator set has been generalized to categories (oscillator, momentum, volatility, market-breadth) in the revised scope to accommodate possible data-availability constraints during the project.

The evaluation will use synthetic market data with controlled regime properties (trending, choppy, volatile) to produce paired comparisons. I am aware that this introduces threats to external validity, which I plan to acknowledge explicitly in the evaluation chapter rather than overstate the conclusions.

The revised application form is attached. Before submitting it formally, I would be grateful for your confirmation that this academic framing aligns with your expectations, and for any further refinement you would suggest — particularly regarding the three hypotheses and whether the evaluation methodology is appropriate for the bachelor's thesis scope.

Thank you again for taking the time to provide such constructive feedback.

Best regards,
Can Aydogan
Student ID 34500
IT — Application Programming, Group 01/A
