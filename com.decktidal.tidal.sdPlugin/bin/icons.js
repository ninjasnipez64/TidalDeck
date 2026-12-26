'use strict';
// Key icons drawn as SVG in the current colors (Stream Deck accepts SVG images), so a color
// change or the album-art palette shows at once. Coordinates are on a 144×144 key.

const esc = (s) => String(s).replace(/&/g, '&amp;').replace(/</g, '&lt;').replace(/>/g, '&gt;');

const GLYPHS = {
  play: (c) => `<polygon points="55,40 55,104 107,72" fill="${c}"/>`,
  pause: (c) => `<rect x="46" y="40" width="17" height="64" rx="2" fill="${c}"/><rect x="81" y="40" width="17" height="64" rx="2" fill="${c}"/>`,
  next: (c) => `<polygon points="40,43 40,101 86,72" fill="${c}"/><rect x="89" y="43" width="13" height="58" rx="2" fill="${c}"/>`,
  prev: (c) => `<g transform="translate(144,0) scale(-1,1)">${GLYPHS.next(c)}</g>`,
  shuffle: (c) => `<g stroke="${c}" stroke-width="10" stroke-linecap="round" fill="none"><line x1="32" y1="95" x2="92" y2="54"/><line x1="32" y1="49" x2="92" y2="90"/></g>`
    + `<polygon points="87,38 87,66 114,48" fill="${c}"/><polygon points="87,78 87,106 114,96" fill="${c}"/>`,
  speaker: (c) => `<rect x="24" y="61" width="17" height="22" rx="2" fill="${c}"/><polygon points="39,61 62,40 62,104 39,83" fill="${c}"/>`,
  voldown: (c) => GLYPHS.speaker(c) + `<rect x="76" y="68" width="40" height="8" rx="2" fill="${c}"/>`,
  volup: (c) => GLYPHS.speaker(c) + `<rect x="76" y="68" width="40" height="8" rx="2" fill="${c}"/><rect x="92" y="52" width="8" height="40" rx="2" fill="${c}"/>`,
  heartFull: (c) => `<path d="M72 116 C 22 82, 20 40, 48 36 C 60 34, 69 42, 72 50 C 75 42, 84 34, 96 36 C 124 40, 122 82, 72 116 Z" fill="${c}"/>`,
  heartLine: (c) => `<path d="M72 112 C 26 80, 25 43, 49 40 C 60 39, 68 46, 72 54 C 76 46, 84 39, 95 40 C 119 43, 118 80, 72 112 Z" fill="none" stroke="${c}" stroke-width="9" stroke-linejoin="round"/>`,
  repeat: (c) => `<path d="M84 48 H95 A15 15 0 0 1 110 63 V81 A15 15 0 0 1 95 96 H49 A15 15 0 0 1 34 81 V63 A15 15 0 0 1 49 48 H64" fill="none" stroke="${c}" stroke-width="9" stroke-linecap="round"/>`
    + `<polygon points="62,35 62,61 82,48" fill="${c}"/>`,
  repeatOne: (c) => GLYPHS.repeat(c) + `<text x="72" y="85" font-family="Segoe UI" font-weight="700" font-size="30" text-anchor="middle" fill="${c}">1</text>`,
  radio: (c) => `<circle cx="72" cy="63" r="8" fill="${c}"/><line x1="72" y1="70" x2="72" y2="112" stroke="${c}" stroke-width="7" stroke-linecap="round"/>`
    + `<g fill="none" stroke="${c}" stroke-width="7" stroke-linecap="round"><path d="M56.4 47.4 A22 22 0 0 0 56.4 78.6"/><path d="M87.6 47.4 A22 22 0 0 1 87.6 78.6"/>`
    + `<path d="M45.8 36.8 A37 37 0 0 0 45.8 89.2"/><path d="M98.2 36.8 A37 37 0 0 1 98.2 89.2"/></g>`,
  note: (c) => `<circle cx="58" cy="96" r="16" fill="${c}"/><rect x="66" y="34" width="9" height="62" fill="${c}"/><path d="M71 36 Q 92 44 99 60" fill="none" stroke="${c}" stroke-width="8" stroke-linecap="round"/>`,
};

// The wave strip along the top of a key: levels (0..1, oldest first) spread over the full width,
// mirrored around the strip's centre line and smoothed.
const WAVE_MID = 21, WAVE_HALF = 15;
function wave(levels, color) {
  const n = levels.length - 1;
  const pts = levels.map((a, i) => [i * 144 / n, 1.2 + Math.max(0, Math.min(1, a)) * (WAVE_HALF - 1.2)]);
  const curve = (list, sign) => {
    let d = '';
    for (let i = 0; i < list.length; i++) {
      const [x, h] = list[i], y = WAVE_MID + sign * h;
      if (i === 0) { d += (sign < 0 ? 'M' : 'L') + `${x.toFixed(1)} ${y.toFixed(1)}`; continue; }
      const [px, ph] = list[i - 1], py = WAVE_MID + sign * ph;
      d += `Q${px.toFixed(1)} ${py.toFixed(1)} ${((px + x) / 2).toFixed(1)} ${((py + y) / 2).toFixed(1)}`;
      if (i === list.length - 1) d += `L${x.toFixed(1)} ${y.toFixed(1)}`;
    }
    return d;
  };
  return `<path d="${curve(pts, -1)}${curve(pts.slice().reverse(), 1)}Z" fill="${color}" opacity="0.92"/>`;
}

// Thin bars, one per sample: centred on the strip's middle line, or rising from its bottom.
function bars(levels, color, fromBottom) {
  const list = levels.slice(1), n = list.length, step = 144 / n, w = Math.max(1.6, step * 0.42);
  const top = WAVE_MID - WAVE_HALF, full = WAVE_HALF * 2;
  let d = '';
  list.forEach((a, i) => {
    const h = 2.4 + Math.max(0, Math.min(1, a)) * (full - 2.4);
    const x = (i + 0.5) * step - w / 2;
    const y = fromBottom ? top + full - h : WAVE_MID - h / 2;
    d += `M${x.toFixed(1)} ${y.toFixed(1)}h${w.toFixed(1)}v${h.toFixed(1)}h${(-w).toFixed(1)}Z`;
  });
  return `<path d="${d}" fill="${color}" opacity="0.92"/>`;
}

// name: glyph; color: its color; text: optional line at the bottom (the glyph moves up for it);
// strip: optional wave strip for the top (the glyph moves down and shrinks for it).
function icon(name, color, colors, text, textColor, strip) {
  let t = `translate(0,${text ? -10 : 0})`;
  if (strip) t = text ? 'translate(72,81) scale(0.62) translate(-72,-72)' : 'translate(72,87) scale(0.74) translate(-72,-72)';
  let svg = `<svg xmlns="http://www.w3.org/2000/svg" width="144" height="144" viewBox="0 0 144 144">`
    + `<rect width="144" height="144" fill="${colors.bg}"/>`
    + (strip || '')
    + `<g transform="${t}">${GLYPHS[name](color)}</g>`;
  if (text) svg += `<text x="72" y="134" font-family="Segoe UI" font-weight="600" font-size="22" text-anchor="middle" fill="${textColor || colors.icon}">${esc(text)}</text>`;
  svg += '</svg>';
  return 'data:image/svg+xml;base64,' + Buffer.from(svg).toString('base64');
}

module.exports = { icon, wave, bars, GLYPHS };
