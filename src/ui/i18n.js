'use strict';

// Every user-visible string of the UI, per language: lang/<code>.js adds I18N[code] = { key: text }.
// Static HTML picks them up through data-t="key"; script-built markup calls t(key).
// "tip.*" are the (i) explanations; dynamics rows use "tip.<panel>.<row>".
// Copy style: lead with what it does or when to touch it, one or two short sentences, no restating the label.
// English is the source and the fallback for a key a language lacks. The host's own strings
// (tray, installer) live in /lang/<code>.json with the same codes.
const LANGS = {
  en: 'English', ko: '한국어', ja: '日本語', 'zh-CN': '简体中文', 'zh-TW': '繁體中文', es: 'Español',
  fr: 'Français', de: 'Deutsch', 'pt-BR': 'Português (Brasil)', ru: 'Русский', it: 'Italiano', tr: 'Türkçe',
};
const I18N = {};

let LANG = 'en';
const t = (key, ...args) => (I18N[LANG][key] ?? I18N.en[key] ?? key).replace(/\{(\d)\}/g, (_, i) => args[i]);

// The language for a locale tag such as "pt-PT" or "zh-Hant-TW"; null when there is none.
function matchLang(tag) {
  if (!tag) return null;
  const l = tag.toLowerCase();
  if (l.startsWith('zh')) return /hant|tw|hk|mo/.test(l) ? 'zh-TW' : 'zh-CN';
  if (l.startsWith('pt')) return 'pt-BR';
  return Object.keys(LANGS).find(c => c.toLowerCase() === l) ?? Object.keys(LANGS).find(c => c === l.split('-')[0]) ?? null;
}
