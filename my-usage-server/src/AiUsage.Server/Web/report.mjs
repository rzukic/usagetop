#!/usr/bin/env node
// Sends a usagetop server how many tokens the coding agents on this machine went
// through: one line per day, provider and model, and nothing else. No prompts, no
// file, project or session names ever leave this script.
//
//   node report.mjs setup https://usage.example.com   asks for the token, sends
//                                                     everything, then every hour
//   node report.mjs                                   send what is new
//   node report.mjs loop                              the same every hour, where
//                                                     no scheduler is, as in a container
//   node report.mjs show                              print it instead of sending
//   node report.mjs remove                            stop and forget the token

import { createReadStream, existsSync, mkdirSync, readFileSync, readdirSync, realpathSync, rmSync, statSync, writeFileSync, copyFileSync } from 'node:fs';
import { execFileSync } from 'node:child_process';
import { createHash } from 'node:crypto';
import { createInterface } from 'node:readline';
import { homedir, hostname, platform } from 'node:os';
import { delimiter, dirname, join } from 'node:path';
import { fileURLToPath } from 'node:url';

const HOME = homedir();
const FOLDER = process.env.USAGETOP_HOME || join(HOME, '.config', 'usagetop');
const CONFIG = join(FOLDER, 'report.json');
const SCRIPT = join(FOLDER, 'report.mjs');
const NAME = 'usagetop-report';
const DAY = 86_400_000;

// ---- Reading the logs -------------------------------------------------------

const clock = new Intl.DateTimeFormat('sv-SE'); // "2026-12-26", in this machine's time
const dayOf = time => clock.format(time);

/** Totals by "day|provider|model". */
function counter() {
  const rows = new Map();
  return {
    add(day, provider, model, input, cached, written, writtenLong, output, usd) {
      const key = `${day}|${provider}|${model}`;
      const row = rows.get(key) || { day, provider, model, input: 0, cached: 0, written: 0, writtenLong: 0, output: 0 };
      row.input += input; row.cached += cached; row.written += written; row.writtenLong += writtenLong; row.output += output;
      if (usd != null) row.usd = (row.usd || 0) + usd;
      rows.set(key, row);
    },
    rows,
  };
}

function* logs(folder, since) {
  let entries = [];
  try { entries = readdirSync(folder, { withFileTypes: true }); } catch { return; }
  for (const entry of entries) {
    const path = join(folder, entry.name);
    if (entry.isDirectory()) yield* logs(path, since);
    else if (entry.name.endsWith('.jsonl') && statSync(path).mtimeMs >= since) yield path;
  }
}

async function* lines(path, ...needles) {
  for await (const line of createInterface({ input: createReadStream(path), crlfDelay: Infinity })) {
    if (!needles.every(needle => line.includes(needle))) continue;
    try { yield JSON.parse(line); } catch { /* A line still being written. */ }
  }
}

const number = value => (Number.isFinite(value) && value > 0 ? Math.round(value) : 0);

/** Every Claude Code folder: the usual one, the one it was told to use, and any beside it. */
function claudeFolders() {
  const names = readdirSync(HOME).filter(name => name === '.claude' || /^\.claude[_-]/.test(name)).map(name => join(HOME, name));
  if (process.env.CLAUDE_CONFIG_DIR) names.push(process.env.CLAUDE_CONFIG_DIR);
  return [...new Set(names.map(name => join(name, 'projects')).filter(existsSync).map(path => realpathSync(path)))];
}

async function readClaude(folder, since, seen) {
  const answers = new Map();
  for (const path of logs(folder, since)) {
    for await (const line of lines(path, '"usage"', '"assistant"')) {
      const usage = line.type === 'assistant' && line.message && line.message.usage;
      const time = Date.parse(line.timestamp);
      if (!usage || !(time >= since) || line.message.model === '<synthetic>') continue;
      // An answer is logged again with each of its parts, and in the logs of a
      // resumed session: the fullest line of each counts, once.
      const id = `${line.message.id}|${line.requestId}`;
      if (seen.has(id)) continue;
      const known = answers.get(id);
      if (!known || number(usage.output_tokens) > number(known.usage.output_tokens)) answers.set(id, { time, model: String(line.message.model), usage });
    }
  }
  const total = counter();
  for (const [id, { time, model, usage }] of answers) {
    seen.add(id);
    // Now and then a line gives a longer-lived part larger than the whole.
    const long = number(usage.cache_creation && usage.cache_creation.ephemeral_1h_input_tokens);
    total.add(dayOf(time), 'claude', model, number(usage.input_tokens), number(usage.cache_read_input_tokens),
      Math.max(number(usage.cache_creation_input_tokens), long), long, number(usage.output_tokens));
  }
  return total.rows;
}

async function readCodex(since) {
  const total = counter();
  for (const path of logs(join(process.env.CODEX_HOME || join(HOME, '.codex'), 'sessions'), since)) {
    let model = 'codex', before = -1;
    for await (const line of lines(path)) {
      const payload = line.payload || {};
      if (line.type === 'turn_context' && payload.model) model = String(payload.model);
      if (payload.type !== 'token_count' || !payload.info || !payload.info.last_token_usage) continue;
      // The same count is told again when only the limits changed.
      const all = payload.info.total_token_usage ? payload.info.total_token_usage.total_tokens : null;
      if (all != null && all === before) continue;
      before = all;
      const time = Date.parse(line.timestamp), usage = payload.info.last_token_usage;
      if (!(time >= since)) continue;
      const cached = number(usage.cached_input_tokens), written = number(usage.cache_write_input_tokens);
      total.add(dayOf(time), 'chatgpt', model, Math.max(0, number(usage.input_tokens) - cached - written), cached, written, 0, number(usage.output_tokens));
    }
  }
  return total.rows;
}

/** Kimi Code notes what every request took. */
async function readKimi(since) {
  const total = counter();
  for (const path of logs(join(HOME, '.kimi-code', 'sessions'), since)) {
    for await (const { type, time, model, usage } of lines(path, '"usage.record"')) {
      if (type !== 'usage.record' || !usage || !(time >= since)) continue;
      const name = String(model).split('/').at(-1);
      total.add(dayOf(time), 'kimi', name.startsWith('kimi') ? name : `kimi-${name}`, number(usage.inputOther), number(usage.inputCacheRead),
        number(usage.inputCacheCreation), 0, number(usage.output));
    }
  }
  return total.rows;
}

/** T3 Code's own daily totals, where it runs: the only source for Antigravity and Muse, and older than most logs. */
function readT3(since) {
  const total = counter();
  const names = { claude: 'claude', codex: 'chatgpt', antigravity: 'antigravity', muse: 'muse', kimi: 'kimi' };
  try {
    const cache = JSON.parse(readFileSync(join(process.env.T3CODE_HOME || join(HOME, '.t3'), 'userdata', 'usage-summary-cache-v1.json'), 'utf8'));
    const buckets = [].concat(cache.entries || []).flatMap(entry => (entry.summary && entry.summary.buckets) || []);
    for (const { day, provider, model, totals, costUsd, costSource } of buckets) {
      // Totals nothing else here knows are sent again for a month: they can come in late.
      const from = provider === 'antigravity' || provider === 'muse' ? since - 30 * DAY : since - DAY;
      if (!names[provider] || !totals || !(Date.parse(day) >= from)) continue;
      total.add(day, names[provider], String(model), number(totals.uncachedInputTokens), number(totals.cachedInputTokens),
        number(totals.cacheCreationTokens), 0, number(totals.outputTokens), costSource === 'unpriced' ? undefined : costUsd);
    }
  } catch { /* Not here, or not in a form this knows. */ }
  return total.rows;
}

const tokens = rows => rows.reduce((sum, row) => sum + row.input + row.cached + row.written + row.output, 0);

/** Of two accounts of the same work, the fuller one for each day and provider. */
function fuller(a, b) {
  const byDay = rows => {
    const days = new Map();
    for (const row of rows.values()) days.set(`${row.day}|${row.provider}`, [...(days.get(`${row.day}|${row.provider}`) || []), row]);
    return days;
  };
  const left = byDay(a), right = byDay(b), out = [];
  for (const key of new Set([...left.keys(), ...right.keys()])) {
    const one = left.get(key) || [], other = right.get(key) || [];
    out.push(...(tokens(other) > tokens(one) * 1.01 ? other : one));
  }
  return out;
}

async function collect(since) {
  const seen = new Set(), own = join(HOME, '.claude', 'projects');
  const usual = existsSync(own) ? realpathSync(own) : own;
  const logged = new Map(await readClaude(usual, since, seen));
  for (const rows of [await readCodex(since), await readKimi(since)]) for (const [key, row] of rows) logged.set(key, row);
  const rows = fuller(logged, readT3(since));

  // T3 looks at the usual folder only, so work from any other comes on top.
  const total = counter();
  const put = row => total.add(row.day, row.provider, row.model, row.input, row.cached, row.written, row.writtenLong, row.output, row.usd);
  rows.forEach(put);
  for (const folder of claudeFolders().filter(path => path !== usual)) {
    // Kept apart by a mark that does not tell the folder: these have no price yet, and must not borrow half of one.
    const mark = createHash('sha256').update(folder).digest('hex').slice(0, 4);
    for (const row of (await readClaude(folder, since, seen)).values()) put({ ...row, model: `${row.model}[${mark}]` });
  }
  return [...total.rows.values()].filter(row => tokens([row]) > 0).sort((x, y) => x.day.localeCompare(y.day));
}

// ---- Sending ----------------------------------------------------------------

function config() {
  try { return JSON.parse(readFileSync(CONFIG, 'utf8')); } catch { return null; }
}

function save(settings) {
  mkdirSync(FOLDER, { recursive: true });
  writeFileSync(CONFIG, JSON.stringify(settings, null, 2), { mode: 0o600 });
}

async function send() {
  const settings = config();
  if (!settings) throw new Error('Not set up. Run: node report.mjs setup <server address>');
  // The last days again: a day is only complete once it is over.
  const started = Date.now(), since = settings.sent ? new Date(settings.sent - 2 * DAY).setHours(0, 0, 0, 0) : 0;
  const days = await collect(since);
  if (days.length) {
    const response = await fetch(`${settings.server}/api/work`, {
      method: 'PUT',
      headers: { Authorization: `Bearer ${settings.token}`, 'Content-Type': 'application/json' },
      body: JSON.stringify({ machine: settings.machine, days }),
    });
    if (!response.ok) throw new Error(response.status === 401 ? 'The server refused the token' : `The server answered ${response.status}: ${(await response.text()).slice(0, 200)}`);
  }
  save({ ...settings, sent: started });
  console.log(`Sent ${days.length} totals from ${settings.machine}`);
}

function ask(question) {
  return new Promise(resolve => {
    const input = createInterface({ input: process.stdin, output: process.stdout, terminal: Boolean(process.stdin.isTTY) });
    input.question(question, answer => { input.close(); resolve(answer.trim()); });
    // The token is not echoed.
    if (process.stdin.isTTY) input._writeToOutput = () => {};
  });
}

// ---- Every hour ---------------------------------------------------------------

const run = (command, ...args) => execFileSync(command, args, { stdio: 'pipe' });
const quiet = (command, ...args) => { try { run(command, ...args); } catch { /* It was not there. */ } };
const PLIST = join(HOME, 'Library', 'LaunchAgents', `net.${NAME}.plist`);
const UNITS = join(HOME, '.config', 'systemd', 'user');
/** Node as the shell finds it: the path behind that link changes with every update. */
function node() {
  const name = platform() === 'win32' ? 'node.exe' : 'node', real = realpathSync(process.execPath);
  return (process.env.PATH || '').split(delimiter).filter(Boolean).map(folder => join(folder, name))
    .find(path => { try { return realpathSync(path) === real; } catch { return false; } }) || process.execPath;
}

const xml = text => text.replace(/[&<>]/g, c => ({ '&': '&amp;', '<': '&lt;', '>': '&gt;' }[c]));

function schedule() {
  unschedule();
  if (platform() === 'darwin') {
    mkdirSync(dirname(PLIST), { recursive: true });
    writeFileSync(PLIST, `<?xml version="1.0" encoding="UTF-8"?>
<!DOCTYPE plist PUBLIC "-//Apple//DTD PLIST 1.0//EN" "http://www.apple.com/DTDs/PropertyList-1.0.dtd">
<plist version="1.0"><dict>
<key>Label</key><string>net.${NAME}</string>
<key>ProgramArguments</key><array><string>${xml(node())}</string><string>${xml(SCRIPT)}</string></array>
<key>EnvironmentVariables</key><dict><key>USAGETOP_HOME</key><string>${xml(FOLDER)}</string></dict>
<key>StartInterval</key><integer>3600</integer>
<key>ProcessType</key><string>Background</string>
</dict></plist>
`);
    run('launchctl', 'bootstrap', `gui/${process.getuid()}`, PLIST);
  } else if (platform() === 'win32') {
    run('schtasks', '/Create', '/F', '/SC', 'HOURLY', '/TN', NAME, '/TR', `"${node()}" "${SCRIPT}"`);
  } else {
    try { run('systemctl', '--user', 'show-environment'); } catch {
      throw new Error(`Sent, but nothing here can run it every hour. Keep "node ${SCRIPT} loop" running, or call "node ${SCRIPT}" from outside.`);
    }
    mkdirSync(UNITS, { recursive: true });
    writeFileSync(join(UNITS, `${NAME}.service`), `[Service]\nType=oneshot\nNice=15\nEnvironment="USAGETOP_HOME=${FOLDER}"\nExecStart="${node()}" "${SCRIPT}"\n`);
    writeFileSync(join(UNITS, `${NAME}.timer`), '[Timer]\nOnBootSec=5min\nOnUnitActiveSec=1h\n\n[Install]\nWantedBy=timers.target\n');
    run('systemctl', '--user', 'daemon-reload');
    run('systemctl', '--user', 'enable', '--now', `${NAME}.timer`);
  }
}

function unschedule() {
  if (platform() === 'darwin') {
    quiet('launchctl', 'bootout', `gui/${process.getuid()}/net.${NAME}`);
    rmSync(PLIST, { force: true });
  } else if (platform() === 'win32') quiet('schtasks', '/Delete', '/F', '/TN', NAME);
  else {
    quiet('systemctl', '--user', 'disable', '--now', `${NAME}.timer`);
    for (const end of ['service', 'timer']) rmSync(join(UNITS, `${NAME}.${end}`), { force: true });
  }
}

// ---- Commands -------------------------------------------------------------------

async function main([command, address]) {
  if (command === 'show') {
    for (const row of await collect(0)) console.log(row.day, row.provider, row.model, tokens([row]).toLocaleString('en-US'));
  } else if (command === 'setup') {
    if (!/^https?:\/\/[^/]+/.test(address || '')) throw new Error('Give the server address: node report.mjs setup https://...');
    const token = process.env.USAGETOP_TOKEN || await ask('Token: ');
    if (!token) throw new Error('No token');
    save({ server: address.replace(/\/+$/, ''), token, machine: hostname().replace(/\.(local|lan)$/i, '').slice(0, 60) || platform() });
    if (process.argv[1] && fileURLToPath(import.meta.url) !== SCRIPT) copyFileSync(fileURLToPath(import.meta.url), SCRIPT);
    await send();
    schedule();
    console.log('Every hour from now on');
  } else if (command === 'remove') {
    unschedule();
    rmSync(CONFIG, { force: true });
    rmSync(SCRIPT, { force: true });
    console.log('Removed');
  } else if (command === 'loop') {
    for (;;) {
      await send().catch(problem => console.error(problem.message));
      await new Promise(resolve => setTimeout(resolve, 3_600_000));
    }
  } else if (!command) await send();
  else throw new Error('setup <address>, show, loop or remove');
}

main(process.argv.slice(2)).catch(problem => { console.error(problem.message); process.exitCode = 1; });
