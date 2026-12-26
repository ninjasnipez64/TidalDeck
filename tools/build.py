"""Build DeckTidal: icons, tidalctl.exe and dist/DeckTidal.streamDeckPlugin.

Run:  python tools/build.py             (for your own install)
      python tools/build.py --release   (package to share: no paths from this PC)
"""
import json
import math
import os
import struct
import subprocess
import sys
import uuid
import zipfile
import zlib

ROOT = os.path.dirname(os.path.dirname(os.path.abspath(__file__)))
PLUGIN = os.path.join(ROOT, 'com.decktidal.tidal.sdPlugin')
DIST = os.path.join(ROOT, 'dist')
PFX = 'com.decktidal.tidal.'
ACCENT = (40, 220, 220)
BG = (18, 22, 30)


# ---------- PNG ----------
def write_png(path, w, h, rgba):
    raw = b''.join(b'\x00' + bytes(rgba[y * w * 4:(y + 1) * w * 4]) for y in range(h))

    def chunk(t, d):
        return struct.pack('>I', len(d)) + t + d + struct.pack('>I', zlib.crc32(t + d) & 0xffffffff)
    with open(path, 'wb') as f:
        f.write(b'\x89PNG\r\n\x1a\n' + chunk(b'IHDR', struct.pack('>IIBBBBB', w, h, 8, 6, 0, 0, 0))
                + chunk(b'IDAT', zlib.compress(raw, 9)) + chunk(b'IEND', b''))


def render(size, shader, ss=4):
    out = bytearray(size * size * 4)
    for y in range(size):
        for x in range(size):
            acc = [0.0, 0.0, 0.0, 0.0]
            for sy in range(ss):
                for sx in range(ss):
                    r, g, b, a = shader((x + (sx + .5) / ss) / size, (y + (sy + .5) / ss) / size)
                    acc[0] += r * a; acc[1] += g * a; acc[2] += b * a; acc[3] += a
            a = acc[3] / (ss * ss)
            if a > 0:
                o = (y * size + x) * 4
                out[o:o + 4] = bytes([min(255, int(acc[0] / acc[3])), min(255, int(acc[1] / acc[3])), min(255, int(acc[2] / acc[3])), min(255, int(a * 255))])
    return out


# ---------- glyph primitives (u, v in 0..1) ----------
def seg(u, v, ax, ay, bx, by, w):
    dx, dy = bx - ax, by - ay
    t = max(0, min(1, ((u - ax) * dx + (v - ay) * dy) / (dx * dx + dy * dy)))
    return math.hypot(u - ax - t * dx, v - ay - t * dy) < w


def tri(u, v, a, b, c):
    def s(p, q, r):
        return (p[0] - r[0]) * (q[1] - r[1]) - (q[0] - r[0]) * (p[1] - r[1])
    d1, d2, d3 = s((u, v), a, b), s((u, v), b, c), s((u, v), c, a)
    return not ((d1 < 0 or d2 < 0 or d3 < 0) and (d1 > 0 or d2 > 0 or d3 > 0))


def rect(u, v, x0, x1, y0, y1):
    return x0 <= u <= x1 and y0 <= v <= y1


def circ(u, v, cx, cy, r):
    return (u - cx) ** 2 + (v - cy) ** 2 < r * r


def g_play(u, v): return tri(u, v, (.38, .28), (.38, .72), (.74, .5))
def g_pause(u, v): return rect(u, v, .32, .44, .28, .72) or rect(u, v, .56, .68, .28, .72)
def g_next(u, v): return tri(u, v, (.28, .30), (.28, .70), (.60, .5)) or rect(u, v, .62, .71, .30, .70)
def g_prev(u, v): return g_next(1 - u, v)


def g_shuffle(u, v):
    return (seg(u, v, .22, .66, .66, .36, .035) or seg(u, v, .22, .34, .66, .64, .035)
            or tri(u, v, (.62, .27), (.62, .45), (.80, .33)) or tri(u, v, (.62, .55), (.62, .73), (.80, .67)))


def g_speaker(u, v):
    return rect(u, v, .18, .30, .43, .57) or tri(u, v, (.28, .43), (.44, .28), (.44, .72)) or tri(u, v, (.28, .43), (.44, .72), (.28, .57))


def g_voldown(u, v): return g_speaker(u, v) or rect(u, v, .54, .82, .47, .53)
def g_volup(u, v): return g_speaker(u, v) or rect(u, v, .54, .82, .47, .53) or rect(u, v, .65, .71, .36, .64)
def g_back(u, v): return seg(u, v, .36, .5, .74, .5, .04) or tri(u, v, (.24, .5), (.42, .31), (.42, .69))


def g_note(u, v):
    return circ(u, v, .40, .66, .11) or rect(u, v, .46, .52, .24, .66) or seg(u, v, .50, .26, .68, .40, .04)


def g_radio(u, v):
    d = math.hypot(u - .5, v - .44)
    ang = math.atan2(v - .44, u - .5)
    side = abs(math.cos(ang)) > .55
    return (circ(u, v, .5, .44, .06) or seg(u, v, .5, .48, .5, .78, .03)
            or (side and (abs(d - .15) < .028 or abs(d - .26) < .028)))


def heart(u, v, s):
    x, y = (u - .5) / s, (.47 - v) / s
    return (x * x + y * y - 1) ** 3 - x * x * y ** 3 <= 0


def g_heart_on(u, v): return heart(u, v, .27)
def g_heart_off(u, v): return heart(u, v, .27) and not heart(u, v, .19)


def g_repeat(u, v):
    qx, qy = abs(u - .5) - .17, abs(v - .5) - .06
    d = math.hypot(max(qx, 0), max(qy, 0)) + min(max(qx, qy), 0) - .1
    ring = abs(d) < .03 and not (u > .5 and u < .6 and v < .5)
    return ring or tri(u, v, (.56, .28), (.56, .46), (.68, .37))


def g_repeat_one(u, v):
    return g_repeat(u, v) or rect(u, v, .475, .525, .43, .58) or seg(u, v, .44, .47, .5, .43, .02)


def g_lines(u, v):
    return rect(u, v, .22, .78, .30, .36) or rect(u, v, .22, .66, .45, .51) or rect(u, v, .22, .72, .60, .66)


def g_quote(u, v):
    return (circ(u, v, .36, .42, .08) or tri(u, v, (.30, .45), (.44, .45), (.32, .62))
            or circ(u, v, .62, .42, .08) or tri(u, v, (.56, .45), (.70, .45), (.58, .62)))


def key_shader(glyph, color=(240, 244, 250), dy=0.0, bg=BG):
    def sh(u, v):
        if glyph(u, v + dy):
            return (*color, 1.0)
        return (*bg, 1.0)
    return sh


def mono_shader(glyph):
    return lambda u, v: (255, 255, 255, 1.0) if glyph(u, v) else (0, 0, 0, 0.0)


def plugin_shader(u, v):
    dx, dy = max(abs(u - .5) - .36, 0), max(abs(v - .5) - .36, 0)
    if math.hypot(dx, dy) > .12:
        return (0, 0, 0, 0.0)
    return (*ACCENT, 1.0) if g_note(u, v) else (*BG, 1.0)


def make_icons():
    d = os.path.join(PLUGIN, 'imgs')
    os.makedirs(d, exist_ok=True)
    keys = {
        'play': key_shader(g_play), 'pause': key_shader(g_pause), 'prev': key_shader(g_prev), 'next': key_shader(g_next),
        'shuffle_off': key_shader(g_shuffle, (110, 118, 130), .06), 'shuffle_on': key_shader(g_shuffle, ACCENT, .06),
        'voldown': key_shader(g_voldown, dy=.08), 'volup': key_shader(g_volup, dy=.08),
        'radio': key_shader(g_radio, ACCENT),
        'like_off': key_shader(g_heart_off, (200, 206, 216)), 'like_on': key_shader(g_heart_on, ACCENT),
        'repeat_off': key_shader(g_repeat, (110, 118, 130), .06), 'repeat_all': key_shader(g_repeat, ACCENT, .06),
        'repeat_one': key_shader(g_repeat_one, ACCENT, .06), 'title': key_shader(g_lines, (60, 68, 80)), 'lyrics': key_shader(g_quote, (60, 68, 80)), 'art': key_shader(g_note, (60, 68, 80)),
    }
    for name, sh in keys.items():
        for scale, suf in [(1, ''), (2, '@2x')]:
            s = 72 * scale
            write_png(os.path.join(d, f'{name}{suf}.png'), s, s, render(s, sh, 3))
    small = {'a_art': g_note, 'a_play': g_play, 'a_prev': g_prev, 'a_next': g_next, 'a_shuffle': g_shuffle,
             'a_voldown': g_voldown, 'a_volup': g_volup, 'a_radio': g_radio, 'a_like': g_heart_on, 'a_repeat': g_repeat, 'a_title': g_lines, 'a_lyrics': g_quote, 'a_artsplit': g_note, 'category': g_note}
    for name, g in small.items():
        base = 28 if name == 'category' else 20
        for scale, suf in [(1, ''), (2, '@2x')]:
            write_png(os.path.join(d, f'{name}{suf}.png'), base * scale, base * scale, render(base * scale, mono_shader(g), 4))
    for scale, suf in [(1, ''), (2, '@2x')]:
        write_png(os.path.join(d, f'plugin{suf}.png'), 256 * scale, 256 * scale, render(256 * scale, plugin_shader, 2))


# ---------- bundled TIDAL page ----------
# Page folders in a .sdProfile are the page UUID in base32 (0-9, A-T, V, W: no U) plus a trailing Z.
B32 = '0123456789ABCDEFGHIJKLMNOPQRSTVW'


def page_folder(u):
    n = int.from_bytes(uuid.UUID(u).bytes, 'big') << 2
    return ''.join(B32[(n >> (5 * (25 - i))) & 31] for i in range(26)) + 'Z'


LAYOUT = {   # "column,row" on a 15-key deck
    '0,0': ('art', 1), '1,0': ('title', 1), '2,0': ('prev', 1), '3,0': ('playpause', 2), '4,0': ('next', 1),
    '0,1': ('like', 2), '1,1': ('repeat', 3), '2,1': ('voldown', 1), '3,1': ('volup', 1), '4,1': ('shuffle', 2),
    '0,2': ('back', 1),
}
NAMES = {'art': 'Album art', 'title': 'Track title', 'prev': 'Previous', 'playpause': 'Play / pause', 'next': 'Next',
         'like': 'Like', 'repeat': 'Repeat', 'voldown': 'Volume down', 'volup': 'Volume up', 'shuffle': 'Shuffle',
         'back': 'Back', 'radio': 'Track radio'}


def make_profile():
    ns = uuid.UUID('3a8e51c2-7d4b-4f0e-a1c9-5b2d6e7f8a90')
    prof = str(uuid.uuid5(ns, 'profile')).upper()
    default_page, page = str(uuid.uuid5(ns, 'default')), str(uuid.uuid5(ns, 'page'))
    actions = {}
    for pos, (act, nstates) in LAYOUT.items():
        actions[pos] = {'ActionID': str(uuid.uuid5(ns, 'a' + pos)), 'LinkedTitle': True, 'Name': NAMES[act],
                        'Settings': {}, 'State': 0, 'States': [{} for _ in range(nstates)], 'UUID': PFX + act}
    top = {'Device': {'Model': '20GAA9902', 'UUID': ''}, 'Name': 'TIDAL',
           'Pages': {'Current': page, 'Default': default_page, 'Pages': [page]}, 'Version': '2.0'}
    pages = {default_page: {}, page: actions}
    out = os.path.join(PLUGIN, 'TIDAL.streamDeckProfile')
    with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
        base = f'{prof}.sdProfile/'
        z.writestr(base + 'manifest.json', json.dumps(top, separators=(',', ':')))
        z.writestr(base + 'Images/', '')
        for pid, acts in pages.items():
            f = page_folder(pid)
            z.writestr(f'{base}Profiles/{f}/manifest.json', json.dumps({'Controllers': [{'Actions': acts, 'Type': 'Keypad'}], 'Icon': '', 'Name': ''}, separators=(',', ':')))
            z.writestr(f'{base}Profiles/{f}/Images/', '')


# ---------- helper ----------
def make_helper():
    fw = r'C:\Windows\Microsoft.NET\Framework64\v4.0.30319'
    wm = r'C:\Windows\System32\WinMetadata'
    subprocess.run([fw + r'\csc.exe', '/nologo', '/optimize+', '/target:exe',
                    '/out:' + os.path.join(PLUGIN, 'bin', 'tidalctl.exe'),
                    '/r:' + fw + r'\System.Runtime.dll', '/r:' + fw + r'\System.Drawing.dll',
                    '/r:' + fw + r'\System.Web.Extensions.dll', '/r:' + fw + r'\WPF\UIAutomationClient.dll', '/r:' + fw + r'\WPF\UIAutomationTypes.dll', '/r:' + fw + r'\WPF\WindowsBase.dll',
                    '/r:' + wm + r'\Windows.Foundation.winmd', '/r:' + wm + r'\Windows.Media.winmd', '/r:' + wm + r'\Windows.Storage.winmd',
                    os.path.join(ROOT, 'tools', 'tidalctl.cs')], check=True)


# ---------- names of TIDAL's buttons ----------
UI_NAMES = {
    '_help': ("Names TIDAL shows for its buttons, as Windows accessibility reports them. Shuffle, repeat and like are found "
              "by where they sit in the player bar, so these only matter for the radio steps and for telling repeat-one apart. "
              "Each entry is a list: add the new wording if TIDAL changes it (old and new can both stay). Saved changes "
              "are picked up within a second, no reinstall needed."),
    'shuffle': ['Shuffle'],
    'repeat': ['Repeat'],
    'repeatOne': ['Repeat one'],
    'options': ['Show options'],
    'radioMenuItem': ['Go to track radio'],
    'radioPageLabel': ['Track radio'],
    'pagePlay': ['Play'],
    'lyricsTab': ['Lyrics'],
}
USER_NAMES = os.path.join(ROOT, 'tidal-ui.json')


def make_config():
    text = json.dumps(UI_NAMES, indent=2)
    with open(os.path.join(PLUGIN, 'bin', 'tidal-ui.json'), 'w', encoding='utf-8') as f:
        f.write(text)
    cfg = os.path.join(PLUGIN, 'bin', 'config.json')
    # --release: a package to share, with no paths from this PC (the plugin then uses bin/tidal-ui.json).
    if '--release' in sys.argv:
        if os.path.exists(cfg): os.remove(cfg)
        print('release build: no config.json')
        return
    if not os.path.exists(USER_NAMES):   # never overwrite the user's edits
        with open(USER_NAMES, 'w', encoding='utf-8') as f:
            f.write(text)
    with open(cfg, 'w', encoding='utf-8') as f:
        json.dump({'namesFile': USER_NAMES}, f, indent=2)


def package():
    os.makedirs(DIST, exist_ok=True)
    out = os.path.join(DIST, 'DeckTidal.streamDeckPlugin')
    with zipfile.ZipFile(out, 'w', zipfile.ZIP_DEFLATED) as z:
        for dp, _, files in os.walk(PLUGIN):
            for f in files:
                if not f.endswith('.log'):
                    full = os.path.join(dp, f)
                    z.write(full, os.path.join('com.decktidal.tidal.sdPlugin', os.path.relpath(full, PLUGIN)))
    return out


if __name__ == '__main__':
    assert page_folder('26ba34e7-4e67-4b55-957e-ff4c03127a25') == '4QT39PQECT5LB5BVWT6064JQ4KZ'
    make_icons(); print('icons ok')
    # No bundled page any more: the keys go on the user's own pages.
    old = os.path.join(PLUGIN, 'TIDAL.streamDeckProfile')
    if os.path.exists(old): os.remove(old)
    make_helper(); print('helper ok')
    make_config(); print('names ok')
    print('package', package())
