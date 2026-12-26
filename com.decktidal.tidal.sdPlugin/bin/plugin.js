'use strict';
// DeckTidal: TIDAL controls for the Stream Deck. Album art across several keys, play/pause,
// previous/next, shuffle, and TIDAL-only volume. Everything goes to the TIDAL app's own media
// session and its own volume-mixer slider, so other players (YouTube in a browser...) are untouched.
const fs = require('fs');
const os = require('os');
const path = require('path');
const net = require('net');
const crypto = require('crypto');
const { spawn } = require('child_process');
const { icon, wave, bars } = require('./icons');

// Stay out of the plugin folder: Stream Deck deletes it on update, and Windows won't delete a
// folder a process is "in" or an exe that is running from it.
try { process.chdir(os.tmpdir()); } catch {}

const PFX = 'com.decktidal.tidal.';
const GAP = 24;           // pixels hidden behind the bezel between keys (matches the deck's layout)
const VOL_STEP = 5;

// ---------- colors ----------
// Background, Icons (normal buttons and text), Active (shuffle/repeat/like on), Inactive (off).
// Set in the keys' settings panel (stored as global settings, so they apply to every key), or
// taken from the album art when "Match album art" is on.
const DEFAULT_COLORS = { bg: '#12161e', icon: '#f0f4fa', active: '#28dcdc', inactive: '#6e7682' };
let settings = { colors: { ...DEFAULT_COLORS }, matchArt: false, wave: true, waveStyle: 'bounceBars' };

// ---------- wave strip ----------
// One scrolling wave of TIDAL's loudness runs along the top of the playback and volume keys,
// flowing from key to key in reading order (left to right, then the next row) wherever they sit:
// the newest sample enters at the right of the last key.
const WAVE_KEYS = new Set(['prev', 'playpause', 'next', 'voldown', 'volup']);
const SPK = 24;               // samples per key (helper sends ~20 a second: ~1.2 s per key)
let levels = [];
let lastMeter = null;
const waveOn = () => settings.wave !== false;
function waveOrder(device) {
  return [...keys.entries()].filter(([, k]) => WAVE_KEYS.has(k.action) && k.device === device)
    .sort((a, b) => a[1].row - b[1].row || a[1].col - b[1].col).map(([ctx]) => ctx);
}
function waveFor(ctx, k, order, color) {
  const j = order.indexOf(ctx), m = order.length;
  const end = levels.length - (m - 1 - j) * SPK;   // exclusive
  const out = [];
  for (let i = end - SPK - 1; i < end; i++) out.push(i >= 0 && i < levels.length ? levels[i] : 0);
  const style = settings.waveStyle || 'bounceBars';
  if (style === 'bounce' || style === 'bounceBars') return bounceFor(ctx, order, color, style === 'bounceBars');
  return style === 'wave' ? wave(out, color) : bars(out, color, style === 'barsBottom');
}
// Bouncing mirrored wave: one shape over all the wave keys. The newest loudness is in the middle
// and older samples spread outward to both sides, under an envelope that pinches to a thin line
// at the outer edges of the first and last key.
const BOUNCE_SPREAD = 14;     // samples from the middle to an edge (~0.7 s)
function bounceFor(ctx, order, color, asBars) {
  const j = order.indexOf(ctx), m = order.length, pts = 25, out = [];
  // Jump up with each beat, ease back down (Windows refreshes the meter only every ~150 ms).
  // Automatic gain: the loudest moment of the last 3 s reaches full height, so quiet and loud
  // songs both use the whole strip; the curve keeps quieter moments clearly lower.
  const n = BOUNCE_SPREAD + 2, sm = [];
  let peak = 0.25;
  for (let i = Math.max(0, levels.length - 60); i < levels.length; i++) peak = Math.max(peak, levels[i]);
  let env = 0;
  for (let i = Math.max(0, levels.length - n - 12); i < levels.length; i++) {
    env = Math.max(levels[i], env * 0.78);
    sm.push(Math.pow(Math.min(1, env / peak), 1.6));
  }
  for (let i = 0; i < pts; i++) {
    const u = (j + i / (pts - 1)) / m;               // 0..1 across all the wave keys
    const d = Math.min(1, Math.abs(u - 0.5) * 2);     // 0 in the middle, 1 at the edges
    const f = d * BOUNCE_SPREAD, k = Math.floor(f), t = f - k;
    const at = (q) => { const x = sm.length - 1 - q; return x >= 0 ? sm[x] : 0; };
    const a = at(k) * (1 - t) + at(k + 1) * t;
    out.push(a * Math.pow(Math.cos(d * Math.PI / 2), 0.9));
  }
  return asBars ? bars(out, color, false) : wave(out, color);
}

function updateMeter() {
  const want = waveOn() && [...keys.values()].some((k) => WAVE_KEYS.has(k.action)) ? 1 : 0;
  if (want !== lastMeter) { lastMeter = want; cmd(`meter ${want}`); }
}
let palette = null;          // colors from the current album art (from the helper)
let lastColorsCmd = '';
const hex = (c) => (/^#[0-9a-f]{6}$/i.test(c || '') ? c.toLowerCase() : null);
function colors() {
  const base = { ...DEFAULT_COLORS, ...(settings.colors || {}) };
  for (const k of Object.keys(DEFAULT_COLORS)) base[k] = hex(base[k]) || DEFAULT_COLORS[k];
  return settings.matchArt && palette ? { ...base, ...palette } : base;
}
function pushColors() {
  const c = colors();
  const line = `colors ${c.bg.slice(1)} ${c.icon.slice(1)} ${c.active.slice(1)} ${c.inactive.slice(1)}`;
  if (line !== lastColorsCmd) { lastColorsCmd = line; cmd(line); }
}
let pi = null;               // the open settings panel: { context, action }
function toPI() {
  if (pi) ws.send({ event: 'sendToPropertyInspector', context: pi.context, action: pi.action, payload: { palette, colors: colors(), settings } });
}

const args = {};
for (let i = 2; i < process.argv.length; i += 2) args[process.argv[i].replace(/^-/, '')] = process.argv[i + 1];
const LOG = path.join(__dirname, '..', 'decktidal.log');
try { if (fs.statSync(LOG).size > 1e6) fs.unlinkSync(LOG); } catch {}
const log = (m) => { try { fs.appendFileSync(LOG, `${new Date().toISOString()} ${m}\n`); } catch {} };
process.on('uncaughtException', (e) => log('uncaught: ' + (e.stack || e)));

// ---------- minimal WebSocket client for the Stream Deck app ----------
class WS {
  constructor(port, onOpen, onMsg) {
    this.buf = Buffer.alloc(0); this.open = false; this.frag = [];
    const key = crypto.randomBytes(16).toString('base64');
    this.s = net.connect(port, '127.0.0.1', () => this.s.write(
      `GET / HTTP/1.1\r\nHost: 127.0.0.1:${port}\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Key: ${key}\r\nSec-WebSocket-Version: 13\r\n\r\n`));
    this.s.setNoDelay(true);
    this.s.on('data', (d) => {
      this.buf = Buffer.concat([this.buf, d]);
      if (!this.open) {
        const e = this.buf.indexOf('\r\n\r\n'); if (e < 0) return;
        this.buf = this.buf.slice(e + 4); this.open = true; onOpen();
      }
      for (;;) {
        if (this.buf.length < 2) return;
        let len = this.buf[1] & 0x7f, off = 2;
        if (len === 126) { if (this.buf.length < 4) return; len = this.buf.readUInt16BE(2); off = 4; }
        else if (len === 127) { if (this.buf.length < 10) return; len = Number(this.buf.readBigUInt64BE(2)); off = 10; }
        if (this.buf.length < off + len) return;
        const op = this.buf[0] & 0x0f, fin = this.buf[0] & 0x80, payload = this.buf.slice(off, off + len);
        this.buf = this.buf.slice(off + len);
        if (op === 8) { this.s.end(); return; }
        if (op === 9) { this.frame(10, payload); continue; }
        if (op <= 2) { this.frag.push(payload); if (fin) { onMsg(Buffer.concat(this.frag).toString()); this.frag = []; } }
      }
    });
    this.s.on('close', () => { log('socket closed'); quit(); });
    this.s.on('error', (e) => log('socket error ' + e.message));
  }
  frame(op, p) {
    const n = p.length, h = n < 126 ? Buffer.from([0x80 | op, 0x80 | n])
      : n < 65536 ? Buffer.from([0x80 | op, 0xfe, n >> 8, n & 255])
      : (() => { const b = Buffer.alloc(10); b[0] = 0x80 | op; b[1] = 0xff; b.writeBigUInt64BE(BigInt(n), 2); return b; })();
    const m = crypto.randomBytes(4), body = Buffer.allocUnsafe(n);
    for (let i = 0; i < n; i++) body[i] = p[i] ^ m[i & 3];
    this.s.write(Buffer.concat([h, m, body]));
  }
  send(o) { if (this.open) this.frame(1, Buffer.from(JSON.stringify(o))); }
}

// ---------- helper process (media session + volume mixer) ----------
let helper = null, rest = '';
function startHelper() {
  const src = path.join(__dirname, 'tidalctl.exe');
  let exe = path.join(os.tmpdir(), `decktidal-ctl-${process.pid}.exe`);
  try {
    for (const f of fs.readdirSync(os.tmpdir())) if (/^decktidal-ctl-\d+\.exe$/.test(f)) { try { fs.unlinkSync(path.join(os.tmpdir(), f)); } catch {} }
    fs.copyFileSync(src, exe);
  } catch (e) { log('copy helper failed, running in place: ' + e.message); exe = src; }
  helper = spawn(exe, [namesFile()], { windowsHide: true, stdio: ['pipe', 'pipe', 'pipe'] });
  helper.stdout.on('data', (d) => {
    const lines = (rest + d.toString()).split(/\r?\n/); rest = lines.pop();
    for (const l of lines) { if (!l) continue; try { onHelper(JSON.parse(l)); } catch (e) { log('bad helper line: ' + l.slice(0, 200)); } }
  });
  helper.stderr.on('data', (d) => log('helper stderr: ' + d.toString().trim()));
  helper.on('exit', (c) => { log('helper exited ' + c); helper = null; if (!quitting) setTimeout(startHelper, 2000); });
  lastLayout = ''; lastTitleWant = null; lastLyrics = ''; lastColorsCmd = ''; lastMeter = null;
  pushColors(); updateMeter();
  updateLayout(); updateTitleWant(); updateLyrics();
}

// The names of TIDAL's buttons: the editable copy named in config.json (outside the plugin folder,
// so reinstalls keep your edits), else the defaults shipped with the plugin.
function namesFile() {
  const fallback = path.join(__dirname, 'tidal-ui.json');
  try {
    const f = JSON.parse(fs.readFileSync(path.join(__dirname, 'config.json'), 'utf8')).namesFile;
    if (f && fs.existsSync(f)) return f;
  } catch {}
  return fallback;
}
const cmd = (c) => { if (helper) helper.stdin.write(c + '\n'); };

// ---------- state ----------
const keys = new Map();   // context -> { action, device, col, row, img, title, st }
let st = { running: false, session: false, status: 'none', shuffle: false, canShuffle: false, volume: -1, muted: false };
let tiles = null, tileCols = 1, tileRows = 1;
let artImg = null, titleImg = null;
let lyrImg = null, lyrTiles = null, lyrCols = 1;
let lastLayout = '', lastTitleWant = null, lastLyrics = '';
let quitting = false;
let radioCtx = null;           // the Track radio key waiting for its result

const ws = new WS(Number(args.port), () => {
  ws.send({ event: args.registerEvent, uuid: args.pluginUUID });
  ws.send({ event: 'getGlobalSettings', context: args.pluginUUID });
  log('connected');
  startHelper();
}, onMessage);

function quit() { quitting = true; try { if (helper) helper.kill(); } catch {} process.exit(0); }

// No "state" in the payload: the image applies to every state of the key.
function setImage(ctx, image) {
  const k = keys.get(ctx); if (!k || k.img === image) return;
  k.img = image;
  ws.send({ event: 'setImage', context: ctx, payload: image ? { image, target: 0 } : { target: 0 } });
}
function setTitle(ctx, title) {
  const k = keys.get(ctx); if (!k || k.title === title) return;
  k.title = title;
  ws.send({ event: 'setTitle', context: ctx, payload: { title, target: 0 } });
}
function setState(ctx, s) {
  const k = keys.get(ctx); if (!k || k.st === s) return;
  k.st = s;
  ws.send({ event: 'setState', context: ctx, payload: { state: s } });
}

// "Album art" keys each show the whole cover. "Album art (split)" keys form a block and each shows
// its piece of the cover.
function artKeys() { return [...keys.entries()].filter(([, k]) => k.action === 'artsplit'); }
function updateLayout() {
  const art = artKeys();
  if (!art.length) { if (lastLayout !== 'layout 0 0 0') { lastLayout = 'layout 0 0 0'; cmd(lastLayout); } return; }
  const dev = art[0][1].device, mine = art.filter(([, k]) => k.device === dev);
  const minC = Math.min(...mine.map(([, k]) => k.col)), minR = Math.min(...mine.map(([, k]) => k.row));
  const cols = Math.max(...mine.map(([, k]) => k.col)) - minC + 1, rows = Math.max(...mine.map(([, k]) => k.row)) - minR + 1;
  for (const [, k] of art) { k.tc = k.col - minC; k.tr = k.row - minR; k.inBlock = k.device === dev; }
  const l = `layout ${cols} ${rows} ${GAP}`;
  if (l !== lastLayout) { lastLayout = l; cmd(l); }
}

// The helper draws the track title key only while one is on the deck.
function updateTitleWant() {
  const want = [...keys.values()].some((k) => k.action === 'title');
  if (want !== lastTitleWant) { lastTitleWant = want; cmd('title ' + (want ? 1 : 0)); }
}

// Lyrics keys: "Lyrics" shows the current line on one key; "Lyrics (split)" keys form a block
// (e.g. a row of 3) and the line spreads across them.
function updateLyrics() {
  const all = [...keys.entries()];
  const single = all.some(([, k]) => k.action === 'lyrics');
  const split = all.filter(([, k]) => k.action === 'lyricssplit');
  let cols = 0, rows = 0;
  if (split.length) {
    const dev = split[0][1].device, mine = split.filter(([, k]) => k.device === dev);
    const minC = Math.min(...mine.map(([, k]) => k.col)), minR = Math.min(...mine.map(([, k]) => k.row));
    cols = Math.max(...mine.map(([, k]) => k.col)) - minC + 1; rows = Math.max(...mine.map(([, k]) => k.row)) - minR + 1;
    for (const [, k] of split) { k.tc = k.col - minC; k.tr = k.row - minR; k.inBlock = k.device === dev; }
  }
  const l = `lyrics ${single ? 1 : 0} ${cols} ${rows}`;
  if (l !== lastLyrics) { lastLyrics = l; cmd(l); }
}

const png = (b64) => (b64 ? 'data:image/png;base64,' + b64 : null);

function render() {
  const c = colors();
  // "?" on a key = TIDAL's player bar couldn't be found (TIDAL changed its layout, or has no window).
  const unknown = st.session && !st.ui;
  const q = (cond) => (cond ? '?' : '');
  const orders = new Map();
  for (const [ctx, k] of keys) {
    let strip;
    if (waveOn() && WAVE_KEYS.has(k.action)) {
      if (!orders.has(k.device)) orders.set(k.device, waveOrder(k.device));
      strip = waveFor(ctx, k, orders.get(k.device), c.active);
    }
    switch (k.action) {
      case 'playpause': setImage(ctx, icon(st.status === 'playing' ? 'pause' : 'play', c.icon, c, '', '', strip)); break;
      case 'prev': setImage(ctx, icon('prev', c.icon, c, '', '', strip)); break;
      case 'next': setImage(ctx, icon('next', c.icon, c, '', '', strip)); break;
      case 'radio': setImage(ctx, icon('radio', c.icon, c)); break;
      case 'shuffle':
        setImage(ctx, icon('shuffle', st.shuffle ? c.active : c.inactive, c, q(st.session && !st.canShuffle), c.active));
        break;
      case 'repeat':
        setImage(ctx, icon(st.repeat === 2 ? 'repeatOne' : 'repeat', st.repeat > 0 ? c.active : c.inactive, c,
          q(unknown || (st.session && st.repeat < 0)), c.active));
        break;
      case 'like':
        setImage(ctx, icon(st.liked === 1 ? 'heartFull' : 'heartLine', st.liked === 1 ? c.active : c.inactive, c,
          q(unknown || (st.session && st.liked < 0)), c.active));
        break;
      case 'volup': case 'voldown':
        setImage(ctx, icon(k.action, c.icon, c, st.volume < 0 ? '' : st.muted ? 'muted' : `${st.volume}%`, c.inactive, strip));
        break;
      case 'title': setImage(ctx, titleImg ? png(titleImg) : icon('note', c.inactive, c)); break;
      case 'art': setImage(ctx, artImg ? png(artImg) : icon('note', c.inactive, c)); break;
      case 'lyrics': setImage(ctx, png(lyrImg)); break;
      case 'lyricssplit': {
        const i = k.inBlock && lyrTiles ? k.tr * lyrCols + k.tc : -1;
        setImage(ctx, i >= 0 && i < lyrTiles.length ? png(lyrTiles[i]) : null);
        break;
      }
      case 'artsplit': {
        const i = k.inBlock && tiles ? k.tr * tileCols + k.tc : -1;
        setImage(ctx, i >= 0 && i < tiles.length ? png(tiles[i]) : icon('note', c.inactive, c));
        break;
      }
    }
  }
}

function onHelper(m) {
  if (m.state) {
    const before = st.title + st.artist + st.status;
    st = m.state;
    if (before !== st.title + st.artist + st.status) log(`now: ${st.status} | ${st.artist} - ${st.title} | vol ${st.volume} shuffle ${st.shuffle}/${st.canShuffle} app ${st.app}`);
  }
  if ('tiles' in m) { tiles = m.tiles; tileCols = m.cols || 1; tileRows = m.rows || 1; }
  if ('art' in m) artImg = m.art;
  if ('titleImg' in m) titleImg = m.titleImg;
  if ('lyrImg' in m) lyrImg = m.lyrImg;
  if ('lvl' in m) {
    levels.push(m.lvl);
    if (levels.length > 15 * SPK + 2) levels.splice(0, levels.length - (15 * SPK + 2));
  }
  if ('palette' in m) {
    palette = m.palette;
    if (settings.matchArt) { pushColors(); log('album colors: ' + JSON.stringify(palette)); }
    toPI();
  }
  if ('lyrTiles' in m) { lyrTiles = m.lyrTiles; lyrCols = m.cols || 1; }
  if (m.error) log('helper: ' + m.error);
  if (m.ui) log('ui: ' + m.ui);
  if (m.press) log('press ' + m.press);
  if (m.radio) {
    log('track radio: ' + m.radio);
    if (radioCtx && keys.has(radioCtx)) ws.send({ event: m.radio === 'ok' ? 'showOk' : 'showAlert', context: radioCtx });
    radioCtx = null;
  }
  render();
}

// Volume keys repeat while held.
let repeat = null;
// ---------- hold actions ----------
// prev / next: hold to jump back / forward 10 s, repeating every half second while held.
// play/pause: hold to open TIDAL (start it, or bring its window to the front).
const HOLD_MS = 500, SEEK_STEP = 10;
const holds = new Map();      // context -> { action, timer, interval, held }
const volDown = new Map();    // volume key -> { at, cmd } while it is down

function holdStart(ctx, action) {
  holdEnd(ctx, true);
  const h = { action, held: false, timer: null, interval: null };
  h.timer = setTimeout(() => {
    h.held = true;
    if (action === 'playpause') { cmd('focus'); return; }
    const step = `seek ${action === 'next' ? SEEK_STEP : -SEEK_STEP}`;
    cmd(step);
    h.interval = setInterval(() => cmd(step), HOLD_MS);
  }, HOLD_MS);
  holds.set(ctx, h);
}

function holdEnd(ctx, cancel) {
  const h = holds.get(ctx); if (!h) return;
  clearTimeout(h.timer); clearInterval(h.interval); holds.delete(ctx);
  if (cancel || h.held) return;
  // a tap: the normal action
  if (h.action === 'playpause') cmd(st.session ? 'playpause' : 'focus');
  else cmd(h.action);
}

function stopRepeat() { if (repeat) { clearTimeout(repeat.t); clearInterval(repeat.i); repeat = null; } }

function onMessage(raw) {
  let m; try { m = JSON.parse(raw); } catch { return; }
  const { event, context, device, action, payload } = m;
  const short = action && action.startsWith(PFX) ? action.slice(PFX.length) : action;
  switch (event) {
    case 'willAppear': {
      const c = (payload && payload.coordinates) || { column: 0, row: 0 };
      keys.set(context, { action: short, device, col: c.column, row: c.row, img: undefined, title: undefined, st: undefined });
      setTitle(context, '');   // text is drawn into the images now; clear titles older versions set
      if (short === 'artsplit') updateLayout();
      if (short === 'title') updateTitleWant();
      if (short === 'lyrics' || short === 'lyricssplit') updateLyrics();
      updateMeter();
      render();
      break;
    }
    case 'willDisappear':
      keys.delete(context);
      holdEnd(context, true);
      updateMeter();
      if (short === 'artsplit') updateLayout();
      if (short === 'title') updateTitleWant();
      if (short === 'lyrics' || short === 'lyricssplit') updateLyrics();
      break;
    case 'keyDown':
      switch (short) {
        // Tap = normal action on release; hold = second action (see holdStart).
        case 'playpause': case 'next': case 'prev': holdStart(context, short); break;
        case 'shuffle': cmd('shuffle'); break;
        case 'volup': case 'voldown': {
          const c = `vol ${short === 'volup' ? VOL_STEP : -VOL_STEP}`;
          const other = short === 'volup' ? 'voldown' : 'volup';
          // Both volume keys at once = mute / unmute. The first key's step is undone if it was
          // pressed only a moment ago (before its auto-repeat began).
          if (volDown.has(other)) {
            const first = volDown.get(other);
            if (Date.now() - first.at < 400) cmd(first.cmd.replace(/vol (-?)/, (m, neg) => `vol ${neg ? '' : '-'}`));
            stopRepeat(); volDown.set(short, { at: Date.now(), cmd: c, chord: true }); cmd('mute');
            break;
          }
          volDown.set(short, { at: Date.now(), cmd: c });
          stopRepeat(); cmd(c);
          repeat = { t: setTimeout(() => { repeat.i = setInterval(() => cmd(c), 130); }, 400) };
          break;
        }
        case 'artsplit': case 'title': cmd('focus'); break;
        case 'like': cmd('like'); break;
        case 'lyrics': case 'lyricssplit': cmd('lyricsopen'); break;
        case 'repeat': cmd('repeat'); break;
        case 'art': case 'radio': if (!radioCtx) { radioCtx = context; cmd('radio'); } break;
      }
      break;
    case 'keyUp':
      if (short === 'volup' || short === 'voldown') { volDown.delete(short); stopRepeat(); }
      else if (holds.has(context)) holdEnd(context);
      else stopRepeat();
      break;
    case 'didReceiveGlobalSettings':
      settings = { colors: { ...DEFAULT_COLORS }, matchArt: false, wave: true, waveStyle: 'bounceBars', ...((payload && payload.settings) || {}) };
      pushColors(); updateMeter(); render(); toPI();
      break;
    case 'propertyInspectorDidAppear': pi = { context, action }; toPI(); break;
    case 'propertyInspectorDidDisappear': if (pi && pi.context === context) pi = null; break;
    case 'sendToPlugin':
      if (payload && payload.cmd === 'colors') {
        settings = { colors: { ...DEFAULT_COLORS, ...(payload.settings.colors || {}) }, matchArt: !!payload.settings.matchArt, wave: payload.settings.wave !== false, waveStyle: payload.settings.waveStyle || 'bounceBars' };
        pushColors(); updateMeter(); render(); toPI();
      } else if (payload && payload.cmd === 'hello') { pi = { context, action }; toPI(); }
      break;
  }
}
