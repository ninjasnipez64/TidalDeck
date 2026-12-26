// tidalctl: talks to the TIDAL desktop app for the Stream Deck plugin.
//  - TIDAL's Windows media session: title, artist, album art, timeline, play/pause, next, previous.
//    Only TIDAL's session is used, so other players (YouTube in a browser...) are never touched.
//  - TIDAL's own slider in the Windows volume mixer.
//  - TIDAL's player bar through UI Automation, for what Windows media controls don't offer:
//    shuffle, repeat, like (My Collection) and "Go to track radio". Buttons are pressed with clicks
//    posted to TIDAL's page, so its window stays where it is.
//
// The player bar is found by its layout, not its wording: the transport row is
//   [toggle] [button] [button] [button] [toggle]  =  Shuffle, Previous, Play/Pause, Next, Repeat
// with "Show options" (a plain button) and like (a toggle) right before it. Names from the names
// file (tidal-ui.json, reloaded when it changes) are only needed for the menu item and the radio page.
//
// Protocol: one command per line on stdin, one JSON object per line on stdout.
//   playpause | next | prev | shuffle | repeat | like | radio [dry] | vol <+/-step> | mute |
//   layout <cols> <rows> <gap> | title <0|1> | colors <bg> <icon> <active> <inactive> (hex) | lyrics <single 0|1> <cols> <rows> | lyricsopen | focus | refresh
// Argument: path of the names file. Exits when stdin closes (the plugin stopped).
using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.IO;
using System.Linq;
using System.Net;
using System.Text.RegularExpressions;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows.Automation;
using Windows.Media.Control;

static class TidalCtl
{
    static GlobalSystemMediaTransportControlsSessionManager mgr;
    static readonly object gate = new object();
    static readonly object outGate = new object();
    const int KEY = 72;

    // album art
    static Bitmap art;
    static string artFor = null;     // track the current art belongs to
    static int artTries = 0;
    static bool artCurrent = false;
    static string artHash = null;
    static bool artDirty = true;
    static int cols = 0, rows = 0, gap = 24;   // split art block; 0 = no split keys

    // track title key
    static bool wantTitle = false;
    static string lastTitleImg = null;
    static string curTitle = "", curArtist = "", curAlbum = "", curStatus = "none";
    static double posSec = 0, endSec = 0;

    static string lastState = "";

    // ---------- colors (from the plugin) and the album-art palette ----------
    static Color cBg = Color.FromArgb(18, 22, 30), cIcon = Color.FromArgb(240, 244, 250),
                 cActive = Color.FromArgb(40, 220, 220), cInactive = Color.FromArgb(110, 118, 130);

    static Color Mix(Color a, Color b, float t)
    {
        return Color.FromArgb((int)(b.R + (a.R - b.R) * t), (int)(b.G + (a.G - b.G) * t), (int)(b.B + (a.B - b.B) * t));
    }

    // WCAG relative luminance and contrast ratio (1 = same, 21 = black on white).
    static double Lum(Color c)
    {
        Func<int, double> ch = v => { double x = v / 255.0; return x <= 0.03928 ? x / 12.92 : Math.Pow((x + 0.055) / 1.055, 2.4); };
        return 0.2126 * ch(c.R) + 0.7152 * ch(c.G) + 0.0722 * ch(c.B);
    }
    static double Contrast(Color a, Color b)
    {
        double la = Lum(a), lb = Lum(b);
        return (Math.Max(la, lb) + 0.05) / (Math.Min(la, lb) + 0.05);
    }

    // Album colours must stay readable: icons clearly on the background (7:1), "on" icons too
    // (4.5:1), "off" icons visible (2.5:1) but distinct from "on" (1.8:1). Colours are nudged
    // toward white / black in small steps until they pass, keeping their hue.
    static void Readable(ref Color bg, ref Color icon, ref Color active, ref Color inactive)
    {
        Color white = Color.White, black = Color.Black;
        for (int i = 0; i < 12 && Contrast(bg, icon) < 7; i++) { icon = Mix(white, icon, 0.25f); bg = Mix(black, bg, 0.15f); }
        for (int i = 0; i < 12 && Contrast(bg, active) < 4.5; i++)
        {
            active = Mix(white, active, 0.15f);
            if (i >= 6) bg = Mix(black, bg, 0.2f);
        }
        for (int i = 0; i < 12 && Contrast(bg, inactive) < 2.5; i++) inactive = Mix(white, inactive, 0.12f);
        // too close to "on": darken "off" while it stays visible, else lighten "on"
        for (int i = 0; i < 12 && Contrast(active, inactive) < 1.8; i++)
        {
            var darker = Mix(bg, inactive, 0.15f);
            if (Contrast(bg, darker) >= 2.2) inactive = darker; else active = Mix(white, active, 0.2f);
        }
    }

    static Color Hex(string h) { return Color.FromArgb(Convert.ToInt32(h.Substring(0, 2), 16), Convert.ToInt32(h.Substring(2, 2), 16), Convert.ToInt32(h.Substring(4, 2), 16)); }
    static string ToHex(Color c) { return "#" + c.R.ToString("x2") + c.G.ToString("x2") + c.B.ToString("x2"); }

    static Color FromHsv(double h, double s, double v)
    {
        h = ((h % 360) + 360) % 360; s = Math.Max(0, Math.Min(1, s)); v = Math.Max(0, Math.Min(1, v));
        double c = v * s, x = c * (1 - Math.Abs((h / 60) % 2 - 1)), m = v - c, r = 0, g = 0, b = 0;
        if (h < 60) { r = c; g = x; } else if (h < 120) { r = x; g = c; } else if (h < 180) { g = c; b = x; }
        else if (h < 240) { g = x; b = c; } else if (h < 300) { r = x; b = c; } else { r = c; b = x; }
        return Color.FromArgb((int)Math.Round((r + m) * 255), (int)Math.Round((g + m) * 255), (int)Math.Round((b + m) * 255));
    }

    // Palette from the cover: background from the most common colour (made dark), active from the
    // most vivid one (made bright), icons near-white with a touch of that hue, inactive muted.
    // Black-and-white covers get a neutral palette.
    static void EmitPalette()
    {
        if (art == null) { Emit("{\"palette\":null}"); return; }
        var hueCount = new double[24]; var hueVivid = new double[24];
        var sumS = new double[24]; var sumV = new double[24]; var n = new double[24];
        int colourful = 0, total = 0;
        using (var small = new Bitmap(art, new Size(40, 40)))
            for (int y = 0; y < 40; y++)
                for (int x = 0; x < 40; x++)
                {
                    var c = small.GetPixel(x, y);
                    float h = c.GetHue(), sat = c.GetSaturation(), bri = c.GetBrightness();
                    double v = Math.Max(c.R, Math.Max(c.G, c.B)) / 255.0;
                    double s = v == 0 ? 0 : (v - Math.Min(c.R, Math.Min(c.G, c.B)) / 255.0) / v;
                    total++;
                    if (s < 0.18 || v < 0.15) continue;
                    colourful++;
                    int bin = (int)(h / 15) % 24;
                    hueCount[bin] += 1; hueVivid[bin] += s * v * s * v; sumS[bin] += s; sumV[bin] += v; n[bin] += 1;
                }
        Color bg, icon, active, inactive;
        if (colourful < total * 0.06)
        {
            bg = Color.FromArgb(16, 16, 18); icon = Color.FromArgb(242, 242, 242);
            active = Color.FromArgb(255, 255, 255); inactive = Color.FromArgb(105, 105, 110);
        }
        else
        {
            // smooth bins a little so a hue split across two bins still wins
            Func<double[], int, double> sm = (a, i) => a[i] + 0.5 * (a[(i + 23) % 24] + a[(i + 1) % 24]);
            int common = 0, vivid = 0;
            for (int i = 1; i < 24; i++) { if (sm(hueCount, i) > sm(hueCount, common)) common = i; if (sm(hueVivid, i) > sm(hueVivid, vivid)) vivid = i; }
            double hc = common * 15 + 7.5, hv = vivid * 15 + 7.5;
            double sc = n[common] > 0 ? sumS[common] / n[common] : 0.5, sv = n[vivid] > 0 ? sumS[vivid] / n[vivid] : 0.7;
            bg = FromHsv(hc, Math.Min(0.75, sc * 0.9), 0.17);
            active = FromHsv(hv, Math.Max(0.55, Math.Min(0.95, sv)), 0.97);
            icon = FromHsv(hv, 0.07, 0.97);
            inactive = FromHsv(hc, 0.18, 0.52);
        }
        Readable(ref bg, ref icon, ref active, ref inactive);
        Emit("{\"palette\":{\"bg\":\"" + ToHex(bg) + "\",\"icon\":\"" + ToHex(icon) + "\",\"active\":\"" + ToHex(active) + "\",\"inactive\":\"" + ToHex(inactive) + "\"}}");
    }
    static DateTime lastVolRead = DateTime.MinValue;
    static float vol = -1; static bool muted;
    static DateTime lastGood = DateTime.MinValue;

    // player bar
    static int uiShuffle = -1, uiRepeat = -1, uiLike = -1;
    static bool uiFound = false;
    static DateTime lastUiRead = DateTime.MinValue;

    // Wait for a WinRT async call (the usual AsTask helpers need the Windows SDK's union metadata).
    static T Wait<T>(Windows.Foundation.IAsyncOperation<T> op)
    {
        var until = DateTime.Now.AddSeconds(3);
        while (op.Status == Windows.Foundation.AsyncStatus.Started && DateTime.Now < until) Thread.Sleep(2);
        if (op.Status != Windows.Foundation.AsyncStatus.Completed) throw new TimeoutException("WinRT call " + op.Status);
        return op.GetResults();
    }

    [MTAThread]
    static void Main(string[] args)
    {
        Console.OutputEncoding = new UTF8Encoding(false);
        ServicePointManager.SecurityProtocol |= SecurityProtocolType.Tls12;
        if (args.Length > 0) namesPath = args[0];
        LoadNames();
        mgr = Wait(GlobalSystemMediaTransportControlsSessionManager.RequestAsync());
        var reader = new Thread(ReadCommands) { IsBackground = true };
        reader.Start();
        new Thread(MeterLoop) { IsBackground = true }.Start();
        // Poll every 350 ms; while the title key scrolls, redraw it in between (~16 fps).
        var lastPoll = DateTime.MinValue;
        while (true)
        {
            try
            {
                lock (gate)
                {
                    if ((DateTime.Now - lastPoll).TotalMilliseconds >= 340) { lastPoll = DateTime.Now; Poll(); }
                    else if (titleScrolling) EmitTitle();
                }
            }
            catch (Exception e) { Emit("{\"error\":" + J(e.GetType().Name + ": " + e.Message) + "}"); }
            Thread.Sleep(titleScrolling ? 60 : Math.Max(10, 350 - (int)(DateTime.Now - lastPoll).TotalMilliseconds));
        }
    }

    // ---------- names file ----------
    static string namesPath;
    static DateTime namesTime;
    static Dictionary<string, string[]> names;
    static readonly Dictionary<string, string[]> DefaultNames = new Dictionary<string, string[]>
    {
        { "shuffle", new[] { "Shuffle" } },
        { "repeat", new[] { "Repeat" } },
        { "repeatOne", new[] { "Repeat one" } },
        { "options", new[] { "Show options" } },
        { "radioMenuItem", new[] { "Go to track radio" } },
        { "radioPageLabel", new[] { "Track radio" } },
        { "pagePlay", new[] { "Play" } },
        { "lyricsTab", new[] { "Lyrics" } },
    };

    static string[] N(string key)
    {
        string[] v;
        if (names != null && names.TryGetValue(key, out v) && v.Length > 0) return v;
        return DefaultNames[key];
    }

    static bool Is(string name, string key)
    {
        foreach (var n in N(key)) if (string.Equals(n, name ?? "", StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static void LoadNames()
    {
        if (namesPath == null || !File.Exists(namesPath)) return;
        var t = File.GetLastWriteTimeUtc(namesPath);
        if (t == namesTime) return;
        namesTime = t;
        try
        {
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(File.ReadAllText(namesPath));
            var n = new Dictionary<string, string[]>();
            foreach (var kv in d)
            {
                if (kv.Key.StartsWith("_")) continue;
                if (kv.Value is string) n[kv.Key] = new[] { (string)kv.Value };
                else if (kv.Value is IEnumerable) n[kv.Key] = ((IEnumerable)kv.Value).Cast<object>().Select(o => Convert.ToString(o)).ToArray();
            }
            names = n;
            barEl = null;
            Emit("{\"ui\":" + J("names loaded from " + namesPath) + "}");
        }
        catch (Exception e) { Emit("{\"error\":" + J("names file " + namesPath + ": " + e.Message) + "}"); }
    }

    // ---------- media session ----------
    static GlobalSystemMediaTransportControlsSession Session()
    {
        foreach (var s in mgr.GetSessions())
            if (s.SourceAppUserModelId.IndexOf("tidal", StringComparison.OrdinalIgnoreCase) >= 0) return s;
        return null;
    }

    static void Poll()
    {
        var s = Session();
        bool running = Process.GetProcessesByName("TIDAL").Length > 0;
        if ((DateTime.Now - lastVolRead).TotalMilliseconds > 900) { ReadVolume(); lastVolRead = DateTime.Now; LoadNames(); }
        if (s != null && s.GetPlaybackInfo().PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed) s = null;
        // Between tracks TIDAL's session closes for a moment: keep showing the last track for 3 s.
        if (s == null && (DateTime.Now - lastGood).TotalSeconds < 3) { Outputs(); return; }
        if (s != null) lastGood = DateTime.Now;
        if ((DateTime.Now - lastUiRead).TotalMilliseconds > 1000) { ReadUi(); lastUiRead = DateTime.Now; }

        string title = "", artist = "", album = "", status = "none", app = "";
        bool shuffle = false, canShuffle = false;
        if (s != null)
        {
            app = s.SourceAppUserModelId;
            var p = Wait(s.TryGetMediaPropertiesAsync());
            var pb = s.GetPlaybackInfo();
            title = p.Title ?? ""; artist = p.Artist ?? ""; album = p.AlbumTitle ?? "";
            status = pb.PlaybackStatus.ToString().ToLowerInvariant();
            shuffle = pb.IsShuffleActive ?? false;
            canShuffle = pb.Controls.IsShuffleEnabled;
            if (!canShuffle && uiShuffle >= 0) { canShuffle = true; shuffle = uiShuffle == 1; }

            var tl = s.GetTimelineProperties();
            endSec = tl.EndTime.TotalSeconds;
            posSec = tl.Position.TotalSeconds;
            if (status == "playing") posSec += (DateTimeOffset.Now - tl.LastUpdatedTime).TotalSeconds;
            posSec = Math.Max(0, endSec > 0 ? Math.Min(endSec, posSec) : posSec);

            // Album art: the new track's thumbnail can arrive a moment after its title, so until a
            // thumbnail different from the previous one shows up, keep the old art and retry
            // (consecutive tracks from one album really do share art: accepted after ~2 s).
            string key = title + "\n" + artist + "\n" + album;
            if (key != artFor) { artFor = key; artTries = 0; artCurrent = false; }
            if (!artCurrent && artTries < 20)
            {
                artTries++;
                byte[] bytes = null;
                if (p.Thumbnail != null)
                {
                    try
                    {
                        var st = Wait(p.Thumbnail.OpenReadAsync());
                        var rd = new Windows.Storage.Streams.DataReader(st);
                        uint got = Wait(rd.LoadAsync((uint)st.Size));
                        bytes = new byte[got]; rd.ReadBytes(bytes);
                        rd.Dispose(); st.Dispose();
                    }
                    catch { bytes = null; }
                }
                string hash = bytes == null ? null : Convert.ToBase64String(System.Security.Cryptography.MD5.Create().ComputeHash(bytes));
                if (bytes != null && (hash != artHash || artTries > 6))
                {
                    try
                    {
                        var b = new Bitmap(Image.FromStream(new MemoryStream(bytes)));
                        if (art != null) art.Dispose();
                        art = b; artHash = hash; artCurrent = true; artDirty = true;
                    }
                    catch { }
                }
                else if (artTries >= 20 && art != null) { art.Dispose(); art = null; artHash = null; artDirty = true; }
            }
        }
        else
        {
            endSec = 0; posSec = 0;
            if (artFor != null) { artFor = null; artHash = null; if (art != null) { art.Dispose(); art = null; } artDirty = true; }
        }
        curTitle = title; curArtist = artist; curAlbum = album; curStatus = status;
        if (demoTitle != null) { curTitle = demoTitle; curArtist = demoArtist; curStatus = "playing"; }

        string state = "{\"state\":{\"running\":" + B(running) + ",\"session\":" + B(s != null) + ",\"app\":" + J(app) +
            ",\"title\":" + J(title) + ",\"artist\":" + J(artist) + ",\"album\":" + J(album) +
            ",\"status\":" + J(status) + ",\"shuffle\":" + B(shuffle) + ",\"canShuffle\":" + B(canShuffle) +
            ",\"repeat\":" + uiRepeat + ",\"liked\":" + uiLike + ",\"ui\":" + B(uiFound) +
            ",\"volume\":" + (vol < 0 ? "-1" : Math.Round(vol * 100).ToString()) + ",\"muted\":" + B(muted) + "}}";
        if (state != lastState) { lastState = state; Emit(state); }
        Outputs();
    }

    static void Outputs()
    {
        if (artDirty) { artDirty = false; EmitArt(); EmitTiles(); EmitPalette(); }
        EmitTitle();
        if (lyrSingle || lcols * lrows > 0) { if (!lyrDemo) ReadLyrics(); EmitLyrics(); }
    }

    // ---------- lyrics (read from TIDAL's Now Playing > Lyrics view) ----------
    // The view is a stack of line buttons (click = seek) with the same left edge; TIDAL enlarges the
    // current line, so it is the one clearly wider than the typical line, whatever the window size.
    static bool lyrSingle = false;
    static int lcols = 0, lrows = 0;
    static AutomationElement lyricsPanel;
    static DateTime lastLyricsSearch = DateTime.MinValue;
    static string lyrState = "closed", lyrLine = "", lyrNext = "";
    static string lyrMsg = "Press to show lyrics";   // what a "closed" lyrics key says
    static string lyrSource = "";                     // "tidal" or "online", for the log
    static string lastLyrKey = null;
    static bool lyrDemo = false;   // test command: draw given text instead of reading TIDAL

    class LyrLine { public string text; public System.Windows.Rect r; }

    static List<LyrLine> LyricLines(AutomationElement panel)
    {
        var kids = panel.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        var lines = new List<LyrLine>();
        foreach (AutomationElement k in kids)
        {
            var r = k.Current.BoundingRectangle;
            var n = k.Current.Name ?? "";
            if (r.IsEmpty || double.IsInfinity(r.X) || r.Width < 1 || n.Trim() == "") continue;
            lines.Add(new LyrLine { text = n.Trim(), r = r });
        }
        if (lines.Count < 4) return null;
        var left = lines.GroupBy(l => (int)Math.Round(l.r.X / 3)).OrderByDescending(g => g.Count()).First();
        if (left.Count() < lines.Count * 0.6) return null;
        return lines;
    }

    static AutomationElement FindLyricsPanel(IntPtr win)
    {
        var root = AutomationElement.FromHandle(win);
        var buttons = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        RECT wr; GetWindowRect(win, out wr);
        double minW = Math.Max(150, (wr.R - wr.L) * 0.2);   // lyric lines are much wider than other buttons
        var tried = new HashSet<AutomationElement>();
        foreach (AutomationElement b in buttons)
        {
            try
            {
                var r = b.Current.BoundingRectangle;
                if (r.IsEmpty || double.IsInfinity(r.X) || r.Width < minW || string.IsNullOrEmpty(b.Current.Name)) continue;
                var p = TreeWalker.ControlViewWalker.GetParent(b);
                if (p == null || !tried.Add(p)) continue;
                if (LyricLines(p) != null) return p;
            }
            catch { }
        }
        return null;
    }

    // ---------- online lyrics fallback (LRCLIB) ----------
    // When TIDAL's lyrics screen isn't open, time-synced lyrics come from lrclib.net (free, no key),
    // looked up by title / artist / album / length, and the line is picked from the playback
    // position. Found lyrics are cached in %TEMP%\DeckTidal-lyrics so each song is fetched once.
    class TimedLine { public double t; public string text; }
    static readonly object onlineLock = new object();
    static string onlineFor = null;                 // track the lyrics below belong to
    static List<TimedLine> onlineLines = null;
    static string onlineStatus = "";                // loading | ok | none | instrumental | offline
    static DateTime onlineRetry = DateTime.MinValue;
    static readonly string LyrCache = Path.Combine(Path.GetTempPath(), "DeckTidal-lyrics");
    const double LyrLead = 0;                       // seconds to show a line early (0: LRCLIB times already lead TIDAL's highlight)

    static void Source(string src)
    {
        if (src == lyrSource) return;
        lyrSource = src;
        Emit("{\"ui\":" + J("lyrics from " + (src == "tidal" ? "TIDAL's lyrics screen" : "lrclib.net")) + "}");
    }

    static void OnlineLyrics()
    {
        if (curTitle == "") { lyrState = "closed"; lyrMsg = "Press to show lyrics"; return; }
        string key = curTitle + "\n" + curArtist + "\n" + curAlbum;
        List<TimedLine> lines; string status;
        lock (onlineLock)
        {
            if (key != onlineFor || (onlineStatus == "offline" && DateTime.Now > onlineRetry))
            {
                onlineFor = key; onlineLines = null; onlineStatus = "loading";
                string t = curTitle, a = curArtist, al = curAlbum; double d = endSec;
                ThreadPool.QueueUserWorkItem(_ => FetchLyrics(key, t, a, al, d));
            }
            lines = onlineLines; status = onlineStatus;
        }
        Source("online");
        if (status == "instrumental") { lyrState = "gap"; lyrLine = lyrNext = ""; return; }
        if (lines == null || lines.Count == 0)
        {
            lyrState = "closed";
            lyrMsg = status == "loading" ? "Finding lyrics\u2026" : status == "offline" ? "Lyrics offline" : "No synced lyrics";
            return;
        }
        double pos = posSec + (curStatus == "playing" ? LyrLead : 0);
        int i = -1;
        for (int k = 0; k < lines.Count && lines[k].t <= pos; k++) i = k;
        if (i < 0 || lines[i].text == "") { lyrState = "gap"; lyrLine = lyrNext = ""; return; }
        lyrState = "line"; lyrLine = lines[i].text; lyrNext = "";
        for (int k = i + 1; k < lines.Count; k++) if (lines[k].text != "") { lyrNext = lines[k].text; break; }
    }

    static void FetchLyrics(string key, string title, string artist, string album, double dur)
    {
        string status = "none"; List<TimedLine> lines = null;
        try
        {
            string file = Path.Combine(LyrCache, Hash(key) + ".json");
            string json = null;
            if (File.Exists(file))
            {
                json = File.ReadAllText(file, Encoding.UTF8);
                // a "not found" is retried after a day: LRCLIB gains lyrics all the time
                if (json == "none" && (DateTime.Now - File.GetLastWriteTime(file)).TotalDays > 1) json = null;
            }
            if (json == null)
            {
                json = LrclibLookup(title, artist, album, dur) ?? "none";
                Directory.CreateDirectory(LyrCache);
                File.WriteAllText(file, json, Encoding.UTF8);
            }
            if (json != "none")
            {
                var o = new JavaScriptSerializer().Deserialize<Dictionary<string, object>>(json);
                object v;
                if (o.TryGetValue("instrumental", out v) && v is bool && (bool)v) status = "instrumental";
                else if (o.TryGetValue("syncedLyrics", out v) && v is string && ((string)v).Trim() != "")
                { lines = ParseLrc((string)v); status = lines.Count > 0 ? "ok" : "none"; }
            }
        }
        catch (Exception e)
        {
            status = "offline";
            Emit("{\"error\":" + J("lyrics lookup failed: " + e.Message) + "}");
        }
        lock (onlineLock)
        {
            if (onlineFor != key) return;
            onlineLines = lines; onlineStatus = status;
            if (status == "offline") onlineRetry = DateTime.Now.AddSeconds(60);
        }
        Emit("{\"ui\":" + J("online lyrics: " + status + (lines != null ? " (" + lines.Count + " lines)" : "") + " for " + artist + " - " + title) + "}");
    }

    static string Hash(string s)
    {
        var h = System.Security.Cryptography.MD5.Create().ComputeHash(Encoding.UTF8.GetBytes(s));
        return BitConverter.ToString(h).Replace("-", "").ToLowerInvariant();
    }

    // Exact match first (LRCLIB wants the length within 2 s); then a search, trying the title
    // without "(feat. ...)" / " - Remastered" and the first of several artists, keeping the
    // result with synced lyrics whose length is closest (within 8 s).
    static string LrclibLookup(string title, string artist, string album, double dur)
    {
        string q = "track_name=" + Uri.EscapeDataString(title) + "&artist_name=" + Uri.EscapeDataString(artist);
        string got = Http("https://lrclib.net/api/get?" + q + "&album_name=" + Uri.EscapeDataString(album) +
                          (dur > 0 ? "&duration=" + Math.Round(dur) : ""));
        if (got != null && HasLyrics(got)) return got;

        string shortTitle = Regex.Replace(title, @"\s*[\(\[].*?[\)\]]|\s+-\s+.*$", "").Trim();
        string firstArtist = Regex.Split(artist, @",|&| feat\.| ft\.| x ")[0].Trim();
        var tried = new HashSet<string>();
        foreach (var t in new[] { title, shortTitle })
            foreach (var a in new[] { artist, firstArtist })
            {
                if (t == "" || a == "" || !tried.Add(t + "|" + a)) continue;
                string res = Http("https://lrclib.net/api/search?track_name=" + Uri.EscapeDataString(t) + "&artist_name=" + Uri.EscapeDataString(a));
                if (res == null) continue;
                var list = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<List<Dictionary<string, object>>>(res);
                Dictionary<string, object> best = null; double bestDiff = 9e9;
                foreach (var r in list)
                {
                    object sl, d; if (!r.TryGetValue("syncedLyrics", out sl) || !(sl is string) || ((string)sl).Trim() == "") continue;
                    double rd = r.TryGetValue("duration", out d) && d != null ? Convert.ToDouble(d) : 0;
                    double diff = dur > 0 && rd > 0 ? Math.Abs(rd - dur) : 4;
                    if (diff < bestDiff) { bestDiff = diff; best = r; }
                }
                if (best != null && bestDiff <= 8) return new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Serialize(best);
            }
        return null;
    }

    static bool HasLyrics(string json)
    {
        try
        {
            var o = new JavaScriptSerializer { MaxJsonLength = int.MaxValue }.Deserialize<Dictionary<string, object>>(json);
            object v;
            if (o.TryGetValue("instrumental", out v) && v is bool && (bool)v) return true;
            return o.TryGetValue("syncedLyrics", out v) && v is string && ((string)v).Trim() != "";
        }
        catch { return false; }
    }

    // GET; null for 404 (not found); throws for network trouble.
    static string Http(string url)
    {
        var req = (HttpWebRequest)WebRequest.Create(url);
        req.UserAgent = "DeckTidal/1.4 (Stream Deck plugin)";
        req.Timeout = 8000; req.ReadWriteTimeout = 8000;
        req.AutomaticDecompression = DecompressionMethods.GZip | DecompressionMethods.Deflate;
        try
        {
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var rd = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return rd.ReadToEnd();
        }
        catch (WebException e)
        {
            var r = e.Response as HttpWebResponse;
            if (r != null && r.StatusCode == HttpStatusCode.NotFound) return null;
            throw;
        }
    }

    // "[01:02.34] text" lines; a line can carry several time tags.
    static List<TimedLine> ParseLrc(string lrc)
    {
        var res = new List<TimedLine>();
        var tag = new Regex(@"\[(\d+):(\d+(?:[.:]\d+)?)\]");
        foreach (var raw in lrc.Split('\n'))
        {
            var ms = tag.Matches(raw);
            if (ms.Count == 0) continue;
            string text = raw.Substring(ms[ms.Count - 1].Index + ms[ms.Count - 1].Length).Trim();
            foreach (Match m in ms)
                res.Add(new TimedLine { t = int.Parse(m.Groups[1].Value) * 60 + double.Parse(m.Groups[2].Value.Replace(':', '.'), System.Globalization.CultureInfo.InvariantCulture), text = text });
        }
        return res.OrderBy(l => l.t).ToList();
    }

    static bool forceOnline = false;   // test command "lyronline 1": ignore TIDAL's lyrics screen

    static void ReadLyrics()
    {
        if (forceOnline) { OnlineLyrics(); return; }
        var win = TidalWindow();
        if (win == IntPtr.Zero) { OnlineLyrics(); return; }
        List<LyrLine> lines = null;
        if (lyricsPanel != null) { try { lines = LyricLines(lyricsPanel); } catch { } if (lines == null) lyricsPanel = null; }
        if (lyricsPanel == null && (DateTime.Now - lastLyricsSearch).TotalSeconds >= 2)
        {
            lastLyricsSearch = DateTime.Now;
            try { WakeAccessibility(win); lyricsPanel = FindLyricsPanel(win); } catch { lyricsPanel = null; }
            if (lyricsPanel != null) { try { lines = LyricLines(lyricsPanel); } catch { lyricsPanel = null; } }
        }
        if (lines == null) { OnlineLyrics(); return; }
        Source("tidal");
        var widths = lines.Select(l => l.r.Width).OrderBy(w => w).ToList();
        double median = widths[widths.Count / 2];
        int best = -1;
        for (int i = 0; i < lines.Count; i++)
            if (lines[i].r.Width > median * 1.04 && (best < 0 || lines[i].r.Width > lines[best].r.Width)) best = i;
        if (best < 0) { lyrState = "gap"; lyrLine = ""; lyrNext = ""; return; }
        lyrState = "line"; lyrLine = lines[best].text; lyrNext = best + 1 < lines.Count ? lines[best + 1].text : "";
    }

    // Open Now Playing > Lyrics in the background (the bar's first button, then the Lyrics tab).
    static string OpenLyrics()
    {
        var win = TidalWindow();
        if (win == IntPtr.Zero) return "TIDAL is not open";
        var root = AutomationElement.FromHandle(win);
        Func<AutomationElement> tab = () =>
        {
            foreach (var n in N("lyricsTab"))
            {
                var e = root.FindFirst(TreeScope.Descendants, new AndCondition(
                    new PropertyCondition(AutomationElement.NameProperty, n),
                    new PropertyCondition(AutomationElement.IsTogglePatternAvailableProperty, true)));
                if (e != null) return e;
            }
            return null;
        };
        var t = tab();
        if (t == null)
        {
            var b = FindBar(true);
            if (b == null) return "player bar not found";
            var first = b.el.FindFirst(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
            if (first == null || !Press(first)) return "could not open Now Playing";
            t = WaitFor(tab, 2500);
            if (t == null) return "no '" + N("lyricsTab")[0] + "' tab (no lyrics for this track, or names file: lyricsTab)";
        }
        if (Tog(t) == 0) { Settle(t); if (!Press(t)) return "could not press the Lyrics tab"; }
        lyricsPanel = null; lastLyricsSearch = DateTime.MinValue;
        return "ok";
    }

    // Draw text centred in a box, as large as fits (current line white, next line dimmer below).
    static void DrawLyrics(Graphics g, RectangleF box, float maxPx, float minPx)
    {
        var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Near, Trimming = StringTrimming.EllipsisWord };
        using (var white = new SolidBrush(cIcon))
        using (var grey = new SolidBrush(cInactive))
        {
            if (lyrState != "line")
            {
                string msg = lyrState == "gap" ? "\u266A" : lyrMsg;
                float px = lyrState == "gap" ? Math.Min(box.Height * 0.5f, 34) : Math.Max(minPx, Math.Min(maxPx * 0.75f, 11));
                using (var f = new Font("Segoe UI", px, FontStyle.Bold, GraphicsUnit.Pixel))
                    g.DrawString(msg, f, grey, box, new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
                return;
            }
            float size = maxPx; SizeF need = SizeF.Empty; Font font = null;
            for (; size >= minPx; size -= 0.5f)
            {
                if (font != null) font.Dispose();
                font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
                need = g.MeasureString(lyrLine, font, (int)box.Width, sf);
                if (need.Height <= box.Height * 0.98f) break;
            }
            float h = Math.Min(need.Height, box.Height);
            float nextPx = Math.Max(minPx, size * 0.72f);
            float nextH = 0;
            using (var nf = new Font("Segoe UI", nextPx, FontStyle.Regular, GraphicsUnit.Pixel))
            {
                if (lyrNext != "") nextH = g.MeasureString(lyrNext, nf, (int)box.Width, sf).Height;
                bool showNext = lyrNext != "" && h + 2 + nf.GetHeight() <= box.Height;
                float total = showNext ? Math.Min(box.Height, h + 2 + nextH) : h;
                float y = box.Y + (box.Height - total) / 2;
                g.DrawString(lyrLine, font, white, new RectangleF(box.X, y, box.Width, h), sf);
                if (showNext) g.DrawString(lyrNext, nf, grey, new RectangleF(box.X, y + h + 2, box.Width, box.Bottom - (y + h + 2)), sf);
            }
            font.Dispose();
        }
    }

    // Split lyrics: words are laid out key by key, so none is cut by a key edge. A word that would
    // cross an edge starts on the next key; each key's words are centred on that key; lines run
    // across the keys, then down. The text shrinks until every word fits on a key (a single word
    // wider than a key at the smallest size is the only thing that can still run over).
    class Placed { public string w; public float x; public int line, tile; public float width; }

    static readonly StringFormat Typo = MakeTypo();
    static StringFormat MakeTypo()
    {
        var f = (StringFormat)StringFormat.GenericTypographic.Clone();
        f.FormatFlags |= StringFormatFlags.MeasureTrailingSpaces | StringFormatFlags.NoWrap;
        return f;
    }

    static float TextW(Graphics g, string t, Font f) { return g.MeasureString(t, f, PointF.Empty, Typo).Width; }

    static List<Placed> FlowTiles(Graphics g, string text, Font f, int cols, int maxLines, bool force, out int lines)
    {
        lines = 0;
        const float pad = 3;
        float avail = KEY - 2 * pad, sp = TextW(g, " ", f);
        var list = new List<Placed>();
        int line = 0, tile = 0; float x = 0; bool empty = true;
        foreach (var w in text.Split(new[] { ' ' }, StringSplitOptions.RemoveEmptyEntries))
        {
            float ww = TextW(g, w, f);
            if (ww > avail && !force) return null;
            if (!empty && x + sp + ww > avail)
            {
                tile++; x = 0; empty = true;
                if (tile >= cols) { tile = 0; line++; }
            }
            if (ww > avail && !empty) { tile++; x = 0; empty = true; if (tile >= cols) { tile = 0; line++; } }
            if (line >= maxLines) return null;
            float at = empty ? 0 : x + sp;
            list.Add(new Placed { w = w, x = at, line = line, tile = tile, width = ww });
            x = at + ww; empty = false;
            if (ww > avail)
            {
                // too long for one key even at the smallest size: let it run over the following keys
                int span = (int)Math.Ceiling((ww + 2 * pad) / KEY);
                tile += span - 1; x = avail;
                if (tile >= cols) { tile = cols - 1; }
            }
        }
        lines = line + 1;
        return list;
    }

    // Lines sit in slots: each row of keys holds the same number of lines, so no line is cut by
    // the edge between two rows of keys either. Each key row's lines are centred in that row.
    static void DrawSplitLyrics(Graphics g, int cols, int rows, float maxPx, float minPx)
    {
        const float pad = 3;
        Font font = null; List<Placed> main = null; int lines = 0; float lh = 0; int lpr = 1;
        for (float size = maxPx; size >= minPx; size -= 0.5f)
        {
            if (font != null) font.Dispose();
            font = new Font("Segoe UI", size, FontStyle.Bold, GraphicsUnit.Pixel);
            lh = font.GetHeight(g);
            lpr = Math.Max(1, (int)((KEY - 2 * pad) / lh));
            main = FlowTiles(g, lyrLine, font, cols, rows * lpr, size - 0.5f < minPx, out lines);
            if (main != null) break;
        }
        if (main == null) { font.Dispose(); return; }
        List<Placed> next = null; int nlines = 0; Font nf = null;
        int free = rows * lpr - lines;
        if (lyrNext != "" && free >= 1)
        {
            nf = new Font("Segoe UI", Math.Max(minPx, font.Size * 0.72f), FontStyle.Regular, GraphicsUnit.Pixel);
            next = FlowTiles(g, lyrNext, nf, cols, free, false, out nlines);
            if (next != null) foreach (var p in next) p.line += lines;
        }
        int total = lines + (next != null ? nlines : 0);
        Func<int, float> slotY = line =>
        {
            int r = line / lpr;
            int used = Math.Min(lpr, total - r * lpr);
            return r * KEY + pad + ((KEY - 2 * pad) - used * lh) / 2 + (line - r * lpr) * lh;
        };
        using (var white = new SolidBrush(cIcon))
        using (var grey = new SolidBrush(cInactive))
        {
            DrawPlaced(g, main, font, white, slotY, 0);
            if (next != null) DrawPlaced(g, next, nf, grey, slotY, (lh - nf.GetHeight(g)) / 2);
        }
        font.Dispose();
        if (nf != null) nf.Dispose();
    }

    static void DrawPlaced(Graphics g, List<Placed> words, Font f, Brush br, Func<int, float> slotY, float dy)
    {
        const float pad = 3;
        foreach (var grp in words.GroupBy(p => new { p.line, p.tile }))
        {
            float used = grp.Max(p => p.x + p.width);
            float off = Math.Max(0, (KEY - 2 * pad - used) / 2);
            foreach (var p in grp)
                g.DrawString(p.w, f, br, grp.Key.tile * KEY + pad + off + p.x, slotY(grp.Key.line) + dy, Typo);
        }
    }

    static void EmitLyrics()
    {
        string key = lyrState + "\n" + lyrLine + "\n" + lyrNext + "\n" + lyrMsg + "\n" + lyrSingle + lcols + "x" + lrows;
        if (key == lastLyrKey) return;
        lastLyrKey = key;
        if (lyrSingle)
            using (var bmp = new Bitmap(KEY, KEY, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(bmp))
                {
                    g.Clear(cBg); g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    DrawLyrics(g, new RectangleF(2, 2, KEY - 4, KEY - 4), 15, 8);
                }
                Emit("{\"lyrImg\":\"" + Png(bmp) + "\"}");
            }
        if (lcols * lrows > 0)
        {
            // Keys side by side with no gap between them, so no letters are lost behind the bezels.
            int tw = lcols * KEY, th = lrows * KEY;
            var sb = new StringBuilder("{\"lyrTiles\":[");
            using (var big = new Bitmap(tw, th, PixelFormat.Format24bppRgb))
            {
                using (var g = Graphics.FromImage(big))
                {
                    g.Clear(cBg); g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
                    if (lyrState == "line") DrawSplitLyrics(g, lcols, lrows, Math.Min(26, th * 0.34f), 8);
                    else DrawLyrics(g, new RectangleF(4, 3, tw - 8, th - 6), Math.Min(26, th * 0.34f), 9);
                }
                for (int r = 0; r < lrows; r++)
                    for (int c = 0; c < lcols; c++)
                        using (var tile = big.Clone(new Rectangle(c * KEY, r * KEY, KEY, KEY), PixelFormat.Format24bppRgb))
                        {
                            if (r + c > 0) sb.Append(',');
                            sb.Append('"').Append(Png(tile)).Append('"');
                        }
            }
            sb.Append("],\"cols\":").Append(lcols).Append(",\"rows\":").Append(lrows).Append('}');
            Emit(sb.ToString());
        }
    }

    // ---------- key images ----------
    static Bitmap Cover(int w, int h)
    {
        var big = new Bitmap(w, h, PixelFormat.Format24bppRgb);
        using (var g = Graphics.FromImage(big))
        {
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Black);
            float sc = Math.Max((float)w / art.Width, (float)h / art.Height);
            float aw = art.Width * sc, ah = art.Height * sc;
            using (var ia = new ImageAttributes())
            {
                ia.SetWrapMode(WrapMode.TileFlipXY);
                g.DrawImage(art, new Rectangle((int)Math.Round((w - aw) / 2), (int)Math.Round((h - ah) / 2), (int)Math.Round(aw), (int)Math.Round(ah)),
                    0, 0, art.Width, art.Height, GraphicsUnit.Pixel, ia);
            }
        }
        return big;
    }

    static string Png(Bitmap b)
    {
        using (var ms = new MemoryStream()) { b.Save(ms, ImageFormat.Png); return Convert.ToBase64String(ms.ToArray()); }
    }

    // The whole cover on one key.
    static void EmitArt()
    {
        if (art == null) { Emit("{\"art\":null}"); return; }
        using (var b = Cover(KEY, KEY)) Emit("{\"art\":\"" + Png(b) + "\"}");
    }

    // The cover cut into cols×rows key images. The pixels behind the gaps between keys are
    // skipped, so the cover lines up across the keys.
    static void EmitTiles()
    {
        if (cols * rows == 0) return;
        if (art == null) { Emit("{\"tiles\":null}"); return; }
        int tw = cols * KEY + (cols - 1) * gap, th = rows * KEY + (rows - 1) * gap;
        var sb = new StringBuilder("{\"tiles\":[");
        using (var big = Cover(tw, th))
            for (int r = 0; r < rows; r++)
                for (int c = 0; c < cols; c++)
                    using (var tile = big.Clone(new Rectangle(c * (KEY + gap), r * (KEY + gap), KEY, KEY), PixelFormat.Format24bppRgb))
                    {
                        if (r + c > 0) sb.Append(',');
                        sb.Append('"').Append(Png(tile)).Append('"');
                    }
        sb.Append("],\"cols\":").Append(cols).Append(",\"rows\":").Append(rows).Append('}');
        Emit(sb.ToString());
    }

    static string Clock(double s)
    {
        int t = (int)s;
        return (t / 60) + ":" + (t % 60).ToString("00");
    }

    // Title, artist, time and a progress bar on one key.
    // Title key: title and artist on one line each; one too long for the key scrolls sideways
    // (pause at the start, then a loop) while the track plays. Then time and a progress bar.
    static bool titleScrolling = false;
    static string demoTitle = null, demoArtist = null;   // test command "titledemo <title>|<artist>"
    static string scrollFor = null;
    static DateTime scrollStart = DateTime.Now;
    const float ScrollPause = 1.6f, ScrollSpeed = 22f, ScrollGap = 26f;

    // Draws text in [x0, x0+w] at y: centred if it fits, else scrolled. Returns true if it scrolls.
    static bool DrawLine(Graphics g, string text, Font f, Brush br, float x0, float w, float y, double t, bool move)
    {
        float tw = TextW(g, text, f);
        if (tw <= w) { g.DrawString(text, f, br, x0 + (w - tw) / 2, y, Typo); return false; }
        float dist = tw + ScrollGap, period = ScrollPause + dist / ScrollSpeed;
        float off = 0;
        if (move) { float ph = (float)(t % period); off = ph < ScrollPause ? 0 : (ph - ScrollPause) * ScrollSpeed; }
        var clip = g.Clip;
        g.SetClip(new RectangleF(x0, y - 2, w, f.GetHeight(g) + 4));
        g.DrawString(text, f, br, x0 - off, y, Typo);
        g.DrawString(text, f, br, x0 - off + dist, y, Typo);
        g.Clip = clip;
        return true;
    }

    static void EmitTitle()
    {
        if (!wantTitle) { titleScrolling = false; return; }
        string png;
        string key = curTitle + "\n" + curArtist;
        if (key != scrollFor) { scrollFor = key; scrollStart = DateTime.Now; }
        bool playing = curStatus == "playing";
        if (!playing) scrollStart = DateTime.Now;           // paused: back to the start, no animation
        double t = (DateTime.Now - scrollStart).TotalSeconds;
        bool scrolls = false;
        using (var bmp = new Bitmap(KEY, KEY, PixelFormat.Format24bppRgb))
        {
            using (var g = Graphics.FromImage(bmp))
            {
                g.Clear(cBg);
                g.TextRenderingHint = TextRenderingHint.AntiAlias;
                g.SmoothingMode = SmoothingMode.AntiAlias;
                if (curTitle == "")
                {
                    using (var f = new Font("Segoe UI", 11f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var br = new SolidBrush(cInactive))
                        g.DrawString("TIDAL", f, br, new RectangleF(0, 0, KEY, KEY), new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center });
                }
                else
                {
                    using (var ft = new Font("Segoe UI", 14f, FontStyle.Bold, GraphicsUnit.Pixel))
                    using (var fa = new Font("Segoe UI", 11f, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var fc = new Font("Segoe UI", 9.5f, FontStyle.Regular, GraphicsUnit.Pixel))
                    using (var white = new SolidBrush(cIcon))
                    using (var grey = new SolidBrush(Mix(cIcon, cBg, 0.72f)))
                    using (var dim = new SolidBrush(cInactive))
                    {
                        scrolls |= DrawLine(g, curTitle, ft, white, 4, KEY - 8, 6, t, playing);
                        scrolls |= DrawLine(g, curArtist, fa, grey, 4, KEY - 8, 26, t, playing);
                        if (endSec > 0)
                        {
                            string clock = Clock(posSec) + " / " + Clock(endSec);
                            g.DrawString(clock, fc, dim, (KEY - TextW(g, clock, fc)) / 2, 46, Typo);
                            using (var track = new SolidBrush(Mix(cInactive, cBg, 0.35f)))
                            using (var fill = new SolidBrush(cActive))
                            {
                                g.FillRectangle(track, 6, 62, KEY - 12, 3);
                                g.FillRectangle(fill, 6, 62, (float)((KEY - 12) * Math.Min(1, posSec / endSec)), 3);
                            }
                        }
                    }
                }
            }
            png = Png(bmp);
        }
        titleScrolling = scrolls && playing;
        if (png != lastTitleImg) { lastTitleImg = png; Emit("{\"titleImg\":\"" + png + "\"}"); }
    }

    // ---------- commands ----------
    static void ReadCommands()
    {
        string line;
        while ((line = Console.ReadLine()) != null)
        {
            var a = line.Trim().Split(' ');
            if (a.Length == 0 || a[0] == "") continue;
            try
            {
                lock (gate)
                {
                    var s = Session();
                    switch (a[0])
                    {
                        case "playpause": if (s != null) Wait(s.TryTogglePlayPauseAsync()); break;
                        case "next": if (s != null) Wait(s.TrySkipNextAsync()); break;
                        case "seek": Seek(s, double.Parse(a[1], System.Globalization.CultureInfo.InvariantCulture)); break;
                        case "caps":
                            if (s != null) { var c = s.GetPlaybackInfo().Controls; Emit("{\"caps\":{\"position\":" + B(c.IsPlaybackPositionEnabled) + ",\"next\":" + B(c.IsNextEnabled) + ",\"rewind\":" + B(c.IsRewindEnabled) + ",\"ff\":" + B(c.IsFastForwardEnabled) + "}}"); }
                            break;
                        case "prev": if (s != null) Wait(s.TrySkipPreviousAsync()); break;
                        case "shuffle":
                            if (s != null && s.GetPlaybackInfo().Controls.IsShuffleEnabled) { var pb = s.GetPlaybackInfo(); Wait(s.TryChangeShuffleActiveAsync(!(pb.IsShuffleActive ?? false))); }
                            else Emit("{\"press\":" + J("shuffle: " + PressBar("shuffle")) + "}");
                            break;
                        case "repeat": case "like": Emit("{\"press\":" + J(a[0] + ": " + PressBar(a[0])) + "}"); break;
                        case "vol": ChangeVolume(int.Parse(a[1]) / 100f); lastVolRead = DateTime.MinValue; break;
                        case "mute": ToggleMute(); lastVolRead = DateTime.MinValue; break;
                        case "layout":
                            cols = Math.Max(0, Math.Min(5, int.Parse(a[1]))); rows = Math.Max(0, Math.Min(5, int.Parse(a[2])));
                            gap = Math.Max(0, Math.Min(80, int.Parse(a[3]))); artDirty = true; break;
                        case "palettetest":   // test: palette for an image file
                            { var b = new Bitmap(Image.FromFile(line.Substring(12).Trim())); if (art != null) art.Dispose(); art = b; EmitPalette(); } break;
                        case "titledemo": { var parts = line.Substring(10).Split('|'); demoTitle = parts[0]; demoArtist = parts.Length > 1 ? parts[1] : ""; } break;
                        case "meterraw": meterRaw = a.Length > 1 && a[1] == "1"; break;
                        case "meter": wantMeter = a.Length > 1 && a[1] == "1"; break;
                        case "lyronline": forceOnline = a.Length > 1 && a[1] == "1"; lastLyrKey = null; break;
                        case "colors":
                            cBg = Hex(a[1]); cIcon = Hex(a[2]); cActive = Hex(a[3]); cInactive = Hex(a[4]);
                            lastTitleImg = null; lastLyrKey = null; break;
                        case "title": wantTitle = a.Length > 1 && a[1] == "1"; lastTitleImg = null; break;
                        case "lyrics":
                            lyrSingle = a[1] == "1";
                            lcols = Math.Max(0, Math.Min(5, int.Parse(a[2]))); lrows = Math.Max(0, Math.Min(3, int.Parse(a[3])));
                            lastLyrKey = null; break;
                        case "lyrdemo":
                            { var parts = line.Substring(8).Split('|'); lyrDemo = true; lyrState = "line"; lyrLine = parts[0]; lyrNext = parts.Length > 1 ? parts[1] : ""; lastLyrKey = null; }
                            break;
                        case "lyricsopen": Emit("{\"press\":" + J("lyrics: " + OpenLyrics()) + "}"); break;
                        case "refresh": lastState = ""; lastTitleImg = null; lastLyrKey = null; artDirty = true; break;
                        case "focus": Focus(); break;
                        case "radio": Emit("{\"radio\":" + J(TrackRadio(s, a.Length > 1 && a[1] == "dry")) + "}"); break;
                    }
                    Poll();
                }
            }
            catch (Exception e) { Emit("{\"error\":" + J(a[0] + ": " + e.Message) + "}"); }
        }
        Environment.Exit(0);
    }

    // ---------- window ----------
    [DllImport("user32.dll")] static extern bool SetForegroundWindow(IntPtr h);
    [DllImport("user32.dll")] static extern bool ShowWindow(IntPtr h, int cmd);
    [DllImport("user32.dll")] static extern bool IsIconic(IntPtr h);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);
    [DllImport("user32.dll")] static extern bool EnumChildWindows(IntPtr parent, EnumProc cb, IntPtr l);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder sb, int n);
    [DllImport("oleacc.dll")] static extern int AccessibleObjectFromWindow(IntPtr h, uint id, ref Guid iid, [MarshalAs(UnmanagedType.IUnknown)] out object o);
    [DllImport("user32.dll")] static extern bool PostMessage(IntPtr h, uint m, IntPtr w, IntPtr l);
    [DllImport("user32.dll")] static extern bool ScreenToClient(IntPtr h, ref POINT p);
    [DllImport("user32.dll")] static extern bool GetClientRect(IntPtr h, out RECT r);
    delegate bool EnumProc(IntPtr h, IntPtr l);
    [StructLayout(LayoutKind.Sequential)] struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    static IntPtr TidalWindow()
    {
        return Process.GetProcessesByName("TIDAL").Select(p => p.MainWindowHandle).FirstOrDefault(h => h != IntPtr.Zero);
    }

    // Jump within the track by d seconds, through the media session (no window involved).
    static void Seek(GlobalSystemMediaTransportControlsSession s, double d)
    {
        if (s == null) return;
        double target = Math.Max(0, posSec + d);
        if (endSec > 0 && target > endSec - 1) target = endSec - 1;
        bool ok = false;
        try { ok = Wait(s.TryChangePlaybackPositionAsync((long)(target * 10000000))); } catch { }
        if (ok) posSec = target;
        Emit("{\"press\":" + J("seek " + (d > 0 ? "+" : "") + d + "s -> " + Clock(target) + (ok ? "" : " (refused)")) + "}");
    }

    // Bring TIDAL's window to the front; start TIDAL if it isn't running or has no window (tray).
    static void Focus()
    {
        var win = TidalWindow();
        if (win == IntPtr.Zero)
        {
            var exe = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "TIDAL", "TIDAL.exe");
            if (File.Exists(exe)) Process.Start(new ProcessStartInfo(exe) { UseShellExecute = true });
            return;
        }
        if (IsIconic(win)) ShowWindow(win, 9 /*restore*/);
        // Windows only lets the app the user is using take the foreground; a tap of Alt counts as that.
        keybd_event(0x12, 0, 0, UIntPtr.Zero); keybd_event(0x12, 0, 2, UIntPtr.Zero);
        SetForegroundWindow(win);
    }

    static IntPtr RenderWidget(IntPtr win)
    {
        IntPtr found = IntPtr.Zero;
        EnumChildWindows(win, (h, l) =>
        {
            var sb = new StringBuilder(64); GetClassName(h, sb, 64);
            if (sb.ToString() == "Chrome_RenderWidgetHostHWND") { found = h; return false; }
            return true;
        }, IntPtr.Zero);
        return found;
    }

    // Chromium builds its accessibility tree only once something asks for it.
    static void WakeAccessibility(IntPtr win)
    {
        var rw = RenderWidget(win);
        if (rw == IntPtr.Zero) return;
        var iid = new Guid("618736e0-3c3d-11cf-810c-00aa00389b71"); object o;
        AccessibleObjectFromWindow(rw, 0xFFFFFFFC, ref iid, out o);
        if (o != null) Marshal.ReleaseComObject(o);
    }

    // A click posted to TIDAL's page: the window isn't raised or focused. False if it can't be
    // done (TIDAL minimized, button off screen).
    static bool PostClick(AutomationElement e)
    {
        var win = TidalWindow();
        if (win == IntPtr.Zero || IsIconic(win)) return false;
        var rw = RenderWidget(win);
        if (rw == IntPtr.Zero) return false;
        var r = e.Current.BoundingRectangle;
        if (r.IsEmpty || r.Width < 2 || double.IsInfinity(r.X)) return false;
        var pt = new POINT { X = (int)(r.X + r.Width / 2), Y = (int)(r.Y + r.Height / 2) };
        ScreenToClient(rw, ref pt);
        RECT cr; GetClientRect(rw, out cr);
        if (pt.X < 0 || pt.Y < 0 || pt.X >= cr.R || pt.Y >= cr.B) return false;
        var l = (IntPtr)((pt.Y << 16) | (pt.X & 0xFFFF));
        PostMessage(rw, 0x200 /*WM_MOUSEMOVE*/, IntPtr.Zero, l);
        PostMessage(rw, 0x201 /*WM_LBUTTONDOWN*/, (IntPtr)1, l);
        PostMessage(rw, 0x202 /*WM_LBUTTONUP*/, IntPtr.Zero, l);
        return true;
    }

    static void PostKey(int vk)
    {
        var win = TidalWindow(); if (win == IntPtr.Zero) return;
        var rw = RenderWidget(win); if (rw == IntPtr.Zero) return;
        PostMessage(rw, 0x100, (IntPtr)vk, (IntPtr)0x00010001);
        PostMessage(rw, 0x101, (IntPtr)vk, unchecked((IntPtr)(int)0xC0010001));
    }

    static bool Press(AutomationElement e)
    {
        if (PostClick(e)) return true;
        object pat;
        if (e.TryGetCurrentPattern(InvokePattern.Pattern, out pat)) { ((InvokePattern)pat).Invoke(); return true; }
        if (e.TryGetCurrentPattern(TogglePattern.Pattern, out pat)) { ((TogglePattern)pat).Toggle(); return true; }
        return false;
    }

    // ---------- player bar ----------
    class Bar { public AutomationElement el, like, options, shuffle, prev, play, next, repeat; }
    static AutomationElement barEl;
    static DateTime lastBarSearch = DateTime.MinValue;

    static bool IsToggle(AutomationElement e)
    {
        return (bool)e.GetCurrentPropertyValue(AutomationElement.IsTogglePatternAvailableProperty);
    }

    static bool InWindow(AutomationElement e, IntPtr win)
    {
        RECT wr; GetWindowRect(win, out wr);
        var r = e.Current.BoundingRectangle;
        return !r.IsEmpty && r.X >= wr.L - 2 && r.Y >= wr.T - 2 && r.Right <= wr.R + 2 && r.Bottom <= wr.B + 2;
    }

    static Bar ReadBar(AutomationElement el)
    {
        var kids = el.FindAll(TreeScope.Children, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button));
        var list = new List<AutomationElement>(); var tog = new List<bool>();
        foreach (AutomationElement k in kids) { list.Add(k); tog.Add(IsToggle(k)); }
        for (int i = 0; i + 4 < list.Count; i++)
        {
            if (!(tog[i] && !tog[i + 1] && !tog[i + 2] && !tog[i + 3] && tog[i + 4])) continue;
            var b = new Bar { el = el, shuffle = list[i], prev = list[i + 1], play = list[i + 2], next = list[i + 3], repeat = list[i + 4] };
            if (i >= 1 && !tog[i - 1]) b.options = list[i - 1];
            // Like is the nearest toggle before "Show options" (radio/mix tracks have a Block button in between).
            if (b.options != null)
                for (int j = i - 2; j >= Math.Max(0, i - 4); j--) if (tog[j]) { b.like = list[j]; break; }
            return b;
        }
        return null;
    }

    static Bar FindBar(bool force)
    {
        var win = TidalWindow();
        if (win == IntPtr.Zero) { barEl = null; return null; }
        if (barEl != null)
        {
            try { var b = ReadBar(barEl); if (b != null && InWindow(b.shuffle, win)) return b; } catch { }
            barEl = null;
        }
        if (!force && (DateTime.Now - lastBarSearch).TotalSeconds < 4) return null;
        lastBarSearch = DateTime.Now;
        WakeAccessibility(win);
        var root = AutomationElement.FromHandle(win);
        var toggles = root.FindAll(TreeScope.Descendants, new AndCondition(
            new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button),
            new PropertyCondition(AutomationElement.IsTogglePatternAvailableProperty, true)));
        // Toggles named like Shuffle/Repeat first (quick), then every other toggle's parent, so the
        // bar is still found if TIDAL renames its buttons. Hidden copies of the bar are skipped.
        var order = toggles.Cast<AutomationElement>()
            .OrderBy(t => (Is(t.Current.Name, "shuffle") || Is(t.Current.Name, "repeat")) ? 0 : 1).ToList();
        var tried = new HashSet<AutomationElement>();
        foreach (var t in order)
        {
            try
            {
                var p = TreeWalker.ControlViewWalker.GetParent(t);
                if (p == null || !tried.Add(p)) continue;
                var b = ReadBar(p);
                if (b != null && InWindow(b.shuffle, win)) { barEl = p; return b; }
            }
            catch { }
        }
        return null;
    }

    static int Tog(AutomationElement e)
    {
        return ((TogglePattern)e.GetCurrentPattern(TogglePattern.Pattern)).Current.ToggleState == ToggleState.On ? 1 : 0;
    }

    // Repeat: off, on (all), or on with another name ("Repeat one").
    static int RepeatMode(AutomationElement e)
    {
        if (Tog(e) == 0) return 0;
        var n = e.Current.Name ?? "";
        if (Is(n, "repeatOne")) return 2;
        if (Is(n, "repeat")) return 1;
        var l = n.ToLowerInvariant();
        return l.Contains("one") || l.Contains("1") ? 2 : 1;
    }

    static int RoleState(Bar b, string role)
    {
        switch (role)
        {
            case "shuffle": return Tog(b.shuffle);
            case "repeat": return RepeatMode(b.repeat);
            case "like": return b.like == null ? -1 : Tog(b.like);
        }
        return -1;
    }

    static void ReadUi()
    {
        Bar b = null;
        try { b = FindBar(false); } catch { barEl = null; }
        bool was = uiFound;
        uiFound = b != null;
        if (b == null) { uiShuffle = uiRepeat = uiLike = -1; }
        else
        {
            try { uiShuffle = RoleState(b, "shuffle"); uiRepeat = RoleState(b, "repeat"); uiLike = RoleState(b, "like"); }
            catch { barEl = null; uiShuffle = uiRepeat = uiLike = -1; }
        }
        if (was != uiFound && TidalWindow() != IntPtr.Zero)
            Emit("{\"ui\":" + J(uiFound ? "player bar found" + (b.like == null ? " (no like button)" : "") : "player bar NOT found: shuffle, repeat, like and radio need it") + "}");
    }

    static string PressBar(string role)
    {
        var b = FindBar(true);
        if (b == null) return "player bar not found";
        var e = role == "shuffle" ? b.shuffle : role == "repeat" ? b.repeat : b.like;
        if (e == null) return role + " button not found";
        int before = RoleState(b, role);
        if (!PostClick(e))
        {
            // TIDAL minimized: the accessibility action works, but it brings TIDAL to the front.
            object pat;
            if (e.TryGetCurrentPattern(TogglePattern.Pattern, out pat)) ((TogglePattern)pat).Toggle();
            else return "could not press " + role;
        }
        for (int k = 0; k < 20; k++)
        {
            Thread.Sleep(50);
            try { var nb = ReadBar(b.el); if (nb != null && RoleState(nb, role) != before) break; } catch { }
        }
        lastUiRead = DateTime.MinValue;
        ReadUi();
        return "ok";
    }

    // ---------- Go to track radio ----------
    // Same steps as by hand, as background clicks: the playing track's "Show options" (the plain
    // button right before Shuffle), the menu's "Go to track radio", then that page's Play.
    static AutomationElement WaitFor(Func<AutomationElement> find, int ms)
    {
        var until = DateTime.Now.AddMilliseconds(ms);
        while (true)
        {
            AutomationElement e = null;
            try { e = find(); } catch { }
            if (e != null || DateTime.Now > until) return e;
            Thread.Sleep(100);
        }
    }

    // Menus are laid out in one place first and then moved next to their button: click only once it stays put.
    static bool Settle(AutomationElement e)
    {
        try
        {
            var last = e.Current.BoundingRectangle;
            for (int i = 0; i < 20; i++)
            {
                Thread.Sleep(90);
                var r = e.Current.BoundingRectangle;
                if (r == last && i >= 1) return true;
                last = r;
            }
        }
        catch { }
        return false;
    }

    static AutomationElement FindRadioItem(AutomationElement root)
    {
        foreach (var n in N("radioMenuItem"))
        {
            var e = root.FindFirst(TreeScope.Descendants, new PropertyCondition(AutomationElement.NameProperty, n));
            if (e != null) return e;
        }
        return null;
    }

    static bool StartsWithAny(string s, string key)
    {
        foreach (var n in N(key)) if (s.StartsWith(n, StringComparison.OrdinalIgnoreCase)) return true;
        return false;
    }

    static string TrackRadio(GlobalSystemMediaTransportControlsSession s, bool dry)
    {
        var win = TidalWindow();
        if (win == IntPtr.Zero) return "TIDAL is not open";
        if (IsIconic(win)) { ShowWindow(win, 4 /*show, no activate*/); Thread.Sleep(400); }
        string title = "";
        if (s != null) { try { title = Wait(s.TryGetMediaPropertiesAsync()).Title ?? ""; } catch { } }
        var root = AutomationElement.FromHandle(win);
        var b = FindBar(true);
        if (b == null) return "player bar not found";
        if (b.options == null) return "options button not found";
        if (!Press(b.options)) return "could not open the options menu";
        var go = WaitFor(() => FindRadioItem(root), 2000);
        if (go == null) { PostKey(0x1B); return "no '" + N("radioMenuItem")[0] + "' in the menu (names file: radioMenuItem)"; }
        if (!Settle(go)) { PostKey(0x1B); return "menu kept moving"; }
        if (!Press(go)) return "could not press the radio menu item";

        // The radio page: the track's title with a "Track radio · <artist>" line under it, and a row
        // of page buttons below (Play, Shuffle, Add, Share, More). Play is the row's first button.
        AutomationElement play = null;
        WaitFor(() =>
        {
            var texts = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Text));
            AutomationElement sub = null, head = null;
            foreach (AutomationElement t in texts)
                if (StartsWithAny(t.Current.Name ?? "", "radioPageLabel")) sub = t;
            if (title != "")
                foreach (AutomationElement t in texts)
                {
                    if (t.Current.Name != title) continue;
                    var r = t.Current.BoundingRectangle;
                    if (sub == null || (r.Y < sub.Current.BoundingRectangle.Y && sub.Current.BoundingRectangle.Y - r.Y < 120)) { head = t; break; }
                }
            var anchor = sub ?? head;
            if (anchor == null || (title != "" && head == null)) return null;   // not there yet / still an older radio page
            var ar = anchor.Current.BoundingRectangle;
            var buttons = root.FindAll(TreeScope.Descendants, new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button))
                .Cast<AutomationElement>()
                .Select(x => new { e = x, r = x.Current.BoundingRectangle })
                .Where(x => !x.r.IsEmpty && x.r.Y > ar.Y && x.r.Y - ar.Y < 300 && x.r.X >= ar.X - 400)
                .ToList();
            // Rows of 4+ buttons (the sidebar's playlist Play buttons are left of the page and alone).
            foreach (var row in buttons.GroupBy(x => (int)Math.Round(x.r.Y / 12)).OrderBy(gr => gr.Key))
            {
                var items = row.OrderBy(x => x.r.X).ToList();
                if (items.Count < 4) continue;
                var named = items.FirstOrDefault(x => N("pagePlay").Any(n => string.Equals(n, x.e.Current.Name, StringComparison.OrdinalIgnoreCase)));
                play = (named ?? items[0]).e;
                return play;
            }
            return null;
        }, 5000);
        if (play == null) return "radio page opened, Play not found";
        Settle(play);
        if (dry) { var pr = play.Current.BoundingRectangle; return "dry: would press '" + play.Current.Name + "' at " + (int)pr.X + "," + (int)pr.Y; }
        if (!Press(play)) return "could not press Play";
        return "ok";
    }

    // ---------- volume mixer (Core Audio) ----------
    static List<ISimpleAudioVolume> TidalVolumes(List<object> toRelease)
    {
        var pids = new HashSet<uint>(Process.GetProcessesByName("TIDAL").Select(p => (uint)p.Id));
        var result = new List<ISimpleAudioVolume>();
        if (pids.Count == 0) return result;
        var en = (IMMDeviceEnumerator)new MMDeviceEnumerator();
        toRelease.Add(en);
        IMMDeviceCollection devs;
        en.EnumAudioEndpoints(0 /*render*/, 1 /*active*/, out devs);
        toRelease.Add(devs);
        uint n; devs.GetCount(out n);
        for (uint i = 0; i < n; i++)
        {
            IMMDevice dev; devs.Item(i, out dev); toRelease.Add(dev);
            var iid = typeof(IAudioSessionManager2).GUID;
            object o; dev.Activate(ref iid, 23, IntPtr.Zero, out o); toRelease.Add(o);
            var sm = (IAudioSessionManager2)o;
            IAudioSessionEnumerator se; sm.GetSessionEnumerator(out se); toRelease.Add(se);
            int count; se.GetCount(out count);
            for (int k = 0; k < count; k++)
            {
                IAudioSessionControl2 ctl; se.GetSession(k, out ctl); toRelease.Add(ctl);
                uint pid; ctl.GetProcessId(out pid);
                if (pids.Contains(pid)) result.Add((ISimpleAudioVolume)ctl);
            }
        }
        return result;
    }

    // ---------- loudness meter for the wave strip ----------
    // TIDAL's own audio sessions report their peak level (Windows 10 has no per-app capture).
    // Read every 10 ms, the loudest of each 50 ms becomes one sample, sent as 0..1 on a dB scale.
    static readonly Queue<double> recentDb = new Queue<double>();
    static volatile bool wantMeter = false, meterRaw = false;   // meterraw: test output of every read

    static List<IAudioMeterInformation> TidalMeters(List<object> toRelease)
    {
        var pids = new HashSet<uint>(Process.GetProcessesByName("TIDAL").Select(p => (uint)p.Id));
        var result = new List<IAudioMeterInformation>();
        if (pids.Count == 0) return result;
        var en = (IMMDeviceEnumerator)new MMDeviceEnumerator(); toRelease.Add(en);
        IMMDeviceCollection devs; en.EnumAudioEndpoints(0, 1, out devs); toRelease.Add(devs);
        uint n; devs.GetCount(out n);
        for (uint i = 0; i < n; i++)
        {
            IMMDevice dev; devs.Item(i, out dev); toRelease.Add(dev);
            var iid = typeof(IAudioSessionManager2).GUID;
            object o; dev.Activate(ref iid, 23, IntPtr.Zero, out o); toRelease.Add(o);
            IAudioSessionEnumerator se; ((IAudioSessionManager2)o).GetSessionEnumerator(out se); toRelease.Add(se);
            int count; se.GetCount(out count);
            for (int k = 0; k < count; k++)
            {
                IAudioSessionControl2 ctl; se.GetSession(k, out ctl); toRelease.Add(ctl);
                uint pid; ctl.GetProcessId(out pid);
                if (pids.Contains(pid)) result.Add((IAudioMeterInformation)ctl);
            }
        }
        return result;
    }

    static void MeterLoop()
    {
        var rel = new List<object>(); var meters = new List<IAudioMeterInformation>();
        DateTime refresh = DateTime.MinValue;
        Action release = () => { foreach (var o in rel) try { Marshal.ReleaseComObject(o); } catch { } rel.Clear(); meters.Clear(); };
        var sw = Stopwatch.StartNew(); long nextSample = 0; float peak = 0;
        while (true)
        {
            try
            {
                if (!wantMeter) { if (rel.Count > 0) release(); Thread.Sleep(200); nextSample = sw.ElapsedMilliseconds; continue; }
                if (DateTime.Now > refresh) { release(); meters = TidalMeters(rel); refresh = DateTime.Now.AddSeconds(3); }
                float cur = 0;
                foreach (var m in meters) { float v; if (m.GetPeakValue(out v) == 0 && v > cur) cur = v; }
                if (cur > peak) peak = cur;
                if (meterRaw) Emit("{\"raw\":" + cur.ToString("0.0000", System.Globalization.CultureInfo.InvariantCulture) + "}");
                if (sw.ElapsedMilliseconds >= nextSample)
                {
                    nextSample += 50;
                    if (sw.ElapsedMilliseconds > nextSample + 200) nextSample = sw.ElapsedMilliseconds + 50;  // fell behind: skip
                    // Loud, compressed masters only move a few dB: scale each sample against the
                    // last 4 s (quietest 10% to loudest), mixed with a little of the absolute level
                    // so quiet passages still look quieter.
                    double a = 0;
                    if (peak > 0.0001 && !muted)
                    {
                        double db = 20 * Math.Log10(peak);
                        recentDb.Enqueue(db); while (recentDb.Count > 80) recentDb.Dequeue();
                        var sorted = recentDb.OrderBy(x => x).ToList();
                        double lo = sorted[sorted.Count / 10], hi = sorted[sorted.Count - 1];
                        double span = Math.Max(2.5, hi - lo);
                        double relLvl = Math.Max(0, Math.Min(1, (db - lo) / span));
                        double abs = Math.Max(0, Math.Min(1, (db + 42) / 42));
                        a = 0.3 * abs + 0.7 * relLvl;
                    }
                    Emit("{\"lvl\":" + a.ToString("0.00", System.Globalization.CultureInfo.InvariantCulture) + "}");
                    peak = 0;
                }
            }
            catch { release(); refresh = DateTime.Now.AddSeconds(1); }
            Thread.Sleep(10);
        }
    }

    static void WithVolumes(Action<List<ISimpleAudioVolume>> act)
    {
        var rel = new List<object>();
        try { act(TidalVolumes(rel)); }
        finally { foreach (var o in rel) try { Marshal.ReleaseComObject(o); } catch { } }
    }

    static void ReadVolume()
    {
        float v = -1; bool m = false;
        WithVolumes(list => { foreach (var sv in list) { float x; sv.GetMasterVolume(out x); if (x > v) v = x; bool mm; sv.GetMute(out mm); m |= mm; } });
        vol = v; muted = m;
    }

    static void ChangeVolume(float delta)
    {
        WithVolumes(list =>
        {
            if (list.Count == 0) return;
            float cur = 0; foreach (var sv in list) { float x; sv.GetMasterVolume(out x); cur = Math.Max(cur, x); }
            float nv = Math.Max(0, Math.Min(1, (float)Math.Round((cur + delta) * 100) / 100f));
            var ctx = Guid.Empty;
            foreach (var sv in list) { sv.SetMasterVolume(nv, ref ctx); if (delta > 0) sv.SetMute(false, ref ctx); }
        });
    }

    static void ToggleMute()
    {
        WithVolumes(list =>
        {
            bool any = false; foreach (var sv in list) { bool m; sv.GetMute(out m); any |= m; }
            var ctx = Guid.Empty;
            foreach (var sv in list) sv.SetMute(!any, ref ctx);
        });
    }

    // ---------- output ----------
    static void Emit(string json) { lock (outGate) { Console.Out.WriteLine(json); Console.Out.Flush(); } }
    static string B(bool b) { return b ? "true" : "false"; }
    static string J(string s)
    {
        var sb = new StringBuilder("\"");
        foreach (char c in s ?? "")
        {
            if (c == '"' || c == '\\') sb.Append('\\').Append(c);
            else if (c < ' ') sb.Append("\\u").Append(((int)c).ToString("x4"));
            else sb.Append(c);
        }
        return sb.Append('"').ToString();
    }
}

[ComImport, Guid("BCDE0395-E52F-467C-8E3D-C4579291692E")] class MMDeviceEnumerator { }

[ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceEnumerator { [PreserveSig] int EnumAudioEndpoints(int dataFlow, int stateMask, out IMMDeviceCollection devices); }

[ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDeviceCollection { [PreserveSig] int GetCount(out uint count); [PreserveSig] int Item(uint index, out IMMDevice device); }

[ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IMMDevice { [PreserveSig] int Activate(ref Guid iid, int clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object iface); }

[ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionManager2
{
    [PreserveSig] int GetAudioSessionControl(IntPtr a, int b, IntPtr c);
    [PreserveSig] int GetSimpleAudioVolume(IntPtr a, int b, IntPtr c);
    [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator e);
}

[ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionEnumerator { [PreserveSig] int GetCount(out int count); [PreserveSig] int GetSession(int index, out IAudioSessionControl2 session); }

[ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioSessionControl2
{
    // IAudioSessionControl (unused here, kept for the vtable order)
    [PreserveSig] int GetState(IntPtr a); [PreserveSig] int GetDisplayName(IntPtr a); [PreserveSig] int SetDisplayName(IntPtr a, IntPtr b);
    [PreserveSig] int GetIconPath(IntPtr a); [PreserveSig] int SetIconPath(IntPtr a, IntPtr b); [PreserveSig] int GetGroupingParam(IntPtr a);
    [PreserveSig] int SetGroupingParam(IntPtr a, IntPtr b); [PreserveSig] int RegisterAudioSessionNotification(IntPtr a);
    [PreserveSig] int UnregisterAudioSessionNotification(IntPtr a);
    // IAudioSessionControl2
    [PreserveSig] int GetSessionIdentifier(IntPtr a); [PreserveSig] int GetSessionInstanceIdentifier(IntPtr a);
    [PreserveSig] int GetProcessId(out uint pid);
}

[ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface IAudioMeterInformation
{
    [PreserveSig] int GetPeakValue(out float peak);
    [PreserveSig] int GetMeteringChannelCount(out int count);
    [PreserveSig] int GetChannelsPeakValues(int count, IntPtr peaks);
    [PreserveSig] int QueryHardwareSupport(out int mask);
}

[ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
interface ISimpleAudioVolume
{
    [PreserveSig] int SetMasterVolume(float level, ref Guid ctx);
    [PreserveSig] int GetMasterVolume(out float level);
    [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid ctx);
    [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
}
