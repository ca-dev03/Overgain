'use strict';

const $ = (s, r = document) => r.querySelector(s);
const $$ = (s, r = document) => [...r.querySelectorAll(s)];
const host = window.chrome?.webview;
const send = m => host?.postMessage(m);

// state key -> meter key / colour (colours follow the theme, see setTheme)
const CH = {
  output: { key: 'out', color: '' },
  input: { key: 'in', color: '' },
};
// Colour themes (palettes in app.css); the first is the default. Names: i18n "theme.<id>".
const THEMES = ['sky', 'ember', 'lavender', 'mono'];
const themeOf = s => THEMES.includes(s?.theme) ? s.theme : THEMES[0];
// Theme colours for the canvases, read from the CSS variables (#rrggbb, so alpha can be appended).
const PAL = {};
function setTheme(theme) {
  document.documentElement.dataset.theme = THEMES.includes(theme) ? theme : THEMES[0];
  $$('.tcard').forEach(c => { const on = c.dataset.theme === document.documentElement.dataset.theme; c.classList.toggle('on', on); c.setAttribute('aria-checked', on); });
  const cs = getComputedStyle(document.documentElement);
  for (const v of ['--acc', '--ok', '--bad', '--mute', '--c-comp', '--c-agc']) PAL[v] = cs.getPropertyValue(v).trim();
  CH.output.color = PAL['--acc'];
  CH.input.color = PAL['--ok'];
  if (S) drawEq();
}
const BOOST = { min: -20, max: 30 };
const CLIP_DB = -0.1, FLOOR_DB = -60;

let S = null, D = null, E = null, DEF = null, SPONSORS = false, UPD = null, FREQS = [], Q = 1.41, editCh = 'output';
const live = { out: null, in: null };
const hold = { out: -140, in: -140 };
const clips = { out: 0, in: 0 };
const clipUntil = { out: 0, in: 0 };
let taps = null; // [output, input] -> [before, after] { wave, spec } from inside the engine; null entries = not running
let dynLive = null; // [output, input] frames measured by the plugin inside the engine, or null

// Dynamics panels: [state key, min, max, step, unit]. Titles and labels come from i18n ("p.<key>", "r.<row>").
const DYN = [
  { key: 'gate', rows: [
    ['open', -80, 0, 0.5, 'dB'], ['close', -80, 0, 0.5, 'dB'], ['attack', 0, 50, 0.5, 'ms'],
    ['hold', 0, 1000, 10, 'ms'], ['release', 5, 1000, 5, 'ms'], ['range', -90, 0, 1, 'dB'], ['tilt', -60, 10, 1, 'dB']] },
  { key: 'agc', rows: [['target', -40, -6, 0.5, 'dB'], ['max', 0, 36, 0.5, 'dB'], ['speed', 50, 3000, 50, 'ms']] },
  { key: 'comp', rows: [
    ['threshold', -60, 0, 0.5, 'dB'], ['ratio', 1, 20, 0.1, ': 1'], ['attack', 0, 100, 0.5, 'ms'],
    ['release', 5, 1000, 5, 'ms'], ['makeup', 0, 24, 0.5, 'dB']] },
  { key: 'lim', rows: [['ceiling', -12, 0, 0.1, 'dB'], ['release', 5, 500, 5, 'ms']] },
];
const THR_FLOOR = -80, GR_RANGE = 24;

// (i) mark; its text is i18n "tip.<key>" (dynamics rows: "tip.<panel>.<row>").
const tip = k => `<i class="tip" data-tipk="${k}">i</i>`;

const signed = v => (v > 0 ? '+' : v < 0 ? '−' : '') + Math.abs(v).toFixed(1);
const dbText = v => (v <= -120 ? '−∞' : signed(v)) + ' dB';

/* ---------- gauge ---------- */
const A0 = 135, SWEEP = 270, CX = 150, CY = 150, R = 126;
const pt = (r, a) => {
  const t = a * Math.PI / 180;
  return [(CX + r * Math.cos(t)).toFixed(2), (CY + r * Math.sin(t)).toFixed(2)];
};
const arc = (r, a, b) => {
  if (b < a) [a, b] = [b, a];
  if (b - a < 0.01) return '';
  return `M${pt(r, a).join(' ')}A${r} ${r} 0 ${b - a > 180 ? 1 : 0} 1 ${pt(r, b).join(' ')}`;
};
const angBoost = v => A0 + SWEEP * (v - BOOST.min) / (BOOST.max - BOOST.min);
const angLevel = db => A0 + SWEEP * Math.min(1, Math.max(0, (db - FLOOR_DB) / -FLOOR_DB));

function gaugeSvg() {
  let s = `<path class="g-ltrack" d="${arc(R + 12, A0, A0 + SWEEP)}"/><path class="g-lvl"/>` +
          `<path class="g-track" d="${arc(R, A0, A0 + SWEEP)}"/><path class="g-val"/>`;
  for (let v = BOOST.min; v <= BOOST.max; v += 5) {
    const major = v % 10 === 0, a = angBoost(v);
    const [x0, y0] = pt(R - (major ? 14 : 9), a), [x1, y1] = pt(R - 5, a);
    s += `<line class="g-tick" x1="${x0}" y1="${y0}" x2="${x1}" y2="${y1}"/>`;
    if (major) { const [x, y] = pt(R - 28, a); s += `<text x="${x}" y="${y}">${v}</text>`; }
  }
  return s + '<line class="g-needle"/>';
}

// Dashboard shortcuts: only the dynamics switches most people need. Full controls live on the dynamics page.
const QUICK = { output: ['lim', 'comp'], input: ['gate', 'agc', 'comp', 'lim'] };
// The one value each dashboard switch exposes next to it: [state field, tip key].
const QVAL = { gate: ['open', 'qthr'], agc: ['target', 'agc.target'], comp: ['threshold', 'comp.threshold'], lim: ['ceiling', 'lim.ceiling'] };
const boostRow = () => `<div class="row"><span>${t('boost')}${tip('boost')}</span><input class="boost" type="range" min="${BOOST.min}" max="${BOOST.max}" step="0.5"><em class="boostv"></em></div>`;

// Controls outside a [data-ch] container (the monitor strips) act on the channel being edited.
const chOf = el => el.closest('[data-ch]')?.dataset.ch ?? editCh;

// Device, boost, live waveform and peak for the edited channel - shown on the EQ and dynamics pages.
function buildMonitor(el) {
  el.innerHTML = `<select class="devsel"></select>${boostRow()}<canvas class="mwave"></canvas>` +
    `<div class="mstat">${t('peak')}${tip('peak')}<em class="pkv"></em></div>`;
}

function buildColumn(el) {
  const ch = el.dataset.ch;
  el.innerHTML = `
    <div class="label"><span>${t(ch === 'output' ? 'out' : 'in')}${ch !== 'input' ? '' : `<b class="vdot" data-tipk="voice">${t('voice')}</b>`}</span><select class="devsel"></select></div>
    <button class="fault" hidden></button>
    <div class="gauge">
      <svg viewBox="0 0 300 262">${gaugeSvg()}</svg>
      <div class="read"><b class="num"></b><i>dB</i><small class="pct"></small></div>
    </div>
    ${boostRow()}
    <div class="row"><span>${t('peak')}${tip('peak')}</span><div class="lv"><i class="pk"></i></div><em class="pkv"></em></div>
    <div class="row"><span>RMS${tip('rms')}</span><div class="lv"><i class="rm"></i></div><em class="rmv"></em></div>
    <div class="qrows">${QUICK[ch].map(k => {
      const [field, tipk] = QVAL[k], [, min, max, step] = DYN.find(d => d.key === k).rows.find(r => r[0] === field);
      return `<div class="row qrow"><button class="ghost qsw" data-key="${k}" data-tipk="${k}">${t('q.' + k)}</button>` +
        `<input class="qval" type="range" data-key="${k}" data-tipk="${tipk}" min="${min}" max="${max}" step="${step}"><em></em></div>`;
    }).join('')}</div>`;
}

/* ---------- state -> DOM ---------- */
const isHooked = dev => E.hooked.some(g => g.toLowerCase() === (dev.guid || '').toLowerCase());
const errText = () => E.error === 'cancelled' ? t('err.cancelled') : E.error;
// What the engine still needs for the selected devices: 'install', 'connect' or null.
function engineNeed() {
  if (!E.installed) return E.bundled ? 'install' : null;
  const unhooked = Object.keys(CH).some(ch => { const d = deviceOf(ch); return d && !isHooked(d); });
  return E.helper && unhooked ? 'connect' : null;
}
// Which engine problem (if any) affects this side: its device is not attached, or a setup error
// that is not tied to one device (then both sides show it). Null while a setup is running.
function faultOf(ch) {
  if (!E.installed || E.busy) return null;
  const unhooked = c => { const d = deviceOf(c); return d && !isHooked(d); };
  if (unhooked(ch)) return 'fault.unhooked';
  const err = E.error && E.error !== 'cancelled';
  return err && !Object.keys(CH).some(unhooked) ? 'fault.err' : null;
}
const goSettings = () => $('.nav[data-page=dev]').click();

function deviceOf(ch) {
  const list = D[ch], id = S[ch].deviceId;
  return list.find(d => d.id === id) || list.find(d => d.isDefault) || list[0];
}

function render() {
  renderUpdate();
  for (const ch of Object.keys(CH)) {
    const col = $(`.col[data-ch=${ch}]`), b = S[ch].boostDb, dev = deviceOf(ch);
    $('.num', col).textContent = signed(b);
    // Percent as loudness is heard, not as signal amplitude: +10 dB sounds about twice as loud.
    $('.pct', col).textContent = `≈ ${Math.round(100 * 2 ** (b / 10))} %`;
    $$('.qsw', col).forEach(q => q.classList.toggle('on', S[ch][q.dataset.key].on));
    for (const el of $$('.qval', col)) {
      const stage = S[ch][el.dataset.key], v = stage[QVAL[el.dataset.key][0]];
      el.value = v;
      el.style.setProperty('--p', 100 * (v - el.min) / (el.max - el.min) + '%');
      el.nextElementSibling.textContent = dbText(v);
      el.closest('.row').classList.toggle('off', !stage.on);
    }
    $('.g-val', col).setAttribute('d', arc(R, angBoost(0), angBoost(b)));
    const [x0, y0] = pt(R - 6, angBoost(b)), [x1, y1] = pt(R + 8, angBoost(b));
    const n = $('.g-needle', col);
    n.setAttribute('x1', x0); n.setAttribute('y1', y0); n.setAttribute('x2', x1); n.setAttribute('y2', y1);

    // The side the engine problem is on turns red on the dashboard; clicking it opens Settings.
    const side = faultOf(ch), fault = $('.fault', col);
    col.classList.toggle('bad', !!side);
    fault.hidden = !side;
    if (side) fault.textContent = t(side);

    const hint = $('#hint-' + ch);
    // The host attaches the engine to a new device by itself; this only shows while that runs
    // or after it was declined/failed - then a click retries.
    const missing = E.installed && dev && !isHooked(dev);
    hint.classList.toggle('warn', missing);
    hint.classList.toggle('retry', missing && !E.busy);
    hint.textContent = !missing ? (dev ? dev.name : '') : E.busy ? t('hint.connecting') : t('hint.unhooked');
  }

  renderShared();
  renderMonitor();
  $$('.vw').forEach(b => b.classList.toggle('on', (S[chOf(b)].view || 'level') === b.dataset.view));

  const m = $('#master');
  m.classList.toggle('on', S.enabled);
  $('.app').classList.toggle('disabled', !S.enabled); // everything goes monochrome while processing is off
  renderEngine();
  $('span', m).textContent = t(S.enabled ? 'master.on' : 'master.off');

  renderEngine();
  $('#engine-detail').textContent = E.error ? errText()
    : E.stale ? t('eng.stale')
    : E.installed ? t('eng.installed', E.configDir)
    : t('eng.none') + (E.bundled ? '' : ' ' + t('eng.nobundle')) + (E.canWrite ? ` (${E.configDir})` : '');

  // Engine management: install when absent, connect when a selected device is not hooked yet.
  const need = engineNeed(), setup = $('#engine-setup');
  setup.hidden = !need;
  setup.textContent = t(E.busy ? 'eng.busy' : need === 'connect' ? 'eng.connect' : 'eng.install');
  $('#engine-reinstall').hidden = !(E.owned && E.bundled);
  $('#engine-remove').hidden = !E.owned;
  $$('.engine-act').forEach(b => b.disabled = !!E.busy);
  $('#lang').value = LANG;
  $$('.autosel').forEach(s => s.value = S.autostart || 'off');
  renderSetup();

  renderEq();
  renderDyn();
}

// Every boost slider and device picker, wherever it sits (dashboard, monitor strips, devices page).
function renderShared() {
  for (const el of $$('.boost')) {
    const b = S[chOf(el)].boostDb;
    el.value = b;
    el.style.setProperty('--p', 100 * (b - BOOST.min) / (BOOST.max - BOOST.min) + '%');
    el.nextElementSibling.textContent = signed(b) + ' dB';
  }
  for (const el of $$('.devsel')) {
    const ch = chOf(el), def = D[ch].find(d => d.isDefault);
    const html = `<option value="">${t('dev.default')}${def ? ' · ' + def.name : ''}</option>` +
      D[ch].map(d => `<option value="${d.id}">${d.name}</option>`).join('');
    if (el.dataset.html !== html) { el.innerHTML = html; el.dataset.html = html; }
    el.value = D[ch].some(d => d.id === S[ch].deviceId) ? S[ch].deviceId : '';
  }
}

// Mic monitoring. `mon` is what the host reports: whether it runs and whether each end bypasses the engine.
let mon = { on: false, mode: 'engine' }; // mode: 'engine' | 'device' | 'plain' (plain = output processing applies too)
function renderMonitor() {
  const db = S.monitorDb, level = $('#monlevel');
  $('.monbox').classList.toggle('on', mon.on);
  $('#monitor').classList.toggle('on', mon.on);
  level.value = db;
  level.style.setProperty('--p', 100 * (db + 30) / 30 + '%');
  $('#monv').textContent = dbText(db);
  $('#monnote').textContent = !mon.on || mon.mode !== 'plain' || !S.enabled ? '' : t(E.stale ? 'mon.stale' : 'mon.note');
  const sel = $('#mondev'), html = `<option value="">${t('mon.same')}</option>` +
    D.output.map(d => `<option value="${d.id}">${d.name}</option>`).join('');
  if (sel.dataset.html !== html) { sel.innerHTML = html; sel.dataset.html = html; }
  sel.value = D.output.some(d => d.id === S.monitorDeviceId) ? S.monitorDeviceId : '';
}

// "동작 중" is proven by the plugin's heartbeat, "연결됨" only by the files being installed.
function renderEngine() {
  // not installed (red) > needs attention (red / accent) > processing switched off (grey) > running (green)
  // A selected device without the engine is not "running", whatever the other device does.
  const unhooked = E.installed && Object.keys(CH).some(ch => { const d = deviceOf(ch); return d && !isHooked(d); });
  const [key, tone] = !E.installed ? ['st.none', 'bad'] : E.busy ? ['st.busy', 'idle']
    : E.error && E.error !== 'cancelled' ? ['st.err', 'bad'] : E.stale ? ['st.stale', 'warn']
    : unhooked ? ['st.unhooked', 'warn'] : !S.enabled ? ['st.off', 'idle'] : ['st.run', 'ok'];
  const st = $('#engine');
  st.className = 'status ' + tone;
  st.textContent = t(key);
}

function buildDyn() {
  $('#dyn').innerHTML = DYN.map(d => `
    <div class="panel" data-key="${d.key}">
      <div class="label"><span>${t('p.' + d.key)}${tip(d.key)}</span><button class="ghost sw"></button></div>
      ${d.key !== 'gate' ? '' : `<div class="thr"><i></i><b class="mc"></b><b class="mo"></b></div>
        <div class="thrscale"><span>${THR_FLOOR}</span><span>${t('thr.level')} · <span class="o">${t('thr.open')}</span> / ${t('thr.close')}</span><span>0 dB</span></div>`}
      <div class="row grrow"><span>${t(d.key === 'agc' ? 'gain' : 'gr')}${tip(d.key === 'agc' ? 'agcgain' : 'gr')}</span><div class="lv gr"><i></i></div><em class="grv"></em></div>
      ${d.rows.map(([k, min, max, step]) =>
        `<div class="row"><span>${t('r.' + k)}${tip(d.key + '.' + k)}</span><input type="range" data-k="${k}" min="${min}" max="${max}" step="${step}"><em></em></div>`).join('')}
    </div>`).join('');
}

function renderDyn() {
  $('#dyn-note').textContent = E.plugin ? '' : t('dyn.note');
  for (const d of DYN) {
    const panel = $(`.panel[data-key=${d.key}]`), c = S[editCh][d.key], sw = $('.sw', panel);
    panel.classList.toggle('off', !c.on);
    sw.classList.toggle('on', c.on);
    sw.textContent = t(c.on ? 'on' : 'off');
    for (const [k, min, max, step, unit] of d.rows) {
      const input = $(`input[data-k=${k}]`, panel), v = c[k];
      input.value = v;
      input.style.setProperty('--p', 100 * (v - min) / (max - min) + '%');
      const text = step < 1 ? v.toFixed(1) : String(v);
      input.nextElementSibling.textContent = `${unit === 'dB' ? text.replace('-', '−') : text} ${unit}`;
    }
  }
  const pos = db => 100 * Math.min(1, Math.max(0, (db - THR_FLOOR) / -THR_FLOOR)) + '%';
  $('.thr .mo').style.left = pos(S[editCh].gate.open);
  $('.thr .mc').style.left = pos(S[editCh].gate.close);
}

// Live gain reduction and the gate's level-vs-threshold strip for the channel being edited.
function drawDyn() {
  const d = dynLive?.[editCh === 'output' ? 0 : 1], on = !!d?.live;
  for (const { key } of DYN) {
    const panel = $(`.panel[data-key=${key}]`), gr = on ? d[key] : 0, agc = key === 'agc'; // agc is a gain of either sign
    $('.gr i', panel).style.width = 100 * Math.min(1, Math.abs(gr) / GR_RANGE) + '%';
    $('.grv', panel).textContent = on ? dbText(agc ? gr : Math.min(0, gr)) : '—';
  }
  // Before the engine reports, fall back to the Windows-side meter (which is post-processing).
  const level = on ? d.inPeak : live[CH[editCh].key]?.peak ?? -140;
  $('.thr i').style.width = 100 * Math.min(1, Math.max(0, (level - THR_FLOOR) / -THR_FLOOR)) + '%';
}

function renderEq() {
  $$('.tab').forEach(t => t.classList.toggle('on', t.dataset.ch === editCh));
  const c = S[editCh], on = $('#eq-on');
  on.classList.toggle('on', c.eqOn);
  on.textContent = t(c.eqOn ? 'eq.on' : 'eq.off');
  $$('.band').forEach((b, i) => {
    $('input', b).value = c.eq[i];
    $('em', b).textContent = signed(c.eq[i]);
  });
  drawEq();
}

let sendTimer;
function commit() {
  render();
  clearTimeout(sendTimer);
  sendTimer = setTimeout(() => send({ type: 'state', state: S }), 120);
}

/* ---------- canvases ---------- */
function fit(cv) {
  const r = cv.getBoundingClientRect(), d = window.devicePixelRatio || 1;
  const w = Math.round(r.width * d), h = Math.round(r.height * d);
  if (!w || !h) return null;
  if (cv.width !== w || cv.height !== h) { cv.width = w; cv.height = h; }
  const g = cv.getContext('2d');
  g.setTransform(d, 0, 0, d, 0, 0);
  g.clearRect(0, 0, r.width, r.height);
  return [g, r.width, r.height];
}

function drawWave(cv, wave, color) {
  const f = fit(cv); if (!f) return;
  const [g, w, h] = f, n = wave.length / 2, mid = h / 2, amp = h / 2 - 3;
  g.strokeStyle = '#262524'; g.lineWidth = 1;
  g.beginPath(); g.moveTo(0, mid); g.lineTo(w, mid); g.stroke();
  g.beginPath();
  for (let i = 0; i < n; i++) g.lineTo(i * w / (n - 1), mid - wave[i * 2 + 1] * amp);
  for (let i = n - 1; i >= 0; i--) g.lineTo(i * w / (n - 1), mid - wave[i * 2] * amp);
  g.closePath();
  g.fillStyle = color + '33'; g.fill();
  g.strokeStyle = color; g.stroke();
}

const specY = (db, h, top = 0, floor = -90) => h * Math.min(1, Math.max(0, (top - db) / (top - floor)));

function specPath(g, spec, w, h) {
  const n = spec.length;
  g.beginPath();
  for (let i = 0; i < n; i++) g.lineTo(i * w / (n - 1), specY(spec[i], h));
}
// Before (grey) and after (colour) spectra of a channel. "After" falls back to the device meter
// when the engine is not running there; "before" only exists inside the engine.
function drawSpectra(g, ch, w, h, fill) {
  const tp = taps?.[ch === 'output' ? 0 : 1], post = tp?.[1].spec ?? live[CH[ch].key]?.spec;
  const one = (spec, stroke, fillStyle) => {
    specPath(g, spec, w, h);
    g.strokeStyle = stroke; g.lineWidth = 1.2; g.stroke();
    if (fill) { g.lineTo(w, h); g.lineTo(0, h); g.closePath(); g.fillStyle = fillStyle; g.fill(); }
  };
  if (tp) one(tp[0].spec, '#6b6965', '#8b898522');
  if (post) one(post, CH[ch].color + (fill ? '' : 'aa'), CH[ch].color + '26');
  g.textAlign = 'left'; g.textBaseline = 'middle'; g.font = '10px "Segoe UI"';
  g.fillStyle = CH[ch].color; g.fillText(t('h.post'), 34, 10);
  if (tp) { g.fillStyle = '#77746f'; g.fillText(t('h.pre'), 40 + g.measureText(t('h.post')).width, 10); }
}

// Dashboard, "spec" view: live spectrum 20 Hz - 20 kHz, before and after processing.
function drawSpec(cv, ch) {
  const f = fit(cv); if (!f) return;
  const [g, w, h] = f;
  g.font = '10px "Segoe UI"'; g.lineWidth = 1; g.textBaseline = 'middle';
  for (const db of [-20, -40, -60]) {
    g.strokeStyle = '#1c1b1a'; g.beginPath(); g.moveTo(0, specY(db, h)); g.lineTo(w, specY(db, h)); g.stroke();
    g.fillStyle = '#55534f'; g.textAlign = 'left'; g.fillText(db, 4, specY(db, h) - 7);
  }
  for (const [hz, label] of [[100, '100'], [1000, '1k'], [10000, '10k']]) {
    const x = w * Math.log10(hz / 20) / 3;
    g.strokeStyle = '#1c1b1a'; g.beginPath(); g.moveTo(x, 0); g.lineTo(x, h); g.stroke();
    g.fillStyle = '#55534f'; g.textAlign = 'left'; g.fillText(label, x + 4, h - 8);
  }
  drawSpectra(g, ch, w, h, true);
  drawThresholds(g, S[ch], w, db => specY(db, h));
}

/* ---------- level history with the dynamics thresholds ---------- */
// One graph per side: last ~10 s of level in dB. Faint grey = before processing (measured by the
// engine), with the processed signal in colour on top of it.
// Each enabled stage draws the level it acts at, so you can see the signal against it.
const HIST_N = 300, HIST_FLOOR = -80;
const hist = { out: [], in: [] }; // frames { pre, post, voice }
const HIST_LINES = [ // [stage, state field, i18n key, colour (theme variable), dashed]
  ['lim', 'ceiling', 'h.lim', '--bad', false],
  ['comp', 'threshold', 'h.comp', '--c-comp', true],
  ['agc', 'target', 'h.agc', '--c-agc', true],
  ['gate', 'open', 'h.gate', '--acc', true],
  ['gate', 'close', 'h.gateclose', '--mute', true],
];
function drawHist(cv, ch) {
  const f = fit(cv); if (!f) return;
  const [g, w, h] = f, frames = hist[CH[ch].key], c = S[ch];
  const y = db => 4 + (h - 8) * Math.min(1, Math.max(0, db / HIST_FLOOR)), x = i => w * (i + HIST_N - frames.length) / (HIST_N - 1);
  g.font = '10px "Segoe UI"'; g.lineWidth = 1; g.textBaseline = 'middle';
  for (const db of [-20, -40, -60]) {
    g.strokeStyle = '#1c1b1a'; g.beginPath(); g.moveTo(0, y(db)); g.lineTo(w, y(db)); g.stroke();
    g.fillStyle = '#55534f'; g.textAlign = 'left'; g.fillText(db, 4, y(db) - 7);
  }
  // voice detected: thin strip along the bottom
  g.fillStyle = PAL['--ok'] + '88';
  frames.forEach((fr, i) => { if (fr.voice) g.fillRect(x(i), h - 3, w / HIST_N + 1, 3); });

  const trace = (key, stroke, fill) => {
    g.beginPath();
    let any = false;
    frames.forEach((fr, i) => { if (fr[key] != null) { g.lineTo(x(i), y(fr[key])); any = true; } });
    if (!any) return;
    g.strokeStyle = stroke; g.lineWidth = 1.2; g.stroke();
    if (fill) { g.lineTo(w, h); g.lineTo(x(frames.findIndex(fr => fr[key] != null)), h); g.closePath(); g.fillStyle = fill; g.fill(); }
  };
  trace('pre', '#5f5d59', '#8b898526');
  trace('post', CH[ch].color, CH[ch].color + '2e');

  // legend for the two traces (the "before" trace needs the engine)
  g.textAlign = 'left';
  g.fillStyle = CH[ch].color; g.fillText(t('h.post'), 34, 10);
  if (frames.some(fr => fr.pre != null)) { g.fillStyle = '#77746f'; g.fillText(t('h.pre'), 40 + g.measureText(t('h.post')).width, 10); }

  drawThresholds(g, c, w, y);
}

// The level each enabled stage acts at, as a line across the graph (y maps dB to pixels).
// Labels are stacked from the right so close lines stay readable.
function drawThresholds(g, c, w, y) {
  let lx = w - 6;
  g.font = '10px "Segoe UI"'; g.textAlign = 'right'; g.textBaseline = 'middle';
  for (const [stage, field, key, colorVar, dashed] of HIST_LINES) {
    if (!c[stage].on) continue;
    const color = PAL[colorVar];
    const yy = y(c[stage][field]);
    g.strokeStyle = color; g.lineWidth = 1; g.setLineDash(dashed ? [5, 4] : []);
    g.beginPath(); g.moveTo(0, yy); g.lineTo(w, yy); g.stroke(); g.setLineDash([]);
    const text = t(key), tw = g.measureText(text).width;
    g.fillStyle = '#0a0a0a'; g.fillRect(lx - tw - 4, yy - 7, tw + 8, 14);
    g.fillStyle = color; g.fillText(text, lx, yy);
    lx -= tw + 16;
  }
}

/* ---------- EQ ---------- */
// Combined magnitude (dB) of the peaking filters at frequency f — same RBJ biquads the engine uses.
function eqResponse(gains, f) {
  const fs = 48000, w = 2 * Math.PI * f / fs, cw = Math.cos(w), c2 = Math.cos(2 * w);
  let db = 0;
  FREQS.forEach((fc, i) => {
    const gain = gains[i];
    if (!gain) return;
    const A = 10 ** (gain / 40), w0 = 2 * Math.PI * fc / fs, al = Math.sin(w0) / (2 * Q), c0 = Math.cos(w0);
    const b0 = 1 + al * A, b1 = -2 * c0, b2 = 1 - al * A, a0 = 1 + al / A, a1 = b1, a2 = 1 - al / A;
    const num = b0 * b0 + b1 * b1 + b2 * b2 + 2 * (b0 * b1 + b1 * b2) * cw + 2 * b0 * b2 * c2;
    const den = a0 * a0 + a1 * a1 + a2 * a2 + 2 * (a0 * a1 + a1 * a2) * cw + 2 * a0 * a2 * c2;
    db += 10 * Math.log10(num / den);
  });
  return db;
}

function drawEq() {
  const f = fit($('#eq-curve')); if (!f || !S) return;
  const [g, w, h] = f, RANGE = 15;
  const x = hz => w * Math.log10(hz / 20) / 3, y = db => h / 2 - db * (h / 2 - 10) / RANGE;
  g.lineWidth = 1; g.font = '10px "Segoe UI"'; g.fillStyle = '#55534f';
  g.strokeStyle = '#1c1b1a';
  for (const hz of FREQS) { g.beginPath(); g.moveTo(x(hz), 0); g.lineTo(x(hz), h); g.stroke(); }
  for (const db of [-12, -6, 0, 6, 12]) {
    g.strokeStyle = db ? '#1c1b1a' : '#3a3836';
    g.beginPath(); g.moveTo(0, y(db)); g.lineTo(w, y(db)); g.stroke();
    g.fillText((db > 0 ? '+' : '') + db, 4, y(db) - 4);
  }
  drawSpectra(g, editCh, w, h, false);
  g.textBaseline = 'alphabetic';

  const c = S[editCh];
  g.beginPath();
  for (let i = 0; i <= 240; i++) {
    const hz = 20 * 1000 ** (i / 240);
    g.lineTo(x(hz), y(c.eqOn ? eqResponse(c.eq, hz) : 0));
  }
  g.strokeStyle = c.eqOn ? CH[editCh].color : '#55534f'; g.lineWidth = 1.6; g.stroke();
}

/* ---------- live metering ---------- */
function onMeter(msg) {
  const now = performance.now();
  for (const ch of Object.keys(CH)) {
    const k = CH[ch].key, d = msg.dyn?.[ch === 'output' ? 0 : 1], col = $(`.col[data-ch=${ch}]`), scope = $(`.scope[data-ch=${ch}]`);
    let m = msg[k];
    // While the mic is monitored inside the engine, what the device plays also contains the mic.
    // The output's own level is then what the engine reports just before the mic is mixed in
    // (RMS: the input RMS moved by the gain the chain applied).
    if (ch === 'output' && mon.on && mon.mode === 'engine' && d?.live)
      m = { ...m, peak: d.outPeak, rms: Math.max(-140, d.inRms + d.outPeak - d.inPeak) };
    live[k] = m;
    hold[k] = Math.max(m.peak, hold[k] - 1.2);
    if (m.peak >= CLIP_DB) {
      if (now > clipUntil[k]) $('#clip-' + k).textContent = ++clips[k];
      clipUntil[k] = now + 900;
      $('#clip-' + k).classList.add('hot');
    }
    const clip = now < clipUntil[k];
    col.classList.toggle('clip', clip);
    scope.classList.toggle('clip', clip);

    const pct = db => 100 * Math.min(1, Math.max(0, (db - FLOOR_DB) / -FLOOR_DB)) + '%';
    $('.pk', col).style.width = pct(hold[k]);
    $('.rm', col).style.width = pct(m.rms);
    $('.pkv', col).textContent = dbText(m.peak);
    $('.rmv', col).textContent = dbText(m.rms);
    $('.g-lvl', col).setAttribute('d', arc(R + 12, A0, angLevel(hold[k])));

    const h = hist[k];
    h.push({ post: m.peak, pre: d?.live ? d.inPeak : null, voice: !!(d?.live && d.voice) });
    if (h.length > HIST_N) h.shift();
    (S[ch].view === 'spec' ? drawSpec : drawHist)($('.hist', scope), ch);
  }
  if ($('#p-eq').classList.contains('on')) drawEq();
  const strip = $('.page.on .mon');
  if (strip) {
    const m = live[CH[editCh].key];
    // from inside the engine when it runs there: the output then shows without the monitored mic
    drawWave($('.mwave', strip), taps?.[editCh === 'output' ? 0 : 1]?.[1].wave ?? m.wave, CH[editCh].color);
    $('.pkv', strip).textContent = dbText(m.peak);
  }

  const wasLive = dynLive?.some(d => d.live), isLive = msg.dyn?.some(d => d.live);
  dynLive = msg.dyn;
  taps = msg.taps;
  $('.vdot').classList.toggle('on', !!(dynLive?.[1].live && dynLive[1].voice));
  if (wasLive !== isLive) renderEngine();
  if ($('#p-dyn').classList.contains('on')) drawDyn();
}

/* ---------- wiring ---------- */
function init(msg) {
  ({ state: S, devices: D, engine: E, defaults: DEF, sponsors: SPONSORS, update: UPD, freqs: FREQS, q: Q } = msg);
  $('#bands').innerHTML = FREQS.map((f, i) =>
    `<label class="band"><em></em><input type="range" min="-12" max="12" step="0.5" data-i="${i}">` +
    `<span>${f >= 1000 ? f / 1000 + 'k' : f}</span></label>`).join('');
  setLang(S.lang || (navigator.languages || [navigator.language]).map(matchLang).find(Boolean) || 'en');
  setTheme(themeOf(S));
  render();
  if (!S.setupDone && $('#setup').hidden) showSetup(0);
  if (setupWait && !E.busy) { setupWait = false; if (!E.error) showSetup(4); }
}

// (Re)builds everything that carries text. Safe to call again when the language changes.
let builtLang = null;
function setLang(lang) {
  LANG = I18N[lang] ? lang : 'en';
  if (builtLang === LANG) return;
  if (!builtLang) { // once: the language lists, each language under its own name
    const have = Object.entries(LANGS).filter(([c]) => I18N[c]);
    $('#lang').innerHTML = have.map(([c, n]) => `<option value="${c}">${n}</option>`).join('');
    $('#setup .langs').innerHTML = have.map(([c, n]) => `<button class="ghost lang" data-lang="${c}">${n}</button>`).join('');
    const cards = THEMES.map(id =>
      `<button class="tcard" role="radio" data-theme="${id}">` +
      `<svg viewBox="0 0 120 64" aria-hidden="true"><rect class="tbg" x="0.5" y="0.5" width="119" height="63"/>` +
      `<path class="tg" d="M14 46 A20 20 0 1 1 50 46"/><path class="ta" d="M14 46 A20 20 0 0 1 42 19.96"/>` +
      `<path class="tb" d="M64 16 H110"/><path class="ti" d="M64 48 L72 34 L80 42 L88 26 L96 38 L104 30 L110 36"/></svg>` +
      `<span data-t="theme.${id}"></span></button>`).join('');
    $$('.tcards').forEach(el => el.innerHTML = cards); // Settings and the first-run setup
  }
  builtLang = LANG;
  document.documentElement.lang = LANG;
  $$('[data-t]').forEach(el => el.textContent = t(el.dataset.t));
  $$('.col').forEach(buildColumn);
  $$('.mon').forEach(buildMonitor);
  buildDyn();
}

/* ---------- updates (Settings > 정보) ---------- */
// The host checks and installs; this only shows where that is. Hidden entirely while the
// build has no update address.
function renderUpdate() {
  const u = UPD;
  if (!u || !S) return;
  $('#upd-ver').textContent = t('upd.ver').replace('{v}', u.current);
  for (const id of ['#upd-status', '#upd-check', '#upd-auto-row']) $(id).hidden = !u.configured;
  $('#upd-auto').checked = S.updateCheck !== false;
  const downloading = u.busy && u.progress >= 0;
  const st = $('#upd-status');
  st.textContent = downloading ? t('upd.getting').replace('{p}', Math.round(u.progress * 100))
    : u.busy ? t('upd.checking')
    : u.error === 'check' ? t('upd.err.check')
    : u.error ? t('upd.err.get')
    : u.available ? t('upd.new').replace('{v}', u.available)
    : u.upToDate ? t('upd.latest') : '';
  st.className = u.error ? 'bad' : u.available ? 'acc' : '';
  st.title = u.error && u.error !== 'check' ? u.error : '';
  $('#upd-check').disabled = u.busy;
  $('#upd-install').hidden = !u.available || downloading;
  $('#upd-install').disabled = u.busy;
  $('#upd-notes').hidden = !u.available || !u.notes;
  $('#upd-notes').textContent = u.notes || '';
}

/* ---------- donate: pick a channel ---------- */
function openDonate() {
  const gh = $('.dpick[data-via=github]');
  gh.disabled = !SPONSORS;
  $('small', gh).textContent = t(SPONSORS ? 'don.gh.text' : 'don.soon');
  $('#donate-pick').hidden = false;
}

/* ---------- open-source licences (Settings > 정보) ---------- */
// Texts live in ui/licenses/ (gpl-3.0 and gpl-2.0 are linked in from the repo by the csproj).
const LIC = [
  { name: 'Overgain', what: 'GPL-3.0', file: 'gpl-3.0.txt' },
  { name: 'Equalizer APO 1.4.2', what: 'GPL-2.0-or-later', file: 'gpl-2.0.txt' },
  { name: 'eapo-devices', what: 'GPL-2.0-or-later', file: 'gpl-2.0.txt' },
  { name: 'FFTW 3', what: 'GPL-2.0-or-later', file: 'gpl-2.0.txt' },
  { name: 'libsndfile', what: 'LGPL-2.1-or-later', file: 'lgpl-2.1.txt' },
  { name: 'NAudio 2.2.1', what: 'MIT', file: 'naudio.txt' },
  { name: 'Microsoft WebView2 SDK', what: 'BSD-3-Clause', file: 'webview2.txt' },
  { name: '.NET runtime', what: 'MIT', file: 'dotnet.txt' },
];
function openLicenses() {
  $('#lic-list').innerHTML = LIC.map((l, i) => `<li><button data-i="${i}"><b>${l.name}</b><small>${l.what}</small></button></li>`).join('');
  $('#licenses').hidden = false;
  showLicense(0);
}
async function showLicense(i) {
  $$('#lic-list button').forEach(b => b.classList.toggle('on', +b.dataset.i === i));
  const pre = $('#lic-text');
  pre.textContent = '';
  pre.scrollTop = 0;
  try { pre.textContent = await (await fetch('licenses/' + LIC[i].file)).text(); }
  catch { pre.textContent = LIC[i].what; }
}

/* ---------- first-run setup ---------- */
// Steps: 0 language, 1 theme, 2 devices, 3 engine, 4 shortcut + start with Windows, 5 done.
const SETUP_LAST = 5;
let setupStep = 0, setupWait = false; // setupWait: an install started from the wizard is still running
function showSetup(step) {
  setupStep = step;
  $('#setup').hidden = false;
  renderSetup();
}
function renderSetup() {
  const el = $('#setup');
  if (el.hidden) return;
  const need = engineNeed(), engineStep = setupStep === 3, busy = !!E.busy;
  $$('section', el).forEach(s => s.classList.toggle('on', +s.dataset.step === setupStep));
  $$('.steps i', el).forEach((d, i) => d.classList.toggle('on', i <= setupStep));
  $$('.lang', el).forEach(b => b.classList.toggle('on', b.dataset.lang === LANG));
  const status = $('#setup-status');
  status.classList.toggle('bad', !busy && !!E.error);
  status.textContent = busy ? t('setup.eng.busy') : E.error ? errText()
    : need === 'install' ? t('setup.eng.need') : need === 'connect' ? t('setup.eng.connect')
    : E.installed ? t('setup.eng.ok') : t('eng.nobundle');
  $('#setup-done').textContent = t(E.installed && !need ? 'setup.done.ok' : 'setup.done.skip');
  $('#setup-back').hidden = setupStep === 0 || setupStep === SETUP_LAST;
  $('#setup-skip').hidden = !(engineStep && need);
  const next = $('#setup-next');
  next.textContent = t(setupStep === SETUP_LAST ? 'setup.start' : !engineStep || !need ? 'setup.next'
    : need === 'install' ? 'setup.install' : 'setup.connect');
  $$('.wbtns button', el).forEach(b => b.disabled = busy);
}
$('#setup').addEventListener('click', e => {
  const el = e.target;
  if (el.classList.contains('lang')) { S.lang = el.dataset.lang; setLang(S.lang); commit(); }
  else if (el.id === 'setup-back') showSetup(setupStep - 1);
  else if (el.id === 'setup-skip') showSetup(4);
  else if (el.id === 'setup-next') {
    if (setupStep === SETUP_LAST) { S.setupDone = true; $('#setup').hidden = true; commit(); }
    else if (setupStep === 4) {
      if ($('#setup-shortcut').checked) send({ type: 'shortcut' });
      if ($('#setup-reset').checked) {
        // Sound settings back to the recommended ones; which devices, language etc. stay as chosen.
        for (const ch of Object.keys(CH)) S[ch] = { ...structuredClone(DEF[ch]), deviceId: S[ch].deviceId, view: S[ch].view };
        commit();
      }
      showSetup(5);
    }
    else if (setupStep === 3 && engineNeed()) { setupWait = true; send({ type: 'engineSetup', action: 'install' }); }
    else showSetup(setupStep + 1);
  }
});

// Plays the logo sequence and the panel's entrance behind it (see the timeline in app.css).
function greet(pace) {
  const s = $('#splash'), app = $('.app');
  document.documentElement.style.setProperty('--k', pace);
  s.classList.remove('play', 'cover'); app.classList.remove('enter');
  void s.offsetWidth;
  s.classList.add('play'); app.classList.add('enter');
}

host?.addEventListener('message', e => {
  const m = e.data;
  if (m.type === 'meter') { if (S) onMeter(m); }
  else if (m.type === 'init') init(m);
  else if (m.type === 'engine') { E = m.engine; render(); }
  else if (m.type === 'monitor') { mon = m; renderMonitor(); }
  // Going to the tray leaves the logo up, so the window comes back logo-first and then reveals the panel.
  else if (m.type === 'hidden') { const s = $('#splash'); s.classList.remove('play'); s.classList.add('cover'); }
  else if (m.type === 'update') { UPD = m.update; renderUpdate(); }
  else if (m.type === 'donate') openDonate(); // tray menu > 후원하기
  else if (m.type === 'shown') greet(0.72); // already running: a quicker hello
  else if (m.type === 'state') { S = m.state; render(); } // changed from the tray menu
  else if (m.type === 'error') { window.lastError = m.message; console.error(m.message); }
});

const clampBoost = v => Math.min(BOOST.max, Math.max(BOOST.min, Math.round(v * 2) / 2));

// On the column, not the gauge: the gauge is rebuilt when the language changes.
$$('.col').forEach(col => {
  const ch = col.dataset.ch;
  col.addEventListener('wheel', e => {
    if (!e.target.closest('.gauge')) return;
    e.preventDefault();
    S[ch].boostDb = clampBoost(S[ch].boostDb + (e.deltaY < 0 ? 0.5 : -0.5));
    commit();
  }, { passive: false });
  col.addEventListener('dblclick', e => { if (e.target.closest('.gauge')) { S[ch].boostDb = 0; commit(); } });
});

// The accent bar in the rail slides to the selected page.
function moveNavInd() {
  const b = $('.nav.on'), ind = $('.navind');
  ind.style.height = b.offsetHeight - 22 + 'px';
  ind.style.transform = `translateY(${b.offsetTop + 10}px)`;
}
moveNavInd();
$$('.nav').forEach(b => b.addEventListener('click', () => {
  // EQ and dynamics share their header and device strip: between those two only the rest moves.
  const shared = ['eq', 'dyn'], from = $('.page.on').id.slice(2);
  $('main').classList.toggle('soft', shared.includes(from) && shared.includes(b.dataset.page));
  $$('.nav').forEach(n => n.classList.toggle('on', n === b));
  moveNavInd();
  $$('.page').forEach(p => p.classList.toggle('on', p.id === 'p-' + b.dataset.page));
  if (S) drawEq();
}));

$$('.tab').forEach(t => t.addEventListener('click', () => { editCh = t.dataset.ch; renderShared(); renderEq(); renderDyn(); }));

// Shared controls are delegated because the same control appears on several pages.
document.addEventListener('input', e => {
  const el = e.target, ch = chOf(el);
  if (el.classList.contains('boost')) S[ch].boostDb = +el.value;
  else if (el.id === 'monlevel') S.monitorDb = +el.value;
  else if (el.classList.contains('qval')) {
    const key = el.dataset.key, stage = S[ch][key], gap = key === 'gate' ? stage.open - stage.close : 0;
    stage[QVAL[key][0]] = +el.value;
    // Gate: one "sensitivity" knob - the close threshold follows the same distance below.
    if (key === 'gate') stage.close = Math.max(THR_FLOOR, stage.open - gap);
  }
  else return;
  commit();
});
document.addEventListener('click', e => {
  const card = e.target.closest('.tcard');
  if (!card) return;
  S.theme = card.dataset.theme; setTheme(S.theme); commit();
});
document.addEventListener('change', e => {
  if (e.target.classList.contains('autosel')) { S.autostart = e.target.value; commit(); return; }
  if (e.target.id === 'upd-auto') { S.updateCheck = e.target.checked; commit(); return; }
  if (e.target.id === 'lang') { S.lang = e.target.value; setLang(S.lang); commit(); return; }
  if (e.target.id === 'mondev') { S.monitorDeviceId = e.target.value || null; commit(); return; }
  if (!e.target.classList.contains('devsel')) return;
  S[chOf(e.target)].deviceId = e.target.value || null;
  commit();
});
let tone = 'off';
document.addEventListener('click', e => {
  const el = e.target;
  if (el.classList.contains('qsw')) {
    const c = S[chOf(el)][el.dataset.key];
    c.on = !c.on;
    commit();
  } else if (el.classList.contains('tone')) {
    tone = tone === el.dataset.kind ? 'off' : el.dataset.kind; // pressing the playing one again stops it
    send({ type: 'tone', kind: tone });
    $$('.tone').forEach(b => b.classList.toggle('on', b.dataset.kind === tone));
  } else if (el.classList.contains('sndpanel')) send({ type: 'soundPanel', tab: +el.dataset.tab });
  else if (el.id === 'monitor') send({ type: 'monitor', on: !mon.on });
  else if (el.classList.contains('vw')) { S[chOf(el)].view = el.dataset.view; commit(); }
  else if (el.classList.contains('engine-act')) send({ type: 'engineSetup', action: el.dataset.action });
  else if (el.id === 'rerun') showSetup(0);
  else if (el.classList.contains('retry')) send({ type: 'engineSetup', action: 'install' }); // attach the engine to this device
  else if (el.closest('#donate') || el.id === 'support') openDonate();
  else if (el.closest('.dpick')) { const b = el.closest('.dpick'); if (!b.disabled) { send({ type: 'support', via: b.dataset.via }); $('#donate-pick').hidden = true; } }
  else if (el.id === 'donate-close' || el.id === 'donate-pick') $('#donate-pick').hidden = true;
  else if (el.classList.contains('fault') || el.id === 'engine') goSettings();
  else if (el.id === 'upd-check') send({ type: 'updateCheck' });
  else if (el.id === 'upd-install') send({ type: 'updateInstall' });
  else if (el.id === 'licenses-open') openLicenses();
  else if (el.id === 'licenses-close' || el.id === 'licenses') $('#licenses').hidden = true;
  else if (el.closest('#lic-list button')) showLicense(+el.closest('button').dataset.i);
});

// One floating box for every [data-tipk]; placed under the element and kept inside the window.
const tipbox = $('#tipbox');
document.addEventListener('mouseover', e => {
  const el = e.target.closest?.('[data-tipk]');
  if (!el) { tipbox.style.display = 'none'; return; }
  tipbox.textContent = t('tip.' + el.dataset.tipk);
  tipbox.style.display = 'block';
  const r = el.getBoundingClientRect(), b = tipbox.getBoundingClientRect();
  const below = r.bottom + 8 + b.height <= innerHeight;
  tipbox.style.left = Math.max(8, Math.min(r.left, innerWidth - b.width - 8)) + 'px';
  tipbox.style.top = (below ? r.bottom + 8 : r.top - b.height - 8) + 'px';
});
$('#dyn').addEventListener('input', e => {
  const key = e.target.closest('.panel').dataset.key, k = e.target.dataset.k, c = S[editCh][key];
  c[k] = +e.target.value;
  // The gate must close at or below the level it opens at.
  if (key === 'gate' && c.close > c.open) { if (k === 'open') c.close = c.open; else c.open = c.close; }
  commit();
});
$('#dyn').addEventListener('click', e => {
  if (!e.target.classList.contains('sw')) return;
  const c = S[editCh][e.target.closest('.panel').dataset.key];
  c.on = !c.on;
  commit();
});
$('#bands').addEventListener('input', e => { S[editCh].eq[+e.target.dataset.i] = +e.target.value; commit(); });
$('#eq-on').addEventListener('click', () => { S[editCh].eqOn = !S[editCh].eqOn; commit(); });
// Dynamics of the edited side back to the recommended values (and on/off states).
$('#dyn-reset').addEventListener('click', () => {
  for (const { key } of DYN) S[editCh][key] = { ...DEF[editCh][key] };
  commit();
});
$('#eq-reset').addEventListener('click', () => { S[editCh].eq = FREQS.map(() => 0); commit(); });
$('#master').addEventListener('click', () => { S.enabled = !S.enabled; commit(); });
$('#refresh').addEventListener('click', () => send({ type: 'refresh' }));
window.addEventListener('resize', () => S && drawEq());

send({ type: 'ready' });
