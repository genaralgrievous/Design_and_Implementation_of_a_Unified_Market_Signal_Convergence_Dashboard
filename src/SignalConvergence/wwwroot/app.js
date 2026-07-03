/* Unified Signal Convergence dashboard client.
 *
 * Pure renderer: every number on this page was computed by the C#
 * SignalAggregator and arrives as a JSON frame over the WebSocket.
 * No indicator or aggregation math is performed here.
 */
"use strict";

const MAX_POINTS = 480;               // ~2 minutes of history at 4 Hz
const history = [];                   // ring buffer of {fw, ew}

const $ = id => document.getElementById(id);
const rowCache = new Map();           // indicator name -> row element refs

/* ── WebSocket lifecycle ─────────────────────────────────── */

let reconnectDelay = 500;

function connect() {
  const ws = new WebSocket(`ws://${location.host}/ws`);

  ws.onopen = () => {
    reconnectDelay = 500;
    setConnected(true);
  };

  ws.onmessage = e => {
    let frame;
    try { frame = JSON.parse(e.data); } catch { return; }
    render(frame);
  };

  ws.onclose = () => {
    setConnected(false);
    setTimeout(connect, reconnectDelay);
    reconnectDelay = Math.min(reconnectDelay * 2, 8000);   // backoff, cap 8s
  };

  ws.onerror = () => ws.close();
}

function setConnected(on) {
  $("conn-dot").className = "dot " + (on ? "on" : "off");
  $("conn-text").textContent = on ? "connected" : "reconnecting…";
}

/* ── Rendering ───────────────────────────────────────────── */

function render(frame) {
  $("mode").textContent = frame.mode;
  $("symbol").textContent = frame.symbol;
  $("regime").textContent = frame.regime;
  $("price").textContent = fmtRaw(frame.price);

  const fw = frame.consensusFreshnessWeighted;
  const ew = frame.consensusEqualWeighted;

  $("fw-score").textContent = fw.toFixed(1);
  $("fw-label").textContent = scoreLabel(fw);
  $("fw-bar").style.width = clamp01(fw / 100) * 100 + "%";

  $("ew-score").textContent = ew.toFixed(1);
  $("ew-bar").style.width = clamp01(ew / 100) * 100 + "%";

  const delta = fw - ew;
  $("delta-score").textContent = (delta >= 0 ? "+" : "") + delta.toFixed(2);

  renderIndicators(frame.indicators);

  history.push({ fw, ew });
  if (history.length > MAX_POINTS) history.shift();
  drawChart();
}

function renderIndicators(indicators) {
  const tbody = document.querySelector("#indicator-table tbody");

  for (const ind of indicators) {
    let refs = rowCache.get(ind.name);
    if (!refs) {
      refs = buildRow(ind);
      rowCache.set(ind.name, refs);
      tbody.appendChild(refs.row);
    }

    refs.raw.textContent = fmtRaw(ind.raw);
    refs.normFill.style.width = clamp01(ind.normalized / 100) * 100 + "%";
    refs.normVal.textContent = ind.normalized.toFixed(1);
    refs.weight.textContent = ind.weight.toFixed(0);

    const f = ind.freshness;
    refs.fresh.textContent = Math.round(f * 100) + "%";
    refs.fresh.className = "fresh-pill " +
      (f >= 0.99 ? "fresh" : f >= 0.5 ? "aging" : "stale");
  }
}

function buildRow(ind) {
  const row = document.createElement("tr");

  const name = document.createElement("td");
  const nameLine = document.createElement("div");
  nameLine.className = "ind-name";
  nameLine.textContent = ind.name;
  if (ind.isInverse) {
    const tag = document.createElement("span");
    tag.className = "inverse-tag";
    tag.title = "Higher raw value is bearish — contribution is inverted";
    tag.textContent = "inverse";
    nameLine.appendChild(tag);
  }
  const meta = document.createElement("div");
  meta.className = "ind-meta";
  meta.textContent = "cadence " + fmtCadence(ind.cadenceMs);
  name.append(nameLine, meta);

  const raw = document.createElement("td");
  raw.className = "raw";

  const norm = document.createElement("td");
  const normCell = document.createElement("div");
  normCell.className = "norm-cell";
  const track = document.createElement("div");
  track.className = "norm-track";
  const normFill = document.createElement("div");
  normFill.className = "norm-fill";
  track.appendChild(normFill);
  const normVal = document.createElement("span");
  normVal.className = "norm-val";
  normCell.append(track, normVal);
  norm.appendChild(normCell);

  const freshCell = document.createElement("td");
  const fresh = document.createElement("span");
  fresh.className = "fresh-pill fresh";
  freshCell.appendChild(fresh);

  const weight = document.createElement("td");
  weight.className = "weight";

  row.append(name, raw, norm, freshCell, weight);
  return { row, raw, normFill, normVal, fresh, weight };
}

/* ── Consensus history chart ─────────────────────────────── */

const canvas = $("chart");
const ctx = canvas.getContext("2d");

const FW_COLOR = "#185FA5";
const EW_COLOR = "#D85A30";
const GRID_COLOR = "#E8E5DD";
const TEXT_COLOR = "#3D4F73";

function drawChart() {
  const dpr = window.devicePixelRatio || 1;
  const wCss = canvas.clientWidth;
  const hCss = 220;
  if (canvas.width !== wCss * dpr) {
    canvas.width = wCss * dpr;
    canvas.height = hCss * dpr;
  }
  ctx.setTransform(dpr, 0, 0, dpr, 0, 0);
  ctx.clearRect(0, 0, wCss, hCss);

  const padL = 30, padR = 8, padT = 8, padB = 18;
  const plotW = wCss - padL - padR;
  const plotH = hCss - padT - padB;

  // grid: 0 / 25 / 50 / 75 / 100
  ctx.font = "10px Consolas, monospace";
  ctx.fillStyle = TEXT_COLOR;
  for (const v of [0, 25, 50, 75, 100]) {
    const y = padT + plotH * (1 - v / 100);
    ctx.strokeStyle = GRID_COLOR;
    ctx.lineWidth = v === 50 ? 1.2 : 0.6;
    ctx.setLineDash(v === 50 ? [4, 3] : []);
    ctx.beginPath();
    ctx.moveTo(padL, y);
    ctx.lineTo(wCss - padR, y);
    ctx.stroke();
    ctx.setLineDash([]);
    ctx.fillText(String(v), 4, y + 3);
  }

  if (history.length < 2) return;

  const xStep = plotW / (MAX_POINTS - 1);
  const x0 = padL + plotW - (history.length - 1) * xStep;  // newest at right edge

  drawSeries("ew", EW_COLOR, 1.2, 0.85);
  drawSeries("fw", FW_COLOR, 1.6, 1.0);

  function drawSeries(key, color, width, alpha) {
    ctx.strokeStyle = color;
    ctx.lineWidth = width;
    ctx.globalAlpha = alpha;
    ctx.beginPath();
    history.forEach((pt, i) => {
      const x = x0 + i * xStep;
      const y = padT + plotH * (1 - clamp01(pt[key] / 100));
      if (i === 0) ctx.moveTo(x, y); else ctx.lineTo(x, y);
    });
    ctx.stroke();
    ctx.globalAlpha = 1.0;
  }
}

window.addEventListener("resize", drawChart);

/* ── Formatting helpers ──────────────────────────────────── */

function clamp01(v) { return Math.max(0, Math.min(1, v)); }

function scoreLabel(score) {
  if (score >= 70) return "Bullish";
  if (score >= 55) return "Lean bull";
  if (score >= 45) return "Neutral";
  if (score >= 30) return "Lean bear";
  return "Bearish";
}

function fmtRaw(v) {
  if (v === null || v === undefined || Number.isNaN(v)) return "—";
  const a = Math.abs(v);
  if (a >= 10000) return v.toLocaleString("en-US", { maximumFractionDigits: 0 });
  if (a >= 100) return v.toFixed(1);
  if (a >= 1) return v.toFixed(2);
  return v.toFixed(3);
}

function fmtCadence(ms) {
  if (!ms) return "—";
  return ms >= 1000 ? (ms / 1000) + " s" : ms + " ms";
}

connect();
