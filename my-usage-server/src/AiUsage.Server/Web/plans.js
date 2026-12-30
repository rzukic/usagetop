'use strict';

// What every plan was used for, in tokens and at API prices, and how far each cycle
// of its limit went. The server works it out (Spend.cs); this page adds it up over
// the range picked and draws it.

const TOKEN_KEY = 'aiusage-token';
const HOUR = 3_600_000;
const DAY = 24 * HOUR;
const MONTH = 30.4 * DAY;
const SVG = 'http://www.w3.org/2000/svg';
const $ = id => document.getElementById(id);

function el(tag, className, ...content) {
  const node = document.createElement(tag);
  if (className) node.className = className;
  node.append(...content.filter(part => part != null && part !== false));
  return node;
}

function svg(tag, attributes, text) {
  const node = document.createElementNS(SVG, tag);
  for (const [name, value] of Object.entries(attributes || {})) node.setAttribute(name, value);
  if (text != null) node.textContent = text;
  return node;
}

// ---- The server ---------------------------------------------------------------

let memoryToken = (() => { try { return localStorage.getItem(TOKEN_KEY); } catch { return null; } })();

function setToken(value) {
  try {
    if (value) localStorage.setItem(TOKEN_KEY, value);
    else localStorage.removeItem(TOKEN_KEY);
  } catch { /* A private window: the token lasts as long as the page. */ }
  memoryToken = value;
}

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

// ---- Words ----------------------------------------------------------------------

const format = options => new Intl.DateTimeFormat('en-GB', options);
const dayFormat = format({ day: 'numeric', month: 'short' });
const fullFormat = format({ weekday: 'short', day: 'numeric', month: 'short' });
const keyFormat = new Intl.DateTimeFormat('sv-SE'); // "2026-12-26"

function money(value) {
  return '$' + (value >= 10 || value === 0 ? Math.round(value).toLocaleString('en-US') : value.toFixed(2));
}

function multiplier(value) {
  if (value >= 10) return Math.round(value).toLocaleString('en-US') + '×';
  if (value >= 0.1) return +value.toFixed(1) + '×';
  return value > 0 ? '<0.1×' : '0×';
}

function tokens(value) {
  if (value >= 1e9) return (value / 1e9).toFixed(value >= 1e10 ? 1 : 2) + 'B';
  if (value >= 1e6) return Math.round(value / 1e6) + 'M';
  return value > 0 ? '<1M' : '0';
}

/** "claude-opus-5-6" as "Opus 5.6", "gpt-6.3-astra" as "GPT 6.3 Astra". */
function modelName(id) {
  return id.replace(/^claude-/, '').replace(/(-(\d{8}|\d{4}|a|low|medium|high|xhigh|tiered|trial))+$/, '').replace(/(\d)-(?=\d)/g, '$1.').split('-')
    .map(word => (word === 'gpt' ? 'GPT' : word.charAt(0).toUpperCase() + word.slice(1))).join(' ');
}

function hours(ms) {
  return ms < 1.5 * HOUR ? Math.round(ms / 60_000) + ' min' : Math.round(ms / HOUR) + ' h';
}

// ---- The range ---------------------------------------------------------------------

const RANGES = [['week', 'Week'], ['month', 'Month'], ['quarter', '3 months'], ['all', 'All']];
const UNITS = [['money', 'API price'], ['tokens', 'Tokens']];
const view = { range: 'month', unit: 'money' };

let data = null;

const dayStart = time => new Date(time).setHours(0, 0, 0, 0);
/** Days are counted with the calendar, so a clock change does not shift them. */
const addDays = (time, count) => { const date = new Date(time); date.setDate(date.getDate() + count); return date.getTime(); };
const sum = values => values.reduce((total, value) => total + (value || 0), 0);

/** From when to when, cut into days, or into weeks when there would be too many. */
function buckets() {
  const today = dayStart(data.now);
  let from = { week: addDays(today, -6), month: addDays(today, -29), quarter: addDays(today, -89) }[view.range];
  if (from == null) {
    const first = Math.min(today, ...data.accounts.flatMap(account => [
      account.first || today, ...Object.keys(account.days).slice(0, 1).map(day => new Date(day + 'T00:00').getTime())]));
    from = dayStart(first);
  }
  const weekly = data.now - from > 45 * DAY;
  // Weeks begin on a Monday, so the first one may be from just before the range.
  if (weekly) from = addDays(from, -((new Date(from).getDay() + 6) % 7));
  const list = [];
  for (let at = from; at <= data.now;) {
    const next = addDays(at, weekly ? 7 : 1);
    const days = [];
    for (let day = at; day < next; day = addDays(day, 1)) days.push(keyFormat.format(day));
    list.push({ from: at, to: Math.min(next, data.now), days });
    at = next;
  }
  return { from, weekly, list };
}

const overlap = (a, b, c, d) => Math.max(0, Math.min(b, d) - Math.max(a, c));

/** What an account used on some days: told, and guessed from its limit alone. */
function spent(account, unit, days) {
  const at = unit === 'money' ? 0 : 1;
  let told = 0, guess = 0;
  for (const day of days) {
    const row = account.days[day];
    if (row) { told += row[at]; guess += row[at + 2]; }
  }
  return { told, guess, all: told + guess };
}

// ---- Pieces ---------------------------------------------------------------------------

function segments(name, options, value, onPick) {
  const group = el('div', 'segments');
  group.setAttribute('role', 'group');
  group.setAttribute('aria-label', name);
  for (const [option, text] of options) {
    const item = el('button', null, text);
    item.type = 'button';
    item.dataset.key = `${name}|${option}`;
    item.setAttribute('aria-pressed', String(option === value));
    item.addEventListener('click', () => { onPick(option); render(); });
    group.append(item);
  }
  return group;
}

let drawings = [], hiders = [];
addEventListener('pointerdown', event => { for (const hide of hiders) hide(event); });
function chart(className, draw) {
  const host = el('div', 'chart ' + className);
  drawings.push(() => {
    const width = Math.max(host.clientWidth, 60), height = Math.max(host.clientHeight, 40);
    const root = svg('svg', { viewBox: `0 0 ${width} ${height}`, role: 'img' });
    const read = draw(root, width, height);
    const tip = el('div', 'tip');
    tip.hidden = true;
    const marks = [...root.querySelectorAll('[data-column]')];
    const hide = () => {
      tip.hidden = true;
      root.classList.remove('hovering', 'part');
    };
    const show = event => {
      const box = root.getBoundingClientRect();
      const found = read(event.clientX - box.left, event.clientY - box.top);
      if (!found) { hide(); return; }
      const { column, part, from, to, content, list } = found;
      for (const mark of marks) {
        const near = Number(mark.dataset.column) === column;
        mark.classList.toggle('near', near);
        mark.classList.toggle('on', near && part != null && mark.dataset.part === part);
      }
      root.classList.add('hovering');
      root.classList.toggle('part', part != null);
      tip.classList.toggle('list', Boolean(list));
      tip.replaceChildren(...content);
      tip.hidden = false;
      const wide = tip.offsetWidth;
      // A list stands beside its column, on the side with room, and never on it.
      const place = !list ? (from + to - wide) / 2 : to + 10 + wide <= width ? to + 10 : from - 10 - wide;
      tip.style.left = Math.min(Math.max(place, 0), width - wide) + 'px';
    };
    root.addEventListener('pointermove', show);
    root.addEventListener('pointerdown', show);
    // A finger leaves with every tap: what it showed stays until the next one elsewhere.
    root.addEventListener('pointerleave', event => { if (event.pointerType === 'mouse') hide(); });
    hiders.push(event => { if (!host.contains(event.target)) hide(); });
    host.replaceChildren(root, tip);
  });
  return host;
}

/** A round step that gives a chart two to five lines. */
function step(max) {
  const power = 10 ** Math.floor(Math.log10(max || 1));
  return [0.2, 0.5, 1, 2].map(part => part * power).find(size => max / size <= 5.2) || 5 * power;
}

const show = (value, unit) => (unit === 'money' ? money(value) : tokens(value));

/** Every bucket: how much went and by whom, and the hours at a limit. */
function spendingChart(range, accounts) {
  const { unit } = view;
  const providers = [...new Set(accounts.map(account => account.provider))]
    .map(provider => [provider, accounts.filter(account => account.provider === provider)]);
  const names = new Map(accounts.map(account => [account.provider, account.name.split(' · ')[0]]));
  return chart('spending', (root, width, height) => {
    const left = 46, top = 14, down = 26, foot = 22;
    const base = height - foot - down;
    const size = (width - left) / range.list.length;
    const gap = size > 26 ? 6 : size > 9 ? 2 : 1;
    const columns = range.list.map(bucket => ({
      ...bucket,
      parts: providers.map(([provider, own]) => {
        const parts = own.map(account => spent(account, unit, bucket.days));
        return { provider, told: sum(parts.map(part => part.told)), guess: sum(parts.map(part => part.guess)), all: sum(parts.map(part => part.all)) };
      }).filter(part => part.all > 0),
      stopped: stoppedFor(accounts, bucket.from, bucket.to),
    }));
    for (const column of columns) column.used = sum(column.parts.map(part => part.all));
    const max = Math.max(...columns.map(column => column.used), 1e-9);
    const y = value => value / max * (base - top);

    const line = step(max);
    for (let value = line; value <= max * 1.001; value += line) {
      root.append(svg('line', { class: 'grid', x1: left, x2: width, y1: base - y(value), y2: base - y(value) }),
        svg('text', { class: 'axis', x: left - 8, y: base - y(value) + 4, 'text-anchor': 'end' },
          unit === 'money' ? (value >= 1000 ? `$${value / 1000}k` : `$${+value.toPrecision(2)}`) : value >= 1e9 ? value / 1e9 + 'B' : +(value / 1e6).toPrecision(2) + 'M'));
    }

    const longest = Math.max(...columns.map(column => column.stopped), HOUR);
    columns.forEach((column, index) => {
      const x = left + index * size + gap / 2, wide = Math.max(size - gap, 1.2);
      let foot = base;
      for (const { provider, told, guess } of column.parts) {
        for (const [part, name] of [[told, 'spend'], [guess, 'guess']]) {
          const tall = y(part);
          if (tall < 0.4) continue;
          root.append(svg('rect', { class: `${name} p-${provider}`, 'data-column': index, 'data-part': provider, x, y: foot - tall, width: wide, height: Math.max(tall - (tall > 3 ? 1 : 0), 0.4) }));
          foot -= tall;
        }
      }
      if (column.stopped) {
        root.append(svg('rect', { class: 'stopped', 'data-column': index, 'data-part': 'stops', x, y: base + 4, width: wide, height: Math.max(2.5, column.stopped / longest * (down - 8)) }));
      }
    });
    root.append(svg('line', { class: 'base', x1: left, x2: width, y1: base, y2: base }),
      svg('text', { class: 'axis', x: left - 8, y: base + 16, 'text-anchor': 'end' }, 'Stops'));

    const every = Math.ceil(66 / size);
    for (let index = (columns.length - 1) % every; index < columns.length; index += every) {
      const x = left + (index + 0.5) * size;
      root.append(svg('text', { class: 'axis', x: Math.min(Math.max(x, left + 16), width - 20), y: height - 4, 'text-anchor': 'middle' }, dayFormat.format(columns[index].from)));
    }
    root.setAttribute('aria-label', `Used per ${range.weekly ? 'week' : 'day'}`);

    const about = (value, guess) => (guess > value * 0.05 ? '~' : '') + show(value, unit);
    return (x, at) => {
      const index = Math.floor((x - left) / size), column = columns[index];
      if (!column || !(column.used || column.stopped)) return null;
      // Which of the stacked parts is under the pointer, counted up from the line.
      let part = at > base ? (column.stopped ? 'stops' : null) : null, foot = base;
      for (const { provider, all } of at <= base ? column.parts : []) {
        if (at <= foot && at > foot - y(all)) part = provider;
        foot -= y(all);
      }
      const row = (key, tone, name, value) => {
        const on = key === part ? 'on' : '';
        return [el('i', `dot ${tone}`), el('span', on, name), el('span', 'value ' + on, value)];
      };
      const when = range.weekly ? `${dayFormat.format(column.from)} to ${dayFormat.format(column.to - 1)}` : fullFormat.format(column.from);
      return {
        column: index, part, list: true, from: left + index * size, to: left + (index + 1) * size,
        // In the order they are stacked, the top one first.
        content: [el('span', 'when on', when), el('span', 'value all on', about(column.used, sum(column.parts.map(each => each.guess)))),
          ...[...column.parts].reverse().flatMap(each => row(each.provider, 'p-' + each.provider, names.get(each.provider), about(each.all, each.guess))),
          ...(column.stopped ? row('stops', 'stops', 'Stops', hours(column.stopped)) : [])],
      };
    };
  });
}

/** How long any account was at a limit, counted once when several were. */
function stoppedFor(accounts, from, to) {
  const spans = accounts.flatMap(account => account.stops)
    // A month's limit that stays empty for days says nothing about a day.
    .filter(([start, end]) => end - start < 2 * DAY && end > from && start < to)
    .map(([start, end]) => [Math.max(start, from), Math.min(end, to)]).sort((a, b) => a[0] - b[0]);
  let total = 0, until = 0;
  for (const [start, end] of spans) {
    total += Math.max(0, end - Math.max(start, until));
    until = Math.max(until, end);
  }
  return total;
}

/** How many plain limits a cycle gave, when it was not one: "2×". */
const times = period => (period.given >= 105 ? +(period.given / 100).toFixed(1) + '×' : '');

/** How many days a cycle lasted when it was refilled well before it was due, else null. */
function early(account, period) {
  const next = account.periods[account.periods.indexOf(period) + 1];
  if (period.open || !next || next.start - period.end > DAY / 4 || period.due - period.end < DAY / 2) return null;
  return Math.max(1, Math.round((period.end - period.start) / DAY));
}

const inDays = count => count + (count === 1 ? ' day' : ' days');

/** One column a cycle, as tall as what it gave next to the others, filled as far as it went. */
function cyclesChart(account, periods) {
  const { unit } = view;
  return chart('cycles p-' + account.provider, (root, width, height) => {
    const foot = 20, top = 20, gap = 6, count = periods.length;
    const wide = Math.min((width - gap * (count - 1)) / count, 92);
    const base = height - foot;
    const max = Math.max(...periods.map(period => period.size), 1e-9);
    periods.forEach((period, index) => {
      const x = index * (wide + gap), tall = period.size / max * (base - top), used = period.share / 100 * tall;
      root.append(svg('rect', { class: 'room' + (period.open ? ' open' : ''), 'data-column': index, x: x + 0.7, y: base - tall, width: Math.max(wide - 1.4, 1), height: tall }),
        svg('rect', { class: 'spend', 'data-column': index, x, y: base - used, width: wide, height: used }));
      if (wide > 30) root.append(svg('text', { class: 'axis now', x, y: base - tall - 6 }, Math.round(period.share) + '%'));
      if (times(period) && wide > 60) root.append(svg('text', { class: 'axis', x: x + wide, y: base - tall - 6, 'text-anchor': 'end' }, times(period)));
      const last = index === count - 1 && count > 1 && wide < 44;
      const dated = index === 0 || index === count - 1 || wide > 60, short = early(account, period);
      if (short && !dated && wide > 20) root.append(svg('text', { class: 'axis', x, y: height - 4 }, short + 'd'));
      if (dated) {
        root.append(svg('text', { class: 'axis', x: last ? x + wide : x, y: height - 4, 'text-anchor': last ? 'end' : 'start' }, dayFormat.format(period.start) + (short && wide > 72 ? `, ${short}d` : '')));
      }
    });
    root.setAttribute('aria-label', `${account.name}, percent of the limit used per cycle`);
    return x => {
      const index = Math.floor(x / (wide + gap)), period = periods[index];
      if (!period) return null;
      const guessed = period[unit + 'Guess'] > period[unit] * 0.05 ? '~' : '';
      return { column: index, from: index * (wide + gap), to: index * (wide + gap) + wide, content: [el('b', null, `${dayFormat.format(period.start)} to ${period.open ? 'now' : dayFormat.format(period.end)}`),
        early(account, period) && ` (${inDays(early(account, period))})`,
        (period.plan && period.plan !== account.plan ? ` ${planName(period.plan)},` : '') + ` ${Math.round(period.share)}%` + (times(period) && ' of ' + times(period))
        + (period[unit] != null ? `, ${guessed}${show(period[unit], unit)}` : ''),
        period[unit + 'Max'] != null && el('span', 'most', ` / ~${show(period[unit + 'Max'], unit)}`)].filter(Boolean) };
    };
  });
}

// ---- One plan ----------------------------------------------------------------------------

/** The plans an account was on in a range, each with when it was, as far as it was then. */
function plansIn(account, from, to) {
  const start = Math.min(account.first ?? Infinity, ...Object.keys(account.days).slice(0, 1).map(day => new Date(day + 'T00:00').getTime()));
  const end = account.active ? data.now : account.last ?? data.now;
  return account.plans.map((plan, index) => ({
    ...plan,
    from: Math.max(plan.since, start, from),
    to: Math.min(index + 1 < account.plans.length ? account.plans[index + 1].since : Infinity, end, to),
  })).filter(plan => plan.to > plan.from);
}

const planName = name => name.replace(/^Google AI /, '');

const SYMBOL = { EUR: '€', USD: '$', GBP: '£' };

/** "€5.70 a month", "~$19 a month"; "~" where it is the usual price, not one the account told. */
function price(plan) {
  if (plan.monthly == null) return null;
  const symbol = SYMBOL[plan.currency] || '€';
  return `${plan.listed ? '~' : ''}${symbol}${Number.isInteger(plan.monthly) ? plan.monthly : plan.monthly.toFixed(2)} a month`;
}

/** What the plans in a range cost over it, in the field's currency; null if any plan lacks one. */
function paidCost(paid, field) {
  if (!paid.length || paid.some(plan => plan[field] == null)) return null;
  return sum(paid.map(plan => plan[field] * (plan.to - plan.from) / MONTH));
}

/**
 * What could have been reached in a range: what went, and what every cycle that
 * ended in it, or still runs, left over. Null when some of it has no limit to go by.
 */
function reachable(account, unit, range, used) {
  const cycles = account.periods.filter(period => overlap(period.start, period.open ? data.now : period.end, range.from, data.now) > 0);
  const start = account.periods.length ? keyFormat.format(account.periods[0].start) : null;
  const days = range.list.flatMap(bucket => bucket.days);
  if (!cycles.length || cycles.some(period => period[unit + 'Max'] == null)) return null;
  if (Object.keys(account.days).some(day => day < start && days.includes(day))) return null;
  return used + sum(cycles.map(period => Math.max(0, period[unit + 'Max'] - period[unit])));
}

function numbers(account, range) {
  const from = range.from, to = data.now, days = range.list.flatMap(bucket => bucket.days);
  const list = el('dl', 'numbers');
  const line = (name, picked, value, more, title) => {
    const dd = el('dd', null, el('b', null, value), more && ' ', more && el('span', null, more));
    if (title) dd.title = title;
    list.append(el('div', picked ? 'picked' : null, el('dt', null, name), dd));
  };

  let moneyUsed = null, moneyTold = false, moneyMost = null;
  for (const [unit, name] of UNITS) {
    const used = spent(account, unit, days);
    const told = account.periods.some(period => period[unit] != null) || used.all > 0;
    const most = told ? reachable(account, unit, range, used.all) : null;
    if (unit === 'money') { moneyUsed = used; moneyTold = told; moneyMost = most; }
    line(name, unit === view.unit, told ? (used.guess > used.all * 0.05 ? '~' : '') + show(used.all, unit) : '—',
      most != null && `/ ~${show(most, unit)}`);
  }

  const paid = plansIn(account, from, to);
  const costUsd = paidCost(paid, 'monthlyUsd');
  if (costUsd != null && costUsd > 0 && moneyTold) {
    const usedApprox = moneyUsed.guess > moneyUsed.all * 0.05 ? '~' : '';
    const paidApprox = paid.some(plan => plan.listed) ? '~' : '';
    const approx = usedApprox || paidApprox ? '~' : '';
    line('Value', false, approx + multiplier(moneyUsed.all / costUsd),
      moneyMost != null && `/ ~${multiplier(moneyMost / costUsd)}`,
      `${usedApprox}${money(moneyUsed.all)} / ${paidApprox}${money(costUsd)} paid`);
  } else {
    const cost = paidCost(paid, 'monthly');
    if (cost != null && cost > 0 && moneyUsed.all > 0 && paid.every(plan => (plan.currency || 'EUR') === 'EUR')) {
      line('Per euro', false, money(moneyUsed.all / cost));
    }
  }
  if (account.full) {
    line(account.full.month ? 'Full month' : 'Full week', false, '~' + money(account.full.money),
      account.full.tokens != null && '~' + tokens(account.full.tokens));
    const by = [...account.full.models.map(modelName), ...(account.full.factor !== 1 ? [account.full.factor + '×'] : [])];
    if (by.length) list.append(el('div', 'by', el('dt'), el('dd', null, el('span', null, by.join(', ')))));
  }
  // Where most were refilled early, how long one really lasts.
  const over = account.periods.filter(period => !period.open && overlap(period.start, period.end, from, to) > 0);
  if (over.length > 2 && over.filter(period => early(account, period)).length > over.length / 2) {
    const lengths = over.map(period => period.end - period.start).sort((a, b) => a - b);
    line('Resets', false, 'every ~' + inDays(Math.max(1, Math.round(lengths[lengths.length >> 1] / DAY))));
  }
  if (!account.periods.some(period => period.money != null)) {
    const seen = account.periods.filter(period => overlap(period.start, period.end, from, to) > 0);
    if (seen.length) line('Limit', true, Math.round(sum(seen.map(period => period.share * period.given)) / sum(seen.map(period => period.given))) + '%', 'used');
  }
  return list;
}

/** Which models it was, the most used first; what nobody told the model of comes last. */
function modelList(account, range) {
  const { unit } = view, at = unit === 'money' ? 0 : 1, days = range.list.flatMap(bucket => bucket.days);
  const all = spent(account, unit, days).all;
  // One model at several efforts is one model.
  const byName = new Map();
  for (const [id, its] of Object.entries(account.models)) {
    byName.set(modelName(id), (byName.get(modelName(id)) || 0) + sum(days.map(day => its[day] && its[day][at])));
  }
  const models = [...byName]
    .filter(([, value]) => value > all * 0.01).sort((a, b) => b[1] - a[1]);
  const rest = all - sum(models.map(([, value]) => value));
  if (models.length > 5) models.push(['Others', sum(models.splice(4).map(([, value]) => value))]);
  if (models.length && rest > all * 0.03) models.push(['Unknown', rest]);
  if (!models.length) return null;
  return el('dl', 'models', ...models.map(([name, value]) => el('div', null, el('dt', null, name), el('dd', null, show(value, unit)))));
}

function planRow(account, range) {
  const periods = account.periods.filter(period => (period.open ? data.now : period.end) > range.from);
  const name = el('span', 'name', providerMark(account.provider, 18), el('b', null, account.name),
    account.plan && el('span', 'quiet', planName(account.plan)));
  const cycles = periods.length ? cyclesChart(account, periods) : el('span');
  const paid = plansIn(account, range.from, data.now), now = paid[paid.length - 1];
  const who = el('div', 'plan-who', name,
    now && price(now) && el('span', 'price', price(now)),
    // Those before it in the range, the latest first: "Pro until 12 Dec, ~€20 a month".
    ...paid.slice(0, -1).reverse().map(plan => el('span', 'quiet', [`${planName(plan.name)} until ${dayFormat.format(plan.to)}`, price(plan)].filter(Boolean).join(', '))),
    !account.active && account.last && el('span', 'quiet', `${dayFormat.format(account.first)} to ${dayFormat.format(account.last)}`));
  return el('li', 'plan', who, numbers(account, range), el('div', 'plan-more', cycles, modelList(account, range)));
}

// ---- The page -------------------------------------------------------------------------------

function render() {
  const host = $('app');
  const focused = document.activeElement && document.activeElement.dataset ? document.activeElement.dataset.key : null;
  drawings = [];
  hiders = [];

  const range = buckets(), { unit } = view;
  const days = range.list.flatMap(bucket => bucket.days);
  const accounts = data.accounts.filter(account => days.some(day => account.days[day])
    || account.periods.some(period => overlap(period.start, period.open ? data.now : period.end, range.from, data.now) > 0))
    // The running ones first, and of those the one most went through.
    .map(account => ({ account, spent: spent(account, 'money', days).all }))
    .sort((a, b) => b.account.active - a.account.active || b.spent - a.spent).map(pair => pair.account);
  if (!accounts.length) {
    host.replaceChildren(el('div', 'nothing', el('p', null, 'No history yet')));
    if (data.accounts.length) host.append(el('div', 'switches', segments('Range', RANGES, view.range, picked => { view.range = picked; })));
    return;
  }

  const used = accounts.map(account => spent(account, unit, days));
  const total = sum(used.map(part => part.all)), guess = sum(used.map(part => part.guess));
  const priced = accounts.filter(account => account.periods.some(period => period.money != null) || spent(account, 'money', days).all > 0);
  const costs = priced.map(account => {
    const paid = plansIn(account, range.from, data.now);
    return { used: spent(account, 'money', days), paid, cost: paidCost(paid, 'monthlyUsd') };
  });
  const totalPaid = costs.length && costs.every(entry => entry.cost != null) ? sum(costs.map(entry => entry.cost)) : null;
  const totalMoney = sum(costs.map(entry => entry.used.all));
  const totalMoneyGuess = sum(costs.map(entry => entry.used.guess));
  const totalMoneyApprox = totalMoneyGuess > totalMoney * 0.05 ? '~' : '';
  const totalPaidApprox = costs.some(entry => entry.paid.some(plan => plan.listed)) ? '~' : '';
  const totals = el('div', 'totals',
    el('dl', 'total', el('dt', null, 'Used'), el('dd', null, (guess > total * 0.05 ? '~' : '') + show(total, unit))));
  if (totalPaid > 0) {
    const valueDd = el('dd', null, (totalMoneyApprox || totalPaidApprox ? '~' : '') + multiplier(totalMoney / totalPaid));
    valueDd.title = `${totalMoneyApprox}${money(totalMoney)} / ${totalPaidApprox}${money(totalPaid)} paid`;
    totals.append(
      el('dl', 'total side', el('dt', null, 'Paid'), el('dd', null, totalPaidApprox + money(totalPaid))),
      el('dl', 'total side', el('dt', null, 'Value'), valueDd));
  }
  const head = el('div', 'spent-head',
    totals,
    el('div', 'switches',
      segments('Unit', UNITS, unit, picked => { view.unit = picked; }),
      segments('Range', RANGES, view.range, picked => { view.range = picked; })));

  const providers = [...new Map(accounts.filter((account, index) => used[index].all > 0).map(account => [account.provider, account])).values()];
  const key = el('div', 'key',
    ...providers.map(account => el('span', null, el('i', 'dot p-' + account.provider), account.name.split(' · ')[0])),
    guess > total * 0.01 && el('span', null, el('i', 'dot guessed'), 'Estimated'));

  host.replaceChildren(
    el('section', 'spent', head, spendingChart(range, accounts), key),
    el('ul', 'plans', ...accounts.map(account => planRow(account, range))));
  for (const draw of drawings) draw();
  if (focused) {
    const again = [...host.querySelectorAll('[data-key]')].find(node => node.dataset.key === focused);
    if (again) again.focus({ preventScroll: true });
  }
}

function failed(problem) {
  if (problem instanceof Unauthorized) showGate(memoryToken ? problem.message : '');
  else $('status').textContent = data ? 'Server unreachable' : problem.message;
}

async function load() {
  try {
    data = await api('GET', '/spend?tz=' + encodeURIComponent(Intl.DateTimeFormat().resolvedOptions().timeZone));
    $('gate').hidden = true;
    $('app').hidden = false;
    $('status').textContent = '';
    render();
  } catch (problem) { failed(problem); }
}

function showGate(message) {
  $('app').hidden = true;
  $('gate').hidden = false;
  $('gate-error').textContent = message || '';
  $('gate-token').focus();
}

$('gate').addEventListener('submit', event => {
  event.preventDefault();
  setToken($('gate-token').value.trim());
  $('gate-token').value = '';
  load();
});

let drawnWidth = 0;
new ResizeObserver(() => {
  const width = $('app').clientWidth;
  if (!data || !width || width === drawnWidth) return;
  drawnWidth = width;
  for (const draw of drawings) draw();
}).observe($('app'));

if (memoryToken) load(); else showGate('');
