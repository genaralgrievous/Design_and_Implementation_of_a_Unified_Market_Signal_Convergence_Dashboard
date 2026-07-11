/* Unified Signal Convergence dashboard client.
 *
 * Pure renderer: every number on this page was computed by the C#
 * SignalAggregator (or derived from its output server-side in BuildFrame)
 * and arrives as a JSON frame over the WebSocket. No indicator or
 * aggregation math is performed here — the browser selects, formats,
 * and positions what the engine computed.
 *
 * The one message the browser SENDS is the labeled fault-injection command
 * {"cmd":"stall",...} used in the defense demo; the server only honors it
 * for the mock cadenced feeds.
 */
"use strict";

const MAX_POINTS = 480;               // ~2 minutes of history at 4 Hz
const INF_SCALE_MAX = 30;             // influence bars share a fixed 0–30% scale
const history = [];                   // ring buffer of {t, fw, ew, delta, stale}

const $ = id => document.getElementById(id);
const rowCache = new Map();           // indicator name -> row element refs

let ws = null;
let reconnectDelay = 500;
let reconnectAttempts = 0;

let latestFrame = null;               // most recent frame (applied or buffered)
let lastFrameAt = 0;                  // wall-clock ms of last received frame
let lastDigitsAt = 0;                 // 1 Hz throttle for textual digits
let currentBand = null;               // band label with hysteresis
let stallableNames = [];              // row-ordered stallable feeds (keys 1..3)

let frozen = false;
let frozenHistory = null;             // chart snapshot while display is frozen
let framesWhileFrozen = 0;

let hoverOffset = null;               // crosshair: data points from right edge

/* ── WebSocket lifecycle ─────────────────────────────────── */

function connect() {
  // Capture the socket locally: handlers must act on THEIR socket, not the
  // shared `ws` binding, or a late error from an abandoned socket would
  // close the live one and fork a second reconnect loop.
  const sock = new WebSocket(`ws://${location.host}/ws`);
  ws = sock;

  sock.onopen = () => {
    if (ws !== sock) return;
    reconnectDelay = 500;
    reconnectAttempts = 0;
    setConnected(true);
  };

  sock.onmessage = e => {
    if (ws !== sock) return;
    let frame;
    try { frame = JSON.parse(e.data); } catch { return; }

    lastFrameAt = Date.now();

    // Server-side history replay: sent once per connection, before the first
    // live frame, so the chart is full the moment the page opens (and any
    // gap from a reconnect is backfilled from the server's buffer).
    if (frame.type === "history" && Array.isArray(frame.points)) {
      history.length = 0;
      for (const p of frame.points) {
        history.push({ t: Date.parse(p.t), fw: p.fw, ew: p.ew, delta: p.delta, stale: p.stale });
      }
      scheduleDraw();
      return;
    }

    latestFrame = frame;

    const t = Date.parse(frame.timestampUtc);
    // The replayed last frame duplicates the history bundle's tail — replace
    // rather than double the point.
    if (history.length && history[history.length - 1].t === t) history.pop();
    history.push({
      t,
      fw: frame.consensusFreshnessWeighted,
      ew: frame.consensusEqualWeighted,
      delta: frame.divergence,
      stale: frame.staleCount,
    });
    if (history.length > MAX_POINTS) history.shift();

    if (frozen) {
      framesWhileFrozen++;
      $("frozen-count").textContent = String(framesWhileFrozen);
      return;                          // buffer only; no DOM/chart updates
    }
    renderAll(frame);
  };

  sock.onclose = () => {
    if (ws !== sock) return;   // an abandoned socket must not trigger reconnects
    setConnected(false);
    reconnectAttempts++;
    setTimeout(connect, reconnectDelay);
    reconnectDelay = Math.min(reconnectDelay * 2, 8000);   // backoff, cap 8s
  };

  sock.onerror = () => sock.close();
}

function setConnected(on) {
  $("conn-dot").className = "dot " + (on ? "on" : "off");
  $("conn-text").textContent = on ? "connected" : "reconnecting…";
}

/* ── Freeze & inspect ────────────────────────────────────── */

function toggleFreeze() {
  frozen = !frozen;
  document.body.classList.toggle("frozen", frozen);
  $("frozen-banner").hidden = !frozen;
  $("freeze-btn").textContent = frozen ? "resume" : "freeze";

  if (frozen) {
    frozenHistory = history.slice();   // chart inspects this snapshot
    framesWhileFrozen = 0;
    $("frozen-count").textContent = "0";
  } else {
    frozenHistory = null;
    if (latestFrame) renderAll(latestFrame);   // snap back to live
  }
  scheduleDraw();
}

$("freeze-btn").addEventListener("click", toggleFreeze);

document.addEventListener("keydown", e => {
  if (e.target instanceof HTMLButtonElement) return;  // buttons handle Space natively
  if (e.code === "Space") {
    e.preventDefault();
    toggleFreeze();
  } else if (e.code === "Digit1" || e.code === "Digit2" || e.code === "Digit3") {
    const idx = Number(e.code.slice(-1)) - 1;
    if (stallableNames[idx]) requestStall(stallableNames[idx]);
  }
});

/* ── Fault injection (demo control channel) ──────────────── */

function requestStall(indicatorName) {
  if (!ws || ws.readyState !== WebSocket.OPEN) return;
  ws.send(JSON.stringify({ cmd: "stall", indicator: indicatorName, seconds: 30 }));
}

/* ── Stream watchdog: honest stale-display overlay ───────── */

setInterval(() => {
  const lost = lastFrameAt > 0 && Date.now() - lastFrameAt > 2500;
  document.body.classList.toggle("stream-lost", lost);
  $("lost-banner").hidden = !lost;
  if (lost) {
    const ageS = Math.round((Date.now() - lastFrameAt) / 1000);
    const at = new Date(lastFrameAt).toLocaleTimeString("en-GB");
    $("lost-detail").textContent =
      `last data ${at} (${ageS}s ago) — reconnecting, attempt ${Math.max(1, reconnectAttempts)}`;
  }
}, 1000);

/* ── Rendering ───────────────────────────────────────────── */

function renderAll(frame) {
  const doDigits = Date.now() - lastDigitsAt >= 1000;
  if (doDigits) lastDigitsAt = Date.now();

  $("mode").textContent = frame.mode;
  $("symbol").textContent = frame.symbol;
  updateRegime(frame.regime);
  if (doDigits) $("price").textContent = fmtRaw(frame.price);

  const fw = frame.consensusFreshnessWeighted;
  const ew = frame.consensusEqualWeighted;
  const delta = frame.divergence;

  // Geometry at 4 Hz; digits at 1 Hz.
  $("band-marker").style.left = clamp01(fw / 100) * 100 + "%";
  $("ew-bar").style.width = clamp01(ew / 100) * 100 + "%";

  if (doDigits) {
    $("fw-score").textContent = fw.toFixed(1);
    $("ew-score").textContent = ew.toFixed(1);
    $("delta-score").textContent = (delta >= 0 ? "+" : "") + delta.toFixed(2);
    $("delta-score").classList.toggle("notable", Math.abs(delta) > 1);

    updateBand(fw);
    updateHeadline(frame);
    updateDeltaPhrase(delta, frame.staleCount);
  }

  renderIndicators(frame.indicators, doDigits);
  scheduleDraw();
}

/* ── Regime chip ─────────────────────────────────────────────
 * The regime string comes from the server (RegimeLabel in Program.cs for
 * simulated mode; "live" for the real feed, which is not classified).
 * This map only supplies presentation: glyph, color class, and a one-line
 * plain-language reading of what the label means. */
const REGIMES = {
  choppy:     { label: "≈ choppy",     cls: "choppy",
                desc: "high-frequency oscillation, low directional conviction" },
  trend_up:   { label: "▲ trend up",   cls: "up",
                desc: "sustained upward drift dominates the noise" },
  trend_down: { label: "▼ trend down", cls: "down",
                desc: "sustained downward drift dominates the noise" },
  volatile:   { label: "↕ volatile",   cls: "volatile",
                desc: "wide swings — noise amplitude drowns any trend" },
  live:       { label: "● live feed",  cls: "live",
                desc: "real market data — regime not classified" },
};

let currentRegime = null;

function updateRegime(regime) {
  if (regime === currentRegime) return;
  const info = REGIMES[regime] || { label: regime, cls: "choppy", desc: "" };
  const el = $("regime");
  el.textContent = info.label;
  el.className = "regime-value " + info.cls;
  $("regime-desc").textContent = info.desc;
  if (currentRegime !== null) {          // pulse on change, not on first fill
    const item = $("regime-item");
    item.classList.remove("regime-flash");
    void item.offsetWidth;               // restart the CSS animation
    item.classList.add("regime-flash");
  }
  currentRegime = regime;
}

/* Band label with 2-point hysteresis: only switch bands once the score is
   at least 1 point clear of every threshold, so the label cannot flicker
   while the consensus sits on a boundary. Thresholds mirror FormatScore()
   in Program.cs (30 / 45 / 55 / 70). */
const BAND_THRESHOLDS = [30, 45, 55, 70];

function bandOf(score) {
  if (score >= 70) return "Bullish";
  if (score >= 55) return "Lean bull";
  if (score >= 45) return "Neutral";
  if (score >= 30) return "Lean bear";
  return "Bearish";
}

function updateBand(fw) {
  const band = bandOf(fw);
  if (band !== currentBand) {
    const nearest = Math.min(...BAND_THRESHOLDS.map(t => Math.abs(fw - t)));
    if (currentBand === null || nearest >= 1) currentBand = band;
  }
  for (const el of document.querySelectorAll(".band-names span, .band-seg"))
    el.classList.toggle("active", el.dataset.band === currentBand);
}

/* Plain-language headline: names the strongest positive and negative pull
   on the FW consensus. Selection only — the signed contribution values are
   computed server-side in BuildFrame. */
function updateHeadline(frame) {
  if (!currentBand || !frame.indicators.length) return;

  let top = null, bottom = null;
  for (const ind of frame.indicators) {
    if (top === null || ind.contribution > top.contribution) top = ind;
    if (bottom === null || ind.contribution < bottom.contribution) bottom = ind;
  }

  const parts = [];
  if (top && top.contribution >= 0.15)
    parts.push(`lifted by ${shortName(top.name)}${staleSuffix(top)}`);
  if (bottom && bottom.contribution <= -0.15)
    parts.push(`held back by ${shortName(bottom.name)}${staleSuffix(bottom)}`);

  $("fw-headline").textContent = parts.length
    ? `${currentBand} — ${parts.join(", ")}`
    : `${currentBand} — indicator pulls are balanced`;
}

function shortName(name) { return name.replace(/\s*\(.*$/, ""); }
function staleSuffix(ind) { return ind.freshness < 0.5 ? " (stale)" : ""; }

/* Honest delta-card phrasing tied to the H3 story. */
function updateDeltaPhrase(delta, staleCount) {
  let phrase;
  if (staleCount > 0) {
    const dir = Math.abs(delta) < 0.05 ? "readings still close"
      : delta >= 0 ? "FW reading higher" : "FW reading lower";
    phrase = `FW re-weighting ${staleCount} aging feed${staleCount > 1 ? "s" : ""} — ${dir}`;
  } else if (Math.abs(delta) < 0.5) {
    phrase = "weightings agree — all feeds fresh";
  } else {
    phrase = "configurations diverging — freshness in flux";
  }
  $("delta-phrase").textContent = phrase + " (H3)";
}

/* ── Indicator table ─────────────────────────────────────── */

function renderIndicators(indicators, doDigits) {
  const tbody = document.querySelector("#indicator-table tbody");
  const stallable = [];

  for (const ind of indicators) {
    let refs = rowCache.get(ind.name);
    if (!refs) {
      refs = buildRow(ind);
      rowCache.set(ind.name, refs);
      tbody.appendChild(refs.row);
      tbody.appendChild(refs.pipeRow);
    }
    if (ind.canStall) stallable.push(ind.name);

    /* Geometry + status: every frame (bars breathe, pills recolor). */
    const post = clamp01(ind.normalized / 100) * 100;
    refs.normFill.style.width = post + "%";
    if (refs.ghost) {
      const pre = clamp01(ind.normalizedPreInversion / 100) * 100;
      refs.ghost.style.left = pre + "%";
      refs.connector.style.left = Math.min(pre, post) + "%";
      refs.connector.style.width = Math.abs(pre - post) + "%";
    }

    const f = ind.freshness;
    refs.fresh.className = "fresh-pill " +
      (f >= 0.99 ? "fresh" : f >= 0.5 ? "aging" : "stale");

    if (refs.decayMarker)
      refs.decayMarker.style.left = clamp01(ind.decayPhase) * 100 + "%";

    /* The two clocks tick every frame — a counting clock reads as a clock. */
    if (refs.age) {
      refs.age.textContent = ind.cadenceMs < 1000
        ? "live" : "upd " + fmtAge(ind.msSinceUpdate);
    }
    if (refs.stallBtn) {
      const outageS = ind.forcedOutageMsRemaining / 1000;
      if (outageS > 0.25) {
        refs.stallBtn.disabled = true;
        refs.stallBtn.textContent = `outage ${Math.ceil(outageS)}s`;
      } else {
        refs.stallBtn.disabled = false;
        refs.stallBtn.textContent = "inject outage 30s";
      }
    }

    /* Influence bars: 0.5%-step rounding so they breathe, not jitter. */
    const ewW = Math.round(clamp01(ind.shareEqualWeighted / INF_SCALE_MAX) * 200) / 2;
    const fwW = Math.round(clamp01(ind.shareFreshnessWeighted / INF_SCALE_MAX) * 200) / 2;
    refs.infEwFill.style.width = ewW + "%";
    refs.infFwFill.style.width = fwW + "%";

    /* Digits: 1 Hz. */
    if (doDigits) {
      refs.rawNum.textContent = fmtRaw(ind.raw);
      refs.normVal.textContent = ind.normalized.toFixed(1);
      if (refs.normPre)
        refs.normPre.textContent = "pre " + ind.normalizedPreInversion.toFixed(1);
      refs.fresh.textContent = Math.round(f * 100) + "%";
      refs.infEwVal.textContent = ind.shareEqualWeighted.toFixed(1) + "%";
      refs.infFwVal.textContent = ind.shareFreshnessWeighted.toFixed(1) + "%";
      const pp = ind.shareFreshnessWeighted - ind.shareEqualWeighted;
      refs.infDelta.textContent =
        Math.abs(pp) >= 0.5 ? (pp > 0 ? "+" : "") + pp.toFixed(1) + " pp vs EW" : "";
      if (refs.pipeOpen) updatePipe(refs, ind);
    }
  }

  stallableNames = stallable;
}

function buildRow(ind) {
  const row = document.createElement("tr");
  if (ind.isExtension) row.className = "ext-row";

  /* Name + tags + cadence/unit meta */
  const name = document.createElement("td");
  const nameLine = document.createElement("div");
  nameLine.className = "ind-name";
  nameLine.textContent = ind.name;
  if (ind.isInverse) {
    const tag = document.createElement("span");
    tag.className = "inverse-tag";
    tag.title = "Higher raw value is bearish — contribution is inverted (100 − normalized)";
    tag.textContent = "inverse";
    nameLine.appendChild(tag);
  }
  if (ind.isExtension) {
    const tag = document.createElement("span");
    tag.className = "ext-tag";
    tag.title = "Registered after the aggregation engine was frozen — zero engine changes (H2)";
    tag.textContent = "H2 extension";
    nameLine.appendChild(tag);
  }
  const meta = document.createElement("div");
  meta.className = "ind-meta";
  meta.textContent = (ind.cadenceMs < 1000 ? "every tick" : "cadence " + fmtCadence(ind.cadenceMs))
    + (ind.unit ? " · " + ind.unit : "");
  name.append(nameLine, meta);

  /* Raw value (de-emphasized, with unit) */
  const raw = document.createElement("td");
  raw.className = "raw";
  const rawNum = document.createElement("span");
  const rawUnit = document.createElement("span");
  rawUnit.className = "raw-unit";
  rawUnit.textContent = ind.unit || "";
  raw.append(rawNum, rawUnit);

  /* Normalized bar (+ inversion trace for inverse indicators) */
  const norm = document.createElement("td");
  const normCell = document.createElement("div");
  normCell.className = "norm-cell";
  const track = document.createElement("div");
  track.className = "norm-track";
  const normFill = document.createElement("div");
  normFill.className = "norm-fill";
  track.appendChild(normFill);

  let ghost = null, connector = null, normPre = null;
  if (ind.isInverse) {
    connector = document.createElement("div");
    connector.className = "norm-connector";
    ghost = document.createElement("div");
    ghost.className = "norm-ghost";
    ghost.title = "Raw percentile before semantic inversion — mirrors the bar around 50";
    track.append(connector, ghost);
  }

  const normVals = document.createElement("div");
  normVals.className = "norm-vals";
  const normVal = document.createElement("span");
  normVal.className = "norm-val";
  normVals.appendChild(normVal);
  if (ind.isInverse) {
    normPre = document.createElement("span");
    normPre.className = "norm-pre";
    normPre.title = "Raw percentile before semantic inversion";
    normVals.appendChild(normPre);
  }
  const pipeBtn = document.createElement("button");
  pipeBtn.type = "button";
  pipeBtn.className = "pipe-btn";
  pipeBtn.textContent = "math";
  pipeBtn.setAttribute("aria-expanded", "false");
  pipeBtn.title = "Show the normalization pipeline: raw value → rolling window "
    + "min/max → 0–100 (H1). All numbers computed in the C# engine.";

  normCell.append(track, normVals, pipeBtn);
  norm.appendChild(normCell);

  /* Freshness: pill + age clock + decay track + outage injection */
  const freshCell = document.createElement("td");
  const freshInner = document.createElement("div");
  freshInner.className = "fresh-cell-inner";
  const fresh = document.createElement("span");
  fresh.className = "fresh-pill fresh";
  const age = document.createElement("span");
  age.className = "fresh-age";
  freshInner.append(fresh, age);

  let decayMarker = null, stallBtn = null;
  if (ind.cadenceMs >= 1000) {
    const decay = document.createElement("div");
    decay.className = "decay-track";
    decay.title = "Position along [0, 3.4 × cadence]: freshness is 1.0 left of the tick "
      + "(1 × cadence), decays linearly after it, and hits the 0.2 floor at the right edge";
    const tick = document.createElement("div");
    tick.className = "decay-tick";
    decayMarker = document.createElement("div");
    decayMarker.className = "decay-marker";
    decay.append(tick, decayMarker);
    freshInner.appendChild(decay);
  }
  if (ind.canStall) {
    stallBtn = document.createElement("button");
    stallBtn.type = "button";
    stallBtn.className = "stall-btn";
    stallBtn.textContent = "inject outage 30s";
    stallBtn.title = "Demo fault injection: the feed delivers nothing for 30 s, so freshness "
      + "decays through the real pipeline. Control channel only — no math in the browser.";
    stallBtn.addEventListener("click", () => requestStall(ind.name));
    freshInner.appendChild(stallBtn);
  }
  freshCell.appendChild(freshInner);

  /* Influence: nominal (EW) vs effective (FW) weight share */
  const inf = document.createElement("td");
  const infCell = document.createElement("div");
  infCell.className = "inf-cell";
  const mkInfRow = (key, cls) => {
    const r = document.createElement("div");
    r.className = "inf-row";
    const k = document.createElement("span");
    k.className = "inf-key";
    k.textContent = key;
    const t = document.createElement("div");
    t.className = "inf-track";
    const fill = document.createElement("div");
    fill.className = "inf-fill " + cls;
    t.appendChild(fill);
    const v = document.createElement("span");
    v.className = "inf-val";
    r.append(k, t, v);
    return { r, fill, v };
  };
  const ewRow = mkInfRow("ew", "ew");
  const fwRow = mkInfRow("fw", "fw");
  const infDelta = document.createElement("div");
  infDelta.className = "inf-delta";
  infCell.append(ewRow.r, fwRow.r, infDelta);
  inf.appendChild(infCell);

  row.append(name, raw, norm, freshCell, inf);

  const pipe = buildPipeRow(ind);
  const refs = {
    row, rawNum, normFill, normVal, normPre, ghost, connector,
    fresh, age, decayMarker, stallBtn,
    infEwFill: ewRow.fill, infEwVal: ewRow.v,
    infFwFill: fwRow.fill, infFwVal: fwRow.v, infDelta,
    pipeRow: pipe.pipeRow, pipeRefs: pipe.refs, pipeOpen: false,
  };

  pipeBtn.addEventListener("click", () => {
    refs.pipeOpen = !refs.pipeOpen;
    refs.pipeRow.hidden = !refs.pipeOpen;
    pipeBtn.classList.toggle("open", refs.pipeOpen);
    pipeBtn.setAttribute("aria-expanded", String(refs.pipeOpen));
    if (refs.pipeOpen && latestFrame) {
      const cur = latestFrame.indicators.find(i => i.name === ind.name);
      if (cur) updatePipe(refs, cur);   // fill immediately, don't wait a frame
    }
  });

  return refs;
}

/* ── Normalization pipeline row (H1 transparency) ────────────
 *
 * Expands under an indicator to show the actual math that turned the raw
 * native-unit value into the 0–100 contribution:
 *
 *   raw → rolling window [min, max] → (raw − min)/(max − min) × 100
 *       → (inverse indicators only) 100 − scaled
 *
 * The window bounds arrive from the server, which reconstructs them from
 * the engine's own raw stream and sets windowValid only when rescaling
 * through them reproduces the engine's normalized output exactly — so this
 * row can never show bounds the engine didn't use. The browser substitutes
 * and formats; it still computes nothing.
 */

function buildPipeRow(ind) {
  const pipeRow = document.createElement("tr");
  pipeRow.className = "pipe-row";
  pipeRow.hidden = true;
  const td = document.createElement("td");
  td.colSpan = 5;

  const pipe = document.createElement("div");
  pipe.className = "pipe";

  const step = (label) => {
    const s = document.createElement("span");
    s.className = "pipe-step";
    const l = document.createElement("span");
    l.className = "pipe-lbl";
    l.textContent = label;
    const body = document.createElement("span");
    body.className = "pipe-body";
    s.append(l, body);
    return { s, body };
  };
  const arrow = () => {
    const a = document.createElement("span");
    a.className = "pipe-arrow";
    a.textContent = "→";
    return a;
  };
  const num = (cls) => {
    const n = document.createElement("span");
    n.className = "pipe-num" + (cls ? " " + cls : "");
    return n;
  };
  const txt = t => document.createTextNode(t);

  const refs = {};

  const s1 = step("raw" + (ind.unit ? " (" + ind.unit + ")" : ""));
  refs.raw = num();
  s1.body.appendChild(refs.raw);

  const s2 = step("rolling window");
  refs.count = document.createElement("span");
  refs.count.className = "pipe-count";
  refs.min = num();
  refs.max = num();
  s2.body.append(txt("min "), refs.min, txt(" · max "), refs.max, refs.count);

  const s3 = step("min–max rescale");
  refs.scaled = num("strong");
  refs.formula = document.createElement("span");
  refs.formula.className = "pipe-sub";
  s3.body.append(txt("(raw − min) ÷ (max − min) × 100 = "), refs.scaled, refs.formula);

  pipe.append(s1.s, arrow(), s2.s, arrow(), s3.s);

  if (ind.isInverse) {
    const s4 = step("inverse flip");
    refs.final = num("strong");
    refs.invExpr = document.createElement("span");
    s4.body.append(refs.invExpr, refs.final);
    pipe.append(arrow(), s4.s);
  }

  refs.stale = document.createElement("div");
  refs.stale.className = "pipe-stale";
  refs.stale.hidden = true;
  refs.stale.textContent = "window reconstruction out of sync this frame — bounds hidden, engine output unaffected";

  const note = document.createElement("div");
  note.className = "pipe-note";
  note.textContent = "H1 mechanism: each indicator keeps its own 50-sample rolling window of raw "
    + "values; min–max rescaling maps whatever native unit it speaks onto the shared 0–100 scale. "
    + (ind.isInverse ? "Higher raw is bearish for this indicator, so the scale is flipped last. " : "")
    + "Computed in the C# engine — the browser only substitutes the numbers.";

  td.append(pipe, refs.stale, note);
  pipeRow.appendChild(td);
  return { pipeRow, refs };
}

function updatePipe(rowRefs, ind) {
  const p = rowRefs.pipeRefs;

  p.raw.textContent = fmtRaw(ind.raw);

  if (!ind.windowValid) {
    p.stale.hidden = false;
    p.min.textContent = "—";
    p.max.textContent = "—";
    p.count.textContent = "";
    p.formula.textContent = "";
  } else {
    p.stale.hidden = true;
    p.min.textContent = fmtRaw(ind.windowMin);
    p.max.textContent = fmtRaw(ind.windowMax);
    p.count.textContent = " (last " + ind.windowCount + " samples)";
    const span = ind.windowMax - ind.windowMin;
    p.formula.textContent = span < 1e-9
      ? "window is flat — engine defaults to 50"
      : "= (" + fmtRaw(ind.raw) + " − " + fmtRaw(ind.windowMin) + ") ÷ ("
        + fmtRaw(ind.windowMax) + " − " + fmtRaw(ind.windowMin) + ") × 100";
  }

  p.scaled.textContent = ind.normalizedPreInversion.toFixed(1);
  if (p.final) {
    p.invExpr.textContent = "100 − " + ind.normalizedPreInversion.toFixed(1) + " = ";
    p.final.textContent = ind.normalized.toFixed(1);
  }
}

/* ── Consensus history chart: two panes, one time axis ───── */

const canvas = $("chart");
const ctx = canvas.getContext("2d");
const crossChip = $("cross-chip");

/* Series colors match the Python analysis figures (validated palette);
   chart chrome (grid, axis ink) follows the editorial warm-neutral skin. */
const FW_COLOR = "#185FA5";
const EW_COLOR = "#D85A30";
const DIV_COLOR = "#14213D";
const GRID_COLOR = "#E7E0D4";
const TEXT_COLOR = "#6E6459";
const STALE_BAND = "rgba(185, 138, 27, 0.10)";
const GOLD_FILL = "rgba(155, 131, 69, 0.10)";

const PAD_L = 34, PAD_R = 66, PAD_T = 8;
const TOP_H = 190, PANE_GAP = 18, BOT_H = 76, AXIS_H = 28;
const CANVAS_H = PAD_T + TOP_H + PANE_GAP + BOT_H + AXIS_H;   // 320

let drawQueued = false;
function scheduleDraw() {
  if (drawQueued) return;
  drawQueued = true;
  requestAnimationFrame(() => { drawQueued = false; drawChart(); });
}

function drawChart() {
  const view = frozen && frozenHistory ? frozenHistory : history;

  const dpr = window.devicePixelRatio || 1;
  const wCss = canvas.clientWidth;
  if (canvas.width !== Math.round(wCss * dpr) || canvas.height !== Math.round(CANVAS_H * dpr)) {
    canvas.width = Math.round(wCss * dpr);
    canvas.height = Math.round(CANVAS_H * dpr);
  }
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, wCss, CANVAS_H);

  const plotW = wCss - PAD_L - PAD_R;
  const plotR = PAD_L + plotW;
  const topY = PAD_T;                       // top pane: consensus 0–100
  const botY = PAD_T + TOP_H + PANE_GAP;    // bottom pane: divergence, zero-centered
  const axisY = botY + BOT_H;

  const xStep = plotW / (MAX_POINTS - 1);
  const x0 = plotR - (view.length - 1) * xStep;   // newest at right edge
  const xAt = i => x0 + i * xStep;

  ctx.font = "10px Consolas, monospace";

  /* Stale bands first (behind everything), spanning both panes. */
  let runStart = -1;
  for (let i = 0; i <= view.length; i++) {
    const inStale = i < view.length && view[i].stale > 0;
    if (inStale && runStart < 0) runStart = i;
    if (!inStale && runStart >= 0) {
      const xs = Math.max(PAD_L, xAt(runStart) - xStep / 2);
      const xe = Math.min(plotR, xAt(i - 1) + xStep / 2);
      ctx.fillStyle = STALE_BAND;
      ctx.fillRect(xs, topY, xe - xs, TOP_H);
      ctx.fillRect(xs, botY, xe - xs, BOT_H);
      runStart = -1;
    }
  }

  /* Top pane grid: 0 / 25 / 50 / 75 / 100 (solid hairlines, 50 emphasized). */
  ctx.fillStyle = TEXT_COLOR;
  for (const v of [0, 25, 50, 75, 100]) {
    const y = topY + TOP_H * (1 - v / 100);
    ctx.strokeStyle = GRID_COLOR;
    ctx.lineWidth = v === 50 ? 1.2 : 0.6;
    ctx.beginPath();
    ctx.moveTo(PAD_L, y);
    ctx.lineTo(plotR, y);
    ctx.stroke();
    ctx.fillText(String(v), 4, y + 3);
  }

  /* Bottom pane: symmetric zero-centered scale sized to the data. */
  let dMax = 0.75;
  for (const p of view) dMax = Math.max(dMax, Math.abs(p.delta));
  dMax = Math.ceil(dMax * 2) / 2;
  const dY = v => botY + BOT_H * (0.5 - v / (2 * dMax));

  for (const v of [dMax, 0, -dMax]) {
    const y = dY(v);
    ctx.strokeStyle = GRID_COLOR;
    ctx.lineWidth = v === 0 ? 1.2 : 0.6;
    ctx.beginPath();
    ctx.moveTo(PAD_L, y);
    ctx.lineTo(plotR, y);
    ctx.stroke();
    ctx.fillStyle = TEXT_COLOR;
    ctx.fillText((v > 0 ? "+" : "") + v.toFixed(1), 4, y + 3);
  }

  /* Time axis: ticks at round offsets back from "now". */
  if (view.length >= 2) {
    const tLast = view[view.length - 1].t;
    for (const backS of [0, 30, 60, 90, 120]) {
      let idx = -1;
      for (let i = view.length - 1; i >= 0; i--) {
        if (tLast - view[i].t >= backS * 1000) { idx = i; break; }
      }
      if (backS === 0) idx = view.length - 1;
      if (idx < 0) continue;
      const x = xAt(idx);
      if (x < PAD_L - 1) continue;
      ctx.strokeStyle = GRID_COLOR;
      ctx.lineWidth = 1;
      ctx.beginPath();
      ctx.moveTo(x, axisY);
      ctx.lineTo(x, axisY + 4);
      ctx.stroke();
      ctx.fillStyle = TEXT_COLOR;
      const label = backS === 0 ? "now" : `−${backS}s`;
      const tw = ctx.measureText(label).width;
      ctx.fillText(label, Math.min(x - tw / 2, wCss - tw - 2), axisY + 15);
    }
  }

  if (view.length < 2) return;

  /* Series. */
  const yTop = key => i => topY + TOP_H * (1 - clamp01(view[i][key] / 100));
  drawLine(view, xAt, yTop("ew"), EW_COLOR, 2, 0.85);
  drawLine(view, xAt, yTop("fw"), FW_COLOR, 2, 1.0);

  /* Divergence: gold wash toward the zero line, then the 2px navy line. */
  ctx.beginPath();
  ctx.moveTo(xAt(0), dY(0));
  for (let i = 0; i < view.length; i++) ctx.lineTo(xAt(i), dY(view[i].delta));
  ctx.lineTo(xAt(view.length - 1), dY(0));
  ctx.closePath();
  ctx.fillStyle = GOLD_FILL;
  ctx.fill();
  drawLine(view, xAt, i => dY(view[i].delta), DIV_COLOR, 2, 1.0);

  /* Right-edge value chips (direct end-labels; text in ink, not series color). */
  const last = view[view.length - 1];
  const chips = [
    { label: "FW " + last.fw.toFixed(1), y: yTop("fw")(view.length - 1), color: FW_COLOR },
    { label: "EW " + last.ew.toFixed(1), y: yTop("ew")(view.length - 1), color: EW_COLOR },
  ];
  chips.sort((a, b) => a.y - b.y);
  if (chips[1].y - chips[0].y < 18) {          // collision: nudge apart
    const mid = (chips[0].y + chips[1].y) / 2;
    chips[0].y = mid - 9;
    chips[1].y = mid + 9;
  }
  for (const c of chips) drawChip(plotR + 6, clampY(c.y, topY, topY + TOP_H), c);
  drawChip(plotR + 6, clampY(dY(last.delta), botY, botY + BOT_H),
    { label: "Δ " + (last.delta >= 0 ? "+" : "") + last.delta.toFixed(2), color: DIV_COLOR });

  /* Crosshair. */
  if (hoverOffset !== null) {
    const idx = Math.max(0, Math.min(view.length - 1, view.length - 1 - hoverOffset));
    const x = xAt(idx);
    ctx.strokeStyle = "rgba(38, 32, 25, 0.45)";
    ctx.lineWidth = 1;
    ctx.beginPath();
    ctx.moveTo(x, topY);
    ctx.lineTo(x, axisY);
    ctx.stroke();

    for (const [y, color] of [
      [yTop("fw")(idx), FW_COLOR],
      [yTop("ew")(idx), EW_COLOR],
      [dY(view[idx].delta), DIV_COLOR],
    ]) {
      ctx.beginPath();
      ctx.arc(x, y, 4, 0, Math.PI * 2);
      ctx.fillStyle = color;
      ctx.fill();
      ctx.lineWidth = 2;
      ctx.strokeStyle = "#FFFFFF";
      ctx.stroke();
    }
    updateCrossChip(view, idx, x, wCss);
  } else {
    crossChip.hidden = true;
  }
}

function drawLine(view, xAt, yAt, color, width, alpha) {
  ctx.strokeStyle = color;
  ctx.lineWidth = width;
  ctx.lineJoin = "round";
  ctx.lineCap = "round";
  ctx.globalAlpha = alpha;
  ctx.beginPath();
  for (let i = 0; i < view.length; i++) {
    const x = xAt(i), y = yAt(i);
    if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
  }
  ctx.stroke();
  ctx.globalAlpha = 1.0;
}

function drawChip(x, y, chip) {
  const padX = 5, h = 16;
  const w = ctx.measureText(chip.label).width + padX * 2 + 3;
  ctx.fillStyle = "#FFFFFF";
  ctx.strokeStyle = GRID_COLOR;
  ctx.lineWidth = 1;
  roundRect(x, y - h / 2, w, h, 3);
  ctx.fill();
  ctx.stroke();
  ctx.fillStyle = chip.color;
  ctx.fillRect(x, y - h / 2, 3, h);
  ctx.fillStyle = "#262019";
  ctx.fillText(chip.label, x + 3 + padX, y + 3);
}

function roundRect(x, y, w, h, r) {
  ctx.beginPath();
  ctx.moveTo(x + r, y);
  ctx.arcTo(x + w, y, x + w, y + h, r);
  ctx.arcTo(x + w, y + h, x, y + h, r);
  ctx.arcTo(x, y + h, x, y, r);
  ctx.arcTo(x, y, x + w, y, r);
  ctx.closePath();
}

function clampY(y, lo, hi) { return Math.max(lo + 8, Math.min(hi - 8, y)); }

function updateCrossChip(view, idx, x, wCss) {
  const p = view[idx];
  const tLast = view[view.length - 1].t;
  const backS = (tLast - p.t) / 1000;

  const frag = document.createDocumentFragment();
  const addKey = color => {
    const k = document.createElement("span");
    k.className = "key";
    k.style.background = color;
    frag.appendChild(k);
  };
  const addText = t => frag.appendChild(document.createTextNode(t));
  const addSep = () => {
    const s = document.createElement("span");
    s.className = "sep";
    s.textContent = "·";
    frag.appendChild(s);
  };

  addText(backS < 0.4 ? "now" : `−${backS.toFixed(1)}s`);
  addSep();
  addKey(FW_COLOR); addText("FW " + p.fw.toFixed(1));
  addSep();
  addKey(EW_COLOR); addText("EW " + p.ew.toFixed(1));
  addSep();
  addKey(DIV_COLOR); addText("Δ " + (p.delta >= 0 ? "+" : "") + p.delta.toFixed(2));
  addSep();
  addText(p.stale > 0 ? `${p.stale} stale` : "all fresh");

  crossChip.replaceChildren(frag);
  crossChip.hidden = false;
  const chipW = crossChip.offsetWidth;
  crossChip.style.left = Math.max(0, Math.min(x + 10, wCss - chipW - 4)) + "px";
}

/* Crosshair input: pointer (snap to nearest point) + keyboard fallback. */
canvas.addEventListener("pointermove", e => {
  const rect = canvas.getBoundingClientRect();
  const x = e.clientX - rect.left;
  const plotR = canvas.clientWidth - PAD_R;
  const xStep = (plotR - PAD_L) / (MAX_POINTS - 1);
  hoverOffset = Math.max(0, Math.round((plotR - x) / xStep));
  scheduleDraw();
});
canvas.addEventListener("pointerleave", () => {
  hoverOffset = null;
  scheduleDraw();
});
canvas.addEventListener("keydown", e => {
  if (e.key === "ArrowLeft") {
    hoverOffset = (hoverOffset ?? -1) + 1;         // older
  } else if (e.key === "ArrowRight") {
    hoverOffset = Math.max(0, (hoverOffset ?? 1) - 1);   // newer
  } else if (e.key === "Escape") {
    hoverOffset = null;
  } else {
    return;
  }
  e.preventDefault();
  scheduleDraw();
});

window.addEventListener("resize", scheduleDraw);

/* ── Formatting helpers ──────────────────────────────────── */

function clamp01(v) { return Math.max(0, Math.min(1, v)); }

function fmtRaw(v) {
  if (v === null || v === undefined || Number.isNaN(v)) return "—";
  const a = Math.abs(v);
  if (a >= 10000) return v.toLocaleString("en-US", { maximumFractionDigits: 0 });
  if (a >= 100) return v.toFixed(1);
  if (a >= 1) return v.toFixed(2);
  return v.toFixed(3);
}

function fmtAge(ms) {
  if (ms === null || ms === undefined || ms < 0) return "—";
  const s = ms / 1000;
  return (s < 10 ? s.toFixed(1) : String(Math.round(s))) + "s ago";
}

function fmtCadence(ms) {
  if (!ms) return "—";
  return ms >= 1000 ? (ms / 1000) + " s" : ms + " ms";
}

connect();
