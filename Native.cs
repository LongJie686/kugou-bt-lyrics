using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using System.Web.Script.Serialization;

namespace KgBt
{
    public static class Log
    {
        public static readonly ConcurrentQueue<string> Queue = new ConcurrentQueue<string>();
        public static void W(string s) { Queue.Enqueue(DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss.fff") + " " + s); }
    }

    public sealed class LyricLine
    {
        public int StartMs;
        public int DurMs;
        public string Text;
        public string Trans;
    }

    // Lyric loading: KuGou local .krc cache first, KuGou lyric API second.
    public static class Lyrics
    {
        static readonly byte[] KrcKey = { 0x40, 0x47, 0x61, 0x77, 0x5e, 0x32, 0x74, 0x47, 0x51, 0x36, 0x31, 0x2d, 0xce, 0xd2, 0x6e, 0x69 };
        static readonly Regex KrcLineRe = new Regex(@"^\[(\d+),(\d+)\](.*)$");
        static readonly Regex KrcWordRe = new Regex(@"<-?\d+,-?\d+,-?\d+>");
        static readonly Regex KrcFileRe = new Regex(@"^(.*)-([0-9a-fA-F]{32})-(\d+)-(\d+)\.krc$");
        static readonly Regex LrcTagRe = new Regex(@"\[(\d+):(\d+)(?:[.:](\d+))?\]");

        public static string DecodeKrc(byte[] raw)
        {
            if (raw == null || raw.Length < 8 || raw[0] != 0x6b || raw[1] != 0x72 || raw[2] != 0x63 || raw[3] != 0x31)
                throw new InvalidDataException("not a krc1 file");
            var x = new byte[raw.Length - 4];
            for (int i = 0; i < x.Length; i++) x[i] = (byte)(raw[i + 4] ^ KrcKey[i % 16]);
            using (var ms = new MemoryStream(x, 2, x.Length - 2))
            using (var ds = new DeflateStream(ms, CompressionMode.Decompress))
            using (var sr = new StreamReader(ds, Encoding.UTF8))
                return sr.ReadToEnd();
        }

        public static List<LyricLine> ParseKrc(string text)
        {
            var list = new List<LyricLine>();
            string lang = null;
            foreach (var raw in text.Split('\n'))
            {
                var l = raw.Trim('\r', '﻿');
                if (l.StartsWith("[language:")) { lang = l.Substring(10).TrimEnd(']'); continue; }
                var m = KrcLineRe.Match(l);
                if (!m.Success) continue;
                list.Add(new LyricLine
                {
                    StartMs = int.Parse(m.Groups[1].Value),
                    DurMs = int.Parse(m.Groups[2].Value),
                    Text = KrcWordRe.Replace(m.Groups[3].Value, "").Trim()
                });
            }
            if (!string.IsNullOrEmpty(lang)) AttachTranslation(list, lang);
            list.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
            return list;
        }

        // [language:] holds base64 JSON; type 1 is the translation, one entry per timed line in file order.
        static void AttachTranslation(List<LyricLine> list, string b64)
        {
            try
            {
                string json = Encoding.UTF8.GetString(Convert.FromBase64String(b64));
                var root = new JavaScriptSerializer().DeserializeObject(json) as Dictionary<string, object>;
                if (root == null || !root.ContainsKey("content")) return;
                foreach (var o in (object[])root["content"])
                {
                    var c = o as Dictionary<string, object>;
                    if (c == null || !c.ContainsKey("type") || Convert.ToInt32(c["type"]) != 1) continue;
                    var rows = (object[])c["lyricContent"];
                    for (int i = 0; i < rows.Length && i < list.Count; i++)
                    {
                        var parts = rows[i] as object[];
                        if (parts == null) continue;
                        var sb = new StringBuilder();
                        foreach (var p in parts) sb.Append(Convert.ToString(p));
                        var t = sb.ToString().Trim();
                        if (t.Length > 0) list[i].Trans = t;
                    }
                }
            }
            catch (Exception ex) { Log.W("translation parse failed: " + ex.Message); }
        }

        public static List<LyricLine> ParseLrc(string text)
        {
            var list = new List<LyricLine>();
            foreach (var raw in text.Split('\n'))
            {
                var l = raw.Trim('\r', '﻿');
                var ms = LrcTagRe.Matches(l);
                if (ms.Count == 0) continue;
                string body = LrcTagRe.Replace(l, "").Trim();
                foreach (Match m in ms)
                {
                    int frac = 0;
                    if (m.Groups[3].Success)
                    {
                        string f = m.Groups[3].Value;
                        frac = f.Length == 1 ? int.Parse(f) * 100 : f.Length == 2 ? int.Parse(f) * 10 : int.Parse(f.Substring(0, 3));
                    }
                    list.Add(new LyricLine { StartMs = int.Parse(m.Groups[1].Value) * 60000 + int.Parse(m.Groups[2].Value) * 1000 + frac, Text = body });
                }
            }
            list.Sort((a, b) => a.StartMs.CompareTo(b.StartMs));
            for (int i = 0; i < list.Count; i++) list[i].DurMs = i + 1 < list.Count ? list[i + 1].StartMs - list[i].StartMs : 5000;
            return list;
        }

        public static string Normalize(string s)
        {
            var sb = new StringBuilder();
            foreach (char ch in s ?? "")
            {
                if (char.IsWhiteSpace(ch) || "\\/:*?\"<>|-_'.,()（）、".IndexOf(ch) >= 0) continue;
                sb.Append(char.ToLowerInvariant(ch));
            }
            return sb.ToString();
        }

        public static string FindLocalKrc(string dir, string artist, string song)
        {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            string want = Normalize(artist + song);
            string best = null; DateTime bestTime = DateTime.MinValue;
            foreach (var path in Directory.EnumerateFiles(dir, "*.krc"))
            {
                var m = KrcFileRe.Match(Path.GetFileName(path));
                if (!m.Success || Normalize(m.Groups[1].Value) != want) continue;
                var t = File.GetLastWriteTime(path);
                if (t > bestTime) { best = path; bestTime = t; }
            }
            return best;
        }

        static object GetJson(string url)
        {
            var req = (HttpWebRequest)WebRequest.Create(url);
            req.Timeout = 8000; req.ReadWriteTimeout = 8000;
            req.UserAgent = "Mozilla/5.0";
            using (var resp = (HttpWebResponse)req.GetResponse())
            using (var sr = new StreamReader(resp.GetResponseStream(), Encoding.UTF8))
                return new JavaScriptSerializer { MaxJsonLength = 16 * 1024 * 1024 }.DeserializeObject(sr.ReadToEnd());
        }

        // Returns krc bytes from the KuGou lyric API, or null.
        public static byte[] FetchKrc(string artist, string song, out double durationSec, out bool exact)
        {
            durationSec = 0; exact = false;
            string kw = Uri.EscapeDataString(artist + " - " + song);
            var s = GetJson("http://mobilecdn.kugou.com/api/v3/search/song?format=json&keyword=" + kw + "&page=1&pagesize=8&showtype=1") as Dictionary<string, object>;
            string hash = "";
            if (s != null && s.ContainsKey("data"))
            {
                var data = s["data"] as Dictionary<string, object>;
                var info = data != null && data.ContainsKey("info") ? data["info"] as object[] : null;
                if (info != null && info.Length > 0)
                {
                    Dictionary<string, object> pick = null;
                    string wantSong = Normalize(song), wantArtist = Normalize(artist);
                    foreach (var o in info)
                    {
                        var d = o as Dictionary<string, object>;
                        if (d == null) continue;
                        if (Normalize(Convert.ToString(d["songname"])) == wantSong && Normalize(Convert.ToString(d["singername"])) == wantArtist) { pick = d; exact = true; break; }
                    }
                    if (pick == null) pick = info[0] as Dictionary<string, object>;
                    if (pick != null) { hash = Convert.ToString(pick["hash"]); durationSec = Convert.ToDouble(pick["duration"]); }
                }
            }
            var r = GetJson("http://lyrics.kugou.com/search?ver=1&man=yes&client=pc&keyword=" + kw + "&duration=" + (long)(durationSec * 1000) + "&hash=" + hash) as Dictionary<string, object>;
            var cands = r != null && r.ContainsKey("candidates") ? r["candidates"] as object[] : null;
            if (cands == null || cands.Length == 0) return null;
            var c = (Dictionary<string, object>)cands[0];
            var dl = GetJson("http://lyrics.kugou.com/download?ver=1&client=pc&id=" + c["id"] + "&accesskey=" + c["accesskey"] + "&fmt=krc&charset=utf8") as Dictionary<string, object>;
            if (dl == null || !dl.ContainsKey("content")) return null;
            var content = Convert.ToString(dl["content"]);
            return string.IsNullOrEmpty(content) ? null : Convert.FromBase64String(content);
        }
    }

    public static class Win
    {
        delegate bool EnumProc(IntPtr h, IntPtr l);
        [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc p, IntPtr l);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
        [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetClassName(IntPtr h, StringBuilder s, int n);
        [DllImport("user32.dll")] static extern uint GetWindowThreadProcessId(IntPtr h, out uint pid);

        const string Brand = "酷狗音乐"; // KuGou brand name in window titles

        static HashSet<uint> KugouPids()
        {
            var set = new HashSet<uint>();
            foreach (var p in Process.GetProcessesByName("KuGou")) { set.Add((uint)p.Id); p.Dispose(); }
            return set;
        }

        // Finds the KuGou window whose title carries "artist - song - <brand>". Handles the scrolling title variant.
        public static bool FindSong(out int pid, out IntPtr hwnd, out string artist, out string song)
        {
            pid = 0; hwnd = IntPtr.Zero; artist = null; song = null;
            var pids = KugouPids();
            if (pids.Count == 0) return false;
            int fPid = 0, uiPid = 0; IntPtr fH = IntPtr.Zero; string fTitle = null;
            EnumWindows((h, l) =>
            {
                uint p; GetWindowThreadProcessId(h, out p);
                if (!pids.Contains(p)) return true;
                var cls = new StringBuilder(64); GetClassName(h, cls, 64);
                if (cls.ToString() != "kugou_ui") return true;
                if (uiPid == 0) uiPid = (int)p;
                int n = GetWindowTextLength(h);
                if (n <= 0) return true;
                var sb = new StringBuilder(n + 2); GetWindowText(h, sb, sb.Capacity);
                string t = Unscroll(sb.ToString());
                if (t == null) return true;
                fPid = (int)p; fH = h; fTitle = t;
                return false;
            }, IntPtr.Zero);
            pid = fPid != 0 ? fPid : uiPid; hwnd = fH;
            if (fTitle == null) return false;
            int sep = fTitle.IndexOf(" - ", StringComparison.Ordinal);
            if (sep <= 0) return false;
            artist = fTitle.Substring(0, sep).Trim();
            song = fTitle.Substring(sep + 3).Trim();
            return artist.Length > 0 && song.Length > 0;
        }

        // "a - b - <brand> " -> "a - b"; rotated "b - <brand> a - " -> "a - b"
        public static string Unscroll(string title)
        {
            string s = title;
            if (s.IndexOf(Brand, StringComparison.Ordinal) < 0)
            {
                bool found = false;
                for (int k = 1; k < s.Length; k++)
                {
                    string r = s.Substring(k) + s.Substring(0, k);
                    if (r.IndexOf(Brand, StringComparison.Ordinal) >= 0) { s = r; found = true; break; }
                }
                if (!found) return null;
            }
            int idx = s.IndexOf(Brand, StringComparison.Ordinal);
            s = (s.Substring(idx + Brand.Length) + s.Substring(0, idx)).Trim();
            if (s.EndsWith(" -")) s = s.Substring(0, s.Length - 2).Trim();
            if (s.IndexOf(" - ", StringComparison.Ordinal) <= 0) return null;
            if (s.Contains("桌面歌词") || s.Contains("任务栏歌词")) return null; // desktop/taskbar lyric windows
            return s;
        }

        [DllImport("user32.dll")] static extern void keybd_event(byte vk, byte scan, uint flags, UIntPtr extra);

        // KuGou takes media keys through its own global hotkeys, so a synthetic key reaches it directly.
        public static void TapMediaKey(byte vk)
        {
            keybd_event(vk, 0, 1, UIntPtr.Zero);
            keybd_event(vk, 0, 1 | 2, UIntPtr.Zero);
        }
    }

    public sealed class ScanResult
    {
        public bool Found;
        public long Addr;
        public string Kind;
        public double Value;
        public string Detail;
    }

    // Locates KuGou's playback-position variable by watching which values advance in step with wall time.
    public sealed class PosReader : IDisposable
    {
        [DllImport("kernel32.dll", SetLastError = true)] static extern IntPtr OpenProcess(int access, bool inherit, int pid);
        [DllImport("kernel32.dll")] static extern bool ReadProcessMemory(IntPtr h, IntPtr addr, byte[] buf, IntPtr size, out IntPtr read);
        [DllImport("kernel32.dll")] static extern IntPtr VirtualQueryEx(IntPtr h, IntPtr addr, out MBI mbi, IntPtr len);
        [DllImport("kernel32.dll")] static extern bool CloseHandle(IntPtr h);
#pragma warning disable 0649
        [StructLayout(LayoutKind.Sequential)]
        public struct MBI { public IntPtr BaseAddress; public IntPtr AllocationBase; public uint AllocationProtect; public uint A1; public IntPtr RegionSize; public uint State; public uint Protect; public uint Type; public uint A2; }
        internal sealed class Cand { public long Addr; public string Kind; }
        sealed class Region { public long Base; public int Size; }
#pragma warning restore 0649
        // One locked address. Everything but Addr/Kind is Read thread state (Stopwatch ticks, 0 = never).
        internal sealed class Member { public long Addr; public string Kind; public double Last = double.NaN; public long Changed, JumpedAt, BadSince; }

        const double JumpSec = 1.0;      // a step this far off wall time is a seek or a song change
        const double SettleSec = 1.0;    // the members of one clock finish jumping within this
        const double MaxSettleSec = 3.0; // members that keep jumping (garbage) do not hold the decision off longer
        const double SameJumpSec = 0.5;  // jumps this close belong to one event
        const double StoppedSec = 2.0;   // a member silent this long while the rest runs belongs to a freed object
        const double BadSec = 0.5;       // a member reading garbage this long is gone

        readonly object gate = new object();
        volatile bool disposed;
        IntPtr h;
        List<Member> members;            // the locked clock group: Scan swaps in a new list, Read prunes it
        List<Member> readSet;            // Read thread state from here down
        long lastReadTick, lastJumpTick, settleStart, runningSince;
        public readonly int Pid;

        public PosReader(int pid)
        {
            Pid = pid;
            h = OpenProcess(0x0400 | 0x0010, false, pid);
            if (h == IntPtr.Zero) Log.W("OpenProcess failed pid=" + pid + " err=" + Marshal.GetLastWin32Error());
        }

        public bool Opened { get { return h != IntPtr.Zero; } }
        public bool Locked { get { lock (gate) return members != null && members.Count > 0; } }
        public string Where
        {
            get
            {
                lock (gate)
                {
                    if (members == null || members.Count == 0) return "-";
                    return members.Count + "x " + members[0].Addr.ToString("X") + "/" + members[0].Kind;
                }
            }
        }
        public void Unlock() { lock (gate) members = null; }
        internal void LockGroup(List<Member> group) { lock (gate) members = group; }

        // Returns the median of the locked group, or NaN once nothing plausible is left.
        // KuGou keeps two clocks that read the same while a song plays from its start: the song position and the time
        // since playback started. A seek moves only the first, so after a jump settles only the members that jumped stay.
        // A song change resets both, which keeps them all. Members of freed per-song objects read garbage or stop
        // while the rest runs on; they are dropped too.
        public double Read(double maxSec)
        {
            List<Member> set;
            lock (gate) set = members;
            if (set == null || set.Count == 0) return double.NaN;
            long now = Stopwatch.GetTimestamp();
            double freq = Stopwatch.Frequency;
            if (set != readSet) { readSet = set; lastReadTick = 0; lastJumpTick = 0; settleStart = 0; runningSince = 0; }
            double dt = lastReadTick == 0 ? double.NaN : (now - lastReadTick) / freq;
            lastReadTick = now;
            if (double.IsNaN(dt) || dt > 1.0) runningSince = 0; // after a gap in reads, give every member time to move again

            var live = new List<Member>(set.Count);
            var shaky = new List<Member>(); // reading garbage for less than BadSec: kept, not used
            foreach (var m in set)
            {
                double v = ReadAt(m.Addr, m.Kind);
                if (double.IsNaN(v) || v < 0 || v > maxSec)
                {
                    if (m.BadSince == 0) m.BadSince = now;
                    if ((now - m.BadSince) / freq < BadSec) shaky.Add(m);
                    m.JumpedAt = 0; // not part of the next decision
                    continue;
                }
                m.BadSince = 0;
                if (double.IsNaN(m.Last) || double.IsNaN(dt)) m.Changed = now;
                else
                {
                    double d = v - m.Last;
                    if (Math.Abs(d - dt) > JumpSec && Math.Abs(d) > JumpSec)
                    {
                        m.JumpedAt = now; lastJumpTick = now;
                        if (settleStart == 0) settleStart = now;
                    }
                    if (Math.Abs(d) > 0.0005) m.Changed = now;
                }
                m.Last = v;
                live.Add(m);
            }
            bool settling = settleStart != 0;
            if (settling && ((now - lastJumpTick) / freq > SettleSec || (now - settleStart) / freq > MaxSettleSec))
            {
                live = KeepJumped(live, now, freq);
                lastJumpTick = 0; settleStart = 0; settling = false;
            }
            if (!settling) live = DropStopped(live, now, freq);
            var kept = live;
            if (shaky.Count > 0) { kept = new List<Member>(live); kept.AddRange(shaky); }
            if (kept.Count != set.Count) // members are only ever removed, so a new count means a new list
            {
                lock (gate) { if (members == set) members = kept; }
                readSet = kept;
            }
            if (live.Count == 0) return double.NaN;
            // While a jump settles, follow the members that already jumped once they look like a clock, not a stray.
            var all = new List<double>(live.Count);
            var jumped = new List<double>();
            foreach (var m in live) { all.Add(m.Last); if (m.JumpedAt != 0) jumped.Add(m.Last); }
            var vals = settling && jumped.Count >= 3 && jumped.Count * 4 >= live.Count ? jumped : all;
            vals.Sort();
            return vals[vals.Count / 2];
        }

        // After a jump: keep the value group that took part in the latest jump. A seek moves only the song position;
        // a song change moves every clock (copies of freed objects stop and are a smaller group). A group counts when
        // it has 3 or more members, most of which jumped; its jump time is their median. Groups jumping within
        // SameJumpSec of the latest one tie and the larger wins, so a song change shortly before a seek, or a stray,
        // never decides. Without such a group keep the largest one.
        static List<Member> KeepJumped(List<Member> live, long now, double freq)
        {
            var groups = GroupByValue(live);
            var times = new long[groups.Count];
            long latest = 0;
            List<Member> biggest = null;
            for (int i = 0; i < groups.Count; i++)
            {
                var g = groups[i];
                if (biggest == null || g.Count > biggest.Count) biggest = g;
                var t = new List<long>();
                foreach (var m in g) if (m.JumpedAt != 0) t.Add(m.JumpedAt);
                if (g.Count < 3 || t.Count * 2 < g.Count) continue;
                t.Sort();
                times[i] = t[t.Count / 2];
                if (times[i] > latest) latest = times[i];
            }
            List<Member> keep = null;
            for (int i = 0; i < groups.Count; i++)
                if (times[i] != 0 && (latest - times[i]) / freq <= SameJumpSec && (keep == null || groups[i].Count > keep.Count)) keep = groups[i];
            if (keep == null) keep = biggest ?? new List<Member>();
            int runningDropped = 0;
            foreach (var m in live)
                if (!keep.Contains(m) && m.JumpedAt == 0 && (now - m.Changed) / freq < 0.5) runningDropped++;
            if (runningDropped > 0)
                Log.W(string.Format("seek: following {0} clocks at {1:F1}s, dropped {2} that kept running", keep.Count, keep.Count > 0 ? keep[0].Last : double.NaN, runningDropped));
            foreach (var m in live) m.JumpedAt = 0;
            return keep;
        }

        List<Member> DropStopped(List<Member> live, long now, double freq)
        {
            long newest = 0;
            foreach (var m in live) if (m.Changed > newest) newest = m.Changed;
            if (live.Count == 0 || (now - newest) / freq > 0.5) { runningSince = 0; return live; } // paused
            if (runningSince == 0) runningSince = now;
            if ((now - runningSince) / freq < StoppedSec) return live; // just resumed: give every member time to move
            var keep = new List<Member>(live.Count);
            foreach (var m in live) if ((now - m.Changed) / freq <= StoppedSec) keep.Add(m);
            return keep;
        }

        static List<List<Member>> GroupByValue(List<Member> list)
        {
            var sorted = new List<Member>(list);
            sorted.Sort((x, y) => x.Last.CompareTo(y.Last));
            var groups = new List<List<Member>>();
            foreach (var m in sorted)
            {
                if (groups.Count == 0 || m.Last - groups[groups.Count - 1][0].Last > 0.35) groups.Add(new List<Member>());
                groups[groups.Count - 1].Add(m);
            }
            return groups;
        }

        double ReadAt(long a, string k)
        {
            var b = new byte[8]; IntPtr n;
            if (h == IntPtr.Zero || !ReadProcessMemory(h, (IntPtr)a, b, (IntPtr)8, out n) || n.ToInt64() != 8) return double.NaN;
            switch (k)
            {
                case "i32ms": return BitConverter.ToInt32(b, 0) / 1000.0;
                case "i64ms": return BitConverter.ToInt64(b, 0) / 1000.0;
                case "i64hns": return BitConverter.ToInt64(b, 0) / 1e7;
                case "f64s": return BitConverter.ToDouble(b, 0);
                case "f64ms": return BitConverter.ToDouble(b, 0) / 1000.0;
                default: return BitConverter.ToSingle(b, 0);
            }
        }

        static int KindRank(string k)
        {
            switch (k) { case "i32ms": return 0; case "i64hns": return 1; case "i64ms": return 2; case "f64s": return 3; case "f64ms": return 4; default: return 5; }
        }

        List<Region> Regions()
        {
            var list = new List<Region>(); long a = 0; MBI m;
            int sz = Marshal.SizeOf(typeof(MBI));
            while (VirtualQueryEx(h, (IntPtr)a, out m, (IntPtr)sz) != IntPtr.Zero)
            {
                long size = m.RegionSize.ToInt64();
                if (size <= 0) break;
                bool writable = (m.Protect & (0x04 | 0x08 | 0x40 | 0x80)) != 0 && (m.Protect & 0x100) == 0;
                if (m.State == 0x1000 && m.Type == 0x20000 && writable && size <= 64L * 1024 * 1024)
                    list.Add(new Region { Base = m.BaseAddress.ToInt64(), Size = (int)size });
                a = m.BaseAddress.ToInt64() + size;
                if (a >= 0x7FFFFFFFFFFFL) break;
            }
            return list;
        }

        static bool Near(double d, double exp) { return d >= exp * 0.75 - 0.06 && d <= exp * 1.25 + 0.06; }

        // expectedSec < 0 means unknown. maxSec bounds plausible positions.
        public ScanResult Scan(double expectedSec, double maxSec)
        {
            var res = new ScanResult();
            var sw = Stopwatch.StartNew();
            if (h == IntPtr.Zero) { res.Detail = "process not open"; return res; }
            var regs = Regions();
            var cands = new List<Cand>();
            double freq = Stopwatch.Frequency;
            long batchLimit = 48L * 1024 * 1024;
            int i = 0; long total = 0;
            while (i < regs.Count)
            {
                if (disposed) { res.Detail = "reader disposed during scan"; return res; }
                var batch = new List<Region>(); long bytes = 0;
                while (i < regs.Count && (batch.Count == 0 || bytes + regs[i].Size <= batchLimit)) { batch.Add(regs[i]); bytes += regs[i].Size; i++; }
                total += bytes;
                var bufA = new byte[batch.Count][]; var tA = new long[batch.Count]; var okA = new bool[batch.Count];
                for (int j = 0; j < batch.Count; j++)
                {
                    bufA[j] = new byte[batch[j].Size]; IntPtr n;
                    okA[j] = ReadProcessMemory(h, (IntPtr)batch[j].Base, bufA[j], (IntPtr)batch[j].Size, out n) && n.ToInt64() == batch[j].Size;
                    tA[j] = Stopwatch.GetTimestamp();
                }
                Thread.Sleep(400);
                byte[] b = null;
                for (int j = 0; j < batch.Count; j++)
                {
                    if (!okA[j]) continue;
                    if (b == null || b.Length != batch[j].Size) b = new byte[batch[j].Size];
                    IntPtr n;
                    if (!ReadProcessMemory(h, (IntPtr)batch[j].Base, b, (IntPtr)b.Length, out n) || n.ToInt64() != b.Length) continue;
                    double dt = (Stopwatch.GetTimestamp() - tA[j]) / freq;
                    Compare(bufA[j], b, batch[j].Base, dt, maxSec, cands);
                    bufA[j] = null;
                }
            }
            int phase1 = cands.Count;
            // Verify: survivors must track wall time for ~1.5 s.
            long t0 = Stopwatch.GetTimestamp();
            var v0 = new double[cands.Count]; var alive = new bool[cands.Count];
            for (int c = 0; c < cands.Count; c++) { v0[c] = ReadAt(cands[c].Addr, cands[c].Kind); alive[c] = !double.IsNaN(v0[c]); }
            for (int round = 0; round < 3; round++)
            {
                if (disposed) { res.Detail = "reader disposed during scan"; return res; }
                Thread.Sleep(500);
                double el = (Stopwatch.GetTimestamp() - t0) / freq;
                for (int c = 0; c < cands.Count; c++)
                {
                    if (!alive[c]) continue;
                    double v = ReadAt(cands[c].Addr, cands[c].Kind);
                    if (double.IsNaN(v) || Math.Abs((v - v0[c]) - el) > 0.12 + el * 0.04) alive[c] = false;
                }
            }
            var surv = new List<KeyValuePair<double, Cand>>();
            for (int c = 0; c < cands.Count; c++)
            {
                if (!alive[c]) continue;
                double v = ReadAt(cands[c].Addr, cands[c].Kind);
                if (v >= 0 && v <= maxSec) surv.Add(new KeyValuePair<double, Cand>(v, cands[c]));
            }
            surv.Sort((x, y) => x.Key.CompareTo(y.Key));
            // Cluster values within 0.35 s; the playback clock is the most replicated one.
            var clusters = new List<List<KeyValuePair<double, Cand>>>();
            foreach (var kv in surv)
            {
                if (clusters.Count == 0 || kv.Key - clusters[clusters.Count - 1][0].Key > 0.35) clusters.Add(new List<KeyValuePair<double, Cand>>());
                clusters[clusters.Count - 1].Add(kv);
            }
            // Restricted to the expected position when a song change was observed; the scan itself takes ~5 s.
            double expectedNow = expectedSec >= 0 ? expectedSec + sw.Elapsed.TotalSeconds : -1;
            var pick = PickCluster(clusters, expectedNow);
            if (pick == null && expectedNow >= 0) pick = PickCluster(clusters, -1);
            var detail = new StringBuilder();
            detail.Append("regions=" + regs.Count + " MB=" + (total >> 20) + " phase1=" + phase1 + " survivors=" + surv.Count + " clusters=");
            int shown = 0;
            foreach (var cl in clusters)
                if (shown++ < 8) detail.Append(string.Format("[{0:F2}s x{1}{2}]", cl[0].Key, cl.Count, HasPerSongCopies(cl) ? "*" : ""));
            if (pick != null && pick.Count >= 1)
            {
                // Lock the whole cluster: Read sorts the song position from the time-since-start clock at the first seek.
                var ordered = new List<KeyValuePair<double, Cand>>(pick);
                ordered.Sort((x, y) =>
                {
                    int r = KindRank(x.Value.Kind).CompareTo(KindRank(y.Value.Kind));
                    return r != 0 ? r : x.Value.Addr.CompareTo(y.Value.Addr);
                });
                var group = new List<Member>();
                var seen = new HashSet<long>();
                foreach (var kv in ordered)
                    if (seen.Add(kv.Value.Addr)) group.Add(new Member { Addr = kv.Value.Addr, Kind = kv.Value.Kind });
                LockGroup(group);
                res.Found = true; res.Addr = group[0].Addr; res.Kind = group[0].Kind; res.Value = pick[0].Key;
                detail.Append(" pick=" + group.Count + "x " + group[0].Addr.ToString("X") + "/" + group[0].Kind + string.Format(" {0:F2}s", pick[0].Key));
            }
            detail.Append(" ms=" + sw.ElapsedMilliseconds);
            res.Detail = detail.ToString();
            return res;
        }

        // Clusters are sorted by value ascending. Observed in KuGou 20.0.90:
        // - song position (i64 100ns + i32 ms copies): follows seeks, resumes where KuGou stopped last time;
        // - time since playback started: ignores seeks, starts at 0 on a resume, has per-song f64 s / i64 ms copies;
        // - decoder (mostly i64 100ns): runs 0.3-0.7 s ahead of those and restarts on every seek and song;
        // - read-ahead buffers (i32 ms, a few copies): several seconds ahead.
        // From a song's start the first two read the same and form one cluster. When they differ, pick the position.
        internal static List<KeyValuePair<double, Cand>> PickCluster(List<List<KeyValuePair<double, Cand>>> clusters, double expectedSec)
        {
            var pool = new List<List<KeyValuePair<double, Cand>>>();
            int maxCount = 0;
            foreach (var cl in clusters)
                if (expectedSec < 0 || Math.Abs(cl[0].Key - expectedSec) <= 6) { pool.Add(cl); if (cl.Count > maxCount) maxCount = cl.Count; }
            if (maxCount < 3) return null; // the real clock is replicated many times; lone counters are other timers
            int floor = Math.Max(3, maxCount / 4);
            // Well-populated clusters within 1.5 s of each other are stages of one clock (output, decoder ahead of it).
            // In each such family the lowest cluster is the output; the decoder never runs behind it.
            var families = new List<Family>();
            Family cur = null;
            double prev = double.NegativeInfinity;
            foreach (var cl in pool)
            {
                if (cl.Count < floor || CountKind(cl, "i64hns") < 3) continue; // read-ahead buffers have no 100 ns copies
                if (cur == null || cl[0].Key - prev > 1.5) { cur = new Family { Output = cl }; families.Add(cur); }
                if (HasPerSongCopies(cl)) cur.PerSongCopies = true;
                prev = cl[0].Key;
            }
            // Two families mean the position and the time-since-start clock differ: take the one without per-song
            // copies, then the higher one (a resume puts the position ahead).
            Family best = null;
            foreach (var f in families)
            {
                if (best == null) { best = f; continue; }
                if (f.PerSongCopies != best.PerSongCopies ? !f.PerSongCopies : f.Output[0].Key > best.Output[0].Key) best = f;
            }
            return best == null ? null : best.Output;
        }

        sealed class Family { public List<KeyValuePair<double, Cand>> Output; public bool PerSongCopies; }

        static int CountKind(List<KeyValuePair<double, Cand>> cl, string kind)
        {
            int n = 0;
            foreach (var kv in cl) if (kv.Value.Kind == kind) n++;
            return n;
        }

        static bool HasPerSongCopies(List<KeyValuePair<double, Cand>> cl)
        {
            foreach (var kv in cl) if (kv.Value.Kind == "f64s" || kv.Value.Kind == "i64ms") return true;
            return false;
        }

        static void Compare(byte[] a, byte[] b, long baseAddr, double dt, double maxSec, List<Cand> cands)
        {
            if (cands.Count >= 200000) return;
            for (int o = 0; o + 8 <= a.Length; o += 4)
            {
                int ia = BitConverter.ToInt32(a, o), ib = BitConverter.ToInt32(b, o);
                if (ia == ib) continue;
                if (ia >= 0 && ia <= maxSec * 1000 && Near((ib - ia) / 1000.0, dt)) cands.Add(new Cand { Addr = baseAddr + o, Kind = "i32ms" });
                float fa = BitConverter.ToSingle(a, o), fb = BitConverter.ToSingle(b, o);
                if (fa >= 0 && fa <= maxSec && Near(fb - fa, dt)) cands.Add(new Cand { Addr = baseAddr + o, Kind = "f32s" });
                if ((o & 7) != 0) continue;
                long la = BitConverter.ToInt64(a, o), lb = BitConverter.ToInt64(b, o);
                if (la >= 0 && la <= (long)(maxSec * 1e7) && Near((lb - la) / 1e7, dt)) cands.Add(new Cand { Addr = baseAddr + o, Kind = "i64hns" });
                if (la >= 0 && la <= (long)(maxSec * 1000) && Near((lb - la) / 1000.0, dt)) cands.Add(new Cand { Addr = baseAddr + o, Kind = "i64ms" });
                double da = BitConverter.ToDouble(a, o), db = BitConverter.ToDouble(b, o);
                if (da >= 0 && da <= maxSec && Near(db - da, dt)) cands.Add(new Cand { Addr = baseAddr + o, Kind = "f64s" });
                if (da >= 1 && da <= maxSec * 1000 && Near((db - da) / 1000.0, dt)) cands.Add(new Cand { Addr = baseAddr + o, Kind = "f64ms" });
            }
        }

        public void Dispose()
        {
            disposed = true;
            if (h != IntPtr.Zero) { CloseHandle(h); h = IntPtr.Zero; }
        }
    }
}
