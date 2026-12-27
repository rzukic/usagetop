'use strict';

// The server's own page: the average, every subscription with its limits, and the
// sign-ins. Everything that came from a provider is written with textContent,
// never as markup.

const PROVIDERS = [
  { key: 'claude', name: 'Claude', kind: 'signin' },
  { key: 'chatgpt', name: 'ChatGPT', kind: 'signin' },
  { key: 'mistral', name: 'Mistral', kind: 'key' },
  { key: 'kimi', name: 'Kimi', kind: 'key' },
  { key: 'muse', name: 'Muse', kind: 'signin' },
  { key: 'antigravity', name: 'Antigravity', kind: 'signin' },
];

const TOKEN_KEY = 'aiusage-token';
const REFRESH_MS = 60_000;
const DAY = 86_400_000;
const SVG = 'http://www.w3.org/2000/svg';

const $ = id => document.getElementById(id);

let state = null;
let timer = null;
// ---- Small helpers --------------------------------------------------------

function el(tag, className, text) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  if (text != null) node.textContent = text;
  return node;
}

function svg(tag, attributes) {
  const node = document.createElementNS(SVG, tag);
  for (const [name, value] of Object.entries(attributes || {})) node.setAttribute(name, value);
  return node;
}

function token() {
  try { return localStorage.getItem(TOKEN_KEY); } catch { return null; }
}

function setToken(value) {
  try {
    if (value) localStorage.setItem(TOKEN_KEY, value);
    else localStorage.removeItem(TOKEN_KEY);
  } catch { /* A private window: the token lasts as long as the page. */ }
  memoryToken = value;
}

let memoryToken = token();

class Unauthorized extends Error {}

async function api(method, path, body) {
  const response = await fetch('/api' + path, {
    method,
    headers: {
      Authorization: 'Bearer ' + (memoryToken || ''),
      ...(body ? { 'Content-Type': 'application/json' } : {}),
    },
    body: body ? JSON.stringify(body) : undefined,
    cache: 'no-store',
  });

  if (response.status === 401) throw new Unauthorized('The server refused that token.');
  if (response.status === 204) return null;

  const answer = await response.json().catch(() => null);
  if (!response.ok) throw new Error((answer && answer.error) || 'The server answered ' + response.status);
  return answer;
}

function span(ms) {
  const minutes = Math.floor(ms / 60_000);
  const hours = Math.floor(minutes / 60);
  if (hours >= 24) {
    const rest = hours % 24;
    return rest ? `${Math.floor(hours / 24)}d ${rest}h` : `${Math.floor(hours / 24)}d`;
  }
  return hours >= 1 ? `${hours}h ${minutes % 60}m` : `${minutes}m`;
}

function ago(iso) {
  const minutes = Math.floor((Date.now() - Date.parse(iso)) / 60_000);
  if (!(minutes >= 1)) return 'just now';
  return minutes < 60 ? `${minutes}m ago` : `${Math.floor(minutes / 60)}h ago`;
}

const percentText = value => Math.round(value) + '%';

// English like the rest of the page, whatever the browser's language.
const dayFormat = new Intl.DateTimeFormat('en-GB', { day: 'numeric', month: 'short' });
const weekdayFormat = new Intl.DateTimeFormat('en-GB', { weekday: 'short' });
const clockFormat = new Intl.DateTimeFormat('en-GB', { hour: '2-digit', minute: '2-digit' });

/**
 * Round times along the bottom: as many as fit without crowding, on the hour
 * or at midnight, labelled with the time or the day as the span suggests.
 */
function ticks(from, to, plotWidth) {
  const hour = 3_600_000;
  const steps = [hour / 4, hour / 2, hour, 3 * hour, 6 * hour, 12 * hour, DAY, 2 * DAY, 7 * DAY];
  const most = Math.max(2, Math.floor(plotWidth / 74));
  const step = steps.find(candidate => (to - from) / candidate <= most) || 14 * DAY;

  // Steps are aligned to local midnight, so "6h" lands on 00, 06, 12, 18.
  const midnight = new Date(from);
  midnight.setHours(0, 0, 0, 0);
  const list = [];
  for (let at = midnight.getTime(); at <= to; at += step) {
    if (at < from) continue;
    const local = new Date(at);
    const atMidnight = local.getHours() === 0 && local.getMinutes() === 0;
    list.push({ at, text: step < DAY && !atMidnight ? clockFormat.format(at) : (to - from <= 15 * DAY ? weekdayFormat : dayFormat).format(at) });
  }
  return list;
}

/** "Claude", "Claude · Work", or "Claude #2" for an added account with no name. */
function accountName(usage) {
  const provider = PROVIDERS.find(p => p.key === usage.id);
  const base = provider ? provider.name : usage.id;
  if (usage.accountName) return `${base} · ${usage.accountName}`;
  const account = usage.account || usage.id;
  return account === usage.id ? base : `${base} #${account.slice(usage.id.length + 1)}`;
}

/** Series are filed by account, so two accounts of one provider never share a chart. */
const seriesKey = (usage, label) => `${usage.account || usage.id}|${label}`;

/**
 * How long one cycle of the window lasts: from its label ("5h", "Fable 7d",
 * "Weekly"), or for "Monthly" the calendar month before its reset. Mistral's
 * two budgets, "Vibe" and "API", name no duration but run on its monthly
 * billing cycle. Null when nothing says.
 */
function periodOf(window) {
  const text = window.label.trim().toLowerCase();
  if (text === 'weekly') return 7 * DAY;
  if (text === 'monthly' || text === 'vibe' || text === 'api') {
    if (!window.resetAt) return 30 * DAY;
    const end = new Date(window.resetAt);
    const start = new Date(end);
    start.setMonth(start.getMonth() - 1);
    return end - start;
  }
  const match = /(?:^|\s)(\d+)\s*([mhd])$/.exec(text);
  if (!match) return null;
  return Number(match[1]) * { m: 60_000, h: 3_600_000, d: DAY }[match[2]];
}

/**
 * What would be left now had the window been spent evenly since it refilled:
 * the share of the cycle still to run. Null without a length and a reset, or
 * when the reset is out of step with the length.
 */
function evenPercent(window, now = Date.now()) {
  const length = periodOf(window);
  if (!length || !window.resetAt) return null;
  const left = Date.parse(window.resetAt) - now;
  if (!(left > 0) || left > length) return null;
  return left / length * 100;
}

// ---- Burn rate and forecast -------------------------------------------------

const HOUR = 3_600_000;
const BURN_KEY = 'aiusage-burn-hours';
const BURNS = [1, 3, 6];
let burnHours = (() => {
  try { return BURNS.includes(Number(localStorage.getItem(BURN_KEY))) ? Number(localStorage.getItem(BURN_KEY)) : 3; }
  catch { return 3; }
})();

/** A week of readings in full, for burn rates; the long series are thinned out. */
let recent = {};

/** How far back the usual rate looks: long enough to take in the nights. */
const USUAL_HOURS = 7 * 24;
/** Below this, in points an hour, a window counts as not draining. */
const IDLE = 0.05;
/** A jump this large is a reset, not a reading drifting. */
const REFILL_JUMP = 1.5;
/** How far ahead a window is looked at for when it runs dry. */
const HORIZON = 35 * DAY;

/**
 * Points of remaining-percent drained per hour over the last `hours`, refills
 * left out. A level holds until the next reading, and the last one until now.
 * Null with under half an hour (or half the span, if shorter) to go on.
 * The apps take it the same way (Projection.RateOver).
 */
function rateOver(points, hours, now = Date.now()) {
  if (!points || !points.length) return null;
  const cutoff = now - hours * HOUR;
  const start = Math.max(points[0][0], cutoff);
  const elapsed = (now - start) / HOUR;
  if (elapsed < Math.min(0.5, hours / 2)) return null;
  let drained = 0;
  for (let i = 1; i < points.length; i++) {
    if (points[i][0] <= cutoff || points[i][0] > now) continue;
    const step = points[i - 1][1] - points[i][1];
    if (-step >= REFILL_JUMP) continue;
    drained += step;
  }
  return Math.max(drained / elapsed, 0);
}

/**
 * One window and how fast it is being spent: the recent rate (over the hours
 * picked in the menu) and the usual one (over the week). The forecast
 * leaves now at the recent rate and eases into the usual one,
 *
 *   rate(t) = usual + (recent - usual) * e^(-t / ease)
 *
 * with the ease as long as the recent rate was measured over: an hour of heavy
 * work says something about the next few hours and little about the week, and
 * a quiet lunch does not mean the window lasts for ever. The apps draw the same
 * curve (Projection.cs, Projection.kt).
 */
function trackOf(window, points, now = Date.now()) {
  if (window.remainingPercent == null) return null;
  const reset = window.resetAt ? Date.parse(window.resetAt) : NaN;
  return {
    recent: rateOver(points, burnHours, now),
    usual: rateOver(points, USUAL_HOURS, now),
    level: window.remainingPercent,
    at: now,
    reset: reset > now ? reset : null,
    period: periodOf(window),
    ease: burnHours,
  };
}

const measured = track => track.recent != null || track.usual != null;
const draining = track => (track.recent || 0) > IDLE || (track.usual || 0) > IDLE;

/** Points drained from the track's now until `hours` later. */
function drained(track, hours) {
  if (hours <= 0) return 0;
  const recent = track.recent ?? track.usual ?? 0;
  const usual = track.usual ?? track.recent ?? 0;
  return usual * hours + (recent - usual) * track.ease * (1 - Math.exp(-hours / track.ease));
}

/** The last refill at or before t, or null if none has come yet. */
function cycleStart(track, t) {
  if (!track.reset || t < track.reset) return null;
  if (!track.period) return track.reset;
  return track.reset + Math.floor((t - track.reset) / track.period) * track.period;
}

/** Where the window stands at t, refilling at every reset on the way. */
function levelAt(track, t) {
  if (t <= track.at) return track.level;
  const spent = drained(track, (t - track.at) / HOUR);
  const start = cycleStart(track, t);
  if (start == null) return Math.max(track.level - spent, 0);
  return Math.max(100 - (spent - drained(track, (start - track.at) / HOUR)), 0);
}

/** When the window runs dry before its next refill, looking no further than `until`. */
function emptyAt(track, until) {
  if (track.level <= 0) return track.at;
  if (!draining(track)) return null;
  const end = track.reset && track.reset < until ? track.reset : until;
  if (end <= track.at || track.level - drained(track, (end - track.at) / HOUR) > 0) return null;
  // The level only falls between refills, so halving the gap finds it.
  let low = 0, high = (end - track.at) / HOUR;
  for (let i = 0; i < 48; i++) {
    const middle = (low + high) / 2;
    if (track.level - drained(track, middle) > 0) low = middle; else high = middle;
  }
  return track.at + high * HOUR;
}

/** Every refill of the window after `from`, up to `to`. */
function resetsOf(track, from, to) {
  const list = [];
  for (let at = track.reset, n = 0; at && at <= to && n < 1000; at = track.period ? at + track.period : null, n++) {
    if (at > from) list.push(at);
  }
  return list;
}

/**
 * The forecast line from `from` to `to`: evenly spaced samples, plus both sides
 * of every refill so it steps straight up.
 */
function sampled(tracks, from, to, value) {
  if (to <= from) return [];
  const times = new Set();
  const STEPS = 160;
  for (let i = 0; i <= STEPS; i++) times.add(from + (to - from) * i / STEPS);
  for (const track of tracks) {
    for (const at of resetsOf(track, from, to)) {
      if (at - 1 > from) times.add(at - 1);
      times.add(at);
    }
  }
  return [...times].sort((a, b) => a - b).map(t => [t, value(t)]);
}

/**
 * The readings to take a burn rate from: the last week in full, after the
 * thinned history up to it. Readings are kept only when the level moves, so
 * the level going into the week is in the history, not the recent part.
 */
function burnPoints(key) {
  const long = (state && state.series[key]) || [];
  const short = recent[key] || [];
  if (!short.length) return long;
  return long.filter(point => point[0] < short[0][0]).concat(short);
}

// ---- The combined forecast ------------------------------------------------

/** "5h" and other windows shorter than a day: left out of the combined figure. */
function isShortWindow(window) {
  const match = /^(\d+)\s*([mhd])$/i.exec(window.label.trim());
  if (!match) return false;
  return Number(match[1]) * { m: 1 / 60, h: 1, d: 24 }[match[2].toLowerCase()] < 24;
}

/**
 * The windows that make up a subscription's share of the combined figure,
 * chosen as the server's CombinedUsage.LongWindows chooses them: the long
 * ones that count, of the tier that resets furthest away.
 */
function longWindows(usage) {
  const counted = usage.windows.filter(w => w.remainingPercent != null && w.countsTowardCombined !== false);
  const long = counted.filter(w => !isShortWindow(w));
  const rated = long.length ? long : counted;
  const resets = rated.filter(w => w.resetAt).map(w => Date.parse(w.resetAt));
  if (!resets.length) return rated;
  const furthest = Math.max(...resets);
  return rated.filter(w => !w.resetAt || furthest - Date.parse(w.resetAt) <= DAY);
}

const average = values => values.reduce((sum, v) => sum + v, 0) / values.length;

/**
 * The combined figure carried forward: every window in it drains on its own
 * forecast and refills at its own reset (and every cycle after, where its
 * length is known), then they are averaged as the server averages them: each
 * subscription's windows first, then the subscriptions.
 */
function combinedForecast(snapshot, now = Date.now()) {
  const parts = snapshot.usages
    .filter(usage => usage.state === 'OK')
    .map(usage => longWindows(usage).map(window => ({
      name: `${accountName(usage)} ${window.label}`,
      ...trackOf(window, burnPoints(seriesKey(usage, window.label)), now),
    })))
    .filter(windows => windows.length);
  if (!parts.length) return null;
  const all = parts.flat();
  if (!all.some(measured)) return null;

  const valueAt = t => average(parts.map(windows => average(windows.map(w => levelAt(w, t)))));
  const steps = (from, to) => sampled(all, from, to, valueAt);

  // Dry only if every window is at once, before any refill: looked for over five
  // weeks, then pinned down between the two samples either side of it.
  let dry = null;
  const ahead = steps(now, now + HORIZON);
  const index = ahead.findIndex(point => point[1] <= IDLE);
  if (index === 0) dry = now;
  else if (index > 0) {
    let low = ahead[index - 1][0], high = ahead[index][0];
    for (let i = 0; i < 40; i++) {
      const middle = (low + high) / 2;
      if (valueAt(middle) <= IDLE) high = middle; else low = middle;
    }
    dry = high;
  }

  const rate = key => {
    const known = parts.map(windows => windows.filter(w => w[key] != null));
    if (!known.some(windows => windows.length)) return null;
    return average(parts.map(windows => average(windows.map(w => (w.level > 0 ? w[key] ?? 0 : 0)))));
  };
  const next = all.filter(w => w.reset).sort((a, b) => a.reset - b.reset)[0] || null;

  return {
    recent: rate('recent'),
    usual: rate('usual'),
    level: valueAt(now),
    emptyAt: dry,
    reset: null,
    next,
    steps,
  };
}

// ---- Chart ----------------------------------------------------------------

/** The level at a time: a reading holds until the next one. */
function levelIn(points, time) {
  let low = 0, high = points.length - 1;
  while (high - low > 1) {
    const middle = (low + high) >> 1;
    if (points[middle][0] <= time) low = middle; else high = middle;
  }
  return points[high][0] <= time ? points[high][1] : points[low][1];
}

/**
 * What is left over time, on a fixed 0-100 axis: the readings up to now, then the
 * forecast on to the reset. As a spark it is the readings alone, with no axis.
 */
function drawChart(host, { name, points, days, left, state: tone, reset, period, empty, even, forecast, spark }) {
  const now = Date.now();
  const all = (points || []).filter(point => point[0] <= now);
  if (all.length < 2) {
    host.replaceChildren();
    if (!spark) {
      host.classList.add('waiting');
      host.textContent = 'No history yet';
    }
    return;
  }
  host.classList.remove('waiting');

  const width = Math.max(host.clientWidth, 60);
  const height = Math.max(host.clientHeight, 20);
  const pad = spark ? { left: 2, right: 5, top: 4, bottom: 4 } : { left: 30, right: 10, top: 12, bottom: 22 };
  const from = Math.max(now - days * DAY, all[0][0]);

  // On to the reset if it is near enough, and as far as it takes to see it run dry.
  let to = now;
  if (!spark && forecast) {
    to = now + (now - from) * 0.5;
    if (reset > now) to = Math.min(now + days * DAY, reset + (now - from) * 0.004);
    else if (empty != null) to = Math.min(now + days * DAY, Math.max(to, empty + (empty - now) * 0.15));
  }

  const x = time => pad.left + (time - from) / (to - from || 1) * (width - pad.left - pad.right);
  const y = level => pad.top + (1 - Math.min(Math.max(level, 0), 100) / 100) * (height - pad.top - pad.bottom);
  const at = (time, level) => `${x(time).toFixed(1)},${y(level).toFixed(1)}`;

  const root = svg('svg', { viewBox: `0 0 ${width} ${height}`, class: tone });
  if (spark) root.setAttribute('aria-hidden', 'true');
  else {
    root.setAttribute('role', 'img');
    root.setAttribute('aria-label', `${name}: ${percentText(left)} left`
      + (tone === 'short' ? `, runs out ${when(empty)}` : ''));
    drawAxes(root, { from, to, now, x, y, width, height, pad });
  }

  // Steps, as a level holds until the next reading and jumps at a reset.
  let level = levelIn(all, from);
  let line = 'M' + at(from, level);
  for (const point of all) {
    if (point[0] <= from) continue;
    line += 'L' + at(point[0], level) + 'L' + at(point[0], point[1]);
    level = point[1];
  }
  line += 'L' + at(now, level) + 'L' + at(now, left);
  root.append(
    svg('path', { class: 'area', d: `${line}L${at(now, 0)}L${at(from, 0)}Z` }),
    svg('path', { class: 'line', d: line }));

  if (!spark && even && period && reset > now) {
    // From full at the last reset to empty at the next.
    const start = Math.max(from, reset - period), end = Math.min(to, reset);
    const pace = time => (reset - time) / period * 100;
    root.append(svg('line', { class: 'even', x1: x(start), y1: y(pace(start)), x2: x(end), y2: y(pace(end)) }));
    if (x(end) - x(start) > 240) {
      const middle = start + (end - start) * 0.3;
      const above = levelIn(all, middle) < pace(middle);
      const label = svg('text', {
        class: 'axis halo', x: x(middle) + (above ? 6 : -6), y: y(pace(middle)) + (above ? -7 : 14), 'text-anchor': above ? 'start' : 'end',
      });
      label.textContent = 'even pace';
      root.append(label);
    }
  }

  const steps = to > now ? forecast(now, to) : [];
  if (steps.length) {
    root.append(svg('path', { class: 'forecast', d: steps.map((point, index) => (index ? 'L' : 'M') + at(point[0], point[1])).join('') }));
  }
  if (!spark && tone === 'short' && empty < to) {
    if (reset > now && reset <= to) root.append(svg('line', { class: 'dry', x1: x(empty), x2: x(reset), y1: y(0), y2: y(0) }));
    root.append(svg('circle', { class: 'dry-dot', cx: x(empty), cy: y(0), r: 4 }));
  }
  root.append(svg('circle', { class: spark ? 'spark-dot' : 'now-dot', cx: x(now), cy: y(left), r: spark ? 3 : 5 }));
  host.replaceChildren(root);
  if (!spark) hoverLayer(host, root, { from, to, now, days, x, y, width, height, pad, read: time => (time <= now ? levelIn(all, time) : levelIn(steps, time)) });
}

function drawAxes(root, { from, to, now, x, y, width, height, pad }) {
  for (const level of [0, 50, 100]) {
    const label = svg('text', { class: 'axis', x: pad.left - 8, y: y(level) + 4, 'text-anchor': 'end' });
    label.textContent = level;
    root.append(svg('line', { class: 'grid', x1: pad.left, x2: width - pad.right, y1: y(level), y2: y(level) }), label);
  }
  for (const tick of ticks(from, to, width - pad.left - pad.right)) {
    const place = x(tick.at);
    if (place < pad.left + 14 || place > width - pad.right - 18 || Math.abs(place - x(now)) < 44) continue;
    const label = svg('text', { class: 'axis', x: place, y: height - 4, 'text-anchor': 'middle' });
    label.textContent = tick.text;
    root.append(label);
  }
  const label = svg('text', { class: 'axis now', x: Math.min(x(now), width - pad.right - 12), y: height - 4, 'text-anchor': 'middle' });
  label.textContent = 'now';
  root.append(svg('line', { class: 'now-line', x1: x(now), x2: x(now), y1: pad.top, y2: height - pad.bottom }), label);
}

/** A crosshair under the pointer with the level and the time there. */
function hoverLayer(host, root, { from, to, days, x, y, width, height, pad, read }) {
  const cross = svg('g', { visibility: 'hidden' });
  const line = svg('line', { class: 'now-line', y1: pad.top, y2: height - pad.bottom });
  const dot = svg('circle', { class: 'hover-dot', r: 4 });
  cross.append(line, dot);
  root.append(cross);
  const tip = el('div', 'tip');
  tip.hidden = true;
  host.append(tip);

  const show = event => {
    const box = root.getBoundingClientRect();
    const share = (event.clientX - box.left - pad.left) / (width - pad.left - pad.right);
    const time = Math.min(to, Math.max(from, from + share * (to - from)));
    const level = read(time), place = x(time);
    line.setAttribute('x1', place);
    line.setAttribute('x2', place);
    dot.setAttribute('cx', place);
    dot.setAttribute('cy', y(level));
    cross.setAttribute('visibility', 'visible');
    tip.replaceChildren(el('b', null, percentText(level)),
      ` ${weekdayFormat.format(time)} ${days > 7 ? dayFormat.format(time) + ' ' : ''}${clockFormat.format(time)}`);
    tip.hidden = false;
    tip.style.left = Math.min(Math.max(place - tip.offsetWidth / 2, 0), width - tip.offsetWidth) + 'px';
  };
  const hide = () => {
    cross.setAttribute('visibility', 'hidden');
    tip.hidden = true;
  };
  root.addEventListener('pointermove', show);
  root.addEventListener('pointerdown', show);
  root.addEventListener('pointerleave', hide);
}

// ---- What the page shows ----------------------------------------------------

/** What is open and picked; kept over every refresh. */
const view = { open: null, range: null, picked: new Map(), revealed: new Set() };

/** The chart ranges, and the one a limit starts with: about as long as its cycle. */
const RANGES = [[1, 'Day'], [7, 'Week'], [35, '5 weeks']];
const rangeFor = period => (period == null || period > 7 * DAY ? 35 : period < DAY ? 1 : 7);

/** One limit with its forecast: empty, short (dry before it resets) or ok. */
function limitOf(usage, window, hidden, now) {
  const key = seriesKey(usage, window.label);
  const limit = {
    key, label: window.label, usage, detail: window.detail, left: window.remainingPercent,
    hidden: hidden.has(key), counts: window.countsTowardCombined !== false,
    name: `${accountName(usage)} ${window.label}`,
    reset: window.resetAt ? Date.parse(window.resetAt) : null,
    period: periodOf(window),
    state: 'none',
  };
  if (limit.left == null) return limit;

  limit.points = burnPoints(key);
  limit.track = trackOf(window, limit.points, now);
  limit.known = measured(limit.track);
  limit.empty = limit.known ? emptyAt(limit.track, now + HORIZON) : null;
  limit.even = evenPercent(window, now);
  limit.state = Math.round(limit.left) <= 0 ? 'empty' : limit.empty != null ? 'short' : 'ok';
  return limit;
}

const RANK = { empty: 0, short: 1, ok: 2 };
const FAR = Number.MAX_SAFE_INTEGER;

/** Empty first, the longest wait on top; then what runs out soonest; then the lowest. */
function worstFirst(a, b) {
  if (a.state !== b.state) return RANK[a.state] - RANK[b.state];
  if (a.state === 'empty') return (b.reset ?? FAR) - (a.reset ?? FAR);
  return a.state === 'short' ? a.empty - b.empty : a.left - b.left;
}

/** Every subscription with its limits, the one that needs attention first. */
function subscriptions(snapshot, now) {
  const hidden = new Set(state.hiddenLimits || []);
  const subs = snapshot.usages.filter(usage => usage.state !== 'NOT_CONFIGURED').map(usage => {
    // Stale with nothing left over from before is as good as failed.
    const current = usage.state === 'OK' || (usage.stale && usage.windows.length > 0);
    const limits = current ? usage.windows.map(window => limitOf(usage, window, hidden, now)) : [];
    const shown = limits.filter(limit => limit.left != null && !limit.hidden);
    // A limit for one model alone does not stop the subscription.
    const main = shown.some(limit => limit.counts) ? shown.filter(limit => limit.counts) : shown;
    return {
      key: usage.account || usage.id, usage, limits, shown, current,
      name: accountName(usage),
      lead: [...main].sort(worstFirst)[0] || null,
      usable: main.length > 0 && main.every(limit => limit.state !== 'empty'),
    };
  });
  return subs.sort((a, b) => !a.lead - !b.lead || (a.lead ? worstFirst(a.lead, b.lead) : 0));
}

// ---- Words --------------------------------------------------------------------

/** "17:49" today, "Fri 07:16" this week, "9 Dec" after that. */
function when(time, now = Date.now()) {
  if (new Date(time).toDateString() === new Date(now).toDateString()) return clockFormat.format(time);
  return time > now && time - now < 6 * DAY
    ? `${weekdayFormat.format(time)} ${clockFormat.format(time)}`
    : dayFormat.format(time);
}

function outcome(limit) {
  if (limit.state === 'empty') return limit.reset > Date.now() ? `Back ${when(limit.reset)}` : 'Empty';
  if (limit.state === 'short') return `Runs out ${when(limit.empty)}`;
  return limit.known && limit.reset > Date.now() ? 'Lasts' : '';
}

const resetText = limit => (limit.reset == null ? '' : limit.reset > Date.now() ? `Resets ${when(limit.reset)}` : 'Resets now');
const rateText = rate => (rate <= IDLE ? '0' : rate < 10 ? rate.toFixed(1) : Math.round(rate)) + '%/h';
const TONE = { empty: 'bad', short: 'warn', ok: '', none: '' };

/** "Runs out Fri 07:16 in 15h 42m" */
function sayLine(limit) {
  const line = el('p', 'say ' + TONE[limit.state], outcome(limit));
  const until = limit.state === 'empty' ? limit.reset : limit.empty;
  if (limit.state !== 'ok' && until > Date.now()) line.append(' ', el('span', null, 'in ' + span(until - Date.now())));
  return line;
}

// ---- Pieces -------------------------------------------------------------------

/** A button that finds its way back to the focus after the page is drawn again. */
function button(className, key, onClick, ...content) {
  const node = el('button', className);
  node.type = 'button';
  node.dataset.key = key;
  node.append(...content);
  node.addEventListener('click', onClick);
  return node;
}

function chevron() {
  const root = svg('svg', { class: 'chevron', viewBox: '0 0 16 16', 'aria-hidden': 'true' });
  root.append(svg('path', { d: 'M4.5 6.2 8 9.8l3.5-3.6' }));
  return root;
}

function segments(name, options, value, onPick) {
  const group = el('div', 'segments');
  group.setAttribute('role', 'group');
  group.setAttribute('aria-label', name);
  for (const [option, text] of options) {
    const item = button(null, `${name}|${option}`, () => onPick(option), text);
    item.setAttribute('aria-pressed', String(option === value));
    group.append(item);
  }
  return group;
}

const rangeSwitch = days => segments('Chart range', RANGES, days, picked => { view.range = picked; renderUsage(); });

function fact(name, value, more) {
  const box = el('div');
  const text = el('dd', null, value);
  if (more) text.append(' ', el('span', null, more));
  box.append(el('dt', null, name), text);
  return box;
}

function rateFacts(rates) {
  const list = [];
  if (rates.recent != null) list.push(fact(`Last ${burnHours}h`, rateText(rates.recent)));
  if (rates.usual != null) list.push(fact('Usual', rateText(rates.usual)));
  return list;
}

function facts(...items) {
  const list = el('dl', 'facts');
  list.append(...items.filter(Boolean));
  return list;
}

function toggle(key) {
  view.open = view.open === key ? null : key;
  view.range = null;
  renderUsage();
}

/** Charts size themselves to the box they end up in, so they are drawn once the page is in place. */
let charts = [];
function chart(className, options) {
  const host = el('div', 'chart ' + className);
  charts.push(() => drawChart(host, options));
  return host;
}

const limitChart = (limit, days) => ({
  name: limit.name, points: limit.points, days, left: limit.left, state: limit.state,
  reset: limit.reset, period: limit.period, empty: limit.empty, even: limit.even != null,
  forecast: limit.known ? (from, to) => sampled([limit.track], from, to, t => levelAt(limit.track, t)) : null,
});

const averageChart = (average, days) => ({
  name: 'Average', points: state.combined, days, left: average.level, state: 'ok',
  forecast: average.forecast ? average.forecast.steps : null,
});

// ---- One subscription in full ---------------------------------------------------

function limitTab(limit, picked, sub) {
  const name = el('span', null, limit.label);
  if (limit.left == null) {
    const still = el('div', 'tab still');
    still.append(name, el('b', null, limit.detail || '—'));
    return still;
  }
  const bar = el('i', 'bar');
  const fill = el('i');
  fill.style.width = Math.min(Math.max(limit.left, 0), 100) + '%';
  bar.append(fill);
  const tab = button(`tab ${limit.state}${limit.hidden ? ' faded' : ''}`, 'limit|' + limit.key, () => {
    view.picked.set(sub.key, limit.key);
    view.range = null;
    renderUsage();
  }, name, el('b', null, percentText(limit.left)), bar);
  tab.setAttribute('aria-pressed', String(limit === picked));
  return tab;
}

/** Its limits to pick from, then the picked one's outcome, chart and numbers. */
function detail(sub, subs, headline) {
  const nodes = [];
  if (sub.usage.message && (sub.usage.stale || !sub.current)) nodes.push(problemLine(sub));

  const revealed = view.revealed.has(sub.key);
  const listed = sub.limits.filter(limit => !limit.hidden || revealed);
  const hiddenCount = sub.limits.filter(limit => limit.hidden).length;
  const choices = listed.filter(limit => limit.left != null);
  const picked = choices.find(limit => limit.key === view.picked.get(sub.key))
    || choices.find(limit => limit === sub.lead) || choices[0];

  if (listed.length) {
    const tabs = el('div', 'tabs');
    tabs.setAttribute('role', 'group');
    tabs.setAttribute('aria-label', 'Limits');
    tabs.append(...listed.map(limit => limitTab(limit, picked, sub)));
    nodes.push(tabs);
  }

  const links = el('div', 'links');
  if (picked) {
    const days = view.range || rangeFor(picked.period);
    const head = el('div', 'chart-head');
    head.append(headline ? headline(picked) : sayLine(picked), rangeSwitch(days));
    nodes.push(head, chart('big', limitChart(picked, days)));
    if (picked.detail) nodes.push(el('p', 'note', picked.detail));

    const ahead = picked.reset > Date.now();
    nodes.push(facts(
      picked.state !== 'empty' && picked.reset != null
        && fact('Resets', ahead ? when(picked.reset) : 'now', ahead ? 'in ' + span(picked.reset - Date.now()) : null),
      ...rateFacts(picked.track),
      picked.even != null && fact('Even pace', percentText(picked.even), 'left'),
      !headline && sub.usage.plan && fact('Plan', sub.usage.plan)));
    const together = pooled(sub, subs, picked.label);
    if (together) nodes.push(together);
    links.append(button('link', 'hide', () => setHidden(picked, !picked.hidden), `${picked.hidden ? 'Show' : 'Hide'} ${picked.label}`));
  }
  if (hiddenCount) {
    const more = button('link', 'hidden', () => {
      if (revealed) view.revealed.delete(sub.key); else view.revealed.add(sub.key);
      renderUsage();
    }, `${hiddenCount} hidden`);
    more.setAttribute('aria-pressed', String(revealed));
    links.append(more);
  }
  nodes.push(links);
  return nodes;
}

/** Leaves a limit out of the overviews, here and in the apps, or puts it back. */
async function setHidden(limit, hide) {
  try {
    state.hiddenLimits = await api(hide ? 'PUT' : 'DELETE', '/hidden?limit=' + encodeURIComponent(limit.key));
    renderUsage();
  } catch (problem) {
    if (problem instanceof Unauthorized) showGate(problem.message);
    else $('status').textContent = problem.message;
  }
}

/** The same limit over every account of the provider, added up: "118% of 200%". */
function pooled(sub, subs, label) {
  const members = subs.filter(other => other.usage.id === sub.usage.id)
    .map(other => other.limits.find(limit => limit.label === label && limit.left != null))
    .filter(Boolean);
  if (members.length < 2) return null;

  const sum = key => (members.some(limit => limit.track[key] != null)
    ? members.reduce((total, limit) => total + (limit.track[key] || 0), 0) : null);
  const resets = members.map(limit => limit.reset).filter(reset => reset > Date.now());
  const list = facts(
    fact(`${members.length} accounts`, percentText(members.reduce((total, limit) => total + limit.left, 0)), `of ${members.length * 100}%`),
    resets.length > 0 && fact('Next reset', when(Math.min(...resets))),
    ...rateFacts({ recent: sum('recent'), usual: sum('usual') }));
  list.classList.add('together');
  return list;
}

/** What went wrong and, when it takes the user, the button that starts the fix. */
function problemLine(sub) {
  const line = el('div', 'trouble');
  line.append(el('span', sub.usage.transient ? 'quiet' : 'bad', sub.usage.message || 'Not updated'));
  if (!sub.usage.transient) {
    const key = kindOf(sub.usage.id) === 'key';
    line.append(button('btn', 'fix|' + sub.key, () => fixAccount(sub.key), key ? 'Replace key' : 'Sign in again'));
  }
  return line;
}

const ageTag = usage => (usage.stale ? el('span', 'age', `${span(Date.now() - Date.parse(usage.fetchedAt)).split(' ')[0]} old`) : '');

// ---- The page -------------------------------------------------------------------

function subscriptionRow(sub, subs) {
  const row = el('li', 'sub');
  const name = el('span', 'name');
  name.append(providerMark(sub.usage.id, 18) || '', el('b', null, sub.name));

  if (!sub.current) {
    row.classList.add('failed');
    const line = el('div', 'sub-line');
    line.append(name, problemLine(sub));
    row.append(line);
    return row;
  }

  const open = view.open === sub.key;
  const lead = sub.lead;
  const tone = lead ? TONE[lead.state] : '';
  if (lead) name.append(el('span', 'quiet', lead.label));
  name.append(ageTag(sub.usage));

  const end = el('span', 'outcome ' + (tone || 'quiet'));
  if (lead) {
    // Narrow, there is no column for the reset: it takes the place of "Lasts".
    if (lead.state === 'ok') end.append(el('span', 'wide', outcome(lead)), el('span', 'narrow', resetText(lead)));
    else end.append(outcome(lead));
    const also = sub.shown.filter(limit => limit !== lead && limit.state !== 'ok').sort(worstFirst)[0];
    if (also) {
      const text = outcome(also);
      end.append(el('small', TONE[also.state], `${also.label} ${text[0].toLowerCase()}${text.slice(1)}`));
    }
  } else {
    const plain = sub.limits.find(limit => limit.left == null && limit.detail);
    end.append(sub.limits.some(limit => limit.hidden) ? 'Hidden' : plain ? plain.detail : 'Not reported');
  }

  const line = button('sub-line', 'open|' + sub.key, () => toggle(sub.key),
    name,
    lead ? chart('spark', { ...limitChart(lead, rangeFor(lead.period)), spark: true }) : el('span', 'spark'),
    el('span', 'left ' + tone, lead ? percentText(lead.left) : ''),
    end,
    el('span', 'reset quiet', lead && lead.state !== 'empty' ? resetText(lead) : ''),
    chevron());
  line.setAttribute('aria-expanded', String(open));
  row.append(line);
  if (open) {
    row.classList.add('open');
    const body = el('div', 'sub-body');
    body.append(...detail(sub, subs));
    row.append(body);
  }
  return row;
}

function bigNumber(level) {
  const line = el('p', 'huge', percentText(level));
  line.append(el('span', null, 'left'));
  return line;
}

/** The combined figure: every subscription's weekly or monthly limits, averaged. */
function averageBlock(average) {
  const open = view.open === 'average';
  const block = el('section', 'hero');
  block.setAttribute('aria-label', 'Average');
  const words = el('div', 'hero-words');
  const name = el('div', 'name');
  name.append(el('b', null, 'Average'), el('span', 'quiet', 'Weekly and monthly'));
  words.append(name, bigNumber(average.level));
  const more = button('hero-more', 'open|average', () => toggle('average'), chevron());
  more.setAttribute('aria-expanded', String(open));
  more.setAttribute('aria-label', 'Average');
  block.append(words);

  if (!open) {
    block.append(chart('hero-chart', averageChart(average, 7)), more);
    return block;
  }

  const days = view.range || 7;
  const body = el('div', 'hero-body');
  const head = el('div', 'chart-head');
  head.append(rangeSwitch(days));
  const forecast = average.forecast;
  body.append(head, chart('big', averageChart(average, days)), facts(
    forecast && forecast.next && fact('Next reset', when(forecast.next.reset), forecast.next.name),
    forecast && forecast.emptyAt != null && !(forecast.next && forecast.emptyAt >= forecast.next.reset)
      && fact('Runs out', when(forecast.emptyAt), 'in ' + span(forecast.emptyAt - Date.now())),
    ...(forecast ? rateFacts(forecast) : []),
    fact('Average of', average.count, average.count === 1 ? 'subscription' : 'subscriptions')));
  block.append(more, body);
  return block;
}

/** The only subscription there is: no average and no list, just all of it. */
function onlyBlock(sub, subs) {
  const block = el('section', 'hero only');
  block.setAttribute('aria-label', sub.name);
  const name = el('div', 'name');
  name.append(providerMark(sub.usage.id, 18) || '', el('b', null, sub.name));
  if (sub.usage.plan) name.append(el('span', 'quiet', sub.usage.plan));
  name.append(ageTag(sub.usage));
  block.append(name, ...detail(sub, subs, limit => {
    const words = el('div');
    words.append(bigNumber(limit.left), sayLine(limit));
    return words;
  }));
  return block;
}

function emptyPage() {
  const page = el('div', 'nothing');
  // Added but not read yet: the first reading follows within seconds.
  const waiting = [...tiles.values()].some(nodes => nodes.account.configured);
  page.append(el('p', null, waiting ? 'No readings yet' : 'No subscriptions'));
  if (!waiting) page.append(button('btn solid', 'add', () => openAccounts(), 'Add'));
  return page;
}

function renderUsage() {
  if (!state) return;
  const now = Date.now();
  const snapshot = state.snapshot;
  const focused = document.activeElement && document.activeElement.dataset ? document.activeElement.dataset.key : null;
  const host = $('usage');
  const subs = snapshot ? subscriptions(snapshot, now) : [];
  charts = [];

  if (!subs.length) {
    host.replaceChildren(emptyPage());
  } else if (subs.length === 1 && subs[0].current) {
    host.replaceChildren(onlyBlock(subs[0], subs));
  } else {
    const nodes = [];
    const known = subs.filter(sub => sub.lead);
    if (known.length) {
      const count = el('h2', 'count');
      // With one of them unread, "of" would claim to know about it.
      count.append(el('b', null, String(known.filter(sub => sub.usable).length)),
        `${known.length === subs.length ? ` of ${subs.length}` : ''} usable now`);
      nodes.push(count);
    }
    if (snapshot.combinedPercent != null) {
      nodes.push(averageBlock({
        level: snapshot.combinedPercent, count: snapshot.combinedProviders || 0, forecast: combinedForecast(snapshot, now),
      }));
    }
    const list = el('ul', 'subs');
    list.append(...subs.map(sub => subscriptionRow(sub, subs)));
    nodes.push(list);
    host.replaceChildren(...nodes);
  }

  drawCharts();
  if (focused) {
    const again = [...host.querySelectorAll('[data-key]')].find(node => node.dataset.key === focused);
    if (again) again.focus({ preventScroll: true });
  }
  $('status').textContent = snapshot ? `Updated ${ago(snapshot.fetchedAt)}` : '';
}

function drawCharts() {
  for (const draw of charts) draw();
}

function burnSwitch() {
  $('burn-range').replaceChildren(segments('Rate over', BURNS.map(hours => [hours, hours + 'h']), burnHours, hours => {
    burnHours = hours;
    try { localStorage.setItem(BURN_KEY, String(hours)); } catch { /* For this page only, then. */ }
    burnSwitch();
    [...$('burn-range').querySelectorAll('button')][BURNS.indexOf(hours)].focus();
    renderUsage();
  }));
}

async function load() {
  try {
    // The long view thinned for the charts, and the last week in full for burn rates.
    const [long, short] = await Promise.all([
      api('GET', '/state?days=35&points=800'),
      api('GET', `/state?since=${Date.now() - USUAL_HOURS * HOUR}&points=5000`),
    ]);
    state = long;
    recent = short.series || {};
    showApp();
    renderUsage();
  } catch (problem) {
    if (problem instanceof Unauthorized) return showGate(memoryToken ? problem.message : '');
    $('status').textContent = state ? 'Server unreachable' : problem.message;
  }
}

function schedule() {
  clearInterval(timer);
  timer = setInterval(() => { if (!document.hidden) load(); }, REFRESH_MS);
}

// ---- Sign-ins ------------------------------------------------------------

/** One tile per account, kept across reloads so a sign-in in progress survives them. */
const tiles = new Map();
let addTile = null;

function kindOf(providerKey) {
  return (PROVIDERS.find(provider => provider.key === providerKey) || {}).kind || 'key';
}

function accountTile(account) {
  const card = el('div', 'account');
  const head = el('div', 'account-head');
  const title = el('h3');
  const status = el('span', 'quiet');

  const act = el('button', 'btn');
  act.type = 'button';
  const out = el('button', 'link', 'Sign out');
  out.type = 'button';
  const mark = providerMark(account.provider, 18);
  if (mark) head.append(mark);
  head.append(title, status, act);

  const manage = el('div', 'manage');
  const rename = el('button', 'link', 'Rename');
  rename.type = 'button';
  const remove = el('button', 'link', 'Remove');
  remove.type = 'button';
  const web = el('button', 'link');
  web.type = 'button';
  manage.append(rename, web, out, remove);

  const step = el('div', 'step');
  step.hidden = true;
  const problem = el('p', 'problem');
  problem.setAttribute('role', 'alert');
  card.append(head, manage, step, problem);

  const nodes = { card, title, status, act, web, out, remove, step, problem, poll: null, account };

  act.addEventListener('click', () =>
    kindOf(nodes.account.provider) === 'key' ? askKey(nodes) : startSignin(nodes));

  out.addEventListener('click', async () => {
    if (!confirm(`Sign out of ${nodes.account.displayName}?`)) return;
    await attempt(nodes, () => api('DELETE', '/credentials/' + nodes.account.key));
    closeStep(nodes);
    await afterChange();
  });

  rename.addEventListener('click', () => askName(nodes));
  web.addEventListener('click', () => askWeb(nodes));

  remove.addEventListener('click', async () => {
    if (!confirm(`Remove ${nodes.account.displayName}?`)) return;
    const done = await attempt(nodes, () => api('DELETE', '/accounts/' + nodes.account.key).then(() => true));
    if (done) {
      closeStep(nodes);
      await afterChange();
    }
  });

  return nodes;
}

function updateTile(nodes, account) {
  nodes.account = account;
  const kind = kindOf(account.provider);
  nodes.title.textContent = account.displayName;
  nodes.status.textContent = !account.configured ? 'Not set up'
    : kind === 'key' ? 'Key stored'
    : account.renews ? 'Signed in'
    : 'Token stored';
  nodes.out.hidden = !account.configured;
  nodes.act.textContent = kind === 'key'
    ? (account.configured ? 'Replace key' : 'Set key')
    : (account.configured ? 'Sign in again' : 'Sign in');
  nodes.remove.hidden = !account.removable;
  nodes.web.hidden = !account.web || !account.configured;
  nodes.web.textContent = account.web === 'none' ? 'Website login' : account.web === 'ended' ? 'Website login ended' : 'Replace website login';
}

/** The last tile: an account of any provider, the first or another, e.g. a second Claude subscription. */
function buildAddTile() {
  const card = el('div', 'account');

  const form = el('form', 'add-form');
  const select = el('select');
  select.setAttribute('aria-label', 'Provider');
  for (const provider of PROVIDERS) {
    const option = el('option', null, provider.name);
    option.value = provider.key;
    select.append(option);
  }
  const name = el('input');
  name.type = 'text';
  name.placeholder = 'Name, optional';
  name.setAttribute('aria-label', 'Account name');
  name.maxLength = 40;
  name.autocomplete = 'off';
  const add = el('button', 'btn', 'Add');
  add.type = 'submit';
  form.append(select, name, add);

  const problem = el('p', 'problem');
  problem.setAttribute('role', 'alert');
  card.append(form, problem);

  form.addEventListener('submit', async event => {
    event.preventDefault();
    add.disabled = true;
    problem.textContent = '';
    try {
      const account = await api('POST', '/accounts', { provider: select.value, name: name.value.trim() || null });
      name.value = '';
      await loadCredentials();
      // Straight on to the step the new account needs.
      const nodes = tiles.get(account.key);
      if (nodes) {
        nodes.card.scrollIntoView({ block: 'nearest' });
        if (kindOf(account.provider) === 'key') askKey(nodes); else startSignin(nodes);
      }
    } catch (failure) {
      if (failure instanceof Unauthorized) showGate(failure.message);
      else problem.textContent = failure.message;
    }
    add.disabled = false;
  });

  return card;
}

/** The machines whose T3 Code the server asks for tokens and models, and the form for another. */
async function loadMachines() {
  const host = $('machines');
  const machines = await api('GET', '/machines');
  const rows = machines.map(machine => {
    const row = el('div', 'account');
    const head = el('div', 'account-head');
    const status = machine.state === 'read' || (machine.state === 'waiting' && machine.at) ? 'Read ' + ago(new Date(machine.at).toISOString())
      : machine.state === 'refused' ? 'Key ended' : machine.state === 'waiting' ? 'Waiting'
      : machine.at ? 'Off, read ' + ago(new Date(machine.at).toISOString()) : 'Off';
    const remove = el('button', 'link', 'Remove');
    remove.type = 'button';
    remove.setAttribute('aria-label', 'Remove ' + machine.name);
    remove.addEventListener('click', async () => {
      if (!confirm(`Remove ${machine.name}?`)) return;
      await api('DELETE', '/machines/' + encodeURIComponent(machine.name)).catch(() => {});
      loadMachines();
    });
    head.append(el('h3', null, machine.name), el('span', 'quiet', status), remove);
    row.append(head);
    return row;
  });

  const form = el('form', 'add-form');
  const field = (name, secret) => {
    const input = el('input');
    input.type = secret ? 'password' : 'text';
    input.placeholder = name;
    input.setAttribute('aria-label', 'Machine: ' + name.toLowerCase());
    input.autocomplete = 'off';
    input.spellcheck = false;
    input.required = true;
    return input;
  };
  const [name, url, key] = [field('Name'), field('T3 address'), field('Key', true)];
  const add = el('button', 'btn', 'Add');
  add.type = 'submit';
  form.append(name, url, key, add);
  const problem = el('p', 'problem');
  problem.setAttribute('role', 'alert');
  form.addEventListener('submit', async event => {
    event.preventDefault();
    add.disabled = true;
    problem.textContent = '';
    try {
      await api('POST', '/machines', { name: name.value, url: url.value, key: key.value, zone: Intl.DateTimeFormat().resolvedOptions().timeZone });
      await loadMachines();
    } catch (failure) {
      if (failure instanceof Unauthorized) showGate(failure.message);
      else problem.textContent = failure.message;
    }
    add.disabled = false;
  });
  const last = el('div', 'account');
  last.append(form, problem);
  host.replaceChildren(...rows, last);
}

async function loadCredentials() {
  loadMachines().catch(() => {});
  let accounts;
  try {
    accounts = await api('GET', '/credentials');
  } catch (problem) {
    if (problem instanceof Unauthorized) showGate(problem.message);
    return;
  }

  const host = $('signins');
  const seen = new Set();
  for (const account of accounts) {
    seen.add(account.key);
    let nodes = tiles.get(account.key);
    if (!nodes) {
      nodes = accountTile(account);
      tiles.set(account.key, nodes);
    }
    updateTile(nodes, account);
    // Appending an element already in place moves it, so the order follows the server's.
    host.append(nodes.card);
  }

  for (const [key, nodes] of tiles) {
    if (seen.has(key)) continue;
    closeStep(nodes);
    nodes.card.remove();
    tiles.delete(key);
  }

  addTile = addTile || buildAddTile();
  host.append(addTile);
  if (state && !state.snapshot) renderUsage();
}

async function attempt(nodes, action) {
  nodes.problem.textContent = '';
  try {
    return await action();
  } catch (problem) {
    if (problem instanceof Unauthorized) showGate(problem.message);
    else nodes.problem.textContent = problem.message;
    return undefined;
  }
}

function closeStep(nodes) {
  clearInterval(nodes.poll);
  nodes.poll = null;
  nodes.step.hidden = true;
  nodes.step.replaceChildren();
}

async function afterChange() {
  await loadCredentials();
  // The server polls an account the moment its credentials change.
  setTimeout(load, 4000);
}

function pasteRow(placeholder, buttonText, secret, onSubmit, value) {
  const form = el('form', 'row');
  const input = el('input');
  input.type = secret ? 'password' : 'text';
  input.placeholder = placeholder;
  input.setAttribute('aria-label', placeholder);
  input.autocomplete = 'off';
  input.spellcheck = false;
  input.required = !value && value !== '';
  if (value) input.value = value;
  const submit = el('button', 'btn', buttonText);
  submit.type = 'submit';
  form.append(input, submit);
  form.addEventListener('submit', async event => {
    event.preventDefault();
    submit.disabled = true;
    await onSubmit(input.value.trim());
    submit.disabled = false;
  });
  return form;
}

function askName(nodes) {
  closeStep(nodes);
  nodes.step.hidden = false;
  nodes.step.append(pasteRow('Name, optional', 'Save', false, async value => {
    const done = await attempt(nodes, () => api('PATCH', '/accounts/' + nodes.account.key, { name: value || null }).then(() => true));
    if (done) {
      closeStep(nodes);
      await afterChange();
    }
  }, nodes.account.name || ''));
  nodes.step.querySelector('input').focus();
}

/** Mistral tells its tokens to its website only, so that session is kept beside the key. */
function askWeb(nodes) {
  closeStep(nodes);
  nodes.step.hidden = false;
  nodes.step.append(pasteRow('ory_session cookie, admin.mistral.ai', 'Save', true, async value => {
    const done = await attempt(nodes, () => api('PUT', '/credentials/' + nodes.account.key, { mistralWeb: value }).then(() => true));
    if (done) {
      closeStep(nodes);
      await afterChange();
    }
  }));
  nodes.step.querySelector('input').focus();
}

function askKey(nodes) {
  closeStep(nodes);
  nodes.step.hidden = false;
  nodes.step.append(pasteRow(`${nodes.account.displayName} API key`, 'Save', true, async value => {
    const done = await attempt(nodes, () => api('PUT', '/credentials/' + nodes.account.key, { token: value }).then(() => true));
    if (done) {
      closeStep(nodes);
      await afterChange();
    }
  }));
  nodes.step.querySelector('input').focus();
}

async function startSignin(nodes) {
  closeStep(nodes);
  const key = nodes.account.key;
  nodes.act.disabled = true;
  const step = await attempt(nodes, () => api('POST', `/signin/${key}/start`));
  nodes.act.disabled = false;
  if (!step) return;

  nodes.step.hidden = false;
  nodes.step.append(el('p', null, step.instructions));
  const siblings = [...tiles.values()].filter(other => other.account.provider === nodes.account.provider);
  if (siblings.length > 1) {
    // With two accounts of one provider, the browser decides which one approves.
    nodes.step.append(el('p', 'quiet', 'Make sure the browser is signed in to the account you mean before you approve.'));
  }

  const link = el('a', null, 'Open the sign-in page');
  // Only ever a web address: this goes into an href.
  if (/^https:\/\//i.test(step.url)) link.href = step.url;
  link.target = '_blank';
  link.rel = 'noopener noreferrer';
  const line = el('p');
  line.append(link);
  nodes.step.append(line);

  if (step.kind === 'device') {
    nodes.step.append(el('p', 'user-code', step.userCode || ''));
    nodes.step.append(el('p', 'quiet', 'Waiting for you to approve…'));

    nodes.poll = setInterval(async () => {
      const answer = await attempt(nodes, () => api('GET', `/signin/${key}/status`));
      if (!answer || answer.status === 'pending') return;
      closeStep(nodes);
      if (answer.status !== 'done') nodes.problem.textContent = answer.status;
      await afterChange();
    }, 3000);
    return;
  }

  const placeholder = step.kind === 'redirect' ? 'The address the browser landed on' : 'The code the page shows';
  nodes.step.append(pasteRow(placeholder, 'Finish', false, async value => {
    const done = await attempt(nodes, () => api('POST', `/signin/${key}/complete`, { input: value }).then(() => true));
    if (done) {
      closeStep(nodes);
      await afterChange();
    }
  }));
}

// ---- Menu and accounts ------------------------------------------------------

function setMenu(open) {
  $('menu').hidden = !open;
  $('menu-button').setAttribute('aria-expanded', String(open));
}

$('menu-button').addEventListener('click', () => setMenu($('menu').hidden));

// Swallowed, so the click that closes the menu does not also open what is under it.
document.addEventListener('click', event => {
  if ($('menu').hidden || event.target.closest('.menu-wrap')) return;
  setMenu(false);
  event.preventDefault();
  event.stopPropagation();
}, true);

document.addEventListener('keydown', event => {
  if (event.key !== 'Escape' || $('menu').hidden) return;
  setMenu(false);
  $('menu-button').focus();
});

function openAccounts() {
  setMenu(false);
  if (!$('accounts').open) $('accounts').showModal();
}

$('open-accounts').addEventListener('click', openAccounts);
$('close-accounts').addEventListener('click', () => $('accounts').close());

// The dialog has no padding of its own, so a click on it is one on the backdrop.
$('accounts').addEventListener('click', event => {
  if (event.target === $('accounts')) $('accounts').close();
});

// Opened from the menu, which is gone by then, or from a row that has been drawn again.
$('accounts').addEventListener('close', () => $('menu-button').focus());

/** From a subscription that failed straight to the step that mends it. */
async function fixAccount(key) {
  if (!tiles.has(key)) await loadCredentials();
  openAccounts();
  const nodes = tiles.get(key);
  if (!nodes) return;
  nodes.card.scrollIntoView({ block: 'nearest' });
  if (kindOf(nodes.account.provider) === 'key') askKey(nodes); else await startSignin(nodes);
}

// ---- Gate -----------------------------------------------------------------

function showGate(message) {
  clearInterval(timer);
  setMenu(false);
  if ($('accounts').open) $('accounts').close();
  $('app').hidden = true;
  $('tools').hidden = true;
  $('status').textContent = '';
  $('gate').hidden = false;
  $('gate-error').textContent = message || '';
  $('gate-token').focus();
}

function showApp() {
  if (!$('gate').hidden || $('app').hidden) {
    $('gate').hidden = true;
    $('app').hidden = false;
    $('tools').hidden = false;
    burnSwitch();
    loadCredentials();
    schedule();
  }
}

$('gate').addEventListener('submit', event => {
  event.preventDefault();
  setToken($('gate-token').value.trim());
  $('gate-token').value = '';
  load();
});

$('forget').addEventListener('click', () => {
  setToken(null);
  state = null;
  showGate('');
});

$('refresh').addEventListener('click', async () => {
  const button = $('refresh');
  button.disabled = true;
  $('status').textContent = 'Updating…';
  try {
    await api('POST', '/refresh');
  } catch (problem) {
    if (problem instanceof Unauthorized) showGate(problem.message);
  }
  await load();
  button.disabled = false;
});

// Charts are drawn to the width they have, so a change of width redraws them.
let resizing = null;
let drawnWidth = 0;
function redrawIfResized() {
  const width = $('app').clientWidth;
  if (!state || $('app').hidden || width === drawnWidth) return;
  drawnWidth = width;
  clearTimeout(resizing);
  resizing = setTimeout(drawCharts, 100);
}
if (typeof ResizeObserver === 'function') new ResizeObserver(redrawIfResized).observe($('app'));
else window.addEventListener('resize', redrawIfResized);

document.addEventListener('visibilitychange', () => {
  if (!document.hidden && memoryToken && !$('app').hidden) load();
});

if (memoryToken) load(); else showGate('');
