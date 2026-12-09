// Languages of the site: code -> its own name. Each lang/<code>.js adds SITE[code] = { key: text }.
// Keys are the data-t / data-t-alt / data-t-aria attributes in index.html plus a few used by main.js.
const LANGS = {
  en: 'English', ko: '한국어', ja: '日本語', 'zh-CN': '简体中文', 'zh-TW': '繁體中文', es: 'Español',
  fr: 'Français', de: 'Deutsch', 'pt-BR': 'Português (Brasil)', ru: 'Русский', it: 'Italiano', tr: 'Türkçe',
};
const SITE = {};
