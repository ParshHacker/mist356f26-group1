"use strict";

/* Inflation Comparison System: front end.
   Plain JavaScript, no build step and no libraries. It talks to the API in ../API:

     GET  /api/status                         what data, which user, is the assistant on
     GET  /api/items                          the items that have BLS prices
     POST /api/check                          judge a price (and save it for a signed-in user)
     GET  /api/items/{id}/series              published prices + forecast, for the chart
     GET  /api/history                        the user's logged prices
     POST /api/chat, /api/chat/reset          the assistant

   Every number shown here comes from the API. This file only lays it out. */

const $ = (id) => document.getElementById(id);

const state = {
  status: null,
  items: [],
  item: null,          // the item currently picked
  lastCheck: null,     // { itemId, result } from the latest price check, to mark on the chart
  series: null,        // chart data for state.item
  rangeMonths: 60,     // how much history the chart shows; 0 = all
  monthsAhead: 12,
  conversationId: newId(),
  chatBusy: false,
};

// ---------------------------------------------------------------- helpers

function newId() {
  return (window.crypto && crypto.randomUUID) ? crypto.randomUUID() : "c" + Date.now() + Math.random().toString(16).slice(2);
}

/** Calls the API. Throws an Error whose message is safe to show to the user. */
async function api(path, body) {
  const options = body === undefined
    ? {}
    : { method: "POST", headers: { "content-type": "application/json" }, body: JSON.stringify(body) };

  let response;
  try {
    response = await fetch(path, options);
  } catch {
    throw new Error("Can't reach the server. Check that the API is still running.");
  }

  let data = null;
  try { data = await response.json(); } catch { /* no JSON body */ }

  if (!response.ok) throw new Error((data && data.error) || `The server answered with an error (${response.status}).`);
  return data;
}

const dollars = new Intl.NumberFormat("en-US", { style: "currency", currency: "USD" });

/** $4.29 normally; prices under a dollar keep a third decimal when it matters ($0.197). */
function money(value) {
  if (value === null || value === undefined) return "";
  if (Math.abs(value) >= 1) return dollars.format(value);
  const thousandths = Math.round(value * 1000);
  return "$" + (thousandths % 10 === 0 ? value.toFixed(2) : value.toFixed(3));
}

function percent(value) {
  const sign = value > 0 ? "+" : value < 0 ? "−" : "";
  return sign + Math.abs(value).toFixed(1) + "%";
}

const MONTHS = ["Jan", "Feb", "Mar", "Apr", "May", "Jun", "Jul", "Aug", "Sep", "Oct", "Nov", "Dec"];
const monthIndex = (key) => Number(key.slice(0, 4)) * 12 + Number(key.slice(5, 7)) - 1;   // "2026-07" -> months since year 0
const monthLabel = (index) => `${MONTHS[index % 12]} ${Math.floor(index / 12)}`;

/** "4.29", "$4.29" and "1,299.00" are fine. "4,29" is refused rather than read as 429. */
function parseAmount(text) {
  const typed = String(text).trim().replace(/^\$\s*/, "");
  if (!/^(\d+|\d{1,3}(,\d{3})+)?(\.\d*)?$/.test(typed) || !/\d/.test(typed)) return NaN;
  return Number(typed.replace(/,/g, ""));
}

function make(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text !== undefined) node.textContent = text;
  return node;
}

const VERDICTS = {
  Overpaid: { label: "Overpaid", mark: "mark-over" },
  JustRight: { label: "Just right", mark: "mark-fair" },
  Underpaid: { label: "Underpaid", mark: "mark-under" },
};

// ---------------------------------------------------------------- start

init();

async function init() {
  setupForm();
  setupChartControls();
  setupChat();

  try {
    [state.status, state.items] = await Promise.all([api("/api/status"), api("/api/items")]);
  } catch (error) {
    showFormError(error.message);
    return;
  }

  renderStatus();
  setupItemPicker();

  // Start on a familiar item so the chart is not empty.
  const first = state.items.find((i) => i.name === "Milk, fresh, whole, fortified") || state.items[0];
  if (first) selectItem(first);

  loadHistory();
}

function renderStatus() {
  const s = state.status;
  $("data-through").textContent = `BLS prices through ${s.dataThrough}`;
  $("signed-in").textContent = s.user ? `Signed in as ${s.user.username}` : "Guest: nothing is saved";
  $("item-input").placeholder = `Search ${s.itemCount} items, like milk or gasoline`;

  if (!s.assistant.enabled) {
    $("chat-off").textContent = s.assistant.status;
    $("chat-off").hidden = false;
    $("chat-input").disabled = true;
    $("chat-send").disabled = true;
    $("chat-reset").hidden = true;
    document.querySelectorAll("#chat-ideas button").forEach((b) => { b.disabled = true; });
  }
}

// ---------------------------------------------------------------- item picker

function setupItemPicker() {
  const input = $("item-input");
  const list = $("item-list");
  let matches = [];
  let active = -1;

  // Same rules as PriceService.SearchItems on the server: drop filler words, and trim a
  // plural ending when at least three letters are left ("eggs" -> "egg", "gas" stays "gas").
  const filler = new Set(["of", "the", "for", "per", "and", "an"]);
  const words = (text) => text.toLowerCase().split(/[\s,.;]+/)
    .map((w) => w.replace(/(ies|es|s|y)$/, (end) => (w.length - end.length >= 3 ? "" : end)))
    .filter((w) => w.length > 1 && !filler.has(w));

  function open(filterText) {
    const wanted = words(filterText);
    matches = state.items.filter((item) => wanted.every((w) => item.name.toLowerCase().includes(w)));
    active = matches.length ? Math.max(0, matches.findIndex((m) => state.item && m.itemId === state.item.itemId)) : -1;

    list.replaceChildren();
    if (matches.length === 0) {
      const none = make("li", "combo-none", "No item matches that. Try one word, like milk.");
      none.setAttribute("role", "option");
      none.setAttribute("aria-disabled", "true");
      list.append(none);
    }
    matches.forEach((item, index) => {
      const option = make("li");
      option.id = "item-option-" + index;
      option.setAttribute("role", "option");
      option.setAttribute("aria-selected", String(Boolean(state.item && item.itemId === state.item.itemId)));
      option.append(make("span", "opt-name", item.name), make("span", "opt-meta", `${money(item.latestPrice)} per ${item.unit}`));
      // mousedown, not click: it fires before the input loses focus.
      option.addEventListener("mousedown", (event) => { event.preventDefault(); choose(item); });
      list.append(option);
    });

    list.hidden = false;
    input.setAttribute("aria-expanded", "true");
    highlight();
  }

  function close() {
    list.hidden = true;
    input.setAttribute("aria-expanded", "false");
    input.removeAttribute("aria-activedescendant");
  }

  function highlight() {
    [...list.children].forEach((node, index) => node.classList.toggle("active", index === active));
    if (active >= 0 && list.children[active]) {
      input.setAttribute("aria-activedescendant", list.children[active].id);
      list.children[active].scrollIntoView({ block: "nearest" });
    } else {
      input.removeAttribute("aria-activedescendant");   // nothing is highlighted, so nothing may be announced as active
    }
  }

  function choose(item) {
    selectItem(item);
    close();
    $("price-input").focus();
  }

  input.addEventListener("focus", () => { input.select(); open(""); });
  input.addEventListener("input", () => open(input.value));
  input.addEventListener("blur", () => {
    close();
    input.value = state.item ? state.item.name : "";   // typing without choosing changes nothing
  });
  input.addEventListener("keydown", (event) => {
    if (event.key === "ArrowDown" || event.key === "ArrowUp") {
      event.preventDefault();
      if (list.hidden) { open(""); return; }
      if (matches.length) active = (active + (event.key === "ArrowDown" ? 1 : matches.length - 1)) % matches.length;
      highlight();
    } else if (event.key === "Enter") {
      if (!list.hidden && active >= 0) { event.preventDefault(); choose(matches[active]); }
    } else if (event.key === "Escape") {
      close();
      input.value = state.item ? state.item.name : "";
    }
  });
}

function selectItem(item) {
  state.item = item;
  state.series = null;
  $("item-input").value = item.name;
  $("unit-label").textContent = item.unit;
  $("trend-subtitle").textContent = `${item.name}, price per ${item.unit}`;
  loadSeries();
}

// ---------------------------------------------------------------- price check

function setupForm() {
  $("check-form").addEventListener("submit", async (event) => {
    event.preventDefault();
    showFormError(null);

    if (!state.item) return showFormError("Pick an item from the list first.");
    const price = parseAmount($("price-input").value);
    if (!(price > 0)) return showFormError("Enter the price you paid as a number with a period for cents, like 4.29.");
    const quantity = parseAmount($("qty-input").value || "1");
    if (!(quantity > 0)) return showFormError("Enter how many you bought, like 1 or 2.5.");

    const button = $("check-button");
    button.disabled = true;
    try {
      const result = await api("/api/check", { itemId: state.item.itemId, pricePaid: price, quantity });
      state.lastCheck = { itemId: state.item.itemId, result };
      renderResult(result);
      drawChart();
      loadHistory();
    } catch (error) {
      showFormError(error.message);
    } finally {
      button.disabled = false;
    }
  });
}

function showFormError(message) {
  $("form-error").textContent = message || "";
  $("form-error").hidden = !message;
}

/** Prints a price the way a shelf tag does: big dollars, small raised cents. */
function setTagPrice(node, value) {
  node.replaceChildren();
  if (value < 1) {
    const cents = Math.round(value * 1000) / 10;                 // 0.197 -> 19.7
    node.append(make("span", "dollars", String(cents)), make("span", "cur cur-after", "¢"));
  } else {
    const [whole, cents] = value.toFixed(2).split(".");
    node.append(make("span", "cur", "$"), make("span", "dollars", Number(whole).toLocaleString("en-US")), make("span", "cents", cents));
  }
  node.setAttribute("aria-label", money(value));
}

function renderResult(r) {
  $("result-empty").hidden = true;
  $("result-body").hidden = false;

  setTagPrice($("tag-you-price"), r.paidPerUnit);
  $("tag-you-unit").textContent = `per ${r.unit}`;
  setTagPrice($("tag-expected-price"), r.expectedPrice);
  $("tag-expected-unit").textContent = r.isEstimate ? `U.S. average, estimated for ${r.estimateFor}` : `U.S. average, ${r.dataThrough}`;

  const verdict = VERDICTS[r.verdict];
  $("verdict-chip").replaceChildren(make("span", "mark " + verdict.mark), document.createTextNode(verdict.label));

  const gap = `${Math.abs(r.percentDiff).toFixed(1)}%`;
  const range = `${money(r.fairLow)} to ${money(r.fairHigh)}`;
  let sentence;
  if (r.verdict === "Overpaid") sentence = `${money(r.paidPerUnit)} is ${gap} above the expected ${money(r.expectedPrice)}, and past the top of the fair range (${range}).`;
  else if (r.verdict === "Underpaid") sentence = `${money(r.paidPerUnit)} is ${gap} below the expected ${money(r.expectedPrice)}, and under the fair range (${range}). That's a good deal.`;
  else sentence = `${money(r.paidPerUnit)} is inside the fair range of ${range}. The expected price is ${money(r.expectedPrice)}.`;
  if (r.quantity !== 1) sentence = `You paid ${money(r.pricePaid)} for ${r.quantity}, which is ${money(r.paidPerUnit)} each. ` + sentence;
  $("verdict-text").textContent = sentence;

  const basis = r.isEstimate
    ? `BLS has published prices through ${r.dataThrough}, so the expected price is an estimate and the fair range is plus or minus ${r.fairRangePercent}%.`
    : `Compared with the BLS average for ${r.dataThrough}. The fair range is plus or minus ${r.fairRangePercent}%.`;
  const saved = r.savedToHistory ? "Saved to your history." : "Not saved, because you're browsing as a guest.";
  $("verdict-note").textContent = `${basis} ${saved}`;

  // The rail spans the expected price plus or minus 2.5 fair ranges, so the fair range is its middle 40%.
  const span = 2.5 * (r.fairRangePercent / 100);
  const position = (price) => 50 + ((price / r.expectedPrice - 1) / span) * 50;
  const low = position(r.fairLow), high = position(r.fairHigh);
  const spot = Math.min(98.5, Math.max(1.5, position(r.paidPerUnit)));

  $("rail-fair").style.left = low + "%";
  $("rail-fair").style.width = (high - low) + "%";

  const marker = $("rail-marker");
  marker.style.left = spot + "%";
  marker.classList.toggle("at-left", spot < 14);
  marker.classList.toggle("at-right", spot > 86);
  $("rail-marker-label").textContent = `You paid ${money(r.paidPerUnit)}`;

  setStop($("rail-low"), low, money(r.fairLow), "fair from");
  setStop($("rail-mid"), 50, money(r.expectedPrice), "expected");
  setStop($("rail-high"), high, money(r.fairHigh), "fair up to");

  $("rail").setAttribute("aria-label",
    `Price scale. Fair range ${range}, expected ${money(r.expectedPrice)}. You paid ${money(r.paidPerUnit)}: ${verdict.label}.`);
}

function setStop(node, leftPercent, value, caption) {
  node.style.left = leftPercent + "%";
  node.replaceChildren(make("b", "", value), document.createTextNode(caption));
}

// ---------------------------------------------------------------- chart

function setupChartControls() {
  document.querySelectorAll(".segmented button").forEach((button) => {
    button.addEventListener("click", () => {
      state.rangeMonths = Number(button.dataset.range);
      document.querySelectorAll(".segmented button").forEach((b) => b.setAttribute("aria-pressed", String(b === button)));
      drawChart();
    });
  });

  $("horizon").addEventListener("change", () => {
    state.monthsAhead = Number($("horizon").value);
    loadSeries();
  });

  // Redraw at the real pixel width so text never scales down on a small screen.
  let queued = false;
  new ResizeObserver(() => {
    if (queued) return;
    queued = true;
    requestAnimationFrame(() => { queued = false; drawChart(); });
  }).observe($("chart"));
}

let seriesRequests = 0;

async function loadSeries() {
  const item = state.item;
  if (!item) return;
  const request = ++seriesRequests;
  $("chart").style.opacity = "0.5";            // keep the old drawing, dimmed, while loading
  try {
    const series = await api(`/api/items/${item.itemId}/series?monthsAhead=${state.monthsAhead}`);
    if (request !== seriesRequests) return;    // a newer request has been made since; drop this answer
    state.series = series;
    $("chart-empty").textContent = "Pick an item to see its price trend.";
  } catch (error) {
    if (request !== seriesRequests) return;
    state.series = null;
    $("chart-empty").textContent = `The chart could not be loaded. ${error.message}`;
    $("chart-caption").textContent = "";
  } finally {
    if (request === seriesRequests) $("chart").style.opacity = "";
  }
  drawChart();
}

const SVG_NS = "http://www.w3.org/2000/svg";
function svg(name, attributes, text) {
  const node = document.createElementNS(SVG_NS, name);
  for (const key in attributes) node.setAttribute(key, attributes[key]);
  if (text !== undefined) node.textContent = text;
  return node;
}

/** Round axis values: steps of 1, 2, 2.5 or 5 times a power of ten. */
function niceTicks(low, high, target) {
  const rough = (high - low) / target || 1;
  const power = Math.pow(10, Math.floor(Math.log10(rough)));
  const step = [1, 2, 2.5, 5, 10].map((m) => m * power).find((s) => s >= rough);
  const first = Math.floor(low / step + 1e-9) * step;
  const ticks = [];
  for (let v = first; v < high + step - 1e-9; v += step) ticks.push(Number(v.toFixed(6)));
  return { ticks, step };
}

function axisMoney(value, step) {
  const digits = step >= 1 ? 0 : step >= 0.01 ? 2 : 3;
  return "$" + value.toFixed(digits);
}

function drawChart() {
  const host = $("chart");
  const s = state.series;
  hideTip();
  host.replaceChildren();
  $("chart-empty").hidden = Boolean(s);
  $("chart-keys").hidden = !s;
  if (!s) { fillChartTable(null); return; }

  const published = s.history.map((p) => ({ t: monthIndex(p.month), price: p.price }));
  const forecast = s.forecast.map((p) => ({ t: monthIndex(p.month), price: p.price, low: p.low, high: p.high, forecast: true }));
  const last = published[published.length - 1];
  const startT = state.rangeMonths ? Math.max(published[0].t, last.t - state.rangeMonths + 1) : published[0].t;
  const endT = forecast.length ? forecast[forecast.length - 1].t : last.t;
  const shown = published.filter((p) => p.t >= startT);
  const todayT = monthIndex(s.currentMonth);

  // y range: everything drawn, plus the user's own price when it is close enough to fit.
  let low = Math.min(...shown.map((p) => p.price), ...forecast.map((p) => p.low));
  let high = Math.max(...shown.map((p) => p.price), ...forecast.map((p) => p.high));
  let you = null, youOffChart = false;
  if (state.lastCheck && state.item && state.lastCheck.itemId === state.item.itemId) {
    const paid = state.lastCheck.result.paidPerUnit;
    const room = high - low;
    if (paid >= low - room && paid <= high + room) {
      you = { t: Math.min(Math.max(todayT, startT), endT), price: paid };
      low = Math.min(low, paid - room * 0.12);          // a little air so the dot never sits on the axis
      high = Math.max(high, paid + room * 0.12);
    } else {
      youOffChart = true;
    }
  }
  const pad = high > low ? 0 : (high * 0.05 || 1);       // only a flat line needs padding; round ticks add the rest
  const { ticks, step } = niceTicks(low - pad, high + pad, 5);
  low = ticks[0]; high = ticks[ticks.length - 1];

  const width = Math.max(300, Math.floor(host.clientWidth));
  const height = width < 520 ? 250 : 320;
  const margin = { top: 20, right: 16, bottom: 28, left: 8 + axisMoney(high, step).length * 7.2 };
  const innerW = width - margin.left - margin.right;
  const innerH = height - margin.top - margin.bottom;
  const x = (t) => margin.left + (endT === startT ? innerW / 2 : ((t - startT) / (endT - startT)) * innerW);
  const y = (v) => margin.top + (1 - (v - low) / (high - low)) * innerH;
  const path = (points) => points.map((p, i) => `${i ? "L" : "M"}${x(p.t).toFixed(1)},${y(p.price).toFixed(1)}`).join("");

  const root = svg("svg", { viewBox: `0 0 ${width} ${height}`, width, height, "aria-hidden": "true" });

  // grid and y labels
  for (const value of ticks) {
    root.append(svg("line", { class: "c-grid", x1: margin.left, x2: width - margin.right, y1: y(value), y2: y(value) }));
    root.append(svg("text", { class: "c-tick", x: margin.left - 8, y: y(value) + 4, "text-anchor": "end" }, axisMoney(value, step)));
  }
  root.append(svg("line", { class: "c-axis", x1: margin.left, x2: width - margin.right, y1: y(low), y2: y(low) }));

  // x labels: years, or months when zoomed in
  const total = endT - startT;
  const every = total > 96 ? 24 : total > 42 ? 12 : total > 18 ? 6 : 3;
  for (let t = Math.ceil(startT / every) * every; t <= endT; t += every) {
    if (x(t) < margin.left + 14 || x(t) > width - margin.right - 14) continue;
    const text = t % 12 === 0 ? String(t / 12) : MONTHS[t % 12];
    root.append(svg("text", { class: "c-tick", x: x(t), y: height - 8, "text-anchor": "middle" }, text));
  }

  // "today": where published data stops being enough and the estimate takes over
  if (todayT > last.t && todayT <= endT) {
    root.append(svg("line", { class: "c-today", x1: x(todayT), x2: x(todayT), y1: margin.top - 4, y2: y(low) }));
    root.append(svg("text", { class: "c-label c-label-quiet", x: x(todayT), y: margin.top - 8, "text-anchor": "middle" }, "Today"));
  }

  // forecast: band, then dashed line, both starting at the last published point
  if (forecast.length) {
    const upper = forecast.map((p) => `L${x(p.t).toFixed(1)},${y(p.high).toFixed(1)}`).join("");
    const lower = [...forecast].reverse().map((p) => `L${x(p.t).toFixed(1)},${y(p.low).toFixed(1)}`).join("");
    root.append(svg("path", { class: "c-band", d: `M${x(last.t).toFixed(1)},${y(last.price).toFixed(1)}${upper}${lower}Z` }));
    root.append(svg("path", { class: "c-forecast", d: path([last, ...forecast]) }));
  }

  root.append(svg("path", { class: "c-line", d: path(shown) }));
  root.append(svg("circle", { class: "c-dot", cx: x(last.t), cy: y(last.price), r: 4.5 }));

  // direct labels, only where they earn their place
  let youAboveOnRight = false;
  if (you) {
    root.append(svg("circle", { class: "c-you", cx: x(you.t), cy: y(you.price), r: 5.5 }));
    const text = `You paid ${money(you.price)}`;
    const expectedNow = forecast.find((p) => p.t === you.t) || last;
    let above = you.price >= expectedNow.price;              // keep the label on the far side of the line...
    if (!above && y(you.price) + 19 > y(low) - 6) above = true;        // ...unless it would run into the axis
    if (above && y(you.price) - 10 < margin.top + 12) above = false;   // ...or off the top
    const fitsRight = width - margin.right - x(you.t) - 12 >= text.length * 7;
    youAboveOnRight = above && fitsRight;
    root.append(svg("text", {
      class: "c-label",
      x: x(you.t) + (fitsRight ? 11 : -11),
      y: y(you.price) + (above ? -10 : 19),
      "text-anchor": fitsRight ? "start" : "end",
    }, text));
  }
  if (forecast.length) {
    const end = forecast[forecast.length - 1];
    const room = x(end.t) - x(last.t) - 8;                   // the label must stay inside the forecast region
    const full = `${money(end.price)} in ${monthLabel(end.t)}`;
    const text = full.length * 7 <= room ? full : money(end.price);
    if (text.length * 7 <= room) {
      root.append(svg("text", { class: "c-label", x: x(end.t), y: y(end.price) + (youAboveOnRight ? 19 : -10), "text-anchor": "end" }, text));
    }
  }
  $("key-you").hidden = !you;

  // hover and keyboard: a crosshair that snaps to the nearest month
  const points = [...shown, ...forecast];
  const cross = svg("g", { visibility: "hidden" });
  const crossLine = svg("line", { class: "c-cross", y1: margin.top, y2: y(low) });
  const crossDot = svg("circle", { class: "c-dot", r: 4.5 });
  cross.append(crossLine, crossDot);
  root.append(cross);

  let current = -1;
  function point(index) {
    current = Math.max(0, Math.min(points.length - 1, index));
    const p = points[current];
    crossLine.setAttribute("x1", x(p.t)); crossLine.setAttribute("x2", x(p.t));
    crossDot.setAttribute("cx", x(p.t)); crossDot.setAttribute("cy", y(p.price));
    cross.setAttribute("visibility", "visible");
    showTip(p, x(p.t), y(p.price), width);
  }
  function leave() { current = -1; cross.setAttribute("visibility", "hidden"); hideTip(); }

  const hit = svg("rect", { class: "c-hit", x: margin.left, y: margin.top, width: innerW, height: innerH });
  hit.addEventListener("pointermove", (event) => {
    const box = root.getBoundingClientRect();
    const t = startT + ((event.clientX - box.left) * (width / box.width) - margin.left) / innerW * (endT - startT);
    let nearest = 0;
    points.forEach((p, i) => { if (Math.abs(p.t - t) < Math.abs(points[nearest].t - t)) nearest = i; });
    point(nearest);
  });
  hit.addEventListener("pointerleave", leave);
  root.append(hit);

  host.onkeydown = (event) => {
    const move = { ArrowLeft: -1, ArrowRight: 1 }[event.key];
    if (move) { event.preventDefault(); point(current < 0 ? shown.length - 1 : current + move); }
    else if (event.key === "Home") { event.preventDefault(); point(0); }
    else if (event.key === "End") { event.preventDefault(); point(points.length - 1); }
    else if (event.key === "Escape") leave();
  };
  host.onfocus = () => { if (host.matches(":focus-visible")) point(shown.length - 1); };
  host.onblur = leave;

  host.append(root);

  const lastLabel = monthLabel(last.t);
  host.setAttribute("aria-label",
    `Line chart of the U.S. average price of ${s.item}, per ${s.unit}. Latest published value ${money(last.price)} in ${lastLabel}.` +
    (forecast.length ? ` Forecast ${money(forecast[forecast.length - 1].price)} for ${monthLabel(endT)}.` : "") +
    " Use the left and right arrow keys to read each month.");

  $("chart-caption").textContent =
    `BLS has published this item through ${lastLabel}. Later months are estimates: the latest price plus half of its 5-year trend. ` +
    "The shaded band shows how far that estimate has usually missed for this item, 3 times out of 4." +
    (youOffChart ? ` Your price (${money(state.lastCheck.result.paidPerUnit)}) is too far from the trend to fit on this scale.` : "");

  fillChartTable(points);
}

function showTip(p, px, py, chartWidth) {
  const tip = $("chart-tip");
  const row = make("div", "tip-row");
  row.append(make("span", "tip-key" + (p.forecast ? " dash" : "")), document.createTextNode(p.forecast ? "Forecast" : "BLS average"));
  tip.replaceChildren(make("div", "", monthLabel(p.t)), make("strong", "", money(p.price)), row);
  if (p.forecast) tip.append(make("div", "", `Usually within ${money(p.low)} to ${money(p.high)}`));
  tip.hidden = false;

  const host = $("chart");
  const scale = host.clientWidth / chartWidth;
  const left = host.offsetLeft + px * scale;
  const flip = left + tip.offsetWidth + 18 > host.offsetLeft + host.clientWidth;
  tip.style.left = (flip ? left - tip.offsetWidth - 12 : left + 12) + "px";
  tip.style.top = Math.max(host.offsetTop, host.offsetTop + py * scale - tip.offsetHeight - 10) + "px";
}

function hideTip() { $("chart-tip").hidden = true; }

/** The same numbers as the chart, as a table. */
function fillChartTable(points) {
  const body = $("chart-table").tBodies[0];
  body.replaceChildren();
  for (const p of points || []) {
    const row = make("tr");
    row.append(make("td", "", monthLabel(p.t)), make("td", "", p.forecast ? "Forecast" : "BLS average"),
               make("td", "num", money(p.price)), make("td", "num", p.forecast ? money(p.low) : ""),
               make("td", "num", p.forecast ? money(p.high) : ""));
    body.append(row);
  }
}

// ---------------------------------------------------------------- history

async function loadHistory() {
  const table = $("history-table"), empty = $("history-empty"), note = $("history-note");

  if (state.status && !state.status.user) {
    table.hidden = true; note.hidden = true;
    empty.textContent = "You're browsing as a guest, so price checks aren't saved. Set Data:User in the API settings to keep a history.";
    empty.hidden = false;
    return;
  }

  let entries;
  try {
    entries = await api("/api/history");
  } catch (error) {
    table.hidden = true; note.hidden = true;
    empty.textContent = error.message;
    empty.hidden = false;
    return;
  }

  if (entries.length === 0) {
    table.hidden = true; note.hidden = true;
    empty.textContent = "Nothing logged yet. Each price you check is saved here.";
    empty.hidden = false;
    return;
  }

  const body = table.tBodies[0];
  body.replaceChildren();
  for (const e of entries) {
    const row = make("tr");

    const item = make("td", "col-item");
    item.append(document.createTextNode(e.item), make("span", "cell-unit", `per ${e.unit}`));

    const verdictCell = make("td", "col-verdict");
    if (e.verdict) {
      const v = VERDICTS[e.verdict];
      const wrap = make("span", "cell-verdict");
      wrap.append(make("span", "mark " + v.mark), document.createTextNode(v.label));
      verdictCell.append(wrap);
    } else {
      verdictCell.textContent = "No BLS data to compare";
    }

    const has = (value) => value !== undefined && value !== null;
    const paid = make("td", "num col-paid", money(e.paidPerUnit));
    const expected = make("td", "num col-expected", has(e.expectedPrice) ? money(e.expectedPrice) : "");
    paid.dataset.label = "Paid";
    if (has(e.expectedPrice)) expected.dataset.label = "Expected";

    row.append(
      make("td", "col-date", formatDate(e.date)), item, paid, expected,
      make("td", "num col-diff", has(e.percentDiff) ? percent(e.percentDiff) : ""),
      verdictCell);
    body.append(row);
  }

  empty.hidden = true;
  table.hidden = false;
  note.hidden = false;
}

function formatDate(isoDate) {
  const [year, month, day] = isoDate.split("-").map(Number);
  return `${MONTHS[month - 1]} ${day}, ${year}`;
}

// ---------------------------------------------------------------- assistant

function setupChat() {
  const input = $("chat-input");

  $("chat-form").addEventListener("submit", (event) => {
    event.preventDefault();
    sendChat(input.value);
  });

  // Enter sends; Shift+Enter makes a new line.
  input.addEventListener("keydown", (event) => {
    if (event.key === "Enter" && !event.shiftKey && !event.isComposing) {
      event.preventDefault();
      sendChat(input.value);
    }
  });

  document.querySelectorAll("#chat-ideas button").forEach((button) => {
    button.addEventListener("click", () => sendChat(button.textContent));
  });

  $("chat-reset").addEventListener("click", async () => {
    const old = state.conversationId;
    state.conversationId = newId();
    $("chat-log").replaceChildren($("chat-intro"));
    $("chat-intro").hidden = false;
    try { await api("/api/chat/reset", { conversationId: old }); } catch { /* nothing to undo */ }
    input.focus();
  });
}

function addMessage(kind, text) {
  const log = $("chat-log");
  const bubble = make("div", `msg msg-${kind}`, text);
  log.append(bubble);
  log.scrollTop = log.scrollHeight;
  return bubble;
}

async function sendChat(text) {
  text = (text || "").trim();
  if (!text || state.chatBusy || $("chat-input").disabled) return;

  state.chatBusy = true;
  $("chat-send").disabled = true;
  $("chat-intro").hidden = true;
  $("chat-input").value = "";

  addMessage("user", text);
  const reply = addMessage("assistant", "Checking the numbers");
  reply.classList.add("pending");

  try {
    const answer = await api("/api/chat", { conversationId: state.conversationId, message: text });
    reply.textContent = answer.reply || "The assistant returned an empty answer. Try asking again.";
    loadHistory();                                // the assistant may have saved a price
  } catch (error) {
    reply.textContent = error.message;
    reply.classList.add("msg-error");
  } finally {
    reply.classList.remove("pending");
    $("chat-log").scrollTop = $("chat-log").scrollHeight;
    state.chatBusy = false;
    $("chat-send").disabled = false;
    $("chat-input").focus();
  }
}
