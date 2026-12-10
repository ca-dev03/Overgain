// Overgain site. No build step: plain HTML, CSS and this file.

// GitHub repository as "owner/name". While empty, download and GitHub links show as "coming soon".
const REPO = 'ca-dev03/Overgain';

/* ---------- links ---------- */
const LINKS = REPO && {
  download: `https://github.com/${REPO}/releases/latest/download/OvergainSetup.exe`,
  repo: `https://github.com/${REPO}`,
};
for (const a of document.querySelectorAll('[data-link]')) {
  if (LINKS) { a.href = LINKS[a.dataset.link]; continue; }
  a.classList.add('soon'); // "coming soon" is added by CSS from data-soon (set with the language)
  a.setAttribute('aria-disabled', 'true');
  a.removeAttribute('href');
}
// Version shown next to the download: the latest release, so it follows new releases by itself
// (the number written in index.html is only the fallback if GitHub can't be reached).
if (REPO) fetch(`https://api.github.com/repos/${REPO}/releases/latest`)
  .then(r => r.ok ? r.json() : null)
  .then(r => { if (r?.tag_name) for (const el of document.querySelectorAll('[data-version]')) el.textContent = r.tag_name; })
  .catch(() => { });

/* ---------- language ---------- */
// Order of preference: ?lang=, the last choice, the browser's languages, English.
let T = SITE.en;
const t = key => T[key] ?? SITE.en[key] ?? key;
function matchLang(tag) {
  if (!tag) return null;
  const l = tag.toLowerCase();
  if (l.startsWith('zh')) return /hant|tw|hk|mo/.test(l) ? 'zh-TW' : 'zh-CN';
  if (l.startsWith('pt')) return 'pt-BR';
  return Object.keys(LANGS).find(c => c.toLowerCase() === l) ?? Object.keys(LANGS).find(c => c === l.split('-')[0]) ?? null;
}
function setLang(code, remember) {
  if (!SITE[code]) code = 'en';
  T = SITE[code];
  document.documentElement.lang = code;
  for (const el of document.querySelectorAll('.soon, .soon .go')) el.dataset.soon = t('soon');
  for (const el of document.querySelectorAll('[data-t]')) el.innerHTML = t(el.dataset.t);
  for (const el of document.querySelectorAll('[data-t-alt]')) el.alt = t(el.dataset.tAlt);
  for (const el of document.querySelectorAll('[data-t-aria]')) el.setAttribute('aria-label', t(el.dataset.tAria));
  document.title = t('title');
  document.querySelector('meta[name=description]').content = t('desc');
  document.getElementById('lang').value = code;
  if (remember) try { localStorage.setItem('lang', code); } catch { }
  if (typeof scene === 'function' && sceneReady) scene();
}
let sceneReady = false;

/* ---------- theme: the app's palettes (style.css), remembered like the language ---------- */
const THEMES = ['sky', 'ember', 'lavender', 'mono'];
const themeBtn = document.getElementById('theme');
function setTheme(id, remember) {
  if (!THEMES.includes(id)) id = THEMES[0];
  document.documentElement.dataset.theme = id;
  if (remember) try { localStorage.setItem('theme', id); } catch { }
}
themeBtn.addEventListener('click', () =>
  setTheme(THEMES[(THEMES.indexOf(document.documentElement.dataset.theme) + 1) % THEMES.length], true));
let savedTheme = null;
try { savedTheme = localStorage.getItem('theme'); } catch { }
setTheme(savedTheme, false);
const picker = document.getElementById('lang');
picker.innerHTML = Object.entries(LANGS).filter(([c]) => SITE[c]).map(([c, n]) => `<option value="${c}">${n}</option>`).join('');
picker.addEventListener('change', () => setLang(picker.value, true));
let saved = null;
try { saved = localStorage.getItem('lang'); } catch { }
setLang(matchLang(new URLSearchParams(location.search).get('lang')) ?? matchLang(saved)
  ?? (navigator.languages || [navigator.language]).map(matchLang).find(Boolean) ?? 'en', false);

/* ---------- hero: scroll position drives the scene ---------- */
// The track is several screens tall and its stage sticks to the viewport, so scrolling
// plays the scene (0..1) instead of moving the page; at 1 the stage lets go.
const track = document.querySelector('.track'), stage = track.querySelector('.stage');
const pct = document.getElementById('pct'), db = document.getElementById('db'), say = document.getElementById('say');
const still = matchMedia('(prefers-reduced-motion: reduce)');
const LIMIT = 0.25, MAX = 800; // where 100% sits on the bar; how far the boost goes (+30 dB, the app's maximum)

const clamp = v => Math.min(1, Math.max(0, v));
const span = (p, a, b) => clamp((p - a) / (b - a));
const ease = t => t * t * (3 - 2 * t);

function scene() {
  const room = track.offsetHeight - innerHeight;
  const p = still.matches || room <= 0 ? 1 : clamp((scrollY - track.offsetTop) / room);
  const out = ease(span(p, 0.02, 0.16));     // intro text leaves
  const fill = ease(span(p, 0.10, 0.36));    // 38% -> 100%
  const over = ease(span(p, 0.44, 0.70));    // 100% -> 800%
  const shot = ease(span(p, 0.74, 0.98));    // screenshot takes the stage
  const value = over > 0 ? 100 + over * (MAX - 100) : 38 + fill * 62;

  stage.style.setProperty('--out', out);
  stage.style.setProperty('--shot', shot);
  stage.style.setProperty('--fill', (Math.min(value, 100) / 100 * LIMIT).toFixed(4));
  stage.style.setProperty('--over', (over * (1 - LIMIT)).toFixed(4));
  stage.classList.toggle('past', over > 0);
  stage.classList.toggle('atlimit', fill >= 1 && over === 0);
  pct.textContent = Math.round(value);
  const gain = 10 * Math.log2(value / 100); // loudness as heard: twice as loud per +10 dB, as in the app
  db.textContent = (gain > 0.05 ? '+' : gain < -0.05 ? '−' : '') + Math.abs(gain).toFixed(1) + ' dB';
  say.textContent = t(over > 0 ? 'say.boost' : fill >= 1 ? 'say.max' : 'say.vol');
}

addEventListener('scroll', scene, { passive: true });
addEventListener('resize', scene);
still.addEventListener('change', scene);
sceneReady = true;
scene();

/* ---------- sections ease in as they arrive ---------- */
const seen = new IntersectionObserver(es => {
  for (const e of es) if (e.isIntersecting) { e.target.classList.add('in'); seen.unobserve(e.target); }
}, { rootMargin: '0px 0px -12% 0px' });
document.querySelectorAll('.sechead, .chapter, .facts dl > div, .chain li, .card, .qa details, .final > *').forEach(el => {
  el.classList.add('rise');
  seen.observe(el);
});

/* ---------- header gets a hairline once the page has moved ---------- */
const bar = document.querySelector('.top');
const mark = () => bar.classList.toggle('moved', scrollY > 8);
addEventListener('scroll', mark, { passive: true });
mark();
