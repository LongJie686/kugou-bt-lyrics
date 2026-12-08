using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Threading.Tasks;

namespace KgBt
{
    public sealed class Snapshot
    {
        public bool KugouRunning;
        public bool HasSong;
        public bool PosValid;
        public bool Playing;
        public string Artist;
        public string Song;
        public string Line;
        public string Trans;
        public double Pos;
        public double DurationSec;
        public int LineIndex = -1;
        public long SongSerial;
        public string LyricSource;
        public string Locator;
        public IntPtr Hwnd;
    }

    // Tracks the current KuGou song, its lyrics and the playback position. Call Step() from one thread only.
    public sealed class Engine : IDisposable
    {
        string lyricDir;
        readonly string cacheDir;
        public int LeadMs;
        public string LyricDir { get { return lyricDir; } set { lyricDir = value; } }

        PosReader reader;
        PosReader scanReader; // the reader the running scan belongs to
        Task<ScanResult> scanTask;
        DateTime nextScan = DateTime.MinValue;
        int unlockedBackoff = 5;
        int frozenBackoff = 15;

        int pid;
        IntPtr hwnd;
        string artist, song;
        long serial;
        DateTime songSince;
        bool songObserved;
        bool resetPending;

        List<LyricLine> lines;
        string lyricSource;
        Task<LyricFetch> lyricTask;
        long lyricTaskSerial;
        int lyricTries;
        DateTime lyricDeadline, nextLocalTry;
        double apiDuration;

        DateTime lastFind = DateTime.MinValue;
        DateTime lastStep = DateTime.MinValue;
        bool fHas; int fPid; IntPtr fHwnd; string fArtist, fSong;

        double lastPos = double.NaN;
        long lastChangeTick;
        DateTime frozenSince = DateTime.MaxValue;

        public Engine(string lyricDir, string cacheDir, int leadMs)
        {
            this.lyricDir = lyricDir;
            this.cacheDir = cacheDir;
            LeadMs = leadMs;
            if (!string.IsNullOrEmpty(cacheDir)) Directory.CreateDirectory(cacheDir);
        }

        void ResetProcess()
        {
            if (reader != null) { reader.Dispose(); reader = null; }
            scanTask = null; scanReader = null; // a running scan sees its reader disposed and exits early
            pid = 0; hwnd = IntPtr.Zero;
            artist = null; song = null; lines = null; lyricSource = null; lyricTask = null;
            lastPos = double.NaN; frozenSince = DateTime.MaxValue;
            nextScan = DateTime.MinValue; unlockedBackoff = 5; frozenBackoff = 15;
        }

        public Snapshot Step()
        {
            var snap = new Snapshot();
            DateTime now = DateTime.UtcNow;
            // Window enumeration is the costly part; refresh it every 800 ms.
            if ((now - lastFind).TotalMilliseconds >= 800)
            {
                lastFind = now;
                fHas = Win.FindSong(out fPid, out fHwnd, out fArtist, out fSong);
            }
            int p = fPid; IntPtr hw = fHwnd; string ar = fArtist, so = fSong;
            bool has = fHas;
            // A pause in Step calls (e.g. Bluetooth was off) means a song change found now was not seen as it happened.
            bool gap = (now - lastStep).TotalSeconds > 2;
            lastStep = now;
            if (p == 0)
            {
                if (pid != 0) Log.W("KuGou exited");
                ResetProcess();
                return snap;
            }
            snap.KugouRunning = true;
            if (p != pid || reader == null)
            {
                if (reader != null) reader.Dispose();
                scanTask = null; scanReader = null;
                reader = new PosReader(p);
                pid = p; nextScan = now; unlockedBackoff = 5; frozenBackoff = 15;
                artist = null; song = null;
                Log.W("KuGou pid=" + p + " opened=" + reader.Opened);
            }
            if (hw != IntPtr.Zero) hwnd = hw;
            snap.Hwnd = hwnd;
            if (!has) return snap;

            if (ar != artist || so != song)
            {
                bool first = artist == null || gap;
                artist = ar; song = so; serial++;
                songSince = now; songObserved = !first; resetPending = !first && reader.Locked;
                lines = null; lyricSource = null; lyricTask = null; apiDuration = 0; lyricTries = 0;
                lyricDeadline = now.AddSeconds(8); nextLocalTry = DateTime.MinValue;
                Log.W("song #" + serial + ": " + artist + " - " + song);
            }
            snap.HasSong = true; snap.Artist = artist; snap.Song = song; snap.SongSerial = serial;

            StepLyrics(now);
            double pos = StepPosition(now);

            snap.LyricSource = lyricSource;
            snap.Locator = reader.Where;
            snap.DurationSec = apiDuration > 0 ? apiDuration : (lines != null && lines.Count > 0 ? (lines[lines.Count - 1].StartMs + lines[lines.Count - 1].DurMs) / 1000.0 : 0);
            if (!double.IsNaN(pos))
            {
                snap.PosValid = true; snap.Pos = pos;
                snap.Playing = (Stopwatch.GetTimestamp() - lastChangeTick) / (double)Stopwatch.Frequency < 1.0;
                PickLine(pos, snap);
            }
            else
            {
                snap.Playing = true; // unknown: assume playing so the display stays alive
            }
            return snap;
        }

        void PickLine(double pos, Snapshot snap)
        {
            if (lines == null || lines.Count == 0) return;
            int t = (int)(pos * 1000) + LeadMs;
            int idx = -1;
            int lo = 0, hi = lines.Count - 1;
            while (lo <= hi) { int mid = (lo + hi) / 2; if (lines[mid].StartMs <= t) { idx = mid; lo = mid + 1; } else hi = mid - 1; }
            if (idx < 0) return;
            var l = lines[idx];
            if (t > l.StartMs + l.DurMs + 4000) return; // interlude: show the song title until the next line starts
            if (string.IsNullOrEmpty(l.Text)) return;
            snap.LineIndex = idx; snap.Line = l.Text; snap.Trans = l.Trans;
        }

        double StepPosition(DateTime now)
        {
            double pos = double.NaN;
            if (scanTask != null && scanTask.IsCompleted)
            {
                ScanResult r = null;
                try { r = scanTask.Result; } catch (Exception ex) { Log.W("scan failed: " + ex.GetBaseException().Message); }
                bool stale = scanReader != reader;
                scanTask = null; scanReader = null;
                if (r != null && !stale)
                {
                    Log.W("scan " + (r.Found ? "locked" : "no match") + ": " + r.Detail);
                    if (r.Found) { unlockedBackoff = 5; lastPos = double.NaN; }
                    else if (!reader.Locked) { nextScan = now.AddSeconds(unlockedBackoff); unlockedBackoff = Math.Min(unlockedBackoff * 2, 30); }
                }
            }
            if (reader.Locked)
            {
                pos = reader.Read();
                if (double.IsNaN(pos) || pos < 0 || pos > MaxSec())
                {
                    Log.W("position lost (value=" + pos + "), rescanning");
                    reader.Unlock(); nextScan = now; pos = double.NaN;
                }
            }
            if (!double.IsNaN(pos))
            {
                long tick = Stopwatch.GetTimestamp();
                if (double.IsNaN(lastPos) || Math.Abs(pos - lastPos) > 0.0005) { lastChangeTick = tick; frozenSince = DateTime.MaxValue; frozenBackoff = Math.Min(frozenBackoff, 15); }
                else if (frozenSince == DateTime.MaxValue) frozenSince = now;
                lastPos = pos;

                if (resetPending && (now - songSince).TotalSeconds > 7)
                {
                    resetPending = false;
                    if (pos > (now - songSince).TotalSeconds + 3)
                    {
                        Log.W(string.Format("position {0:F1}s did not restart with the new song, rescanning", pos));
                        reader.Unlock(); nextScan = now; return double.NaN;
                    }
                }
                // Frozen for a while: either paused or the address went stale. Probe with a scan that keeps the lock on no match.
                if (frozenSince != DateTime.MaxValue && (now - frozenSince).TotalSeconds > frozenBackoff && scanTask == null)
                {
                    StartScan(now);
                    frozenSince = now;
                    frozenBackoff = Math.Min(frozenBackoff * 2, 600);
                }
            }
            if (!reader.Locked && scanTask == null && now >= nextScan) StartScan(now);
            return pos;
        }

        // Upper bound for a plausible position: API duration, else last lyric end plus a generous outro.
        double MaxSec()
        {
            if (apiDuration > 0) return apiDuration + 15;
            if (lines != null && lines.Count > 0) return (lines[lines.Count - 1].StartMs + lines[lines.Count - 1].DurMs) / 1000.0 + 180;
            return 3600;
        }

        void StartScan(DateTime now)
        {
            double expected = songObserved ? (now - songSince).TotalSeconds : -1;
            double max = MaxSec();
            var r = reader;
            Log.W(string.Format("scan start pid={0} expected={1:F1}s", r.Pid, expected));
            scanReader = r;
            scanTask = Task.Run(() => r.Scan(expected, max));
            nextScan = DateTime.MaxValue;
        }

        void StepLyrics(DateTime now)
        {
            if (lyricTask != null && lyricTask.IsCompleted)
            {
                if (lyricTaskSerial == serial)
                {
                    LyricFetch f = null; string err = null;
                    try { f = lyricTask.Result; } catch (Exception ex) { err = ex.GetBaseException().Message; }
                    if (f != null && f.Duration > 0) apiDuration = f.Duration;
                    if (f != null && f.Lines.Count > 0)
                    {
                        lines = f.Lines; lyricSource = f.Source;
                        Log.W("lyrics from " + lyricSource + ", lines=" + lines.Count);
                    }
                    else
                    {
                        // Network not ready yet, API hiccup or no lyrics: retry a few times, local krc keeps being checked meanwhile.
                        lyricTries++;
                        string why = err ?? (f != null ? f.Source : "unknown");
                        if (lyricTries >= 3) { lines = new List<LyricLine>(); lyricSource = "none"; Log.W("no lyrics after " + lyricTries + " tries (" + why + ")"); }
                        else { lyricDeadline = now.AddSeconds(30 * lyricTries); Log.W("lyric fetch try " + lyricTries + " failed (" + why + "), retrying later"); }
                    }
                }
                lyricTask = null;
            }
            if (lines != null || lyricTask != null) return;
            if (now >= nextLocalTry)
            {
                nextLocalTry = now.AddSeconds((now - songSince).TotalSeconds < 10 ? 1 : 5);
                try
                {
                    string path = Lyrics.FindLocalKrc(lyricDir, artist, song);
                    if (path != null)
                    {
                        lines = Lyrics.ParseKrc(Lyrics.DecodeKrc(File.ReadAllBytes(path)));
                        lyricSource = "local";
                        Log.W("lyrics from local krc " + Path.GetFileName(path) + ", lines=" + lines.Count);
                        return;
                    }
                }
                catch (Exception ex) { Log.W("local krc failed: " + ex.Message); }
            }
            if (now < lyricDeadline) return;
            string a = artist, s = song, dir = cacheDir;
            lyricTaskSerial = serial;
            lyricTask = Task.Run(() => FetchCached(dir, a, s));
        }

        sealed class LyricFetch { public List<LyricLine> Lines; public string Source; public double Duration; }

        static LyricFetch FetchCached(string dir, string a, string s)
        {
            var f = new LyricFetch { Lines = new List<LyricLine>(), Source = "none" };
            string cache = string.IsNullOrEmpty(dir) ? null : Path.Combine(dir, Lyrics.Normalize(a) + "~" + Lyrics.Normalize(s) + ".krc");
            if (cache != null && File.Exists(cache))
            {
                try
                {
                    f.Lines = Lyrics.ParseKrc(Lyrics.DecodeKrc(File.ReadAllBytes(cache)));
                    f.Source = "cache";
                    if (f.Lines.Count > 0) return f;
                }
                catch (Exception ex) { Log.W("bad lyric cache dropped: " + ex.Message); }
                try { File.Delete(cache); } catch { }
            }
            bool exact;
            byte[] raw = Lyrics.FetchKrc(a, s, out f.Duration, out exact);
            if (raw == null) return f;
            f.Lines = Lyrics.ParseKrc(Lyrics.DecodeKrc(raw)); // throws on bad data: nothing is cached, the caller retries
            f.Source = exact ? "api" : "api-fuzzy";
            // Cache only verified, exactly matched lyrics; write to a temp file first so a kill never leaves half a file.
            if (cache != null && exact && f.Lines.Count > 0)
            {
                string tmp = cache + "." + Guid.NewGuid().ToString("N") + ".tmp";
                try
                {
                    File.WriteAllBytes(tmp, raw);
                    if (File.Exists(cache)) File.Delete(cache);
                    File.Move(tmp, cache);
                }
                catch (Exception ex) { Log.W("lyric cache write failed: " + ex.Message); try { File.Delete(tmp); } catch { } }
            }
            return f;
        }

        public void Dispose() { ResetProcess(); }
    }
}
