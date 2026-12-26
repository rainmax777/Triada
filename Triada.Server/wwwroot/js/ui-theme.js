/* Вид интерфейса: значок приложения, цветовая тема и свои цвета.
   Настройки хранятся в профиле пользователя (users.ui_prefs), поэтому у каждого они свои. */

export const UI_ICONS = [
  { id: 'triada', label: 'Триада' },
  { id: 'star', label: 'Звезда' },
  { id: 'note', label: 'Ритм' },
  { id: 'flame', label: 'Пламя' },
  { id: 'bolt', label: 'Молния' },
  { id: 'moon', label: 'Луна' },
  { id: 'emblem', label: 'Эмблема' }
];

/* bg и accent — цвета темы; у «custom» своих цветов нет, берутся выбранные пользователем. */
export const UI_THEMES = [
  { id: 'mono', label: 'Чёрно-белая', bg: '#0b0b0b', accent: '#f2f2f2' },
  { id: 'triada', label: 'Триада', bg: '#0a0a0d', accent: '#ff4b2b' },
  { id: 'ocean', label: 'Океан', bg: '#07111d', accent: '#38bdf8' },
  { id: 'forest', label: 'Лес', bg: '#08130d', accent: '#34d399' },
  { id: 'sunset', label: 'Закат', bg: '#160a16', accent: '#e879f9' },
  { id: 'gold', label: 'Золото', bg: '#100d08', accent: '#f5b83d' },
  { id: 'light', label: 'Светлая', bg: '#f2f2f5', accent: '#e0411f' },
  { id: 'custom', label: 'Свои цвета' }
];

/* Дополнительные цвета: статусы, значки и подсветки. */
export const UI_EXTRA_COLORS = [
  { id: 'gold', label: 'Золотой', value: '#ffc44b' },
  { id: 'violet', label: 'Фиолетовый', value: '#c86bff' },
  { id: 'sky', label: 'Голубой', value: '#4bd7ff' },
  { id: 'good', label: 'Успех', value: '#46d18b' },
  { id: 'bad', label: 'Ошибка', value: '#ff5d5d' },
  { id: 'warn', label: 'Предупреждение', value: '#ffb020' }
];
export const UI_EXTRA_DEFAULTS = Object.fromEntries(UI_EXTRA_COLORS.map((c) => [c.id, c.value]));

const ICON_IDS = UI_ICONS.map((x) => x.id);
const THEME_IDS = UI_THEMES.map((x) => x.id);
const HEX = /^#[0-9a-f]{6}$/i;
const hexOr = (value, fallback) => (HEX.test(String(value || '')) ? String(value).toLowerCase() : fallback);
const DEFAULT_ICON = 'emblem';
const DEFAULT_THEME = 'mono';
const defaultPreset = UI_THEMES.find((t) => t.id === DEFAULT_THEME);
const DEFAULT_ACCENT = defaultPreset.accent;
const DEFAULT_BG = defaultPreset.bg;

export function normalizePrefs(raw) {
  let p = raw;
  if (typeof p === 'string') {
    try { p = p.trim() ? JSON.parse(p) : {}; } catch { p = {}; }
  }
  if (!p || typeof p !== 'object') p = {};
  const icon = ICON_IDS.includes(p.icon) ? p.icon : DEFAULT_ICON;
  const theme = THEME_IDS.includes(p.theme) ? p.theme : DEFAULT_THEME;
  const preset = UI_THEMES.find((t) => t.id === theme);
  const own = theme === 'custom' || !preset?.bg;
  const extra = own
    ? Object.fromEntries(UI_EXTRA_COLORS.map((c) => [c.id, hexOr(p[c.id], c.value)]))
    : UI_EXTRA_DEFAULTS;
  return {
    icon,
    theme,
    accent: own ? hexOr(p.accent, DEFAULT_ACCENT) : preset.accent,
    bg: own ? hexOr(p.bg, DEFAULT_BG) : preset.bg,
    ...extra
  };
}

/* ---------- цвета ---------- */
const hexToRgb = (hex) => {
  const v = hex.replace('#', '');
  return [parseInt(v.slice(0, 2), 16), parseInt(v.slice(2, 4), 16), parseInt(v.slice(4, 6), 16)];
};
const toHex = (rgb) => '#' + rgb.map((x) => Math.max(0, Math.min(255, Math.round(x))).toString(16).padStart(2, '0')).join('');
const mix = (a, b, t) => a.map((x, i) => x * (1 - t) + b[i] * t);
const rgba = (rgb, a) => `rgba(${rgb.map((x) => Math.round(x)).join(', ')}, ${a})`;
const lum = ([r, g, b]) => (0.299 * r + 0.587 * g + 0.114 * b) / 255;
/* Относительная яркость по WCAG: по ней выбираем цвет текста на акценте. */
const relLum = ([r, g, b]) => {
  const f = (v) => { v /= 255; return v <= 0.03928 ? v / 12.92 : ((v + 0.055) / 1.055) ** 2.4; };
  return 0.2126 * f(r) + 0.7152 * f(g) + 0.0722 * f(b);
};
const isGray = (hex) => { const [r, g, b] = hexToRgb(hex); return r === g && g === b; };

/* Все цвета интерфейса собираются из фона, акцента и дополнительных цветов. */
export function buildPalette(bgHex, accentHex, extra = null) {
  const bg = hexToRgb(bgHex);
  const accent = hexToRgb(accentHex);
  const white = [255, 255, 255];
  const black = [0, 0, 0];
  const dark = lum(bg) < 0.5;
  // Белый текст на акценте оставляем, только если контраст не ниже 3:1; иначе тёмный.
  const whiteContrast = (relLum(white) + 0.05) / (relLum(accent) + 0.05);
  const lightText = (c, t) => toHex(dark ? mix(c, white, t) : mix(c, black, t));
  // Цвет каждой группы: основной цвет и его оттенки (подложки, рамки, текст).
  const extraVars = {};
  const addExtra = (name, softs, texts) => {
    const v = String(extra?.[name] || '');
    const rgb = hexToRgb(HEX.test(v) ? v : UI_EXTRA_DEFAULTS[name]);
    extraVars[`--${name}`] = toHex(rgb);
    for (const [key, alpha] of Object.entries(softs)) extraVars[`--${key}`] = rgba(rgb, alpha);
    for (const [key, t] of Object.entries(texts)) extraVars[`--${key}`] = lightText(rgb, t);
  };
  addExtra('gold', { 'gold-line': 0.07 }, {});
  addExtra('violet', { 'violet-soft': 0.14, 'violet-soft-2': 0.16 }, { 'violet-text': 0.35 });
  addExtra('sky', { 'info-soft': 0.12, 'info-soft-2': 0.18 }, { 'info-text': 0.42, 'info-text-2': 0.52 });
  addExtra('good',
    { 'good-soft': 0.12, 'good-soft-2': 0.22, 'good-border': 0.38, 'good-border-2': 0.35, 'good-bg': 0.07 },
    { 'good-text': 0.38, 'good-text-2': 0.5 });
  addExtra('bad',
    { 'bad-soft': 0.12, 'bad-soft-2': 0.22, 'bad-border': 0.4, 'bad-border-2': 0.35, 'bad-bg': 0.07, 'bad-strong': 0.6 },
    { 'bad-text': 0.38, 'bad-text-2': 0.48, 'bad-text-3': 0.58 });
  addExtra('warn',
    { 'warn-soft': 0.14, 'warn-soft-2': 0.22, 'warn-border': 0.3, 'warn-bg': 0.07, 'warn-bg-2': 0.08 },
    { 'warn-text': 0.4, 'warn-text-2': 0.55, 'warn-text-3': 0.45 });
  // чёрно-белая тема: все статусы и значки тоже без цвета.
  // Свои цвета статусов, выбранные пользователем, не трогаем.
  const ownExtra = UI_EXTRA_COLORS.some((c) => {
    const v = String(extra?.[c.id] || '');
    return HEX.test(v) && v.toLowerCase() !== c.value;
  });
  const mono = isGray(bgHex) && isGray(accentHex) && !ownExtra;
  const tint = dark ? white : black;
  const monoSoft = (a) => rgba(tint, a);
  const monoText = (level) => toHex(dark ? mix(bg, white, level) : mix(bg, black, level));

  const surface = dark ? mix(bg, white, 0.05) : mix(bg, white, 0.8);
  const surface2 = dark ? mix(bg, white, 0.075) : mix(bg, black, 0.035);
  const surface3 = dark ? mix(bg, white, 0.11) : mix(bg, black, 0.07);
  const text = dark ? mix(bg, white, 0.94) : mix(bg, black, 0.88);

  const line = dark ? rgba(white, 0.06) : rgba(black, 0.07);
  const border = dark ? rgba(white, 0.08) : rgba(black, 0.11);
  const borderStrong = dark ? rgba(white, 0.16) : rgba(black, 0.22);

  // В чёрно-белой теме переопределяем только цветные статусы и подложки;
  // остальные переменные уже серые, потому что фон и акцент серые.
  const monoVars = mono ? {
    '--gold': toHex(mix(accent, bg, 0.35)),
    '--violet': toHex(mix(accent, bg, 0.6)),
    '--sky': toHex(mix(accent, bg, 0.5)),
    '--good': toHex(mix(accent, bg, 0.35)),
    '--bad': toHex(mix(accent, bg, 0.5)),
    '--warn': toHex(mix(accent, bg, 0.4)),
    '--good-text': monoText(0.82),
    '--good-text-2': monoText(0.88),
    '--bad-text': monoText(0.74),
    '--bad-text-2': monoText(0.78),
    '--bad-text-3': monoText(0.7),
    '--warn-text': monoText(0.84),
    '--warn-text-2': monoText(0.9),
    '--warn-text-3': monoText(0.86),
    '--info-text': monoText(0.8),
    '--info-text-2': monoText(0.86),
    '--violet-text': monoText(0.77),
    '--good-soft': monoSoft(0.1),
    '--good-soft-2': monoSoft(0.18),
    '--good-border': monoSoft(0.3),
    '--good-border-2': monoSoft(0.28),
    '--good-bg': monoSoft(0.07),
    '--bad-soft': monoSoft(0.1),
    '--bad-soft-2': monoSoft(0.18),
    '--bad-border': monoSoft(0.32),
    '--bad-border-2': monoSoft(0.3),
    '--bad-bg': monoSoft(0.06),
    '--bad-strong': monoSoft(0.55),
    '--warn-soft': monoSoft(0.12),
    '--warn-soft-2': monoSoft(0.2),
    '--warn-border': monoSoft(0.28),
    '--warn-bg': monoSoft(0.06),
    '--warn-bg-2': monoSoft(0.08),
    '--info-soft': monoSoft(0.1),
    '--info-soft-2': monoSoft(0.18),
    '--violet-soft': monoSoft(0.12),
    '--violet-soft-2': monoSoft(0.14),
    '--gold-line': monoSoft(0.05),
    '--net-bg': toHex(mix(bg, white, 0.12)),
    '--net-text': toHex(mix(bg, white, 0.85)),
    '--net-border': monoSoft(0.25)
  } : {};

  return {
    '--bg': bgHex,
    '--bg-soft': toHex(dark ? mix(bg, white, 0.025) : mix(bg, white, 0.45)),
    '--surface': toHex(surface),
    '--surface-2': toHex(surface2),
    '--surface-3': toHex(surface3),
    '--border': border,
    '--border-strong': borderStrong,
    '--line': line,
    '--row-hover': dark ? rgba(white, 0.04) : rgba(black, 0.04),
    '--row-hover-2': dark ? rgba(white, 0.025) : rgba(black, 0.025),
    '--text': toHex(text),
    '--muted': toHex(dark ? mix(bg, white, 0.58) : mix(bg, black, 0.48)),
    '--muted-2': toHex(dark ? mix(bg, white, 0.41) : mix(bg, black, 0.42)),
    '--text-2': toHex(dark ? mix(bg, white, 0.8) : mix(bg, black, 0.78)),
    '--text-3': toHex(dark ? mix(bg, white, 0.7) : mix(bg, black, 0.65)),
    '--text-soft': toHex(dark ? mix(bg, white, 0.87) : mix(bg, black, 0.82)),
    '--text-pale': toHex(dark ? mix(bg, white, 0.76) : mix(bg, black, 0.74)),
    '--placeholder': toHex(dark ? mix(bg, white, 0.36) : mix(bg, black, 0.4)),
    '--input-bg': toHex(dark ? mix(bg, white, 0.025) : mix(bg, white, 0.9)),
    '--topbar-bg': rgba(bg, dark ? 0.82 : 0.86),
    '--toast-bg': toHex(dark ? mix(bg, white, 0.12) : surface),
    '--backdrop': dark ? rgba(mix(bg, black, 0.5), 0.72) : rgba(black, 0.38),
    '--shadow': dark ? '0 18px 45px rgba(0, 0, 0, .45)' : '0 18px 45px rgba(0, 0, 0, .16)',
    '--accent': accentHex,
    '--accent-rgb': accent.map((x) => Math.round(x)).join(', '),
    '--accent-soft': rgba(accent, dark ? 0.14 : 0.12),
    '--accent-border': rgba(accent, 0.32),
    '--accent-border-2': rgba(accent, 0.45),
    '--accent-glow': rgba(accent, 0.13),
    '--accent-hover': toHex(dark ? mix(accent, white, 0.18) : mix(accent, black, 0.12)),
    '--accent-deep': toHex(mix(accent, black, 0.45)),
    '--accent-badge': toHex(dark ? mix(accent, white, 0.35) : mix(accent, black, 0.15)),
    '--on-accent': whiteContrast >= 3 ? '#ffffff' : '#111115',
    ...extraVars,
    ...monoVars
  };
}

/* ---------- значки ---------- */
/* c — цвета: по умолчанию из CSS-переменных, для favicon — точные значения темы. */
export function iconMarkup(id, size = 38, c = null) {
  // эмблема школы — готовая картинка, а не SVG
  if (id === 'emblem') {
    return `<img class="brand-mark brand-photo" src="/icons/logo-emblem.jpg" width="${size}" height="${size}" alt="">`;
  }
  const col = c || {
    bg: 'var(--surface-2)', accent: 'var(--accent)',
    gold: 'var(--gold)', violet: 'var(--violet)'
  };
  const glyphs = {
    triada: `<g transform="rotate(-24 24 24)" stroke-linecap="round" stroke-width="5" fill="none">
      <path d="M15 13v22" stroke="${col.accent}"/><path d="M24 13v22" stroke="${col.gold}"/><path d="M33 13v22" stroke="${col.violet}"/>
    </g>`,
    star: `<path d="M24 9l4.6 9.6 10.4 1.4-7.6 7.3 1.9 10.3L24 32.7 14.7 37.6l1.9-10.3L9 20l10.4-1.4z" fill="${col.accent}"/>
      <circle cx="24" cy="24" r="3.4" fill="${col.gold}"/>`,
    note: `<path d="M20 32V14l15-4v17" stroke="${col.accent}" stroke-width="4" fill="none" stroke-linecap="round" stroke-linejoin="round"/>
      <circle cx="16" cy="32" r="5" fill="${col.gold}"/><circle cx="31" cy="28" r="5" fill="${col.violet}"/>`,
    flame: `<path d="M25 7c2 7 10 10 10 20a11 11 0 0 1-22 0c0-5 3-8 5-11 1 3 2 5 4 6 0-6 1-11 3-15z" fill="${col.accent}"/>
      <path d="M24 25c2 3 4 4 4 7a4 4 0 0 1-8 0c0-3 2-4 4-7z" fill="${col.gold}"/>`,
    bolt: `<path d="M27 6 12 27h9l-2 15 17-23h-9z" fill="${col.accent}"/>
      <path d="M27 6 12 27h9" fill="none" stroke="${col.gold}" stroke-width="1.6" stroke-linejoin="round"/>`,
    moon: `<path d="M30 8a15 15 0 1 0 10 25A13 13 0 0 1 30 8z" fill="${col.accent}"/>
      <circle cx="34" cy="14" r="2.6" fill="${col.gold}"/><circle cx="40" cy="21" r="1.8" fill="${col.violet}"/>`
  };
  return `<svg class="brand-mark" width="${size}" height="${size}" viewBox="0 0 48 48" aria-hidden="true">
    <rect width="48" height="48" rx="11" fill="${col.bg}"/>
    ${glyphs[id] || glyphs.triada}
  </svg>`;
}

export function brandLogo(size = 38) {
  return iconMarkup(current.icon, size);
}

let current = normalizePrefs(null);

/* Применить настройки к странице: цвета, значок в шапке, значок вкладки. */
export function applyUiPrefs(raw) {
  const prefs = normalizePrefs(raw);
  current = prefs;
  const pal = buildPalette(prefs.bg, prefs.accent, prefs);
  const root = document.documentElement.style;
  for (const [key, value] of Object.entries(pal)) root.setProperty(key, value);

  let meta = document.querySelector('meta[name="theme-color"]');
  if (!meta) {
    meta = document.createElement('meta');
    meta.name = 'theme-color';
    document.head.appendChild(meta);
  }
  meta.content = prefs.bg;

  let link = document.querySelector('link[rel="icon"]');
  if (!link) {
    link = document.createElement('link');
    link.rel = 'icon';
    document.head.appendChild(link);
  }
  if (prefs.icon === 'emblem') {
    link.type = 'image/jpeg';
    link.href = '/icons/logo-emblem.jpg';
  } else {
    const svg = iconMarkup(prefs.icon, 64, {
      bg: pal['--surface-2'], accent: pal['--accent'], gold: pal['--gold'], violet: pal['--violet']
    });
    link.type = 'image/svg+xml';
    link.href = 'data:image/svg+xml,' + encodeURIComponent(svg);
  }

  // Манифест PWA и значок для домашнего экрана: значок из профиля (по умолчанию эмблема).
  const iconQuery = `i=${encodeURIComponent(prefs.icon)}&b=${prefs.bg.slice(1)}`;
  let manifest = document.querySelector('link[rel="manifest"]');
  if (!manifest) {
    manifest = document.createElement('link');
    manifest.rel = 'manifest';
    document.head.appendChild(manifest);
  }
  manifest.href = `/manifest.webmanifest?${iconQuery}`;

  let touch = document.querySelector('link[rel="apple-touch-icon"]');
  if (!touch) {
    touch = document.createElement('link');
    touch.rel = 'apple-touch-icon';
    document.head.appendChild(touch);
  }
  touch.href = `/icons/pwa/${prefs.icon}-180.png`;
  return prefs;
}

export function currentPrefs() {
  return { ...current };
}
