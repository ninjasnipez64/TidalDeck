# DeckTidal

A Stream Deck plugin for the **TIDAL desktop app** on Windows: album art, track title, lyrics,
playback controls and TIDAL-only volume. Every action goes to TIDAL alone, so a YouTube video or a
game playing at the same time is never paused or changed.

![Keys in the default colors and in colors taken from an album cover](docs/icons_svg.png)

## Download

Get `DeckTidal.streamDeckPlugin` from the [Releases](../../releases) page and double-click it.
Stream Deck installs it; the keys are in the **DeckTidal** category, ready to drag onto any page.

**Requirements:** Windows 10 or 11 (with .NET Framework 4.8, built into current Windows),
Stream Deck app 6.5 or newer, and the TIDAL desktop app (not the web player).

## Keys

| Key | Press | Hold |
|---|---|---|
| Album art | Starts TIDAL's track radio for the song playing | |
| Album art (split) | One cover spread over a block of keys, e.g. 2×2 | |
| Track title | Title and artist (long ones scroll), time and progress bar | |
| Lyrics / Lyrics (split) | Current lyric line, on one key or across a row (words never split between keys) | |
| Play/pause | Play or pause | Open TIDAL |
| Previous / Next | Previous / next track | Jump 10 s back / forward, repeating while held |
| Shuffle, Repeat, Like | Toggle TIDAL's own buttons (in the background, TIDAL stays where it is) | |
| Volume down / up | TIDAL's volume in the Windows mixer | Repeats; press both together to mute |

![Long titles scroll on the title key](docs/title_scroll.png)

## Settings

Select any DeckTidal key in the Stream Deck app:

- **Key colors:** background, icons, active and inactive, each with a color picker, RGB sliders
  and a hex box. **Match album art** recolors the keys from each cover instead, with a contrast check
  so every key stays readable.
- **Wave strip:** TIDAL's loudness along the top of the playback and volume keys, spread over them
  in reading order wherever they sit. Five styles: bouncing mirrored thin bars (default), bouncing
  mirrored wave, and three scrolling styles.

![Settings panel](docs/settings_panel.png)
![Bouncing mirrored thin bars](docs/wave_bounce_bars.png)
![Album colors after the contrast check](docs/palettes_contrast.png)

## How it works

- `bin/plugin.js` talks to the Stream Deck app (Node 20, no dependencies) and draws the icons as SVG
  in the current colors (`bin/icons.js`).
- `bin/tidalctl.exe` (source: `tools/tidalctl.cs`) reads TIDAL's Windows media session (title,
  artist, cover, position), sets TIDAL's own volume through Core Audio, reads its loudness meter for
  the wave strip, and presses Shuffle, Repeat, Like and the track radio menu by sending clicks to
  TIDAL's window in the background through Windows UI Automation.
- **Lyrics** come from TIDAL's own lyrics view when it is open (Now Playing › Lyrics). Otherwise they
  come from [lrclib.net](https://lrclib.net): DeckTidal sends it the song's title, artist, album and
  length, and caches the result in `%TEMP%\DeckTidal-lyrics`. Nothing else leaves your PC.

### If a TIDAL update breaks a key

Shuffle, Repeat and Like are found by the layout of TIDAL's player bar, so they keep working if TIDAL
renames its buttons. Track radio and lyrics look for menu and tab names ("Go to track radio",
"Lyrics"). If a key shows **?** or stops working after a TIDAL update, the names DeckTidal looks for
are in `bin/tidal-ui.json` in the installed plugin folder
(`%APPDATA%\Elgato\StreamDeck\Plugins\com.decktidal.tidal.sdPlugin`) and can be edited there. The
plugin log is `decktidal.log` in the same folder.

## Building from source

Needs Python 3 (standard library only) and the .NET Framework 4.8 compiler that comes with Windows.

```
python tools/build.py --release
```

builds the icons, `bin/tidalctl.exe` and `dist/DeckTidal.streamDeckPlugin`. Without `--release` the
build also writes `bin/config.json`, which points the plugin at an editable `tidal-ui.json` next to
the project, so your edits survive reinstalls. Raise `Version` in `manifest.json` before installing an
update, or Stream Deck skips it.

## License

[MIT](LICENSE). Not affiliated with TIDAL or Elgato.
