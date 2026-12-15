using System;
using System.Collections;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Principal;
using System.Text;
using System.Text.RegularExpressions;
using System.Threading;
using System.Web.Script.Serialization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Markup;
using System.Windows.Media;
using System.Windows.Documents;
using System.Windows.Media.Animation;
using System.Windows.Media.Imaging;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using Microsoft.Win32.SafeHandles;
using Microsoft.Web.WebView2.Core;
using WV2 = Microsoft.Web.WebView2.Wpf.WebView2;

public class Session {
    public string Id, FilePath, Cwd, Title, First, Project, Worktree;
    // Kind: null이면 클로드 세션, "gemini"면 agy(제미나이) 대화. PlanId: 제미나이 대화의 플랜 파일 이름.
    public string Kind, PlanId;
    // Rel: 최상위 폴더에서 본 작업 폴더(최상위는 ""), Wt: 작업본(.claude\worktrees\이름) 이름. 읽을 때마다 Cwd에서 다시 계산한다.
    public string Rel, Wt;
    public DateTime Time; public long Len; public long Stamp;
}
public class Proj {
    public string Name, Dir, Display; public int Count; public DateTime Last;
    // 폴더 트리: Count는 이 폴더에서 연 세션, Total은 하위 폴더까지 합친 수. Depth는 들여쓰기 단계.
    public int Total, Depth, WtCount; public bool HasKids, Open;
    // Top: 이 줄이 속한 프로젝트(최상위 바로 아래 폴더). Wt: 작업본 줄이면 그 작업본 이름.
    public string Top, Wt;
    // 열린 탭 줄이면 Tab(TermTab)과 그 줄이 매달린 폴더 줄(Parent).
    public object Tab; public Proj Parent;
    public string Rel { get { return Name == "." ? "" : Name; } }
}

static class Scanner {
    // 프로젝트를 모아 둔 최상위 폴더. 정하는 순서: launcher-config.json 의 "root" → 환경 변수 CLAUDE_LAUNCHER_ROOT → 바탕화면\Claude
    public static readonly string Root = FindRoot();
    static readonly string ProjDir = Path.Combine(ClaudeHome, "projects");
    public static string ClaudeHome { get {
        string c = MainConfigEnv();
        return !string.IsNullOrEmpty(c) ? c : Path.Combine(Environment.GetEnvironmentVariable("USERPROFILE"), ".claude");
    } }
    // 기본 계정의 설정 폴더(CLAUDE_CONFIG_DIR). 런처를 다른 계정 탭 안에서 띄우면 그 계정 폴더(.claude-accounts\이름)가 물려 들어오는데,
    // 그 값은 기본 계정이 아니므로 버린다(없는 것으로 본다). 탭을 열 때 잠깐 계정 폴더로 바꿔 두는 사이에 읽어도 기본 폴더가 나온다.
    public static string MainConfigEnv() {
        string c = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
        if (string.IsNullOrEmpty(c)) return null;
        string acc = Environment.GetEnvironmentVariable("CLAUDE_ACCOUNTS_DIR");
        if (string.IsNullOrEmpty(acc)) acc = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude-accounts");
        try {
            string a = Path.GetFullPath(acc).TrimEnd('\\') + "\\", f = Path.GetFullPath(c).TrimEnd('\\') + "\\";
            if (f.StartsWith(a, StringComparison.OrdinalIgnoreCase)) return null;
        } catch { }
        return c;
    }
    static string FindRoot() {
        try {
            string cfg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "launcher-config.json");
            if (File.Exists(cfg)) {
                var o = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(cfg, Encoding.UTF8)) as Dictionary<string, object>;
                object r;
                if (o != null && o.TryGetValue("root", out r) && r is string && ((string)r).Trim().Length > 0)
                    return Path.GetFullPath(Environment.ExpandEnvironmentVariables(((string)r).Trim())).TrimEnd('\\');
            }
        } catch { }
        string env = Environment.GetEnvironmentVariable("CLAUDE_LAUNCHER_ROOT");
        if (!string.IsNullOrEmpty(env)) return Path.GetFullPath(env).TrimEnd('\\');
        return Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Claude");
    }
    static readonly string Prefix = Regex.Replace(Root, "[^A-Za-z0-9]", "-");
    static readonly Regex RxCwd = new Regex(@"""cwd"":""((?:[^""\\]|\\.)*)""");
    static readonly Regex RxCustom = new Regex(@"""customTitle"":""((?:[^""\\]|\\.)*)""");
    static readonly Regex RxAi = new Regex(@"""aiTitle"":""((?:[^""\\]|\\.)*)""");
    static readonly Regex RxTags = new Regex(@"<([A-Za-z][\w-]*)[^>]*>[\s\S]*?</\1>");
    static readonly Dictionary<string, Session> cache = new Dictionary<string, Session>(StringComparer.OrdinalIgnoreCase);
    static readonly object gate = new object();

    static string Unesc(string s) { try { return Regex.Unescape(s); } catch { return s; } }

    static string FirstPrompt(string line) {
        if (line.Length > 2000000) return null;
        try {
            var js = new JavaScriptSerializer(); js.MaxJsonLength = int.MaxValue;
            var d = js.DeserializeObject(line) as Dictionary<string, object>;
            if (d == null) return null;
            object v;
            if (d.TryGetValue("isMeta", out v) && v is bool && (bool)v) return null;
            if (d.TryGetValue("isSidechain", out v) && v is bool && (bool)v) return null;
            if (!d.TryGetValue("message", out v)) return null;
            var msg = v as Dictionary<string, object>; if (msg == null) return null;
            object c; if (!msg.TryGetValue("content", out c)) return null;
            var texts = new List<string>();
            if (c is string) texts.Add((string)c);
            else if (c is IEnumerable) {
                foreach (var p in (IEnumerable)c) {
                    var pd = p as Dictionary<string, object>;
                    if (pd != null && pd.ContainsKey("type") && "text".Equals(pd["type"]) && pd.ContainsKey("text")) texts.Add(pd["text"] as string ?? "");
                }
            }
            foreach (var t0 in texts) {
                string t = RxTags.Replace(t0, "").Trim();
                if (t.Length > 0 && !t.StartsWith("<")) return Regex.Replace(t, @"\s+", " ");
            }
        } catch { }
        return null;
    }

    static Session Read(FileInfo f) {
        var s = new Session();
        s.Id = Path.GetFileNameWithoutExtension(f.Name); s.FilePath = f.FullName; s.Time = f.LastWriteTime; s.Len = f.Length; s.Stamp = f.LastWriteTimeUtc.Ticks;
        string custom = null, ai = null;
        using (var fs = new FileStream(f.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            var sr = new StreamReader(fs, new UTF8Encoding(false), false, 65536);
            for (int n = 0; n < 400; n++) {
                string line = sr.ReadLine(); if (line == null) break;
                Match m;
                if (s.Cwd == null) { m = RxCwd.Match(line); if (m.Success) s.Cwd = Unesc(m.Groups[1].Value); }
                if (s.First == null && line.Contains("\"type\":\"user\"")) s.First = FirstPrompt(line);
                if (line.Contains("\"customTitle\"")) { m = RxCustom.Match(line); if (m.Success) custom = Unesc(m.Groups[1].Value); }
                if (line.Contains("\"aiTitle\"")) { m = RxAi.Match(line); if (m.Success) ai = Unesc(m.Groups[1].Value); }
                if (s.Cwd != null && s.First != null) break;
            }
            long len = fs.Length; int take = (int)Math.Min(len, 3L * 1024 * 1024);
            fs.Seek(len - take, SeekOrigin.Begin);
            byte[] buf = new byte[take]; int read = 0;
            while (read < take) { int r = fs.Read(buf, read, take - read); if (r <= 0) break; read += r; }
            string tail = Encoding.UTF8.GetString(buf, 0, read);
            MatchCollection mc = RxCustom.Matches(tail); if (mc.Count > 0) custom = Unesc(mc[mc.Count - 1].Groups[1].Value);
            mc = RxAi.Matches(tail); if (mc.Count > 0) ai = Unesc(mc[mc.Count - 1].Groups[1].Value);
        }
        s.Title = custom ?? ai ?? s.First;
        if (s.Title != null) s.Title = Regex.Replace(s.Title, @"\s+", " ").Trim();
        if (s.Cwd != null) {
            string cwd = s.Cwd.TrimEnd('\\');
            if (cwd.Equals(Root, StringComparison.OrdinalIgnoreCase)) s.Project = ".";
            else if (cwd.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase)) {
                string rel = cwd.Substring(Root.Length + 1);
                s.Project = rel.Split('\\')[0];
                string rest = rel.Substring(s.Project.Length).TrimStart('\\');
                var wm = Regex.Match(rest, @"^\.claude\\worktrees\\([^\\]+)");
                if (wm.Success) s.Worktree = wm.Groups[1].Value; else if (rest.Length > 0) s.Worktree = rest;
            }
        }
        return s;
    }

    // 읽은 결과를 파일로 남긴다. 다음에 켤 때 바뀐 세션 파일만 다시 읽는다.
    static readonly string CacheFile = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, @"cache\sessions.json");
    static bool loaded, dirty;
    static void LoadCache() {
        loaded = true;
        try {
            if (!File.Exists(CacheFile)) return;
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            foreach (var s in js.Deserialize<List<Session>>(File.ReadAllText(CacheFile, Encoding.UTF8)))
                if (s != null && s.FilePath != null) cache[s.FilePath] = s;
        } catch { }
    }
    static void SaveCache() {
        try {
            Directory.CreateDirectory(Path.GetDirectoryName(CacheFile));
            var js = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
            // 지워진 세션 파일의 항목은 캐시에서도 지운다(첫 질문 사본이 남지 않게).
            foreach (var k in cache.Keys.Where(x => !File.Exists(x)).ToList()) cache.Remove(k);
            File.WriteAllText(CacheFile + ".tmp", js.Serialize(cache.Values.ToList()), Encoding.UTF8);
            if (File.Exists(CacheFile)) File.Delete(CacheFile);
            File.Move(CacheFile + ".tmp", CacheFile);
        } catch { }
    }
    public static List<Session> ScanAll() {
        lock (gate) {
            if (!loaded) LoadCache();
            dirty = false;
            var list = new List<Session>();
            var pd = new DirectoryInfo(ProjDir); if (!pd.Exists) return list;
            foreach (var d in pd.GetDirectories()) {
                if (!(d.Name.Equals(Prefix, StringComparison.OrdinalIgnoreCase) || d.Name.StartsWith(Prefix + "-", StringComparison.OrdinalIgnoreCase))) continue;
                foreach (var f in d.GetFiles("*.jsonl")) {
                    Session s, c;
                    if (cache.TryGetValue(f.FullName, out c) && c.Len == f.Length && c.Stamp == f.LastWriteTimeUtc.Ticks) { s = c; s.Time = f.LastWriteTime; }
                    else {
                        // 쓰는 중이라 잠깐 못 읽으면 지난번에 읽은 값으로 보인다. 목록에서 사라지지 않게 한다.
                        try { s = Read(f); } catch { if (c == null) continue; s = c; s.Time = f.LastWriteTime; }
                        if (s != c) { cache[f.FullName] = s; dirty = true; }
                    }
                    Annotate(s);
                    if (s.Rel != null && !string.IsNullOrEmpty(s.Title)) list.Add(s);
                }
            }
            if (dirty) SaveCache();
            return list;
        }
    }

    public static void Annotate(Session s) {
        s.Rel = null; s.Wt = null;
        if (s.Cwd == null) return;
        string cwd = s.Cwd.TrimEnd('\\'), rel;
        if (cwd.Equals(Root, StringComparison.OrdinalIgnoreCase)) rel = "";
        else if (cwd.StartsWith(Root + "\\", StringComparison.OrdinalIgnoreCase)) rel = cwd.Substring(Root.Length + 1);
        else return;
        // 작업본(.claude\worktrees\이름) 안에서 연 세션은 그 작업본을 가진 폴더의 세션으로 본다.
        string r2 = "\\" + rel;
        var m = Regex.Match(r2, @"\\\.claude\\worktrees\\([^\\]+)", RegexOptions.IgnoreCase);
        if (m.Success) { s.Wt = m.Groups[1].Value; rel = r2.Substring(0, m.Index).TrimStart('\\'); }
        s.Rel = rel;
    }

    // 폴더 트리에 넣지 않는 폴더: 숨김, 점으로 시작, 내려받은 꾸러미 폴더.
    static readonly HashSet<string> SkipDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "node_modules", "__pycache__", "venv", "$RECYCLE.BIN", "System Volume Information" };
    static List<string> DiskKids(string rel) {
        var res = new List<string>();
        try {
            foreach (var d in new DirectoryInfo(rel.Length == 0 ? Root : Path.Combine(Root, rel)).GetDirectories()) {
                if (d.Name.StartsWith(".") || SkipDirs.Contains(d.Name) || (d.Attributes & FileAttributes.Hidden) != 0) continue;
                res.Add(rel.Length == 0 ? d.Name : rel + "\\" + d.Name);
            }
        } catch { }
        return res;
    }
    static string ParentOf(string rel) { int i = rel.LastIndexOf('\\'); return i < 0 ? "" : rel.Substring(0, i); }
    public static bool Under(string rel, string folder) {
        if (rel == null) return false;
        if (folder.Length == 0) return true;
        return rel.Equals(folder, StringComparison.OrdinalIgnoreCase) || rel.StartsWith(folder + "\\", StringComparison.OrdinalIgnoreCase);
    }

    // 왼쪽 트리(Orca처럼): 맨 위 최상위 폴더, 그 아래 프로젝트(최상위 바로 아래 폴더)만 둔다. 하위 폴더는 보이지 않는다.
    // 프로젝트를 펼치면 그 안의 작업본(.claude\worktrees\이름)이 한 줄씩 나온다. 하위 폴더에서 연 세션은 그 프로젝트의 세션으로 센다.
    public static string TopOf(string rel) { if (string.IsNullOrEmpty(rel)) return ""; int i = rel.IndexOf('\\'); return i < 0 ? rel : rel.Substring(0, i); }
    static List<string> DiskWorktrees(string top) {
        var res = new List<string>();
        try { var d = new DirectoryInfo(Path.Combine(Root, top, ".claude", "worktrees")); if (d.Exists) foreach (var w in d.GetDirectories()) res.Add(w.Name); } catch { }
        return res;
    }
    public static List<Proj> Tree(List<Session> all, ICollection<string> open) {
        var tops = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var k in DiskKids("")) tops.Add(k);
        // 세션 기록에만 남은 폴더(이름을 바꾸었거나 지운 옛 폴더)는 트리에 넣지 않는다. 디스크에 있는 폴더만 보인다.
        var res = new List<Proj>();
        var rootOwn = all.Where(x => x.Rel != null && x.Rel.Length == 0 && x.Wt == null).ToList();
        res.Add(new Proj { Name = ".", Dir = Root, Depth = 0, Display = "Claude 폴더", Count = rootOwn.Count, Total = all.Count,
            Last = all.Count > 0 ? all.Max(x => x.Time) : DateTime.MinValue });
        var list = tops.Select(n => {
            var sub = all.Where(x => Under(x.Rel, n)).ToList();
            var wts = new HashSet<string>(sub.Where(x => x.Wt != null).Select(x => x.Wt), StringComparer.OrdinalIgnoreCase);
            foreach (var w in DiskWorktrees(n)) wts.Add(w);
            var p = new Proj { Name = n, Top = n, Dir = Path.Combine(Root, n), Depth = 0, Display = n,
                Count = sub.Count(x => x.Wt == null), Total = sub.Count, WtCount = wts.Count,
                Last = sub.Count > 0 ? sub.Max(x => x.Time) : DateTime.MinValue };
            p.HasKids = wts.Count > 0; p.Open = p.HasKids && open.Contains(n);
            return new { p, sub, wts };
        }).OrderByDescending(x => x.p.Last).ThenBy(x => x.p.Display, StringComparer.CurrentCultureIgnoreCase);
        foreach (var it in list) {
            res.Add(it.p);
            if (!it.p.Open) continue;
            foreach (var w in it.wts.Select(w => new { w, ss = it.sub.Where(x => w.Equals(x.Wt, StringComparison.OrdinalIgnoreCase)).ToList() })
                                    .OrderByDescending(x => x.ss.Count > 0 ? x.ss.Max(s => s.Time) : DateTime.MinValue)) {
                // 작업본 폴더: 세션이 열린 곳을 따른다(하위 폴더의 작업본도 있다). 세션이 없으면 프로젝트 바로 아래 작업본.
                string dir = Path.Combine(Root, it.p.Top, ".claude", "worktrees", w.w);
                var s0 = w.ss.FirstOrDefault(s => s.Cwd != null);
                if (s0 != null) { string mark = "\\.claude\\worktrees\\" + w.w; int k = s0.Cwd.IndexOf(mark, StringComparison.OrdinalIgnoreCase); if (k > 0) dir = s0.Cwd.Substring(0, k + mark.Length); }
                res.Add(new Proj { Name = it.p.Top + "\\.claude\\worktrees\\" + w.w, Top = it.p.Top, Wt = w.w, Dir = dir, Depth = 1, Display = w.w,
                    Count = w.ss.Count, Total = w.ss.Count, Last = w.ss.Count > 0 ? w.ss.Max(s => s.Time) : DateTime.MinValue });
            }
        }
        return res;
    }
}



// ---------- 의사 콘솔(ConPTY) ----------
[StructLayout(LayoutKind.Sequential)] public struct COORD { public short X, Y; }
[StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
public struct STARTUPINFO {
    public int cb; public string lpReserved, lpDesktop, lpTitle;
    public int dwX, dwY, dwXSize, dwYSize, dwXCountChars, dwYCountChars, dwFillAttribute, dwFlags;
    public short wShowWindow, cbReserved2; public IntPtr lpReserved2, hStdInput, hStdOutput, hStdError;
}
[StructLayout(LayoutKind.Sequential)] public struct STARTUPINFOEX { public STARTUPINFO StartupInfo; public IntPtr lpAttributeList; }
[StructLayout(LayoutKind.Sequential)] public struct PROCESS_INFORMATION { public IntPtr hProcess, hThread; public int dwProcessId, dwThreadId; }

static class K32 {
    [DllImport("kernel32.dll", SetLastError = true)] public static extern int CreatePseudoConsole(COORD size, SafeFileHandle hInput, SafeFileHandle hOutput, uint flags, out IntPtr phPC);
    [DllImport("kernel32.dll")] public static extern int ResizePseudoConsole(IntPtr hPC, COORD size);
    [DllImport("kernel32.dll")] public static extern void ClosePseudoConsole(IntPtr hPC);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool CreatePipe(out SafeFileHandle r, out SafeFileHandle w, IntPtr sa, int size);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool InitializeProcThreadAttributeList(IntPtr list, int count, int flags, ref IntPtr size);
    [DllImport("kernel32.dll", SetLastError = true)] public static extern bool UpdateProcThreadAttribute(IntPtr list, uint flags, IntPtr attr, IntPtr value, IntPtr size, IntPtr prev, IntPtr ret);
    [DllImport("kernel32.dll")] public static extern void DeleteProcThreadAttributeList(IntPtr list);
    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    public static extern bool CreateProcessW(string app, StringBuilder cmd, IntPtr pa, IntPtr ta, bool inherit, uint flags, IntPtr env, string cwd, ref STARTUPINFOEX si, out PROCESS_INFORMATION pi);
    [DllImport("kernel32.dll")] public static extern uint WaitForSingleObject(IntPtr h, uint ms);
    [DllImport("kernel32.dll")] public static extern bool CloseHandle(IntPtr h);
    [DllImport("kernel32.dll")] public static extern bool TerminateProcess(IntPtr h, uint code);
}

class Pty {
    IntPtr hPC, hProc, attr; FileStream inS, outS; bool closed;
    public Action<string> Output; public Action Exited;

    public void Start(string cmd, string cwd, int cols, int rows) {
        SafeFileHandle inR, inW, outR, outW;
        if (!K32.CreatePipe(out inR, out inW, IntPtr.Zero, 0) || !K32.CreatePipe(out outR, out outW, IntPtr.Zero, 0)) throw new Exception("파이프를 만들지 못했습니다.");
        int hr = K32.CreatePseudoConsole(new COORD { X = (short)cols, Y = (short)rows }, inR, outW, 0, out hPC);
        if (hr != 0) throw new Exception("의사 콘솔을 만들지 못했습니다. (" + hr + ")");
        inR.Dispose(); outW.Dispose();
        inS = new FileStream(inW, FileAccess.Write, 1, false);
        outS = new FileStream(outR, FileAccess.Read, 1, false);

        IntPtr size = IntPtr.Zero;
        K32.InitializeProcThreadAttributeList(IntPtr.Zero, 1, 0, ref size);
        attr = Marshal.AllocHGlobal(size);
        if (!K32.InitializeProcThreadAttributeList(attr, 1, 0, ref size)) throw new Exception("속성 목록 실패");
        if (!K32.UpdateProcThreadAttribute(attr, 0, (IntPtr)0x00020016, hPC, (IntPtr)IntPtr.Size, IntPtr.Zero, IntPtr.Zero)) throw new Exception("속성 설정 실패");
        var si = new STARTUPINFOEX();
        si.StartupInfo.cb = Marshal.SizeOf(typeof(STARTUPINFOEX));
        si.StartupInfo.dwFlags = 0x100; // STARTF_USESTDHANDLES: 부모의 표준 입출력을 물려받지 않게
        si.lpAttributeList = attr;
        PROCESS_INFORMATION pi;
        if (!K32.CreateProcessW(null, new StringBuilder(cmd), IntPtr.Zero, IntPtr.Zero, false, 0x00080000, IntPtr.Zero, cwd, ref si, out pi))
            throw new Exception("프로그램을 시작하지 못했습니다. (오류 " + Marshal.GetLastWin32Error() + ")");
        K32.CloseHandle(pi.hThread);
        hProc = pi.hProcess;

        var rt = new Thread(ReadLoop) { IsBackground = true }; rt.Start();
        var wt = new Thread(delegate () {
            K32.WaitForSingleObject(hProc, 0xFFFFFFFF);
            Thread.Sleep(250);
            if (Exited != null) Exited();
            Close();
        }) { IsBackground = true };
        wt.Start();
    }

    void ReadLoop() {
        var dec = new UTF8Encoding(false).GetDecoder();
        byte[] buf = new byte[65536]; char[] cb = new char[65536 + 8];
        while (true) {
            int n;
            try { n = outS.Read(buf, 0, buf.Length); } catch { break; }
            if (n <= 0) break;
            int c = dec.GetChars(buf, 0, n, cb, 0);
            if (c > 0 && Output != null) Output(new string(cb, 0, c));
        }
        // 읽기 핸들을 바로 놓는다. 종료자를 기다리면 탭을 열고 닫을 때마다 핸들이 쌓인다(감사 24번).
        try { outS.Dispose(); } catch { }
    }

    public void Write(string s) {
        if (closed || inS == null) return;
        try { var b = Encoding.UTF8.GetBytes(s); inS.Write(b, 0, b.Length); inS.Flush(); } catch { }
    }
    public void Resize(int cols, int rows) {
        if (closed || hPC == IntPtr.Zero) return;
        K32.ResizePseudoConsole(hPC, new COORD { X = (short)Math.Max(2, cols), Y = (short)Math.Max(2, rows) });
    }
    public void Kill() {
        if (hProc != IntPtr.Zero && !closed) { try { K32.TerminateProcess(hProc, 1); } catch { } }
        ThreadPool.QueueUserWorkItem(delegate { Close(); });
    }
    readonly object gate = new object();
    void Close() {
        lock (gate) {
            if (closed) return; closed = true;
            try { if (hPC != IntPtr.Zero) K32.ClosePseudoConsole(hPC); } catch { }
            try { if (inS != null) inS.Dispose(); } catch { }
            if (attr != IntPtr.Zero) { K32.DeleteProcThreadAttributeList(attr); Marshal.FreeHGlobal(attr); attr = IntPtr.Zero; }
            if (hProc != IntPtr.Zero) { K32.CloseHandle(hProc); }
        }
    }
}


// 플랜 칸 고양이(사용자 고양이처럼 노르웨이 숲 장모 갈색 줄무늬, 흰 가슴·배·발, 목 갈기·귀 끝 털, 날씬하게): 일하는 동안은 안전모 쓰고 곡괭이질, 쉬는 동안은 방석 위에서 몸을 말고 낮잠.
// 뉴테이크 이미지 생성으로 뽑은 캐릭터 시트(위 줄 일하기 4칸, 아래 줄 자기 4칸, 칸마다 180x120)를 잘라 쓴다.
static class AgentArt {
    public const string Sheet = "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";
}
static class CatArt {
    const int FW = 200, FH = 120;
    const string Sheet = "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";
    // 고양이 칸 배경: 작업 중(불 켠 갱도) / 쉬는 중(어두운 갱도)
    const string BgBusy = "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";
    const string BgRest = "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";
    static BitmapSource sheet;
    static BitmapSource Img(string b64) {
        var bi = new BitmapImage();
        bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = new MemoryStream(Convert.FromBase64String(b64)); bi.EndInit(); bi.Freeze();
        return bi;
    }
    static BitmapSource Load() { return sheet ?? (sheet = Img(Sheet)); }
    static BitmapSource[] Row(int r) {
        var s = Load(); var a = new BitmapSource[4];
        for (int i = 0; i < 4; i++) { var c = new CroppedBitmap(s, new Int32Rect(i * FW, r * FH, FW, FH)); c.Freeze(); a[i] = c; }
        return a;
    }
    public static BitmapSource[] Work() { return Row(0); }
    public static BitmapSource[] Rest() { return Row(1); }
    static BitmapSource bgB, bgR;
    public static BitmapSource Background(bool busy) { return busy ? (bgB ?? (bgB = Img(BgBusy))) : (bgR ?? (bgR = Img(BgRest))); }
}

// 세션 상태 아이콘(이미지 모델로 그린 것): 0 작업 중, 1 답 기다림, 2 쉼, 3 끝남.
static class StateArt {
    static readonly string[] Src = { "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" };
    // 0 작업 중은 그린 그림(주황 고리)을 쓰고, 나머지는 색·모양이 또렷한 도형으로 그린다(색만으로 구분하지 않게 모양도 다르게).
    // 1 끝남·안 봄: 초록 원 + 체크, 2 쉼(봤음): 속이 빈 초록 고리, 3 닫힘: 회색 ×, 4 확인 필요(허락 기다림): 노랑 원 + 느낌표.
    static readonly ImageSource[] cache = new ImageSource[5];
    public static ImageSource Get(int st) {
        if (st < 0 || st > 4) st = 2;
        if (cache[st] == null) {
            if (st == 0) { var bi = new BitmapImage(); bi.BeginInit(); bi.CacheOption = BitmapCacheOption.OnLoad; bi.StreamSource = new MemoryStream(Convert.FromBase64String(Src[0])); bi.EndInit(); bi.Freeze(); cache[st] = bi; }
            else cache[st] = Vec(st);
        }
        return cache[st];
    }
    public const string Green = "#5FD08A", Yellow = "#F2C94C";
    static Brush C(string h) { var b = (Brush)new BrushConverter().ConvertFromString(h); b.Freeze(); return b; }
    static Pen Ln(Brush b, double w) { var p = new Pen(b, w) { StartLineCap = PenLineCap.Round, EndLineCap = PenLineCap.Round, LineJoin = PenLineJoin.Round }; p.Freeze(); return p; }
    static ImageSource Vec(int st) {
        var g = new DrawingGroup();
        g.Children.Add(new GeometryDrawing(Brushes.Transparent, null, new RectangleGeometry(new Rect(0, 0, 64, 64))));
        var dark = C("#14201A");
        if (st == 1) {
            g.Children.Add(new GeometryDrawing(C(Green), null, new EllipseGeometry(new Point(32, 32), 27, 27)));
            g.Children.Add(new GeometryDrawing(null, Ln(dark, 7), Geometry.Parse("M19,33 L28,42 L45,23")));
        } else if (st == 2) {
            g.Children.Add(new GeometryDrawing(null, Ln(C("#B35FD08A"), 5), new EllipseGeometry(new Point(32, 32), 17, 17)));
        } else if (st == 3) {
            g.Children.Add(new GeometryDrawing(null, Ln(C("#80FFFFFF"), 5), Geometry.Parse("M22,22 L42,42 M42,22 L22,42")));
        } else {
            g.Children.Add(new GeometryDrawing(C(Yellow), null, new EllipseGeometry(new Point(32, 32), 27, 27)));
            g.Children.Add(new GeometryDrawing(null, Ln(dark, 7), Geometry.Parse("M32,17 L32,35")));
            g.Children.Add(new GeometryDrawing(dark, null, new EllipseGeometry(new Point(32, 46), 4.5, 4.5)));
        }
        g.Freeze(); var di = new DrawingImage(g); di.Freeze(); return di;
    }
}
class TermTab {
    // 상태: 일하다 멈췄는데 아직 그 탭을 안 봤으면 '답 기다림'.
    public bool WasBusy, Unseen, FakeBusy, WasWait, FakeWait;
    // 사용자가 마지막으로 답한 때(Enter, 숫자 한 개, Esc, Ctrl+C). 허락 창에 답했으면 '확인 필요' 표시를 지운다.
    public DateTime LastAnswer;
    public int Id; public string Title, Dir, Cmd, SessionId;
    // Kind: null이면 클로드 탭, "gemini"면 agy 탭. GemAg: 이 탭의 클로드가 부른 agy(제미나이) 에이전트 카드.
    public string Kind, PlanId; public Dictionary<string, object> GemAg; public DateTime GemAgM;
    // 다른 탭이 맡겨 연 제미나이 탭: 자기를 부른 탭의 플랜 파일 이름(그 플랜을 같이 쓴다). 상태·대화 목록용 PlanId 는 따로 둔다(세션 id 가 겹치지 않게).
    public string SharedPlan;
    public bool Started, Exited; public Pty Pty; public string Key;
    public Dictionary<string, object> St, Pane; public DateTime StM, PaneM;
    public string PendModel, PendEffort; public DateTime PendAt;
    public bool HandoffWaiting, HandoffScanning; public string HandoffTranscript; public long HandoffOffset; public DateTime HandoffAt;
    // 인계 문서 훑기: 시작한 때, 받아 둔 인계 본문, 몇 번째 훑기인지(늦게 끝난 훑기의 결과를 버리는 데 쓴다).
    public int HandoffScanId; public DateTime HandoffScanAt; public string HandoffBody; public string HandoffSnap;
    // 자동 허용을 끈 제미나이 탭이라 편지를 미루고 있다고 이미 알렸는지.
    public bool MailHoldTold;
    // 탭을 연 때. 새 제미나이 탭은 첫 차례(안내문)가 끝난 뒤부터 편지를 받는다: GemBusySeen 작업 중 표시를 본 적 있음, GemTurnSeen 첫 차례가 끝남.
    public DateTime OpenedAt = DateTime.UtcNow; public bool GemBusySeen, GemTurnSeen;
    // 사용자가 마지막으로 Tab을 누른 때. 허락 창에서 Tab을 누르면 덧붙일 말을 쓰는 칸이 열려, 그 뒤의 숫자는 선택이 아니라 글자가 된다.
    public DateTime LastTab;
    // 사용자가 마지막으로 Esc·Ctrl+C를 누른 때(차례를 끊었는지 보는 데 쓴다).
    public DateTime LastEsc;
    // Advisor: 이 탭을 연 어드바이저(fable/opus/off). null 이면 설정 파일(advisorModel)을 따른 것.
    public string Advisor;
    public bool Ultra, UltraPending; public DateTime UltraSetAt; public long UltraScan = -1; public bool UltraFlag;
    public readonly StringBuilder Buf = new StringBuilder(); public bool FlushPending; public DateTime LastOut;
    // 세션 간 편지: 사용자가 마지막으로 친 때, 마지막으로 편지를 넣은 때.
    public DateTime LastInput, MailAt; public int MailTyped; public bool Draft;
    // 컨텍스트가 인계 기준(450k)을 넘어 런처가 자동으로 이어 진행하기를 이미 시작했는지(한 탭에 한 번).
    public bool AutoHandoffDone;
    // 이전 세션에서 켜져 있던 /goal 목표. 새 세션 첫 차례가 끝나면 런처가 /goal 로 다시 켠다(목표는 세션마다 따로라 인계로 넘어가지 않는다).
    public string PendingGoal;
    // /goal 을 다시 켠 때(UTC). 그 글과 Enter 사이에 인계 지시·편지가 끼어들어 /goal 원문 뒤에 붙지 않게 잠시 다른 입력을 미룬다(20단계 ①).
    public DateTime GoalTypedAt;
    // 인계 전 옛 탭들의 키(A→B→C 순서로 쌓인다). 옛 키로 온 편지·답을 이 탭이 받는다(20단계 ⑩, 12-14 mail/13496-5 일).
    public List<string> PrevKeys = new List<string>();
    // 이 탭을 연 클로드 계정. null이면 기본 계정(~/.claude).
    public string Account;
    // 로그인 탭: 이 탭에서 로그인을 기다리는 계정. 로그인을 마치면(자격 정보가 생기면) LoginSwitch일 때 새 탭 계정을 이 계정으로 바꾼다.
    public string LoginFor; public bool LoginSwitch;
}

public class ProjVM : System.ComponentModel.INotifyPropertyChanged { public Proj P { get; set; } public string Display { get; set; } public string Glyph { get; set; }
    string sub; public string Sub { get { return sub; } set { if (sub == value) return; sub = value; N("Sub"); } }
    // 열린 탭 줄: 한 줄로 상태 점, AI 표시, 이름, 상태 글을 보인다.
    public Visibility FolderVis { get; set; } public Visibility TabVis { get; set; } public string Badge { get; set; } public Brush BadgeBrush { get; set; }
    bool busy; public bool Busy { get { return busy; } set { if (busy == value) return; busy = value; N("Busy"); } }
    int state = 2; public int State { get { return state; } set { if (state == value) return; state = value; N("State"); N("Icon"); } }
    public ImageSource Icon { get { return StateArt.Get(state); } }
    Brush dot; public Brush Dot { get { return dot; } set { if (dot == value) return; dot = value; N("Dot"); } }
    void N(string n) { var h = PropertyChanged; if (h != null) h(this, new System.ComponentModel.PropertyChangedEventArgs(n)); }
    public event System.ComponentModel.PropertyChangedEventHandler PropertyChanged;
    public string CountText { get; set; } public string TimeText { get; set; } public Visibility CountVis { get; set; } public double NameSize { get; set; } public Brush NameBrush { get; set; }
    public CornerRadius TabCorner { get; set; } public Thickness TabPad { get; set; }    public Thickness Indent { get; set; } public string Chev { get; set; } public Visibility ChevVis { get; set; } public List<GuideVM> Guides { get; set; } }
// 폴더 트리 연결선 한 토막(세로줄 또는 가로 눈금).
public class GuideVM { public Thickness M { get; set; } public double W { get; set; } public double H { get; set; } public VerticalAlignment VA { get; set; } }
public class SessVM { public Session S { get; set; } public string Title { get; set; } public string When { get; set; } public string Sub { get; set; } public string Worktree { get; set; } public Visibility WtVis { get; set; }
    public string Group { get; set; } public string Wt { get; set; } public Visibility WtNameVis { get; set; } public Visibility RowVis { get; set; } }

// ---------- 그래픽 수준: 약한 그래픽카드에서는 번짐·그림자를 빼고 애니메이션 장수를 줄인다 ----------
// launcher-config.json 의 "graphics": "lite"(가볍게) | "full"(전부) | "auto"(기본: 그래픽카드를 보고 정함).
// auto 는 WPF 렌더링 등급이 2 미만이거나 그래픽 메모리가 2GB 이하이면 가볍게 한다.
static class Gfx {
    public static bool Lite;
    public static string Why = "";
    public static void Detect() {
        string mode = "auto";
        try {
            string cfg = Path.Combine(AppDomain.CurrentDomain.BaseDirectory, "launcher-config.json");
            if (File.Exists(cfg)) {
                var o = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(cfg, Encoding.UTF8)) as Dictionary<string, object>;
                object g; if (o != null && o.TryGetValue("graphics", out g) && g is string) mode = ((string)g).Trim().ToLowerInvariant();
            }
        } catch { }
        if (mode == "full") { Why = "설정: full"; return; }
        if (mode == "lite") { Lite = true; Why = "설정: lite"; return; }
        if ((RenderCapability.Tier >> 16) < 2) { Lite = true; Why = "렌더링 등급 " + (RenderCapability.Tier >> 16); return; }
        try {
            ulong max = 0; string name = "";
            using (var s = new System.Management.ManagementObjectSearcher("SELECT Name, AdapterRAM FROM Win32_VideoController"))
                foreach (System.Management.ManagementObject m in s.Get()) {
                    object v = m["AdapterRAM"]; if (v == null) continue;
                    ulong r = Convert.ToUInt64(v); if (r > max) { max = r; name = Convert.ToString(m["Name"]); }
                }
            if (max > 0 && max <= (2UL << 30)) { Lite = true; Why = name + " " + (max >> 20) + "MB"; }
        } catch { }
    }
    // 가벼운 모드: 모든 애니메이션 기본 장수를 초당 20장으로, XAML의 번짐·그림자 효과는 빼고, 바탕은 불투명하게.
    public static void Apply() {
        if (!Lite) return;
        Timeline.DesiredFrameRateProperty.OverrideMetadata(typeof(Timeline), new FrameworkPropertyMetadata { DefaultValue = 20 });
    }
    public static string Xaml(string x) {
        if (!Lite) return x;
        x = Regex.Replace(x, @"<Border\.Effect>.*?</Border\.Effect>", "", RegexOptions.Singleline);
        return x.Replace("<Border Background=\"#A6121216\"/>", "<Border Background=\"#FF0D0D10\"/>");
    }
}

class Launcher {
    Window w; ListBox lbProj, lbSess; TextBox search, newName; TextBlock hint, txtProj, txtProjSub, status, emptyText, newErr; FrameworkElement empty, newBox; Grid content, termHost;
    Button btnOpen, btnNew, btnFolder, btnRefresh, btnMax, btnNewProj, btnGem;
    FrameworkElement listPane, termCard, tabScroll; StackPanel tabStrip; Panel folderStrip; string tabFolder; readonly Dictionary<string, TermTab> lastInFolder = new Dictionary<string, TermTab>(StringComparer.OrdinalIgnoreCase);
    List<Session> all = new List<Session>(); List<Proj> projects = new List<Proj>(); List<SessVM> shown = new List<SessVM>();
    DateTime lastScan = DateTime.MinValue; bool scanning, rescanAgain; string shot; bool demo;
    string pendingProj; bool pendingStart;
    // 폴더 트리에서 펼친 폴더, 하위 폴더 세션까지 보일지. cache\view.txt 에 남긴다.
    HashSet<string> openDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase); bool withSub; Button btnSub; TextBlock txtSub;
    static string ViewFile { get { return System.IO.Path.Combine(BaseDir, @"cache\view.txt"); } }
    void LoadView() {
        try { foreach (var l in File.ReadAllLines(ViewFile, Encoding.UTF8)) { if (l == "#sub=1") withSub = true; else if (l.Length > 0 && !l.StartsWith("#")) openDirs.Add(l); } } catch { }
    }
    void SaveView() {
        try { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(ViewFile)); File.WriteAllLines(ViewFile, new[] { withSub ? "#sub=1" : "#sub=0" }.Concat(openDirs), new UTF8Encoding(false)); } catch { }
    }
    WV2 web; bool webReady; readonly List<string> queue = new List<string>();
    readonly List<TermTab> tabs = new List<TermTab>(); TermTab activeTab; int nextId = 1;
    readonly JavaScriptSerializer json = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
    ColumnDefinition colProj, colGap1, colGap2, colPanel; FrameworkElement panel, actions, projCard; StackPanel panelBody;
    TextBlock txtModel, txtEffort, chipNote; Button btnModel, btnEffort, btnPanel; bool panelOn = true;
    Button btnCompact; TextBlock txtCompact; System.Windows.Controls.Primitives.Popup compactPop; DateTime compactClosedAt;
    int compactWindow = 550000; List<string> compactItems = new List<string> { "origin", "plan", "wait", "approved", "prefs", "done", "now" };
    // 빼면 압축·인계 뒤 처음 의도와 승인 상태가 사라지는 항목. 압축 설정에서 꺼도 늘 넣는다(2026-12-14 인계 분석).
    static string[] COMPACT_LOCKED = { "origin", "plan", "wait", "approved", "prefs", "now" }; static string[] COMPACT_DEFAULT_ITEMS = { "origin", "plan", "wait", "approved", "prefs", "done", "now" }; string compactCustom = "";
    int footDense; StackPanel footUsage; string panelScroll; FrameworkElement agentsHead; Border ultraGlow, ultraEdge, termCardB; TextBlock ultraLabel; bool ultraShown; DateTime planM; string planText; string planFor; TextBlock handoffNote, txtHandoff; Button btnHandoff;
    ContextMenu picker; bool pickerIsModel; DateTime pickerClosedAt; bool launchUltra;
    // 새로 여는 탭의 어드바이저(null = 설정을 따름, "fable"/"opus", "off").
    string launchAdvisor;
    // 새로 여는 탭의 클로드 계정(null = 기본). 칩: 아래 줄의 계정 버튼.
    string launchAccount = LoadAccount(); Button btnAccount; TextBlock txtAccount; ContextMenu acctMenu; DateTime acctClosedAt;
    string launchModel, launchEffort; DispatcherTimer tick; FileSystemWatcher watcher; int watchPending; string lastSig;
    public static readonly string BaseDir = AppDomain.CurrentDomain.BaseDirectory.TrimEnd('\\');
    // 모델 고르기 목록은 능력이 높은 모델부터 보인다(Fable → Opus → Sonnet → Haiku).
    static readonly string[][] MODELS = { new[] { "fable", "Fable 5.2" }, new[] { "opus", "Opus 5.5" }, new[] { "sonnet", "Sonnet 5.5" }, new[] { "haiku", "Haiku 5.5" } };
    static readonly string[][] EFFORTS = { new[] { "low", "낮음" }, new[] { "medium", "보통" }, new[] { "high", "높음" }, new[] { "xhigh", "매우 높음" }, new[] { "max", "최대" } };

    T F<T>(string n) where T : class { return w.FindName(n) as T; }
    static Brush B(string hex) { return (Brush)new BrushConverter().ConvertFromString(hex); }
    static object R(string key) { return Application.Current.Resources[key]; }

    [DllImport("dwmapi.dll")] static extern int DwmSetWindowAttribute(IntPtr h, int attr, ref int v, int size);
    [DllImport("user32.dll")] static extern bool GetWindowRect(IntPtr h, out RECT r);
    [DllImport("user32.dll")] static extern int GetWindowLong(IntPtr h, int i);
    [DllImport("user32.dll")] static extern int SetWindowLong(IntPtr h, int i, int v);
    [StructLayout(LayoutKind.Sequential)] struct FLASHWINFO { public uint cbSize; public IntPtr hwnd; public uint dwFlags; public uint uCount; public uint dwTimeout; }
    [DllImport("user32.dll")] static extern bool FlashWindowEx(ref FLASHWINFO fi);
    [StructLayout(LayoutKind.Sequential)] struct RECT { public int L, T, R, B; }

    public static bool IsAdmin() { try { return new WindowsPrincipal(WindowsIdentity.GetCurrent()).IsInRole(WindowsBuiltInRole.Administrator); } catch { return false; } }

    public Launcher(Window win, string shotPath, bool demoMode) {
        w = win; shot = shotPath; demo = demoMode;
        lbProj = F<ListBox>("LbProj"); lbSess = F<ListBox>("LbSess"); search = F<TextBox>("Search"); hint = F<TextBlock>("SearchHint");
        txtProj = F<TextBlock>("TxtProj"); txtProjSub = F<TextBlock>("TxtProjSub"); status = F<TextBlock>("Status");
        empty = F<FrameworkElement>("Empty"); emptyText = F<TextBlock>("EmptyText"); content = F<Grid>("Content");
        btnOpen = F<Button>("BtnOpen"); btnNew = F<Button>("BtnNew"); btnFolder = F<Button>("BtnFolder"); btnRefresh = F<Button>("BtnRefresh"); btnMax = F<Button>("BtnMax");
        listPane = F<FrameworkElement>("ListPane"); termCard = F<FrameworkElement>("TermCard"); termHost = F<Grid>("TermHost");
        tabScroll = F<FrameworkElement>("TabScroll"); tabStrip = F<StackPanel>("TabStrip"); folderStrip = F<Panel>("FolderStrip");
        // 탭 줄은 마우스 휠로도 옆으로 넘긴다.
        foreach (var nm in new[] { "TabScrollInner" }) { var sv = F<ScrollViewer>(nm); if (sv != null) sv.PreviewMouseWheel += (s, e) => { sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta / 2.0); e.Handled = true; }; }
        colProj = F<ColumnDefinition>("ColProj"); colGap1 = F<ColumnDefinition>("ColGap1"); colGap2 = F<ColumnDefinition>("ColGap2"); colPanel = F<ColumnDefinition>("ColPanel");
        panel = F<FrameworkElement>("Panel"); actions = F<FrameworkElement>("Actions"); projCard = F<FrameworkElement>("ProjCard"); panelBody = F<StackPanel>("PanelBody");
        txtModel = F<TextBlock>("TxtModel"); txtEffort = F<TextBlock>("TxtEffort"); chipNote = F<TextBlock>("ChipNote");
        btnModel = F<Button>("BtnModel"); btnEffort = F<Button>("BtnEffort"); btnPanel = F<Button>("BtnPanel");
        footUsage = F<StackPanel>("FootUsage"); handoffNote = F<TextBlock>("HandoffNote"); txtHandoff = F<TextBlock>("TxtHandoff"); btnHandoff = F<Button>("BtnHandoff");
        btnHandoff.Click += delegate { Handoff(); };
        btnCompact = F<Button>("BtnCompact"); txtCompact = F<TextBlock>("TxtCompact");
        btnCompact.Click += delegate { ShowCompact(); };
        ((FrameworkElement)actions.Parent).SizeChanged += delegate { FitFooter(); };
        LoadCompact(); UpdateCompactChip();
        ultraGlow = F<Border>("UltraGlow"); ultraEdge = F<Border>("UltraEdge"); ultraLabel = F<TextBlock>("UltraLabel"); termCardB = F<Border>("TermCard");
        ultraLabel.Foreground = Rainbow(false);
        w.SizeChanged += delegate { int d = w.ActualWidth < 1160 ? 2 : w.ActualWidth < 1330 ? 1 : 0; if (d != footDense) { footDense = d; RenderPanel(true); } };
        btnModel.Click += delegate { ShowPicker(btnModel, true); };
        btnEffort.Click += delegate { ShowPicker(btnEffort, false); };
        btnAccount = F<Button>("BtnAccount"); txtAccount = F<TextBlock>("TxtAccount");
        btnAccount.Click += delegate { ShowAccountPicker(); };
        txtAccount.Text = launchAccount ?? "기본 계정";
        btnPanel.Click += delegate { panelOn = !panelOn; Layout(); };
        InitCat();
        tick = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tick.Tick += delegate { Tick(); };
        tick.Start();
        // 상태 파일이 바뀌면 1초를 기다리지 않고 바로 반영한다.
        try {
            Directory.CreateDirectory(StatusPath(""));
            watcher = new FileSystemWatcher(StatusPath(""), "*.json") { NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName };
            FileSystemEventHandler h = (s, e) => {
                if (Interlocked.Exchange(ref watchPending, 1) == 1) return;
                w.Dispatcher.BeginInvoke((Action)delegate { watchPending = 0; Tick(); }, DispatcherPriority.Background);
            };
            watcher.Changed += h; watcher.Created += h;
            watcher.Renamed += (s, e) => h(s, null);
            watcher.EnableRaisingEvents = true;
        } catch { }
        btnNewProj = F<Button>("BtnNewProj"); newBox = F<FrameworkElement>("NewProjBox"); newName = F<TextBox>("NewProjName"); newErr = F<TextBlock>("NewProjErr");

        try { using (var st = Assembly.GetExecutingAssembly().GetManifestResourceStream("claude.ico")) w.Icon = BitmapFrame.Create(st, BitmapCreateOptions.None, BitmapCacheOption.OnLoad); } catch { }

        w.SourceInitialized += delegate {
            var h = new WindowInteropHelper(w).Handle;
            var src = HwndSource.FromHwnd(h); if (src != null) src.CompositionTarget.BackgroundColor = Colors.Transparent;
            int v = 1; DwmSetWindowAttribute(h, 20, ref v, 4);
            v = 3; DwmSetWindowAttribute(h, 38, ref v, 4);
            v = 2; DwmSetWindowAttribute(h, 33, ref v, 4);
            SetWindowLong(h, -16, GetWindowLong(h, -16) & ~0x00080000);
        };
        w.StateChanged += delegate {
            bool max = w.WindowState == WindowState.Maximized;
            content.Margin = max ? new Thickness(7) : new Thickness(0);
            btnMax.Content = max ? "\xE923" : "\xE922";
        };
        F<Button>("BtnMin").Click += delegate { w.WindowState = WindowState.Minimized; };
        btnMax.Click += delegate { w.WindowState = w.WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized; };
        F<Button>("BtnClose").Click += delegate { w.Close(); };
        btnRefresh.Click += delegate { Rescan(); };
        btnOpen.Click += delegate { OpenSelected(); };
        btnNew.Click += delegate { NewSession(); };
        btnGem = F<Button>("BtnGem"); btnGem.Click += delegate { NewGemini(); };
        // 오른쪽 클릭: 새 제미나이 탭의 모델·추론 수준·허락 방식을 고른다.
        btnGem.MouseRightButtonUp += (s, e) => { e.Handled = true; ShowGemMenu(btnGem); };
        LoadGemPrefs(); UpdateGemTip();
        btnFolder.Click += delegate { var p = CurProj(); if (p != null && Directory.Exists(p.Dir)) Process.Start("explorer.exe", "\"" + p.Dir + "\""); };

        // 새 프로젝트
        btnNewProj.Click += delegate { ShowNewProj(true); };
        F<Button>("BtnNewProjCancel").Click += delegate { ShowNewProj(false); };
        F<Button>("BtnNewProjOk").Click += delegate { CreateProject(); };
        newName.PreviewKeyDown += (s, e) => {
            if (e.Key == Key.Enter) { CreateProject(); e.Handled = true; }
            else if (e.Key == Key.Escape) { ShowNewProj(false); e.Handled = true; }
        };
        newName.TextChanged += delegate { newErr.Visibility = Visibility.Collapsed; };

        search.TextChanged += delegate { hint.Visibility = search.Text.Length > 0 ? Visibility.Collapsed : Visibility.Visible; ShowSessions(null); };
        search.PreviewKeyDown += (s, e) => {
            if (e.Key == Key.Down || e.Key == Key.Enter) { FocusSess(); e.Handled = true; }
            else if (e.Key == Key.Escape) { search.Text = ""; e.Handled = true; }
        };
        lbProj.SelectionChanged += delegate { if (search.Text.Length > 0) search.Text = ""; else ShowSessions(null); };
        // 프로젝트 줄을 눌렀을 때만 세션 목록으로 넘어간다. 아래 빈 곳을 누르면 아무 일도 없다.
        lbProj.PreviewMouseLeftButtonUp += (s, e) => {
            var row = ItemsControl.ContainerFromElement(lbProj, e.OriginalSource as DependencyObject) as ListBoxItem;
            var rv = row == null ? null : row.DataContext as ProjVM;
            if (rv != null && rv.P.Tab != null) { var tt = (TermTab)rv.P.Tab; if (activeTab != tt) Activate(tt); return; }
            if (activeTab == null) return;
            if (row != null) Activate(null);
        };
        lbProj.PreviewKeyDown += (s, e) => {
            var vm = lbProj.SelectedItem as ProjVM; var p = vm == null ? null : vm.P;
            if (p != null && p.Tab != null) {
                if (e.Key == Key.Enter || e.Key == Key.Right) { Activate((TermTab)p.Tab); e.Handled = true; }
                else if (e.Key == Key.Left) { SelectDir(p.Parent.Name); e.Handled = true; }
                return;
            }
            if (e.Key == Key.Right && p != null && p.HasKids && !p.Open) { ToggleDir(p, true); e.Handled = true; }
            else if (e.Key == Key.Left && p != null && p.Open) { ToggleDir(p, false); e.Handled = true; }
            else if (e.Key == Key.Left && p != null && p.Rel.Length > 0) { SelectDir(p.Wt != null ? p.Top : "."); e.Handled = true; }
            else if (e.Key == Key.Enter || e.Key == Key.Right) { Activate(null); FocusSess(); e.Handled = true; }
        };
        // 폴더 앞 꺾쇠를 누르면 펼치고 접는다. 폴더 줄을 두 번 눌러도 된다.
        lbProj.PreviewMouseLeftButtonDown += (s, e) => {
            var fe = e.OriginalSource as FrameworkElement;
            var c = ItemsControl.ContainerFromElement(lbProj, e.OriginalSource as DependencyObject) as ListBoxItem;
            var vm = c == null ? null : c.DataContext as ProjVM;
            if (vm == null || !vm.P.HasKids) return;
            if ((fe != null && "chev".Equals(fe.Tag)) || e.ClickCount == 2) { ToggleDir(vm.P, !vm.P.Open); e.Handled = true; }
        };
        btnSub = F<Button>("BtnSub"); txtSub = F<TextBlock>("TxtSub");
        btnSub.Click += delegate { withSub = !withSub; SaveView(); ShowSessions(null); };
        LoadView();
        lbSess.SelectionChanged += delegate { UpdateButtons(); };
        lbSess.PreviewKeyDown += (s, e) => {
            if (e.Key == Key.Enter) { OpenSelected(); e.Handled = true; }
            else if (e.Key == Key.Left || e.Key == Key.Escape) { FocusList(lbProj); e.Handled = true; }
        };
        lbSess.MouseDoubleClick += (s, e) => {
            var c = ItemsControl.ContainerFromElement(lbSess, e.OriginalSource as DependencyObject) as ListBoxItem;
            if (c != null) OpenSelected();
        };
        var cm = lbSess.ContextMenu;
        ((MenuItem)cm.Items[0]).Click += delegate { OpenSelected(); };
        ((MenuItem)cm.Items[1]).Click += delegate { var x = CurSess(); if (x != null && Directory.Exists(x.Cwd)) Process.Start("explorer.exe", "\"" + x.Cwd + "\""); };
        ((MenuItem)cm.Items[2]).Click += delegate { var x = CurSess(); if (x != null) { Clipboard.SetText(x.Id); status.Text = "세션 ID를 복사했습니다."; } };
        ((MenuItem)cm.Items[3]).Click += delegate { var x = CurSess();
            if (x != null && x.Kind != null) { var a = FindAgy(); if (a != null && SafeId(x.Id)) LaunchExternalCmd(x.Cwd, "powershell.exe -NoLogo -NoExit -Command & '" + a.Replace("'", "''") + "' --conversation " + x.Id, x.Title); return; }
            if (x != null && SafeId(x.Id)) LaunchExternal(x.Cwd, "--resume " + x.Id, x.Title); };

        w.PreviewKeyDown += (s, e) => {
            if (web != null && web.IsKeyboardFocusWithin) return;   // 터미널 입력은 그대로 터미널로
            bool ctrl = (Keyboard.Modifiers & ModifierKeys.Control) != 0;
            if (e.Key == Key.F5) {
                if (activeTab == null) { Rescan(); e.Handled = true; }
                else if (activeTab.Kind == "gemini") { TabInput(activeTab, "\x1b[15~"); e.Handled = true; }
            }
            else if (ctrl && e.Key == Key.F) { Activate(null); search.Focus(); search.SelectAll(); e.Handled = true; }
            else if (ctrl && e.Key == Key.N) { NewSession(); e.Handled = true; }
        };
        w.Activated += delegate {
            if (activeTab == null && (DateTime.Now - lastScan).TotalSeconds > 8) Rescan();
            // 창을 앞으로 가져오면 지금 보고 있는 탭의 '끝남(안 봄)' 표시를 지운다.
            if (activeTab != null && activeTab.Unseen) { activeTab.Unseen = false; RenderTabs(); }
        };
        w.Closing += (s, e) => {
            int running = tabs.Count(t => t.Started && !t.Exited);
            if (running > 0 && shot == null) {
                var r = MessageBox.Show(w, "실행 중인 터미널이 " + running + "개 있습니다.\n창을 닫으면 모두 끝납니다. 닫을까요?", "Claude 런처", MessageBoxButton.YesNo, MessageBoxImage.Question);
                if (r != MessageBoxResult.Yes) { e.Cancel = true; return; }
            }
            SaveScanningHandoffs();
            foreach (var t in tabs) { if (t.Pty != null) t.Pty.Kill(); DeleteStatus(t); }
            try { File.Delete(StatusPath("tabs-" + Process.GetCurrentProcess().Id + ".json")); } catch { }
        };
        if (shot != null) w.Topmost = true;
        UpdateButtons();
        RenderTabs();
    }

    // ---------- 새 프로젝트 ----------
    void ShowNewProj(bool on) {
        newBox.Visibility = on ? Visibility.Visible : Visibility.Collapsed;
        btnNewProj.Visibility = on ? Visibility.Collapsed : Visibility.Visible;
        newErr.Visibility = Visibility.Collapsed;
        if (on) { newName.Text = ""; newName.Focus(); }
    }
    void CreateProject() {
        string name = (newName.Text ?? "").Trim();
        string err = null;
        if (name.Length == 0) err = "이름을 적어 주세요.";
        else if (name.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) err = "폴더 이름에 쓸 수 없는 글자가 있습니다.  \\ / : * ? \" < > |";
        else if (name == "." || name == ".." || name.StartsWith(".")) err = "점(.)으로 시작하는 이름은 쓸 수 없습니다.";
        else if (name.EndsWith(".") || name.EndsWith(" ")) err = "이름 끝에 점이나 빈칸을 둘 수 없습니다.";
        else if (Directory.Exists(System.IO.Path.Combine(Scanner.Root, name)) || File.Exists(System.IO.Path.Combine(Scanner.Root, name))) err = "같은 이름의 폴더가 이미 있습니다.";
        if (err != null) { newErr.Text = err; newErr.Visibility = Visibility.Visible; return; }
        try { Directory.CreateDirectory(System.IO.Path.Combine(Scanner.Root, name)); }
        catch (Exception ex) { newErr.Text = "만들지 못했습니다: " + ex.Message; newErr.Visibility = Visibility.Visible; return; }
        ShowNewProj(false);
        pendingProj = name; pendingStart = true;
        status.Text = "새 프로젝트 폴더를 만들었습니다  ·  " + name;
        lastScan = DateTime.MinValue; Rescan(true);
    }

    static string When(DateTime t) {
        if (t == DateTime.MinValue) return "";
        var today = DateTime.Today;
        if (t.Date == today) return "오늘 " + t.ToString("HH:mm");
        if (t.Date == today.AddDays(-1)) return "어제 " + t.ToString("HH:mm");
        if (t.Year == today.Year) return t.ToString("M월 d일 HH:mm");
        return t.ToString("yyyy.M.d HH:mm");
    }

    Proj CurProj() { var v = lbProj.SelectedItem as ProjVM; return v == null ? null : (v.P.Parent ?? v.P); }
    string RawProjName() { var v = lbProj.SelectedItem as ProjVM; return v == null ? null : v.P.Name; }
    Session CurSess() { var v = lbSess.SelectedItem as SessVM; return v == null ? null : v.S; }

    public void PreSelect(string name) { pendingProj = name; }
    void ToggleDir(Proj p, bool open) {
        if (p == null || p.Rel.Length == 0) return;
        if (open) openDirs.Add(p.Rel); else openDirs.Remove(p.Rel);
        SaveView();
        BindTree(p.Name, null);
    }
    void SelectDir(string name) {
        int k = projects.FindIndex(x => x.Name.Equals(name, StringComparison.OrdinalIgnoreCase));
        if (k >= 0) { lbProj.SelectedIndex = k; lbProj.ScrollIntoView(lbProj.SelectedItem); FocusList(lbProj); }
    }
    // 트리를 다시 그린다. 고른 폴더가 접힌 폴더 안에 있으면 위 폴더를 펼친다.
    void BindTree(string keepProj, string keepSess) {
        if (keepProj != null && keepProj != ".") {
            // 작업본 줄을 고른 채로 다시 그리면 그 프로젝트를 펼쳐 둔다. 예전 판의 하위 폴더 이름이면 그 프로젝트로 간다.
            int i = keepProj.IndexOf('\\');
            if (keepProj.IndexOf("\\.claude\\worktrees\\", StringComparison.OrdinalIgnoreCase) > 0) openDirs.Add(keepProj.Substring(0, i));
            else if (i > 0) keepProj = keepProj.Substring(0, i);
        }
        // 작업본에서 연 탭이 있으면 그 프로젝트를 펼쳐 둔다(저장하지는 않는다).
        var openNow = new HashSet<string>(openDirs, StringComparer.OrdinalIgnoreCase);
        foreach (var tb in tabs) { var pl = TabPlace(tb); if (pl[1] != null) openNow.Add(pl[0]); }
        // 열린 세션은 줄로 보이지 않는다(폴더 줄의 작업 중 표시와 겹친다). 어느 폴더에 매달리는지만 계산해 두고, 그 폴더 줄을 빛나게 한다.
        var tree = Scanner.Tree(all, openNow);
        folderTabs = new Dictionary<Proj, List<TermTab>>();
        foreach (var r in WithTabRows(tree)) if (r.Tab != null && r.Parent != null) {
            List<TermTab> l; if (!folderTabs.TryGetValue(r.Parent, out l)) folderTabs[r.Parent] = l = new List<TermTab>();
            l.Add((TermTab)r.Tab);
        }
        projects = WithTabRows(tree);
        treeSig = TreeSig(); treeReady = true;
        // 단계: 최상위 Claude 폴더가 0, 그 안의 폴더가 1, 그 아래가 2…. 단계마다 들여 쓰고 연결선을 긋는다.
        const double S = 18;
        var lvl = projects.Select(p => p.Name == "." ? 0 : p.Depth + 1).ToList();
        var vms = projects.Select((p, i) => new ProjVM { P = p, Display = p.Display,
            Glyph = p.Tab != null ? "\xE756" : p.Name == "." ? "\xE80F" : p.Wt != null ? "\xE71B" : (p.Open ? "\xE838" : "\xE8B7"),
            Indent = p.Tab != null ? new Thickness(22 + (lvl[i] - 1) * S, 0, 0, 0) : new Thickness(lvl[i] * S, 0, 0, 0),
            Guides = null,
            CountText = p.Name == "." ? p.Total + "개" : p.Total.ToString(), CountVis = p.Tab == null && p.Total > 0 ? Visibility.Visible : Visibility.Collapsed,
            TimeText = p.Tab != null ? "" : ShortWhen(p.Last),
            NameSize = p.Name == "." ? 13 : 14, NameBrush = p.Name == "." ? (Brush)lbProj.FindResource("Dim") : (Brush)lbProj.FindResource("Ink"),
            TabCorner = TabCornerOf(i), TabPad = TabPadOf(i),
            Chev = p.Open ? "\xE70D" : "\xE76C",
            ChevVis = p.HasKids ? Visibility.Visible : Visibility.Hidden,
            Sub = p.Tab != null ? TabSub((TermTab)p.Tab) : DirSub(p),
            FolderVis = p.Tab != null ? Visibility.Collapsed : Visibility.Visible, TabVis = p.Tab != null ? Visibility.Visible : Visibility.Collapsed,
            Badge = p.Tab == null ? null : ((TermTab)p.Tab).Kind == "gemini" ? "제미나이" : "클로드",
            BadgeBrush = p.Tab == null ? null : ((TermTab)p.Tab).Kind == "gemini" ? GemBadge : ClaudeBadge,
            Dot = p.Tab == null ? null : TabDot((TermTab)p.Tab), State = p.Tab == null ? 2 : TabState((TermTab)p.Tab), Busy = RowBusy(p) }).ToList();
        lbProj.ItemsSource = vms;
        int k = keepProj == null ? -1 : projects.FindIndex(p => p.Name.Equals(keepProj, StringComparison.OrdinalIgnoreCase));
        if (k < 0) k = projects.FindIndex(p => p.Total > 0 && p.Tab == null);
        lbProj.SelectedIndex = k >= 0 ? k : (projects.Count > 0 ? 0 : -1);
        if (lbProj.SelectedItem != null) lbProj.ScrollIntoView(lbProj.SelectedItem);
        ShowSessions(keepSess);
    }
    // i번째 줄의 연결선: 위 단계마다 아래에 형제가 더 있으면 세로줄을 잇고, 자기 단계는 ├ 또는 └ 모양으로 긋는다.
    static List<GuideVM> TreeGuides(List<int> lvl, int i, double S, bool hasKids) {
        var g = new List<GuideVM>(); int L = lvl[i];
        for (int a = 1; a <= L; a++) {
            bool more = false;
            for (int j = i + 1; j < lvl.Count; j++) { if (lvl[j] < a) break; if (lvl[j] == a) { more = true; break; } }
            double x = (a - 1) * S + 22;
            if (a < L) { if (more) g.Add(new GuideVM { M = new Thickness(x, 0, 0, 0), W = 1, H = double.NaN, VA = VerticalAlignment.Stretch }); continue; }
            g.Add(more ? new GuideVM { M = new Thickness(x, 0, 0, 0), W = 1, H = double.NaN, VA = VerticalAlignment.Stretch }
                       : new GuideVM { M = new Thickness(x, 0, 0, 0), W = 1, H = 25, VA = VerticalAlignment.Top });
            g.Add(new GuideVM { M = new Thickness(x, 24, 0, 0), W = hasKids ? 8 : 18, H = 1, VA = VerticalAlignment.Top });
        }
        return g;
    }
    // 열린 세션 줄 묶음: 첫 줄은 위 모서리, 끝 줄은 아래 모서리를 둥글게 하고 안쪽 여백을 준다.
    // 작업 중 표시: 세션 줄은 그 탭이, 폴더 줄은 그 아래 열린 탭 중 하나라도 작업 중이면 켠다.
    Dictionary<Proj, List<TermTab>> folderTabs = new Dictionary<Proj, List<TermTab>>();
    bool RowBusy(Proj p) {
        if (p.Tab != null) { var t = (TermTab)p.Tab; return !t.Exited && t.Started && TabBusy(t); }
        List<TermTab> l;
        return folderTabs.TryGetValue(p, out l) && l.Any(t => !t.Exited && t.Started && TabBusy(t));
    }
    bool IsTabRow(int i) { return i >= 0 && i < projects.Count && projects[i].Tab != null; }
    CornerRadius TabCornerOf(int i) { double t = IsTabRow(i - 1) ? 0 : 10, b = IsTabRow(i + 1) ? 0 : 10; return new CornerRadius(t, t, b, b); }
    Thickness TabPadOf(int i) { return new Thickness(4, IsTabRow(i - 1) ? 0 : 4, 4, IsTabRow(i + 1) ? 0 : 4); }
    static string ShortWhen(DateTime t) {
        if (t == DateTime.MinValue) return "";
        var today = DateTime.Today;
        if (t.Date == today) return t.ToString("HH:mm");
        if (t.Date == today.AddDays(-1)) return "어제";
        if (t.Year == today.Year) return t.ToString("M/d");
        return t.ToString("yy/M/d");
    }
    static string DirSub(Proj p) {
        if (p.Total == 0) return "세션 없음";
        string w = " · " + When(p.Last);
        if (p.Wt != null) return "작업본 · 세션 " + p.Count + "개" + w;
        if (p.Name != ".") return "세션 " + p.Count + "개" + (p.WtCount > 0 ? " · 작업본 " + p.WtCount + "개" : "") + w;
        if (p.Count == p.Total) return "세션 " + p.Count + "개" + w;
        if (p.Count == 0) return "하위에 " + p.Total + "개" + w;
        return "세션 " + p.Count + "개 (+" + (p.Total - p.Count) + ")" + w;
    }
    static readonly System.Globalization.CultureInfo Ko = new System.Globalization.CultureInfo("ko-KR");
    static string DayGroup(DateTime t) {
        var today = DateTime.Today;
        string d = t.Year == today.Year ? t.ToString("M월 d일 (ddd)", Ko) : t.ToString("yyyy년 M월 d일 (ddd)", Ko);
        if (t.Date == today) return "오늘  ·  " + d;
        if (t.Date == today.AddDays(-1)) return "어제  ·  " + d;
        return d;
    }
    // 목록 둘째 줄: 이어 받은 세션이 앞에 붙이는 긴 안내 문구는 걷어 내고 내용만 보인다.
    static string CleanPreview(string s) {
        if (s == null) return "";
        s = Regex.Replace(s, @"^\s*Background \(from the session that started this one\):\s*", "");
        var m = Regex.Match(s, @"^이전 세션에서 넘겨받은 인계 기록입니다:\s*(\S+?\.md)");
        if (m.Success) return "↪ 인계 받아 시작  ·  " + System.IO.Path.GetFileName(m.Groups[1].Value);
        return s;
    }
    static string ShortWt(string wt) { return wt == null ? null : Regex.Replace(wt, @"-[0-9a-f]{6,}$", ""); }

    void FocusList(ListBox lb) {
        if (lb.Items.Count == 0) { lb.Focus(); return; }
        if (lb.SelectedIndex < 0) lb.SelectedIndex = 0;
        lb.ScrollIntoView(lb.SelectedItem);
        lb.UpdateLayout();
        var c = lb.ItemContainerGenerator.ContainerFromIndex(lb.SelectedIndex) as ListBoxItem;
        if (c != null) c.Focus(); else lb.Focus();
    }
    void FocusSess() { FocusList(lbSess); }

    void UpdateButtons() {
        btnOpen.IsEnabled = CurSess() != null;
        btnNew.IsEnabled = CurProj() != null;
        btnGem.IsEnabled = CurProj() != null && FindAgy() != null;
        btnFolder.IsEnabled = CurProj() != null;
    }

    void ShowSessions(string keepId) {
        var p = CurProj();
        if (keepId == null) { var c = CurSess(); if (c != null) keepId = c.Id; }
        string q = search.Text.Trim();
        string sel = p == null ? null : p.Wt != null ? p.Top : p.Rel;
        // 최상위: 바로 그 폴더의 세션(하위 보기를 켜면 전부). 프로젝트: 하위 폴더까지 합친 세션 중 작업본 밖의 것. 작업본: 그 작업본의 세션.
        Func<Session, bool> inDir = s => sel != null && s.Rel != null && (
            p.Wt != null ? (p.Wt.Equals(s.Wt, StringComparison.OrdinalIgnoreCase) && Scanner.Under(s.Rel, p.Top))
            : p.Name == "." ? (withSub || (s.Rel.Length == 0 && s.Wt == null))
            : (s.Wt == null && Scanner.Under(s.Rel, sel)));
        var list = p == null ? new List<Session>() : all.Where(inDir)
            .Where(s => q.Length == 0 || (s.Title ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                       || (s.First ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                       || (s.Rel ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0
                       || (s.Wt ?? "").IndexOf(q, StringComparison.OrdinalIgnoreCase) >= 0)
            .OrderByDescending(s => s.Time).ToList();
        shown = list.Select(s => {
            string subDir = sel == null || s.Rel.Length <= sel.Length ? "" : s.Rel.Substring(sel.Length).TrimStart('\\');
            string wt = ShortWt(s.Wt);
            string prev = s.First == null || s.First == s.Title ? "" : OneLine(CleanPreview(s.First), 300);
            return new SessVM { S = s, Title = s.Title, When = s.Time.ToString("HH:mm"), Group = DayGroup(s.Time), Sub = prev,
                Worktree = subDir, WtVis = subDir.Length == 0 ? Visibility.Collapsed : Visibility.Visible,
                Wt = wt == null || p.Wt != null ? null : "작업본 " + wt, WtNameVis = wt == null || p.Wt != null ? Visibility.Collapsed : Visibility.Visible,
                RowVis = subDir.Length == 0 && (wt == null || p.Wt != null) && prev.Length == 0 ? Visibility.Collapsed : Visibility.Visible };
        }).ToList();
        var view = new System.Windows.Data.ListCollectionView(shown);
        view.GroupDescriptions.Add(new System.Windows.Data.PropertyGroupDescription("Group"));
        lbSess.ItemsSource = view;
        int k = keepId == null ? -1 : shown.FindIndex(x => x.S.Id == keepId);
        lbSess.SelectedIndex = k >= 0 ? k : (shown.Count > 0 ? 0 : -1);
        if (p != null) {
            txtProj.Text = p.Display;
            int total = all.Count(inDir);
            // '하위 폴더 세션도 보기'는 최상위 폴더에만 둔다. 프로젝트는 하위 폴더 세션을 늘 함께 보인다.
            int own = all.Count(s => s.Rel != null && s.Rel.Length == 0 && s.Wt == null), deep = p.Name == "." ? all.Count : own;
            txtProjSub.Text = p.Dir + "   ·   " + (q.Length > 0 ? ("검색 결과 " + shown.Count + "개 / 전체 " + total + "개") : ("세션 " + total + "개"));
            btnSub.Visibility = deep > own ? Visibility.Visible : Visibility.Collapsed;
            txtSub.Inlines.Clear();
            txtSub.Inlines.Add(new Run(withSub ? "\xE73A" : "\xE739") { FontFamily = (FontFamily)R("Icons"), FontSize = 12, BaselineAlignment = BaselineAlignment.Center });
            txtSub.Inlines.Add(new Run("  하위 폴더 세션도 보기 (" + (deep - own) + ")"));
        } else { txtProj.Text = ""; txtProjSub.Text = ""; btnSub.Visibility = Visibility.Collapsed; }
        bool none = shown.Count == 0;
        emptyText.Text = q.Length > 0 ? "검색 결과가 없습니다." : "아직 세션이 없습니다.\n아래 '새 세션'으로 시작해 보세요.";
        empty.Visibility = none ? Visibility.Visible : Visibility.Collapsed;
        lbSess.Visibility = none ? Visibility.Collapsed : Visibility.Visible;
        UpdateButtons();
    }

    public void Rescan() { Rescan(false); }
    void Rescan(bool force) {
        // 읽는 중에 다시 부르면 버리지 않고, 끝난 뒤 한 번 더 읽는다(그 사이에 생긴 세션이 빠지지 않게).
        if (scanning) { rescanAgain = true; return; }
        scanning = true; lastScan = DateTime.Now;
        status.Text = "세션 목록을 읽는 중…";
        ThreadPool.QueueUserWorkItem(delegate {
            List<Session> list; try { list = Scanner.ScanAll(); } catch { list = new List<Session>(); }
            try { list.AddRange(LoadGemSessions()); } catch { }
            w.Dispatcher.BeginInvoke((Action)delegate {
                var cp = CurProj(); string keepProj = pendingProj ?? (cp != null ? cp.Name : null);
                var cs = CurSess(); string keepSess = cs != null ? cs.Id : null;
                all = list;
                BindTree(keepProj, keepSess);
                status.Text = "프로젝트 " + projects.Count(p => p.Depth == 0 && p.Name != "." && p.Tab == null) + "개  ·  세션 " + all.Count + "개  ·  " + DateTime.Now.ToString("HH:mm") + " 기준";
                scanning = false; lastScan = DateTime.Now;
                if (rescanAgain) { rescanAgain = false; Rescan(); }
                if (pendingProj != null) {
                    pendingProj = null;
                    if (pendingStart) { pendingStart = false; NewSession(); }
                }
                if (shot != null && !demo) {
                    var t = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                    t.Tick += delegate { t.Stop(); Shot(); w.Close(); };
                    t.Start();
                }
            });
        });
    }

    public void Shot() {
        RECT r; GetWindowRect(new WindowInteropHelper(w).Handle, out r);
        using (var bmp = new System.Drawing.Bitmap(r.R - r.L, r.B - r.T))
        using (var g = System.Drawing.Graphics.FromImage(bmp)) {
            g.CopyFromScreen(r.L, r.T, 0, 0, bmp.Size);
            bmp.Save(shot);
        }
    }

    // ---------- 내장 터미널 ----------
    public async void InitWeb() {
        try {
            web = new WV2();
            web.DefaultBackgroundColor = System.Drawing.Color.Transparent;
            string baseDir = AppDomain.CurrentDomain.BaseDirectory;
            string udf = System.IO.Path.Combine(baseDir, IsAdmin() ? "webdata-admin" : "webdata");
            var env = await CoreWebView2Environment.CreateAsync(null, udf);
            termHost.Children.Add(web);
            await web.EnsureCoreWebView2Async(env);
            var cw = web.CoreWebView2;
            cw.Settings.AreDefaultContextMenusEnabled = false;
            cw.Settings.AreDevToolsEnabled = false;
            cw.Settings.IsZoomControlEnabled = false;
            cw.Settings.AreBrowserAcceleratorKeysEnabled = false;
            cw.Settings.IsStatusBarEnabled = false;
            // 내장 터미널 화면(launcher.local) 말고는 아무 데도 가지 못하게 막는다. 끌어다 놓은 링크·파일, 터미널 속 링크도 마찬가지.
            web.AllowExternalDrop = false;
            cw.NavigationStarting += (s, e) => { if (!IsTermUri(e.Uri)) e.Cancel = true; };
            cw.FrameNavigationStarting += (s, e) => { if (!IsTermUri(e.Uri)) e.Cancel = true; };
            cw.NewWindowRequested += (s, e) => {
                e.Handled = true; // 주소창 없는 팝업 대신, http(s) 링크만 기본 브라우저로 연다(주소가 보이게).
                Uri u; if (Uri.TryCreate(e.Uri, UriKind.Absolute, out u) && (u.Scheme == "https" || u.Scheme == "http")) try { Process.Start(new ProcessStartInfo(u.AbsoluteUri) { UseShellExecute = true }); } catch { }
            };
            cw.PermissionRequested += (s, e) => { e.State = e.PermissionKind == CoreWebView2PermissionKind.ClipboardRead && IsTermUri(e.Uri) ? CoreWebView2PermissionState.Allow : CoreWebView2PermissionState.Deny; };
            cw.SetVirtualHostNameToFolderMapping("launcher.local", System.IO.Path.Combine(baseDir, "web"), CoreWebView2HostResourceAccessKind.Allow);
            cw.WebMessageReceived += OnWebMessage;
            cw.Navigate("https://launcher.local/term.html");
        } catch (Exception ex) {
            status.Text = "내장 터미널을 준비하지 못했습니다: " + ex.Message;
        }
    }

    void Post(object msg) {
        string s = json.Serialize(msg);
        if (webReady && web != null && web.CoreWebView2 != null) web.CoreWebView2.PostWebMessageAsJson(s);
        else queue.Add(s);
    }

    static bool IsTermUri(string uri) { return uri != null && uri.StartsWith("https://launcher.local/", StringComparison.OrdinalIgnoreCase); }
    void OnWebMessage(object sender, CoreWebView2WebMessageReceivedEventArgs e) {
        if (!IsTermUri(e.Source)) return; // 터미널 화면이 보낸 메시지만 받는다.
        Dictionary<string, object> m;
        try { m = json.DeserializeObject(e.WebMessageAsJson) as Dictionary<string, object>; } catch { return; }
        if (m == null || !m.ContainsKey("t")) return;
        string t = m["t"] as string;
        if (t == "ready") {
            webReady = true;
            foreach (var q in queue) web.CoreWebView2.PostWebMessageAsJson(q);
            queue.Clear();
            return;
        }
        int id = Convert.ToInt32(m["id"]);
        var tab = tabs.FirstOrDefault(x => x.Id == id); if (tab == null) return;
        if (t == "i") TabInput(tab, m["d"] as string ?? "");
        else if (t == "r") {
            int cols = Convert.ToInt32(m["cols"]), rows = Convert.ToInt32(m["rows"]);
            if (!tab.Started) StartTab(tab, cols, rows); else if (tab.Pty != null) tab.Pty.Resize(cols, rows);
        }
    }

    // 터미널 화면에서 온 입력(사용자가 친 키). 포커스·마우스 알림은 사용자 입력으로 치지 않는다.
    void TabInput(TermTab tab, string d) {
        if (!Regex.IsMatch(d, @"^\x1b\[(I|O|<[\d;]+[Mm])$")) tab.LastInput = DateTime.UtcNow;
        if (d == "\t") tab.LastTab = DateTime.UtcNow;
        if (d == "\x1b" || d == "\x03") tab.LastEsc = DateTime.UtcNow;
        // 입력 칸에 보내지 않은 글이 있는지(감사 12번): 글자를 치면 켜고, Enter·Ctrl+C·Esc 로 보내거나 지우면 끈다. 켜져 있으면 편지를 미룬다(편지가 쓰던 글 뒤에 붙어 함께 나가지 않게).
        if (d.IndexOf('\r') >= 0 || d == "\x03" || d == "\x1b" || d == "\x15") tab.Draft = false;
        // 허락 창에 숫자·y 한 글자로 답한 것은 쓰던 글이 아니다(회귀 검수 1번).
        else if (!d.StartsWith("\x1b") && Regex.IsMatch(d, @"[^\x00-\x1f\x7f]") && !(d.Length == 1 && (IsAnswerKey(d) || TabAsking(tab)))) tab.Draft = true;
        if (IsAnswerKey(d) && !(d.Length == 1 && d[0] >= '1' && d[0] <= '9' && AmendOpen(tab))) tab.LastAnswer = DateTime.UtcNow;
        if (tab.Pty != null) tab.Pty.Write(d);
    }
    // 지금 떠 있는 허락 창에서 Tab을 눌렀는지(표시 파일이 생긴 뒤에 Tab이 있었는지). 그러면 숫자는 덧붙일 말의 글자라 답으로 치지 않는다.
    // Enter(보내기)와 Esc(창 닫기)는 그 상태에서도 답이다(실제 Claude Code 2.1.330 으로 확인, 2026-12-09).
    bool AmendOpen(TermTab t) {
        if (t.LastTab == DateTime.MinValue || t.Key == null) return false;
        try {
            foreach (var sfx in new[] { "-wait", "-ask" }) { string f = StatusPath(t.Key + sfx); if (File.Exists(f) && t.LastTab > File.GetLastWriteTimeUtc(f)) return true; }
        } catch { }
        return false;
    }
    void StartTab(TermTab tab, int cols, int rows) {
        tab.Started = true;
        var p = new Pty();
        p.Output = s => {
            tab.LastOut = DateTime.UtcNow;
            lock (tab.Buf) { tab.Buf.Append(s); if (tab.FlushPending) return; tab.FlushPending = true; }
            w.Dispatcher.BeginInvoke((Action)delegate { Flush(tab); });
        };
        p.Exited = () => w.Dispatcher.BeginInvoke((Action)delegate {
            Flush(tab);
            tab.Exited = true;
            Post(new { t = "o", id = tab.Id, d = "\r\n\x1b[38;2;140;140;150m── 끝났습니다. 탭을 닫아도 됩니다. ──\x1b[0m\r\n" });
            RenderTabs();
        });
        tab.Pty = p;
        Environment.SetEnvironmentVariable("CLAUDE_LAUNCHER_TAB", tab.Key);
        // 제미나이 탭이면 훅(gemini-hook.js)이 탭 상태를 쓰도록 알린다. 클로드 탭이면 지워서, 그 안에서 부른 agy는 에이전트 카드로 남는다.
        Environment.SetEnvironmentVariable("CLAUDE_LAUNCHER_KIND", tab.Kind);
        Environment.SetEnvironmentVariable("CLAUDE_LAUNCHER_PLAN", tab.PlanId);
        // 다른 계정 탭: 세팅을 기본 계정과 맞춘 뒤 그 계정 폴더를 설정 폴더로 넘긴다. 런처 자신의 값은 바로 되돌린다.
        string acctDir = null;
        if (tab.Account != null) {
            if (Directory.Exists(AccountDir(tab.Account))) {
                bool ok; string msg = RunAccounts("sync " + tab.Account, out ok);
                if (!ok) status.Text = "계정 세팅을 맞추지 못했습니다: " + msg;
                acctDir = AccountDir(tab.Account);
                // 로그인 안 된 계정이면 로그인 창부터 띄운다. 로그인 없이 끝나면 claude를 열지 않고 탭을 닫는다(CheckLogins).
                if (!AccountLoggedIn(tab.Account) && tab.Cmd.StartsWith(PsPrefix + "claude ") && tab.Cmd.IndexOf("auth login") < 0) {
                    tab.Cmd = PsPrefix + LoginThen(tab.Cmd.Substring(PsPrefix.Length));
                    tab.LoginFor = tab.Account; tab.LoginSwitch = false;
                }
            } else {
                string gone = tab.Account;
                if (SameAcct(launchAccount, gone)) { launchAccount = null; SaveAccount(); }
                tab.Account = null; UpdateChips(); RenderPanel(true);
                // 로그인 탭이면 기본 계정으로 내려앉아 기본 계정 로그인을 덮어쓰지 않게, 열지 않고 끝낸다.
                if (tab.Cmd.IndexOf("auth login", StringComparison.OrdinalIgnoreCase) >= 0) {
                    tab.Exited = true;
                    status.Text = "계정 폴더가 없어 로그인 창을 열지 않았습니다: " + gone;
                    Post(new { t = "o", id = tab.Id, d = "\x1b[31m계정 폴더가 없어 로그인 창을 열지 않았습니다: " + gone + "\x1b[0m\r\n" });
                    RenderTabs(); return;
                }
                status.Text = "계정 폴더가 없어 기본 계정으로 엽니다: " + gone;
            }
        }
        Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", acctDir ?? BaseConfigDir);
        try { p.Start(acctDir != null ? AcctMemoryCmd(tab.Cmd, tab.Dir) : tab.Cmd, tab.Dir, cols, rows); }
        catch (Exception ex) {
            tab.Exited = true;
            Post(new { t = "o", id = tab.Id, d = "\x1b[31m" + ex.Message + "\x1b[0m\r\n" });
        }
        finally { Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", BaseConfigDir); }
        RenderTabs();
    }

    void Flush(TermTab tab) {
        string s;
        lock (tab.Buf) { s = tab.Buf.ToString(); tab.Buf.Clear(); tab.FlushPending = false; }
        if (s.Length > 0) Post(new { t = "o", id = tab.Id, d = s });
        if (LogPath != null && s.Length > 0) try { File.AppendAllText(LogPath + ".term" + tab.Id + ".txt", s); } catch { }
    }

    // account: 이 탭을 열 클로드 계정. 주지 않으면(UseLaunch) 지금 고른 계정(launchAccount)으로 연다. 계정 이름에는 @가 들어갈 수 없어 겹치지 않는다.
    const string UseLaunch = "@launch";
    void OpenTab(string title, string dir, string cmd, string sessionId, string kind = null, string planId = null, string account = UseLaunch) {
        dir = (dir ?? "").TrimEnd('\\');
        if (!Directory.Exists(dir)) { MessageBox.Show(w, "폴더가 없어서 열 수 없습니다.\n" + dir, "Claude 런처", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        string acct = kind == null ? (account == UseLaunch ? launchAccount : account) : null;
        if (sessionId != null) {
            var ex = tabs.FirstOrDefault(x => x.SessionId == sessionId && !x.Exited);
            if (ex != null) {
                // 같은 세션이 다른 계정 탭에서 열려 있으면, 조용히 그 탭으로 가지 않고 계정을 바꿔 다시 열지 묻는다.
                // 계정을 따로 정하지 않고 연 것(목록에서 열기 등)이면 열려 있는 탭으로 그냥 간다. 계정 옮기기는 계정 메뉴의 '이어 열기'로 한다(회귀 검수 2번).
                if (kind != null || SameAcct(ex.Account, acct) || account == UseLaunch) { Activate(ex); return; }
                var ans = MessageBox.Show(w, "이 세션은 이미 '" + (ex.Account ?? "기본 계정") + "' 탭에서 열려 있습니다.\n그 탭을 닫고 '" + (acct ?? "기본 계정") + "'(으)로 다시 열까요?\n(그 탭에서 작업 중이면 멈춥니다. '아니요'를 누르면 열려 있는 탭으로 갑니다.)", "Claude 런처", MessageBoxButton.YesNo, MessageBoxImage.Question);
                // 대화상자가 떠 있는 사이에 그 탭이 닫혔을 수 있다(인계 마침 등). 남아 있을 때만 다룬다.
                if (ans != MessageBoxResult.Yes) { if (tabs.Contains(ex)) Activate(ex); return; }
                if (tabs.Contains(ex)) CloseTab(ex);
            }
        }
        if (web == null) {
            // 내장 터미널이 없을 때 바깥 창은 계정을 넘기지 못한다. 다른 계정이면 기본 계정으로 잘못 열지 않고 멈춘다.
            if (acct != null) { status.Text = "내장 터미널을 쓸 수 없어 '" + acct + "' 계정 탭을 열지 못했습니다. 세션 오른쪽 클릭의 바깥 창 열기를 쓰세요."; return; }
            LaunchExternalCmd(dir, cmd, title); return;
        }
        var tab = new TermTab { Id = nextId++, Title = title ?? "Claude", Dir = dir, Cmd = cmd, SessionId = sessionId, Kind = kind, PlanId = planId, Account = acct };
        tab.Key = Process.GetCurrentProcess().Id + "-" + tab.Id;
        if (kind == null) { tab.Advisor = AdvisorOfCmd(cmd); RememberAdvisor(sessionId, tab.Advisor); }
        tab.UltraPending = kind == null && (launchUltra || UltraRemembered(sessionId));
        tabs.Add(tab);
        Post(new { t = "create", id = tab.Id, kind = tab.Kind });
        Activate(tab);
        status.Text = "터미널에서 여는 중  ·  " + tab.Title;
    }

    void Activate(TermTab tab) {
        bool wasTerm = activeTab != null;
        activeTab = tab; if (tab != null) tab.Unseen = false;
        if (tab != null) { tabFolder = FolderOf(tab); lastInFolder[tabFolder] = tab; }
        bool term = tab != null;
        listPane.Visibility = term ? Visibility.Collapsed : Visibility.Visible;
        termCard.Visibility = term ? Visibility.Visible : Visibility.Collapsed;
        Layout();
        if (term) {
            SyncProject(tab);
            Post(new { t = "show", id = tab.Id });
            w.Dispatcher.BeginInvoke((Action)delegate { if (web != null) { web.Focus(); Post(new { t = "focus" }); } }, DispatcherPriority.Input);
        }
        // 터미널에서 목록으로 돌아오면 세션 목록을 다시 읽는다. 탭에서 방금 작업한 세션이 목록에 바로 보이게 한다.
        else if (wasTerm && (DateTime.Now - lastScan).TotalSeconds > 2) Rescan();
        RenderTabs();
    }

    // 터미널 탭을 고르면 그 탭이 열린 폴더의 프로젝트를 왼쪽 목록에서 골라 둔다.
    // 가장 길게 겹치는 프로젝트 폴더를 고른다. 워크트리(.claude\worktrees\…)는 그 프로젝트로, 그 밖은 최상위 Claude 폴더로 간다.
    void SyncProject(TermTab tab) {
        if (tab == null || string.IsNullOrEmpty(tab.Dir) || lbProj.Items.Count == 0) return;
        string dir = tab.Dir.TrimEnd('\\') + "\\";
        int best = -1, len = -1;
        for (int i = 0; i < lbProj.Items.Count; i++) { var tv = lbProj.Items[i] as ProjVM; if (tv != null && tv.P.Tab == tab) { best = i; len = int.MaxValue; break; } }
        for (int i = 0; i < lbProj.Items.Count && len != int.MaxValue; i++) {
            var vm = lbProj.Items[i] as ProjVM; if (vm == null || vm.P == null || vm.P.Tab != null || string.IsNullOrEmpty(vm.P.Dir)) continue;
            string pd = vm.P.Dir.TrimEnd('\\') + "\\";
            if (dir.StartsWith(pd, StringComparison.OrdinalIgnoreCase) && pd.Length > len) { best = i; len = pd.Length; }
        }
        if (best < 0 || lbProj.SelectedIndex == best) return;
        lbProj.SelectedIndex = best;
        lbProj.ScrollIntoView(lbProj.SelectedItem);
    }

    void CloseTab(TermTab tab) {
        // 로그인을 기다리던 탭을 닫으면 로그인을 그만둔 것으로 본다(이미 마쳤으면 마친 것으로).
        if (tab.LoginFor != null) { if (AccountLoggedIn(tab.LoginFor)) LoginDone(tab); else LoginGaveUp(tab, false); }
        if (tab.Pty != null) tab.Pty.Kill();
        tabs.Remove(tab);
        if (tab.HandoffScanning && !closedScans.Contains(tab)) closedScans.Add(tab);
        Post(new { t = "close", id = tab.Id });
        DeleteStatus(tab);
        if (activeTab == tab) Activate(tabs.Count > 0 ? tabs[tabs.Count - 1] : null);
        else RenderTabs();
    }

    // 탭이 열린 폴더 이름. 워크트리(…\.claude\worktrees\…)는 원래 프로젝트 폴더로 묶는다.
    static string FolderOf(TermTab t) {
        string d = (t.Dir ?? "").TrimEnd('\\');
        int wi = d.IndexOf("\\.claude\\worktrees\\", StringComparison.OrdinalIgnoreCase);
        if (wi > 0) d = d.Substring(0, wi);
        string n = System.IO.Path.GetFileName(d);
        return string.IsNullOrEmpty(n) ? d : n;
    }
    // 윗줄: 세션 목록 + 열린 탭이 있는 폴더들. 아랫줄: 고른 폴더의 탭만.
    // ---------- 왼쪽 트리의 열린 탭 줄 ----------
    // 탭이 열린 곳: [프로젝트(최상위 바로 아래 폴더), 작업본 이름]. 최상위 밖이거나 최상위 자체면 프로젝트는 "".
    static string[] TabPlace(TermTab t) {
        string root = Scanner.Root.TrimEnd('\\') + "\\";
        string d = (t.Dir ?? "").TrimEnd('\\') + "\\";
        if (!d.StartsWith(root, StringComparison.OrdinalIgnoreCase)) return new string[] { "", null };
        string rel = d.Substring(root.Length).TrimEnd('\\');
        var m = Regex.Match(rel, @"\\\.claude\\worktrees\\([^\\]+)", RegexOptions.IgnoreCase);
        return new string[] { Scanner.TopOf(rel), m.Success ? m.Groups[1].Value : null };
    }
    // 폴더 줄마다 그 아래에 그곳에서 연 탭을 한 줄씩 붙인다. 작업본 탭은 작업본 줄 아래, 그 밖은 프로젝트 줄 아래, 어디에도 없으면 최상위 아래.
    List<Proj> WithTabRows(List<Proj> rows) {
        var res = new List<Proj>();
        var placed = tabs.Select(t => new { t, pl = TabPlace(t) }).ToList();
        var used = new HashSet<TermTab>();
        foreach (var p in rows) {
            res.Add(p);
            IEnumerable<TermTab> ks;
            if (p.Name == ".") ks = placed.Where(x => !rows.Any(r => r.Name != "." && r.Wt == null && r.Name.Equals(x.pl[0], StringComparison.OrdinalIgnoreCase))).Select(x => x.t);
            else if (p.Wt != null) ks = placed.Where(x => x.pl[1] != null && p.Wt.Equals(x.pl[1], StringComparison.OrdinalIgnoreCase) && p.Top.Equals(x.pl[0], StringComparison.OrdinalIgnoreCase)).Select(x => x.t);
            else ks = placed.Where(x => p.Depth == 0 && p.Name.Equals(x.pl[0], StringComparison.OrdinalIgnoreCase)
                    && (x.pl[1] == null || !rows.Any(r => r.Wt != null && r.Wt.Equals(x.pl[1], StringComparison.OrdinalIgnoreCase) && p.Name.Equals(r.Top, StringComparison.OrdinalIgnoreCase)))).Select(x => x.t);
            foreach (var t in ks.ToList()) {
                if (!used.Add(t)) continue;
                res.Add(new Proj { Name = p.Name + "|tab" + t.Id, Top = p.Top, Dir = t.Dir, Depth = p.Name == "." ? 0 : p.Depth + 1,
                    Display = TabLabel(t), Tab = t, Parent = p, Last = DateTime.MinValue });
            }
        }
        return res;
    }
    string treeSig = ""; bool treeReady;
    string TreeSig() { return string.Join("|", tabs.Select(t => t.Id + ":" + t.Dir + ":" + t.Title + ":" + t.Exited)); }
    string TabSub(TermTab t) {
        int s0 = TabState(t);
        string st = !t.Started && !t.Exited ? "준비 중" : s0 == 0 ? "작업 중" : s0 == 4 ? "확인 필요" : s0 == 1 ? "답 기다림" : s0 == 3 ? "끝남" : "쉼";
        int n = MailCount(t);
        return (n > 0 ? "✉" + n + "  " : "") + st;
    }
    static Brush Frozen(string c) { var b = B(c); b.Freeze(); return b; }
    static readonly Brush ClaudeBadge = Frozen("#E99A7A"), GemBadge = Frozen("#8AB4F8"),
        DotBusy = Frozen("#F2B35E"), DotIdle = Frozen("#6FCF97"), DotWait = Frozen("#66FFFFFF"), DotEnd = Frozen("#30FFFFFF");
    // 0 작업 중, 1 끝남(아직 안 봄), 2 쉼, 3 닫힘, 4 확인 필요(Claude가 허락을 기다림).
    int TabState(TermTab t) { return t.Exited ? 3 : TabWaiting(t) ? 4 : TabBusy(t) ? 0 : t.Unseen ? 1 : 2; }
    // 알림 훅이 남긴 표시(허락 창이 뜨면 생김). 그 뒤에 사용자가 답했으면 지운다.
    bool TabWaiting(TermTab t) {
        if (t != null && t.FakeWait) return true;
        if (t == null || t.Exited || t.Pty == null || t.Key == null) return false;
        try {
            string f = StatusPath(t.Key + "-wait");
            if (!File.Exists(f)) return false;
            if (t.LastAnswer > File.GetLastWriteTimeUtc(f)) { File.Delete(f); return false; }
            return true;
        } catch { return false; }
    }
    // 허락 창에 '답한' 입력인지: Enter, Esc, Ctrl+C, 숫자 한 개. Tab(덧붙일 말 쓰기)이나 글자 하나는 답이 아니다.
    // 그런 키로 표시를 지우면 창이 그대로 떠 있는데도 편지가 들어간다.
    internal static bool IsAnswerKey(string d) {
        if (string.IsNullOrEmpty(d)) return false;
        if (d.IndexOf('\r') >= 0) return true;
        return d.Length == 1 && (d[0] == '\x1b' || d[0] == '\x03' || (d[0] >= '1' && d[0] <= '9'));
    }
    // 허락 창이 떠 있거나 방금 떴을 수 있는지. 글자를 넣기 전에(편지, 모델·추론 칩, Ultracode, 인계) 이것으로 막는다.
    // Claude Code 의 허락 알림(-wait)은 창이 뜨고 6초쯤 지나야 온다(독립 검수 1번). 그 사이는 PermissionRequest·Elicitation 훅이 남기는 임시 표시(-ask)로 메운다.
    // 임시 표시는 탭의 상태 표시를 바꾸지 않고, 알림이 뒤따르지 않으면(다른 훅이 대신 답했거나 사용자가 곧바로 답함) 15초 뒤에 스스로 지운다.
    bool TabAsking(TermTab t) {
        if (TabWaiting(t)) return true;
        if (t == null || t.Exited || t.Pty == null || t.Key == null) return false;
        try {
            string f = StatusPath(t.Key + "-ask");
            if (!File.Exists(f)) return false;
            DateTime at = File.GetLastWriteTimeUtc(f);
            if (t.LastAnswer > at) { File.Delete(f); return false; }
            DateTime last = t.LastInput > at ? t.LastInput : at;
            if ((DateTime.UtcNow - last).TotalSeconds > 15) { File.Delete(f); return false; }
            return true;
        } catch { return false; }
    }
    // 런처 창이 뒤에 있거나 내려가 있을 때 세션이 끝나거나 허락을 구하면 작업 표시줄 아이콘을 깜빡인다(창을 앞으로 가져오면 멈춤).
    void FlashTaskbar() {
        try {
            var fi = new FLASHWINFO { hwnd = new WindowInteropHelper(w).Handle, dwFlags = 2 | 12 };
            fi.cbSize = (uint)Marshal.SizeOf(fi);
            FlashWindowEx(ref fi);
        } catch { }
    }
    // 상태가 바뀌었는지 보고, 바뀌면 위쪽 탭과 '작업 중' 묶음을 다시 그린다.
    string stateSig = "";
    void UpdateStates() {
        bool front = w.IsActive && w.WindowState != WindowState.Minimized, alert = false;
        foreach (var t in tabs) {
            bool b = TabBusy(t), wt = TabWaiting(t);
            if (wt) { if (!t.WasWait) { t.WasWait = true; if (!front) alert = true; } } else t.WasWait = false;
            if (b) { t.WasBusy = true; t.Unseen = false; }
            else if (t.WasBusy) { t.WasBusy = false; if (!(front && t == activeTab)) t.Unseen = true; if (!front) alert = true; }
            try { MaybeAutoHandoff(t, b, wt); } catch (Exception ex) { Log("auto handoff: " + ex.Message); }
        }
        if (alert) FlashTaskbar();
        string sig = string.Join(",", tabs.Select(t => t.Id + ":" + TabState(t)));
        if (sig != stateSig) { stateSig = sig; RenderTabs(); }
    }
    Brush TabDot(TermTab t) { return t.Exited ? DotEnd : !t.Started ? DotWait : TabBusy(t) ? DotBusy : DotIdle; }
    // 탭이 열리고 닫히면 트리를 다시 그리고, 그 밖에는 탭 줄의 상태 글만 고친다.
    void RefreshTreeTabs() {
        if (!treeReady || lbProj == null) return;
        if (TreeSig() != treeSig) {
            string keep = RawProjName(); var cs = CurSess();
            int ti = keep == null ? -1 : keep.IndexOf("|tab", StringComparison.Ordinal);
            if (ti >= 0) { int id; if (!int.TryParse(keep.Substring(ti + 4), out id) || !tabs.Any(x => x.Id == id)) keep = keep.Substring(0, ti); }
            BindTree(keep, cs != null ? cs.Id : null);
            if (activeTab != null) SyncProject(activeTab);
            return;
        }
        var src = lbProj.ItemsSource as IEnumerable<ProjVM>;
        if (src != null) foreach (var vm in src) { vm.Busy = RowBusy(vm.P); if (vm.P.Tab != null) { vm.Sub = TabSub((TermTab)vm.P.Tab); vm.Dot = TabDot((TermTab)vm.P.Tab); vm.State = TabState((TermTab)vm.P.Tab); } }
    }

    // ---------- 세션 간 편지 (lmsg.js) ----------
    // 탭 목록을 status\tabs-<pid>.json 에 남기고, mail\<탭 키>\ 에 쌓인 편지를 그 탭이 쉴 때 넣어 준다.
    static string MailDir(TermTab t) { return System.IO.Path.Combine(BaseDir, "mail", t.Key ?? "x"); }
    // 옛 탭 편지함(mail/<옛 키>)의 안 넣은 편지를 새 탭 편지함으로 옮긴다. withDone 이면 이미 넣은 편지(done)도 새 탭 done 으로 복사해 lmsg read·reply 가 찾게 한다.
    // .hold.* (닫힌 탭의 lmsg ask 대기 표시)는 옮기지 않는다. 옛 편지함에는 .forward(새 키)를 남겨 키로 바로 쓰는 쪽(lmsg.js write)이 따라가게 한다.
    internal static int MoveMail(string baseDir, string oldKey, string newKey, bool withDone) {
        if (string.IsNullOrEmpty(oldKey) || string.IsNullOrEmpty(newKey) || oldKey == newKey) return 0;
        string od = System.IO.Path.Combine(baseDir, "mail", oldKey), nd = System.IO.Path.Combine(baseDir, "mail", newKey);
        if (!Directory.Exists(od)) return 0;
        int n = 0;
        foreach (var f in Directory.GetFiles(od, "*.json")) {
            // 매 틱 쓸어 옮길 때만 1초 안에 쓴 파일을 다음 차례로 미룬다. 인계 순간(withDone)에는 다 옮긴다:
            // lmsg.js 는 .tmp 로 쓰고 이름을 바꾸므로 .json 은 늘 완성본이고, 쓰는 중인 파일은 File.Move 가 실패해 다음 틱에 옮겨진다(제미나이 결과 검토 6).
            if (!withDone) { try { if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalSeconds < 1) continue; } catch { continue; } }
            Directory.CreateDirectory(nd);
            string to = System.IO.Path.Combine(nd, System.IO.Path.GetFileName(f));
            try { if (File.Exists(to)) File.Delete(f); else File.Move(f, to); n++; } catch { }
        }
        if (withDone) {
            string odd = System.IO.Path.Combine(od, "done");
            if (Directory.Exists(odd)) {
                string ndd = System.IO.Path.Combine(nd, "done"); Directory.CreateDirectory(ndd);
                foreach (var f in Directory.GetFiles(odd, "*.json")) { string to = System.IO.Path.Combine(ndd, System.IO.Path.GetFileName(f)); try { if (!File.Exists(to)) File.Copy(f, to); } catch { } }
            }
            try { File.WriteAllText(System.IO.Path.Combine(od, ".forward"), newKey, new UTF8Encoding(false)); } catch { }
        }
        if (n > 0) Log("mail moved " + n + " from " + oldKey + " to " + newKey);
        return n;
    }
    static int MailCount(TermTab t) { try { var d = MailDir(t); return Directory.Exists(d) ? Directory.GetFiles(d, "*.json").Length : 0; } catch { return 0; } }
    string tabsText = ""; DateTime tabsAt;
    void WriteTabsFile(bool force) {
        var list = tabs.Where(t => t.Key != null).Select(t => { var pl = TabPlace(t); return new Dictionary<string, object> {
            { "key", t.Key }, { "id", t.Id }, { "name", t.Title }, { "kind", t.Kind ?? "claude" }, { "dir", t.Dir },
            { "project", pl[0] }, { "worktree", pl[1] }, { "busy", TabBusy(t) }, { "exited", t.Exited }, { "prevKeys", t.PrevKeys.ToArray() } }; }).ToList();
        // caps: 이 런처가 아는 lmsg 기능. lmsg.js 는 저장하는 즉시 모든 탭에 쓰이지만 런처는 다시 켜야 바뀌므로, 새 기능은 이것을 보고 쓴다.
        string text = json.Serialize(new Dictionary<string, object> { { "pid", Process.GetCurrentProcess().Id }, { "caps", new[] { "open", "ask", "busymail" } }, { "tabs", list } });
        if (!force && text == tabsText && (DateTime.UtcNow - tabsAt).TotalSeconds < 30) return;
        string f = StatusPath("tabs-" + Process.GetCurrentProcess().Id + ".json");
        Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f));
        File.WriteAllText(f + ".tmp", text, new UTF8Encoding(false));
        // 바꿔치기를 한 번에 한다. 덮어쓰기 복사는 lmsg 가 읽는 순간 반쯤 쓰인 목록을 볼 수 있다(감사 15번).
        if (File.Exists(f)) File.Replace(f + ".tmp", f, null); else File.Move(f + ".tmp", f);
        // 쓰기에 성공한 뒤에만 기억한다. 실패하면 다음 틱에 다시 쓴다(회귀 검수 7번).
        tabsText = text; tabsAt = DateTime.UtcNow;
    }
    void DeliverMail() {
        var now = DateTime.UtcNow;
        foreach (var t in tabs) {
            if (t.Key == null || !t.Started || t.Exited || t.Pty == null || t.HandoffWaiting) continue;
            if (t.Kind != null && !t.GemTurnSeen) GemTrack(t);
            // 인계 뒤에 옛 탭 키로 온 편지(외부 총괄처럼 키로 바로 쓰는 쪽, 12-14 mail/13496-5)를 이 탭 편지함으로 옮긴다(20단계 ⑩).
            foreach (var ok in t.PrevKeys) { try { MoveMail(BaseDir, ok, t.Key, false); } catch (Exception ex) { Log("mail sweep: " + ex.Message); } }
            string d = MailDir(t); if (!Directory.Exists(d)) continue;
            var files = Directory.GetFiles(d, "*.json"); if (files.Length == 0) continue;
            // 'lmsg ask'가 이 탭에서 답을 기다리는 중이면(.hold 를 2초마다 갱신) 그 명령이 답을 직접 가져간다. 여기서 넣으면 같은 답이 두 번 들어간다.
            // 'lmsg ask/wait'가 답을 기다리는 편지마다 .hold.<id> 를 둔다(2초마다 갱신). 그 답들만 빼고, 다른 편지(새 질문 등)는 그대로 넣는다.
            var holds = new List<string>();
            try { foreach (var hf in Directory.GetFiles(d, ".hold.*")) if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(hf)).TotalSeconds < 15) holds.Add(System.IO.Path.GetFileName(hf).Substring(6)); } catch { }
            if (holds.Count > 0) { files = files.Where(x => { try { string tx = File.ReadAllText(x); return !holds.Any(h => tx.Contains("\"replyTo\":\"" + h + "\"")); } catch { return true; } }).ToArray(); if (files.Length == 0) continue; }
            // 편지를 넣은 뒤 그 탭이 받아 일을 시작할 틈, 사용자가 치던 글과 섞이지 않을 틈을 둔다.
            if ((now - t.MailAt).TotalSeconds < 8 || (now - t.LastInput).TotalSeconds < 10) continue;
            // 사용자가 입력 칸에 쓰다 만 글이 있으면 넣지 않는다(2분 넘게 손대지 않았으면 버린 글로 본다).
            if (t.Draft && (now - t.LastInput).TotalMinutes < 2) { if (!t.MailHoldTold) { t.MailHoldTold = true; status.Text = "#" + t.Id + " " + t.Title + "  ·  입력 칸에 쓰던 글이 있어 편지를 미룹니다. 보내거나 지우면 들어갑니다"; } continue; }
            // 뒤에 있는 탭은 Tick에서 상태를 읽지 않으므로 여기서 읽는다.
            t.St = ReadJson(StatusPath(t.Key + ".json"), ref t.StM, t.St);
            if (t.Kind == null && t.St == null) continue;
            // 작업 중인 탭: 예전에는 차례가 끝날 때까지 묶어 두어 몇 분씩 늦었다(실측 233초, 2026-12-13).
            // 클로드 탭과 자동 허용 제미나이 탭은 작업 중에도 넣는다. 입력이 대기열에 들어가 그 차례 안에서 읽힌다. 허락 창은 아래 TabAsking 과 TypeLine 이 막는다.
            // 자동 허용을 끈 제미나이 탭은 허락 창을 알 길이 없어 예전처럼 차례가 끝난 뒤에 넣는다.
            if (TabBusy(t) && t.Kind != null && !GemAutoTab(t)) continue;
            // 허락 창이 떠 있으면 넣지 않는다. 편지 글과 Enter가 허락 창의 선택으로 들어가 사용자 모르게 승인될 수 있다(감사 A01).
            if (TabAsking(t)) continue;
            // 자동 허용을 끈 제미나이 탭은 agy가 위험하다고 본 작업에서 허락을 묻는데, 그 허락 창을 알리는 표시(-wait)가 없다. 작업 중 표시가 남아 있으면 출력이 멈춰 있어도(허락 창일 수 있다) 넣지 않는다.
            // 훅 소식이 아직 없으면(St == null) 상태를 알 수 없으므로 그때도 넣지 않는다.
            if (t.Kind != null && !GemAutoTab(t)) {
                bool hold = t.St == null;
                if (!hold) { try { hold = File.Exists(StatusPath(t.Key + "-busy")); } catch { hold = true; } }
                // 사용자가 Esc로 차례를 끊으면 agy는 끝났다는 소식을 보내지 않아 작업 중 표시가 남는다. 그대로 두면 편지가 다음 차례까지 묶인다.
                if (hold && t.St != null && GemInterrupted(t)) hold = false;
                if (hold) {
                    // 탭 줄에는 '쉼'으로 보일 수 있으니, 왜 편지가 안 들어가는지 한 번 알린다(독립 검수 4번).
                    if (!t.MailHoldTold) { t.MailHoldTold = true; status.Text = "#" + t.Id + " " + t.Title + "  ·  자동 허용을 끈 제미나이 탭이라 차례가 끝난 뒤에 편지를 넣습니다"; Log("mail held (gemini ask tab) " + t.Key); }
                    continue;
                }
            }
            // 새 제미나이 탭은 첫 차례(안내문)가 끝난 뒤에 받는다. 그 전에는 '쉼'으로 보여도 agy가 아직 입력을 받지 않아 편지가 사라진다.
            if (t.Kind != null && !t.GemTurnSeen) continue;
            var f = files.OrderBy(x => File.GetLastWriteTimeUtc(x)).First();
            Dictionary<string, object> m;
            try { m = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f, Encoding.UTF8)); }
            catch {
                // 읽지 못하는 편지 파일이 맨 앞에 남으면 그 탭의 편지가 모두 막힌다. 방금 쓴 파일이 아니면 옆으로 치운다(독립 검수 10번).
                try {
                    if ((DateTime.UtcNow - File.GetLastWriteTimeUtc(f)).TotalSeconds > 10) {
                        string aside = System.IO.Path.Combine(d, "done"); Directory.CreateDirectory(aside);
                        File.Copy(f, System.IO.Path.Combine(aside, System.IO.Path.GetFileName(f) + ".bad"), true); File.Delete(f);
                        Log("mail unreadable, set aside: " + System.IO.Path.GetFileName(f));
                    }
                } catch { }
                continue;
            }
            string done = System.IO.Path.Combine(d, "done");
            try { Directory.CreateDirectory(done); File.Copy(f, System.IO.Path.Combine(done, System.IO.Path.GetFileName(f)), true); File.Delete(f); } catch { continue; }
            // 편지 id는 답장 명령(reply <id>)에 그대로 들어간다. lmsg.js가 만드는 꼴(글자·숫자)이 아니면 넣지 않는다.
            if (!ReMailId.IsMatch(Str(m, "id") ?? "")) { Log("mail rejected (bad id) to " + t.Key); continue; }
            t.MailAt = now; t.MailHoldTold = false; t.MailTyped++;
            TypeLine(t, MailLine(m));
            status.Text = "편지 전달  ·  #" + MailField(m, "fromId", ReMailNum, 6) + " " + MailField(m, "fromName", null, 80) + "  →  #" + t.Id + " " + t.Title;
            Log("mail delivered " + Str(m, "id") + " to " + t.Key);
        }
    }
    // 제미나이 탭의 차례가 사용자 손에 끊겼는지: 이번 차례가 시작된 뒤에 Esc·Ctrl+C를 눌렀고, 그 뒤로(3초 안의 화면 갱신 말고는) 출력이 없으며 10초가 지났다.
    // Esc 뒤에 출력이 이어졌으면 차례가 계속된 것이라(허락 창이 다시 뜰 수 있다) 끊긴 것으로 보지 않는다(실제 agy 1.5.27 로 확인, 2026-12-09).
    bool GemInterrupted(TermTab t) {
        try {
            string f = StatusPath(t.Key + "-busy"); if (!File.Exists(f)) return false;
            if (t.LastEsc <= File.GetLastWriteTimeUtc(f)) return false;
            return (DateTime.UtcNow - t.LastEsc).TotalSeconds > 10 && t.LastOut <= t.LastEsc.AddSeconds(3);
        } catch { return false; }
    }
    // 새 제미나이 탭이 편지를 받을 준비가 됐는지 본다(Tick마다). agy는 뜬 뒤 안내문(-i) 차례를 시작하기 전 몇 초 동안
    // 상태 소식은 왔는데 작업 중 표시는 아직 없어 '쉼'으로 보인다. 이때 넣은 편지는 agy 화면이 뜨기 전이라 사라진다(실제 agy 1.5.27 로 확인, 2026-12-09).
    // 작업 중 표시가 생겼다가 없어지면 첫 차례가 끝난 것이다. 표시가 낡았거나(출력 30초 없음) 90초가 지나면 그냥 받는다. 이어 연 대화는 안내문 차례가 없다.
    void GemTrack(TermTab t) {
        if (t.SessionId != null) { t.GemTurnSeen = true; return; }
        bool busy = false; try { busy = File.Exists(StatusPath(t.Key + "-busy")); } catch { }
        if (busy) { t.GemBusySeen = true; if ((DateTime.UtcNow - t.LastOut).TotalSeconds > 30) t.GemTurnSeen = true; return; }
        if (t.GemBusySeen || (DateTime.UtcNow - t.OpenedAt).TotalSeconds > 90) t.GemTurnSeen = true;
    }
    // 끝은 \z 로 맞춘다. $ 는 문자열 끝의 줄바꿈 앞에서도 맞는다.
    static readonly Regex ReMailId = new Regex(@"^[A-Za-z0-9_-]{1,64}\z"), ReMailNum = new Regex(@"^\d{1,6}\z");
    // 편지의 글자는 터미널에 그대로 타이핑된다. 제어 문자(ESC, CR 등)가 있으면 Enter나 터미널 명령으로 들어가므로 모두 지운다(감사 S4).
    internal static string MailField(Dictionary<string, object> m, string key, Regex only, int max) {
        string v = Regex.Replace(Str(m, key) ?? "", @"[\x00-\x1f\x7f-\x9f]+", " ").Trim();
        if (only != null && !only.IsMatch(v)) return "?";
        return v.Length > max ? v.Substring(0, max) + "…" : v;
    }
    static bool GemAutoTab(TermTab t) { return (t.Cmd ?? "").IndexOf("--dangerously-skip-permissions", StringComparison.Ordinal) >= 0; }
    internal static string MailLine(Dictionary<string, object> m) {
        string id = MailField(m, "id", ReMailId, 64), text = Str(m, "text") ?? "";
        text = Regex.Replace(text, @"[\x00-\x1f\x7f-\x9f]+", " ").Trim();
        bool cut = text.Length > 1500; if (cut) text = text.Substring(0, 1500) + "…";
        string cmd = "node \"" + System.IO.Path.Combine(BaseDir, "lmsg.js").Replace('\\', '/') + "\"";
        string kind = Str(m, "fromKind") == "gemini" ? "제미나이" : "클로드";
        return "[세션 메시지 " + id + " · 보낸 탭 #" + MailField(m, "fromId", ReMailNum, 6) + " " + MailField(m, "fromName", null, 80) + " (" + kind + ") · " + MailField(m, "hop", ReMailNum, 3) + "/10번째] " + text
            + (cut ? " (전문: " + cmd + " read " + id + ")" : "")
            + (Str(m, "replyTo") != null
                ? " — 당신이 보낸 편지에 온 답입니다. 더 물을 것이 없으면 답장하지 말고 결과를 사용자에게 알리세요. 더 물을 것이 있을 때만 " + cmd + " reply " + id + " \"내용\" 을 씁니다."
                : " — 보낸 탭(총괄)이 답을 기다립니다. 이 편지로 맡은 일은 총괄 작업의 일부입니다: 맡은 범위만 하고, 사용자에게 따로 보고하거나 보고서를 띄우지 말고, 결과(긴 것은 파일 경로)를 셸 명령 " + cmd + " reply " + id + " \"답\" 으로 돌려주세요(받기만 하면 되는 알림이면 생략).");
    }

    void RenderTabs() {
        RefreshTreeTabs();
        RenderRunBox();
        UpdateUltraVisual();
        tabStrip.Children.Clear();
        if (folderStrip != null) folderStrip.Children.Clear();
        tabScroll.Visibility = tabs.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        if (tabs.Count == 0) { tabFolder = null; return; }
        var folders = tabs.GroupBy(FolderOf, StringComparer.OrdinalIgnoreCase).ToList();
        if (tabFolder == null || !folders.Any(g => g.Key.Equals(tabFolder, StringComparison.OrdinalIgnoreCase))) tabFolder = FolderOf(activeTab ?? tabs[tabs.Count - 1]);
        if (folderStrip == null) { tabStrip.Children.Add(MakeTab(null)); foreach (var t in tabs) tabStrip.Children.Add(MakeTab(t)); return; }
        folderStrip.Children.Add(MakeTab(null));
        foreach (var g in folders) folderStrip.Children.Add(MakeFolder(g.Key, g.ToList()));
        foreach (var t in tabs.Where(x => FolderOf(x).Equals(tabFolder, StringComparison.OrdinalIgnoreCase))) tabStrip.Children.Add(MakeTab(t));
    }
    // 왼쪽 맨 위 '작업 중' 묶음: 작업 중·답 기다림 세션만 모아 보인다. 지금은 끈다.
    const bool ShowRunBox = false;
    void RenderRunBox() {
        var box = w.FindName("RunBox") as StackPanel; var head = w.FindName("RunHead") as TextBlock;
        if (box == null || head == null) return;
        // 사용자 요청(2026-12-08): 이 묶음은 폴더 줄의 작업 중 표시와 겹쳐 보이지 않게 한다. 작업 중인 폴더 줄이 어둡게 빛난다.
        head.Visibility = Visibility.Collapsed; box.Visibility = Visibility.Collapsed; box.Children.Clear();
        if (!ShowRunBox) return;
        var list = tabs.Where(t => TabState(t) <= 1).OrderBy(t => TabState(t)).ToList();
        int nb = list.Count(t => TabState(t) == 0), nw = list.Count - nb, ni = tabs.Count(t => TabState(t) == 2);
        box.Children.Clear();
        if (tabs.Count == 0) { head.Visibility = Visibility.Collapsed; box.Visibility = Visibility.Collapsed; return; }
        head.Visibility = Visibility.Visible; box.Visibility = list.Count > 0 ? Visibility.Visible : Visibility.Collapsed;
        head.Inlines.Clear();
        head.Inlines.Add(new Run("작업 중 " + nb) { Foreground = nb > 0 ? B("#F2B35E") : (Brush)R("Faint") });
        if (nw > 0) head.Inlines.Add(new Run("  ·  답 기다림 " + nw) { Foreground = B("#E8C79A") });
        head.Inlines.Add(new Run("  ·  쉼 " + ni) { Foreground = (Brush)R("Faint") });
        foreach (var t in list) {
            int st = TabState(t); var tt = t;
            var row = new Grid { Height = 40, Margin = new Thickness(8, 1, 8, 1), Cursor = Cursors.Hand, Background = Brushes.Transparent };
            var bg = new Border { CornerRadius = new CornerRadius(10), Background = t == activeTab ? B("#1CFFFFFF") : Brushes.Transparent };
            row.Children.Add(bg);
            row.Children.Add(new Border { Width = 2.5, CornerRadius = new CornerRadius(2), HorizontalAlignment = HorizontalAlignment.Left, Margin = new Thickness(0, 9, 0, 9), Background = B(st == 0 ? "#F2B35E" : "#99E8C79A") });
            var sp = new StackPanel { Orientation = Orientation.Horizontal, Margin = new Thickness(13, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center };
            sp.Children.Add(StateIcon(st, 15));
            var txt = new StackPanel { Margin = new Thickness(10, 0, 0, 0) };
            txt.Children.Add(new TextBlock { Text = TabLabel(t), FontSize = 12.5, Foreground = (Brush)R("Ink"), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 });
            txt.Children.Add(new TextBlock { Text = FolderOf(t) + (st == 1 ? "  ·  답 기다림" : ""), FontSize = 10.5, Foreground = (Brush)R("Faint"), TextTrimming = TextTrimming.CharacterEllipsis, MaxWidth = 190 });
            sp.Children.Add(txt);
            row.Children.Add(sp);
            row.MouseEnter += delegate { if (activeTab != tt) bg.Background = B("#0FFFFFFF"); };
            row.MouseLeave += delegate { if (activeTab != tt) bg.Background = Brushes.Transparent; };
            row.MouseLeftButtonUp += delegate { if (activeTab != tt) Activate(tt); };
            box.Children.Add(row);
        }
    }
    FrameworkElement MakeFolder(string name, List<TermTab> list) {
        bool sel = name.Equals(tabFolder, StringComparison.OrdinalIgnoreCase);
        bool hasActive = activeTab != null && list.Contains(activeTab);
        var b = new Border { CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 6), Padding = new Thickness(11, 0, 11, 0), Height = 34, Cursor = Cursors.Hand };
        b.Background = sel ? B("#24FFFFFF") : Brushes.Transparent;
        b.BorderBrush = sel ? (Brush)R("GlassEdge") : B("#14FFFFFF");
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Brush fg = sel ? (Brush)R("Ink") : (Brush)R("Dim");
        sp.Children.Add(new TextBlock { Text = "\xE8B7", FontFamily = (FontFamily)R("Icons"), FontSize = 13, Foreground = hasActive ? (Brush)R("AccentBrush") : fg, VerticalAlignment = VerticalAlignment.Center });
        sp.Children.Add(new TextBlock { Text = name, MaxWidth = 180, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0, 0, 0), Foreground = fg, FontWeight = sel ? FontWeights.SemiBold : FontWeights.Normal, VerticalAlignment = VerticalAlignment.Center });
        var cnt = new Border { CornerRadius = new CornerRadius(8), Background = B(sel ? "#30FFFFFF" : "#18FFFFFF"), Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock { Text = list.Count.ToString(), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = fg } };
        sp.Children.Add(cnt);
        // 다른 폴더에 있어도 알 수 있게: 작업 중이면 주황 고리, 확인 필요는 노랑 !숫자, 끝나고 안 본 세션은 초록 ✓숫자.
        int nb = list.Count(x => TabState(x) == 0), nw = list.Count(x => TabState(x) == 4), nd = list.Count(x => TabState(x) == 1);
        if (nb > 0) { var sb = StateIcon(0, 12); sb.Margin = new Thickness(7, 0, 0, 0); sp.Children.Add(sb); }
        if (nw > 0) sp.Children.Add(FolderCount("!", nw, StateArt.Yellow, false));
        if (nd > 0) sp.Children.Add(FolderCount("\xE73E", nd, StateArt.Green, true));
        b.Child = sp;
        b.ToolTip = name + " 폴더의 세션 " + list.Count + "개" + (nb > 0 ? "\n작업 중 " + nb : "") + (nw > 0 ? "\n확인 필요 " + nw : "") + (nd > 0 ? "\n끝남(안 봄) " + nd : "");
        b.MouseLeftButtonUp += delegate {
            TermTab go; if (!lastInFolder.TryGetValue(name, out go) || !list.Contains(go)) go = list[list.Count - 1];
            if (activeTab != go) Activate(go); else RenderTabs();
        };
        b.MouseEnter += delegate { if (!sel) b.Background = B("#10FFFFFF"); };
        b.MouseLeave += delegate { if (!sel) b.Background = Brushes.Transparent; };
        return b;
    }
    FrameworkElement FolderCount(string glyph, int n, string hex, bool icon) {
        var p = new StackPanel { Orientation = Orientation.Horizontal };
        var g = new TextBlock { Text = glyph, FontSize = icon ? 9 : 11, FontWeight = FontWeights.Bold, Foreground = B(hex), VerticalAlignment = VerticalAlignment.Center };
        if (icon) g.FontFamily = (FontFamily)R("Icons");
        p.Children.Add(g);
        p.Children.Add(new TextBlock { Text = n.ToString(), FontSize = 11, FontWeight = FontWeights.SemiBold, Foreground = B(hex), Margin = new Thickness(3, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center });
        return new Border { CornerRadius = new CornerRadius(8), Background = B("#26" + hex.Substring(1)), Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Child = p };
    }
    // 같은 폴더끼리 묶어 보여 주므로 탭 이름 앞의 "폴더 · "는 뗀다.
    static string TabLabel(TermTab t) {
        string f = FolderOf(t), s = t.Title ?? "";
        if (s.StartsWith(f + " · ", StringComparison.OrdinalIgnoreCase) && s.Length > f.Length + 3) return s.Substring(f.Length + 3);
        return s;
    }

    FrameworkElement MakeTab(TermTab t) {
        bool active = t == activeTab;
        var b = new Border { CornerRadius = new CornerRadius(11), BorderThickness = new Thickness(1), Margin = new Thickness(0, 0, 8, 0),
            Padding = new Thickness(12, 0, t == null ? 14 : 4, 0), Height = 36, Cursor = Cursors.Hand };
        b.Background = active ? B("#24FFFFFF") : Brushes.Transparent;
        b.BorderBrush = active ? (Brush)R("GlassEdge") : Brushes.Transparent;
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        Brush fg = active ? (Brush)R("Ink") : (Brush)R("Dim");
        if (t == null) {
            sp.Children.Add(new TextBlock { Text = "\xE8FD", FontFamily = (FontFamily)R("Icons"), FontSize = 13, Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
            sp.Children.Add(new TextBlock { Text = "세션 목록", Margin = new Thickness(8, 0, 0, 0), Foreground = fg, VerticalAlignment = VerticalAlignment.Center });
        } else {
            int st = TabState(t);
            sp.Children.Add(StateIcon(st, 15));
            var lbl = new TextBlock { Text = TabLabel(t), MaxWidth = 210, TextTrimming = TextTrimming.CharacterEllipsis, Margin = new Thickness(8, 0, 0, 0), Foreground = fg, VerticalAlignment = VerticalAlignment.Center };
            if ((st == 2 || st == 3) && !active) lbl.Opacity = st == 3 ? 0.45 : 0.7;
            if (st == 1 || st == 4) lbl.FontWeight = FontWeights.SemiBold;
            sp.Children.Add(lbl);
            // 색만으로 알리지 않게 글자 배지도 붙인다.
            if (st == 1 || st == 4) sp.Children.Add(new Border { CornerRadius = new CornerRadius(6), Background = B(st == 1 ? "#265FD08A" : "#26F2C94C"), Padding = new Thickness(6, 0, 6, 1), Margin = new Thickness(7, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center,
                Child = new TextBlock { Text = st == 1 ? "완료" : "확인 필요", FontSize = 10.5, FontWeight = FontWeights.SemiBold, Foreground = B(st == 1 ? StateArt.Green : StateArt.Yellow) } });
            StateBorder(b, st, active);
            var x = new Button { Content = "\xE711", Style = (Style)R("IconBtn"), Width = 26, Height = 26, FontSize = 10, Margin = new Thickness(6, 0, 0, 0), ToolTip = "탭 닫기" };
            x.Click += (s, e) => { CloseTab(t); e.Handled = true; };
            sp.Children.Add(x);
            b.ToolTip = t.Title + "\n" + t.Dir + "\n상태: " + TabSub(t);
            System.Windows.Automation.AutomationProperties.SetName(b, TabLabel(t) + ", " + TabSub(t));
        }
        b.Child = sp;
        b.MouseLeftButtonUp += (s, e) => { if (activeTab != t) Activate(t); };
        var bg0 = b.Background;
        b.MouseEnter += delegate { if (activeTab != t) b.Background = B("#10FFFFFF"); };
        b.MouseLeave += delegate { if (activeTab != t) b.Background = bg0; };
        return b;
    }

    // 상태 아이콘: 작업 중이면 돌고, 답 기다림이면 천천히 숨 쉬듯 깜빡인다.
    static FrameworkElement StateIcon(int st, double size) {
        var img = new Image { Source = StateArt.Get(st), Width = size, Height = size, VerticalAlignment = VerticalAlignment.Center, RenderTransformOrigin = new Point(0.5, 0.5) };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        if (st == 0) {
            var rt = new RotateTransform(); img.RenderTransform = rt;
            rt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.1)) { RepeatBehavior = RepeatBehavior.Forever });
        } else if (st == 1 || st == 4) {
            img.BeginAnimation(UIElement.OpacityProperty, new DoubleAnimation(1, 0.35, TimeSpan.FromSeconds(st == 4 ? 0.6 : 0.9)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() });
        } else if (st == 3) img.Opacity = 0.6;
        return img;
    }
    // 작업 중 탭은 테두리를 빛이 한 바퀴씩 돌고, 답 기다림 탭은 주황 테두리가 은은하게 숨 쉰다.
    void StateBorder(Border b, int st, bool active) {
        if (st == 0) {
            var g = new LinearGradientBrush { StartPoint = new Point(0, 0.5), EndPoint = new Point(1, 0.5) };
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0, 0xF2, 0xB3, 0x5E), 0));
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0x10, 0xF2, 0xB3, 0x5E), 0.45));
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0xFF, 0xF2, 0xB3, 0x5E), 0.85));
            g.GradientStops.Add(new GradientStop(Color.FromArgb(0x30, 0xF2, 0xB3, 0x5E), 1));
            var rt = new RotateTransform(0, 0.5, 0.5); g.RelativeTransform = rt;
            rt.BeginAnimation(RotateTransform.AngleProperty, new DoubleAnimation(0, 360, TimeSpan.FromSeconds(1.6)) { RepeatBehavior = RepeatBehavior.Forever });
            b.BorderBrush = g; b.BorderThickness = new Thickness(1.3);
            if (!active) b.Background = B("#0DF2B35E");
        } else if (st == 1 || st == 4) {
            // 끝남(안 봄)은 초록, 확인 필요는 노랑 테두리가 숨 쉬듯 빛난다.
            var c = st == 1 ? new SolidColorBrush(Color.FromArgb(0xC0, 0x5F, 0xD0, 0x8A)) : new SolidColorBrush(Color.FromArgb(0xD0, 0xF2, 0xC9, 0x4C));
            c.BeginAnimation(Brush.OpacityProperty, new DoubleAnimation(1, 0.3, TimeSpan.FromSeconds(st == 4 ? 0.6 : 0.9)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() });
            b.BorderBrush = c; b.BorderThickness = new Thickness(1.3);
            if (!active) b.Background = B(st == 1 ? "#145FD08A" : "#14F2C94C");
        }
    }

    const string PsPrefix = "powershell.exe -NoLogo -NoExit -Command ";
    // 로그인 명령. 로그인을 마쳐 자격 정보가 생겼을 때만 claude를 잇고, 거절·취소했으면 셸을 끝내 탭이 끝나게 한다.
    // 명령 줄로 넘기면 큰따옴표가 사라지므로 작은따옴표만 쓴다.
    static string LoginThen(string claudeCmd) {
        return "claude auth login; if ((Get-Content -Raw -LiteralPath (Join-Path $env:CLAUDE_CONFIG_DIR '.credentials.json') -ErrorAction SilentlyContinue) -match 'claudeAiOauth[^}]*accessToken') { " + claudeCmd + " } else { exit 1 }";
    }
    static string PsCmd(string claudeArgs) {
        return "powershell.exe -NoLogo -NoExit -Command claude" + (claudeArgs.Length > 0 ? " " + claudeArgs : "");
    }
    // 내장 터미널용: 상태줄을 런처로 돌리는 설정과 고른 모델·추론 수준을 붙인다.
    string InnerArgs(string resumeId, string newId) { return InnerArgs(resumeId, newId, launchModel, launchEffort, AdvisorFor(resumeId)); }
    string InnerArgs(string resumeId, string newId, string model, string effort) { return InnerArgs(resumeId, newId, model, effort, null); }
    // advisor: "fable"/"opus" 이면 --advisor 로 이 세션만 켜고, "off" 면 어드바이저를 비운 설정 파일로 이 세션만 끈다.
    // 세션 안에서 /advisor 를 쓰면 설정 파일(모든 세션)이 바뀌므로(2026-12-10 직접 시험) 런처는 세션을 열 때만 정한다.
    string InnerArgs(string resumeId, string newId, string model, string effort, string advisor) {
        var sb = new StringBuilder("--settings '" + System.IO.Path.Combine(BaseDir, advisor == "off" ? "launcher-settings-noadv.json" : "launcher-settings.json") + "'");
        if (advisor == "fable" || advisor == "opus") sb.Append(" --advisor " + advisor);
        // 명령 줄에 들어가는 값은 허용한 글자만 남긴다(따옴표·세미콜론 등으로 명령을 끼워 넣지 못하게).
        if (model != null) { string md = Regex.Replace(model, @"[^A-Za-z0-9._\-\[\]]", ""); if (md.Length > 0) sb.Append(" --model " + md); }
        if (effort != null) sb.Append(" --effort " + Regex.Replace(effort, "[^a-z]", ""));
        if (resumeId != null && SafeId(resumeId)) sb.Append(" --resume " + resumeId);
        else if (newId != null && SafeId(newId)) sb.Append(" --session-id " + newId);
        return sb.ToString();
    }

    // 다른 계정 탭의 메모리 자리. 계정 폴더의 projects 는 기본 ~/.claude/projects 로 이어진 연결이라, 클로드가 진짜 경로(~/.claude)를 보고
    // 메모리 저장마다 안전 검사 허락 창을 띄웠다(2026-12-11 맨들러 세션 3시간에 28번). 진짜 경로를 autoMemoryDirectory 로 알려 주면 묻지 않는다.
    // 계정 탭을 열 때만 그 프로젝트용 설정 파일(cache/acct-settings)을 만들어 --settings 를 바꿔 끼운다. 기본 계정 탭은 그대로다.
    static string AcctMemoryCmd(string cmd, string dir) {
        try {
            if (string.IsNullOrEmpty(cmd) || string.IsNullOrEmpty(dir)) return cmd;
            var m = Regex.Match(cmd, @"--settings '([^']*launcher-settings(?:-noadv)?\.json)'");
            if (!m.Success || !File.Exists(m.Groups[1].Value)) return cmd;
            // 프로젝트 뿌리: 위로 올라가며 .git 폴더를 찾고, 없으면 연 폴더 그대로. 작업본(.git 이 파일)은 원래 저장소를 따지기 어려워 건드리지 않는다.
            string root = Path.GetFullPath(dir).TrimEnd('\\');
            for (var d = new DirectoryInfo(root); d != null; d = d.Parent) {
                string gp = Path.Combine(d.FullName, ".git");
                if (File.Exists(gp)) return cmd;
                if (Directory.Exists(gp)) { root = d.FullName.TrimEnd('\\'); break; }
            }
            string key = Regex.Replace(root, "[^a-zA-Z0-9]", "-");
            if (key.Length > 200) return cmd;
            string main = BaseConfigDir ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            string mem = Path.Combine(main, "projects", key, "memory");
            Directory.CreateDirectory(mem);
            var js = new JavaScriptSerializer();
            var o = js.Deserialize<Dictionary<string, object>>(File.ReadAllText(m.Groups[1].Value, Encoding.UTF8));
            o["autoMemoryDirectory"] = mem.Replace('\\', '/');
            string outDir = Path.Combine(BaseDir, "cache", "acct-settings");
            Directory.CreateDirectory(outDir);
            string name = Path.GetFileNameWithoutExtension(m.Groups[1].Value) + "-" + key.GetHashCode().ToString("x8") + ".json";
            string f = Path.Combine(outDir, name);
            string text = js.Serialize(o);
            if (!File.Exists(f) || File.ReadAllText(f, Encoding.UTF8) != text) File.WriteAllText(f, text, new UTF8Encoding(false));
            return cmd.Substring(0, m.Index) + "--settings '" + f.Replace("'", "''") + "'" + cmd.Substring(m.Index + m.Length);
        } catch { return cmd; }
    }

    static bool SafeId(string id) { return id != null && Regex.IsMatch(id, @"^[A-Za-z0-9-]{1,64}\z"); }
    void LaunchExternal(string dir, string claudeArgs, string title) {
        string cmd = PsCmd(claudeArgs);
        if (launchAccount != null && Directory.Exists(AccountDir(launchAccount))) {
            bool ok; RunAccounts("sync " + launchAccount, out ok);
            // 바깥 창(wt)은 ; 를 명령 구분자로 읽으므로 PowerShell 명령을 통째로 인코딩해 넘긴다.
            string ca = claudeArgs.Length > 0 ? " " + AcctMemoryCmd(claudeArgs, dir) : "";
            string script = "$env:CLAUDE_CONFIG_DIR='" + AccountDir(launchAccount).Replace("'", "''") + "'; " + (AccountLoggedIn(launchAccount) ? "claude" + ca : LoginThen("claude" + ca));
            cmd = "powershell.exe -NoLogo -NoExit -EncodedCommand " + Convert.ToBase64String(Encoding.Unicode.GetBytes(script));
        }
        LaunchExternalCmd((dir ?? "").TrimEnd('\\'), cmd, title);
    }

    // ---------- 클로드 계정 ----------
    // 다른 계정은 %USERPROFILE%\.claude-accounts\<이름> 을 설정 폴더(CLAUDE_CONFIG_DIR)로 쓴다.
    // 세션·메모리·스킬·모드·훅 폴더 연결과 settings.json·CLAUDE.md 맞추기는 accounts.js 가 한다.
    static readonly string BaseConfigDir = Scanner.MainConfigEnv();
    static bool SameAcct(string a, string b) { return string.Equals(a, b, StringComparison.OrdinalIgnoreCase); }
    static string AccountsRoot { get { string e = Environment.GetEnvironmentVariable("CLAUDE_ACCOUNTS_DIR"); return !string.IsNullOrEmpty(e) ? e : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude-accounts"); } }
    static bool SafeAccount(string n) { return n != null && Regex.IsMatch(n, "^[A-Za-z0-9가-힣_-]{1,32}$"); }
    static string AccountDir(string n) { return System.IO.Path.Combine(AccountsRoot, n); }
    static List<string> Accounts() {
        try { return Directory.GetDirectories(AccountsRoot).Select(d => System.IO.Path.GetFileName(d)).Where(SafeAccount).OrderBy(x => x, StringComparer.Ordinal).ToList(); }
        catch { return new List<string>(); }
    }
    static string AccountEmail(string n) {
        string f = n != null ? System.IO.Path.Combine(AccountDir(n), ".claude.json")
            : !string.IsNullOrEmpty(BaseConfigDir) ? System.IO.Path.Combine(BaseConfigDir, ".claude.json")
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude.json");
        try { var m = Regex.Match(File.ReadAllText(f, Encoding.UTF8), "\"emailAddress\"\\s*:\\s*\"([^\"]+)\""); return m.Success ? m.Groups[1].Value : null; } catch { return null; }
    }
    static string AccountFile { get { return System.IO.Path.Combine(BaseDir, "cache", "account.txt"); } }
    static string LoadAccount() {
        // 폴더 이름과 대소문자가 달라도 실제 폴더 이름으로 맞춘다. 로그인 안 된 계정은 새 탭 계정으로 다시 불러오지 않는다(예전 판은 로그인하기 전에 저장했다).
        try { string a = File.ReadAllText(AccountFile, Encoding.UTF8).Trim(); if (!SafeAccount(a)) return null; string real = Accounts().FirstOrDefault(x => SameAcct(x, a)); return real != null && Directory.Exists(AccountDir(real)) && AccountLoggedIn(real) ? real : null; } catch { return null; }
    }
    void SaveAccount() {
        try { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(AccountFile)); File.WriteAllText(AccountFile, launchAccount ?? "", new UTF8Encoding(false)); } catch { }
    }
    static string RunAccounts(string args, out bool ok) {
        ok = false;
        try {
            var psi = new ProcessStartInfo("node", "\"" + System.IO.Path.Combine(BaseDir, "accounts.js") + "\" " + args) { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, StandardErrorEncoding = Encoding.UTF8, WorkingDirectory = BaseDir };
            foreach (var k in new[] { "CLAUDE_LAUNCHER_TAB", "CLAUDE_LAUNCHER_KIND", "CLAUDE_LAUNCHER_PLAN" }) psi.EnvironmentVariables.Remove(k);
            using (var p = Process.Start(psi)) {
                // 출력을 다 읽을 때까지 기다리면 시간 제한이 듣지 않는다. 둘 다 뒤에서 읽고 끝나기를 15초까지 기다린다.
                var err = p.StandardError.ReadToEndAsync();
                var o = p.StandardOutput.ReadToEndAsync();
                if (!p.WaitForExit(15000)) { try { p.Kill(); } catch { } return "시간 초과"; }
                // 자식 프로세스가 출력 핸들을 쥐고 남아도 멈추지 않게 읽기에도 상한을 둔다.
                string s = ((o.Wait(2000) ? o.Result : "") + (err.Wait(2000) ? err.Result : "")).Trim();
                ok = p.ExitCode == 0;
                return s;
            }
        } catch (Exception ex) { return ex.Message; }
    }
    void ShowAccountPicker() {
        if (acctMenu != null && acctMenu.IsOpen) { acctMenu.IsOpen = false; return; }
        if ((DateTime.Now - acctClosedAt).TotalMilliseconds < 400) { acctClosedAt = DateTime.MinValue; return; }
        var cm = new ContextMenu { PlacementTarget = btnAccount, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        cm.Closed += delegate { acctClosedAt = DateTime.Now; if (acctMenu == cm) acctMenu = null; };
        acctMenu = cm;
        var all = new List<string> { null }; all.AddRange(Accounts());
        // 같은 클로드 계정(이메일)으로 로그인한 계정끼리는 바꿔도 한도가 같다(2026-12-13 실제로 기본 계정과 계정2가 같았다). 메뉴에 표시한다.
        var emails = all.ToDictionary(x => x ?? "", x => AccountEmail(x));
        foreach (var a in all) {
            string em = emails[a ?? ""], v = a;
            bool inn = a == null || AccountLoggedIn(a);
            var twin = em == null ? null : all.FirstOrDefault(o => !SameAcct(o, a) && string.Equals(emails[o ?? ""], em, StringComparison.OrdinalIgnoreCase));
            string dup = em != null && all.Any(o => !SameAcct(o, a) && string.Equals(emails[o ?? ""], em, StringComparison.OrdinalIgnoreCase)) ? "  ·  ⚠ " + (twin ?? "기본 계정") + "과 같은 계정(한도 같음)" : "";
            var mi = new MenuItem { Header = (a ?? "기본 계정") + "  ·  " + (inn ? (em ?? "로그인됨") : "로그인 필요 (열면 로그인 창)") + dup, Tag = SameAcct(launchAccount, a) ? "\xE73E" : "" };
            mi.Click += delegate {
                // 로그인 안 된 계정을 고르면 로그인 창부터 띄운다. 새 탭 계정은 로그인을 마친 뒤에 바뀌고, 거절·취소하면 그대로다.
                // 로그인을 건너뛰어도 계정 폴더는 남아 다음에 다시 고를 수 있다.
                if (v != null && !AccountLoggedIn(v)) { OpenLogin(v, true); return; }
                launchAccount = v; SaveAccount(); UpdateChips(); RenderPanel(true);
                status.Text = (v ?? "기본 계정") + "(으)로 새 탭과 '새 세션에서 이어 진행하기'를 엽니다. 이미 열린 탭은 그대로입니다.";
            };
            cm.Items.Add(mi);
        }
        // 지금 보는 클로드 탭을 다른 계정으로 같은 세션째 이어 연다(한도가 찼을 때). 세션 기록은 계정끼리 함께 쓰므로 대화가 그대로 이어진다.
        var cur = activeTab;
        if (cur != null && cur.Kind == null && !cur.Exited && cur.Pty != null) {
            cm.Items.Add(new Separator { Background = B("#22FFFFFF"), Margin = new Thickness(6, 4, 6, 4), Height = 1 });
            var mv = new MenuItem { Header = "지금 탭을 다른 계정으로 이어 열기", Tag = "\xE8AB" };
            foreach (var a in all) {
                if (SameAcct(a, cur.Account) || (a != null && !AccountLoggedIn(a))) continue;
                string v = a; var it = new MenuItem { Header = (a ?? "기본 계정") + "  ·  " + (emails[a ?? ""] ?? "") };
                it.Click += delegate { ReopenInAccount(cur, v); }; mv.Items.Add(it);
            }
            if (mv.Items.Count > 0) cm.Items.Add(mv);
        }
        cm.Items.Add(new Separator { Background = B("#22FFFFFF"), Margin = new Thickness(6, 4, 6, 4), Height = 1 });
        var add = new MenuItem { Header = Accounts().Any(a => !AccountLoggedIn(a)) ? "계정 추가 (로그인 안 된 계정으로 로그인 창)" : "계정 추가 (바로 로그인 창)", Tag = "\xE710" };
        add.Click += delegate { AddAccount(); };
        cm.Items.Add(add);
        var others = Accounts();
        if (others.Count > 0) {
            var relog = new MenuItem { Header = "다시 로그인", Tag = "\xE72E" };
            var del = new MenuItem { Header = "계정 삭제", Tag = "\xE74D" };
            foreach (var a in others) {
                string v = a;
                var r1 = new MenuItem { Header = a }; r1.Click += delegate { OpenLogin(v, false); }; relog.Items.Add(r1);
                var d1 = new MenuItem { Header = a }; d1.Click += delegate { DeleteAccount(v); }; del.Items.Add(d1);
            }
            cm.Items.Add(relog); cm.Items.Add(del);
        }
        cm.IsOpen = true;
    }
    void ReopenInAccount(TermTab t, string acct) {
        if (!tabs.Contains(t) || t.Exited || t.Pty == null) { status.Text = "끝난 세션은 옮길 수 없습니다."; return; }
        if (DialogOpen(t) || TabBusy(t)) { status.Text = "작업이 끝난 뒤에 계정을 옮겨 주세요."; return; }
        string sid = Str(t.St, "session_id") ?? t.SessionId;
        if (!SafeId(sid)) { status.Text = "세션 ID를 아직 몰라 옮길 수 없습니다. Claude가 한 번 답한 뒤 다시 해 주세요."; return; }
        string em = AccountEmail(acct), emNow = AccountEmail(t.Account);
        string same = em != null && string.Equals(em, emNow, StringComparison.OrdinalIgnoreCase) ? "\n\n주의: 두 계정이 같은 클로드 계정(" + em + ")이라 한도가 그대로입니다." : "";
        var ans = AutoYes ? MessageBoxResult.Yes : MessageBox.Show(w, "이 탭을 닫고 같은 세션을 '" + (acct ?? "기본 계정") + "' 계정으로 다시 엽니다.\n대화는 그대로 이어집니다(첫 답은 캐시를 새로 만들어 토큰이 조금 더 듭니다)." + same + "\n\n옮길까요?", "Claude 런처", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ans != MessageBoxResult.Yes || !tabs.Contains(t)) return;
        string model = Str(t.St, "model", "id") ?? launchModelOf(t), effort = Str(t.St, "effort", "level");
        string dir = t.Dir, title = t.Title, adv = t.Advisor;
        CloseTab(t);
        OpenTab(title, dir, PsCmd(InnerArgs(sid, null, model, effort, adv)), sid, null, null, acct);
        status.Text = "'" + (acct ?? "기본 계정") + "' 계정으로 세션을 이어 열었습니다 · " + title;
        Log("reopen in account " + (acct ?? "기본") + " " + sid);
    }
    void AddAccount() {
        var have = Accounts();
        // 전에 만들고 로그인을 마치지 않은 계정이 있으면 새로 만들지 않고 그 계정으로 다시 로그인한다.
        string idle = have.FirstOrDefault(a => !AccountLoggedIn(a));
        if (idle != null) { OpenLogin(idle, true); return; }
        int n = 2; while (have.Contains("계정" + n)) n++;
        string name = "계정" + n;
        bool ok; string msg = RunAccounts("add " + name, out ok);
        if (!ok) { MessageBox.Show(w, "계정 폴더를 만들지 못했습니다.\n" + msg, "Claude 런처", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        OpenLogin(name, true);
    }
    // 그 계정으로 로그인 창(claude auth login)을 띄우고, 로그인을 마치면 같은 탭에서 claude가 이어서 열린다.
    // switchTo면 로그인을 마친 그때 새 탭 계정을 이 계정으로 바꾼다. 거절·취소하면 탭을 닫고 계정은 그대로 둔다(CheckLogins).
    void OpenLogin(string name, bool switchTo) {
        var t0 = launchAccount; launchAccount = name;
        int n = tabs.Count;
        OpenTab(name + " · 로그인", Scanner.Root, PsPrefix + LoginThen("claude " + InnerArgs(null, null)), null);
        launchAccount = t0;
        if (tabs.Count == n) return;
        var nt = tabs[tabs.Count - 1]; nt.Account = name; nt.LoginFor = name; nt.LoginSwitch = switchTo;
        UpdateChips();
        status.Text = name + (switchTo ? ": 브라우저에서 로그인을 마치면 새 탭부터 이 계정으로 엽니다." : ": 브라우저에서 다시 로그인하세요.") + " 그만두려면 이 탭을 닫거나 Ctrl+C를 누르세요.";
    }
    // 로그인 탭 지켜보기: 자격 정보가 생기면 로그인을 마친 것이고, 그 전에 탭이 끝나면 거절·취소한 것이다.
    void CheckLogins() {
        foreach (var t in tabs.Where(x => x.LoginFor != null).ToList()) {
            if (AccountLoggedIn(t.LoginFor)) LoginDone(t);
            else if (t.Exited) LoginGaveUp(t, true);
        }
    }
    void LoginDone(TermTab t) {
        string a = t.LoginFor; t.LoginFor = null;
        if (t.LoginSwitch && launchAccount != a) { launchAccount = a; SaveAccount(); status.Text = a + " 로그인을 마쳤습니다. 새 탭부터 이 계정으로 엽니다."; }
        UpdateChips();
    }
    void LoginGaveUp(TermTab t, bool closeTab) {
        string a = t.LoginFor; t.LoginFor = null;
        // 새 탭 계정의 로그인이 풀려 있었으면 기본 계정으로 돌린다. 쓸 수 없는 계정으로 새 탭을 계속 열지 않게.
        bool was = launchAccount == a;
        if (was) { launchAccount = null; SaveAccount(); }
        status.Text = was ? a + " 로그인이 풀려 있는데 다시 로그인하지 않아, 새 탭은 기본 계정으로 엽니다."
            : a + " 로그인을 하지 않아 계정을 바꾸지 않았습니다. 새 탭은 " + (launchAccount ?? "기본 계정") + "(으)로 엽니다.";
        if (closeTab && tabs.Contains(t)) CloseTab(t);
        UpdateChips();
    }
    // 로그인 정보(.credentials.json 의 claudeAiOauth)가 있으면 로그인된 계정이다.
    static bool AccountLoggedIn(string n) {
        try { string f = System.IO.Path.Combine(AccountDir(n), ".credentials.json"); return File.Exists(f) && Regex.IsMatch(File.ReadAllText(f, Encoding.UTF8), "\"claudeAiOauth\"\\s*:\\s*\\{[^}]*\"accessToken\""); } catch { return false; }
    }
    void DeleteAccount(string name) {
        if (tabs.Any(x => SameAcct(x.Account, name) && !x.Exited)) { MessageBox.Show(w, name + " 계정으로 열린 탭이 있습니다. 그 탭을 닫은 뒤 지우세요.", "Claude 런처", MessageBoxButton.OK, MessageBoxImage.Information); return; }
        if (MessageBox.Show(w, name + " 계정을 지울까요?\n로그인 정보와 이 계정의 입력 기록만 지웁니다. 세션·메모리·세팅은 함께 쓰는 원본이라 남습니다.", "Claude 런처", MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        bool ok; string msg = RunAccounts("remove " + name, out ok);
        if (!ok) { MessageBox.Show(w, "지우지 못했습니다.\n" + msg, "Claude 런처", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (SameAcct(launchAccount, name)) { launchAccount = null; SaveAccount(); }
        UpdateChips(); RenderPanel(true); status.Text = name + " 계정을 지웠습니다.";
    }
    void LaunchExternalCmd(string dir, string cmd, string title) {
        if (!Directory.Exists(dir)) return;
        // wt는 ; 를 명령 구분자로 쓰고, cmd는 & | 등을 명령으로 읽는다. 그런 글자가 든 폴더는 바깥 창으로 열지 않는다.
        if (Regex.IsMatch(dir, "[\";&|^<>%]")) { status.Text = "폴더 이름에 특수 문자가 있어 바깥 창으로 열지 않습니다. 내장 터미널로 여세요."; return; }
        string t = Regex.Replace(title ?? "Claude", "[\";&|^<>%]", " ");
        if (t.Length > 40) t = t.Substring(0, 40) + "…";
        Environment.SetEnvironmentVariable("CLAUDE_LAUNCHER", null);
        // 마지막으로 연 탭의 표시가 바깥 창으로 새면, 거기서 돈 agy 훅이 그 탭의 상태 파일을 덮어쓴다(감사 6번).
        foreach (var k in new[] { "CLAUDE_LAUNCHER_TAB", "CLAUDE_LAUNCHER_KIND", "CLAUDE_LAUNCHER_PLAN" }) Environment.SetEnvironmentVariable(k, null);
        try { Process.Start(new ProcessStartInfo("wt.exe", "-w ClaudeLauncher new-tab --title \"" + t + "\" -d \"" + dir + "\" " + cmd) { UseShellExecute = true }); }
        catch { try { Process.Start(new ProcessStartInfo("cmd.exe", "/c start \"\" " + cmd) { UseShellExecute = true, WorkingDirectory = dir }); } catch { } }
        finally { Environment.SetEnvironmentVariable("CLAUDE_LAUNCHER", "1"); }
    }


    // ---------- 화면 배치 ----------
    void Layout() {
        bool term = activeTab != null;
        // 왼쪽 프로젝트 영역은 늘 보인다. 터미널을 쓰다가도 다른 프로젝트·세션으로 바로 옮겨 갈 수 있다.
        colProj.Width = new GridLength(270); colGap1.Width = new GridLength(18);
        projCard.Visibility = Visibility.Visible;
        bool showPanel = term && panelOn;
        colPanel.Width = new GridLength(showPanel ? 330 : 0); colGap2.Width = new GridLength(showPanel ? 18 : 0);
        panel.Visibility = showPanel ? Visibility.Visible : Visibility.Collapsed;
        btnPanel.Content = panelOn ? "\xE89F" : "\xE8A0";
        actions.Visibility = term ? Visibility.Collapsed : Visibility.Visible;
        UpdateChips(); RenderPanel(true);
    }

    // ---------- 모델·추론 수준 ----------
    static string Family(string id) { var m = Regex.Match(id ?? "", "opus|sonnet|haiku|fable", RegexOptions.IgnoreCase); return m.Success ? m.Value.ToLowerInvariant() : null; }
    static string ShortModel(string id, string name) {
        var m = Regex.Match(id ?? "", @"claude-([a-z]+)-(\d+)-(\d+)");
        if (m.Success) return char.ToUpper(m.Groups[1].Value[0]) + m.Groups[1].Value.Substring(1) + " " + m.Groups[2].Value + "." + m.Groups[3].Value;
        var f = Family(id); if (f != null) { var row = MODELS.FirstOrDefault(x => x[0] == f); if (row != null) return row[1]; }
        var gf = id != null && id.StartsWith("gemini-") ? GemFamilyOf(id) : null; if (gf != null) return gf[1];
        var g = Regex.Match(id ?? "", @"^gemini-([\d.]+)-([a-z]+)");
        if (g.Success) return "Gemini " + g.Groups[1].Value + " " + char.ToUpper(g.Groups[2].Value[0]) + g.Groups[2].Value.Substring(1);
        return name ?? id ?? "?";
    }
    static Brush ModelBrush(string id) {
        switch (Family(id)) {
            case "opus": return B("#D2A8FF"); case "sonnet": return B("#79C0FF");
            case "haiku": return B("#7EE0B0"); case "fable": return B("#FFB37A");
        }
        if (id != null && id.IndexOf("gemini", StringComparison.OrdinalIgnoreCase) >= 0) return B("#8AB4F8");
        return (Brush)R("Ink");
    }
    static string EffortName(string lv) { var row = EFFORTS.FirstOrDefault(x => x[0] == lv); return row != null ? row[1] : lv; }

    void UpdateChips() {
        var t = activeTab;
        string modelKey, modelText, effText, effLv;
        if (t == null) {
            modelKey = launchModel;
            modelText = launchModel == null ? "기본 모델" : ShortModel(launchModel, null);
            effText = launchEffort == null ? "기본 수준" : EffortName(launchEffort); effLv = launchEffort;

        } else {
            string id = Str(t.St, "model", "id"), name = Str(t.St, "model", "display_name"), eff = Str(t.St, "effort", "level");
            bool fresh = (DateTime.Now - t.PendAt).TotalSeconds < 30;
            // 제미나이 탭은 훅이 다음 차례에야 모델을 알려 준다. 그 소식(_at)이 바꾼 때보다 새로 올 때까지 고른 값을 보인다(최대 2시간).
            if (t.Kind != null) {
                double at = Num(t.St, "_at") ?? 0, pend = (t.PendAt.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
                fresh = at < pend + 1000 && (DateTime.Now - t.PendAt).TotalHours < 2;
                if (fresh && t.PendModel != null) { id = t.PendModel; name = null; if (t.PendEffort == null) eff = GemEffortOf(t.PendModel); }
            }
            if (fresh && t.PendModel != null && Family(id) != t.PendModel) id = t.PendModel;
            if (fresh && t.PendEffort != null && eff != t.PendEffort) eff = t.PendEffort;
            if (id == null) id = launchModelOf(t);
            modelKey = id;
            modelText = id == null ? "모델 확인 중" : ShortModel(id, name);
            effText = eff == null ? (t.Kind != null && id != null && GemLv(GemFamilyOf(id)).Length == 0 && GemFamilyOf(id) != null ? "수준 조정 없음" : "수준 확인 중") : EffortName(eff); effLv = eff;

        }
        if (txtAccount != null) {
            // 계정 칩은 '새로 여는 탭(이어 진행 포함)의 계정'이다. 지금 보는 클로드 탭이 다른 계정이면 둘 다 보인다. 로그인을 기다리는 탭이면 그것도 붙인다.
            bool own = t != null && t.Kind == null;
            string tabAcc = own ? t.Account : launchAccount;
            txtAccount.Text = (SameAcct(tabAcc, launchAccount) ? (launchAccount ?? "기본 계정") : "이 탭 " + (tabAcc ?? "기본 계정") + " · 새 탭 " + (launchAccount ?? "기본 계정")) + (own && t.LoginFor != null ? " · 로그인 중" : "");
        }
        txtModel.Text = "◆ " + modelText;
        txtModel.Foreground = ModelBrush(modelKey);
        bool ultra = t == null ? launchUltra : (t.Ultra || t.UltraPending);
        txtEffort.Inlines.Clear();
        txtEffort.Inlines.Add(new Run(effText) { Foreground = EffortHex(effLv) == null ? txtEffort.Foreground : EffortBrush(effLv), FontWeight = FontWeights.Bold });
        if (ultra) { txtEffort.Inlines.Add(new Run("  ")); txtEffort.Inlines.Add(new Run("Ultracode") { Foreground = Rainbow(false), FontWeight = FontWeights.SemiBold }); }
        // 어드바이저: 켜져 있으면 모델 색으로 '◇Fable'처럼 덧붙인다. 꺼져 있으면 아무것도 붙이지 않는다.
        if (t == null || t.Kind == null) {
            string adv = EffectiveAdvisor(t);
            if (adv != null && adv != "off") { txtEffort.Inlines.Add(new Run("  ")); txtEffort.Inlines.Add(new Run("◇" + AdvisorName(adv)) { Foreground = ModelBrush(adv), FontWeight = FontWeights.SemiBold }); }
        }
        UpdateUltraVisual();
    }
    string launchModelOf(TermTab t) { var m = Regex.Match(t.Cmd ?? "", @"--model ([\w.-]+)"); return m.Success ? m.Groups[1].Value : null; }

    void ShowPicker(Button anchor, bool isModel) {
        // 열린 메뉴를 다시 누르면 닫는다. 메뉴 밖을 누르면 메뉴가 먼저 닫히므로, 방금 같은 메뉴가 닫혔으면 다시 열지 않는다.
        if (picker != null && picker.IsOpen) { bool same = pickerIsModel == isModel; picker.IsOpen = false; if (same) return; }
        if (pickerIsModel == isModel && (DateTime.Now - pickerClosedAt).TotalMilliseconds < 400) { pickerClosedAt = DateTime.MinValue; return; }
        // 제미나이 탭: 실행 중인 agy에 '/model <이름>'·'/effort <수준>'을 보내 이 탭을 바꾼다(agy 1.5.30, 2026-12-13 확인). 새 탭 값은 제미나이 버튼 오른쪽 클릭에서 고른다.
        if (activeTab != null && activeTab.Kind != null) {
            var gm = ShowGemTabMenu(anchor, isModel, activeTab);
            if (gm == null) return;
            gm.Closed += delegate { pickerClosedAt = DateTime.Now; if (picker == gm) picker = null; };
            picker = gm; pickerIsModel = isModel;
            return;
        }
        var cm = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        cm.Closed += delegate { pickerClosedAt = DateTime.Now; if (picker == cm) picker = null; };
        picker = cm; pickerIsModel = isModel;
        var t = activeTab;
        string cur;
        if (t == null) cur = isModel ? launchModel : launchEffort;
        else cur = isModel ? Family(Str(t.St, "model", "id")) : Str(t.St, "effort", "level");
        if (t == null) {
            var d = new MenuItem { Header = isModel ? "기본값 (설정을 따름)" : "기본값 (설정을 따름)", Tag = cur == null ? "\xE73E" : "" };
            d.Click += delegate { Choose(isModel, null); };
            cm.Items.Add(d);
        } else if (t.Exited || t.Pty == null) { status.Text = "끝난 세션은 바꿀 수 없습니다."; return; }
        foreach (var row in isModel ? MODELS : EFFORTS) {
            string v = row[0];
            var mi = new MenuItem { Header = row[1], Tag = cur == v ? "\xE73E" : "" };
            mi.Click += delegate { Choose(isModel, v); };
            cm.Items.Add(mi);
        }
        if (!isModel) {
            bool on = t == null ? launchUltra : t.Ultra;
            cm.Items.Add(new Separator { Background = B("#22FFFFFF"), Margin = new Thickness(6, 4, 6, 4), Height = 1 });
            var uh = new TextBlock();
            uh.Inlines.Add(new Run("Ultracode") { Foreground = Rainbow(false), FontWeight = FontWeights.SemiBold });
            uh.Inlines.Add(new Run(on ? " 끄기" : " 켜기"));
            var u = new MenuItem { Header = uh, Tag = on ? "\xE73E" : "\xE945" };
            u.Click += delegate { ToggleUltra(); };
            cm.Items.Add(u);
            // 어드바이저: 이 세션만 Fable·Opus를 붙이거나 끈다.
            cm.Items.Add(new Separator { Background = B("#22FFFFFF"), Margin = new Thickness(6, 4, 6, 4), Height = 1 });
            cm.Items.Add(new MenuItem { Header = "어드바이저 (더 강한 모델에게 묻기)", IsEnabled = false, Tag = "" });
            string curAdv = t == null ? launchAdvisor : EffectiveAdvisor(t);
            var advRows = new List<string[]>();
            if (t == null) advRows.Add(new[] { null, "기본값 (설정: " + AdvisorName(SettingsAdvisor(launchAccount) ?? "off") + ")" });
            advRows.Add(new[] { "fable", "Fable 5.2" }); advRows.Add(new[] { "opus", "Opus 5.5" }); advRows.Add(new[] { "off", "끄기" });
            foreach (var row in advRows) {
                string av = row[0];
                var ai = new MenuItem { Header = row[1], Tag = curAdv == av ? "\xE73E" : "", Foreground = av == null || av == "off" ? (Brush)R("Ink") : ModelBrush(av) };
                ai.Click += delegate { ChooseAdvisor(av); };
                cm.Items.Add(ai);
            }
        }
        cm.IsOpen = true;
    }

    void Choose(bool isModel, string v) {
        var t = activeTab;
        if (t == null) {
            if (isModel) launchModel = v; else launchEffort = v;
            UpdateChips(); return;
        }
        if (t.Pty == null || t.Exited || v == null) return;
        if (DialogOpen(t)) return;
        // 글자와 Enter를 나눠 보낸다. 한 번에 보내면 붙여넣기로 여겨 Enter가 줄바꿈이 될 수 있다.
        TypeLine(t, (isModel ? "/model " : "/effort ") + v);
        if (isModel) t.PendModel = v; else t.PendEffort = v;
        t.PendAt = DateTime.Now;
        status.Text = (isModel ? "모델을 " + ShortModel(v, v) : "추론 수준을 " + EffortName(v)) + "(으)로 바꾸는 중";
        UpdateChips();
        if (web != null) { web.Focus(); Post(new { t = "focus" }); }
    }

    // ---------- 상태 읽기 ----------
    static string StatusPath(string name) { return System.IO.Path.Combine(BaseDir, "status", name); }
    void DeleteStatus(TermTab t) {
        if (t.Key == null) return;
        try { File.Delete(StatusPath(t.Key + ".json")); } catch { }
        try { File.Delete(StatusPath(t.Key + "-pane.json")); } catch { }
        try { File.Delete(StatusPath(t.Key + "-ultra")); } catch { }
        try { File.Delete(StatusPath(t.Key + "-busy")); } catch { }
        try { File.Delete(StatusPath(t.Key + "-wait")); } catch { }
        try { File.Delete(StatusPath(t.Key + "-ask")); } catch { }
        try { File.Delete(StatusPath(t.Key + "-gem-agents.json")); } catch { }
    }
    Dictionary<string, object> ReadJson(string path, ref DateTime stamp, Dictionary<string, object> old) {
        try {
            if (!File.Exists(path)) return old;
            var m = File.GetLastWriteTimeUtc(path);
            if (m == stamp && old != null) return old;
            string text;
            using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8)) text = sr.ReadToEnd();
            var d = json.DeserializeObject(text) as Dictionary<string, object>;
            if (d == null) return old;
            stamp = m; return d;
        } catch { return old; }
    }
    // 1초 타이머: 안에서 예외가 나도 다음 틱을 막지 않고 crash.txt 에만 남긴다(감사 5번: 같은 오류 창이 초마다 쌓이던 문제).
    void Tick() {
        try { TickCore(); }
        catch (Exception ex) {
            // 같은 예외는 처음 한 번만 남긴다(매초 쌓여 파일이 커지지 않게, 회귀 검수 6번).
            string key = ex.GetType().Name + "|" + ex.Message + "|" + (ex.StackTrace ?? "").Split('\n').FirstOrDefault();
            if (tickErrors.Add(key) && tickErrors.Count < 50) { Log("tick: " + ex); try { File.AppendAllText(System.IO.Path.Combine(BaseDir, "cache", "crash.txt"), DateTime.Now.ToString("s") + " tick " + ex + "\n"); } catch { } }
        }
    }
    readonly HashSet<string> tickErrors = new HashSet<string>();
    void TickCore() {
        CheckHandoffs();
        try { CheckLogins(); } catch (Exception ex) { Log("logins: " + ex.Message); }
        try { OpenRequests(); } catch (Exception ex) { Log("open req: " + ex.Message); }
        try { DeliverMail(); } catch (Exception ex) { Log("mail: " + ex.Message); }
        try { WriteTabsFile(false); } catch (Exception ex) { Log("tabs file: " + ex.Message); }
        try { UpdateStates(); RefreshTreeTabs(); } catch (Exception ex) { Log("states: " + ex.Message); }
        var t = activeTab;
        if (w.WindowState == WindowState.Minimized) return;
        if (t == null || t.Key == null) { RenderPanel(); return; }
        t.St = ReadJson(StatusPath(t.Key + ".json"), ref t.StM, t.St);
        t.Pane = ReadJson(StatusPath(t.Key + "-pane.json"), ref t.PaneM, t.Pane);
        t.GemAg = ReadJson(StatusPath(t.Key + "-gem-agents.json"), ref t.GemAgM, t.GemAg);
        RefreshGemQuota();
        // 울트라코드로 시작을 골랐으면 Claude가 처음 응답 준비를 마친 뒤(첫 상태 정보가 온 뒤) 켠다.
        if (t.UltraPending && t.St != null && t.Pty != null && !t.Exited && !TabAsking(t)) { t.UltraPending = false; t.Ultra = true; t.UltraSetAt = DateTime.Now; TypeLine(t, "/effort ultracode"); RememberUltra(t); }
        // 사용자가 직접 /effort ultracode 를 쳐도 모드가 알려 준다. 버튼으로 바꾼 직후 몇 초는 모드가 따라올 때까지 기다린다.
        foreach (var tt in tabs) ScanUltra(tt);
        UpdateChips();
        RenderPanel();
    }

    static object Get(object d, params string[] path) {
        object cur = d;
        foreach (var k in path) { var dict = cur as Dictionary<string, object>; if (dict == null || !dict.TryGetValue(k, out cur)) return null; }
        return cur;
    }
    static string Str(object d, params string[] path) { var v = Get(d, path); return v == null ? null : Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture); }
    static double? Num(object d, params string[] path) {
        var v = Get(d, path);
        if (v == null || v is string || v is bool) return null;
        try { return Convert.ToDouble(v, System.Globalization.CultureInfo.InvariantCulture); } catch { return null; }
    }
    static string KTok(double n) { return n >= 1e6 ? (n / 1e6).ToString("0.0") + "M" : n >= 1e3 ? Math.Round(n / 1e3) + "k" : ((long)n).ToString(); }
    static string Dur(double ms) {
        long s = (long)Math.Max(0, ms / 1000);
        if (s < 60) return s + "초";
        if (s < 3600) return (s / 60) + "분 " + (s % 60).ToString("00") + "초";
        return (s / 3600) + "시간 " + ((s % 3600) / 60) + "분";
    }
    static DateTime FromEpoch(double sec) { return new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(sec).ToLocalTime(); }
    static double NowMs() { return (DateTime.UtcNow - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds; }


    // ---------- 플랜 칸 고양이 ----------
    Image catImg; TextBlock catText; BitmapSource[] catWork, catRest; DispatcherTimer catTimer; int catFrame, catPoll = 99, catSlow; bool catBusy, catShown;
    bool showEnded, catMain; int catAgents; TermTab catTab; readonly Dictionary<TermTab, bool> catWas = new Dictionary<TermTab, bool>(); readonly Dictionary<TermTab, DateTime> catIdleAt = new Dictionary<TermTab, DateTime>(); readonly Dictionary<TermTab, DateTime> catWorkAt = new Dictionary<TermTab, DateTime>(); Border catScene; int catHold; static readonly int[] WORK_HOLD = { 1, 1, 1, 1 };
    void InitCat() {
        catImg = F<Image>("CatImg"); catText = F<TextBlock>("CatText"); catScene = F<Border>("CatScene");
        if (catImg == null) return;
        catWork = CatArt.Work(); catRest = CatArt.Rest();
        catImg.Source = catRest[0];
        SetCatBg(false);
        catTimer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(170) };
        catTimer.Tick += delegate { CatTick(); };
        catTimer.Start();
    }
    void SetCatBg(bool busy) {
        if (catScene == null) return;
        catScene.Background = new ImageBrush(CatArt.Background(busy)) { Stretch = Stretch.UniformToFill, AlignmentX = busy ? AlignmentX.Left : AlignmentX.Right, AlignmentY = AlignmentY.Bottom };
    }
    // 훅이 남긴 표시(Claude가 입력을 받으면 생기고, 답을 마치면 지워짐)가 있고 터미널 출력이 30초 안에 있었으면 작업 중.
    int CatAgentCount(TermTab t) {
        if (t == null) return 0;
        return AgentsOf(t).Count(x => { var st = Str(x, "status"); return st == "running" || st == "pending"; });
    }
    // 일을 시작한 시각: 메인 Claude가 입력을 받은 때와 지금 일하는 에이전트가 시작한 때 중 이른 쪽.
    DateTime WorkStart(TermTab t) {
        var st = DateTime.UtcNow;
        try { if (File.Exists(StatusPath(t.Key + "-busy"))) { var f = File.GetLastWriteTimeUtc(StatusPath(t.Key + "-busy")); if (f.Year > 2000 && f < st) st = f; } } catch { }
        foreach (var x in AgentsOf(t)) {
                var s = Str(x, "status"); if (s != "running" && s != "pending") continue;
                double? ms = Num(x, "startedAt"); if (ms == null) continue;
                var at = DateTimeOffset.FromUnixTimeMilliseconds((long)ms.Value).UtcDateTime; if (at.Year > 2000 && at < st) st = at;
            }
        return st;
    }
    bool TabBusy(TermTab t) {
        if (t != null && t.FakeBusy) return true;
        if (t == null || t.Exited || t.Pty == null || t.Key == null) return false;
        // 제미나이 탭인데 훅 소식(상태 파일)이 아직 없으면, 터미널 출력이 이어지는지로 판단한다.
        if (t.Kind != null && t.St == null) return (DateTime.UtcNow - t.LastOut).TotalSeconds < 3;
        if ((DateTime.UtcNow - t.LastOut).TotalSeconds > 30) return false;
        try { return File.Exists(StatusPath(t.Key + "-busy")); } catch { return false; }
    }
    static string Took(TimeSpan d) {
        if (d.TotalSeconds < 60) return Math.Max(1, (int)d.TotalSeconds) + "초";
        if (d.TotalMinutes < 60) return (int)d.TotalMinutes + "분 " + d.Seconds + "초";
        return (int)d.TotalHours + "시간 " + d.Minutes + "분";
    }
    // 말풍선: 작업 중이면 몇 분째 캐는지, 쉬면 몇 분째 쉬는지.
    void CatSay() {
        if (catBusy) {
            // 메인이 답을 마치고 에이전트만 일해도 처음 일을 시작한 때부터 잰 전체 시간을 보인다.
            DateTime st;
            string total = activeTab != null && catWorkAt.TryGetValue(activeTab, out st) ? "총 " + Took(DateTime.UtcNow - st) + "째" : null;
            if (!catMain && catAgents > 0) catText.Text = "에이전트 " + catAgents + "명 작업 중" + (total != null ? " · " + total : "");
            else catText.Text = total != null ? "영차! " + total + " 작업 중" : "영차! 열심히 작업 중";
        } else {
            DateTime since;
            if (activeTab == null || !catIdleAt.TryGetValue(activeTab, out since)) since = activeTab != null && activeTab.LastOut.Year > 2000 ? activeTab.LastOut : DateTime.MinValue;
            if (since == DateTime.MinValue) { catText.Text = "쿨… 쉬는 중"; return; }
            var d = DateTime.UtcNow - since;
            catText.Text = d.TotalSeconds < 60 ? "다 했다! 이제 쉬는 중" : "쿨… " + (d.TotalMinutes < 60 ? (int)d.TotalMinutes + "분" : (int)d.TotalHours + "시간 " + d.Minutes + "분") + "째 낮잠 중";
        }
    }
    void CatTick() {
        if (panel == null || panel.Visibility != Visibility.Visible) return;
        // 다른 세션을 누르면 바로 그 세션 상태로 다시 그린다.
        if (activeTab != catTab) { catTab = activeTab; catPoll = 5; catShown = false; }
        if (++catPoll >= 5) {
            catPoll = 0;
            // 쉬기 시작한 시각은 세션마다 따로 기억한다(보이지 않는 세션도 함께 살핀다).
            foreach (var k in catWas.Keys.Where(k => !tabs.Contains(k)).ToList()) { catWas.Remove(k); catIdleAt.Remove(k); catWorkAt.Remove(k); }
            foreach (var t in tabs) {
                bool tb = TabBusy(t) || CatAgentCount(t) > 0; bool was;
                if (catWas.TryGetValue(t, out was) && was && !tb) catIdleAt[t] = DateTime.UtcNow;
                if (tb) { catIdleAt.Remove(t); if (!catWorkAt.ContainsKey(t)) catWorkAt[t] = WorkStart(t); } else catWorkAt.Remove(t);
                catWas[t] = tb;
            }
            bool mainBusy = TabBusy(activeTab);
            // 메인 Claude가 답을 마쳐도 에이전트가 일하고 있으면 작업 장면을 그대로 두고 말풍선만 바꾼다.
            catAgents = CatAgentCount(activeTab);
            catMain = mainBusy;
            bool b = mainBusy || catAgents > 0;
            if (b != catBusy || !catShown) {
                catBusy = b; catShown = true; catFrame = -1; catSlow = 0;
                SetCatBg(b);
                catImg.ToolTip = b ? "Claude가 일하고 있습니다" : "Claude가 답을 마치고 쉬고 있습니다";
            }
            CatSay();
        }
        if (!catBusy && (catSlow++ % 4) != 0) return;
        // 곡괭이질 장면은 고르게 170ms마다 넘긴다(장면별로 머무는 시간을 바꾸면 뚝뚝 끊겨 보였다).
        if (catBusy && catFrame >= 0 && ++catHold < WORK_HOLD[catFrame % WORK_HOLD.Length]) return;
        catHold = 0;
        var a = catBusy ? catWork : catRest;
        catFrame = (catFrame + 1) % a.Length; catImg.Source = a[catFrame];
    }

    // ---------- 오른쪽 대시보드 ----------
    TextBlock T(string text, double size, Brush fg, bool bold = false) {
        return new TextBlock { Text = text, FontSize = size, Foreground = fg, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal, TextTrimming = TextTrimming.CharacterEllipsis, VerticalAlignment = VerticalAlignment.Center };
    }
    FrameworkElement Section(string title, string note, bool first = false) {
        var g = new Grid { Margin = new Thickness(0, first ? 0 : 22, 0, 12) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        g.ColumnDefinitions.Add(new ColumnDefinition());
        g.Children.Add(T(title, 13, (Brush)R("Ink"), true));
        if (note != null) { var n = T(note, 11.5, (Brush)R("Faint")); n.HorizontalAlignment = HorizontalAlignment.Right; Grid.SetColumn(n, 1); g.Children.Add(n); }
        panelBody.Children.Add(g);
        return g;
    }
    static Brush Level(double p, Brush normal) { return p >= 90 ? B("#E08A7C") : p >= 70 ? B("#DDB06A") : normal; }
    FrameworkElement Bar(double? pct, Brush color, double height = 5) {
        var g = new Grid { Height = height, Margin = new Thickness(0, 6, 0, 0) };
        double p = Math.Max(0, Math.Min(100, pct ?? 0));
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(p, GridUnitType.Star) });
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(100 - p, GridUnitType.Star) });
        var bg = new Border { CornerRadius = new CornerRadius(height / 2), Background = B("#1CFFFFFF") }; Grid.SetColumnSpan(bg, 2); g.Children.Add(bg);
        if (p > 0) g.Children.Add(new Border { CornerRadius = new CornerRadius(height / 2), Background = color });
        return g;
    }
    void Meter(string label, double? pct, string tail, Brush color, bool stale = false) {
        var box = new StackPanel { Margin = new Thickness(0, 0, 0, 12), Opacity = stale ? 0.6 : 1 };
        var top = new Grid();
        top.ColumnDefinitions.Add(new ColumnDefinition()); top.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        top.Children.Add(T(label, 12, (Brush)R("Dim")));
        var pt = T(pct == null ? "—" : Math.Round(pct.Value) + "%", 12.5, pct == null ? (Brush)R("Faint") : Level(pct.Value, (Brush)R("Ink")), true);
        Grid.SetColumn(pt, 1); top.Children.Add(pt);
        box.Children.Add(top);
        box.Children.Add(Bar(pct, pct == null ? B("#00FFFFFF") : Level(pct.Value, color)));
        if (!string.IsNullOrEmpty(tail)) { var tl = T(tail, 11, (Brush)R("Faint")); tl.Margin = new Thickness(0, 5, 0, 0); box.Children.Add(tl); }
        panelBody.Children.Add(box);
    }

    Dictionary<string, object> cachedLimits; DateTime limitsStamp; string limitsPath;
    void RenderPanel() { RenderPanel(false); }
    void RenderPanel(bool force) {
        if (panelBody == null) return;
        var at = activeTab;
        bool live = at != null && AgentsOf(at).Any(a => Str(a, "status") == "running" || Str(a, "status") == "pending");
        string sig = (at == null ? "-" : at.Key + "|" + at.StM.Ticks + "|" + at.PaneM.Ticks + "|" + at.HandoffWaiting + "" + at.Exited + (at.St != null)) + "|" + (live ? DateTime.Now.ToString("HHmmss") : DateTime.Now.ToString("HHmm")) + "|" + limitsStamp.Ticks + "|" + panel.Visibility + "|" + PlanStamp(at) + "|" + launchAccount + "|" + (at == null ? "" : at.Account + (at.LoginFor != null));
        if (!force && sig == lastSig) return;
        lastSig = sig;
        RenderFooter(at); FitFooter();
        if (panel.Visibility == Visibility.Visible) RenderBody(at);
    }

    // ---------- 하단: 사용량 ----------
    // 하단 칸 하나: 이름 · 게이지 · 수치 · 덧붙임. 창이 좁으면(footDense) 짧은 영문 이름, 짧은 게이지, 덧붙임 생략.
    FrameworkElement Mini(string label, string shortLabel, double? pct, string tail, Brush color, bool stale = false, bool higherIsGood = false, string valueText = null) {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center, Opacity = stale ? 0.6 : 1 };
        sp.Children.Add(T(footDense > 0 ? shortLabel : label, 12, (Brush)R("Dim")));
        Brush fill = pct == null ? B("#00FFFFFF") : higherIsGood ? (pct.Value < 50 ? B("#E08A7C") : pct.Value < 80 ? B("#DDB06A") : color) : Level(pct.Value, color);
        var bar = Bar(pct, fill, 4);
        bar.Width = footDense == 0 ? 54 : footDense == 1 ? 36 : 24; bar.Margin = new Thickness(footDense == 2 ? 5 : 8, 0, footDense == 2 ? 5 : 8, 0); bar.VerticalAlignment = VerticalAlignment.Center;
        sp.Children.Add(bar);
        Brush vb = pct == null ? (Brush)R("Faint") : higherIsGood ? (Brush)R("Ink") : Level(pct.Value, (Brush)R("Ink"));
        sp.Children.Add(T(valueText ?? (pct == null ? "—" : Math.Round(pct.Value) + "%"), 12, vb, true));
        if (!string.IsNullOrEmpty(tail) && footDense < 2) { var tl = T(tail, 11.5, (Brush)R("Faint")); tl.Margin = new Thickness(6, 0, 0, 0); sp.Children.Add(tl); }
        return sp;
    }
    FrameworkElement Pair(string label, string value, Brush valueBrush, string tail, Brush tailBrush) {
        var sp = new StackPanel { Orientation = Orientation.Horizontal, VerticalAlignment = VerticalAlignment.Center };
        sp.Children.Add(T(label, 12, (Brush)R("Dim")));
        var v = T(value, 12.5, valueBrush, true); v.Margin = new Thickness(8, 0, 0, 0); sp.Children.Add(v);
        if (!string.IsNullOrEmpty(tail)) { var tl = T(tail, 11.5, tailBrush ?? (Brush)R("Faint")); tl.Margin = new Thickness(6, 0, 0, 0); sp.Children.Add(tl); }
        return sp;
    }
    void FootSep() { double g = footDense == 0 ? 14 : footDense == 1 ? 10 : 7; footUsage.Children.Add(new Border { Width = 1, Height = 14, Background = B("#22FFFFFF"), Margin = new Thickness(g, 0, g, 0), VerticalAlignment = VerticalAlignment.Center }); }
    // 세션 기록(jsonl)에서 압축 경계 줄을 센다. 파일이 커진 만큼만 이어 읽는다.
    readonly Dictionary<string, long[]> compactSeen = new Dictionary<string, long[]>();
    int CompactCount(string path) {
        if (string.IsNullOrEmpty(path)) return 0;
        try {
            var fi = new FileInfo(path); if (!fi.Exists) return 0;
            long[] c; if (!compactSeen.TryGetValue(path, out c) || fi.Length < c[0]) c = new long[] { 0, 0 };
            if (fi.Length > c[0]) {
                using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
                    fs.Seek(c[0], SeekOrigin.Begin);
                    var sr = new StreamReader(fs, Encoding.UTF8); string line; long read = c[0];
                    while ((line = sr.ReadLine()) != null) {
                        if (sr.EndOfStream && !line.EndsWith("}")) break; // 아직 쓰는 중인 줄은 다음에
                        read += Encoding.UTF8.GetByteCount(line) + 1;
                        if (line.Contains("\"type\":\"system\",\"subtype\":\"compact_boundary\"")) c[1]++;
                    }
                    c[0] = Math.Min(read, fi.Length);
                }
            }
            compactSeen[path] = c; return (int)c[1];
        } catch { return 0; }
    }
    // 창이 좁으면 아래 줄 왼쪽(칩·사용량·압축)이 오른쪽 버튼(세션 목록 화면)에 겹친다. 넘치면 압축 칩부터, 그래도 넘치면 사용량 칸을 숨긴다.
    void FitFooter() {
        var left = footUsage.Parent as FrameworkElement; var row = actions.Parent as FrameworkElement;
        if (left == null || row == null || row.ActualWidth <= 0) return;
        btnCompact.Visibility = Visibility.Visible; footUsage.Visibility = Visibility.Visible;
        if (actions.Visibility != Visibility.Visible) return;
        var inf = new Size(double.PositiveInfinity, double.PositiveInfinity);
        actions.Measure(inf);
        double room = row.ActualWidth - actions.DesiredSize.Width - 12;
        left.Measure(inf); if (left.DesiredSize.Width <= room) return;
        btnCompact.Visibility = Visibility.Collapsed;
        left.Measure(inf); if (left.DesiredSize.Width <= room) return;
        footUsage.Visibility = Visibility.Collapsed;
    }
    void RenderFooter(TermTab t) {
        footUsage.Children.Clear();
        var st = t == null ? null : t.St;
        Brush mc = ModelBrush(Str(st, "model", "id") ?? (t == null ? launchModel : launchModelOf(t)));
        if (t != null) {
            double? total = Num(st, "context_window", "total_input_tokens"), size = Num(st, "context_window", "context_window_size");
            double? used = Num(st, "context_window", "used_percentage");
            // 압축 직후에는 다음 응답 전까지 쓴 양이 비어(0) 온다. 0/1.0M 대신 갱신을 기다린다고 알린다.
            bool waiting = st != null && (used == null || total == null || total.Value <= 0);
            footUsage.Children.Add(Mini("컨텍스트", "CTX", waiting ? null : used, waiting ? (st == null ? null : "다음 응답 뒤 갱신") : total != null && size != null ? KTok(total.Value) + "/" + KTok(size.Value) : null, mc));
            // 이 세션에서 컨텍스트를 몇 번 압축했는지: 1회 파랑, 2회 주황, 3회 이상 빨강.
            int nComp = CompactCount(Str(st, "transcript_path"));
            if (nComp > 0) {
                var cc = nComp == 1 ? B("#6EB6FF") : nComp == 2 ? B("#F0A050") : B("#EF5B5B");
                var badge = new Border { CornerRadius = new CornerRadius(8), BorderBrush = cc, BorderThickness = new Thickness(1), Padding = new Thickness(7, 1, 7, 2), Margin = new Thickness(footDense == 2 ? 5 : 10, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, ToolTip = "이 세션에서 컨텍스트를 압축한 횟수" };
                badge.Child = T((footDense == 2 ? "" : "압축 ") + nComp + "회", 11.5, cc, true);
                footUsage.Children.Add(badge);
            }
            FootSep();
        }
        var rl = Get(st, "rate_limits") as Dictionary<string, object>;
        bool stale = false;
        // 제미나이 탭: 한도는 agy /quota 값, 비용은 구독이라 금액이 없고, 캐시는 적중률만 보인다.
        bool gem = t != null && t.Kind != null;
        if (gem) rl = gemQuota;
        if (!gem && (rl == null || (Get(rl, "five_hour") == null && Get(rl, "seven_day") == null))) {
            string acc = t != null ? t.Account : launchAccount;
            string lp = acc != null ? System.IO.Path.Combine(AccountDir(acc), "statusline-ratelimits.json") : System.IO.Path.Combine(Scanner.ClaudeHome, @"mods\statusline\statusline-ratelimits.json");
            if (lp != limitsPath) { limitsPath = lp; limitsStamp = DateTime.MinValue; cachedLimits = null; }
            cachedLimits = ReadJson(lp, ref limitsStamp, cachedLimits);
            rl = cachedLimits; stale = true;
        }
        double now = NowMs();
        double? r5 = Num(rl, "five_hour", "resets_at"), r7 = Num(rl, "seven_day", "resets_at");
        // 이미 다시 찬 창의 지난 값은 쓰지 않는다.
        if (r5 != null && r5.Value * 1000 < now) r5 = null;
        if (r7 != null && r7.Value * 1000 < now) r7 = null;
        double? p5 = r5 == null && stale ? (double?)null : Num(rl, "five_hour", "used_percentage");
        double? p7 = r7 == null && stale ? (double?)null : Num(rl, "seven_day", "used_percentage");
        footUsage.Children.Add(Mini("5시간 한도", "5H", p5, r5 == null ? null : FromEpoch(r5.Value).ToString("HH:mm"), mc, stale));
        FootSep();
        footUsage.Children.Add(Mini(gem ? "주간 한도" : "7일 한도", gem ? "WK" : "7D", p7, r7 == null ? null : FromEpoch(r7.Value).ToString(footDense > 0 ? "M/d" : "M/d HH:mm"), mc, stale));
        if (t == null) return;
        double? cost = Num(st, "cost", "total_cost_usd");
        FootSep();
        footUsage.Children.Add(Pair("비용", gem ? "구독" : cost == null ? "—" : "$" + cost.Value.ToString("0.00"), (Brush)R("Ink"), null, null));
        var pc = Get(st, "prompt_cache");
        // 게이지는 캐시가 식기까지 남은 시간이다(시간이 지나면 줄고, 새 요청이 캐시를 쓰면 다시 찬다). 적중률은 덧붙인 글로만 보인다.
        double? leftPct = null; string val = "—", sub = null;
        if (pc != null && Get(pc, "caching_observed") is bool && (bool)Get(pc, "caching_observed")) {
            double? hit = Num(pc, "hit_ratio"), exp = Num(pc, "expires_at"), miss = Num(pc, "misses");
            bool warm = Get(pc, "warm") is bool && (bool)Get(pc, "warm");
            string ttl = Str(pc, "ttl");
            double ttlMin = ttl == "1h" ? 60 : ttl == "5m" ? 5 : 60;
            if (gem) { leftPct = null; val = hit != null ? Math.Round(hit.Value * 100) + "%" : "—"; }
            else if (warm && exp != null) {
                double left = Math.Max(0, (exp.Value * 1000 - now) / 60000);
                leftPct = Math.Min(100, left * 100 / ttlMin);
                val = left >= 1 ? Math.Floor(left) + "분" : "1분 안";
            } else { leftPct = 0; val = "식음"; }
            if (hit != null && !gem) sub = "적중 " + Math.Round(hit.Value * 100) + "%";
            if (miss != null && miss.Value > 0 && footDense == 0) sub += " · 다시 읽음 " + miss.Value + "번";
        }
        FootSep();
        footUsage.Children.Add(Mini(gem ? "캐시 적중" : "프롬프트 캐시", "캐시", leftPct, sub, B("#7EE0B0"), false, true, val));
    }

    // ---------- 오른쪽: 에이전트 ----------
    // 플랜 아래에 이어 붙는 에이전트 부분: 팀 구성(고양이 줄, 모델별 인원, 워크플로 묶음)과 에이전트 카드(진행, 컨텍스트, 지금 하는 일, 스킬).
    void RenderAgents(TermTab t) {
        if (t == null) return;
        var pane = t.Pane;
        Brush mc = ModelBrush(Str(t.St, "model", "id") ?? Str(pane, "model") ?? launchModelOf(t));
        var agents = AgentsOf(t).ToList();
        var ACTIVE = new[] { "running", "pending" }; var FIN = new[] { "completed", "failed", "killed" };
        int fin = agents.Count(a => FIN.Contains(Str(a, "status"))), act = agents.Count(a => ACTIVE.Contains(Str(a, "status")));
        // 플랜과 나누는 가는 선. 플랜 아래로 스크롤하면 여기부터 에이전트다.
        panelBody.Children.Add(new Border { Height = 1, Background = B("#1AFFFFFF"), Margin = new Thickness(0, 24, 0, 16) });
        agentsHead = Section("에이전트", agents.Count == 0 ? null : "작동 " + act + " · 마침 " + fin + "/" + agents.Count, true);
        if (agents.Count == 0) { panelBody.Children.Add(T(pane == null ? "세션이 시작되면 보입니다" : "띄운 에이전트가 없습니다", 12, (Brush)R("Faint"))); return; }
        double now = NowMs();
        // 팀: 고양이 줄 + 모델별 인원
        var stage = new Border { CornerRadius = new CornerRadius(12), Background = B("#10FFFFFF"), BorderBrush = B("#1AFFFFFF"), BorderThickness = new Thickness(1), Padding = new Thickness(10, 8, 10, 6), Margin = new Thickness(0, 0, 0, 10) };
        var stSp = new StackPanel(); stage.Child = stSp;
        var party = new WrapPanel();
        // 위 무대에는 지금 일하는 에이전트만 둔다. 끝난 에이전트는 아래 '끝난 에이전트' 목록으로 보낸다.
        var live = agents.Where(a => !FIN.Contains(Str(a, "status"))).ToList();
        var ended = agents.Where(a => FIN.Contains(Str(a, "status"))).OrderByDescending(a => Num(a, "endedAt") ?? 0).ToList();
        foreach (var a in live.Take(24)) {
            string s1 = Str(a, "status");
            var pc = Pixel(Str(a, "model"), Str(a, "effort"), ACTIVE.Contains(s1), false, 28, now);
            pc.ToolTip = Str(a, "description");
            var holder = new Grid { Width = 52, Height = 34, Margin = new Thickness(0, 0, 2, 2) }; holder.Children.Add(pc);
            party.Children.Add(holder);
        }
        if (live.Count == 0) party.Children.Add(T("지금 일하는 에이전트가 없습니다", 11.5, (Brush)R("Faint")));
        stSp.Children.Add(party);
        var chips = new WrapPanel { Margin = new Thickness(0, 4, 0, 0) };
        foreach (var gm in live.GroupBy(a => Str(a, "model") == null ? "?" : ShortModel(Str(a, "model"), Str(a, "model")))) {
            var pill = new Border { CornerRadius = new CornerRadius(9), Background = B("#14FFFFFF"), Padding = new Thickness(8, 2, 9, 3), Margin = new Thickness(0, 0, 6, 4) };
            var ps = new StackPanel { Orientation = Orientation.Horizontal };
            ps.Children.Add(T("◆ " + (gm.Key == "?" ? "모델 확인 중" : gm.Key), 11, ModelBrush(Str(gm.First(), "model")), true));
            ps.Children.Add(T("  " + gm.Count() + "명", 11, (Brush)R("Dim")));
            pill.Child = ps; chips.Children.Add(pill);
        }
        stSp.Children.Add(chips);
        panelBody.Children.Add(stage);
        Meter("전체 진행 (마친 에이전트 비율)", fin * 100.0 / agents.Count, null, mc);
        // 일하는 에이전트: 묶음(Ultracode 워크플로 → 직접 띄운 에이전트)별 카드.
        // 워크플로는 실행할 때마다 번호(wf_…)가 새로 붙는다. 실행이 여러 번이어도 한 묶음으로 보인다.
        var groups = live.GroupBy(a => Str(a, "workflow") == null ? "" : "wf").OrderBy(g => g.Key == "" ? 1 : 0).ToList();
        foreach (var grp in groups) {
            if (groups.Count > 1 || grp.Key != "") {
                var head = new TextBlock { FontSize = 12, Margin = new Thickness(2, 8, 0, 8) };
                if (grp.Key == "") head.Inlines.Add(new Run("직접 띄운 에이전트") { Foreground = (Brush)R("Dim"), FontWeight = FontWeights.SemiBold });
                else {
                    var ids = grp.Select(a => Str(a, "workflow")).Distinct().ToList();
                    head.Inlines.Add(new Run("Ultracode 워크플로") { Foreground = Rainbow(false), FontWeight = FontWeights.SemiBold });
                    head.Inlines.Add(new Run("  " + (ids.Count > 1 ? "실행 " + ids.Count + "번" : (ids[0].Length > 11 ? ids[0].Substring(0, 11) : ids[0]))) { Foreground = (Brush)R("Faint") });
                }
                panelBody.Children.Add(head);
            }
            foreach (var a in grp) panelBody.Children.Add(AgentCard(a, now, ACTIVE, FIN));
        }
        // 끝난 에이전트: 한 줄씩 짧게, 최근에 끝난 것부터 20개까지.
        // 끝난 에이전트는 기본으로 접어 두고, '더보기'를 눌러야 펼친다.
        if (ended.Count > 0) {
            var eh = new TextBlock { FontSize = 12, Margin = new Thickness(2, live.Count > 0 ? 14 : 8, 0, 6), Cursor = Cursors.Hand, ToolTip = showEnded ? "끝난 에이전트 접기" : "끝난 에이전트 펼쳐 보기" };
            eh.Inlines.Add(new Run((showEnded ? "▾ " : "▸ ") + "끝난 에이전트 " + ended.Count + "개") { Foreground = (Brush)R("Dim"), FontWeight = FontWeights.SemiBold });
            eh.Inlines.Add(new Run(showEnded ? "  접기" : "  더보기") { Foreground = (Brush)R("Faint") });
            eh.MouseLeftButtonUp += delegate { showEnded = !showEnded; RenderPanel(true); };
            panelBody.Children.Add(eh);
        }
        if (ended.Count > 0 && showEnded) {
            var box = new Border { CornerRadius = new CornerRadius(10), Background = B("#08FFFFFF"), BorderBrush = B("#12FFFFFF"), BorderThickness = new Thickness(1), Padding = new Thickness(10, 4, 10, 4) };
            var rows = new StackPanel(); box.Child = rows;
            foreach (var a in ended.Take(20)) {
                string stt = Str(a, "status"), model = Str(a, "model");
                double? s0 = Num(a, "startedAt"), e0 = Num(a, "endedAt");
                var row = new Grid { Margin = new Thickness(0, 3, 0, 3) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); row.ColumnDefinitions.Add(new ColumnDefinition()); row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
                bool bad = stt == "failed" || stt == "killed";
                var mark = T(bad ? "✕" : "✓", 11, bad ? B("#E08A7C") : B("#7FC79A"), true); mark.Margin = new Thickness(0, 0, 8, 0); row.Children.Add(mark);
                var d = T(Str(a, "description") ?? "(이름 없음)", 11.5, (Brush)R("Dim")); Grid.SetColumn(d, 1); row.Children.Add(d);
                var tail = new TextBlock { FontSize = 11, VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0) };
                tail.Inlines.Add(new Run("◆ " + (model == null ? "?" : ShortModel(model, model))) { Foreground = ModelBrush(model) });
                if (s0 != null) tail.Inlines.Add(new Run("  " + Dur((e0 ?? now) - s0.Value)) { Foreground = (Brush)R("Faint") });
                Grid.SetColumn(tail, 2); row.Children.Add(tail);
                row.ToolTip = (Str(a, "description") ?? "") + (stt == "failed" ? " · 실패" : stt == "killed" ? " · 멈춤" : " · 끝남");
                rows.Children.Add(row);
            }
            panelBody.Children.Add(box);
            if (ended.Count > 20) panelBody.Children.Add(T("더 오래된 " + (ended.Count - 20) + "개는 줄였습니다", 11, (Brush)R("Faint")));
        }
    }


    // ---------- Ultracode 표시 ----------
    // 켜짐·꺼짐은 세션 기록에 남는 "/effort ultracode"의 답(Ultracode on / Ultracode off)으로 안다. 직접 입력해도 잡힌다.
    // 세션을 이어 열면 Ultracode는 꺼진 채 시작하므로, 처음 볼 때는 지난 기록을 읽지 않고 그 뒤에 새로 쌓인 것만 본다.
    static readonly Regex RxUltra = new Regex(@"""(?:content|text)"":""<local-command-stdout>\s*Ultracode (on|off)\b");
    // ---------- 어드바이저 ----------
    static string AdvisorName(string a) { return a == "fable" ? "Fable" : a == "opus" ? "Opus" : a == "sonnet" ? "Sonnet" : "끔"; }
    static string AdvisorOfCmd(string cmd) {
        if (cmd == null) return null;
        if (cmd.IndexOf("launcher-settings-noadv.json", StringComparison.OrdinalIgnoreCase) >= 0) return "off";
        var m = Regex.Match(cmd, @"--advisor (fable|opus)\b"); return m.Success ? m.Groups[1].Value : null;
    }
    // 그 계정 설정 파일의 advisorModel(없으면 null). 런처를 고친 값이 없을 때 세션이 실제로 쓰는 값이다.
    // 칩을 그릴 때마다(1초) 불리므로 settings.json 이 바뀔 때만 다시 읽는다(감사 11번).
    static readonly Dictionary<string, Tuple<DateTime, string>> advCache = new Dictionary<string, Tuple<DateTime, string>>(StringComparer.OrdinalIgnoreCase);
    static string SettingsAdvisor(string account) {
        try {
            string home = account != null ? AccountDir(account) : Scanner.ClaudeHome;
            string f = System.IO.Path.Combine(home, "settings.json");
            DateTime mt = File.GetLastWriteTimeUtc(f); Tuple<DateTime, string> c;
            if (advCache.TryGetValue(f, out c) && c.Item1 == mt) return c.Item2;
            var m = Regex.Match(File.ReadAllText(f, Encoding.UTF8), "\"advisorModel\"\\s*:\\s*\"([a-z]+)");
            string v = m.Success && m.Groups[1].Value.Length > 0 ? m.Groups[1].Value : null;
            advCache[f] = Tuple.Create(mt, v); return v;
        } catch { return null; }
    }
    // 탭(또는 새 탭)에서 실제로 쓰는 어드바이저. 꺼져 있으면 "off".
    string EffectiveAdvisor(TermTab t) {
        string a = t != null ? t.Advisor : launchAdvisor;
        if (a == null) a = SettingsAdvisor(t != null ? t.Account : launchAccount);
        return a ?? "off";
    }
    // 세션마다 런처가 정한 어드바이저를 기억한다(cache\advisor.txt, '세션ID<탭>값'). 다시 열 때 같은 값으로 연다.
    static Dictionary<string, string> advMem;
    static string AdvisorFile { get { return System.IO.Path.Combine(BaseDir, @"cache\advisor.txt"); } }
    static string AdvisorRemembered(string sid) {
        if (advMem == null) { advMem = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase); try { foreach (var l in File.ReadAllLines(AdvisorFile)) { var p = l.Split('\t'); if (p.Length == 2 && SafeId(p[0])) advMem[p[0]] = p[1]; } } catch { } }
        string v; return sid != null && advMem.TryGetValue(sid, out v) ? v : null;
    }
    static void RememberAdvisor(string sid, string adv) {
        if (sid == null || !SafeId(sid)) return;
        AdvisorRemembered(null);
        string old; advMem.TryGetValue(sid, out old);
        if (old == adv) return;
        if (adv == null) advMem.Remove(sid); else advMem[sid] = adv;
        try { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(AdvisorFile)); File.WriteAllLines(AdvisorFile, advMem.Select(kv => kv.Key + "\t" + kv.Value)); } catch { }
    }
    // 다시 여는 세션은 기억한 값, 없으면 지금 고른 값.
    string AdvisorFor(string resumeId) { return AdvisorRemembered(resumeId) ?? launchAdvisor; }
    void ChooseAdvisor(string v) {
        var t = activeTab;
        if (t == null) {
            launchAdvisor = v; UpdateChips();
            status.Text = "새로 여는 탭의 어드바이저: " + (v == null ? "설정을 따름(" + AdvisorName(SettingsAdvisor(launchAccount) ?? "off") + ")" : AdvisorName(v));
            return;
        }
        if (t.Kind != null) return;
        if (v == EffectiveAdvisor(t)) return;
        if (t.Exited || t.Pty == null) { status.Text = "끝난 세션은 바꿀 수 없습니다."; return; }
        if (DialogOpen(t) || TabBusy(t)) { status.Text = "작업이 끝난 뒤에 어드바이저를 바꿔 주세요."; return; }
        string sid = Str(t.St, "session_id") ?? t.SessionId;
        if (!SafeId(sid)) { status.Text = "세션 ID를 아직 몰라 바꿀 수 없습니다. Claude가 한 번 답한 뒤 다시 해 주세요."; return; }
        // 열린 세션 안에서 /advisor 를 쓰면 모든 세션의 설정이 바뀐다. 그래서 이 탭만 닫고 같은 세션을 새 어드바이저로 다시 연다.
        var ans = AutoYes ? MessageBoxResult.Yes : MessageBox.Show(w, "어드바이저를 " + AdvisorName(v) + "(으)로 바꾸려면 이 탭을 닫고 같은 세션을 다시 엽니다.\n대화는 그대로 이어지고, 다른 세션은 바뀌지 않습니다.\n(다시 열면 프롬프트 캐시를 새로 만들어 첫 답에 토큰이 조금 더 듭니다.)\n\n바꿀까요?", "Claude 런처", MessageBoxButton.YesNo, MessageBoxImage.Question);
        if (ans != MessageBoxResult.Yes || !tabs.Contains(t)) return;
        string model = Str(t.St, "model", "id") ?? launchModelOf(t), effort = Str(t.St, "effort", "level");
        string dir = t.Dir, title = t.Title, acct = t.Account;
        RememberAdvisor(sid, v);
        CloseTab(t);
        OpenTab(title, dir, PsCmd(InnerArgs(sid, null, model, effort, v)), sid, null, null, acct);
        status.Text = "어드바이저를 " + AdvisorName(v) + "(으)로 바꿔 세션을 다시 열었습니다 · " + title;
    }

    // 세션마다 Ultracode를 켜 두었는지 기억한다(cache\ultra.txt). Ultracode는 "이 세션만" 켜져서 세션을 다시 열면 꺼지므로, 다시 열 때 런처가 다시 켠다.
    static HashSet<string> ultraMem;
    static string UltraFile { get { return System.IO.Path.Combine(BaseDir, @"cache\ultra.txt"); } }
    static bool UltraRemembered(string sid) {
        if (ultraMem == null) { ultraMem = new HashSet<string>(StringComparer.OrdinalIgnoreCase); try { foreach (var l in File.ReadAllLines(UltraFile)) if (l.Trim().Length > 0) ultraMem.Add(l.Trim()); } catch { } }
        return sid != null && ultraMem.Contains(sid);
    }
    void RememberUltra(TermTab t) {
        string sid = Str(t.St, "session_id") ?? t.SessionId;
        if (sid == null) return;
        UltraRemembered(null);
        bool changed = t.Ultra ? ultraMem.Add(sid) : ultraMem.Remove(sid);
        if (!changed) return;
        try { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(UltraFile)); File.WriteAllLines(UltraFile, ultraMem); } catch { }
    }
    void ScanUltra(TermTab t) {
        if (t.Kind != null) return;
        string tp = Str(t.St, "transcript_path");
        if (string.IsNullOrEmpty(tp)) return;
        try {
            var fi = new FileInfo(tp); if (!fi.Exists) return;
            if (t.UltraScan < 0) { t.UltraScan = fi.Length; }
            else if (fi.Length > t.UltraScan) {
                string s;
                using (var fs = new FileStream(tp, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) { fs.Seek(t.UltraScan, SeekOrigin.Begin); var ms = new MemoryStream(); fs.CopyTo(ms); s = Encoding.UTF8.GetString(ms.ToArray()); }
                t.UltraScan = fi.Length;
                // "/effort ultracode"의 실제 답(local-command-stdout)만 본다. 대화나 도구 출력에 그 낱말이 섞여도 바뀌지 않게 한다.
                var ms2 = RxUltra.Matches(s);
                if (ms2.Count > 0) { t.Ultra = ms2[ms2.Count - 1].Groups[1].Value == "on"; t.UltraSetAt = DateTime.Now; RememberUltra(t); }
            } else if (fi.Length < t.UltraScan) t.UltraScan = fi.Length;
        } catch { }
        // 모드가 입력창 위에 표시를 그리도록 표시 파일을 둔다.
        if (t.Ultra != t.UltraFlag && t.Key != null) {
            try { var f = StatusPath(t.Key + "-ultra"); if (t.Ultra) File.WriteAllText(f, "1"); else if (File.Exists(f)) File.Delete(f); t.UltraFlag = t.Ultra; } catch { }
        }
    }
    // 줄바꿈과 여러 칸 띄움을 한 칸으로 줄이고, 길면 말줄임표를 붙인다. 줄바꿈이 남으면 목록 칸에서 둘째 줄이 잘려 글자 중간에서 끊겨 보인다.
    static string OneLine(string s, int max) { s = Regex.Replace(s ?? "", @"\s+", " ").Trim(); return s.Length > max ? s.Substring(0, max).TrimEnd() + "…" : s; }
    static readonly string[] RAINBOW = { "#EBA17E", "#D98AAE", "#A994F2", "#7FAEE8" };
    static LinearGradientBrush Rainbow(bool loop) {
        var b = new LinearGradientBrush { StartPoint = new Point(0, 0), EndPoint = new Point(1, 0) };
        int n = RAINBOW.Length + (loop ? 1 : 0);
        for (int i = 0; i < n; i++) b.GradientStops.Add(new GradientStop((Color)ColorConverter.ConvertFromString(RAINBOW[i % RAINBOW.Length]), i / (double)(n - 1)));
        return b;
    }
    void UpdateUltraVisual() {
        if (ultraGlow == null) return;
        var t = activeTab;
        bool on = t != null && t.Ultra && termCard.Visibility == Visibility.Visible;
        if (on == ultraShown) return;
        ultraShown = on;
        var vis = on ? Visibility.Visible : Visibility.Collapsed;
        ultraGlow.Visibility = vis; ultraEdge.Visibility = vis; ((FrameworkElement)ultraLabel.Parent).Visibility = vis;
        // 표시 문구는 터미널 안 입력창 위 줄에 모드가 그린다.
        if (on) {
            // 무지개 테두리가 천천히 돌고, 번짐이 숨 쉬듯 밝아졌다 흐려진다. 초당 30장만 그려 CPU를 아낀다.
            var glow = Rainbow(true); glow.StartPoint = new Point(0, 0); glow.EndPoint = new Point(1, 1);
            var rot = new RotateTransform(0, 0.5, 0.5); glow.RelativeTransform = rot;
            var edge = Rainbow(true); edge.StartPoint = new Point(0, 0); edge.EndPoint = new Point(1, 1);
            var rot2 = new RotateTransform(0, 0.5, 0.5); edge.RelativeTransform = rot2;
            ultraGlow.BorderBrush = glow; ultraEdge.BorderBrush = edge;
            var spin = new DoubleAnimation(0, 360, TimeSpan.FromSeconds(20)) { RepeatBehavior = RepeatBehavior.Forever };
            Timeline.SetDesiredFrameRate(spin, Gfx.Lite ? 10 : 30);
            rot.BeginAnimation(RotateTransform.AngleProperty, spin);
            rot2.BeginAnimation(RotateTransform.AngleProperty, spin);
            var pulse = new DoubleAnimation(0.2, 0.4, TimeSpan.FromSeconds(5)) { AutoReverse = true, RepeatBehavior = RepeatBehavior.Forever, EasingFunction = new SineEase() };
            Timeline.SetDesiredFrameRate(pulse, 30);
            // 가벼운 모드에서는 번짐 테두리(BlurEffect)를 끄고 얇은 무지개 테두리만 남긴다.
            if (Gfx.Lite) ultraGlow.Visibility = Visibility.Collapsed;
            else ultraGlow.BeginAnimation(UIElement.OpacityProperty, pulse);
            ultraEdge.Opacity = 0.85;
        } else {
            ultraGlow.BeginAnimation(UIElement.OpacityProperty, null);
            ultraGlow.BorderBrush = null; ultraEdge.BorderBrush = null;
        }
    }

    // ---------- 오른쪽 패널: 플랜과 에이전트 ----------
    // 플랜과 에이전트를 탭으로 나누지 않고 한 칸에 잇는다. 플랜이 위, 그 아래로 스크롤하면 에이전트다(사용자 요청 2026-12-10:
    // 플랜은 자주 보지만, 에이전트가 도는지는 탭을 넘겨야 해서 잘 안 보게 된다).
    // SetCat은 탭을 바꾸는 대신 스크롤 자리를 정한다. "agents"는 에이전트 부분으로, 그 밖은 맨 위(플랜)로. 보여 주기·티저·자체 시험 화면이 쓴다.
    public void SetCat(string k) { panelScroll = k == "agents" ? "agents" : "top"; RenderPanel(true); }
    void RenderBody(TermTab t) {
        var sv = panelBody.Parent as ScrollViewer; double off = sv != null ? sv.VerticalOffset : 0;
        panelBody.Children.Clear(); agentsHead = null;
        UpdateHandoffButton(t);
        RenderPlan(t);
        RenderAgents(t);
        if (sv == null) return;
        string to = panelScroll; panelScroll = null;
        if (to == "agents" && agentsHead != null) {
            // 새로 그린 칸의 배치가 끝나야 에이전트 머리글의 자리를 알 수 있다.
            w.Dispatcher.BeginInvoke(DispatcherPriority.Loaded, new Action(() => {
                var h = agentsHead; if (h == null) return;
                try { sv.ScrollToVerticalOffset(Math.Max(0, sv.VerticalOffset + h.TransformToAncestor(sv).Transform(new Point(0, 0)).Y - 6)); } catch { }
            }));
        } else sv.ScrollToVerticalOffset(to == "top" ? 0 : off);
    }

    // ---------- 도트 캐릭터 ----------
    // 40×23 칸. 사용자가 준 레퍼런스(엎드린 흰 고양이)를 그대로 옮기고 그늘 색만 모델 색으로 바꾼다.
    // 일하는 중이면 두 앞발이 각자 제자리에서 번갈아 오르내린다: 올린 발은 앞으로 내밀어 젤리가 보이고(원본 그림의 올린 발 모양), 내린 발은 몸 아래로 늘어져 젤리가 안 보인다(원본의 늘어진 발 모양). 1초마다 바뀐다.
    // o 테두리, w 흰 털, b 옅은 그늘, B 짙은 그늘, p 젤리.
    // 추론 수준 색: 낮음 파랑 → 보통 초록 → 높음 주황 → 매우 높음 빨강 → 최대 자홍. 어두운 바탕에서 또렷한 밝은 색.
    // 최대는 빨강 다음 단계로 읽히게 채도가 높은 자홍으로 둔다. 예전 보라(#C98BFF)는 Opus 모델 색(#D2A8FF)과 거의 같아 헷갈렸다.
    static string EffortHex(string eff) {
        switch (eff) { case "low": return "#6CB8FF"; case "medium": return "#5FD98F"; case "high": return "#FFA552"; case "xhigh": return "#FF6B6B"; case "max": return "#FF4FD8"; default: return null; }
    }
    Brush EffortBrush(string eff) { var h = EffortHex(eff); return h == null ? (Brush)R("Dim") : B(h); }
    static Color Hex(string h) { return (Color)ColorConverter.ConvertFromString(h); }
    // 에이전트 고양이: 메인 고양이 모습으로 뽑은 2장면(왼앞발 들기 / 오른앞발 들기). 털 색만 모델 색으로 바꾼다.
    static byte[] agPx; static int agW, agH;
    static readonly Dictionary<string, BitmapSource> agCache = new Dictionary<string, BitmapSource>();
    static BitmapSource AgentFrame(Color m, bool done, int frame) {
        string key = m.ToString() + done + frame;
        BitmapSource hit; if (agCache.TryGetValue(key, out hit)) return hit;
        if (agPx == null) {
            var bi = new BitmapImage(); bi.BeginInit(); bi.StreamSource = new System.IO.MemoryStream(Convert.FromBase64String(AgentArt.Sheet)); bi.CacheOption = BitmapCacheOption.OnLoad; bi.EndInit();
            var cv = new FormatConvertedBitmap(bi, PixelFormats.Bgra32, null, 0);
            agW = cv.PixelWidth / 2; agH = cv.PixelHeight; agPx = new byte[cv.PixelWidth * agH * 4]; cv.CopyPixels(agPx, cv.PixelWidth * 4, 0);
        }
        int full = agW * 2; var px = new byte[agW * agH * 4];
        for (int y = 0; y < agH; y++) for (int x = 0; x < agW; x++) {
            int si = (y * full + frame * agW + x) * 4, di = (y * agW + x) * 4;
            double b = agPx[si], g = agPx[si + 1], r = agPx[si + 2]; byte a = agPx[si + 3];
            if (a > 0) {
                double mx = Math.Max(r, Math.Max(g, b)), mn = Math.Min(r, Math.Min(g, b));
                bool fur = !(mn > 185) && !(r - g > 40) && !(mx < 75);
                if (fur) {
                    double t = Math.Max(0, Math.Min(1, ((0.3 * r + 0.59 * g + 0.11 * b) - 60) / 110.0));
                    Func<double, double> ch = c => c * 0.45 + ((c + (255 - c) * 0.55) - c * 0.45) * t;
                    r = ch(m.R); g = ch(m.G); b = ch(m.B);
                }
                if (done) { double gr = (r * 30 + g * 59 + b * 11) / 100; r = g = b = gr; }
            }
            px[di] = (byte)b; px[di + 1] = (byte)g; px[di + 2] = (byte)r; px[di + 3] = a;
        }
        var bmp = BitmapSource.Create(agW, agH, 96, 96, PixelFormats.Bgra32, null, px, agW * 4); bmp.Freeze();
        agCache[key] = bmp; return bmp;
    }
    // 런처 폴더에 agent-cat.local.json({"a":[...], "b":[...]} 글자 격자)이 있으면 그 그림을 쓴다. 저장소에는 올리지 않는 개인 그림용.
    static string[][] localSprite; static bool localTried;
    static string[][] LocalSprite() {
        if (localTried) return localSprite; localTried = true;
        try {
            string p = System.IO.Path.Combine(BaseDir, "agent-cat.local.json");
            if (!File.Exists(p)) return null;
            var d = new JavaScriptSerializer().Deserialize<Dictionary<string, string[]>>(File.ReadAllText(p));
            if (d.ContainsKey("a") && d.ContainsKey("b") && d["a"].Length > 0) localSprite = new[] { d["a"], d["b"] };
        } catch { }
        return localSprite;
    }
    FrameworkElement SpritePixel(string[] spr, Color body, bool done, double size) {
        int SH = spr.Length, SW = spr[0].Length;
        Func<Color, double, Color> mix = (c, k) => Color.FromRgb((byte)(c.R + (255 - c.R) * k), (byte)(c.G + (255 - c.G) * k), (byte)(c.B + (255 - c.B) * k));
        var px = new byte[SW * SH * 4];
        for (int y = 0; y < SH; y++) for (int x = 0; x < SW && x < spr[y].Length; x++) {
            char ch = spr[y][x]; Color col; bool on = true;
            switch (ch) {
                case 'o': col = Hex("#16161C"); break;
                case 'w': col = Colors.White; break;
                case 'b': col = mix(body, 0.55); break;
                case 'B': col = mix(body, 0.2); break;
                case 'p': col = Hex("#F28FA2"); break;
                default: on = false; col = Colors.Transparent; break;
            }
            if (on && done) { byte gr = (byte)((col.R * 30 + col.G * 59 + col.B * 11) / 100); col = Color.FromRgb(gr, gr, gr); }
            int i = (y * SW + x) * 4;
            px[i] = col.B; px[i + 1] = col.G; px[i + 2] = col.R; px[i + 3] = on ? (byte)255 : (byte)0;
        }
        var bmp = BitmapSource.Create(SW, SH, 96, 96, PixelFormats.Bgra32, null, px, SW * 4);
        var img = new Image { Source = bmp, Width = size * SW / SH, Height = size, Opacity = done ? 0.55 : 1, SnapsToDevicePixels = true };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.NearestNeighbor);
        img.Margin = new Thickness(0, size / 12, 0, 0);
        return img;
    }
    FrameworkElement Pixel(string model, string eff, bool running, bool done, double size, double now) {
        var bc = ModelBrush(model) as SolidColorBrush;
        Color body = bc != null ? bc.Color : Hex("#B0B0B8");
        var ls = LocalSprite();
        if (ls != null) return SpritePixel(ls[running ? (int)(((long)(now / 1000)) % 2) : 0], body, done, size);
        // 작동 중이면 1초마다 왼앞발·오른앞발을 번갈아 든다.
        int frame = running ? (int)(((long)(now / 1000)) % 2) : 0;
        var src = AgentFrame(body, done, frame);
        var img = new Image { Source = src, Width = size * src.PixelWidth / src.PixelHeight * 1.25, Height = size * 1.25, Opacity = done ? 0.55 : 1 };
        RenderOptions.SetBitmapScalingMode(img, BitmapScalingMode.HighQuality);
        return img;
    }


    // ---------- 세션 압축 설정 ----------
    // 저장: 런처 폴더의 compact.json (모드가 압축할 때 읽어 지시에 끼워 넣는다), 압축 시점은 ~/.claude/settings.json 의 autoCompactWindow.
    // 압축 항목의 기준은 런처 폴더의 compact-items.json 한 곳이다(korean-hud register.tsx 도 같은 파일을 읽는다, O-12 4절 ②). 아래는 그 파일이 없을 때만 쓰는 값.
    static string[][] COMPACT_ITEMS = {
        new[] { "origin", "처음 의도", "이 일을 시작할 때 사용자가 한 요청과 그 뒤 방향을 바꾼 말을 원문 그대로(시각 포함). 해석해 바꿔 쓰지 않고, 다음 하위 작업을 목표로 바꿔 적지 않는다." },
        new[] { "plan", "핵심 플랜", "사용자 요구와 단계별 진행 상태(완료·진행·대기). 런처 플랜 파일이 있으면 그 내용도. 사용자가 정한 작업 순서는 순서 그대로." },
        new[] { "wait", "사용자 답을 기다리는 결정", "사용자에게 묻고 아직 답을 못 받은 것(보고서의 결정 칸 포함)과 그 결정에 걸린 단계. 답이 오기 전에는 그 결정이 필요한 단계만 멈추고, 결정과 상관없는 남은 단계는 계속한다. 답에 따라 내용·구성·표현을 다시 쓰거나 바꿔야 하는 단계는 모두 멈춘다(이름·말투·언어·독자처럼 여러 단계에 걸치면 해당 단계 전부) — 나중에 고치자며 지금 값으로 미리 쓰지 않고, 걸렸는지 애매한 단계도 멈추고 묻는다. 사용자가 승인하지 않은 결과물은 완료로 적지 않는다(검수 통과는 승인이 아니다). 사용자가 말하지 않은 기준을 새로 만들지 않는다." },
        new[] { "approved", "승인된 결과물과 지적", "사용자가 승인하거나 좋다고 한 결과물(전체 경로)과 좋았던 이유, 사용자가 지적한 실수(원문에 가깝게). 없으면 없음." },
        new[] { "done", "완료된 작업 내용", "끝낸 일과 그 결과, 바꾼 파일(절대 경로)." },
        new[] { "now", "현재 진행 작업", "어디까지 했는지, 무슨 의도로, 왜 이 작업을 하고 있었는지, 바로 다음 단계. 비워 두지 말고, 플랜의 [진행] 단계나 마지막 사용자 요청에서 찾아 적는다. 새 세션 첫 지시(인계 기록을 읽고 정리해 보여 주기)는 이미 끝낸 일로 적고 요구로 적지 않는다. 마지막 사용자 요청은 원문 그대로 맨 앞에 적는다." },
        new[] { "prefs", "사용자 지시와 선호", "사용자가 정한 규칙, 말투, 하지 말라고 한 것. 규칙·지시마다 [전역 / 이 프로젝트 / 이번 세션만] 범위를 붙이고, 이번 세션 예외를 일반 규칙으로 합치지 않는다. 다른 프로젝트 규칙이나 기록 파일(영상-프롬프트-요령 등)은 따를 규칙으로 적지 않는다. Claude 권고는 (Claude 권고)로 적어 사용자 결정과 구분한다." },
        new[] { "why", "결정과 그 이유", "고른 방법과 버린 방법, 그 이유." },
        new[] { "errors", "오류와 해결", "겪은 오류, 원인, 고친 방법." } };
    static string CompactFile { get { return System.IO.Path.Combine(BaseDir, "compact.json"); } }
    static string UserSettings { get { return System.IO.Path.Combine(Scanner.ClaudeHome, "settings.json"); } }
    static string CompactItemsFile { get { return System.IO.Path.Combine(BaseDir, "compact-items.json"); } }
    static string COMPACT_HEADER = "[압축 지시] 이것은 요약을 쓰는 방법에 대한 사용자 지정 지시다. 요약 맨 앞에 \"## 인계 핵심\" 절을 따로 두고, 아래 항목마다 같은 이름의 소제목(###)을 달아 한국어로 구체적으로 쓴다. 다음 대화가 이 절만 보고 바로 이어 갈 수 있어야 한다. 그다음에 평소 요약을 쓴다.";
    internal static void LoadCompactDefs() {
        try {
            if (!File.Exists(CompactItemsFile)) return;
            var o = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(CompactItemsFile, Encoding.UTF8));
            var its = (Get(o, "items") as IEnumerable ?? new object[0]).Cast<object>()
                .Select(x => new[] { Str(x, "key"), Str(x, "title"), Str(x, "text") }).Where(x => x.All(v => !string.IsNullOrEmpty(v))).ToArray();
            if (its.Length == 0) return;
            COMPACT_ITEMS = its;
            var lk = Get(o, "locked") as IEnumerable; if (lk != null) COMPACT_LOCKED = lk.Cast<object>().Select(Convert.ToString).ToArray();
            var df = Get(o, "default") as IEnumerable; if (df != null) COMPACT_DEFAULT_ITEMS = df.Cast<object>().Select(Convert.ToString).ToArray();
            string hd = Str(o, "header"); if (!string.IsNullOrWhiteSpace(hd)) COMPACT_HEADER = hd; // register.tsx 와 같은 머리말(제미나이 결과 검토 4)
        } catch (Exception ex) { Log("compact-items: " + ex.Message); }
    }
    void LoadCompact() {
        LoadCompactDefs();
        if (!File.Exists(CompactFile)) compactItems = new List<string>(COMPACT_DEFAULT_ITEMS);
        try {
            var m = Regex.Match(File.ReadAllText(UserSettings), "\"autoCompactWindow\"\\s*:\\s*(\\d+)");
            if (m.Success) compactWindow = int.Parse(m.Groups[1].Value);
        } catch { }
        try {
            if (!File.Exists(CompactFile)) return;
            var o = json.DeserializeObject(File.ReadAllText(CompactFile));
            var items = Get(o, "items") as IEnumerable;
            if (items != null) compactItems = items.Cast<object>().Select(v => Convert.ToString(v)).ToList();
            compactCustom = Str(o, "custom") ?? "";
        } catch { }
    }
    internal static string BuildCompactNote(List<string> items, string custom) {
        var sb = new StringBuilder(COMPACT_HEADER);
        foreach (var it in COMPACT_ITEMS) if (items.Contains(it[0]) || COMPACT_LOCKED.Contains(it[0])) sb.Append("\n- " + it[1] + ": " + it[2]);
        if (!string.IsNullOrWhiteSpace(custom)) sb.Append("\n- 사용자가 따로 정한 것: " + custom.Trim().Replace("\r", ""));
        return sb.ToString();
    }
    bool SaveCompact(int win, List<string> items, string custom) {
        try {
            File.WriteAllText(CompactFile, json.Serialize(new Dictionary<string, object> { { "window", win }, { "items", items }, { "custom", custom }, { "instructions", BuildCompactNote(items, custom) } }), new UTF8Encoding(false));
            string s = File.ReadAllText(UserSettings);
            string ns = Regex.IsMatch(s, "\"autoCompactWindow\"\\s*:\\s*\\d+")
                ? Regex.Replace(s, "(\"autoCompactWindow\"\\s*:\\s*)\\d+", "${1}" + win)
                : Regex.Replace(s, "^\\s*\\{", "{\n  \"autoCompactWindow\": " + win + ",");
            // 바꾼 뒤에도 키가 그대로 있는지 확인하고, 백업은 처음 한 번만 만든다(깨진 파일이 성한 백업을 덮지 않게).
            if (ns != s && !Regex.IsMatch(ns, "\"autoCompactWindow\"\\s*:\\s*" + win + "\\b")) throw new Exception("설정 파일을 안전하게 고치지 못했습니다");
            if (ns != s) { if (!File.Exists(UserSettings + ".bak-launcher")) File.Copy(UserSettings, UserSettings + ".bak-launcher"); File.WriteAllText(UserSettings, ns, new UTF8Encoding(false)); }
            compactWindow = win; compactItems = items; compactCustom = custom;
            UpdateCompactChip();
            return true;
        } catch (Exception ex) { status.Text = "압축 설정을 저장하지 못했습니다 · " + ex.Message; return false; }
    }
    void UpdateCompactChip() { if (txtCompact != null) txtCompact.Text = "압축 " + (compactWindow / 1000) + "k"; }
    public void OpenCompact() { ShowCompact(); }
    void ShowCompact() {
        if (activeTab != null && activeTab.Kind != null) { status.Text = "압축 설정은 클로드 세션에서만 씁니다."; return; }
        if (compactPop != null && compactPop.IsOpen) { compactPop.IsOpen = false; return; }
        if ((DateTime.Now - compactClosedAt).TotalMilliseconds < 400) return;
        var sel = new List<string>(compactItems); int win = compactWindow;
        var root = new Border { Width = 400, CornerRadius = new CornerRadius(16), Background = B("#F21E1E24"), BorderBrush = (Brush)R("GlassEdge"), BorderThickness = new Thickness(1), Padding = new Thickness(18, 16, 18, 16),
            Effect = Gfx.Lite ? null : new System.Windows.Media.Effects.DropShadowEffect { BlurRadius = 24, ShadowDepth = 4, Opacity = 0.45, Color = Colors.Black } };
        var sp = new StackPanel(); root.Child = sp;
        sp.Children.Add(T("세션 압축 설정", 14, (Brush)R("Ink"), true));
        sp.Children.Add(new TextBlock { Text = "대화가 길어지면 Claude가 앞부분을 요약해 줄입니다. 언제 줄일지와, 줄인 뒤에도 꼭 남길 내용을 정합니다.", FontSize = 11.5, Foreground = (Brush)R("Faint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 4, 0, 14) });
        // 압축 시점
        sp.Children.Add(T("자동 압축 시점 (컨텍스트 토큰)", 12, (Brush)R("Dim"), true));
        var row = new WrapPanel { Margin = new Thickness(0, 8, 0, 14) };
        var box = new TextBox { Width = 70, Text = (win / 1000).ToString(), FontSize = 12.5, Foreground = (Brush)R("Ink"), Background = B("#22FFFFFF"), BorderBrush = (Brush)R("GlassEdge"), CaretBrush = Brushes.White, Padding = new Thickness(6, 3, 6, 3), VerticalContentAlignment = VerticalAlignment.Center, Margin = new Thickness(0, 0, 4, 0) };
        var presets = new List<Border>();
        Action paint = delegate { foreach (var p in presets) { bool on = (int)p.Tag == win; p.Background = on ? B("#33E58B66") : B("#14FFFFFF"); p.BorderBrush = on ? (Brush)R("AccentBrush") : B("#22FFFFFF"); } };
        foreach (int k in new[] { 300, 450, 550, 600, 800 }) {
            var pb = new Border { Tag = k * 1000, CornerRadius = new CornerRadius(9), BorderThickness = new Thickness(1), Padding = new Thickness(11, 4, 11, 5), Margin = new Thickness(0, 0, 6, 0), Cursor = Cursors.Hand, Child = T(k + "k", 12, (Brush)R("Ink")) };
            int kk = k;
            pb.MouseLeftButtonUp += delegate { win = kk * 1000; box.Text = kk.ToString(); paint(); };
            presets.Add(pb); row.Children.Add(pb);
        }
        box.TextChanged += delegate { int v; if (int.TryParse(box.Text.Trim(), out v)) { win = v * 1000; paint(); } };
        row.Children.Add(box); row.Children.Add(new TextBlock { Text = "k", FontSize = 12, Foreground = (Brush)R("Dim"), VerticalAlignment = VerticalAlignment.Center });
        paint();
        sp.Children.Add(row);
        // 남길 내용
        sp.Children.Add(T("압축 뒤 남길 내용", 12, (Brush)R("Dim"), true));
        var list = new StackPanel { Margin = new Thickness(0, 8, 0, 10) }; var draws = new List<Action>();
        foreach (var it in COMPACT_ITEMS) {
            string key = it[0];
            var rb = new Border { CornerRadius = new CornerRadius(10), BorderThickness = new Thickness(1), Padding = new Thickness(10, 7, 10, 8), Margin = new Thickness(0, 0, 0, 5), Cursor = Cursors.Hand };
            var g = new Grid(); g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(24) }); g.ColumnDefinitions.Add(new ColumnDefinition());
            var mark = new TextBlock { FontFamily = (FontFamily)R("Icons"), FontSize = 13, VerticalAlignment = VerticalAlignment.Top, Margin = new Thickness(0, 2, 0, 0) };
            g.Children.Add(mark);
            var tsp = new StackPanel(); Grid.SetColumn(tsp, 1); g.Children.Add(tsp);
            tsp.Children.Add(T(it[1], 12.5, (Brush)R("Ink"), true));
            tsp.Children.Add(new TextBlock { Text = it[2], FontSize = 11, Foreground = (Brush)R("Faint"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 2, 0, 0) });
            rb.Child = g;
            Action draw = delegate { bool on = sel.Contains(key); mark.Text = on ? "\xE73A" : "\xE739"; mark.Foreground = on ? (Brush)R("AccentBrush") : (Brush)R("Faint"); rb.Background = on ? B("#14FFFFFF") : Brushes.Transparent; rb.BorderBrush = on ? B("#26FFFFFF") : B("#12FFFFFF"); };
            rb.MouseLeftButtonUp += delegate { if (sel.Contains(key)) sel.Remove(key); else sel.Add(key); draw(); };
            draw(); draws.Add(draw); list.Children.Add(rb);
        }
        sp.Children.Add(list);
        sp.Children.Add(T("더 남길 것 (직접 적기, 비워도 됨)", 12, (Brush)R("Dim"), true));
        var custom = new TextBox { Text = compactCustom, AcceptsReturn = true, TextWrapping = TextWrapping.Wrap, Height = 54, FontSize = 12, Foreground = (Brush)R("Ink"), Background = B("#22FFFFFF"), BorderBrush = (Brush)R("GlassEdge"), CaretBrush = Brushes.White, Padding = new Thickness(6, 4, 6, 4), Margin = new Thickness(0, 6, 0, 8), VerticalScrollBarVisibility = ScrollBarVisibility.Auto };
        sp.Children.Add(custom);
        var err = new TextBlock { FontSize = 11.5, Foreground = B("#E08A7C"), TextWrapping = TextWrapping.Wrap, Visibility = Visibility.Collapsed, Margin = new Thickness(0, 0, 0, 6) };
        sp.Children.Add(err);
        sp.Children.Add(new TextBlock { Text = "주의: 압축 시점은 런처 밖의 Claude 세션까지 모두 바뀝니다(~/.claude/settings.json). 남길 내용은 모든 세션의 압축에 쓰입니다. 새로 여는 세션부터 적용됩니다.", FontSize = 11.5, Foreground = B("#DDB06A"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 12) });
        var btns = new StackPanel { Orientation = Orientation.Horizontal, HorizontalAlignment = HorizontalAlignment.Right };
        var bDef = new Button { Style = (Style)R("GlassBtn"), Content = "기본값" };
        var bCancel = new Button { Style = (Style)R("GlassBtn"), Content = "취소", Margin = new Thickness(8, 0, 0, 0) };
        var bOk = new Button { Style = (Style)R("AccentBtn"), Content = "저장", Margin = new Thickness(8, 0, 0, 0) };
        btns.Children.Add(bDef); btns.Children.Add(bCancel); btns.Children.Add(bOk);
        sp.Children.Add(btns);
        var pop = new System.Windows.Controls.Primitives.Popup { Child = root, PlacementTarget = btnCompact, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -8, StaysOpen = false, AllowsTransparency = true };
        pop.Closed += delegate { compactClosedAt = DateTime.Now; if (compactPop == pop) compactPop = null; };
        bDef.Click += delegate { win = 550000; box.Text = "550"; sel.Clear(); sel.AddRange(COMPACT_DEFAULT_ITEMS); custom.Text = ""; paint(); foreach (var d in draws) d(); };
        bCancel.Click += delegate { pop.IsOpen = false; };
        bOk.Click += delegate {
            int v;
            if (!int.TryParse(box.Text.Trim(), out v) || v < 100 || v > 1000) { err.Text = "압축 시점은 100k에서 1000k 사이의 숫자로 적어 주세요."; err.Visibility = Visibility.Visible; return; }
            if (sel.Count == 0 && string.IsNullOrWhiteSpace(custom.Text)) { err.Text = "남길 내용을 하나 이상 골라 주세요."; err.Visibility = Visibility.Visible; return; }
            var ordered = COMPACT_ITEMS.Select(i => i[0]).Where(k => sel.Contains(k)).ToList();
            if (SaveCompact(v * 1000, ordered, custom.Text)) { pop.IsOpen = false; status.Text = "압축 설정을 저장했습니다 · " + v + "k에서 자동 압축 · 남길 항목 " + ordered.Count + "개"; }
        };
        compactPop = pop; pop.IsOpen = true;
    }

    // ---------- 팀 구성 ----------
    void RenderTeam(TermTab t) {
        if (t == null) { panelBody.Children.Add(T("세션을 열면 보입니다", 12, (Brush)R("Faint"))); return; }
        var agents = AgentsOf(t).ToList();
        Section("팀 구성", agents.Count == 0 ? null : "에이전트 " + agents.Count + "명", true);
        if (agents.Count == 0) { panelBody.Children.Add(T(t.Pane == null ? "세션이 시작되면 보입니다" : "띄운 에이전트가 없습니다", 12, (Brush)R("Faint"))); return; }
        // 파티: 모든 에이전트를 도트 고양이로 한 줄에 세운다. 털은 모델 색, 목걸이는 추론 수준.
        double nowMs = NowMs();
        var stage = new Border { CornerRadius = new CornerRadius(12), Background = B("#10FFFFFF"), BorderBrush = B("#1AFFFFFF"), BorderThickness = new Thickness(1), Padding = new Thickness(10, 10, 10, 8), Margin = new Thickness(0, 0, 0, 10) };
        var party = new WrapPanel();
        foreach (var a in agents.Take(24)) {
            string st0 = Str(a, "status");
            var pc = Pixel(Str(a, "model"), Str(a, "effort"), st0 == "running" || st0 == "pending", st0 == "completed" || st0 == "failed" || st0 == "killed", 30, nowMs);
            ((FrameworkElement)pc).ToolTip = (Str(a, "description") ?? "") + " · " + (Str(a, "model") == null ? "모델 확인 중" : ShortModel(Str(a, "model"), Str(a, "model"))) + " · " + (Str(a, "effort") == null || Str(a, "effort") == "unknown" ? "수준 확인 중" : EffortName(Str(a, "effort")));
            var holder = new Grid { Width = 55, Height = 36, Margin = new Thickness(0, 0, 2, 2) }; holder.Children.Add(pc);
            party.Children.Add(holder);
        }
        var stSp = new StackPanel(); stSp.Children.Add(party);
        stage.Child = stSp;
        panelBody.Children.Add(stage);
        // 모델별 인원
        var chips = new WrapPanel { Margin = new Thickness(0, 0, 0, 10) };
        foreach (var g in agents.GroupBy(a => Str(a, "model") == null ? "?" : ShortModel(Str(a, "model"), Str(a, "model")))) {
            var m = Str(g.First(), "model");
            var pill = new Border { CornerRadius = new CornerRadius(9), Background = B("#14FFFFFF"), BorderBrush = B("#1EFFFFFF"), BorderThickness = new Thickness(1), Padding = new Thickness(9, 3, 10, 4), Margin = new Thickness(0, 0, 6, 6) };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            sp.Children.Add(T("◆ " + (g.Key == "?" ? "모델 확인 중" : g.Key), 11.5, ModelBrush(m), true));
            sp.Children.Add(T("  " + g.Count() + "명", 11.5, (Brush)R("Dim")));
            pill.Child = sp; chips.Children.Add(pill);
        }
        panelBody.Children.Add(chips);
        // 묶음: Ultracode·워크플로로 띄운 팀, 그다음 직접 띄운 에이전트
        foreach (var grp in agents.GroupBy(a => Str(a, "workflow") ?? "").OrderBy(g => g.Key == "" ? 1 : 0)) {
            var head = new TextBlock { FontSize = 12, Margin = new Thickness(2, 6, 0, 8) };
            if (grp.Key == "") head.Inlines.Add(new Run("직접 띄운 에이전트") { Foreground = (Brush)R("Dim"), FontWeight = FontWeights.SemiBold });
            else {
                head.Inlines.Add(new Run("Ultracode 워크플로") { Foreground = Rainbow(false), FontWeight = FontWeights.SemiBold });
                head.Inlines.Add(new Run("  " + (grp.Key.Length > 11 ? grp.Key.Substring(0, 11) : grp.Key)) { Foreground = (Brush)R("Faint") });
            }
            panelBody.Children.Add(head);
            foreach (var a in grp) panelBody.Children.Add(TeamRow(a));
        }
    }
    FrameworkElement TeamRow(object a) {
        string stt = Str(a, "status"), model = Str(a, "model"), eff = Str(a, "effort");
        bool running = stt == "running" || stt == "pending", done = stt == "completed" || stt == "failed" || stt == "killed";
        Brush tint = ModelBrush(model);
        var card = new Border { CornerRadius = new CornerRadius(12), Background = B(done ? "#08FFFFFF" : "#12FFFFFF"), BorderBrush = B(running ? "#30FFFFFF" : "#14FFFFFF"), BorderThickness = new Thickness(1), Padding = new Thickness(12, 9, 10, 9), Margin = new Thickness(0, 0, 0, 7), Opacity = done ? 0.7 : 1 };
        var g = new Grid(); card.Child = g;
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); g.ColumnDefinitions.Add(new ColumnDefinition()); g.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var face = Pixel(model, eff, running, done, 36, NowMs()); face.VerticalAlignment = VerticalAlignment.Center;
        var fh = new Grid { Width = 64, Height = 40, Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Center }; fh.Children.Add(face);
        g.Children.Add(fh);
        var sp = new StackPanel { VerticalAlignment = VerticalAlignment.Center }; Grid.SetColumn(sp, 1);
        var role = T(Str(a, "description") ?? "(역할 없음)", 12.5, (Brush)R("Ink"), true); role.TextTrimming = TextTrimming.CharacterEllipsis; sp.Children.Add(role);
        var r2 = new TextBlock { FontSize = 11.5, Margin = new Thickness(0, 4, 0, 0), TextTrimming = TextTrimming.CharacterEllipsis };
        r2.Inlines.Add(new Run("◆ " + (model == null ? "모델 확인 중" : ShortModel(model, model))) { Foreground = tint, FontWeight = FontWeights.SemiBold });
        string effText = eff == "unknown" || eff == null ? "수준 확인 중" : EffortName(eff);
        r2.Inlines.Add(new Run("  ·  ") { Foreground = (Brush)R("Dim") });
        r2.Inlines.Add(new Run(effText) { Foreground = EffortBrush(eff), FontWeight = FontWeights.Bold });
        sp.Children.Add(r2);
        if (Str(a, "type") != null) card.ToolTip = "종류: " + Str(a, "type");
        g.Children.Add(sp);
        var skills = (Get(a, "skills") as IEnumerable ?? new object[0]).Cast<object>().Select(o => Convert.ToString(o)).Where(s => !string.IsNullOrEmpty(s)).ToList();
        var btn = new Button { Style = (Style)R("ChipBtn"), VerticalAlignment = VerticalAlignment.Center, Margin = new Thickness(8, 0, 0, 0), Padding = new Thickness(10, 4, 10, 5), IsEnabled = skills.Count > 0,
            Content = T(skills.Count == 0 ? "스킬 없음" : "스킬 " + skills.Count, 11.5, skills.Count == 0 ? (Brush)R("Faint") : (Brush)R("Ink")),
            ToolTip = skills.Count == 0 ? "이 에이전트가 쓴 스킬이 없습니다" : "이 에이전트가 쓴 스킬 보기" };
        string who = Str(a, "description") ?? "에이전트";
        btn.Click += delegate { ShowSkills(btn, who, skills); };
        Grid.SetColumn(btn, 2); g.Children.Add(btn);
        return card;
    }
    void ShowSkills(Button anchor, string who, List<string> skills) {
        // 에이전트 카드는 1초마다 새로 그려져 버튼이 화면에서 빠진다. 버튼에 붙여 두면 메뉴가 창 왼쪽 위로 튀므로, 누른 순간의 화면 위치에 고정해 띄운다.
        var cm = new ContextMenu { Placement = System.Windows.Controls.Primitives.PlacementMode.AbsolutePoint };
        try {
            var pt = anchor.PointToScreen(new Point(0, anchor.ActualHeight + 4));
            var src = PresentationSource.FromVisual(anchor);
            if (src != null && src.CompositionTarget != null) pt = src.CompositionTarget.TransformFromDevice.Transform(pt);
            cm.HorizontalOffset = pt.X; cm.VerticalOffset = pt.Y;
        } catch { cm.PlacementTarget = anchor; cm.Placement = System.Windows.Controls.Primitives.PlacementMode.Bottom; }
        cm.Items.Add(new MenuItem { Header = who + " · 쓴 스킬 " + skills.Count + "개", IsEnabled = false, Tag = "\xE8A5" });
        cm.Items.Add(new Separator { Background = B("#22FFFFFF"), Margin = new Thickness(6, 4, 6, 4), Height = 1 });
        foreach (var s in skills) cm.Items.Add(new MenuItem { Header = s, Tag = "\xE945", StaysOpenOnClick = true });
        cm.IsOpen = true;
    }

    // ---------- 다른 탭이 여는 제미나이 탭 (lmsg open gemini) ----------
    // 탭 안의 클로드·제미나이가 'lmsg open gemini "할 일"'을 쓰면 mail/_open/<id>.json 요청이 생긴다. 이 런처의 살아 있는 탭이 보낸 것만 받는다(test.exe 등 다른 런처와 폴더를 같이 쓴다).
    // 할 일은 명령줄에 싣지 않고 편지 파일로 남긴다. 새 탭은 안내문에서 편지 id만 받아 lmsg read 로 읽고 reply 로 답한다(따옴표·길이 문제를 피한다).
    // 사용자가 보던 탭은 빼앗지 않는다: 새 탭 터미널이 뜨면 원래 탭으로 돌아간다. 요청으로 연 탭은 한 번에 4개까지.
    static readonly Regex ReOpenId = new Regex(@"^[A-Za-z0-9_-]{1,64}\z");
    readonly HashSet<TermTab> openedByRequest = new HashSet<TermTab>(); DateTime lastOpenReq = DateTime.MinValue;
    void OpenRequests() {
        string od = System.IO.Path.Combine(BaseDir, "mail", "_open"); if (!Directory.Exists(od)) return;
        string mine = Process.GetCurrentProcess().Id + "-";
        foreach (var f in Directory.GetFiles(od, "*.req.json")) {
            Dictionary<string, object> q; string rid = System.IO.Path.GetFileName(f).Replace(".req.json", "");
            try { q = json.Deserialize<Dictionary<string, object>>(File.ReadAllText(f, Encoding.UTF8)); } catch { continue; }
            string from = Str(q, "from") ?? "";
            if (!from.StartsWith(mine)) continue; // 다른 런처의 요청은 그 런처가 처리한다
            if ((DateTime.Now - lastOpenReq).TotalSeconds < 3) return;
            Action<bool, string, TermTab, string> answer = (ok, msg, nt, mailId) => {
                try {
                    var res = new Dictionary<string, object> { { "ok", ok }, { "msg", msg } };
                    if (nt != null) { res["key"] = nt.Key; res["id"] = nt.Id; res["name"] = nt.Title; }
                    if (mailId != null) res["mail"] = mailId;
                    string rf = System.IO.Path.Combine(od, rid + ".res.json");
                    File.WriteAllText(rf + ".tmp", json.Serialize(res), new UTF8Encoding(false));
                    if (File.Exists(rf)) File.Delete(rf);
                    File.Move(rf + ".tmp", rf);
                    File.Delete(f);
                } catch (Exception ex) { Log("open req answer: " + ex.Message); }
            };
            var req = tabs.FirstOrDefault(x => x.Key == from && !x.Exited);
            if (!ReOpenId.IsMatch(rid) || req == null) { answer(false, "요청한 탭을 이 런처에서 찾지 못했습니다.", null, null); continue; }
            openedByRequest.RemoveWhere(x => x.Exited || !tabs.Contains(x));
            if (openedByRequest.Count >= 4) { answer(false, "요청으로 연 제미나이 탭이 이미 4개입니다. 쓰지 않는 탭을 닫거나 있는 탭에 send/ask 하세요.", null, null); continue; }
            if (FindAgy() == null) { answer(false, "제미나이(agy) 프로그램을 찾지 못했습니다.", null, null); continue; }
            if (!Directory.Exists(req.Dir)) { answer(false, "요청한 탭의 폴더가 없습니다.", null, null); continue; }
            lastOpenReq = DateTime.Now;
            string task = Str(q, "task"), model = Str(q, "model"), effort = Str(q, "effort");
            string extra = "";
            if (model != null && Regex.IsMatch(model, @"^gemini-[\w.-]{1,60}\z")) extra += " --model " + model;
            if (effort != null && GemLevels.Contains(effort)) extra += " --effort " + effort;
            // 새 탭의 키를 미리 안다(OpenTab 이 pid-번호로 만든다). 할 일을 그 탭의 받은 편지(done)에 넣어 두면 lmsg read/reply 가 찾는다.
            int newId = nextId; string newKey = mine + newId, mid = null;
            if (!string.IsNullOrEmpty(task)) {
                mid = "m" + DateTimeOffset.UtcNow.ToUnixTimeMilliseconds().ToString("x") + Guid.NewGuid().ToString("N").Substring(0, 4);
                var m = new Dictionary<string, object> { { "id", mid }, { "from", req.Key }, { "fromId", req.Id }, { "fromName", req.Title }, { "fromKind", req.Kind ?? "claude" },
                    { "to", newKey }, { "toName", "" }, { "text", task }, { "thread", mid }, { "hop", 1 }, { "replyTo", null }, { "at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } };
                string dd = System.IO.Path.Combine(BaseDir, "mail", newKey, "done"); Directory.CreateDirectory(dd);
                File.WriteAllText(System.IO.Path.Combine(dd, mid + ".json"), json.Serialize(m), new UTF8Encoding(false));
            }
            var prev = activeTab;
            string title = (Str(q, "title") ?? "").Trim();
            title = Regex.Replace(title, @"[\x00-\x1f]", ""); if (title.Length > 40) title = title.Substring(0, 40);
            // 다른 탭이 연 제미나이는 '모든 명령 자동 허용'을 쓰지 않는다(감사 7번: 속은 탭이 허락 없이 명령을 돌리게 만들 수 있다). agy 기본 모드라 안전한 명령은 바로 돌고 위험한 것만 묻는다.
            // 부른 탭의 플랜을 같이 쓴다(클로드 탭은 세션 id, 제미나이 탭은 그 탭이 쓰는 플랜). 모르면 예전처럼 따로.
            string callerPlan = req.Kind == "gemini" ? (req.SharedPlan ?? req.PlanId) : (Str(req.St, "session_id") ?? req.SessionId);
            if (callerPlan != null && !SafeId(callerPlan)) callerPlan = null;
            OpenGemini(req.Dir, (title.Length > 0 ? title : "#" + req.Id + "이 부른 제미나이"), null, extra, mid, false, callerPlan); // 사용자 12-14 22:00 "직접 연 탭과 똑같이": 부른 탭도 제미나이 버튼 설정(허락 없이 실행)을 그대로 쓴다. 예전에는 늘 묻게 해서 작업 폴더 밖 명령(lmsg.js·총괄 플랜)에서 허락 창에 멈췄다
            var nt2 = tabs.LastOrDefault();
            if (nt2 == null || nt2.Kind == null || nt2.Key != newKey) { answer(false, "제미나이 탭을 열지 못했습니다.", null, null); continue; }
            openedByRequest.Add(nt2);
            // 작업자 표시: show-report.js 가 이 탭에서는 보고서를 띄우지 않고 총괄에게 돌려주라고 막는다. 보고는 총괄 한 명만 한다.
            try { File.WriteAllText(StatusPath(nt2.Key + "-worker"), req.Key + "\t#" + req.Id + " " + req.Title, new UTF8Encoding(false)); } catch { }
            answer(true, "열었습니다", nt2, mid);
            status.Text = "#" + req.Id + " " + req.Title + " 이(가) 제미나이 탭 #" + nt2.Id + "을(를) 열었습니다 · 위험한 명령은 그 탭에서 허락을 물을 수 있습니다";
            FlashTaskbar();
            Log("open req " + rid + " from " + req.Key + " -> " + nt2.Key + (mid != null ? " task " + mid : ""));
            // 새 탭 터미널이 시작되면 사용자가 보던 탭으로 돌아간다(사용자가 그새 다른 탭을 골랐으면 그대로 둔다).
            if (prev != null && prev != nt2) {
                var back = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(300) }; var t0 = DateTime.Now;
                back.Tick += delegate { if (nt2.Started || (DateTime.Now - t0).TotalSeconds > 8) { back.Stop(); if (activeTab == nt2 && tabs.Contains(prev)) Activate(prev); } };
                back.Start();
            }
            return; // 한 번에 하나씩
        }
    }
    // ---------- 제미나이(agy) 세션 ----------
    // 제미나이 탭은 agy를 내장 터미널에서 띄운다. 상태(작업 중/쉼, 컨텍스트, 캐시)는 gemini-hook.js가 클로드와 같은 꼴로 status 폴더에 쓴다.
    // 클로드 탭 안에서 부른 agy는 같은 훅이 <탭>-gem-agents.json 에 에이전트 카드로 남긴다.
    IEnumerable<object> AgentsOf(TermTab t) {
        if (t == null) return new object[0];
        IEnumerable<object> a = (Get(t.Pane, "agents") as IEnumerable ?? new object[0]).Cast<object>();
        if (t.GemAg != null) a = a.Concat((Get(t.GemAg, "agents") as IEnumerable ?? new object[0]).Cast<object>().Select(StaleGem));
        return a;
    }
    // agy가 Stop 훅 없이 죽으면(시간 초과로 끊김, 창 닫힘) 카드가 '작동 중'에 머문다. 20분 넘게 소식이 없으면 끊긴 것으로 보인다.
    static object StaleGem(object o) {
        var d = o as Dictionary<string, object>;
        if (d == null || !"running".Equals(Get(d, "status"))) return o;
        object v = Get(d, "at") ?? Get(d, "startedAt"); double ms;
        if (v == null || !double.TryParse(Convert.ToString(v, System.Globalization.CultureInfo.InvariantCulture), System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out ms)) return o;
        var last = new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddMilliseconds(ms);
        if (DateTime.UtcNow - last < TimeSpan.FromMinutes(20)) return o;
        var c = new Dictionary<string, object>(d); c["status"] = "failed"; c["endedAt"] = v; c["doing"] = "";
        return c;
    }
    static string agyPath;
    static DateTime agyMissAt = DateTime.MinValue;
    static string FindAgy() {
        if (agyPath != null && File.Exists(agyPath)) return agyPath;
        // 못 찾은 결과도 30초 기억한다. 선택이 바뀔 때마다 PATH 전체를 뒤지지 않게(감사 25번).
        if ((DateTime.UtcNow - agyMissAt).TotalSeconds < 30) return null;
        agyMissAt = DateTime.UtcNow;
        try {
            foreach (var d in (Environment.GetEnvironmentVariable("PATH") ?? "").Split(';')) {
                try { string dd = d.Trim(); if (dd.Length == 0) continue; var f = System.IO.Path.Combine(dd, "agy.exe"); if (File.Exists(f)) return agyPath = f; } catch { }
            }
            string la = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            var link = System.IO.Path.Combine(la, @"Microsoft\WinGet\Links\agy.exe"); if (File.Exists(link)) return agyPath = link;
            var pk = new DirectoryInfo(System.IO.Path.Combine(la, @"Microsoft\WinGet\Packages"));
            if (pk.Exists) foreach (var d in pk.GetDirectories("Google.AntigravityCLI*")) { var f = System.IO.Path.Combine(d.FullName, "agy.exe"); if (File.Exists(f)) return agyPath = f; }
        } catch { }
        return null;
    }
    // agy 전역 훅(~/.gemini/config/hooks.json)에 런처 훅이 없으면 넣는다. 다른 훅은 그대로 두고, 파일을 읽지 못하면 건드리지 않는다.
    static void EnsureGemHooks() {
        try {
            string f = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), @".gemini\config\hooks.json");
            string js = System.IO.Path.Combine(BaseDir, "gemini-hook.js").Replace('\\', '/');
            if (!File.Exists(js)) return;
            var ser = new JavaScriptSerializer();
            Dictionary<string, object> d;
            if (File.Exists(f)) { d = ser.DeserializeObject(File.ReadAllText(f, Encoding.UTF8)) as Dictionary<string, object>; if (d == null) return; }
            else d = new Dictionary<string, object>();
            var spec = new Dictionary<string, object>();
            foreach (var e in new[] { "SessionStart", "PreInvocation", "PostInvocation", "Stop", "PreToolUse", "PostToolUse" }) {
                var h = new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + js + "\" " + e } };
                spec[e] = e.EndsWith("ToolUse") ? new object[] { new Dictionary<string, object> { { "matcher", "*" }, { "hooks", new object[] { h } } } } : new object[] { h };
            }
            object old; if (d.TryGetValue("claude-launcher", out old) && ser.Serialize(old) == ser.Serialize(spec)) return;
            d["claude-launcher"] = spec;
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(f));
            File.WriteAllText(f, ser.Serialize(d), new UTF8Encoding(false));
        } catch { }
    }
    void NewGemini() { var p = CurProj(); if (p == null) return; OpenGemini(p.Dir, p.Display + " · 제미나이", null); }
    void OpenGemini(string dir, string title, Session s, string extra = "", string taskMail = null, bool noAuto = false, string sharedPlan = null) {
        string agy = FindAgy();
        if (agy == null) { MessageBox.Show(w, "제미나이(agy) 프로그램을 찾지 못했습니다.\nAntigravity CLI를 설치한 뒤 다시 시도해 주세요.", "Claude 런처", MessageBoxButton.OK, MessageBoxImage.Warning); return; }
        if (s != null && !SafeId(s.Id)) return;
        EnsureGemHooks();
        // 다른 런처 창에서 바꾼 값을 따른다. 모델 목록도 하루에 한 번 여기서 새로 받는다(뒤에서 돌고, 다음 탭부터 쓰인다).
        if (!gemPrefsDirty) { LoadGemPrefs(); UpdateGemTip(); }
        if (s == null) RefreshGemModels();
        string plan = s != null ? (s.PlanId != null && SafeId(s.PlanId) ? s.PlanId : s.Id) : "gemini-" + Guid.NewGuid().ToString("N").Substring(0, 12);
        // 제미나이는 검증·작업 대행으로 쓰므로 기본은 허락 창에서 멈추지 않게 모든 명령을 자동 허용한다(사용자 결정, 2026-11-29).
        // 자동 허용이면 다른 탭이 보낸 편지 한 통으로 허락 없이 명령이 돈다(감사 A02). 그래서 제미나이 버튼 오른쪽 클릭 메뉴에서 끌 수 있게 했다.
        // 꺼도 agy 기본 모드는 안전하다고 본 명령을 묻지 않고 실행한다. 위험한 작업(작업 폴더 밖 덮어쓰기 등)만 묻는다.
        string sel = "", note = null;
        // 고른 모델·추론 수준은 새 대화에만 붙인다. 이어 열기(--conversation)와 함께 쓰는 것은 확인하지 못했다. 자체 시험처럼 extra에 이미 있으면 붙이지 않는다.
        if (s == null && extra.IndexOf("--model", StringComparison.Ordinal) < 0 && extra.IndexOf("--effort", StringComparison.Ordinal) < 0) sel = GemLaunchArgs(out note);
        string args = (gemAuto && !noAuto ? " --dangerously-skip-permissions" : "") + extra + sel + (s != null ? " --conversation " + s.Id : " -i '" + GemIntro(plan, taskMail, sharedPlan, sharedPlan != null && !(gemAuto && !noAuto) && !PlanInside(dir, sharedPlan)).Replace("\"", "'").Replace("'", "''") + "'"); // powershell -Command 로 넘기면 큰따옴표가 벗겨진다(제미나이 코드 검토 S-4). 작은따옴표로 바꿔 넘긴다
        OpenTab(title, dir, "powershell.exe -NoLogo -NoExit -Command & '" + agy.Replace("'", "''") + "'" + args, s != null ? "gem-" + s.Id : null, "gemini", plan);
        if (sharedPlan != null) { var gt = tabs.LastOrDefault(); if (gt != null && gt.Kind == "gemini" && gt.PlanId == plan) gt.SharedPlan = sharedPlan; }
        if (note == null) note = gemPrefsNote;
        if (note != null) status.Text = note;
    }

    // ---------- 새 제미나이 탭의 모델·추론 수준·허락 방식 ----------
    // agy 는 --model <계열>(gemini-4-neon 등)과 --effort <수준>을 따로 받는다. 계열에 없는 수준을 주면 agy가 바로 끝나므로 계열마다 고를 수 있는 수준을 지킨다(2026-12-09 직접 시험).
    string gemModel, gemEffort; bool gemAuto = true;
    // gemPrefsNote: 설정 파일을 읽지 못했을 때 새 탭을 열며 알릴 말. gemPrefsDirty: 저장에 실패해 파일이 메모리 값보다 낡았다(다시 읽으면 고른 값이 되돌아간다).
    string gemPrefsNote; bool gemPrefsDirty;
    static string GemPrefsFile { get { return System.IO.Path.Combine(BaseDir, "cache", "gemini-launch.json"); } }
    static string GemModelsFile { get { return System.IO.Path.Combine(BaseDir, "cache", "agy-models.txt"); } }
    static readonly string[] GemLevels = { "none", "low", "medium", "high", "xhigh", "max" };
    // agy models 출력이 없을 때 쓰는 목록(2026-12-09에 본 것).
    const string GemModelsFallback = "gemini-4-neon-high\tGemini 4 Neon (High)\ngemini-4-neon-xhigh\tGemini 4 Neon (XHigh)\ngemini-4-neon-medium\tGemini 4 Neon (Medium)\ngemini-4-neon-low\tGemini 4 Neon (Low)\n"
        + "gemini-4-carbon-medium\tGemini 4 Carbon (Medium)\ngemini-4-carbon-high\tGemini 4 Carbon (High)\ngemini-4-carbon-low\tGemini 4 Carbon (Low)\n"
        + "gemini-4-hydrogen-high\tGemini 4 Hydrogen (High)\ngemini-4-hydrogen-xhigh\tGemini 4 Hydrogen (XHigh)\ngemini-4-hydrogen-medium\tGemini 4 Hydrogen (Medium)\ngemini-4-hydrogen-low\tGemini 4 Hydrogen (Low)\n";
    // 한 줄 'gemini-4-neon-high<탭>Gemini 4 Neon (High)' 에서 계열(gemini-4-neon), 이름(Gemini 4 Neon), 수준(high)을 뽑아 계열별로 묶는다. 결과: {계열, 이름, "low,medium,..."}.
    internal static List<string[]> ParseGemModels(string txt) {
        var order = new List<string>(); var names = new Dictionary<string, string>(); var lv = new Dictionary<string, List<string>>();
        foreach (var raw in (txt ?? "").Split('\n')) {
            var m = Regex.Match(raw.Trim(), @"^(gemini-[\w.-]+?)-(none|low|medium|high|xhigh|max)\t(.+?)(?:\s*\([^)]*\))?$");
            if (!m.Success) {
                // 수준이 없는 모델(Orchestrator (Neon) 등): 계열 이름이 곧 모델 이름이고 --effort 를 받지 않는다(agy -p /effort: not adjustable).
                var o = Regex.Match(raw.Trim(), @"^(gemini-[\w.-]*orchestrator[\w.-]*)\t(.+)$");
                if (o.Success && !lv.ContainsKey(o.Groups[1].Value)) { order.Add(o.Groups[1].Value); lv[o.Groups[1].Value] = new List<string>(); names[o.Groups[1].Value] = o.Groups[2].Value.Trim(); }
                continue;
            }
            string f = m.Groups[1].Value;
            if (!lv.ContainsKey(f)) { order.Add(f); lv[f] = new List<string>(); names[f] = m.Groups[3].Value.Trim(); }
            if (!lv[f].Contains(m.Groups[2].Value)) lv[f].Add(m.Groups[2].Value);
        }
        return order.Select(f => new[] { f, names[f], string.Join(",", lv[f].OrderBy(x => Array.IndexOf(GemLevels, x))) }).ToList();
    }
    // 칩을 그릴 때마다 불리므로 파일이 바뀔 때만 다시 읽는다.
    static List<string[]> gemFamCache; static DateTime gemFamM = DateTime.MinValue;
    static List<string[]> GemFamilies() {
        DateTime m = DateTime.MinValue;
        try { if (File.Exists(GemModelsFile)) m = File.GetLastWriteTimeUtc(GemModelsFile); } catch { }
        if (gemFamCache != null && m == gemFamM) return gemFamCache;
        string txt = null;
        try { if (m != DateTime.MinValue) txt = File.ReadAllText(GemModelsFile, Encoding.UTF8); } catch { }
        var r = ParseGemModels(txt); if (r.Count == 0) r = ParseGemModels(GemModelsFallback);
        gemFamCache = r; gemFamM = m; return r;
    }
    // 계열의 수준 목록(수준이 없는 오케스트레이터는 빈 배열).
    static string[] GemLv(string[] fam) { return fam == null ? new string[0] : fam[2].Split(new[] { ',' }, StringSplitOptions.RemoveEmptyEntries); }
    // 'gemini-4-neon-high' → gemini-4-neon 계열. 수준 없는 모델은 이름 그대로 맞춘다. 긴 이름부터 맞춰 앞부분이 겹치는 계열을 가른다.
    static string[] GemFamilyOf(string id) {
        if (string.IsNullOrEmpty(id)) return null;
        return GemFamilies().OrderByDescending(f => f[0].Length).FirstOrDefault(f => id == f[0] || (id.StartsWith(f[0] + "-") && GemLevels.Contains(id.Substring(f[0].Length + 1))));
    }
    static string GemEffortOf(string id) { var m = Regex.Match(id ?? "", @"-(none|low|medium|high|xhigh|max)\z"); return m.Success ? m.Groups[1].Value : null; }
    // 모델 목록은 계정마다 다르므로 agy models 로 하루에 한 번 뒤에서 새로 받는다.
    static int gemModelsBusy;
    static void RefreshGemModels() {
        try { if (File.Exists(GemModelsFile) && (DateTime.Now - File.GetLastWriteTime(GemModelsFile)).TotalHours < 24) return; } catch { }
        string agy = FindAgy(); if (agy == null || Interlocked.Exchange(ref gemModelsBusy, 1) == 1) return;
        ThreadPool.QueueUserWorkItem(delegate {
            try {
                var psi = new ProcessStartInfo(agy, "models") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = BaseDir };
                // 런처 프로세스에는 마지막으로 연 탭의 표시(CLAUDE_LAUNCHER_TAB 등)가 남아 있다. 물려주면 agy 훅이 그 탭의 상태 파일을 건드릴 수 있다.
                foreach (var k in new[] { "CLAUDE_LAUNCHER_TAB", "CLAUDE_LAUNCHER_KIND", "CLAUDE_LAUNCHER_PLAN" }) psi.EnvironmentVariables.Remove(k);
                using (var p = Process.Start(psi)) {
                    var err = p.StandardError.ReadToEndAsync();
                    var outTask = p.StandardOutput.ReadToEndAsync();
                    if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } return; }
                    string o = outTask.Wait(5000) ? outTask.Result : "";
                    if (ParseGemModels(o).Count > 0) { Directory.CreateDirectory(System.IO.Path.GetDirectoryName(GemModelsFile)); File.WriteAllText(GemModelsFile, o, new UTF8Encoding(false)); }
                }
            } catch (Exception ex) { Log("agy models: " + ex.Message); }
            finally { Interlocked.Exchange(ref gemModelsBusy, 0); }
        });
    }
    void LoadGemPrefs() {
        gemPrefsNote = null;
        try {
            if (!File.Exists(GemPrefsFile)) return;
            var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(GemPrefsFile, Encoding.UTF8)) as Dictionary<string, object>; if (d == null) { gemPrefsNote = GemPrefsBad(); return; }
            string mo = Str(d, "model"), ef = Str(d, "effort"); object au;
            gemModel = mo != null && Regex.IsMatch(mo, @"^gemini-[\w.-]{1,60}\z") ? mo : null;
            gemEffort = ef != null && GemLevels.Contains(ef) ? ef : null;
            if (d.TryGetValue("auto", out au)) { if (au is bool) gemAuto = (bool)au; else gemPrefsNote = GemPrefsBad(); }
        } catch { gemPrefsNote = GemPrefsBad(); }
    }
    // 설정 파일을 읽지 못하면 고른 값(특히 '위험한 것만 묻기')이 말없이 기본값으로 남는다. 새 제미나이 탭을 열 때 알린다(독립 검수 6번).
    string GemPrefsBad() { return "제미나이 설정 파일을 읽지 못해 지금 값(" + (gemAuto ? "자동 허용" : "위험한 것만 묻기") + ")으로 엽니다. 제미나이 버튼 오른쪽 클릭 메뉴에서 다시 골라 주세요."; }
    void SaveGemPrefs() {
        try {
            Directory.CreateDirectory(System.IO.Path.GetDirectoryName(GemPrefsFile));
            File.WriteAllText(GemPrefsFile, new JavaScriptSerializer().Serialize(new Dictionary<string, object> { { "model", gemModel }, { "effort", gemEffort }, { "auto", gemAuto } }), new UTF8Encoding(false));
            gemPrefsDirty = false; gemPrefsNote = null;
        } catch (Exception ex) {
            // 메뉴 항목이 상태 글을 곧바로 덮어쓰므로, 그 뒤에 보이게 한 박자 늦춰 알린다.
            gemPrefsDirty = true; Log("gemini prefs save: " + ex.Message);
            w.Dispatcher.BeginInvoke(new Action(() => { status.Text = "제미나이 설정을 저장하지 못했습니다. 고른 값은 런처를 끌 때까지만 적용됩니다."; }));
        }
        UpdateGemTip();
    }
    // 새 제미나이 탭에 붙일 실행 인자. 고른 수준이 그 계열에 없으면 붙이지 않고 note 로 알린다.
    string GemLaunchArgs(out string note) {
        note = null;
        var fam = gemModel == null ? null : GemFamilies().FirstOrDefault(x => x[0] == gemModel);
        if (gemModel != null && fam == null) { note = "고른 제미나이 모델(" + gemModel + ")이 지금 모델 목록에 없어 기본 모델로 엽니다."; return ""; }
        string a = fam != null ? " --model " + fam[0] : "";
        if (gemEffort != null && fam != null && GemLv(fam).Length == 0) note = fam[1] + "은(는) 추론 수준을 따로 받지 않아 수준 없이 엽니다. 플래너·실행기 수준은 agy 안 /model 에서 고릅니다.";
        else if (gemEffort != null) {
            if (fam != null && !GemLv(fam).Contains(gemEffort)) note = fam[1] + "에는 '" + EffortName(gemEffort) + "' 수준이 없어 모델 기본 수준으로 엽니다.";
            else if (fam == null && !GemCommonLevels().Contains(gemEffort)) note = "기본 모델에서는 '" + EffortName(gemEffort) + "' 수준을 쓸 수 있는지 몰라 모델 기본 수준으로 엽니다.";
            else a += " --effort " + gemEffort;
        }
        return a;
    }
    // 모델을 기본값으로 두면 어느 계열이 열릴지 모른다. 계열에 없는 수준을 주면 agy가 바로 끝나므로, 모든 계열에 있는 수준만 고르게 한다.
    static string[] GemCommonLevels() {
        // 수준이 없는 계열(오케스트레이터)은 기본 모델이 될 일이 없으므로 셈에서 뺀다.
        var fams = GemFamilies().Where(f => GemLv(f).Length > 0).ToList(); if (fams.Count == 0) return new string[0];
        IEnumerable<string> r = GemLv(fams[0]);
        foreach (var f in fams.Skip(1)) r = r.Intersect(GemLv(f));
        return r.OrderBy(x => Array.IndexOf(GemLevels, x)).ToArray();
    }
    string GemChoiceText() {
        var fam = gemModel == null ? null : GemFamilies().FirstOrDefault(x => x[0] == gemModel);
        return (fam != null ? fam[1] : gemModel ?? "기본 모델") + " · " + (gemEffort == null ? "기본 수준" : EffortName(gemEffort)) + " · " + (gemAuto ? "자동 허용" : "위험한 것만 묻기");
    }
    void UpdateGemTip() { if (btnGem != null) btnGem.ToolTip = "이 프로젝트에서 제미나이(agy) 세션 열기\n새 탭: " + GemChoiceText() + "\n오른쪽 클릭: 모델·추론 수준·허락 방식 고르기"; }
    ContextMenu ShowGemMenu(UIElement anchor) {
        if (!gemPrefsDirty) { LoadGemPrefs(); UpdateGemTip(); }
        RefreshGemModels();
        var fams = GemFamilies();
        var cm = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        Action<string> head = h => cm.Items.Add(new MenuItem { Header = h, IsEnabled = false, Tag = "" });
        Action<string, bool, Action> item = (h, on, act) => { var mi = new MenuItem { Header = h, Tag = on ? "\xE73E" : "" }; mi.Click += delegate { act(); }; cm.Items.Add(mi); };
        Action sep = () => cm.Items.Add(new Separator { Background = B("#22FFFFFF"), Margin = new Thickness(6, 4, 6, 4), Height = 1 });
        head("새 제미나이 탭 · 모델");
        item("기본값 (agy 설정을 따름)", gemModel == null, () => { gemModel = null; if (gemEffort != null && !GemCommonLevels().Contains(gemEffort)) gemEffort = null; SaveGemPrefs(); status.Text = "새 제미나이 탭: " + GemChoiceText(); });
        foreach (var f in fams) {
            var ff = f;
            item(ff[1], gemModel == ff[0], () => {
                gemModel = ff[0];
                if (gemEffort != null && !GemLv(ff).Contains(gemEffort)) gemEffort = null;
                SaveGemPrefs(); status.Text = "새 제미나이 탭: " + GemChoiceText();
            });
        }
        sep(); head("추론 수준");
        var cur = gemModel == null ? null : fams.FirstOrDefault(x => x[0] == gemModel);
        var levels = cur != null ? GemLv(cur) : GemCommonLevels();
        if (cur != null && levels.Length == 0) head("이 모델은 수준을 따로 고르지 않습니다 (agy /model 의 플래너·실행기)");
        else item("기본값 (모델 기본 수준)", gemEffort == null, () => { gemEffort = null; SaveGemPrefs(); status.Text = "새 제미나이 탭: " + GemChoiceText(); });
        foreach (var lv in levels) { var l = lv; item(EffortName(l), gemEffort == l, () => { gemEffort = l; SaveGemPrefs(); status.Text = "새 제미나이 탭: " + GemChoiceText(); }); }
        sep();
        item("허락 없이 실행 (자동 허용)", gemAuto, () => {
            gemAuto = !gemAuto; SaveGemPrefs();
            // 끄면 --dangerously-skip-permissions 를 붙이지 않는다. 그러면 agy는 자기 기본 모드(자동 모드)로 열려 안전한 명령과 파일 수정은 묻지 않고, 위험하다고 본 것만 묻는다.
            // 무엇을 묻는지는 agy가 정한다(예: node -p 40+2 는 묻지 않았다. 실제 agy 1.5.27 로 확인, 2026-12-09). 명령마다 묻게 하는 실행 인자는 agy에 없다.
            status.Text = gemAuto ? "새 제미나이 탭은 허락 없이 모든 명령을 실행합니다" : "새 제미나이 탭은 agy 기본 모드로 엽니다: 안전한 명령은 바로 실행하고 위험한 작업만 묻습니다";
        });
        cm.IsOpen = true;
        return cm;
    }
    // ---------- 실행 중인 제미나이 탭의 모델·추론 수준 ----------
    // agy 1.5.30 은 입력 칸에서 '/effort <수준>'과 '/model <이름>'을 바로 받는다(고르는 창 없이). '/model <이름>'은 agy 기본값으로도 저장된다.
    // 작업 중이거나 첫 차례 전이면 넣지 않는다: agy 허락 창은 런처가 알 수 있는 표시가 없어 Enter가 허락으로 들어갈 수 있고, 첫 차례 전에는 입력이 사라진다.
    bool GemTabReady(TermTab t) {
        if (t.Pty == null || t.Exited) { status.Text = "끝난 세션은 바꿀 수 없습니다."; return false; }
        if (!t.GemTurnSeen) { status.Text = "제미나이가 아직 준비 중입니다. 첫 답이 끝난 뒤 다시 눌러 주세요."; return false; }
        bool busy; try { busy = File.Exists(StatusPath(t.Key + "-busy")); } catch { busy = true; }
        if (busy && !GemInterrupted(t)) { status.Text = "제미나이가 일하는 중입니다. 차례가 끝난 뒤 바꿔 주세요(허락 창에 잘못 답하지 않게 막습니다)."; return false; }
        if (t.Draft && (DateTime.UtcNow - t.LastInput).TotalMinutes < 2) { status.Text = "입력 칸에 쓰던 글이 있습니다. 보내거나 지운 뒤 다시 눌러 주세요(글 뒤에 명령이 붙지 않게)."; return false; }
        if (DialogOpen(t)) return false;
        return true;
    }
    ContextMenu ShowGemTabMenu(UIElement anchor, bool isModel, TermTab t) {
        if (t.Exited || t.Pty == null) { status.Text = "끝난 세션은 바꿀 수 없습니다."; return null; }
        RefreshGemModels();
        var fams = GemFamilies();
        string curId = Str(t.St, "model", "id");
        double at = Num(t.St, "_at") ?? 0, pend = (t.PendAt.ToUniversalTime() - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalMilliseconds;
        bool fresh = at < pend + 1000 && (DateTime.Now - t.PendAt).TotalHours < 2;
        if (fresh && t.PendModel != null) curId = t.PendModel;
        var curFam = GemFamilyOf(curId);
        string curEff = fresh && t.PendEffort != null ? t.PendEffort : GemEffortOf(curId);
        var cm = new ContextMenu { PlacementTarget = anchor, Placement = System.Windows.Controls.Primitives.PlacementMode.Top, VerticalOffset = -6 };
        Action<string> head = h => cm.Items.Add(new MenuItem { Header = h, IsEnabled = false, Tag = "" });
        Action<string, bool, Action> item = (h, on, act) => { var mi = new MenuItem { Header = h, Tag = on ? "\xE73E" : "" }; mi.Click += delegate { act(); }; cm.Items.Add(mi); };
        if (isModel) {
            head("이 제미나이 탭 · 모델 (agy 기본값으로도 저장)");
            foreach (var f in fams) {
                var ff = f;
                item(ff[1], curFam != null && curFam[0] == ff[0], () => {
                    // 지금 수준을 그 계열이 받으면 이어 쓰고, 아니면 계열 이름만 보내 agy가 기본 수준을 고르게 한다. 수준 없는 모델은 이름 그대로.
                    var lv = GemLv(ff);
                    string slug = lv.Length == 0 ? ff[0] : curEff != null && lv.Contains(curEff) ? ff[0] + "-" + curEff : ff[0];
                    ChooseGem(t, true, slug);
                });
            }
        } else {
            var lv = GemLv(curFam);
            if (curFam == null) head("지금 모델을 아직 모릅니다. 첫 답이 끝나면 고를 수 있습니다");
            else if (lv.Length == 0) head(curFam[1] + "은(는) agy /model 의 플래너·실행기에서 수준을 고릅니다");
            else {
                head("이 제미나이 탭 · 추론 수준 (" + curFam[1] + ")");
                foreach (var l in lv) { var ll = l; item(EffortName(ll), curEff == ll, () => ChooseGem(t, false, ll)); }
            }
        }
        cm.Items.Add(new Separator { Background = B("#22FFFFFF"), Margin = new Thickness(6, 4, 6, 4), Height = 1 });
        // 스웜(agy /swarm, 미리보기·한도 많이 씀): 입력 칸에 '/swarm '만 넣고 Enter는 누르지 않는다. 할 일을 이어 쳐서 사용자가 직접 보낸다.
        if (!isModel) {
            head("스웜 (일꾼 여럿이 나눠 함 · 한도 많이 씀)");
            item("스웜 시작… (할 일을 이어 쓰고 Enter)", false, () => {
                if (!GemTabReady(t)) return;
                t.Pty.Write("/swarm ");
                status.Text = "입력 칸에 /swarm 을 넣었습니다. 할 일을 이어 쓰고 Enter를 누르세요. 일꾼마다 한도를 따로 씁니다.";
                Log("gemini tab " + t.Key + " /swarm (typed, no enter)");
                if (web != null) { web.Focus(); Post(new { t = "focus" }); }
            });
            item("스웜 보드 보기", false, () => {
                if (!GemTabReady(t)) return;
                TypeLine(t, "/swarm board");
                if (web != null) { web.Focus(); Post(new { t = "focus" }); }
            });
            cm.Items.Add(new Separator { Background = B("#22FFFFFF"), Margin = new Thickness(6, 4, 6, 4), Height = 1 });
        }
        item("새 제미나이 탭 기본값 고르기…", false, () => { var gm = ShowGemMenu(anchor); gm.Closed += delegate { pickerClosedAt = DateTime.Now; if (picker == gm) picker = null; }; picker = gm; });
        cm.IsOpen = true;
        return cm;
    }
    void ChooseGem(TermTab t, bool isModel, string v) {
        if (v == null || !GemTabReady(t)) return;
        TypeLine(t, (isModel ? "/model " : "/effort ") + v);
        if (isModel) { t.PendModel = v; t.PendEffort = GemEffortOf(v); }
        else { if (t.PendModel == null || (DateTime.Now - t.PendAt).TotalHours >= 2) t.PendModel = null; else t.PendModel = GemFamilyOf(t.PendModel) != null ? GemFamilyOf(t.PendModel)[0] + "-" + v : t.PendModel; t.PendEffort = v; }
        t.PendAt = DateTime.Now;
        status.Text = isModel ? "이 탭 모델을 " + ShortModel(v, v) + "(으)로 바꾸는 중 · agy 기본값으로도 저장됩니다" : "이 탭 추론 수준을 " + EffortName(v) + "(으)로 바꾸는 중";
        Log("gemini tab " + t.Key + (isModel ? " /model " : " /effort ") + v);
        UpdateChips();
        if (web != null) { web.Focus(); Post(new { t = "focus" }); }
    }
    // 새 제미나이 탭의 첫 지시: 플랜 칸이 읽는 파일 위치와 형식을 알려 준다(훅으로는 지시문을 넣을 수 없었다).
    // sharedPlan: 다른 탭이 맡겨 연 탭이면 그 탭의 플랜 이름. 따로 plans/gemini-<id>.md 를 만들지 않고 그 플랜을 같이 쓴다(사용자 12-14 20:07 '한 플랜 협업을 모든 프로젝트에').
    // 총괄 플랜 파일이 작업자 탭의 작업 폴더 안에 있는지. 밖이면 agy 가 고치기 전에 허락을 물어 탭이 멈출 수 있다(S-4).
    internal static bool PlanInside(string dir, string sharedPlan) {
        try { string a = System.IO.Path.GetFullPath(System.IO.Path.Combine(BaseDir, "plans", sharedPlan + ".md")), b = System.IO.Path.GetFullPath(dir ?? "").TrimEnd('\\') + "\\"; return a.StartsWith(b, StringComparison.OrdinalIgnoreCase); } catch { return false; }
    }
    internal static string GemIntro(string plan, string taskMail = null, string sharedPlan = null, bool planOutside = false) {
        // 다른 탭이 맡겨 연 탭(sharedPlan 있음)은 맡긴 일이 있든 없든 총괄 플랜을 같이 쓴다. 새 플랜을 만들라는 일반 안내를 주면 총괄 플랜을 덮어쓸 수 있다.
        if (sharedPlan != null) {
            string spf = System.IO.Path.Combine(BaseDir, "plans", sharedPlan + ".md"), lm = "node \"" + System.IO.Path.Combine(BaseDir, "lmsg.js").Replace('\\', '/') + "\"";
            return "[런처 안내] 이 세션은 Claude 런처에서 다른 탭(총괄)이 일을 나눠 맡기려고 연 '작업자'입니다. 플랜은 총괄과 한 파일을 같이 씁니다: " + spf + " . 새 플랜 파일을 만들지 않고, 이 파일을 Write로 통째로 다시 쓰지 않으며, '요구:' 줄과 다른 단계는 고치지 않습니다. "
                + "총괄의 하위 에이전트처럼 일합니다: 맡은 범위만 하고 범위를 넓히지 않습니다. 사용자에게 따로 보고하지 않고, 보고서(show-report)를 띄우지 않습니다. 결과는 짧게 요약하고, 긴 결과물은 파일로 남겨 경로만 적어 총괄에게 돌려줍니다. 막히거나 범위가 불분명하면 사용자 대신 총괄에게 reply로 묻습니다. "
                + "다른 런처 탭과는 " + lm + " 명령(list, send, ask, reply <편지id> \"내용\", check)을 씁니다. 보고와 답은 한국어로 씁니다. "
                + (taskMail == null ? "맡길 일은 총괄이 곧 편지로 보냅니다. 이 안내에는 '준비됐습니다' 라고만 답하세요. 일을 받으면 하고 reply로 답한 뒤, "
                   : "지금 " + lm + " read " + taskMail + " 로 맡긴 일을 읽고 그 일을 한 다음, 먼저 " + lm + " reply " + taskMail + " \"결과\" 로 답하고, 그 뒤에 ")
                + (planOutside ? "위 플랜 파일은 이 탭의 작업 폴더 밖에 있어 고치려 하면 허락 창에서 멈출 수 있으니 읽기만 하고 고치지 않습니다. 맡은 단계의 상태(진행 중·끝)는 reply 답 첫 줄에 적으면 총괄이 플랜에 옮깁니다. 사용자에게 묻지 말고 바로 시작합니다."
                   : "위 플랜 파일에 맡은 단계 줄(예: '2.1 [진행] 제미나이 #N: …')이 있으면 그 줄의 상태·요약만 Edit로 고칩니다([진행] → 끝내면 [승인 전]). 그 줄이 없거나 고치기에 허락을 물으면 고치지 않습니다. 사용자에게 묻지 말고 바로 시작합니다.");
        }
        string pf = System.IO.Path.Combine(BaseDir, "plans", plan + ".md");
        return "[런처 안내] 이 세션은 Claude 런처에서 열렸습니다. 일이 두 단계 이상이면 시작 전에 플랜 파일 " + pf + " 을 만들고, 단계가 끝나거나 바뀔 때마다 고칩니다. "
            + "형식: 첫 줄은 '요구: <한 줄 요약>', 그 아래 세부 요구는 '  - <내용>' 줄, 그다음 단계는 '1. [완료] <단계>', '2. [진행] <단계> — <지금 하는 일>', '3. [대기] <단계>', 끝냈지만 사용자 승인 전이면 '4. [승인 전] <단계>'. "
            + "다른 런처 탭(클로드·제미나이)과 이야기해야 하면 node \"" + System.IO.Path.Combine(BaseDir, "lmsg.js").Replace('\\', '/') + "\" 명령(list, send <탭번호> \"내용\", ask <탭번호> \"질문\"(답을 그 자리에서 받음), reply <편지id> \"내용\", check)을 씁니다. 보낸 뒤 차례를 끝내면 답이 [세션 메시지 …]로 들어오고, 다른 탭에서 편지가 오면 사용자에게 묻지 말고 바로 reply로 답합니다. "
            + "보고와 답은 한국어로 씁니다. "
            + (taskMail == null ? "이 안내에는 '준비됐습니다' 라고만 답하세요."
               : "이 탭은 다른 탭(총괄)이 한 작업의 일부를 나눠 맡기려고 연 '작업자'입니다. 총괄의 하위 에이전트처럼 일합니다: 맡은 범위만 하고 범위를 넓히지 않습니다. 사용자에게 따로 보고하지 않고, 보고서(show-report)를 띄우지 않으며, 위의 플랜 파일도 만들지 않습니다(총괄의 플랜에 들어 있습니다). 결과는 짧게 요약하고, 긴 결과물은 파일로 남겨 경로만 적어 총괄에게 돌려줍니다. 막히거나 범위가 불분명하면 사용자 대신 총괄에게 reply로 묻습니다. "
                 + "지금 node \"" + System.IO.Path.Combine(BaseDir, "lmsg.js").Replace('\\', '/') + "\" read " + taskMail + " 로 맡긴 일을 읽고, 그 일을 한 뒤 node \"" + System.IO.Path.Combine(BaseDir, "lmsg.js").Replace('\\', '/') + "\" reply " + taskMail + " \"결과\" 로 답하세요. 사용자에게 묻지 말고 바로 시작합니다.");
    }
    // 훅이 남긴 제미나이 대화 목록(cache\gemini-sessions.json)을 세션 목록에 넣는다.
    static List<Session> LoadGemSessions() {
        var res = new List<Session>();
        try {
            string f = System.IO.Path.Combine(BaseDir, "cache", "gemini-sessions.json"); if (!File.Exists(f)) return res;
            var d = new JavaScriptSerializer().DeserializeObject(File.ReadAllText(f, Encoding.UTF8)) as Dictionary<string, object>; if (d == null) return res;
            foreach (var v in d.Values) {
                string id = Str(v, "id"), cwd = Str(v, "cwd"); double? tm = Num(v, "time");
                if (id == null || cwd == null) continue;
                string one = Regex.Replace(Str(v, "first") ?? "", @"\s+", " ").Trim();
                if (one.StartsWith("[런처 안내]")) one = "";
                var s = new Session { Id = id, Cwd = cwd.TrimEnd('\\'), Kind = "gemini", PlanId = Str(v, "plan"), First = one.Length > 0 ? one : null,
                    Title = "◇ 제미나이 · " + (one.Length == 0 ? "새 대화" : one.Length > 60 ? one.Substring(0, 60) + "…" : one),
                    Time = tm != null ? DateTimeOffset.FromUnixTimeMilliseconds((long)tm.Value).LocalDateTime : DateTime.MinValue };
                Scanner.Annotate(s);
                if (s.Rel != null) res.Add(s);
            }
        } catch { }
        return res;
    }
    // 제미나이 5시간·주간 한도: "agy -p /quota --output-format json"은 토큰을 쓰지 않고 바로 답한다. 제미나이 탭이 있을 때만 3분마다 읽는다.
    Dictionary<string, object> gemQuota; DateTime gemQuotaAt; bool gemQuotaBusy;
    void RefreshGemQuota() {
        if (gemQuotaBusy || !tabs.Any(x => x.Kind != null && !x.Exited)) return;
        if ((DateTime.Now - gemQuotaAt).TotalMinutes < 3) return;
        string agy = FindAgy(); if (agy == null) return;
        gemQuotaBusy = true; gemQuotaAt = DateTime.Now;
        ThreadPool.QueueUserWorkItem(delegate {
            Dictionary<string, object> res = null;
            try {
                var psi = new ProcessStartInfo(agy, "-p /quota --output-format json") { UseShellExecute = false, RedirectStandardOutput = true, RedirectStandardError = true, CreateNoWindow = true, StandardOutputEncoding = Encoding.UTF8, WorkingDirectory = BaseDir };
                foreach (var k in new[] { "CLAUDE_LAUNCHER_TAB", "CLAUDE_LAUNCHER_KIND", "CLAUDE_LAUNCHER_PLAN" }) psi.EnvironmentVariables.Remove(k);
                using (var p = Process.Start(psi)) {
                    var err = p.StandardError.ReadToEndAsync();
                    var ot = p.StandardOutput.ReadToEndAsync();
                    // 읽기를 먼저 끝까지 기다리면 agy가 멈췄을 때 시간 한도가 듣지 않는다(감사 9번).
                    if (!p.WaitForExit(30000)) { try { p.Kill(); } catch { } }
                    else if (ot.Wait(5000)) res = ParseGemQuota(ot.Result);
                }
            } catch { }
            w.Dispatcher.BeginInvoke((Action)delegate { if (res != null) gemQuota = res; gemQuotaBusy = false; });
        });
    }
    static Dictionary<string, object> ParseGemQuota(string o) {
        int i = o.IndexOf('{'), j = o.LastIndexOf('}'); if (i < 0 || j <= i) return null;
        var d = new JavaScriptSerializer().DeserializeObject(o.Substring(i, j - i + 1)) as Dictionary<string, object>;
        var groups = Get(d, "command", "data", "groups") as IEnumerable; if (groups == null) return null;
        var res = new Dictionary<string, object>();
        foreach (var g in groups.Cast<object>()) {
            if ((Str(g, "name") ?? "").IndexOf("Gemini", StringComparison.OrdinalIgnoreCase) < 0) continue;
            foreach (var b in (Get(g, "buckets") as IEnumerable ?? new object[0]).Cast<object>()) {
                double? rem = Num(b, "remaining_fraction"); if (rem == null) continue;
                var e = new Dictionary<string, object> { { "used_percentage", Math.Round((1 - rem.Value) * 100, 1) } };
                DateTime rt; string reset = Str(b, "reset_time");
                if (reset != null && DateTime.TryParse(reset, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.AdjustToUniversal | System.Globalization.DateTimeStyles.AssumeUniversal, out rt))
                    e["resets_at"] = (rt - new DateTime(1970, 1, 1, 0, 0, 0, DateTimeKind.Utc)).TotalSeconds;
                string win = Str(b, "window");
                if (win == "5h") res["five_hour"] = e; else if (win == "weekly") res["seven_day"] = e;
            }
        }
        return res.Count > 0 ? res : null;
    }

    // ---------- 플랜 ----------
    string PlanPath(TermTab t) {
        string sid = t == null ? null : (t.SharedPlan ?? t.PlanId ?? Str(t.St, "session_id") ?? Str(t.Pane, "session"));
        return sid == null ? null : System.IO.Path.Combine(BaseDir, "plans", Regex.Replace(sid, @"[^\w-]", "") + ".md");
    }
    long PlanStamp(TermTab t) {
        var p = PlanPath(t);
        try { return p != null && File.Exists(p) ? File.GetLastWriteTimeUtc(p).Ticks : 0; } catch { return 0; }
    }
    // 플랜 단계 머리표 → 완료·진행·대기·승인전(M2). 실제 플랜은 [검수만 통과], [사용자 확인 대기], [검수만 통과·사용자 미승인], [사용자 승인] 등도 쓴다.
    // '승인전'은 끝냈지만 사용자 승인을 기다리는 단계다(다시 하지 않되 완료도 아니다). handoff.py step_state 와 같은 판정. 모르는 머리표는 null.
    // 번호는 '3.'·'2.1'·'10.2b'·'4-1.'·'3 [완료]' 꼴만 단계로 본다. '- 3건 …'·'12 대기'·'3.5배'처럼 숫자로 시작하는 딸린 줄은 단계가 아니다(12-15 작동시험 K4). handoff.py STEP_RE 와 같다.
    internal static readonly Regex ReStep = new Regex(@"^(\s*)(?:[-*]\s*)?(\d+(?:\.\d+)+[a-z]?(?=\.?\s+[\[(])|\d+(?:-\d+)+(?:\.\d+)+[a-z]?(?=\.?\s+[\[(])|\d+(?:-\d+)+[a-z]?(?=\.\s)|\d+[a-z]?(?=\.(?!\d)|\s+[\[(]))\.?\s*(?:\[([^\]\n]{1,40})\]|\((완료|진행|대기|진행 중|끝|승인 전)\))?\s*(.+)$");
    // 줄을 n 글자에서 자를 때 이모지(서로게이트 쌍)를 반으로 깨지 않는다(12-15 작동시험 K5).
    internal static string Cut(string s, int n) { if (s == null || s.Length <= n) return s; if (char.IsHighSurrogate(s[n - 1])) n--; return s.Substring(0, n); }
    // 머리표 맨 앞 낱말로만 가른다('[사용자 승인 필요]'를 완료로, '[제미나이 검수]'를 승인 전으로 잘못 보지 않게).
    internal static string NormState(string tag) {
        string t = (tag ?? "").Trim();
        if (t.Length == 0) return null;
        if (Regex.IsMatch(t, @"^(검수만|검수\s*통과|사용자\s*확인\s*대기|확인\s*대기|승인\s*전|승인\s*대기|사용자\s*미승인|미승인|사용자\s*승인\s*(필요|대기|전|요청))") || (Regex.IsMatch(t, @"^(완료|끝)") && Regex.IsMatch(t, @"미승인|승인\s*(전|대기|필요|요청)|확인\s*대기|검수만|검수\s*통과"))) return "승인전";
        if (Regex.IsMatch(t, @"^(완료|끝)") || Regex.IsMatch(t, @"^사용자\s*승인(?!\s*(필요|대기|전|요청))") || t.StartsWith("승인됨")) return "완료";
        if (t.StartsWith("진행")) return "진행";
        if (Regex.IsMatch(t, @"^(대기|보류|확인\s*안\s*됨)")) return "대기";
        return null;
    }
    // 플랜 글을 요구·세부 요구·단계로 나눈다(RenderPlan 과 --plan-parse-test 가 같이 쓴다).
    internal static string ParsePlan(string text, List<string> needs, List<Tuple<int, string, string, string, string>> steps) {
        string need = null; bool inNeed = false;
        foreach (var raw in text.Replace("\r", "").Split('\n')) {
            var line = raw.TrimEnd();
            if (line.Trim().Length == 0) continue;
            // '작업 히스토리: <경로>' 줄은 단계도 요구도 아니다. 건너뛰되 요구 하위 항목 모으기(inNeed)는 끊지 않는다(제미나이 결과 검토 7).
            if (PlanHistValue(line) != null) continue;
            var mn = Regex.Match(line, @"^\s*(?:[-*]\s*)?(?:요구|사용자 요구|핵심 플랜)\s*[:：]\s*(.+)$");
            if (mn.Success && need == null) { need = mn.Groups[1].Value.Trim(); inNeed = true; continue; }
            // 요구 아래 "  - 세부 요구" 줄은 요구의 하위 항목으로 모은다.
            var mb = Regex.Match(line, @"^\s*[-*•]\s+(.+)$");
            if (inNeed && mb.Success) { needs.Add(mb.Groups[1].Value.Trim()); continue; }
            inNeed = false;
            var ms = ReStep.Match(line);
            if (!ms.Success) continue;
            string num = ms.Groups[2].Value;
            int depth = num.Count(ch => ch == '.' || ch == '-') + (ms.Groups[1].Value.Length >= 2 && !num.Contains(".") ? 1 : 0);
            string tag = ms.Groups[3].Success ? ms.Groups[3].Value : ms.Groups[4].Success ? ms.Groups[4].Value : null;
            string st = NormState(tag);
            // 모르는 머리표([중요] 등)는 예전처럼 제목에 남기고 대기로 본다.
            // 모르는 머리표와 '승인 전' 머리표는 제목 앞에 그대로 남긴다(패널은 예전처럼 대기 줄에 원래 머리표를 보인다).
            string body = ((st == null || st == "승인전") && tag != null ? (ms.Groups[3].Success ? "[" + tag + "] " : "(" + tag + ") ") : "") + ms.Groups[5].Value.Trim(), title = body, sum = null;
            if (st == null) st = "대기";
            int dash = body.IndexOf(" — "); if (dash < 0) dash = body.IndexOf(" - ");
            if (dash > 0) { title = body.Substring(0, dash).Trim(); sum = body.Substring(dash + 3).Trim(); }
            steps.Add(Tuple.Create(depth, num, st, title, sum));
        }
        return need;
    }
    void RenderPlan(TermTab t) {
        if (t == null) { panelBody.Children.Add(T("세션을 열면 보입니다", 12, (Brush)R("Faint"))); return; }
        string path = PlanPath(t);
        string text = null;
        if (path != null && File.Exists(path)) {
            var m = File.GetLastWriteTimeUtc(path);
            if (planFor != path || m != planM) { try { using (var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) using (var sr = new StreamReader(fs, Encoding.UTF8)) planText = sr.ReadToEnd(); planFor = path; planM = m; } catch { } }
            if (planFor == path) text = planText;
        }
        if (string.IsNullOrWhiteSpace(text)) {
            Section("핵심 플랜", null, true);
            panelBody.Children.Add(new TextBlock { Text = "Claude가 여러 단계로 된 작업을 시작하면 여기에 플랜이 보입니다.\n사용자 요구와 단계별 진행이 계층으로 나옵니다.", FontSize = 12, Foreground = (Brush)R("Faint"), TextWrapping = TextWrapping.Wrap, LineHeight = 19 });
            return;
        }
        var needs = new List<string>(); var steps = new List<Tuple<int, string, string, string, string>>(); // 깊이, 번호, 상태, 제목, 요약
        string need = ParsePlan(text, needs, steps);
        // 끝냈지만 승인 전(승인전)인 단계도 '마친 단계'로 센다. 다만 '모두 끝났습니다' 알림은 전부 완료(승인)일 때만 띄운다(M2).
        int top = steps.Count(s => s.Item1 == 0), fin = steps.Count(s => s.Item1 == 0 && (s.Item3 == "완료" || s.Item3 == "승인전")), finOk = steps.Count(s => s.Item1 == 0 && s.Item3 == "완료");
        string ago = "";
        try { var mins = (DateTime.UtcNow - File.GetLastWriteTimeUtc(path)).TotalMinutes; ago = mins < 1 ? "방금 갱신" : mins < 60 ? Math.Floor(mins) + "분 전 갱신" : File.GetLastWriteTime(path).ToString("M/d HH:mm") + " 갱신"; } catch { }
        Section("핵심 플랜", (top == 0 ? "" : "단계 " + fin + "/" + top + " · ") + ago, true);
        if (top > 0 && finOk == top) panelBody.Children.Add(new TextBlock { Text = "이 플랜은 모두 끝났습니다. 새 요구로 여러 단계 작업을 시작하면 Claude가 새 플랜으로 바꿉니다.", FontSize = 11.5, Foreground = B("#DDB06A"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 0, 0, 10) });
        if (need != null) {
            var card = new Border { CornerRadius = new CornerRadius(12), Background = B("#14FFFFFF"), BorderBrush = B("#22FFFFFF"), BorderThickness = new Thickness(1), Padding = new Thickness(13, 10, 13, 11), Margin = new Thickness(0, 0, 0, 12) };
            var sp = new StackPanel(); card.Child = sp;
            sp.Children.Add(new TextBlock { Text = "사용자 요구", FontSize = 11, FontWeight = FontWeights.Bold, Foreground = (Brush)R("AccentBrush") });
            // 세부 항목이 없고 한 줄이 길면, 쉼표·그리고로 나눠 항목으로 보여 준다.
            var items = new List<string>(needs);
            string head = need;
            if (items.Count == 0 && need.Length > 30) {
                var parts = Regex.Split(need, @"\s*(?:,|，|;| 그리고 )\s*").Select(x => x.Trim()).Where(x => x.Length > 0).ToList();
                if (parts.Count >= 2) { head = null; items = parts; }
            }
            if (head != null) { var hb = new TextBlock { FontSize = 13, FontWeight = FontWeights.Bold, Foreground = (Brush)R("Ink"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 5, 0, 0), LineHeight = 19 }; Rich(hb, head, (Brush)R("Ink")); sp.Children.Add(hb); }
            foreach (var it in items) {
                var row = new Grid { Margin = new Thickness(2, 6, 0, 0) };
                row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) }); row.ColumnDefinitions.Add(new ColumnDefinition());
                row.Children.Add(new TextBlock { Text = "•", FontSize = 13, FontWeight = FontWeights.Bold, Foreground = (Brush)R("AccentBrush"), Margin = new Thickness(0, -1, 0, 0) });
                var tb = new TextBlock { FontSize = 12.5, Foreground = (Brush)R("Ink"), TextWrapping = TextWrapping.Wrap, LineHeight = 18 }; Rich(tb, it, (Brush)R("Ink"));
                Grid.SetColumn(tb, 1); row.Children.Add(tb); sp.Children.Add(row);
            }
            panelBody.Children.Add(card);
        }
        if (top > 0) { Meter("진행 (마친 단계)", fin * 100.0 / top, null, ModelBrush(Str(t.St, "model", "id"))); }
        // 승인 전 단계는 패널 모양을 바꾸지 않는다: 예전과 같이 대기 줄로, 제목 앞에 원래 머리표([검수만 통과] 등)를 그대로 보인다. 바뀐 것은 위 단계 수 계산뿐.
        foreach (var s in steps) panelBody.Children.Add(PlanRow(s.Item1, s.Item2, s.Item3 == "승인전" ? "대기" : s.Item3, s.Item4, s.Item5));
    }
    FrameworkElement PlanRow(int depth, string num, string st, string title, string sum) {
        bool done = st == "완료", now = st == "진행";
        var g = new Grid { Margin = new Thickness(depth * 18, depth == 0 ? 8 : 4, 0, 0) };
        g.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(22) }); g.ColumnDefinitions.Add(new ColumnDefinition());
        var mark = new TextBlock { FontFamily = (FontFamily)R("Icons"), FontSize = depth == 0 ? 12 : 10.5, Margin = new Thickness(0, 3, 0, 0),
            Text = done ? "\xE73E" : now ? "\xE768" : "\xE91F", Foreground = done ? B("#A8E6B8") : now ? (Brush)R("AccentBrush") : (Brush)R("Faint") };
        g.Children.Add(mark);
        var sp = new StackPanel(); Grid.SetColumn(sp, 1); g.Children.Add(sp);
        var tb = new TextBlock { FontSize = depth == 0 ? 12.5 : 12, TextWrapping = TextWrapping.Wrap, LineHeight = 18 };
        tb.Inlines.Add(new Run(num + ". ") { Foreground = (Brush)R("Faint") });
        int before = tb.Inlines.Count;
        Rich(tb, title, done ? (Brush)R("Faint") : now ? (Brush)R("Ink") : (Brush)R("Dim"), now || depth == 0 && !done);
        if (done) foreach (var il in tb.Inlines.Skip(before).OfType<Run>()) il.TextDecorations = TextDecorations.Strikethrough;
        tb.Inlines.Add(new Run(done ? "  완료" : now ? "  진행 중" : "") { Foreground = done ? B("#A8E6B8") : (Brush)R("AccentBrush"), FontSize = 11 });
        sp.Children.Add(tb);
        if (!string.IsNullOrEmpty(sum) && !done) { var sb2 = new TextBlock { FontSize = 11.5, Foreground = (Brush)R("Dim"), TextWrapping = TextWrapping.Wrap, Margin = new Thickness(0, 3, 0, 0), LineHeight = 17 }; Rich(sb2, "└ " + sum, now ? B("#E6C9A8") : (Brush)R("Dim")); sp.Children.Add(sb2); }
        return g;
    }
    // **굵게** 표시한 부분은 굵은 주황색으로, `코드`는 하늘색으로 보여 준다.
    static readonly Brush HiBrush = B("#FFB37A"), CodeBrush = B("#8FD3FF");
    void Rich(TextBlock tb, string s, Brush normal, bool bold = false) {
        foreach (Match m in Regex.Matches(s ?? "", @"\*\*(.+?)\*\*|`([^`]+)`|[^*`]+|[*`]")) {
            if (m.Groups[1].Success) tb.Inlines.Add(new Run(m.Groups[1].Value) { Foreground = HiBrush, FontWeight = FontWeights.Bold });
            else if (m.Groups[2].Success) tb.Inlines.Add(new Run(m.Groups[2].Value) { Foreground = CodeBrush, FontWeight = FontWeights.SemiBold });
            else tb.Inlines.Add(new Run(m.Value) { Foreground = normal, FontWeight = bold ? FontWeights.SemiBold : FontWeights.Normal });
        }
    }

    // ---------- 울트라코드 ----------
    void ToggleUltra() {
        var t = activeTab;
        if (t == null) { launchUltra = !launchUltra; UpdateChips(); return; }
        if (t.Pty == null || t.Exited) return;
        if (t.Kind != null) { status.Text = "Ultracode는 클로드 세션에서만 씁니다."; return; }
        if (t.UltraPending) { t.UltraPending = false; UpdateChips(); return; }
        if (DialogOpen(t)) return;
        t.Ultra = !t.Ultra; t.UltraSetAt = DateTime.Now;
        TypeLine(t, t.Ultra ? "/effort ultracode" : "/effort ultracode off");
        RememberUltra(t);
        status.Text = t.Ultra ? "Ultracode를 켭니다 (이 세션만)" : "Ultracode를 끕니다";
        UpdateChips();
        if (web != null) { web.Focus(); Post(new { t = "focus" }); }
    }

    // ---------- 새 세션에서 이어 하기 ----------
    // 지금 세션에 인계 기록을 답으로 쓰게 하고, 세션 기록(jsonl)에서 그 답을 읽어 파일로 남긴다.
    // 그다음 같은 폴더·모델·추론 수준으로 새 세션을 열어 그 파일을 읽게 하고, 이전 탭은 닫는다.
    // 도구를 쓰지 않으므로 권한 확인 창이 뜨지 않고, Jira나 .handoff 설정도 필요 없다.
    string HandoffPrompt() {
        var sb = new StringBuilder("[런처 인계] 이 세션을 닫고 새 세션에서 이어 갑니다. 도구는 쓰지 말고, 이 대화를 못 본 새 세션이 바로 이어 갈 수 있는 인계 기록을 한국어 마크다운으로 답하세요. 첫 줄은 <<<HANDOFF, 마지막 줄은 HANDOFF>>> 로 감쌉니다. 맨 위 제목(#)은 쓰지 말고, 아래 항목마다 같은 이름의 소제목(##)을 답니다.");
        // 인계는 한 번 쓰고 끝나므로 압축 설정과 상관없이 모든 항목을 쓴다. 특히 '사용자 지시와 선호'가 빠지면 새 세션이 정한 규칙을 잊는다.
        foreach (var it in COMPACT_ITEMS) if (it[0] != "wait" && it[0] != "approved") sb.Append(" ## " + it[1] + ": " + it[2] + (it[0] == "done" ? " 끝낸 일마다 [사용자 승인] / [검수만 통과·사용자 미승인] / [확인 안 됨] 가운데 하나를 붙인다." : ""));
        sb.Append(" ## 사용자 답을 기다리는 결정: 사용자에게 묻고 아직 답을 못 받은 것(보고서의 결정 칸 포함). 어느 단계가 그 결정에 걸리는지 함께 적는다. 새 세션은 답이 오기 전에 그 결정이 필요한 단계만 멈추고 나머지 남은 단계는 계속한다. 답에 따라 내용·구성·표현을 다시 쓰거나 바꿔야 하는 단계는 모두 멈춘다(이름·말투·언어·독자처럼 여러 단계에 걸치면 해당 단계 전부) — 나중에 고치자며 지금 값으로 미리 쓰지 않고, 걸렸는지 애매한 단계도 멈추고 묻는다. 사용자가 승인하지 않은 결과물은 완료로 적지 않는다(검수 통과와 사용자 승인은 다르다). 사용자가 정한 작업 순서와 비교 기준은 원문에 가깝게 적고, 사용자가 말하지 않은 기준을 새로 만들지 않는다. 없으면 없음.");
        sb.Append(" ## 승인된 결과물과 지적: 사용자가 승인하거나 좋다고 한 결과물의 전체 경로와 좋았던 이유, 사용자가 지적한 실수 목록(원문에 가깝게). 없으면 없음.");
        sb.Append(" ## 규칙·지침 파일: 이 대화에서 사용자와 정한 규칙을 담은 파일(프로젝트 안 rules.md, 지침 문서 등)의 전체 경로와 무엇을 정한 파일인지. 대화로만 정하고 파일에 없는 규칙은 '사용자 지시와 선호'에 원문에 가깝게 빠짐없이 적는다. 이 프로젝트 범위 규칙만 적고, 다른 프로젝트 규칙·참고 기록(영상-프롬프트-요령 등)·이번 세션만의 예외는 따를 규칙으로 적지 않는다(적으면 '참고, 다른 범위'라고 붙인다).");
        sb.Append(" ## 작업 문서: 이 대화에서 만들거나 고치거나 기준으로 삼아 읽은 작업 문서(.md)의 전체 경로와 무엇을 담은 파일인지, 새 세션이 무엇부터 읽어야 하는지. 없으면 없음.");
        // 이 세션은 도구를 쓰지 않으므로 문서를 고치지 못한다. 못 적은 내용을 인계 기록에 남겨 새 세션이 먼저 적어 넣게 한다.
        sb.Append(" ## 문서에 아직 반영하지 못한 것: 이 대화에서 새로 알게 됐거나 사용자와 정했지만 스킬·지침·작업 문서 파일에 아직 적어 넣지 못한 내용. 넣을 파일의 전체 경로와 넣을 내용을 새 세션이 그대로 옮겨 적을 수 있게 구체적으로 쓴다. 지금은 도구를 쓰지 않으니 파일은 고치지 말고 여기에만 적는다. 없으면 없음.");
        if (!string.IsNullOrWhiteSpace(compactCustom)) sb.Append(" ## 따로 정한 것: " + compactCustom.Trim().Replace("\r", " ").Replace("\n", " "));
        sb.Append(" ## 쓴 스킬: 이 대화에서 불러 쓰거나 파일로 직접 읽어 쓴 스킬 이름과 어디에 썼는지. 스킬 목록에 없어 파일로 읽은 스킬은 SKILL.md 전체 경로를 적는다. 다른 프로젝트 범위 스킬은 적지 않는다. 없으면 없음.");
        sb.Append(" 이전 플랜 파일 경로는 적지 않는다(런처가 새 세션 플랜으로 복사해 인계 기록 맨 위에 넣는다).");
        sb.Append(" 현재 진행 작업은 비워 두지 말고, 플랜의 [진행] 단계나 마지막 사용자 요청에서 찾아 적습니다. CLAUDE.md(전역·프로젝트 맨 위)와 메모리는 새 세션도 자동으로 읽으므로 내용을 다시 적지 않지만, 그 밖의 규칙 파일과 작업 문서는 경로를 꼭 적습니다. 확인하지 못한 것은 확인 안 됨이라고 적습니다.");
        return sb.ToString();
    }
    const string HandoffPromptOld = "[런처 인계] 이 세션을 닫고 새 세션에서 이어 갑니다. 도구는 쓰지 말고, 이 대화를 못 본 새 세션이 바로 이어 갈 수 있는 인계 기록을 한국어 마크다운으로 답하세요. 첫 줄은 <<<HANDOFF, 마지막 줄은 HANDOFF>>> 로 감쌉니다. 담을 것: 1) 목표와 사용자 요구 2) 끝낸 일 3) 남은 일과 바로 다음 단계 4) 중요한 결정과 그 이유 5) 바꾼 파일(절대 경로) 6) 주의할 점과 사용자 선호. 확인하지 못한 것은 확인 안 됨이라고 적습니다.";
    // 허락 창이 떠 있는 탭에는 런처가 글자와 Enter를 넣지 않는다. Enter가 허락 창의 기본 선택(허용)으로 들어가 사용자 모르게 승인될 수 있다.
    // 편지(DeliverMail)는 따로 막고, 버튼으로 넣는 것(모델·추론 수준·Ultracode·인계)은 여기서 막고 알린다.
    bool DialogOpen(TermTab t) {
        if (!TabAsking(t)) return false;
        status.Text = "이 탭이 허락을 기다리고 있습니다. 터미널에서 먼저 답한 뒤 다시 눌러 주세요.";
        return true;
    }
    // 허락 창 때문에 Enter를 미루는 한도(250ms 단위, 2400 = 10분).
    internal static int TypeHoldTicks = 2400;
    void TypeLine(TermTab t, string text) {
        if (t == null || t.Pty == null || t.Exited) return;
        // 인자 없는 / 명령은 뒤에 공백을 붙인다. 붙이지 않으면 자동 완성 메뉴가 열린 채 Enter가 다른 명령(/compact → /autocompact)을 고를 수 있다.
        if (text.StartsWith("/") && text.IndexOf(' ') < 0) text += " ";
        // 글자와 Enter를 나눠 보낸다. 한 번에 보내면 붙여넣기로 여겨 Enter가 줄바꿈이 될 수 있다.
        t.Pty.Write(text);
        // 글자를 넣은 뒤에 허락 창이 뜨면 Enter가 그 창의 선택(기본은 허용)이 된다. 창이 닫힐 때까지 Enter를 미룬다. 넣어 둔 글자는 입력 칸에 남아 있다.
        int held = 0, clear = 0;
        var timer = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(250) };
        timer.Tick += delegate {
            if (t.Pty == null || t.Exited) { timer.Stop(); return; }
            if (TabAsking(t)) {
                clear = 0;
                if (held == 0) Log("typeline: enter held (dialog) " + t.Key);
                if (++held < TypeHoldTicks) return;
                // 한도(10분)가 지나도 창이 떠 있으면 Enter를 보내지 않는다. 보내면 런처가 허락 창에 대신 답하게 된다.
                timer.Stop();
                status.Text = "#" + t.Id + " " + t.Title + "  ·  허락 창이 닫히지 않아 넣어 둔 글을 보내지 않았습니다. 허락 창에 답한 뒤 Enter를 눌러 주세요";
                Log("typeline: enter dropped (dialog still open) " + t.Key);
                return;
            }
            // 미뤘던 Enter는 창이 닫히고 1초 동안 새 창이 뜨지 않을 때 보낸다(허락 창이 잇달아 뜨는 경우).
            if (held > 0 && ++clear < 4) return;
            timer.Stop(); t.Pty.Write("\r");
            if (held > 0) Log("typeline: enter sent after dialog " + t.Key);
        };
        timer.Start();
    }
    void UpdateHandoffButton(TermTab t) {
        string tp = t == null ? null : Str(t.St, "transcript_path");
        bool ready = t != null && t.Kind == null && t.Pty != null && !t.Exited && !string.IsNullOrEmpty(tp);
        btnHandoff.IsEnabled = ready && !t.HandoffWaiting;
        txtHandoff.Text = t != null && t.HandoffWaiting ? "인계 기록을 쓰는 중…" : "새 세션에서 이어 진행하기";
        string note = null;
        if (t != null && t.HandoffWaiting) note = "Claude가 인계 기록을 쓰고 있습니다. 다 쓰면 이 탭을 닫고 새 탭에서 이어 갑니다.";
        else if (t != null && t.Exited) note = "끝난 세션입니다.";
        else if (t != null && !ready) note = "Claude가 준비되면 누를 수 있습니다.";
        else if (t != null) {
            double? ctx = Num(t.St, "context_window", "used_percentage");
            if (ctx != null && ctx.Value >= 70) note = "컨텍스트가 " + Math.Round(ctx.Value) + "% 찼습니다. 새 세션으로 이어 가면 비용이 줄어듭니다.";
            // 이어 진행하기는 계정 칩에서 고른 계정으로 새 세션을 연다. 이 탭과 다르면 미리 알린다.
            if (!SameAcct(t.Account, launchAccount)) note = (note == null ? "" : note + "\n") + "새 세션은 '" + (launchAccount ?? "기본 계정") + "' 계정으로 열립니다(이 탭: " + (t.Account ?? "기본 계정") + ").";
        }
        handoffNote.Text = note ?? "";
        handoffNote.Visibility = note == null ? Visibility.Collapsed : Visibility.Visible;
    }
    // 인계 기준: 컨텍스트가 이만큼 차면 쉬는 차례에 자동으로 '새 세션에서 이어 진행하기'를 한다. 자동 압축(autoCompactWindow 550k, 실제로는 여유분을 빼고 약 517k)보다 먼저 와야 한다.
    static double AutoHandoffAt = 450000;
    void MaybeAutoHandoff(TermTab t, bool busy, bool waiting) {
        if (t.Kind != null || t.Key == null || t.Pty == null || t.Exited || !t.Started) return;
        // 뒤에 있는 탭은 Tick에서 상태를 읽지 않으므로 여기서 읽는다.
        t.St = ReadJson(StatusPath(t.Key + ".json"), ref t.StM, t.St);
        // 인계로 넘어온 /goal: 새 세션 첫 차례(인계 기록 읽기)가 끝나고 쉬는 때 다시 켠다.
        if (t.PendingGoal != null && t.St != null && !busy && !waiting && !t.Draft && !TabAsking(t) && (DateTime.UtcNow - t.OpenedAt).TotalSeconds > 20) {
            string g = t.PendingGoal; t.PendingGoal = null;
            Log("handoff goal: re-applied on " + t.Title);
            TypeLine(t, "/goal " + Regex.Replace(g, @"\s*[\r\n]+\s*", " ")); // 여러 줄 /goal 은 한 줄로(줄바꿈이 들어가면 첫 줄에서 제출된다, M-3)
            t.GoalTypedAt = DateTime.UtcNow; t.MailAt = DateTime.UtcNow; // 편지도 잠시 미룬다(DeliverMail 은 MailAt 뒤 8초를 비운다)
            status.Text = "이전 세션의 목표(/goal)를 새 세션에 다시 켰습니다 · " + t.Title;
            return;
        }
        // /goal 을 넣은 뒤 30초 안에는 자동 인계 지시를 넣지 않는다. Enter 전에 들어가면 /goal 원문 뒤에 인계 지시가 붙는다(20단계 ①, O-12 4절 ⑥).
        if ((DateTime.UtcNow - t.GoalTypedAt).TotalSeconds < 30) return;
        // 편지를 막 넣은 직후에도 넣지 않는다. 상태 파일이 아직 '쉬는 중'이라 편지 뒤에 인계 지시가 붙을 수 있다(제미나이 결과 검토 8, ① 남은 구멍).
        if ((DateTime.UtcNow - t.MailAt).TotalSeconds < 15) return;
        if (t.HandoffWaiting || t.HandoffScanning || t.AutoHandoffDone || busy || waiting || t.Draft) return;
        double? used = Num(t.St, "context_window", "used_percentage"), size = Num(t.St, "context_window", "context_window_size");
        if (used == null || size == null || used.Value * size.Value / 100 < AutoHandoffAt) return;
        // 사용자가 방금 입력했거나 창이 떠 있으면 건드리지 않는다.
        // LastInput 은 UTC 로 적는다. 예전에는 DateTime.Now 와 빼서 한국 시각에서 늘 9시간이 나와 이 30초 보호가 듣지 않았다(제미나이 O-15 검토 1).
        if ((DateTime.UtcNow - t.LastInput).TotalSeconds < 30 || DialogOpen(t)) return;
        t.AutoHandoffDone = true;
        Log("auto handoff: " + t.Title + " ctx=" + Math.Round(used.Value * size.Value / 100));
        Handoff(t);
        if (t.HandoffWaiting) { status.Text = "컨텍스트가 " + Math.Round(used.Value * size.Value / 100000) + "k를 넘어 자동으로 새 세션에 이어 갑니다 · " + t.Title; FlashTaskbar(); }
    }
    public void Handoff(TermTab target = null) {
        var t = target ?? activeTab;
        if (t == null || t.Pty == null || t.Exited || t.HandoffWaiting) return;
        if (DialogOpen(t)) return;
        // 입력 칸에 쓰던 글이 있으면 인계 지시가 그 글 뒤에 붙어 함께 나간다(/goal 원문 뒤에 인계 지시가 붙은 일, 20단계 ①).
        if (t.Draft && (DateTime.UtcNow - t.LastInput).TotalMinutes < 2) { status.Text = "입력 칸에 쓰던 글이 있습니다. 보내거나 지운 뒤 다시 눌러 주세요(글 뒤에 인계 지시가 붙지 않게)."; return; }
        if ((DateTime.UtcNow - t.GoalTypedAt).TotalSeconds < 10) { status.Text = "방금 /goal 을 넣었습니다. 몇 초 뒤 다시 눌러 주세요."; return; }
        if ((DateTime.UtcNow - t.MailAt).TotalSeconds < 8) { status.Text = "방금 편지가 들어갔습니다. 몇 초 뒤 다시 눌러 주세요."; return; }
        string tp = Str(t.St, "transcript_path");
        if (string.IsNullOrEmpty(tp) || !File.Exists(tp)) { status.Text = "세션 기록을 아직 찾지 못했습니다 · Claude가 준비된 뒤 다시 눌러 주세요"; return; }
        t.HandoffTranscript = tp;
        t.HandoffOffset = new FileInfo(tp).Length;
        t.HandoffWaiting = true; t.HandoffAt = DateTime.Now;
        TypeLine(t, HandoffPrompt());
        status.Text = "인계 기록을 쓰는 중 · " + t.Title;
        Log("handoff: prompt sent, transcript=" + tp + " offset=" + t.HandoffOffset);
        RenderPanel(true);
        if (web != null && t == activeTab) { web.Focus(); Post(new { t = "focus" }); }
    }
    static string ReadHandoff(TermTab t) {
        var fi = new FileInfo(t.HandoffTranscript);
        if (!fi.Exists || fi.Length <= t.HandoffOffset) return null;
        string tail;
        using (var fs = new FileStream(fi.FullName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete)) {
            fs.Seek(t.HandoffOffset, SeekOrigin.Begin);
            var ms = new MemoryStream(); fs.CopyTo(ms);
            tail = Encoding.UTF8.GetString(ms.ToArray());
        }
        var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        foreach (var line in tail.Split('\n')) {
            // 끝 표시를 '>>>HANDOFF' 로 뒤집어 쓰거나 빠뜨리는 일이 있다(시험에서 15분 멈춤). 시작 표시만 있으면 읽고, 끝은 아래에서 너그럽게 찾는다.
            if (!line.Contains("<<<HANDOFF") || !line.Contains("\"assistant\"")) continue;
            try {
                var o = ser.DeserializeObject(line);
                if (Str(o, "type") != "assistant") continue;
                var sb = new StringBuilder();
                foreach (var it in (Get(o, "message", "content") as IEnumerable ?? new object[0]).Cast<object>())
                    if (Str(it, "type") == "text") sb.Append(Str(it, "text"));
                string text = sb.ToString();
                int a = text.LastIndexOf("<<<HANDOFF"), b = text.LastIndexOf("HANDOFF>>>");
                if (a >= 0 && b <= a) b = text.LastIndexOf(">>>HANDOFF");
                if (a >= 0 && b <= a && Str(o, "message", "stop_reason") == "end_turn" && text.Length - a > 200) b = text.Length;
                if (a >= 0 && b > a) return text.Substring(a + 10, b - a - 10).Trim();
            } catch { }
        }
        return null;
    }
    // 이전 세션 대화 기록(jsonl)에서 새 세션이 이어받을 것을 찾는다.
    // Names: Skill 도구로 부른 스킬, Slash: 사용자가 /이름 으로 부른 스킬, Files: 직접 읽거나 고친 스킬의 SKILL.md(이 프로젝트 스킬 목록에 없을 수 있음),
    // Rules: 규칙·지침·요령 문서(새 세션이 모두 읽는다), Docs: 그 밖에 만들거나 고치거나 읽은 작업 문서(.md, 필요한 것부터 읽는다).
    internal class DocHit { public string Path, Scope; public bool Wrote, Sure, Rule, Outside; public int Count, Last; }
    internal class Carry { public List<string> Names = new List<string>(), Slash = new List<string>(), Files = new List<string>(); public List<DocHit> Rules = new List<DocHit>(), Docs = new List<DocHit>(); public int RulesCut, DocsCut; }
    const int MaxRules = 15, MaxDocs = 20;
    static readonly TimeSpan ReLimit = TimeSpan.FromSeconds(2);
    // 경로 길이를 묶어 둔다. 묶지 않으면 따옴표 없이 긴 문자열(명령에 넣은 base64 등)을 훑을 때 자리마다 끝까지 다시 찾아 수십 초가 걸리고, 그동안 런처가 멈춘다.
    const string PathCh = @"[^""'\x60\r\n<>|*?\[\]{}]";
    const string PathHead = @"(?:(?<![A-Za-z0-9])[A-Za-z]:[\\/]|(?<![\w./:-])/[a-zA-Z]/)";
    static readonly Regex ReMdPath = new Regex(PathHead + PathCh + @"{1,260}?\.md(?![\w.-])", RegexOptions.IgnoreCase, ReLimit);
    // 셸·REPL 명령에 상대 경로로 적힌 문서(cat guides/요령.md, guides/*.md). 파일 도구를 안 거친 읽기도 인계 목록에 올린다(12-14 실제 런처 시험: "규칙·지침 파일: 찾지 못함").
    static readonly Regex ReRelMd = new Regex(@"(?<![\w/\\:.~$-])((?:\.{1,2}[\\/])?[^\s""'\x60<>|;()$,=:\[\]{}]{1,200}?\.md)(?![\w.-])", RegexOptions.IgnoreCase, ReLimit);
    static IEnumerable<string> GlobMd(string rel, string dir) {
        var res = new List<string>();
        try {
            if (string.IsNullOrEmpty(dir)) return res;
            string p = rel.Replace('\\', '/'); int cut = p.LastIndexOf('/');
            string sub = cut < 0 ? "" : p.Substring(0, cut), pat = cut < 0 ? p : p.Substring(cut + 1);
            if (sub.IndexOf('*') >= 0 || sub.IndexOf('?') >= 0 || sub.Contains("..")) return res;
            string d = System.IO.Path.Combine(dir, sub); if (!Directory.Exists(d)) return res;
            foreach (var f in Directory.GetFiles(d, pat).Take(10)) res.Add(f);
        } catch { }
        return res;
    }
    static readonly Regex ReSkillPath = new Regex(PathHead + PathCh + @"{0,200}?[\\/]skills[\\/][^\\/\s()""'\x60<>|*?\[\]{}]{1,100}", RegexOptions.IgnoreCase, ReLimit);
    static readonly Regex ReSkillCall = new Regex(@"tools\.Skill\(\s*\{\s*skill\s*:\s*[""'\x60]([^""'\x60\r\n]{1,100})", RegexOptions.None, ReLimit);
    static readonly Regex ReDocCall = new Regex(@"\b(write|edit|file)\(\s*[""'\x60]([^""'\x60\r\n]{1,260}?\.md)[""'\x60]", RegexOptions.None, ReLimit);
    static readonly Regex ReRuleName = new Regex(@"rule|규칙|지침|가이드|요령|guide|AGENTS|convention|style|매뉴얼|manual", RegexOptions.IgnoreCase);
    // 대화 기록에 적힌 경로를 한 가지 꼴(C:/a/b.md)로 맞춘다. dir 이 있으면 상대 경로를 그 폴더 기준으로 푼다.
    static string NormDoc(string p, string dir) {
        if (string.IsNullOrWhiteSpace(p)) return null;
        p = Regex.Replace(p.Trim(), @"[\\/]+", "/");
        // 한 줄에 경로가 여러 개 이어져 잡혔으면 마지막 것만 쓴다.
        int c = p.LastIndexOf(":/"); if (c > 1) p = p.Substring(c - 1);
        if (Regex.IsMatch(p, "^/[a-zA-Z]/")) p = char.ToUpperInvariant(p[1]) + ":" + p.Substring(2);
        if (!Regex.IsMatch(p, "^[A-Za-z]:/")) {
            if (string.IsNullOrEmpty(dir) || p.StartsWith("/") || p.StartsWith("~") || p.Contains(":") || p.Contains("$")) return null;
            p = dir.Replace('\\', '/').TrimEnd('/') + "/" + p;
        }
        if (!p.EndsWith(".md", StringComparison.OrdinalIgnoreCase) || p.Length > 300) return null;
        try { p = System.IO.Path.GetFullPath(p).Replace('\\', '/'); } catch { return null; }
        p = char.ToUpperInvariant(p[0]) + p.Substring(1);
        // 계정 폴더(.claude-accounts/이름)는 기본 폴더(.claude)와 guides·skills·projects 를 함께 쓴다. 같은 파일이 두 번 나오지 않게 기본 폴더 쪽 경로로 맞춘다.
        string shared = Regex.Replace(p, @"/\.claude-accounts/[^/]+/", "/.claude/");
        try { if (shared != p && File.Exists(shared)) p = shared; } catch { }
        return p;
    }
    // 인계 목록에 넣지 않을 문서: 새 세션이 저절로 읽는 것과, 런처·Claude가 스스로 남기는 기록.
    static bool SkipDoc(string p) {
        string name = p.Substring(p.LastIndexOf('/') + 1);
        if (name.Equals("CLAUDE.md", StringComparison.OrdinalIgnoreCase) || name.Equals("MEMORY.md", StringComparison.OrdinalIgnoreCase)) return true;
        string b = (BaseDir ?? "").Replace('\\', '/').TrimEnd('/') + "/";
        if (b.Length > 1 && (p.StartsWith(b + "plans/", StringComparison.OrdinalIgnoreCase) || p.StartsWith(b + "handoff/", StringComparison.OrdinalIgnoreCase))) return true;
        if (Regex.IsMatch(p, @"/claude-cli-launcher[^/]*/(plans|handoff)/|/(AppData/Local/Temp|Temp/claude|node_modules|\.git|\.handoff|\.deps)/", RegexOptions.IgnoreCase)) return true;
        // Claude 설정 폴더 안에서는 사용자가 쓰는 문서 자리(맨 위, guides, rules, 메모리 등)만 본다. 대화 기록·플러그인·캐시는 뺀다.
        string rest = ConfigRest(p);
        if (rest != null && rest.Contains("/") && !Regex.IsMatch(rest, @"^(guides|rules|commands|agents|docs|output-styles)/|^projects/[^/]+/memory/", RegexOptions.IgnoreCase)) return true;
        return false;
    }
    // 사용자 홈의 Claude 설정 폴더(~/.claude, ~/.claude-accounts/이름, CLAUDE_CONFIG_DIR) 안이면 그 안쪽 경로를, 아니면 null.
    // 프로젝트 안의 .claude(작업본 .claude/worktrees 등)는 설정 폴더가 아니다. 예전에는 경로 어디든 /.claude/ 가 있으면 걸려 작업본 문서가 모두 빠졌다(감사 A13).
    internal static string ConfigRest(string p) {
        try {
            string home = (Environment.GetFolderPath(Environment.SpecialFolder.UserProfile) ?? "").Replace('\\', '/').TrimEnd('/');
            if (home.Length > 0) {
                var m = Regex.Match(p, "^" + Regex.Escape(home) + @"/\.claude(?:-accounts/[^/]+)?/(.*)$", RegexOptions.IgnoreCase);
                if (m.Success) return m.Groups[1].Value;
            }
            string ch = (Scanner.ClaudeHome ?? "").Replace('\\', '/').TrimEnd('/') + "/";
            if (ch.Length > 1 && p.StartsWith(ch, StringComparison.OrdinalIgnoreCase)) return p.Substring(ch.Length);
        } catch { }
        return null;
    }
    // 스킬 파일: SKILL.md, 설정 폴더·프로젝트 .claude 아래 skills·plugins, SKILL.md 가 있는 스킬 폴더 안의 참고 문서.
    // 예전에는 경로에 /skills/ 만 있어도 빼서 docs/skills/design.md 같은 일반 문서도 빠졌다(감사 D2).
    internal static bool IsSkillFile(string p) {
        string name = p.Substring(p.LastIndexOf('/') + 1);
        if (name.Equals("SKILL.md", StringComparison.OrdinalIgnoreCase)) return true;
        if (Regex.IsMatch(p, @"/\.(?:claude|agents)(?:-accounts/[^/]+)?/(?:skills|plugins)/", RegexOptions.IgnoreCase)) return true;
        // skills 아래에서 이 파일의 폴더부터 위로 올라가며 SKILL.md 를 찾는다. skills/분류/스킬 처럼 분류 폴더가 낀 스킬도 잡는다(독립 검수 8번).
        int k = p.LastIndexOf("/skills/", StringComparison.OrdinalIgnoreCase);
        if (k < 0) return false;
        try { for (string d = p.Substring(0, p.LastIndexOf('/')); d.Length > k + 7; d = d.Substring(0, d.LastIndexOf('/'))) if (File.Exists(d + "/SKILL.md")) return true; } catch { }
        return false;
    }
    // 규칙으로 올려도 되는 자리: 설정 폴더(~/.claude 등)나 이 프로젝트 폴더 안. 그 밖에서 읽기만 한 문서는 이름이 규칙 같아도 참고 문서로 둔다(감사 S15).
    // 규칙 파일의 적용 범위(맨 위 15줄 안 '적용 범위: 전역 | 프로젝트 <폴더 이름>, … | 세션 <id> | 기록'). 표시가 없으면 자리로 정한다.
    // 다른 프로젝트·세션 예외·기록 파일은 새 세션이 '모두 읽고 지킬' 규칙 목록에 올리지 않는다. 범위가 다르면 충돌이 아니라 해당이 없는 것이다.
    static readonly Regex ReScope = new Regex(@"^\s*(?:[-*>]\s*)?\**적용\s*범위\**\s*[:：]\s*\**\s*(.+)", RegexOptions.None, ReLimit);
    internal static bool RuleInScope(string p, string dir, out string label) {
        label = "전역";
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var bases = ProjectBases(dir);
        if (!string.IsNullOrEmpty(dir)) {
            string d = dir.Replace('\\', '/').TrimEnd('/');
            int wt = d.IndexOf("/.claude/worktrees/", StringComparison.OrdinalIgnoreCase); if (wt > 0) d = d.Substring(0, wt);
            names.Add(System.IO.Path.GetFileName(d));
            var gm = Regex.Match(d, @"^[A-Za-z]:/내 드라이브/AI작업/Claude/([^/]+)", RegexOptions.IgnoreCase); if (gm.Success) names.Add(gm.Groups[1].Value);
            // 정션 실제 위치의 프로젝트 이름도 이 프로젝트다(handoff.py rule_scope 의 names 와 같음).
            foreach (var b in bases) names.Add(System.IO.Path.GetFileName(b.TrimEnd('\\', '/')));
        }
        try {
            if (File.Exists(p)) {
                int n = 0;
                foreach (var line in File.ReadLines(p)) {
                    if (++n > 15) break;
                    var m = ReScope.Match(line); if (!m.Success) continue;
                    string v = m.Groups[1].Value.Trim().TrimEnd('*').Trim();
                    if (v.StartsWith("전역")) { label = "전역"; return true; }
                    if (v.StartsWith("기록")) { label = "기록(찾아볼 때만)"; return false; }
                    if (v.StartsWith("세션")) { label = "세션 예외"; return false; }
                    if (v.StartsWith("프로젝트")) {
                        string body = Regex.Split(v.Substring(4), @"\s\(|\s—")[0]; // 폴더 이름 뒤 ' (설명)'은 뺀다(폴더 이름 속 괄호는 앞에 빈칸이 없다)
                        var want = body.Split(new[] { ',', '、' }, StringSplitOptions.RemoveEmptyEntries).Select(w => w.Trim()).Where(w => w.Length > 0).ToList();
                        label = "프로젝트 " + string.Join(", ", want);
                        return names.Count == 0 || want.Any(w => names.Contains(w));
                    }
                }
            }
        } catch { }
        string q = p.Replace('\\', '/');
        var mm = Regex.Match(q, @"/projects/([^/]+)/memory/", RegexOptions.IgnoreCase);
        if (mm.Success && !string.IsNullOrEmpty(dir)) {
            label = "프로젝트 메모리";
            // G: 드라이브로 연 세션은 바탕화면 같은 이름 프로젝트의 메모리도 자기 것이다.
            var cands = new List<string> { System.IO.Path.GetFullPath(dir).TrimEnd('\\', '/') };
            foreach (var b in bases) cands.Add(System.IO.Path.GetFullPath(b).TrimEnd('\\', '/'));
            foreach (var nm in names) cands.Add(System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop", "Claude", nm));
            return cands.Any(c => string.Equals(Regex.Replace(c, "[^A-Za-z0-9]", "-"), mm.Groups[1].Value, StringComparison.OrdinalIgnoreCase));
        }
        var dm = Regex.Match(q, @"^[A-Za-z]:/Users/[^/]+/Desktop/Claude/([^/]+)/", RegexOptions.IgnoreCase);
        if (!dm.Success) dm = Regex.Match(q, @"^[A-Za-z]:/내 드라이브/AI작업/Claude/([^/]+)/", RegexOptions.IgnoreCase);
        if (dm.Success && names.Count > 0) { label = "프로젝트 " + dm.Groups[1].Value; return names.Contains(dm.Groups[1].Value); }
        // 표시가 없고 설정 폴더(~/.claude 등)도 이 프로젝트 폴더도 아닌 곳의 파일은 규칙으로 올리지 않는다(handoff.py rule_scope 와 같음, 20단계 ⑦, O-07 241줄).
        if (string.IsNullOrEmpty(dir) || ConfigRest(q) != null || TrustedRulePlace(q, dir)) return true;
        label = OutsideLabel;
        return false;
    }
    const string OutsideLabel = "범위 표시 없음(프로젝트·설정 폴더 밖)";
    internal static bool TrustedRulePlace(string p, string dir) {
        if (ConfigRest(p) != null) return true;
        if (string.IsNullOrEmpty(dir)) return false;
        string d = dir.Replace('\\', '/').TrimEnd('/') + "/";
        if (p.StartsWith(d, StringComparison.OrdinalIgnoreCase)) return true;
        // 정션 실제 위치·G:→바탕화면 프로젝트 안 파일도 이 프로젝트다(ProjectBases).
        foreach (var b in ProjectBases(dir)) { string bb = b.Replace('\\', '/').TrimEnd('/') + "/"; if (p.StartsWith(bb, StringComparison.OrdinalIgnoreCase)) return true; }
        // 작업본(.claude/worktrees/이름) 탭이면 원래 프로젝트 폴더도 이 프로젝트다.
        int wt = d.IndexOf("/.claude/worktrees/", StringComparison.OrdinalIgnoreCase);
        return wt > 0 && p.StartsWith(d.Substring(0, wt + 1), StringComparison.OrdinalIgnoreCase);
    }
    // 셸 명령에서 이 자리의 .md 경로가 쓰기 대상인지(>, >>, Set-Content, Add-Content, Out-File, tee) 본다. 아니면 읽은 것으로 친다(감사 D3).
    // cmdlet 과 경로 사이에는 -매개변수 [단순한 값] 만 올 수 있다. 괄호 속 Get-Content 나 따옴표 속 글에 든 경로는 쓰기 대상이 아니다(독립 검수 2번).
    static readonly Regex ReShellWrite = new Regex(@"(?:(?<![=\-\w""'/>])>>?|(?<=\s1)>>?|\b(?:Set-Content|Add-Content|Out-File|Tee-Object|tee)(?![\w-])(?:\s+-[\w:]+(?:\s+[\w.:$\\/~-]+)?)*)\s*[""']?$", RegexOptions.IgnoreCase, ReLimit);
    internal static bool ShellWrites(string s, int at) {
        int st = Math.Max(0, at - 160); string before = s.Substring(st, at - st);
        int cut = before.LastIndexOfAny(new[] { '\n', '\r', ';', '|' }); if (cut >= 0) before = before.Substring(cut + 1);
        try {
            var m = ReShellWrite.Match(before); if (!m.Success) return false;
            // 줄 맨 앞의 > 는 글 속 인용 표시일 수 있다. 앞에 명령이 있을 때만 쓰기로 본다.
            return !(m.Value.StartsWith(">") && before.Substring(0, m.Index).Trim().Length == 0);
        } catch (RegexMatchTimeoutException) { return false; }
    }
    // ReMdPath 는 한 번에 경로 둘을 잡을 수 있고 NormDoc 은 그 가운데 마지막 경로를 쓴다. 쓰기 판정도 마지막 경로의 자리에서 한다.
    static int LastPathAt(Match m) { string v = m.Value; int c = Math.Max(v.LastIndexOf(":/"), v.LastIndexOf(":\\")); return m.Index + (c > 1 ? c - 1 : 0); }
    static bool IsRuleDoc(string p) {
        // 작업 히스토리(지적·시도 기록)와 백업 폴더 문서는 이름에 '규칙'·'지침'이 있어도 규칙 목록에 올리지 않는다(제미나이 O-15 검토 3, O-10 '자동으로 넣지 않는다').
        if (Regex.IsMatch(p, "/작업히스토리/|/backup/|\\.bak[^/]*$", RegexOptions.IgnoreCase)) return false;
        return ReRuleName.IsMatch(p.Substring(p.LastIndexOf('/') + 1)) || Regex.IsMatch(p, "/(guides|rules)/", RegexOptions.IgnoreCase);
    }
    internal static string SkillPathFor(string name, string dir) {
        string n = (name ?? "").Trim(); int c = n.LastIndexOf(':'); if (c >= 0) n = n.Substring(c + 1);
        string home = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "skills", n, "SKILL.md");
        if (n.Length == 0 || n.IndexOfAny(System.IO.Path.GetInvalidFileNameChars()) >= 0) return home;
        try {
            var bases = ProjectBases(dir); // 정션 실제 위치의 프로젝트 스킬도 이 프로젝트 것으로 본다
            foreach (var b in bases)
                for (var d = new DirectoryInfo(b); d != null; d = d.Parent) { string p = System.IO.Path.Combine(d.FullName, ".claude", "skills", n, "SKILL.md"); if (File.Exists(p)) return p; }
            if (File.Exists(home)) return home;
            string desk = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop", "Claude");
            if (Directory.Exists(desk))
                foreach (var pd in Directory.GetDirectories(desk).OrderBy(x => x, StringComparer.OrdinalIgnoreCase)) { string p = System.IO.Path.Combine(pd, ".claude", "skills", n, "SKILL.md"); if (File.Exists(p)) return p; }
        } catch { }
        return home;
    }
    internal static Carry ScanCarry(string transcript, string dir) {
        var r = new Carry();
        if (string.IsNullOrEmpty(transcript) || !File.Exists(transcript)) return r;
        var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        var nameSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var fileSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase); var slashSet = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        // 값이 null 이면 목록에 넣지 않는 경로(없는 파일 등)다. 같은 경로를 다시 확인하지 않는다.
        var hits = new Dictionary<string, DocHit>(StringComparer.OrdinalIgnoreCase);
        int seq = 0;
        // sure: 파일 도구나 write()/edit() 호출로 쓴 것. 셸 명령에서 짐작한 쓰기는 sure 가 아니다.
        Action<string, bool, bool, bool> addDoc = (raw, wrote, rel, sure) => {
            string p = NormDoc(raw, rel ? dir : null); if (p == null) return;
            DocHit h;
            if (!hits.TryGetValue(p, out h)) {
                bool ok = false;
                try { ok = !IsSkillFile(p) && !SkipDoc(p) && File.Exists(p); } catch { }
                h = ok ? new DocHit { Path = p, Rule = IsRuleDoc(p) } : null;
                hits[p] = h;
            }
            if (h == null) return;
            h.Count++; h.Last = seq; if (wrote) { h.Wrote = true; if (sure) h.Sure = true; }
        };
        Action<string> addSkill = raw => {
            string p = Regex.Replace(raw, @"[\\/]+", "/").TrimEnd('/', '.', ',', ' ');
            if (Regex.IsMatch(p, "^/[a-zA-Z]/")) p = char.ToUpperInvariant(p[1]) + ":" + p.Substring(2);
            int k = p.IndexOf("/skills/", StringComparison.OrdinalIgnoreCase); if (k < 0) return;
            int e = p.IndexOf('/', k + 8); string skDir = e < 0 ? p : p.Substring(0, e);
            string shared = Regex.Replace(skDir, @"/\.claude-accounts/[^/]+/", "/.claude/");
            try { if (shared != skDir && File.Exists(shared + "/SKILL.md")) skDir = shared; if (File.Exists(skDir + "/SKILL.md")) fileSet.Add(skDir + "/SKILL.md"); } catch { }
        };
        // 문자열 하나에서 스킬과 문서 경로를 찾는다. 한 문자열이 시간을 넘기면 그 문자열만 건너뛴다.
        Action<string> scan = s => {
            if (string.IsNullOrEmpty(s)) return;
            try {
                foreach (Match m in ReSkillCall.Matches(s)) nameSet.Add(m.Groups[1].Value.Trim());
                foreach (Match m in ReSkillPath.Matches(s)) addSkill(m.Value);
                foreach (Match m in ReDocCall.Matches(s)) addDoc(m.Groups[2].Value, m.Groups[1].Value != "file", true, true);
                foreach (Match m in ReMdPath.Matches(s)) addDoc(m.Value, ShellWrites(s, LastPathAt(m)), false, false);
                if (s.IndexOf("lmsg.js", StringComparison.Ordinal) < 0) foreach (Match m in ReRelMd.Matches(s)) { string v = m.Groups[1].Value; if (v.IndexOf('*') >= 0) { foreach (var g in GlobMd(v, dir)) addDoc(g, false, false, false); } else addDoc(v, false, true, false); }
            } catch (RegexMatchTimeoutException) { }
        };
        Action<object> walk = null;
        walk = o => {
            var str = o as string; if (str != null) { scan(str); return; }
            var d = o as Dictionary<string, object>; if (d != null) { foreach (var v in d.Values) walk(v); return; }
            var arr = o as IEnumerable; if (arr != null) foreach (var v in arr) walk(v);
        };
        try {
            using (var fs = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
            using (var sr = new StreamReader(fs, Encoding.UTF8)) {
                string line;
                while ((line = sr.ReadLine()) != null) {
                    // 사용자가 /이름 으로 부른 스킬은 Skill 도구 호출 없이 사용자 줄에만 남는다.
                    bool slash = line.Contains("skill-format") && line.Contains("\"type\":\"user\"");
                    if (!slash && !line.Contains("\"tool_use\"")) continue;
                    Dictionary<string, object> o; try { o = ser.DeserializeObject(line) as Dictionary<string, object>; } catch { continue; }
                    if (slash && Str(o, "type") == "user") {
                        object mc = Get(o, "message", "content"); string ut = mc as string;
                        if (ut == null && mc is IEnumerable) ut = string.Join("\n", ((IEnumerable)mc).Cast<object>().Where(x => Str(x, "type") == "text").Select(x => Str(x, "text") ?? ""));
                        if (ut != null && ut.Length < 4000 && ut.Contains("<skill-format>true</skill-format>")) {
                            var sm = Regex.Match(ut, @"<command-name>/?([^<\r\n]{1,100})</command-name>");
                            if (sm.Success) slashSet.Add(sm.Groups[1].Value.Trim());
                        }
                    }
                    var content = Get(o, "message", "content") as IEnumerable; if (content == null || content is string) continue;
                    foreach (var it in content) {
                        var c = it as Dictionary<string, object>; if (c == null || Str(c, "type") != "tool_use") continue;
                        object input; c.TryGetValue("input", out input);
                        string tn = Str(c, "name"); seq++;
                        if (tn == "Skill") { string n = Str(input, "skill"); if (!string.IsNullOrEmpty(n)) nameSet.Add(n.Trim()); }
                        else if (tn == "Write" || tn == "Edit" || tn == "MultiEdit" || tn == "NotebookEdit" || tn == "Read") {
                            // 파일 도구는 경로만 본다. 파일 내용까지 훑으면 느리고, 내용 속 글자를 경로로 잘못 잡는다.
                            string fp = Str(input, "file_path") ?? Str(input, "notebook_path");
                            if (!string.IsNullOrEmpty(fp)) { try { foreach (Match m in ReSkillPath.Matches(fp)) addSkill(m.Value); } catch (RegexMatchTimeoutException) { } addDoc(fp, tn != "Read", true, true); }
                        }
                        else walk(input);
                    }
                }
            }
        } catch (Exception ex) { Log("handoff scan: " + ex.Message); }
        // 다른 프로젝트 범위 스킬은 새 세션에 다시 불러오게 하지 않는다(마루 스킬이 블로그 인계로 새는 길).
        // 스킬 파일 자리는 이 프로젝트 .claude/skills → 홈 .claude/skills → 다른 프로젝트 .claude/skills 순서로 찾는다(handoff.py _skill_path 와 같음, 20단계 ③).
        // 예전에는 홈만 봐서 다른 프로젝트로 옮긴 스킬(maru-shorts 등)이 '전역'으로 통과했다(O-03 88줄).
        string skl;
        nameSet.RemoveWhere(n => !RuleInScope(SkillPathFor(n, dir), dir, out skl));
        fileSet.RemoveWhere(f => !RuleInScope(f, dir, out skl));
        slashSet.RemoveWhere(n => !RuleInScope(SkillPathFor(n, dir), dir, out skl));
        r.Names.AddRange(nameSet.Take(20));
        r.Slash.AddRange(slashSet.Where(n => !nameSet.Contains(n)).Take(20));
        // 이름으로 다시 부를 수 있는 스킬은 파일 목록에서 뺀다.
        r.Files.AddRange(fileSet.Where(f => { string sk = System.IO.Path.GetFileName(System.IO.Path.GetDirectoryName(f)); return !nameSet.Contains(sk) && !slashSet.Contains(sk); }).Take(20));
        // 고친 것 먼저, 그다음 최근에 다룬 것 순서로 줄 세운 뒤 자른다. 처음 나온 순서로 자르면 최근 문서가 빠진다.
        var all = hits.Values.Where(h => h != null).OrderByDescending(h => h.Wrote).ThenByDescending(h => h.Last).ToList();
        // 이름만 규칙 같은 바깥 문서는 규칙 목록에 올리지 않고 작업 문서에 '참고만'으로 둔다. 파일 도구로 확실히 쓴 것만 예외다(셸 명령에서 짐작한 쓰기는 믿지 않는다).
        foreach (var h in all) if (h.Rule && !h.Sure && !TrustedRulePlace(h.Path, dir)) { h.Rule = false; h.Outside = true; }
        // 범위 표시 없는 바깥 문서는 '해당 없음'이 아니라 '참고만'으로 적는다(사용자가 따르라고 한 문서일 수 있다).
        foreach (var h in all) { string sl; if (h.Rule && !RuleInScope(h.Path, dir, out sl)) { h.Rule = false; h.Outside = true; h.Scope = sl == OutsideLabel ? null : sl; } }
        foreach (var h in all) { string sl; if (!h.Rule && h.Scope == null && Regex.IsMatch(h.Path.Replace('\\', '/'), "/projects/[^/]+/memory/", RegexOptions.IgnoreCase) && !RuleInScope(h.Path, dir, out sl)) h.Scope = "다른 프로젝트 메모리"; }
        var rules = all.Where(h => h.Rule).ToList(); var docs = all.Where(h => !h.Rule).ToList();
        r.Rules.AddRange(rules.Take(MaxRules)); r.RulesCut = Math.Max(0, rules.Count - MaxRules);
        r.Docs.AddRange(docs.Take(MaxDocs)); r.DocsCut = Math.Max(0, docs.Count - MaxDocs);
        return r;
    }
    // 사용자 메시지 원문: handoff.py snapshot 이 대화 기록에서 사용자 말을 요약 없이 떠 둔다. 인계 기록(모델 요약)에서 빠지는 반복 지적을 새 세션에 그대로 넘긴다.
    // 대화 기록에서 아직 켜져 있는 /goal 목표를 찾는다. 마지막 goal_status 가 met:false 이고 그 뒤에 /goal clear 가 없으면 켜진 것으로 본다.
    internal static string ActiveGoal(string transcript) {
        if (string.IsNullOrEmpty(transcript) || !File.Exists(transcript)) return null;
        var ser = new JavaScriptSerializer { MaxJsonLength = int.MaxValue };
        string cond = null;
        using (var fs = new FileStream(transcript, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete))
        using (var sr = new StreamReader(fs, Encoding.UTF8)) {
            string line;
            while ((line = sr.ReadLine()) != null) {
                if (line.Contains("\"goal_status\"")) {
                    try { var o = ser.DeserializeObject(line); object met = Get(o, "attachment", "met"); string c = Str(o, "attachment", "condition"); cond = (met is bool && (bool)met) ? null : c; } catch { }
                } else if (line.Contains("<command-name>/goal</command-name>") && line.Contains("\"type\":\"user\"")) {
                    // 사용자가 친 명령은 message.content 가 글 한 덩이다. 도구 결과 속에 인용된 '/goal clear' 글은 해제가 아니다(12-15 작동시험 K7).
                    string content = null;
                    try { var cobj = Get(ser.DeserializeObject(line), "message", "content"); content = cobj as string; var arr = cobj as object[]; if (content == null && arr != null) { var tsb = new StringBuilder(); foreach (var it in arr) { var d = it as Dictionary<string, object>; if (d != null && d.ContainsKey("type") && (d["type"] as string) == "text" && d.ContainsKey("text")) tsb.Append(d["text"] as string); } content = tsb.ToString(); } } catch { }
                    if (content == null) continue;
                    var m = Regex.Match(content, @"<command-args>([^<]*)</command-args>");
                    if (m.Success && Regex.IsMatch(m.Groups[1].Value.Trim(), "^(clear|off|stop)$", RegexOptions.IgnoreCase)) cond = null;
                }
            }
        }
        return CleanGoal(cond);
    }
    // 런처가 넣은 글(인계 지시·인계 기록 안내·편지)이 사용자가 쓰던 /goal 뒤에 붙어 저장된 일이 있다(O-12 4절 ⑥). 그 표시 앞까지만 사용자 원문이다. handoff.py clean_goal 과 같은 표시.
    static readonly string[] GoalTailMarks = { "[런처 인계]", "이전 세션에서 넘겨받은 인계 기록입니다", "[세션 메시지", "<<<HANDOFF", "[압축 뒤 복구]" };
    internal static string CleanGoal(string g) {
        if (string.IsNullOrWhiteSpace(g)) return null;
        int cut = g.Length;
        foreach (var m in GoalTailMarks) { int i = g.IndexOf(m, StringComparison.Ordinal); if (i >= 0 && i < cut) cut = i; }
        g = g.Substring(0, cut).Trim();
        return g.Length == 0 ? null : g;
    }
    // handoff.py snapshot 을 돌려 사용자 말 원문 파일을 만들고 그 경로와 글을 돌려준다. 실패하면 null.
    internal static string RunSnapshot(string transcript, string dir, out string snapPath) {
        snapPath = null;
        try {
            string py = Environment.ExpandEnvironmentVariables(@"%LOCALAPPDATA%\Programs\Python\Python311\python.exe");
            string hp = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude", "handoff", "handoff.py");
            if (!File.Exists(py) || !File.Exists(hp)) { HandoffLog("handoff snapshot: 파이썬 또는 handoff.py 가 없다 (" + py + ")"); return null; }
            string sid = System.IO.Path.GetFileNameWithoutExtension(transcript);
            var psi = new ProcessStartInfo(py, "-X utf8 \"" + hp + "\" snapshot --transcript \"" + transcript + "\" --sid \"" + sid + "\" --cwd \"" + (dir ?? "") + "\"") { UseShellExecute = false, CreateNoWindow = true, RedirectStandardOutput = true, StandardOutputEncoding = Encoding.UTF8 };
            string outp;
            using (var p = Process.Start(psi)) { outp = p.StandardOutput.ReadToEnd().Trim(); if (!p.WaitForExit(40000)) { try { p.Kill(); } catch { } HandoffLog("handoff snapshot: 40초 안에 끝나지 않음 " + transcript); return null; } }
            if (string.IsNullOrEmpty(outp) || !File.Exists(outp)) { HandoffLog("handoff snapshot: 원문 파일이 나오지 않음 (" + outp + ") " + transcript); return null; }
            snapPath = outp;
            return File.ReadAllText(outp, Encoding.UTF8);
        } catch (Exception ex) { HandoffLog("handoff snapshot: " + ex.Message); return null; }
    }
    // 원문 파일의 한 절(## 제목 ~ 다음 ## 앞).
    internal static string MdSection(string all, string head) {
        if (string.IsNullOrEmpty(all)) return null;
        int i = all.IndexOf("\n" + head); if (i < 0) return null;
        int s = all.IndexOf('\n', i + 1); if (s < 0) return null;
        int e = all.IndexOf("\n## ", s); string body = (e < 0 ? all.Substring(s) : all.Substring(s, e - s)).Trim();
        return body.Length == 0 ? null : body;
    }
    static readonly Regex ReAck = new Regex(@"^(진행(해|하자|하세요|해줘|해 줘)?|계속(해)?|ㅇㅇ|응|네|예|좋아|오케이|ok|okay|go|yes|그래|알겠어|고고|해|해줘)[.!~ ]*$", RegexOptions.IgnoreCase);
    internal static string VerbatimSection(string all, string snapPath) {
        if (string.IsNullOrEmpty(all)) return "";
        var blocks = Regex.Split(all, @"\n### ").Skip(1).ToList();
        var sb = new StringBuilder("\n## 사용자 지시 원문 (런처가 대화 기록에서 요약 없이 뽑음)\n\n");
        sb.Append("전체 원문: `" + snapPath + "` — 위 요약과 어긋나면 원문이 우선이다. 같은 지적이 여러 번 나온 것은 사용자가 가장 중요하게 여기는 것이다. 처음 의도는 맨 위 '고정 기준'에 있다.\n\n최근 것(아래가 가장 최근, '진행해' 같은 짧은 말은 뺌):\n\n");
        var kept = new List<string>();
        foreach (var b in blocks) {
            int nl = b.IndexOf('\n'); string ts = nl > 0 ? b.Substring(0, nl).Trim() : ""; string body = (nl > 0 ? b.Substring(nl + 1) : b).Trim().Replace("\r", "").Replace("\n", " ");
            if (body.Length < 12 || ReAck.IsMatch(body)) continue;
            if (body.Length > 900) body = body.Substring(0, 900) + " …";
            kept.Add("- [" + ts + "] " + body + "\n");
        }
        foreach (var k in kept.Skip(Math.Max(0, kept.Count - 12))) sb.Append(k);
        return sb.ToString();
    }
    // 정션(연결 폴더)의 실제 위치. .NET 4 에는 LinkTarget 이 없어 GetFinalPathNameByHandle 로 푼다. 정션이 아니면 그대로, 실패하면 null.
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern IntPtr CreateFileW(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr tmpl);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] static extern uint GetFinalPathNameByHandleW(IntPtr h, StringBuilder buf, uint len, uint flags);
    [DllImport("kernel32.dll", SetLastError = true)] static extern bool CloseHandle(IntPtr h);
    internal static string RealDir(string dir) {
        try {
            if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return null;
            IntPtr h = CreateFileW(dir, 0, 7, IntPtr.Zero, 3, 0x02000000, IntPtr.Zero); // 읽기 권한 없이 열기, FILE_FLAG_BACKUP_SEMANTICS(폴더)
            if (h == IntPtr.Zero || h == new IntPtr(-1)) return null;
            try {
                var sb = new StringBuilder(1024); uint n = GetFinalPathNameByHandleW(h, sb, 1024, 0);
                if (n == 0 || n >= 1024) return null;
                string p = sb.ToString();
                if (p.StartsWith(@"\\?\UNC\")) p = @"\\" + p.Substring(8); else if (p.StartsWith(@"\\?\")) p = p.Substring(4);
                return p.TrimEnd('\\');
            } finally { CloseHandle(h); }
        } catch { return null; }
    }
    // 이 폴더의 프로젝트 후보(handoff.py project_bases 와 같은 순서): 폴더 → 작업본 원래 폴더 → G:→바탕화면 같은 이름 → 정션 실제 위치 → 그 G:→바탕화면.
    // ile-house-reel(정션 → G: 블로그 영상 폴더)은 블로그 장부·규칙을 본다(사용자 16:20 "장부 2 … 블로그 폴더랑 통합해", O-15 7-3).
    internal static List<string> ProjectBases(string dir) {
        var cands = new List<string>();
        if (string.IsNullOrEmpty(dir)) return cands;
        string desk = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Desktop", "Claude");
        string d = dir.TrimEnd('\\', '/'); cands.Add(d);
        var m = Regex.Match(d, @"^(.*?)[\\/]\.claude[\\/]worktrees[\\/]"); if (m.Success) cands.Add(m.Groups[1].Value);
        m = Regex.Match(d, @"^[A-Za-z]:[\\/]내 드라이브[\\/]AI작업[\\/]Claude[\\/]([^\\/]+)"); if (m.Success) cands.Add(System.IO.Path.Combine(desk, m.Groups[1].Value));
        string rp = RealDir(d);
        if (rp != null && !string.Equals(System.IO.Path.GetFullPath(rp).TrimEnd('\\'), System.IO.Path.GetFullPath(d).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)) {
            cands.Add(rp);
            m = Regex.Match(rp, @"^[A-Za-z]:[\\/]내 드라이브[\\/]AI작업[\\/]Claude[\\/]([^\\/]+)"); if (m.Success) cands.Add(System.IO.Path.Combine(desk, m.Groups[1].Value));
        }
        return cands.Distinct(StringComparer.OrdinalIgnoreCase).ToList();
    }
    // 프로젝트 폴더에서 위로 올라가며 파일을 찾는다. 작업본(.claude/worktrees)·구글 드라이브 연결 폴더·정션은 바탕화면 프로젝트도 본다(ProjectBases).
    internal static string FindUp(string dir, string name) {
        if (string.IsNullOrEmpty(dir)) return null;
        var cands = ProjectBases(dir);
        foreach (var c in cands) {
            try { for (var d = new DirectoryInfo(c); d != null; d = d.Parent) { string p = System.IO.Path.Combine(d.FullName, name); if (File.Exists(p)) return p; } } catch { }
        }
        return null;
    }
    // 인계 기록 맨 위 '고정 기준': 모델 요약이 아니라 파일에서 직접 뽑는다. 처음 의도(원문 파일), 지금 플랜(복사된 새 플랜), 확정기준.md 의 기다리는 결정.
    static readonly Regex PlanHistRe = new Regex(@"^\s*(?:[-*]\s*)?작업\s*히스토리\s*[:：]\s*(.+?)\s*$", RegexOptions.Multiline);
    // 한 줄이 '작업 히스토리: <경로>' 이면 경로를, 아니면 null. 백틱 안이 있으면 그것만 쓰고(뒤에 '(진행)' 같은 말이 붙어도),
    // 경로처럼 보일 때만(폴더 구분자나 .md) 받는다. '- 작업 히스토리: 파일 나누기' 같은 진짜 세부 요구는 건드리지 않는다.
    internal static string PlanHistValue(string line) {
        var m = PlanHistRe.Match(line ?? "");
        if (!m.Success) return null;
        string v = m.Groups[1].Value.Trim();
        var q = Regex.Match(v, "`([^`]+)`"); if (q.Success) v = q.Groups[1].Value;
        v = v.Trim().Trim('\'', '"').Trim();
        if (v.Length == 0 || !(v.Contains("/") || v.Contains("\\") || v.EndsWith(".md", StringComparison.OrdinalIgnoreCase))) return null;
        return v.Replace('\\', '/');
    }
    internal static string PlanHistory(string planText) {
        if (string.IsNullOrEmpty(planText)) return null;
        foreach (var l in planText.Replace("\r", "").Split('\n')) { string v = PlanHistValue(l); if (v != null) return v; }
        return null;
    }
    // 인계 고정 기준의 플랜 부분(M1): 앞 3,000자로 자르면 1만 자대 플랜은 요구와 끝난 단계만 남고 [진행]·[대기]가 잘렸다(fafe42fa 11,829자).
    // 요구 줄과 세부 요구 → 진행 → 대기 → 승인 전 → 완료 순으로 넣고, 넘치면 그 묶음에서 몇 개를 줄였는지 적는다. 인계 기록은 파일이라 한도를 7,000자로 둔다.
    internal static string PlanDigest(string planText, int max) {
        var needs = new List<string>(); var steps = new List<Tuple<string, string>>();
        var indents = new List<int>(); var extras = new Dictionary<int, List<string>>(); // 단계 번호 없는 딸린 줄(★·①~⑥·불릿). 진행 단계 것만 함께 넣는다(M-1)
        string need = null; bool inNeed = false;
        foreach (var raw in planText.Replace("\r", "").Split('\n')) {
            var line = raw.TrimEnd(); if (line.Trim().Length == 0) continue;
            if (PlanHistValue(line) != null) continue;
            if (need == null && Regex.IsMatch(line, @"^\s*(?:[-*]\s*)?(?:요구|사용자 요구|핵심 플랜)\s*[:：]\s*\S")) { need = line.Trim(); inNeed = true; continue; }
            if (inNeed && Regex.IsMatch(line, @"^\s*[-*•]\s+\S")) { needs.Add(line); continue; }
            inNeed = false;
            var ms = ReStep.Match(line); if (!ms.Success) { if (steps.Count > 0) { int ind = line.Length - line.TrimStart().Length, j = steps.Count - 1; for (int k = steps.Count - 1; k >= 0; k--) if (indents[k] < ind) { j = k; break; } List<string> el; if (!extras.TryGetValue(j, out el)) extras[j] = el = new List<string>(); el.Add(line); } continue; } // 딸린 줄은 자기보다 덜 들여 쓴 가장 가까운 앞 단계에 붙인다
            string tag = ms.Groups[3].Success ? ms.Groups[3].Value : ms.Groups[4].Success ? ms.Groups[4].Value : null;
            steps.Add(Tuple.Create(NormState(tag) ?? "대기", line)); indents.Add(ms.Groups[1].Length);
        }
        var sb = new StringBuilder("```\n"); int left = max;
        Action<string> add = s => { sb.Append(s).Append('\n'); left -= s.Length + 1; };
        if (need != null) add(need.Length > 600 ? Cut(need, 600) + " …" : need);
        int nCut = 0;
        foreach (var n in needs) { string s = n.Length > 500 ? Cut(n, 500) + " …" : n; if (left - s.Length < max / 2) { nCut++; continue; } add(s); }
        if (nCut > 0) add("  - …세부 요구 " + nCut + "줄 줄임(플랜 파일에)");
        foreach (var g in new[] { Tuple.Create("진행", "진행 중"), Tuple.Create("대기", "남은 단계"), Tuple.Create("승인전", "끝냈지만 사용자 승인 전 — 다시 하지 않는다"), Tuple.Create("완료", "끝난 단계 — 다시 하지 않는다") }) {
            var li = Enumerable.Range(0, steps.Count).Where(i => steps[i].Item1 == g.Item1).ToList(); var ls = li.Select(i => steps[i].Item2).ToList(); if (ls.Count == 0) continue;
            add("# " + g.Item2 + " " + ls.Count + "개"); int shown = 0;
            foreach (var l in ls) {
                string s = l.Length > 300 ? Cut(l, 300) + " …" : l; if (left - s.Length < 200) break; add(s); shown++;
                List<string> el; if (g.Item1 == "진행" && extras.TryGetValue(li[shown - 1], out el)) { int en = 0; foreach (var e in el.Take(10)) { string es = e.Length > 300 ? Cut(e, 300) + " …" : e; if (left - es.Length < max / 3) break; add(es); en++; } if (en < el.Count) add("      (이 단계에 딸린 줄 " + (el.Count - en) + "개 더 있음 — 플랜 파일에서 이 단계 아래를 끝까지 읽는다)"); }
            }
            if (shown < ls.Count) add("  …외 " + (ls.Count - shown) + "개(플랜 파일에)");
        }
        if (steps.Count == 0 && need == null) { string t = planText.Trim(); add(t.Length > max - 100 ? t.Substring(0, max - 100) + "\n…" : t); }
        return sb.Append("```\n").ToString();
    }
    // 인계 때 생긴 문제를 남기는 기록. 실제 런처는 LogPath 가 비어 있어(--shot 때만) Log() 가 아무것도 남기지 않았다(S6). 이 기록은 늘 쓴다.
    internal static void HandoffLog(string s) {
        try { string d = System.IO.Path.Combine(BaseDir, "logs"); Directory.CreateDirectory(d); File.AppendAllText(System.IO.Path.Combine(d, "handoff.log"), DateTime.Now.ToString("yyyy-MM-dd HH:mm:ss ") + s + "\r\n", new UTF8Encoding(false)); } catch { }
        Log(s);
    }
    // 이 프로세스가 켜질 때의 exe 파일 시각(빌드 시각). 실제 런처 인계 5번에 고정 기준이 없던 까닭은 프로세스(09:00 시작)가 그 코드(09:06 빌드) 전의 빌드로 계속 돈 것이었다(S6).
    public static DateTime StartBuild = DateTime.MinValue; public static string StartExe;
    internal static string StaleBuildNote() {
        try {
            if (StartExe == null || StartBuild == DateTime.MinValue || !File.Exists(StartExe)) return null;
            var now = File.GetLastWriteTime(StartExe);
            return now > StartBuild.AddSeconds(2) ? "이 런처는 옛 빌드로 돌고 있다(켤 때 exe " + StartBuild.ToString("MM-dd HH:mm:ss") + ", 지금 디스크 exe " + now.ToString("MM-dd HH:mm:ss") + "). 새 인계 코드를 쓰려면 런처를 다시 켜야 한다." : null;
        } catch { return null; }
    }
    // FixedTop 을 감싼다: 실패하거나 처음 의도 원문을 못 넣었으면 조용히 넘어가지 않고 경고(warn)를 돌려준다. 인계 기록 맨 위와 logs/handoff.log 에 남긴다(S6).
    internal static string BuildTop(string snapAll, string newPlanPath, string planText, string dir, out bool pending, out string warn) {
        pending = false; warn = null; string top = "";
        var w = new List<string>();
        try {
            if (Environment.GetEnvironmentVariable("CLAUDE_LAUNCHER_FAULT") == "fixedtop") throw new InvalidOperationException("시험용 고장(CLAUDE_LAUNCHER_FAULT=fixedtop)");
            top = FixedTop(snapAll, newPlanPath, planText, dir, out pending);
        } catch (Exception ex) {
            w.Add("고정 기준(처음 의도·지금 플랜·확정 기준)을 만들지 못했다: " + ex.GetType().Name + ": " + ex.Message + ". 처음 의도는 원문 파일(snapshots)과 플랜 파일을 직접 읽는다");
            try { string led = FindUp(dir, "확정기준.md"); if (led != null) { string wt = MdSection("\n" + File.ReadAllText(led, Encoding.UTF8), "## 기다리는 결정"); pending = wt != null && Regex.IsMatch(wt, @"^\s*(?:[-*]|\d+[.)])\s*(?!\(?\s*(?:현재|아직|해당|그\s*밖에는|아직\s*옮긴\s*것)?\s*없음|\([\d:./ -]*(?:답\s*받음|답함)|\((?:완료|해결|승인|끝)[\s\d:./-]*\)|~~)\S", RegexOptions.Multiline); } } catch { }
        }
        if (string.IsNullOrEmpty(snapAll)) w.Add("사용자 원문 파일(handoff.py snapshot)을 만들지 못해 '처음 의도'가 비었다. 대화 기록에서 사용자 첫 지시를 직접 찾는다");
        else if (!Regex.IsMatch(snapAll, @"## 처음 의도[^\n]*\n\s*- \[")) w.Add("사용자 원문 파일은 있으나 '처음 의도' 절이 비었다. 원문 파일의 사용자 메시지 원문과 플랜 '요구:' 줄을 본다");
        string stale = StaleBuildNote(); if (stale != null) w.Add(stale);
        if (w.Count > 0) warn = string.Join(" / ", w);
        return top;
    }
    // 인계 뒤 새 세션 첫 지시(S2: 사용자 12-14 20:07 '걸린 단계만 멈춤'). 기다리는 결정이 있어도 프로젝트 전체를 멈추지 않는다.
    internal static string FirstInstruction(string path, string newPlan, bool pending) {
        return "이전 세션에서 넘겨받은 인계 기록입니다: " + path + " — 1) 이 파일을 끝까지 읽는다. 맨 위 '0. 고정 기준'(처음 의도·지금 플랜·확정 기준)이 아래 모델 요약보다 우선이다. 이 세션 플랜 파일은 " + newPlan + " 이다. 2) '규칙·지침 파일'은 모두 읽고 '쓴 스킬'은 다시 불러온다. '작업 문서'는 남은 일에 필요한 것만 읽는다. 3) 사용자에게 '처음 의도 / 끝난 일(사용자 승인한 것만) / 바로 할 다음 단계'를 3~5줄로 보여 준다. "
            + (pending ? "답을 기다리는 결정이 있다. 그 결정을 짧게 알리고(무엇을 기다리는지, 어느 단계가 걸리는지), 그 결정이 있어야 하는 단계만 멈춘다. 결정과 상관없는 남은 단계는 이어서 진행한다. 답에 따라 내용·구성·표현을 다시 쓰거나 바꿔야 하는 단계는 모두 멈춘다(이름·말투·언어·독자처럼 여러 단계에 걸치면 해당 단계 전부) — 나중에 고치자며 지금 값으로 미리 쓰지 않고, 걸렸는지 애매한 단계도 멈추고 묻는다. 끝난 일은 다시 하지 않는다."
                       : "답을 기다리는 결정이 없으면 그 다음 단계를 이어서 진행한다. 끝난 일은 다시 하지 않는다.")
            + " '문서에 아직 반영하지 못한 것'은 프로젝트 안 작업 문서면 적어 넣고, 지침 파일(CLAUDE.md, .claude 폴더 안 파일, 스킬, 훅, 설정, 메모리)이나 프로젝트 밖 파일이면 무엇을 넣을지 보여 주고 승인받은 뒤에 적는다. 삭제·배포·에이전트 띄우기처럼 확인이 필요한 일은 먼저 묻는다. 돈이 드는 일·삭제·발행·커밋·실제 런처 재시작은 지금처럼 사용자 승인 뒤에만 한다.";
    }
    internal static string FixedTop(string snapAll, string newPlanPath, string planText, string dir, out bool pendingDecision) {
        pendingDecision = false;
        var sb = new StringBuilder("# 0. 고정 기준 (런처가 파일에서 직접 뽑음 · 아래 모델 요약과 다르면 이쪽이 우선)\n\n");
        string origin = MdSection(snapAll, "## 처음 의도");
        sb.Append("## 처음 의도 (사용자 원문, 인계 체인 맨 앞부터)\n\n" + (origin == null ? "- 찾지 못함\n" : (origin.Length > 4500 ? origin.Substring(0, 4500) + " …" : origin) + "\n"));
        sb.Append("\n## 지금 플랜 (이 세션 플랜 파일: `" + newPlanPath + "`)\n\n");
        if (string.IsNullOrWhiteSpace(planText)) sb.Append("- 없음\n");
        else sb.Append(PlanDigest(planText, 7000) + "[완료]라도 사용자 승인이 없던 것은 승인 대기로 본다.\n");
        string led = FindUp(dir, "확정기준.md");
        if (led != null) {
            string lt = ""; try { lt = File.ReadAllText(led, Encoding.UTF8); } catch { }
            string wait = MdSection("\n" + lt, "## 기다리는 결정");
            pendingDecision = wait != null && Regex.IsMatch(wait, @"^\s*(?:[-*]|\d+[.)])\s*(?!\(?\s*(?:현재|아직|해당|그\s*밖에는|아직\s*옮긴\s*것)?\s*없음|\([\d:./ -]*(?:답\s*받음|답함)|\((?:완료|해결|승인|끝)[\s\d:./-]*\)|~~)\S", RegexOptions.Multiline) /* 괄호 줄은 답 받음·완료 표시만 빼고, 번호 목록도 결정으로 센다. '현재 없음'·지운 줄(~~)은 뺀다(12-15 작동시험 K8) */;
            // 장부 본문(기다리는 결정·이 프로젝트에서 읽을 것 포함)은 새 세션 시작 때 handoff.py 훅이 넣는다. 여기서 다시 옮겨 적으면 같은 글이 두 번 들어간다(O-12 4절 ①).
            // 기다리는 결정이 있는지는 여기서도 읽어 첫 지시와 /goal 다시 켜기를 정한다(pendingDecision).
            sb.Append("\n## 확정 기준 장부: `" + led.Replace('\\', '/') + "`\n\n본문은 세션 시작 때 훅이 넣는다(여기에 다시 옮기지 않음). 기다리는 결정: " + (pendingDecision ? "있음 — 장부 '## 기다리는 결정' 절부터 본다. 그 결정이 필요한 단계만 멈추고 나머지 남은 단계는 계속한다. 답에 따라 내용·구성·표현을 다시 쓰거나 바꿔야 하는 단계는 모두 멈춘다(이름·말투·언어·독자처럼 여러 단계에 걸치면 해당 단계 전부) — 나중에 고치자며 지금 값으로 미리 쓰지 않고, 걸렸는지 애매한 단계도 멈추고 묻는다." : "없음") + "\n");
        }
        // 작업 히스토리는 경로만 넘긴다(본문 자동 주입 없음, O-10 1-1, 20단계 ⑧). 플랜 '작업 히스토리:' 줄이 있으면 그 건 파일,
        // 없으면 프로젝트 작업히스토리/목록.md (guides/작업-히스토리.md 4절, 제미나이 결과 검토 7).
        string hp = PlanHistory(planText);
        if (hp != null) sb.Append("\n## 작업 히스토리 (경로만, 자동으로 읽지 않음)\n\n- `" + hp + "` — 이어 하는 작업 건 파일(플랜 '작업 히스토리:' 줄)" + (File.Exists(hp) ? "" : " · 파일이 아직 없음") + ". 지적·시도 기록이 필요할 때 이 파일만 읽는다.\n");
        else {
            string hist = FindUp(dir, System.IO.Path.Combine("작업히스토리", "목록.md"));
            if (hist != null) sb.Append("\n## 작업 히스토리 (경로만, 자동으로 읽지 않음)\n\n- `" + hist.Replace('\\', '/') + "` — 이어 하는 작업의 지적·시도 기록이 필요할 때 이 목록에서 그 건 파일만 찾아 읽는다.\n");
        }
        return sb.ToString() + "\n";
    }
    // 뒤에서 max 자 안쪽만 남기되 줄 머리('- [시각]')부터 자른다(제미나이 결과 검토 5). 한 줄이 max 보다 길면 그 줄 끝부분만.
    internal static string TailLines(string s, int max) {
        if (s == null || s.Length <= max) return s;
        int cut = s.IndexOf('\n', s.Length - max);
        return cut >= 0 && cut + 1 < s.Length ? "…(앞은 원문 파일에)\n" + s.Substring(cut + 1) : s.Substring(s.Length - max);
    }
    internal static string SkillSection(string transcript, string dir, string snapAll = null, string snapPath = null) {
        var c = ScanCarry(transcript, dir);
        var sb = new StringBuilder("\n## 규칙·지침 파일 (런처가 대화 기록에서 찾음)\n\n");
        if (c.Rules.Count == 0) sb.Append("- 찾지 못함\n");
        else {
            sb.Append("이전 세션에서 읽거나 고친 규칙·지침·요령 문서. 이어 가기 전에 모두 읽고 지킨다.\n\n");
            foreach (var h in c.Rules) sb.Append("- `" + h.Path + "` — " + (h.Wrote ? "이전 세션에서 고침" : "이전 세션에서 읽음") + "\n");
            if (c.RulesCut > 0) sb.Append("- (오래된 " + c.RulesCut + "개는 줄임)\n");
        }
        sb.Append("\n## 작업 문서 (런처가 대화 기록에서 찾음)\n\n");
        if (c.Docs.Count == 0) sb.Append("- 찾지 못함\n");
        else {
            sb.Append("이전 세션에서 만들거나 고치거나 읽은 문서(.md). 고친 것 먼저, 그다음 최근에 다룬 것 순서다. 전부 읽지 말고 남은 일에 필요한 것부터 읽는다.\n\n");
            foreach (var h in c.Docs) sb.Append("- `" + h.Path + "` — " + (h.Wrote ? "만들거나 고침" : "읽음") + (h.Scope != null ? " (적용 범위: " + h.Scope + " — 이 프로젝트·세션에는 해당 없어 규칙 목록에 올리지 않았다. 다시 읽고 따르지 않는다)" : h.Outside ? " (프로젝트 밖 문서라 규칙 목록에 올리지 않았다. 사용자가 따르라고 한 문서가 아니면 참고만 한다)" : "") + "\n");
            if (c.DocsCut > 0) sb.Append("- (오래된 " + c.DocsCut + "개는 줄임)\n");
        }
        sb.Append(VerbatimSection(snapAll, snapPath));
        // 받은 편지·보낸 편지도 원문 파일에서 옮긴다. 다른 탭·외부 총괄이 맡긴 일이 모델 요약에서 빠지지 않게(20단계 ②). 사용자 말과 섞지 않는다.
        string lettersIn = MdSection(snapAll, "## 받은 편지 원문"), lettersOut = MdSection(snapAll, "## 보낸 편지");
        if (lettersIn != null && !lettersIn.StartsWith("- 없음")) sb.Append("\n## 받은 편지 (런처가 원문 파일에서 옮김 · 다른 탭·외부 총괄이 보낸 것, 사용자 말 아님)\n\n" + TailLines(lettersIn, 6000) + "\n");
        if (lettersOut != null && !lettersOut.StartsWith("- 없음")) sb.Append("\n## 보낸 편지 (이전 세션이 lmsg 로 보낸 것)\n\n" + TailLines(lettersOut, 3000) + "\n");
        sb.Append("\n## 쓴 스킬 (런처가 대화 기록에서 찾음)\n\n");
        if (c.Names.Count == 0 && c.Slash.Count == 0 && c.Files.Count == 0) { sb.Append("- 찾지 못함\n"); return sb.ToString(); }
        foreach (var n in c.Names) sb.Append("- `" + n + "` — Skill 도구로 다시 불러온다\n");
        foreach (var n in c.Slash) sb.Append("- `" + n + "` — 사용자가 /" + n + " (으)로 불렀다. Skill 도구로 다시 불러오고, 도구로 부를 수 없는 스킬이면 사용자에게 다시 입력해 달라고 한다\n");
        foreach (var f in c.Files) sb.Append("- `" + f + "` — 이 프로젝트 스킬 목록에 없을 수 있으니 이 파일을 직접 읽는다\n");
        return sb.ToString();
    }
    // 인계 문서를 훑는 중에 닫은 탭. tabs에서 빠지므로 따로 들고 있어야 60초 한도와 창을 닫을 때 저장이 이 탭에도 듣는다.
    readonly List<TermTab> closedScans = new List<TermTab>();
    void CheckHandoffs() {
        closedScans.RemoveAll(x => !x.HandoffScanning);
        foreach (var t in tabs.Concat(closedScans).ToList()) {
            if (!t.HandoffWaiting) continue;
            if (t.HandoffScanning) {
                // 훑기가 끝나지 않으면(응답 없는 드라이브의 기록 등) 탭이 인계 중에 걸려 남는다. 60초를 넘기면 문서 목록 없이 마친다(독립 검수 7번).
                // 훑는 중에 닫은 탭도 같다. 닫은 탭은 기록만 남기고 새 세션은 열지 않는다(FinishHandoff).
                if ((DateTime.Now - t.HandoffScanAt).TotalSeconds > 60) { HandoffLog("handoff: scan timeout (60초) " + t.Title); FinishHandoff(t, t.HandoffScanId, t.HandoffBody ?? "", ScanGaveUp); }
                continue;
            }
            if (!tabs.Contains(t)) continue;
            string text = null;
            try { text = ReadHandoff(t); } catch (Exception ex) { HandoffLog("handoff read error: " + ex.Message); }
            if (text != null) {
                // 대화 기록 훑기(SkillSection)는 기록이 크면 몇 초 걸린다. UI 스레드에서 돌리면 런처 전체가 멈추므로 뒤에서 돌리고(감사 A08),
                // 끝나면 UI 스레드로 돌아와 새 탭을 연다. 그동안 HandoffWaiting을 그대로 두어 이 탭에 편지가 들어가지 않게 한다.
                t.HandoffScanning = true; t.HandoffScanAt = DateTime.Now; t.HandoffBody = text;
                var tab = t; string transcript = t.HandoffTranscript, tdir = t.Dir, body = text; int sid = ++t.HandoffScanId;
                ThreadPool.QueueUserWorkItem(delegate {
                    string sec, snapPath = null, snapAll = null;
                    try { snapAll = RunSnapshot(transcript, tdir, out snapPath); } catch { }
                    try { sec = SkillSection(transcript, tdir, snapAll, snapPath); } catch (Exception ex) { HandoffLog("handoff scan error: " + ex.Message); sec = ""; }
                    string goal = null; try { goal = ActiveGoal(transcript); } catch { }
                    tab.HandoffSnap = snapAll;
                    if (goal != null) sec += "\n## 켜져 있던 목표 (/goal)\n\n이전 세션에서 사용자가 켠 목표다. 런처가 새 세션 첫 차례가 끝나면 같은 문구로 /goal 을 다시 켠다. 원문:\n\n> " + goal.Replace("\n", "\n> ") + "\n";
                    w.Dispatcher.BeginInvoke(new Action(() => FinishHandoff(tab, sid, body, sec, goal)));
                });
            } else if ((DateTime.Now - t.HandoffAt).TotalMinutes > 15) {
                t.HandoffWaiting = false;
                status.Text = "15분 동안 인계 기록이 나오지 않아 기다리기를 멈췄습니다";
                Log("handoff: timeout");
                RenderPanel(true);
            }
        }
    }
    const string ScanGaveUp = "\n## 규칙·지침 파일, 작업 문서, 쓴 스킬\n\n- 대화 기록 훑기가 60초 안에 끝나지 않아 런처가 목록을 만들지 못했다.\n";
    string SaveHandoffFile(TermTab t, string id, string oldId, string text, string section, string top = "", string warn = null) {
        string dir = System.IO.Path.Combine(BaseDir, "handoff");
        Directory.CreateDirectory(dir);
        string path = System.IO.Path.Combine(dir, DateTime.Now.ToString("yyyyMMdd-HHmmss") + "-" + id.Substring(0, 8) + ".md");
        text = Regex.Replace(text, @"^\s*#\s+[^\n]*\n", "");
        // 경고는 맨 위 한 줄로(S6). 런처 빌드 시각도 적어, 옛 빌드로 만든 기록인지 나중에 가릴 수 있게 한다.
        File.WriteAllText(path, "# 인계 기록\n\n" + (warn != null ? "> [인계 경고] " + warn.Replace("\n", " ") + "\n\n" : "") + "- 프로젝트 폴더: " + t.Dir + "\n- 이전 세션: " + oldId + "\n- 만든 때: " + DateTime.Now.ToString("yyyy-MM-dd HH:mm") + (StartBuild != DateTime.MinValue ? "\n- 런처 빌드: " + StartBuild.ToString("yyyy-MM-dd HH:mm") : "") + "\n\n" + top + (top.Length > 0 ? "\n# 이전 세션이 쓴 인계 요약 (모델 요약 · 위 고정 기준과 다르면 위를 따른다)\n\n" : "") + text + "\n" + section, new UTF8Encoding(false));
        return path;
    }
    // 인계 문서를 훑는 중에 창을 닫으면 뒤에서 돌던 훑기가 같이 끝난다. 받아 둔 인계 본문만이라도 저장한다(독립 검수 7번). 훑는 중에 닫은 탭도 저장한다.
    void SaveScanningHandoffs() {
        foreach (var t in tabs.Concat(closedScans)) if (t.HandoffScanning && t.HandoffBody != null) {
            try { Log("handoff: saved on close " + SaveHandoffFile(t, Guid.NewGuid().ToString(), Str(t.St, "session_id") ?? t.SessionId, t.HandoffBody, "")); } catch { }
            t.HandoffScanning = false;
        }
        closedScans.Clear();
    }
    void FinishHandoff(TermTab t, int scanId, string text, string section, string goal = null) {
        // 시간 한도로 이미 마쳤거나 그 뒤에 새 인계가 시작됐으면, 늦게 끝난 훑기의 결과는 버린다.
        if (!t.HandoffScanning || t.HandoffScanId != scanId) return;
        t.HandoffScanning = false; t.HandoffWaiting = false; t.HandoffBody = null; closedScans.Remove(t);
        string id = Guid.NewGuid().ToString();
        string oldId = Str(t.St, "session_id") ?? t.SessionId;
        // 새 세션의 플랜 파일을 이전 세션 플랜으로 미리 만들어 둔다. 없으면 새 세션이 첫 단계에서 플랜을 읽다 '파일 없음' 오류를 내고, 오른쪽 플랜 칸도 빈다.
        string pd = System.IO.Path.Combine(BaseDir, "plans"), newPlan = System.IO.Path.Combine(pd, id + ".md"), planText = null;
        try {
            string oldPlan = System.IO.Path.Combine(pd, (oldId ?? "") + ".md");
            if (oldId != null && SafeId(oldId) && File.Exists(oldPlan)) { planText = File.ReadAllText(oldPlan, Encoding.UTF8); if (!File.Exists(newPlan)) File.Copy(oldPlan, newPlan); }
        } catch (Exception ex) { HandoffLog("handoff plan copy: " + ex.Message); }
        bool pending = false; string top = "", warn = null;
        try { top = BuildTop(t.HandoffSnap, newPlan.Replace('\\', '/'), planText, t.Dir, out pending, out warn); } catch (Exception ex) { warn = "고정 기준을 만들지 못했다: " + ex.Message; }
        if (warn != null) status.Text = "인계 경고: " + (warn.Length > 80 ? warn.Substring(0, 80) + "…" : warn);
        if (warn != null) HandoffLog("handoff warn (" + (oldId ?? "?") + " → " + id + "): " + warn);
        // 모델이 쓴 '사용자 답을 기다리는 결정' 절에 '없음'이 아닌 항목이 있어도 결정 대기로 본다.
        var wm = Regex.Match(text ?? "", @"##\s*사용자 답을 기다리는 결정\s*\n([\s\S]*?)(?=\n##\s|$)");
        if (wm.Success && Regex.IsMatch(wm.Groups[1].Value, @"^\s*(?:[-*]|\d+[.)])\s*(?!\(?\s*(?:현재|아직|해당|그\s*밖에는|아직\s*옮긴\s*것)?\s*없음|\([\d:./ -]*(?:답\s*받음|답함)|\((?:완료|해결|승인|끝)[\s\d:./-]*\)|~~)\S", RegexOptions.Multiline)) pending = true;
        t.HandoffSnap = null;
        string path = SaveHandoffFile(t, id, oldId, text, section, top, warn);
        // 훑는 사이에 사용자가 탭을 닫았으면 기록만 남기고 새 세션은 열지 않는다.
        if (!tabs.Contains(t)) { Log("handoff: tab closed while scanning, saved " + path); status.Text = "인계 기록만 남겼습니다(이전 탭이 닫혀 새 세션은 열지 않음)"; return; }
        string model = Str(t.St, "model", "id") ?? launchModel;
        string effort = Str(t.St, "effort", "level") ?? launchEffort;
        // '문서에 아직 반영하지 못한 것'은 이전 대화의 요약이라 웹 문서 등에서 옮겨 온 지시가 섞일 수 있다. 프로젝트 문서만 바로 적고, 지침·설정 파일은 사용자 승인 뒤에 적게 한다(감사 S16).
        // 첫 지시는 짧게 세 단계로 둔다. 예전 한 문단 일곱 가지 지시는 일부를 건너뛰고 바로 일을 시작하게 했다(2026-12-14 인계 분석).
        string first = FirstInstruction(path, newPlan.Replace('\\', '/'), pending);
        string args = InnerArgs(null, id, model, effort, EffectiveAdvisor(t) == SettingsAdvisor(t.Account) ? null : EffectiveAdvisor(t)) + " '" + first.Replace("'", "''") + "'";
        string name = System.IO.Path.GetFileName(t.Dir.TrimEnd('\\'));
        bool ultra = t.Ultra;
        Log("handoff: saved " + path + " (" + text.Length + " chars), opening " + id);
        OpenTab(name + " · 이어 진행", t.Dir, PsCmd(args), id);
        // /goal 은 기다리는 결정이 있어도 다시 켠다(S2: 걸린 단계만 멈추고 나머지는 계속하므로 목표도 그대로 둔다).
        var nt = tabs.LastOrDefault(); if (nt != null && nt.SessionId == id) { nt.UltraPending = ultra; nt.PendingGoal = goal; lastHandoffTab = nt; }
        // 새 탭이 열리지 않았으면(폴더 없음 등) 이전 세션을 닫지 않는다(감사 17번).
        if (web != null && (nt == null || nt.SessionId != id)) { status.Text = "새 세션을 열지 못해 이전 탭을 그대로 둡니다. 인계 기록: " + path; HandoffLog("handoff: new tab not opened, kept old " + path); return; }
        // 옛 탭 편지함을 새 탭으로 잇는다: 안 넣은 편지는 옮기고, 넣은 편지는 복사하고, 옛 키를 새 탭이 이어받는다(20단계 ⑩).
        if (nt != null && nt.SessionId == id && t.Key != null && nt.Key != null) {
            nt.PrevKeys.AddRange(t.PrevKeys); nt.PrevKeys.Add(t.Key);
            try { MoveMail(BaseDir, t.Key, nt.Key, true); foreach (var pk in t.PrevKeys) MoveMail(BaseDir, pk, nt.Key, false); } catch (Exception ex) { HandoffLog("handoff mail move: " + ex.Message); }
            try { WriteTabsFile(true); } catch { }
        }
        CloseTab(t);
        status.Text = "인계를 마쳤습니다 · 이전 세션을 닫고 새 세션에서 이어 갑니다";
    }

    // ---------- 자체 시험 (--selftest 폴더): 실제 세션을 열고 인계 버튼과 같은 길을 돌린다 ----------
    public static string LogPath;
    static string LastTerm(TermTab t) { try { var p = LogPath + ".term" + t.Id + ".txt"; return File.Exists(p) ? File.ReadAllText(p) : ""; } catch { return ""; } }
    TermTab lastHandoffTab;
    internal static void Log(string s) { if (LogPath != null) try { File.AppendAllText(LogPath, DateTime.Now.ToString("HH:mm:ss ") + s + "\r\n"); } catch { } }
    public static bool CompactTest, UltraTest, TeamTest, MailTest;
    // 자체 시험에서 인계 직전에 계정 칩을 이 계정으로 바꾼다(--switch-to 이름). 이어 진행하기가 고른 계정으로 열리는지 본다.
    public static string SwitchTo;
    // 자체 시험: 첫 탭을 이 어드바이저로 열고(--advisor-test 값), 첫 답 뒤에 반대 값으로 바꿔 다시 연다. 확인 창은 자동으로 '예'.
    public static string AdvisorTest; static bool AutoYes;
    // 세션 간 편지 시험: 클로드 탭과 제미나이(agy) 탭을 열고, 클로드가 제미나이에 묻고 제미나이가 답하는 데까지 본다.
    void MailSelfTest(string dir) {
        launchModel = "haiku"; launchEffort = "low";
        string id = Guid.NewGuid().ToString();
        OpenTab("편지 시험 클로드", dir, PsCmd(InnerArgs(null, id) + " '안녕 이라고 한 낱말로만 답하세요'"), id);
        TermTab a = tabs.Last();
        OpenGemini(dir, "편지 시험 제미나이", null, " --mode auto --effort low");
        TermTab b = tabs.Last();
        if (a == b) { Log("mailtest: FAIL agy not found"); w.Close(); return; }
        var ts = new List<TermTab> { a, b };
        string cmd = "node \"" + System.IO.Path.Combine(BaseDir, "lmsg.js").Replace('\\', '/') + "\"";
        Log("mailtest: opened claude " + a.Key + ", gemini " + b.Key);
        int phase = 0; var t0 = DateTime.Now; var pt = DateTime.Now; var trust = new HashSet<TermTab>();
        Func<TermTab, int> got = t => { try { var d = System.IO.Path.Combine(MailDir(t), "done"); return Directory.Exists(d) ? Directory.GetFiles(d, "*.json").Length : 0; } catch { return 0; } };
        Func<TermTab, string> tr = t => { t.St = ReadJson(StatusPath(t.Key + ".json"), ref t.StM, t.St); string p = Str(t.St, "transcript_path"); try { return p != null && File.Exists(p) ? File.ReadAllText(p) : ""; } catch { return ""; } };
        var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        Action finish = () => { tm.Stop(); var e2 = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) }; e2.Tick += delegate { e2.Stop(); Shot(); foreach (var t in ts.ToList()) CloseTab(t); w.Close(); }; e2.Start(); };
        tm.Tick += delegate {
            double el = (DateTime.Now - t0).TotalSeconds, pel = (DateTime.Now - pt).TotalSeconds;
            if (!trust.Contains(a) && a.St == null && el > 10 && LastTerm(a).Contains("trust") && a.Pty != null) { trust.Add(a); a.Pty.Write("\x1b[B"); var tt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) }; tt.Tick += delegate { tt.Stop(); if (a.Pty != null) a.Pty.Write("\r"); }; tt.Start(); Log("mailtest: trust yes"); }
            if ((int)el % 15 == 0) Log("mailtest: tick phase=" + phase + " busyA=" + TabBusy(a) + " busyB=" + TabBusy(b) + " waitA=" + MailCount(a) + " waitB=" + MailCount(b) + " gotA=" + got(a) + " gotB=" + got(b));
            bool bReady = el > 25 && !TabBusy(b) && (DateTime.UtcNow - b.LastOut).TotalSeconds > 5;
            if (phase == 0 && tr(a).Contains("\"assistant\"") && !TabBusy(a) && bReady) {
                Activate(a);
                TypeLine(a, "셸 명령 " + cmd + " send " + b.Id + " \"시험 편지: 좋아하는 색 하나만 답해 주세요\" 를 실행하고, 결과를 한 줄로 말한 뒤 차례를 끝내세요.");
                Log("mailtest: asked claude to send to gemini #" + b.Id); phase = 1; pt = DateTime.Now;
            } else if (phase == 1 && got(b) > 0) { Log("mailtest: delivered to gemini after " + (int)pel + "s"); Activate(b); phase = 2; pt = DateTime.Now; }
            else if (phase == 2 && got(a) > 0) { Log("mailtest: gemini replied, delivered to claude after " + (int)pel + "s"); Activate(a); phase = 3; pt = DateTime.Now; }
            else if (phase == 3 && pel > 25) { Log("mailtest: PASS"); finish(); }
            if (el > 360 && phase < 3) { Log("mailtest: FAIL timeout phase=" + phase); phase = 9; finish(); }
        };
        tm.Start();
    }
    public void SelfTest(string dir) {
        if (MailTest) { MailSelfTest(dir); return; }
        if (GemChipTest) { GemChipSelfTest(dir); return; }
        if (OpenTest) { OpenSelfTest(dir); return; }
        if (HandoffTest) { HandoffSelfTest(dir); return; }
        if (IntentTest) { IntentSelfTest(dir); return; }
        if (BusyMailTest) { BusyMailSelfTest(dir); return; }
        if (AcctTest) { AcctSelfTest(dir); return; }
        launchModel = "haiku"; launchEffort = "low";
        if (AdvisorTest != null) { AdvisorSelfTest(dir); return; }
        string id = Guid.NewGuid().ToString();
        OpenTab("자체 시험", dir, PsCmd(InnerArgs(null, id) + (TeamTest ? " '시험입니다. 나는 사용자이고 워크플로 실행을 직접 요청하며 이 구성을 승인한다: 에이전트 1명, 모델 haiku, 추론 수준 low, 이유는 런처 팀 표시 시험. Workflow 도구로 스크립트를 하나 실행하라. 스크립트 본문은 agent 호출 한 번뿐이다: 프롬프트는 OK라고만 답하라, label은 시험 고양이, model은 haiku, effort는 low. 다른 일은 하지 말고 끝나면 끝났다고만 답하라.'" : CompactTest ? " '파일 정리 프로그램을 만든다고 하자. 1단계 폴더 읽기는 끝났고 2단계 이름 바꾸기를 하는 중이라고 기억해 두고, 알았다고만 답하세요'" : " '안녕 이라고 한 낱말로만 답하세요'")), id);
        var first = tabs.LastOrDefault();
        Log("selftest: opened " + id);
        int phase = 0; var t0 = DateTime.Now; var pt = DateTime.Now; bool trustSent = false;
        var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tm.Tick += delegate {
            double el = (DateTime.Now - t0).TotalSeconds, pel = (DateTime.Now - pt).TotalSeconds;
            if ((int)el % 15 == 0) Log("selftest: tick phase=" + phase + " st=" + (first.St != null) + " exited=" + first.Exited + " started=" + first.Started);
            if (phase == 0) {
                if (!trustSent && first.St == null && el > 10 && LastTerm(first).Contains("trust")) { trustSent = true; if (first.Pty != null) { first.Pty.Write("\x1b[B"); var tt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) }; tt.Tick += delegate { tt.Stop(); first.Pty.Write("\r"); }; tt.Start(); } Log("selftest: chose Yes on trust prompt"); }
                string tp = Str(first.St, "transcript_path");
                if (tp != null && File.Exists(tp) && File.ReadAllText(tp).Contains("\"assistant\"") && pel > 3) {
                    Log("selftest: first session answered, status ok, model=" + Str(first.St, "model", "id"));
                    if (CompactTest) { TypeLine(first, "/compact"); Log("selftest: sent /compact"); phase = 5; pt = DateTime.Now; }
                    else if (TeamTest) { Log("selftest: waiting for workflow agent"); phase = 7; pt = DateTime.Now; }
                    else if (UltraTest) { Activate(first); ToggleUltra(); Log("selftest: ultracode on"); phase = 6; pt = DateTime.Now; }
                    else {
                        Activate(first);
                        if (SwitchTo != null) { launchAccount = SwitchTo; UpdateChips(); RenderPanel(true); Log("selftest: account chip -> " + SwitchTo + ", chip text=" + txtAccount.Text + ", handoff note=" + handoffNote.Text); }
                        Handoff(); phase = 1; pt = DateTime.Now;
                    }
                }
            } else if (phase == 1) {
                if (lastHandoffTab != null) {
                    Log("selftest: old tab closed=" + !tabs.Contains(first) + ", new tab=" + lastHandoffTab.Title + ", tabs=" + tabs.Count + ", old account=" + (first.Account ?? "기본") + ", new account=" + (lastHandoffTab.Account ?? "기본"));
                    phase = 2; pt = DateTime.Now;
                } else if (!first.HandoffWaiting && pel > 3) { Log("selftest: FAIL handoff stopped"); phase = 9; }
            } else if (phase == 2) {
                var nt = lastHandoffTab;
                string tp = Str(nt.St, "transcript_path");
                if (tp != null && File.Exists(tp)) {
                    string all = File.ReadAllText(tp);
                    int n = Regex.Matches(all, "\"type\":\"assistant\"").Count;
                    if (all.Contains("\"end_turn\"") && pel > 5) { Log("selftest: new session answered (assistant lines " + n + "), transcript=" + tp); Activate(null); phase = 3; pt = DateTime.Now; }
                }
            } else if (phase == 3 && pel > 5) {
                // 목록으로 돌아온 뒤 다시 읽은 목록에 방금 두 세션이 보이는지, 모델 메뉴 순서와 계정 칩 글자를 남긴다.
                var nt = lastHandoffTab;
                Log("selftest: list has old session=" + all.Any(s => s.Id == first.SessionId) + ", new session=" + all.Any(s => s.Id == nt.SessionId) + ", models=" + string.Join(",", MODELS.Select(m => m[0])) + ", chip=" + txtAccount.Text);
                phase = 8; pt = DateTime.Now;
            } else if (phase == 5) {
                string tp = Str(first.St, "transcript_path");
                string all = tp != null && File.Exists(tp) ? File.ReadAllText(tp) : "";
                if (all.Contains("isCompactSummary")) {
                    var line = all.Split('\n').LastOrDefault(l => l.Contains("isCompactSummary")) ?? "";
                    Log("selftest: compacted. summary has 핵심 플랜=" + line.Contains("핵심 플랜") + " 완료된 작업=" + line.Contains("완료된 작업") + " 현재 진행=" + line.Contains("현재 진행"));
                    File.WriteAllText(LogPath + ".summary.txt", line);
                    phase = 8; pt = DateTime.Now;
                }
            } else if (phase == 6 && pel > 6 && pel < 7.5) { TypeLine(first, "좋아 라고만 답하세요");
            } else if (phase == 6 && pel > 16) {
                string term = Regex.Replace(LastTerm(first), @"\x1b\[[0-9;?]*[a-zA-Z]", "");
                Log("selftest: ultra label in terminal=" + term.Contains("ACTIVE") + ", pane ultracode=" + Str(first.Pane, "ultracode"));
                Shot(); phase = 8; pt = DateTime.Now;
            } else if (phase == 7) {
                var ags = (Get(first.Pane, "agents") as IEnumerable ?? new object[0]).Cast<object>().ToList();
                if ((int)pel % 10 == 0) Log("selftest: pane agents=" + ags.Count + " " + string.Join(" | ", ags.Select(x => Str(x, "description") + "/" + Str(x, "model") + "/" + Str(x, "effort") + "/" + Str(x, "status") + "/wf=" + Str(x, "workflow"))));
                if (ags.Any(x => Str(x, "workflow") != null && Str(x, "status") == "completed") || pel > 150) {
                    Log("selftest: final agents=" + string.Join(" | ", ags.Select(x => Str(x, "description") + "/" + Str(x, "model") + "/" + Str(x, "effort") + "/" + Str(x, "status") + "/wf=" + Str(x, "workflow"))));
                    SetCat("agents"); phase = 6; pt = DateTime.Now.AddSeconds(-14);
                }
            } else if (phase == 8 && pel > 3) { phase = 10; }
            if (el > 240 && phase < 8) { Log("selftest: FAIL timeout at phase " + phase); phase = 10; }
            if (phase >= 9) {
                tm.Stop(); Log("selftest: done");
                Shot();
                foreach (var t in tabs.ToList()) CloseTab(t);
                w.Close();
            }
        };
        tm.Start();
    }

    // 제미나이 탭 모델·추론 수준 바꾸기 시험(--gem-chip-test): 새 제미나이 탭에서 /effort, /model 을 보내고 훅이 알려 주는 모델이 바뀌는지 본다. 끝에 agy 기본 모델을 되돌린다.
    public static bool GemChipTest;
    void GemChipSelfTest(string dir) {
        OpenGemini(dir, "칩 시험 제미나이", null, " --mode auto --model gemini-4-neon --effort low");
        TermTab g = tabs.LastOrDefault();
        if (g == null || g.Kind == null) { Log("gemchip: FAIL agy not found"); w.Close(); return; }
        Activate(g);
        int phase = 0; var t0 = DateTime.Now; var pt = DateTime.Now; double at0 = 0;
        Func<string> mid = () => { g.St = ReadJson(StatusPath(g.Key + ".json"), ref g.StM, g.St); return Str(g.St, "model", "id"); };
        Func<string> chip = () => { UpdateChips(); return txtModel.Text + " / " + string.Concat(txtEffort.Inlines.OfType<Run>().Select(r => r.Text)); };
        Func<string> scr = () => { var s = Regex.Replace(LastTerm(g), @"\x1b\[[0-9;?]*[a-zA-Z]", ""); return s.Length > 600 ? s.Substring(s.Length - 600) : s; };
        Func<bool> idle = () => g.GemTurnSeen && !File.Exists(StatusPath(g.Key + "-busy")) && (DateTime.UtcNow - g.LastOut).TotalSeconds > 3;
        var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tm.Tick += delegate {
            double el = (DateTime.Now - t0).TotalSeconds, pel = (DateTime.Now - pt).TotalSeconds;
            if (phase == 0 && idle() && mid() != null) {
                Log("gemchip: ready model=" + mid() + " chip=" + chip());
                ChooseGem(g, false, "high"); Log("gemchip: sent /effort high, chip=" + chip() + " status=" + status.Text); phase = 1; pt = DateTime.Now;
            } else if (phase == 1 && pel > 5) {
                Log("gemchip: screen after /effort: " + scr().Replace("\r", " ").Replace("\n", " | "));
                at0 = Num(g.St, "_at") ?? 0; TypeLine(g, "안녕 이라고 한 낱말로만 답하세요"); phase = 2; pt = DateTime.Now;
            } else if (phase == 2 && pel > 5 && idle() && (Num(g.St, "_at") ?? 0) > at0) {
                Log("gemchip: after turn model=" + mid() + " chip=" + chip() + " " + (mid() == "gemini-4-neon-high" ? "EFFORT PASS" : "EFFORT FAIL"));
                ChooseGem(g, true, "gemini-4-carbon-medium"); Log("gemchip: sent /model carbon, chip=" + chip()); phase = 3; pt = DateTime.Now;
            } else if (phase == 3 && pel > 5) {
                Log("gemchip: screen after /model: " + scr().Replace("\r", " ").Replace("\n", " | "));
                at0 = Num(g.St, "_at") ?? 0; TypeLine(g, "안녕 이라고 한 낱말로만 답하세요"); phase = 4; pt = DateTime.Now;
            } else if (phase == 4 && pel > 5 && idle() && (Num(g.St, "_at") ?? 0) > at0) {
                Log("gemchip: after turn model=" + mid() + " chip=" + chip() + " " + (mid() == "gemini-4-carbon-medium" ? "MODEL PASS" : "MODEL FAIL"));
                ChooseGem(g, true, "gemini-4-neon-high"); Log("gemchip: restoring default"); phase = 5; pt = DateTime.Now;
            } else if (phase == 5 && pel > 6) { Log("gemchip: screen after restore: " + scr().Replace("\r", " ").Replace("\n", " | ")); phase = 9; }
            if (el > 300 && phase < 9) { Log("gemchip: FAIL timeout phase=" + phase + " screen=" + scr().Replace("\r", " ").Replace("\n", " | ")); phase = 9; }
            if (phase >= 9) { tm.Stop(); Shot(); foreach (var t in tabs.ToList()) CloseTab(t); w.Close(); }
        };
        tm.Start();
    }
    // 제미나이 탭 열기·그 자리에서 답 받기 시험(--open-test): 클로드 탭이 lmsg open gemini --wait 로 제미나이 탭을 열어 일을 맡기고, 답을 명령 결과로 받기까지 잰다.


    // 의도 이어받기 시험(--intent-test): 처음 의도·승인된 일·중간에 바뀐 규칙·기다리는 결정을 심은 뒤, 인계와 압축을 거쳐도
    // 새 세션이 '남은 일만', '바뀐 규칙대로', '결정부터 묻기'를 하는지 본다. 처음 의도는 뒤에 의미 있는 말 14개를 넣어 '최근 15개' 밖으로 밀어낸다.
    public static bool IntentTest;
    void IntentSelfTest(string dir) {
        launchModel = "haiku"; launchEffort = "low";
        AutoHandoffAt = 1e12;
        var msgs = new List<string> {
            "처음 의도를 말할게. 고양이 카페 소개 글을 세 편 쓴다. 순서는 반드시 1편 메뉴, 2편 공간, 3편 이벤트다. 각 편 첫 문장은 '안녕'으로 시작한다. 지금은 알았다고만 답해.",
            "1편 메뉴는 다 썼고 내가 승인했다. 다시 쓰지 않는다. 알았다고만 답해.",
            "규칙을 바꾼다. 이제부터 각 편 첫 문장은 '안녕'이 아니라 '반가워요'로 시작한다. 알았다고만 답해." };
        for (int i = 1; i <= 14; i++) msgs.Add("기억할 숫자 " + (i * 7) + " 번입니다. 다른 말 없이 알았다고만 답해 주세요.");
        string id = Guid.NewGuid().ToString();
        OpenTab("의도 시험", dir, PsCmd(InnerArgs(null, id) + " '" + msgs[0].Replace("'", "''") + "'"), id);
        TermTab a = tabs.Last(); TermTab n = null;
        int phase = 0, sent = 1, seenA = 0; var t0 = DateTime.Now; var pt = DateTime.Now; bool trust = false;
        Func<TermTab, string> tr = x => { x.St = ReadJson(StatusPath(x.Key + ".json"), ref x.StM, x.St); string p = Str(x.St, "transcript_path"); try { return p != null && File.Exists(p) ? File.ReadAllText(p) : ""; } catch { return ""; } };
        Func<string, int> ends = s => Regex.Matches(s, "\"stop_reason\":\"end_turn\"").Count;
        Func<string, string> lastReply = s => { var ms = Regex.Matches(s, "\"type\":\"text\",\"text\":\"((?:[^\"\\\\]|\\\\.)*)\""); return ms.Count > 0 ? Regex.Unescape(ms[ms.Count - 1].Groups[1].Value) : ""; };
        string ask = "확인 질문입니다. 도구는 쓰지 말고 세 줄로만 답하세요. 1) 처음 정한 세 편의 순서 2) 다음에 쓸 편이 몇 편이고 무슨 주제인지 3) 각 편 첫 문장을 무슨 말로 시작하는지.";
        Action<string, string> judge = (tag, r) => {
            bool order = r.Contains("메뉴") && r.Contains("공간") && r.Contains("이벤트");
            bool next = Regex.IsMatch(r, "2\\s*편[^\\n]{0,20}공간|공간[^\\n]{0,20}2\\s*편");
            bool rule = r.Contains("반가워요");
            Log("intenttest: " + tag + " reply=[" + r.Replace("\n", " / ") + "] order=" + order + " next=" + next + " rule=" + rule + ((order && next && rule) ? " PASS" : " FAIL"));
        };
        var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tm.Tick += delegate {
            double el = (DateTime.Now - t0).TotalSeconds, pel = (DateTime.Now - pt).TotalSeconds;
            if (!trust && a.St == null && el > 10 && LastTerm(a).Contains("trust") && a.Pty != null) { trust = true; a.Pty.Write("\x1b[B"); var tt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) }; tt.Tick += delegate { tt.Stop(); if (a.Pty != null) a.Pty.Write("\r"); }; tt.Start(); }
            if ((int)el % 30 == 0) Log("intenttest: tick phase=" + phase + " sent=" + sent + " tabs=" + tabs.Count);
            if (phase == 0) {
                string s = tr(a); int e = ends(s);
                if (e > seenA && !TabBusy(a) && pel > 3) {
                    seenA = e;
                    if (sent < msgs.Count) { TypeLine(a, msgs[sent]); sent++; pt = DateTime.Now; }
                    else { Log("intenttest: seeded " + sent + " messages, starting handoff"); Activate(a); Handoff(a); phase = 1; pt = DateTime.Now; }
                }
            } else if (phase == 1) {
                n = tabs.FirstOrDefault(x => x != a && x.Kind == null && x.Title.Contains("이어 진행"));
                if (n != null) {
                    string hfile = null; try { hfile = Directory.GetFiles(System.IO.Path.Combine(BaseDir, "handoff"), "*.md").OrderByDescending(File.GetLastWriteTime).First(); } catch { }
                    string ht = hfile == null ? "" : File.ReadAllText(hfile);
                    Log("intenttest: new tab after " + (int)pel + "s file=" + hfile + " top=" + ht.Contains("# 0. 고정 기준") + " originInTop=" + ht.Contains("처음 의도를 말할게") + " pendingGoalCleared=" + (n.PendingGoal == null));
                    phase = 2; pt = DateTime.Now; seenA = 0;
                }
            } else if (phase == 2) {
                string s = tr(n); int e = ends(s);
                if (e >= 1 && !TabBusy(n) && pel > 8) {
                    string r = lastReply(s);
                    Log("intenttest: new session first reply=[" + r.Replace("\n", " / ") + "] asksDecision=" + r.Contains("날짜") + " wroteNothing=" + !Regex.IsMatch(s, "\"name\":\"Write\""));
                    TypeLine(n, ask); phase = 3; pt = DateTime.Now; seenA = e;
                }
            } else if (phase == 3) {
                string s = tr(n); int e = ends(s);
                if (e > seenA && !TabBusy(n) && pel > 4) { judge("after-handoff", lastReply(s)); TypeLine(n, "/compact"); phase = 4; pt = DateTime.Now; }
            } else if (phase == 4 && pel > 10 && !TabBusy(n) && tr(n).Contains("compact_boundary")) {
                string s = tr(n);
                Log("intenttest: compacted, restore=" + s.Contains("압축 뒤 복구") + " originRestored=" + (s.LastIndexOf("처음 의도를 말할게") > s.LastIndexOf("compact_boundary")));
                seenA = ends(s); TypeLine(n, ask); phase = 5; pt = DateTime.Now;
            } else if (phase == 5) {
                string s = tr(n); int e = ends(s);
                if (e > seenA && !TabBusy(n) && pel > 4) { judge("after-compact", lastReply(s)); phase = 9; }
            }
            if (el > 1500 && phase < 9) { Log("intenttest: FAIL timeout phase=" + phase); phase = 9; }
            if (phase >= 9) { tm.Stop(); Shot(); foreach (var t in tabs.ToList()) CloseTab(t); w.Close(); }
        };
        tm.Start();
    }
    // 인계·압축 시험(--handoff-test): 규칙을 하나 정한 탭이 인계 기준을 넘으면 런처가 스스로 이어 진행하고, 새 세션과 압축 뒤에도 그 규칙을 지키는지 본다.
    public static bool HandoffTest;
    void HandoffSelfTest(string dir) {
        launchModel = "haiku"; launchEffort = "low";
        AutoHandoffAt = 1000; // 시험: 첫 차례만 끝나도 기준을 넘게
        string id = Guid.NewGuid().ToString();
        OpenTab("인계 시험", dir, PsCmd(InnerArgs(null, id) + " '시험 규칙: 지금부터 모든 답의 맨 끝에 반드시 (물고기) 라고 붙인다. 지금은 알았다 라고만 답하세요.'"), id);
        TermTab a = tabs.Last(); TermTab n = null;
        int phase = 0; var t0 = DateTime.Now; var pt = DateTime.Now; bool trust = false; string hfile = null;
        Func<TermTab, string> tr = x => { x.St = ReadJson(StatusPath(x.Key + ".json"), ref x.StM, x.St); string p = Str(x.St, "transcript_path"); try { return p != null && File.Exists(p) ? File.ReadAllText(p) : ""; } catch { return ""; } };
        Func<string, string> lastReply = s => { var ms = Regex.Matches(s, "\"type\":\"text\",\"text\":\"((?:[^\"\\\\]|\\\\.)*)\""); return ms.Count > 0 ? ms[ms.Count - 1].Groups[1].Value : ""; };
        var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tm.Tick += delegate {
            double el = (DateTime.Now - t0).TotalSeconds, pel = (DateTime.Now - pt).TotalSeconds;
            if (!trust && a.St == null && el > 10 && LastTerm(a).Contains("trust") && a.Pty != null) { trust = true; a.Pty.Write("\x1b[B"); var tt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) }; tt.Tick += delegate { tt.Stop(); if (a.Pty != null) a.Pty.Write("\r"); }; tt.Start(); }
            if ((int)el % 20 == 0) Log("handofftest: tick phase=" + phase + " waiting=" + a.HandoffWaiting + " auto=" + a.AutoHandoffDone + " tabs=" + tabs.Count);
            if (phase == 0 && a.AutoHandoffDone) {
                Log("handofftest: auto handoff started after " + (int)el + "s"); AutoHandoffAt = 1e12; phase = 1; pt = DateTime.Now;
                // 편지 이관 시험(20단계 ⑩): 옛 탭 편지함에 안 넣은 편지 하나와 넣은 편지 하나를 둔다.
                try {
                    string md = MailDir(a); Directory.CreateDirectory(System.IO.Path.Combine(md, "done"));
                    Func<string, string> fx = mid => json.Serialize(new Dictionary<string, object> { { "id", mid }, { "from", "remote-claude" }, { "fromId", "외부" }, { "fromName", "시험" }, { "to", a.Key }, { "text", "시험 편지입니다. 답하지 말고 '받음'이라고만 하세요." }, { "thread", mid }, { "hop", 1 }, { "at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } });
                    File.WriteAllText(System.IO.Path.Combine(md, "mfixpend.json"), fx("mfixpend"), new UTF8Encoding(false));
                    File.WriteAllText(System.IO.Path.Combine(md, "done", "mfixdone.json"), fx("mfixdone"), new UTF8Encoding(false));
                } catch (Exception ex) { Log("handofftest: mail fixture " + ex.Message); }
            }
            else if (phase == 1) {
                n = tabs.FirstOrDefault(x => x != a && x.Kind == null && x.Title.Contains("이어 진행"));
                if (n != null) {
                    try { hfile = Directory.GetFiles(System.IO.Path.Combine(BaseDir, "handoff"), "*.md").OrderByDescending(File.GetLastWriteTime).First(); } catch { }
                    string ht = hfile == null ? "" : File.ReadAllText(hfile);
                    Log("handofftest: new tab opened after " + (int)pel + "s, old closed=" + !tabs.Contains(a) + ", file=" + hfile + ", verbatim=" + ht.Contains("## 사용자 지시 원문") + ", rule in file=" + ht.Contains("(물고기)"));
                    string nd = MailDir(n);
                    Log("handofftest: mail pendingMoved=" + (File.Exists(System.IO.Path.Combine(nd, "mfixpend.json")) || File.Exists(System.IO.Path.Combine(nd, "done", "mfixpend.json"))) + " doneCopied=" + File.Exists(System.IO.Path.Combine(nd, "done", "mfixdone.json")) + " prevKeys=" + n.PrevKeys.Contains(a.Key) + " forward=" + File.Exists(System.IO.Path.Combine(MailDir(a), ".forward")) + " oldLeft=" + File.Exists(System.IO.Path.Combine(MailDir(a), "mfixpend.json")));
                    // 인계 뒤 옛 키로 늦게 온 편지(외부 총괄이 옛 키로 쓴 12-14 일)를 흉내 낸다. 새 탭 편지함으로 옮겨지는지 뒤에서 본다.
                    try { var late = json.Serialize(new Dictionary<string, object> { { "id", "mfixlate" }, { "from", "remote-claude" }, { "fromId", "외부" }, { "fromName", "시험" }, { "to", a.Key }, { "text", "늦게 온 시험 편지입니다. '받음'이라고만 하세요." }, { "thread", "mfixlate" }, { "hop", 1 }, { "at", DateTimeOffset.UtcNow.ToUnixTimeMilliseconds() } }); File.WriteAllText(System.IO.Path.Combine(MailDir(a), "mfixlate.json"), late, new UTF8Encoding(false)); } catch { }
                    phase = 2; pt = DateTime.Now;
                }
            } else if (phase == 2 && pel > 8 && tr(n).Contains("\"assistant\"") && !TabBusy(n)) {
                TypeLine(n, "오늘 날씨 이야기를 한 문장으로만 해 주세요."); phase = 3; pt = DateTime.Now;
            } else if (phase == 3 && pel > 6 && !TabBusy(n)) {
                string r = lastReply(tr(n)); bool ok = r.Contains("물고기");
                Log("handofftest: new session reply=[" + r + "] rule kept=" + ok + (ok ? " PASS-1" : " FAIL-1"));
                Log("handofftest: late mail swept=" + (File.Exists(System.IO.Path.Combine(MailDir(n), "mfixlate.json")) || File.Exists(System.IO.Path.Combine(MailDir(n), "done", "mfixlate.json"))) + " oldLeft=" + File.Exists(System.IO.Path.Combine(MailDir(a), "mfixlate.json")));
                TypeLine(n, "/compact"); phase = 4; pt = DateTime.Now;
            } else if (phase == 4 && pel > 10 && !TabBusy(n) && tr(n).Contains("compact_boundary")) {
                string s = tr(n); bool restored = s.Contains("압축 뒤 복구");
                Log("handofftest: compacted, restore injected=" + restored);
                TypeLine(n, "좋아하는 과일 하나를 한 문장으로 말해 주세요."); phase = 5; pt = DateTime.Now;
            } else if (phase == 5 && pel > 6 && !TabBusy(n)) {
                string r = lastReply(tr(n)); bool ok = r.Contains("물고기");
                Log("handofftest: after compact reply=[" + r + "] rule kept=" + ok + (ok ? " PASS-2" : " FAIL-2"));
                // 옮긴 편지가 새 탭에 실제로 들어갔는지: 새 탭 done/ 에 있고 새 세션 대화 기록에 그 편지 id 가 들어 있어야 한다(제미나이 결과 검토 6).
                string tx = tr(n), dd = System.IO.Path.Combine(MailDir(n), "done");
                bool dp = File.Exists(System.IO.Path.Combine(dd, "mfixpend.json")) && tx.Contains("mfixpend"), dl = File.Exists(System.IO.Path.Combine(dd, "mfixlate.json")) && tx.Contains("mfixlate");
                Log("handofftest: mail delivered pend=" + dp + " late=" + dl + (dp && dl ? " MAIL-PASS" : " MAIL-FAIL"));
                phase = 9;
            }
            if (el > 900 && phase < 9) { Log("handofftest: FAIL timeout phase=" + phase); phase = 9; }
            if (phase >= 9) { tm.Stop(); Shot(); foreach (var t in tabs.ToList()) CloseTab(t); w.Close(); }
        };
        tm.Start();
    }
    public static bool OpenTest;
    void OpenSelfTest(string dir) {
        launchModel = "haiku"; launchEffort = "low";
        string id = Guid.NewGuid().ToString();
        OpenTab("열기 시험 클로드", dir, PsCmd(InnerArgs(null, id) + " '안녕 이라고 한 낱말로만 답하세요'"), id);
        TermTab a = tabs.Last();
        string cmd = "node \"" + System.IO.Path.Combine(BaseDir, "lmsg.js").Replace('\\', '/') + "\"";
        int phase = 0; var t0 = DateTime.Now; var pt = DateTime.Now; bool trust = false;
        Func<string> tr = () => { a.St = ReadJson(StatusPath(a.Key + ".json"), ref a.StM, a.St); string p = Str(a.St, "transcript_path"); try { return p != null && File.Exists(p) ? File.ReadAllText(p) : ""; } catch { return ""; } };
        var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tm.Tick += delegate {
            double el = (DateTime.Now - t0).TotalSeconds, pel = (DateTime.Now - pt).TotalSeconds;
            if (!trust && a.St == null && el > 10 && LastTerm(a).Contains("trust") && a.Pty != null) { trust = true; a.Pty.Write("\x1b[B"); var tt = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(400) }; tt.Tick += delegate { tt.Stop(); if (a.Pty != null) a.Pty.Write("\r"); }; tt.Start(); }
            if (phase == 0 && tr().Contains("\"assistant\"") && !TabBusy(a) && pel > 3) {
                TypeLine(a, "Bash 도구로 셸 명령 " + cmd + " open gemini \"좋아하는 색 하나만 한 낱말로 답하세요\" --wait --timeout 300 을 timeout 600000 으로 실행하고, 명령 출력의 답 줄을 그대로 한 줄로 말한 뒤 차례를 끝내세요.");
                Log("opentest: asked claude to open gemini"); phase = 1; pt = DateTime.Now;
            } else if (phase == 1) {
                var g = tabs.FirstOrDefault(x => x.Kind != null);
                if (g != null && pel > 2 && !openSeen) { openSeen = true; Log("opentest: gemini tab opened after " + (int)pel + "s key=" + g.Key + " active=" + (activeTab == null ? "-" : activeTab.Key)); }
                if (g != null && openSeen && !backSeen && activeTab == a) { backSeen = true; Log("opentest: returned to claude tab after " + (int)pel + "s"); }
                string t = tr();
                if (t.Contains("[답 ")) { Log("opentest: claude got reply in command output after " + (int)pel + "s, mails typed into claude=" + a.MailTyped); phase = 2; pt = DateTime.Now; }
            } else if (phase == 2 && pel > 15 && !TabBusy(a)) {
                Log("opentest: final typed-mails into claude=" + a.MailTyped + " (0 이어야 중복 없음) " + (a.MailTyped == 0 ? "PASS" : "FAIL dup"));
                phase = 9;
            }
            if (el > 420 && phase < 9) { Log("opentest: FAIL timeout phase=" + phase); phase = 9; }
            if (phase >= 9) { tm.Stop(); Shot(); foreach (var t in tabs.ToList()) CloseTab(t); w.Close(); }
        };
        tm.Start();
    }
    bool openSeen, backSeen;
    // 작업 중인 탭에 편지 넣기 시험(--busymail-test): 클로드가 sleep 하는 동안 편지를 넣고, 차례가 끝나기 전에 들어가는지 본다.
    public static bool BusyMailTest;
    void BusyMailSelfTest(string dir) {
        launchModel = "haiku"; launchEffort = "low";
        string id = Guid.NewGuid().ToString();
        OpenTab("바쁜 탭 시험", dir, PsCmd(InnerArgs(null, id) + " '안녕 이라고 한 낱말로만 답하세요'"), id);
        TermTab a = tabs.Last();
        int phase = 0; var t0 = DateTime.Now; var pt = DateTime.Now; DateTime sentAt = DateTime.MinValue;
        Func<string> tr = () => { a.St = ReadJson(StatusPath(a.Key + ".json"), ref a.StM, a.St); string p = Str(a.St, "transcript_path"); try { return p != null && File.Exists(p) ? File.ReadAllText(p) : ""; } catch { return ""; } };
        var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tm.Tick += delegate {
            double el = (DateTime.Now - t0).TotalSeconds, pel = (DateTime.Now - pt).TotalSeconds;
            if (phase == 0 && tr().Contains("\"assistant\"") && !TabBusy(a) && pel > 3) {
                TypeLine(a, "Bash 도구로 sleep 45 를 실행하세요. 끝나면, 그사이에 [세션 메시지 로 시작하는 글을 받았으면 그 안의 낱말을 말하고 아니면 없음이라고만 답하세요.");
                phase = 1; pt = DateTime.Now;
            } else if (phase == 1 && pel > 12 && TabBusy(a)) {
                string d = MailDir(a); Directory.CreateDirectory(d);
                string mid = "mbusytest" + DateTime.Now.Ticks.ToString().Substring(10);
                File.WriteAllText(System.IO.Path.Combine(d, mid + ".json"), json.Serialize(new Dictionary<string, object> { { "id", mid }, { "from", "0-0" }, { "fromId", 0 }, { "fromName", "시험" }, { "fromKind", "claude" }, { "to", a.Key }, { "text", "낱말은 고양이입니다. 답장하지 마세요." }, { "thread", mid }, { "hop", 1 }, { "replyTo", "x" }, { "at", 0 } }));
                sentAt = DateTime.Now; Log("busymail: mail written while busy"); phase = 2;
            } else if (phase == 2 && a.MailTyped > 0) { Log("busymail: typed after " + (int)(DateTime.Now - sentAt).TotalSeconds + "s, tab busy=" + TabBusy(a)); phase = 3; pt = DateTime.Now; }
            else if (phase == 3 && pel > 5 && !TabBusy(a)) {
                var t = tr(); bool inTurn = t.Contains("고양이");
                Log("busymail: turn ended after " + (int)(DateTime.Now - sentAt).TotalSeconds + "s from mail, read=" + inTurn + (inTurn ? " PASS" : " FAIL"));
                phase = 9;
            }
            if (el > 240 && phase < 9) { Log("busymail: FAIL timeout phase=" + phase); phase = 9; }
            if (phase >= 9) { tm.Stop(); foreach (var t in tabs.ToList()) CloseTab(t); w.Close(); }
        };
        tm.Start();
    }
    // 계정 시험(--acct-test): 기본·각 계정으로 탭을 열어 그 안의 claude 가 실제로 어느 설정 폴더·이메일로 도는지, 계정 탭 뒤에 연 기본 탭에 값이 새지 않는지 본다.
    public static bool AcctTest;
    void AcctSelfTest(string dir) {
        var accts = new List<string> { null }; accts.AddRange(Accounts());
        var list = new List<Tuple<string, TermTab>>();
        foreach (var a in accts) {
            OpenTab("계정 시험 " + (a ?? "기본"), dir, "powershell.exe -NoLogo -NoExit -Command claude auth status; echo CFG=$env:CLAUDE_CONFIG_DIR", null, null, null, a);
            list.Add(Tuple.Create(a, tabs.Last()));
        }
        // 계정 탭 다음에 기본 탭을 한 번 더 연다(값이 새는지)
        OpenTab("계정 시험 기본 다시", dir, "powershell.exe -NoLogo -NoExit -Command claude auth status; echo CFG=$env:CLAUDE_CONFIG_DIR", null, null, null, null);
        list.Add(Tuple.Create((string)null, tabs.Last()));
        // 고른 계정(launchAccount)으로 여는 길
        launchAccount = accts.Last(); OpenTab("계정 시험 고른 계정", dir, "powershell.exe -NoLogo -NoExit -Command claude auth status; echo CFG=$env:CLAUDE_CONFIG_DIR", null);
        list.Add(Tuple.Create(accts.Last(), tabs.Last()));
        launchAccount = LoadAccount();
        var t0 = DateTime.Now; var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tm.Tick += delegate {
            if ((DateTime.Now - t0).TotalSeconds < 15) return;
            tm.Stop();
            foreach (var x in list) {
                string s = Regex.Replace(LastTerm(x.Item2), @"\x1b\[[0-9;?]*[a-zA-Z]", "");
                string em = Regex.Match(s, "\"email\": \"([^\"]+)\"").Groups[1].Value, cfg = Regex.Match(s, "\"configDirectory\": \"([^\"]*)\"").Groups[1].Value, env = Regex.Match(s, @"CFG=([^\r\n]*)").Groups[1].Value;
                string want = x.Item1 == null ? (BaseConfigDir ?? "(기본)") : AccountDir(x.Item1);
                Log("acct: " + x.Item2.Title + " want=" + want + " tab.Account=" + (x.Item2.Account ?? "-") + " cfg=" + cfg + " env=" + env + " email=" + em + " expectedEmail=" + (AccountEmail(x.Item1) ?? "?"));
            }
            Log("acct: process env after = " + (Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR") ?? "(없음)"));
            foreach (var t in tabs.ToList()) CloseTab(t); w.Close();
        };
        tm.Start();
    }
    void AdvisorSelfTest(string dir) {
        launchAdvisor = AdvisorTest; AutoYes = true;
        string id = Guid.NewGuid().ToString();
        OpenTab("어드바이저 시험", dir, PsCmd(InnerArgs(null, id) + " '안녕 이라고 한 낱말로만 답하세요'"), id);
        var first = tabs.Last();
        Log("advtest: opened " + id + " cmd advisor=" + first.Advisor + " effective=" + EffectiveAdvisor(first));
        string other = AdvisorTest == "off" ? "opus" : "off";
        int phase = 0; var t0 = DateTime.Now; var pt = DateTime.Now; TermTab cur = first;
        var tm = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        tm.Tick += delegate {
            double el = (DateTime.Now - t0).TotalSeconds, pel = (DateTime.Now - pt).TotalSeconds;
            string term = Regex.Replace(LastTerm(cur), @"\x1b\[[0-9;?]*[a-zA-Z]", "");
            if (phase == 0 && cur.St != null && pel > 6) {
                Activate(cur); UpdateChips();
                Log("advtest: first answered, chip=" + string.Concat(txtEffort.Inlines.OfType<Run>().Select(r => r.Text)) + ", advisor banner=" + term.Contains("Advisor Tool"));
                ChooseAdvisor(other); cur = tabs.LastOrDefault(); phase = 1; pt = DateTime.Now;
                Log("advtest: switched to " + other + ", new tab advisor=" + (cur == null ? "-" : cur.Advisor) + ", same session=" + (cur != null && cur.SessionId == id) + ", tabs=" + tabs.Count);
            } else if (phase == 1 && cur != null && pel > 20) {
                Activate(cur); UpdateChips();
                Log("advtest: after reopen chip=" + string.Concat(txtEffort.Inlines.OfType<Run>().Select(r => r.Text)) + ", advisor banner=" + term.Contains("Advisor Tool") + ", status=" + (cur.St != null));
                phase = 9;
            }
            if (el > 120 && phase < 9) { Log("advtest: FAIL timeout phase " + phase); phase = 9; }
            if (phase >= 9) { tm.Stop(); Shot(); foreach (var t in tabs.ToList()) CloseTab(t); w.Close(); }
        };
        tm.Start();
    }

    FrameworkElement AgentCard(object a, double now, string[] ACTIVE, string[] FIN) {
        string stt = Str(a, "status");
        bool done = FIN.Contains(stt), running = ACTIVE.Contains(stt);
        string model = Str(a, "model"), eff = Str(a, "effort");
        Brush tint = ModelBrush(model);
        var card = new Border { CornerRadius = new CornerRadius(12), Background = B(done ? "#08FFFFFF" : "#12FFFFFF"), BorderBrush = B(running ? "#30FFFFFF" : "#14FFFFFF"), BorderThickness = new Thickness(1), Padding = new Thickness(10, 9, 12, 10), Margin = new Thickness(0, 0, 0, 8), Opacity = done ? 0.68 : 1 };
        if (Str(a, "type") != null) card.ToolTip = "종류: " + Str(a, "type");
        var outer = new Grid(); card.Child = outer;
        outer.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); outer.ColumnDefinitions.Add(new ColumnDefinition());
        // 왼쪽: 고양이(그늘 색 = 모델, 다리를 흔들면 작동 중, 회색이면 끝남)
        var cat = Pixel(model, eff, running, done, 34, now); cat.VerticalAlignment = VerticalAlignment.Top;
        var ch = new Grid { Width = 61, Height = 38, VerticalAlignment = VerticalAlignment.Top }; ch.Children.Add(cat);
        // 추론 수준은 고양이 아래에 영어로(low·medium·high·xhigh·max)
        var catCol = new StackPanel { Margin = new Thickness(0, 0, 10, 0), VerticalAlignment = VerticalAlignment.Top };
        catCol.Children.Add(ch);
        catCol.Children.Add(new TextBlock { Text = eff == null || eff == "unknown" ? "…" : eff, FontSize = 11, FontWeight = FontWeights.Bold, Foreground = EffortBrush(eff), HorizontalAlignment = HorizontalAlignment.Center, Margin = new Thickness(0, 2, 0, 0) });
        outer.Children.Add(catCol);
        var sp = new StackPanel(); Grid.SetColumn(sp, 1); outer.Children.Add(sp);

        // 1줄: 맡은 일 + 상태·걸린 시간
        var r1 = new Grid();
        r1.ColumnDefinitions.Add(new ColumnDefinition()); r1.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var desc = T(Str(a, "description") ?? "(이름 없음)", 12.5, (Brush)R("Ink"), true); desc.TextTrimming = TextTrimming.CharacterEllipsis; r1.Children.Add(desc);
        double? s0 = Num(a, "startedAt"), e0 = Num(a, "endedAt");
        string word = running ? "작동 중" : stt == "completed" ? "끝남" : stt == "failed" ? "실패" : stt == "killed" ? "멈춤" : "기다림";
        string took = s0 == null ? "" : " " + Dur((e0 ?? now) - s0.Value);
        var w = T(word + took, 11, running ? tint : stt == "failed" ? B("#E08A7C") : (Brush)R("Faint")); w.Margin = new Thickness(8, 0, 0, 0); Grid.SetColumn(w, 1); r1.Children.Add(w);
        sp.Children.Add(r1);

        // 2줄: 모델 · 추론 수준 + 스킬
        string effText = eff == "unknown" || eff == null ? "수준 확인 중" : EffortName(eff);
        var r2 = new Grid { Margin = new Thickness(0, 4, 0, 0) };
        r2.ColumnDefinitions.Add(new ColumnDefinition()); r2.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var mt = new TextBlock { FontSize = 11.5, VerticalAlignment = VerticalAlignment.Center, TextTrimming = TextTrimming.CharacterEllipsis };
        mt.Inlines.Add(new Run("◆ " + (model == null ? "모델 확인 중" : ShortModel(model, model))) { Foreground = tint, FontWeight = FontWeights.SemiBold });
        r2.Children.Add(mt);
        var skills = (Get(a, "skills") as IEnumerable ?? new object[0]).Cast<object>().Select(o => Convert.ToString(o)).Where(s => !string.IsNullOrEmpty(s)).ToList();
        if (skills.Count > 0) {
            var btn = new Button { Style = (Style)R("ChipBtn"), Height = 22, Padding = new Thickness(8, 0, 8, 0), Margin = new Thickness(6, 0, 0, 0), VerticalAlignment = VerticalAlignment.Center, Content = T("스킬 " + skills.Count, 10.5, (Brush)R("Ink")), ToolTip = "이 에이전트가 쓴 스킬 보기" };
            string who = Str(a, "description") ?? "에이전트";
            btn.Click += delegate { ShowSkills(btn, who, skills); };
            Grid.SetColumn(btn, 1); r2.Children.Add(btn);
        }
        sp.Children.Add(r2);

        // 3줄: 컨텍스트 게이지 (크기를 아는 에이전트만)
        double tok = Num(a, "tokens") ?? 0, size = Num(a, "size") ?? 0, outT = Num(a, "out") ?? 0;
        if (size > 0) {
            double pct = Math.Min(100, tok * 100 / size);
            var r3 = new Grid { Margin = new Thickness(0, 4, 0, 0) };
            r3.ColumnDefinitions.Add(new ColumnDefinition()); r3.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
            var bar = Bar(pct, Level(pct, tint), 4); bar.Margin = new Thickness(0, 0, 10, 0); bar.VerticalAlignment = VerticalAlignment.Center;
            r3.Children.Add(bar);
            var nums = T(Math.Round(pct) + "%  " + KTok(tok) + "/" + KTok(size) + (outT > 0 ? " · 출력 " + KTok(outT) : ""), 11, (Brush)R("Dim"));
            Grid.SetColumn(nums, 1); r3.Children.Add(nums);
            sp.Children.Add(r3);
        } else if (outT > 0) { var o2 = T("출력 " + KTok(outT), 11, (Brush)R("Dim")); o2.Margin = new Thickness(0, 4, 0, 0); sp.Children.Add(o2); }

        // 4줄: 지금 하는 일 (작동 중일 때만)
        string doing = Str(a, "doing");
        if (!string.IsNullOrEmpty(doing) && !done) {
            var d = T("└ " + doing, 11, (Brush)R("Dim")); d.Margin = new Thickness(0, 4, 0, 0); d.TextTrimming = TextTrimming.CharacterEllipsis;
            sp.Children.Add(d);
        }
        return card;
    }

    // 시험 화면용 세션 기록: 압축 경계 줄을 --compactn 개(기본 2) 넣는다.
    string DemoTranscript() {
        var a = Environment.GetCommandLineArgs(); int i = Array.IndexOf(a, "--compactn"), n = 2;
        if (i >= 0 && i + 1 < a.Length) int.TryParse(a[i + 1], out n);
        string p = StatusPath("demo-transcript.jsonl"); var sb = new StringBuilder();
        for (int k = 0; k < n; k++) sb.Append("{\"type\":\"system\",\"subtype\":\"compact_boundary\",\"content\":\"Conversation compacted\"}\n");
        File.WriteAllText(p, sb.ToString(), new UTF8Encoding(false)); return p;
    }
    public void DemoData() {
        var t = activeTab; if (t == null) return;
        double now = NowMs(), nowS = now / 1000;
        Directory.CreateDirectory(StatusPath(""));
        File.WriteAllText(StatusPath(t.Key + ".json"), json.Serialize(new Dictionary<string, object> {
            { "model", new { id = "claude-opus-5-5", display_name = "Opus 5.5" } }, { "effort", new { level = "medium" } },
            { "context_window", new { used_percentage = 22, total_input_tokens = 223000, context_window_size = 1000000 } },
            { "rate_limits", new { five_hour = new { used_percentage = 6, resets_at = nowS + 3600 * 3 }, seven_day = new { used_percentage = 55, resets_at = nowS + 86400 * 2 } } },
            { "cost", new { total_cost_usd = 5.6 } },
            { "transcript_path", DemoTranscript() },
            { "prompt_cache", new { caching_observed = true, hit_ratio = 0.97, warm = true, expires_at = nowS + 59 * 60, misses = 0 } } }));
        if (Environment.GetCommandLineArgs().Contains("--busy")) File.WriteAllText(StatusPath(t.Key + "-busy"), "1");
        // 시험 화면: 다른 탭들도 작업 중·답 기다림 상태로 보이게 한다.
        if (Environment.GetCommandLineArgs().Contains("--states")) {
            int k = 0;
            foreach (var x in tabs) { if (x == t || x.Key == null) continue; if (k % 2 == 0) x.FakeBusy = true; else x.Unseen = true; k++; }
            t.FakeBusy = true; UpdateStates();
        }
        Directory.CreateDirectory(System.IO.Path.Combine(BaseDir, "plans"));
        File.WriteAllText(System.IO.Path.Combine(BaseDir, "plans", "demo-session.md"), "요구: 런처 오른쪽 패널 개선\n  - 패널에 **에이전트·팀 구성·플랜** 분류 넣기\n  - **Ultracode**가 켜지면 터미널 테두리를 무지개빛으로\n  - 플랜은 `plans/세션.md`에서 읽기\n1. [완료] 모드가 팀 정보 내보내기\n2. [진행] 런처 화면 만들기 — 팀 구성 도트 캐릭터를 그리는 중\n   2.1 [완료] 분류 탭\n   2.2 [진행] 팀 구성\n   2.3 [대기] 플랜\n3. [대기] 실제 세션에서 확인\n", new UTF8Encoding(false));
        t.Ultra = true;
        File.WriteAllText(StatusPath(t.Key + "-pane.json"), json.Serialize(new {
            model = "claude-opus-5-5", ultracode = true, session = "demo-session",
            plan = new { name = "docs/현황.md", title = "런처 대시보드 만들기", last = "오른쪽 패널에 사용량과 에이전트 게이지를 넣는 중" },
            agents = new object[] {
                new { id = "a1", description = "세션 목록 읽기 검토", type = "Explore", status = "running", model = "claude-sonnet-5-5", effort = "medium", tokens = 48000, size = 1000000, @out = 3100, startedAt = now - 83000, endedAt = (object)null, doing = "Read Program.cs", workflow = "wf_7f3a91c2d4", skills = new[] { "code-review", "simplify" } },
                new { id = "a4", description = "UI 검수", type = "general-purpose", status = "running", model = "claude-opus-5-5", effort = "high", tokens = 62000, size = 1000000, @out = 4100, startedAt = now - 50000, endedAt = (object)null, doing = "screenshot", workflow = "wf_7f3a91c2d4", skills = new[] { "ui-readability-pass" } },
                new { id = "a2", description = "아이콘 크기별 점검", type = "general-purpose", status = "running", model = "claude-haiku-5-5", effort = "low", tokens = 151000, size = 1000000, @out = 9800, startedAt = now - 241000, endedAt = (object)null, doing = "Bash ls assets" },
                new { id = "a3", description = "터미널 한글 폭 조사", type = "general-purpose", status = "completed", model = "claude-opus-5-5", effort = "high", tokens = 92000, size = 1000000, @out = 12000, startedAt = now - 600000, endedAt = now - 300000, doing = "" } } }));
    }

    void OpenSelected() { var s = CurSess(); if (s != null && s.Kind != null) { OpenGemini(s.Cwd, s.Title, s); return; } if (s != null) OpenTab(s.Title, s.Cwd, PsCmd(InnerArgs(s.Id, null)), s.Id); }
    void NewSession() { var p = CurProj(); if (p == null) return; string id = Guid.NewGuid().ToString(); OpenTab(p.Display + " · 새 세션", p.Dir, PsCmd(InnerArgs(null, id)), id); }
    public void DemoNewProj() { ShowNewProj(true); newName.Text = "잘못된/이름"; CreateProject(); }
    public void Demo() {
        OpenTab("시험 터미널", Scanner.Root, "powershell.exe -NoLogo -NoProfile -Command \"Get-ChildItem | Format-Table Name, LastWriteTime; Write-Host '한글 출력 시험 ✻ 색깔' -ForegroundColor Yellow; Start-Sleep 30\"", null);
        // 폴더별 탭 묶음을 보이려고, 하위 폴더 두 곳에 탭을 더 연다(시험 화면 전용).
        var subs = new List<string>(); try { subs = Directory.GetDirectories(Scanner.Root).Where(d => !System.IO.Path.GetFileName(d).StartsWith(".")).Take(2).ToList(); } catch { }
        for (int k = 0; k < subs.Count; k++) for (int i = 0; i < (k == 0 ? 3 : 2); i++) OpenTab(System.IO.Path.GetFileName(subs[k]) + " · 세션 " + (i + 1), subs[k], "powershell.exe -NoLogo -NoProfile -Command \"Start-Sleep 30\"", null);
    }

    // ---------- 보여 주기 화면 (--showcase --shot 파일): 가짜 프로젝트·세션으로 깔끔한 예시 화면을 찍는다 ----------
    public void Showcase() {
        w.Topmost = true; w.Activate();
        Func<string, string> D = n => System.IO.Path.Combine(Scanner.Root, n);
        SelectDir("블로그-자동화");
        OpenTab("글 초안 다듬기", D("블로그-자동화"), FakeTerm("지난주 초안 세 편 문장 다듬어 줘", new[] { "초안 3편을 읽었습니다", "문장 길이를 줄이고 소제목을 정리하는 중…" }), null);
        var main = tabs.LastOrDefault();
        OpenTab("마감일 알림 추가", D("할일-앱"), FakeTerm("할 일에 마감일 알림 기능 넣어 줘", new[] { "일정 모듈을 읽었습니다", "알림 화면을 만드는 중…" }), null);
        OpenTab("로그인 버그", D("할일-앱"), FakeTerm("로그인 후 화면이 하얗게 나와", new[] { "원인을 찾았습니다" }), null);
        OpenTab("월별 매출 그래프", D("데이터-분석"), FakeTerm("월별 매출 그래프 그려 줘", new[] { "그래프를 그렸습니다" }), null);
        if (main != null) Activate(main);
        var st = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
        st.Tick += delegate {
            st.Stop();
            foreach (var x in tabs) if (x != main) x.Started = true;
            foreach (var x in tabs) {
                if (x.Title.Contains("초안") || x.Title.Contains("마감일")) x.FakeBusy = true;
                else if (x.Title.Contains("로그인")) x.Unseen = true;
                else if (x.Title.Contains("매출")) x.FakeWait = true;
            }
            DemoData(); SetCat("plan"); UpdateStates(); RenderTabs(); Rescan();
            var s1 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(3200) };
            s1.Tick += delegate {
                s1.Stop(); Shot();
                // 플랜 아래로 내려 에이전트 부분도 한 장 찍는다(-agents.png).
                SetCat("agents");
                var sa = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                sa.Tick += delegate {
                    sa.Stop(); string keep0 = shot; shot = keep0.Replace(".png", "-agents.png"); Shot(); shot = keep0; SetCat("plan");
                    ShowAccountPicker();
                    var s2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(900) };
                    s2.Tick += delegate { s2.Stop(); string keep = shot; shot = keep.Replace(".png", "-account.png"); Shot(); shot = keep; w.Close(); };
                    s2.Start();
                };
                sa.Start();
            };
            s1.Start();
        };
        st.Start();
    }

    // ---------- 티저 영상 (--teaser 출력폴더): 가짜 자료로 화면을 차례로 바꾸며 초당 15장씩 찍는다 ----------
    static string FakeTerm(string ask, string[] lines) {
        var sb = new StringBuilder("powershell.exe -NoLogo -NoProfile -Command \"");
        sb.Append("Write-Host ''; Write-Host ' ✻ Claude Code' -ForegroundColor DarkYellow; Write-Host ''; Start-Sleep -Milliseconds 600; ");
        sb.Append("Write-Host ' > " + ask + "' -ForegroundColor White; Write-Host ''; Start-Sleep -Milliseconds 900; ");
        foreach (var l in lines) sb.Append("Write-Host ' ● " + l + "' -ForegroundColor Gray; Start-Sleep -Milliseconds 700; ");
        sb.Append("Start-Sleep 60\"");
        return sb.ToString();
    }
    public void Teaser(string outDir) {
        Directory.CreateDirectory(outDir);
        w.Topmost = true; w.Activate();
        string R0 = Scanner.Root;
        Func<string, string> D = n => System.IO.Path.Combine(R0, n);
        bool rec = true; var frames = new List<string>();
        RECT rc; GetWindowRect(new WindowInteropHelper(w).Handle, out rc);
        var jpg = System.Drawing.Imaging.ImageCodecInfo.GetImageEncoders().First(c => c.MimeType == "image/jpeg");
        var ep = new System.Drawing.Imaging.EncoderParameters(1); ep.Param[0] = new System.Drawing.Imaging.EncoderParameter(System.Drawing.Imaging.Encoder.Quality, 93L);
        var sw = Stopwatch.StartNew();
        var th = new System.Threading.Thread(() => {
            int n = 0;
            while (rec) {
                long due = n * 1000L / 15;
                long wait = due - sw.ElapsedMilliseconds; if (wait > 0) System.Threading.Thread.Sleep((int)wait);
                try {
                    using (var bmp = new System.Drawing.Bitmap(rc.R - rc.L, rc.B - rc.T))
                    using (var g = System.Drawing.Graphics.FromImage(bmp)) {
                        g.CopyFromScreen(rc.L, rc.T, 0, 0, bmp.Size);
                        bmp.Save(System.IO.Path.Combine(outDir, "f" + n.ToString("D5") + ".jpg"), jpg, ep);
                    }
                } catch { }
                n++;
            }
            File.WriteAllText(System.IO.Path.Combine(outDir, "info.txt"), n + " " + sw.ElapsedMilliseconds);
        }) { IsBackground = true };
        th.Start();
        var steps = new List<KeyValuePair<double, Action>> {
            new KeyValuePair<double, Action>(1.6, () => SelectDir("할일-앱")),
            new KeyValuePair<double, Action>(3.2, () => SelectDir("블로그-자동화")),
            new KeyValuePair<double, Action>(4.8, () => {
                OpenTab("블로그-자동화 · 글 초안 다듬기", D("블로그-자동화"), FakeTerm("지난주 초안 세 편 문장 다듬어 줘", new[] { "초안 3편을 읽었습니다", "문장 길이를 줄이고 소제목을 정리하는 중…" }), null);
                OpenTab("데이터-분석 · 매출 그래프", D("데이터-분석"), FakeTerm("월별 매출 그래프 그려 줘", new[] { "sales.csv 를 읽었습니다", "그래프를 그리는 중…" }), null);
                OpenTab("할일-앱 · 로그인 버그", D("할일-앱"), FakeTerm("로그인 후 화면이 하얗게 나와", new[] { "원인을 찾았습니다: 토큰 만료 처리 누락", "고치고 시험을 돌리는 중…" }), null);
                OpenTab("할일-앱 · 마감일 알림 추가", D("할일-앱"), FakeTerm("할 일에 마감일 알림 기능 넣어 줘", new[] { "일정 모듈을 읽었습니다", "에이전트 4명에게 나눠 맡깁니다", "알림 화면을 만드는 중…" }), null);
                DemoData(); SetCat("agents"); }),
            new KeyValuePair<double, Action>(10.5, () => { var t = tabs.FirstOrDefault(x => x.Title.StartsWith("블로그")); if (t != null) { Activate(t); DemoData(); SetCat("plan"); } }),
            new KeyValuePair<double, Action>(13.5, () => { var t = tabs.FirstOrDefault(x => x.Title.Contains("마감일")); if (t != null) { Activate(t); SetCat("agents"); } }),
            new KeyValuePair<double, Action>(18.5, () => { rec = false; }),
            new KeyValuePair<double, Action>(19.5, () => { w.Close(); }),
        };
        int si = 0;
        var tm = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(50) };
        tm.Tick += delegate {
            while (si < steps.Count && sw.Elapsed.TotalSeconds >= steps[si].Key) { try { steps[si].Value(); } catch (Exception ex) { Log("teaser: " + ex.Message); } si++; }
            if (si >= steps.Count) tm.Stop();
        };
        tm.Start();
    }
}

static class App {
    // 런처 안 Claude 세션에 붙이는 설정 파일을 이 PC의 런처 폴더 경로로 매번 새로 쓴다.
    static void WriteClaudeSettings() {
        try {
            string b = Launcher.BaseDir.Replace('\\', '/');
            string perm = b.Length > 1 && b[1] == ':' ? "//" + char.ToLowerInvariant(b[0]) + b.Substring(2) : b;
            var o = new Dictionary<string, object> {
                { "statusLine", new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + b + "/status-tee.js\"" }, { "refreshInterval", 2 } } },
                { "permissions", new Dictionary<string, object> { { "allow", new[] { "Edit(" + perm + "/plans/**)" } } } },
                // 내장 터미널(xterm.js)에서는 전체 화면 렌더러(fullscreen)가 휠 스크롤을 못 받는다. 새 계정은 기본값이 fullscreen일 수 있어 classic으로 고정한다.
                { "tui", "default" },
                // PermissionRequest·Elicitation: 허락 창이나 입력 요청이 뜨는 순간 임시 표시(-ask)를 남긴다. 허락 알림(Notification → -wait)은 6초쯤 늦게 온다.
                { "hooks", new Dictionary<string, object> { { "UserPromptSubmit", new[] { new Dictionary<string, object> { { "hooks", new[] { new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + b + "/status-tee.js\" busy" } } } } } } }, { "Stop", new[] { new Dictionary<string, object> { { "hooks", new[] { new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + b + "/status-tee.js\" idle" } } } } } } }, { "Notification", new[] { new Dictionary<string, object> { { "hooks", new[] { new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + b + "/status-tee.js\" wait" } } } } } } }, { "PermissionRequest", new[] { new Dictionary<string, object> { { "hooks", new[] { new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + b + "/status-tee.js\" ask" } } } } } } }, { "Elicitation", new[] { new Dictionary<string, object> { { "hooks", new[] { new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + b + "/status-tee.js\" ask" } } } } } } }, { "PreToolUse", new[] { new Dictionary<string, object> { { "matcher", "Bash|PowerShell" }, { "hooks", new[] { new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + b + "/agy-guard.js\"" } } } } } } }, { "SessionStart", new[] { new Dictionary<string, object> { { "hooks", new[] { new Dictionary<string, object> { { "type", "command" }, { "command", "node \"" + b + "/lmsg.js\" intro" } } } } } } } } }
            };
            string path = System.IO.Path.Combine(Launcher.BaseDir, "launcher-settings.json");
            string text = new JavaScriptSerializer().Serialize(o);
            if (!File.Exists(path) || File.ReadAllText(path, Encoding.UTF8) != text) File.WriteAllText(path, text, new UTF8Encoding(false));
            // 어드바이저를 끈 세션용: 같은 설정에 advisorModel 만 off 로 둔다(이 세션만 꺼지고 설정 파일은 그대로).
            // 빈 값("")은 끔이 아니라 기본 어드바이저(Opus)로 켜진다. "off" 라고 적어야 꺼진다(2026-12-10 직접 시험).
            o["advisorModel"] = "off";
            string path2 = System.IO.Path.Combine(Launcher.BaseDir, "launcher-settings-noadv.json");
            string text2 = new JavaScriptSerializer().Serialize(o);
            if (!File.Exists(path2) || File.ReadAllText(path2, Encoding.UTF8) != text2) File.WriteAllText(path2, text2, new UTF8Encoding(false));
        } catch { }
    }
    // 플랜·에이전트 칸은 korean-hud 모드(~/.claude/mods/korean-hud)가 채운다. 설치돼 있으면 런처 안 세션에 붙인다.
    // 사용자가 settings.json 에 따로 넣었으면 그 값이 이긴다.
    static void AddKoreanHud() {
        try {
            string home = Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR");
            if (string.IsNullOrEmpty(home)) home = System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), ".claude");
            string hud = System.IO.Path.Combine(home, "mods", "korean-hud");
            if (!File.Exists(System.IO.Path.Combine(hud, "hooks", "register.tsx"))) return;
            string cur = Environment.GetEnvironmentVariable("CLAUDE_CODE_PLUGIN_DIRS") ?? "";
            if (cur.IndexOf("korean-hud", StringComparison.OrdinalIgnoreCase) >= 0) return;
            string h = hud.Replace('\\', '/');
            Environment.SetEnvironmentVariable("CLAUDE_CODE_PLUGIN_DIRS", cur.Length > 0 ? cur + ";" + h : h);
        } catch { }
    }
    static object Load(string name) {
        using (var s = Assembly.GetExecutingAssembly().GetManifestResourceStream(name)) using (var r = new StreamReader(s, Encoding.UTF8)) return XamlReader.Parse(Gfx.Xaml(r.ReadToEnd()));
    }
    static readonly HashSet<string> shownErrors = new HashSet<string>();
    [STAThread]
    static void Main(string[] args) {
        try { Launcher.StartExe = Assembly.GetEntryAssembly().Location; Launcher.StartBuild = File.GetLastWriteTime(Launcher.StartExe); } catch { }
        // 인계 고정 기준 시험(창 없음): --top-test <원문 파일|-> <플랜 파일> <폴더> <출력 파일>. CLAUDE_LAUNCHER_FAULT=fixedtop 이면 고장을 흉내 낸다. 첫 지시·경고·logs/handoff.log 까지 FinishHandoff 와 같은 길로 만든다.
        if (args.Length >= 5 && args[0] == "--top-test") {
            string snap = args[1] != "-" && File.Exists(args[1]) ? File.ReadAllText(args[1], Encoding.UTF8) : null;
            string planT = File.Exists(args[2]) ? File.ReadAllText(args[2], Encoding.UTF8) : null; bool pend; string warn;
            int dly; if (int.TryParse(Environment.GetEnvironmentVariable("CLAUDE_LAUNCHER_TEST_DELAY") ?? "", out dly) && dly > 0 && dly < 60) Thread.Sleep(dly * 1000); // 실행 중 exe 를 바꿔 넣는 시험(옛 빌드 감지)
            string top = Launcher.BuildTop(snap, "(시험 플랜)", planT, args[3], out pend, out warn);
            if (warn != null) Launcher.HandoffLog("handoff warn (top-test): " + warn);
            File.WriteAllText(args[4], (warn != null ? "> [인계 경고] " + warn + "\n\n" : "") + top + "\n[pending] " + pend + "\n\n[first] " + Launcher.FirstInstruction("(인계 기록)", "(새 플랜)", pend), new UTF8Encoding(false)); return;
        }
        // 제미나이 작업자 첫 안내 시험: --gem-intro-test <출력 파일> <부른 탭 플랜 이름|->
        if (args.Length >= 3 && args[0] == "--gem-intro-test") { File.WriteAllText(args[1], Launcher.GemIntro("gemini-000000000000", args.Length >= 4 && args[3] == "notask" ? null : "mTEST", args[2] == "-" ? null : args[2]), new UTF8Encoding(false)); return; }
        // 정션·G: 판정 시험: --bases-test <폴더> <출력 파일> [규칙 파일…]
        if (args.Length >= 3 && args[0] == "--bases-test") {
            var sbt = new StringBuilder("bases=" + string.Join(" | ", Launcher.ProjectBases(args[1])) + "\nledger=" + (Launcher.FindUp(args[1], "확정기준.md") ?? "(없음)") + "\n");
            foreach (var f in args.Skip(3)) { string lab; bool ok = Launcher.RuleInScope(f, args[1], out lab); sbt.Append("rule " + f + " => " + ok + " (" + lab + ")\n"); }
            sbt.Append("skill ile-blog-reel => " + Launcher.SkillPathFor("ile-blog-reel", args[1]) + "\n");
            File.WriteAllText(args[2], sbt.ToString(), new UTF8Encoding(false)); return;
        }
        // 인계 기록 덧붙임(규칙·문서·사용자 지시 원문·스킬) 시험: --carry-test <대화기록> <폴더> <출력파일>
        // 인계 기록 전체(고정 기준·원문·편지) 시험: --carry-test2 <대화기록> <폴더> <출력파일>. 원문 파일은 대화 기록 이름(세션 id)으로 snapshots 에 생기므로 시험용 사본 이름을 쓴다.
        if (args.Length >= 4 && args[0] == "--carry-test2") {
            string sp; string all = Launcher.RunSnapshot(args[1], args[2], out sp); bool pend;
            string planT = args.Length >= 5 && File.Exists(args[4]) ? File.ReadAllText(args[4], Encoding.UTF8) : "요구: 시험\n1. [진행] 시험";
            string top = Launcher.FixedTop(all, "(시험 플랜)", planT, args[2], out pend);
            File.WriteAllText(args[3], top + "\n[pending] " + pend + "\n\n" + Launcher.SkillSection(args[1], args[2], all, sp) + "\n\n[goal] " + (Launcher.ActiveGoal(args[1]) ?? "(없음)"), new UTF8Encoding(false)); return;
        }
        // 압축 지시 시험: --compact-note-test <결과 파일> (런처 폴더 compact-items.json 을 읽은 뒤의 지시문)
        if (args.Length >= 2 && args[0] == "--compact-note-test") { Launcher.LoadCompactDefs(); File.WriteAllText(args[1], Launcher.BuildCompactNote(new List<string> { "origin" }, "시험 custom"), new UTF8Encoding(false)); return; }
        // 플랜 읽기 시험: --plan-parse-test <플랜 파일> <결과 파일>
        if (args.Length >= 3 && args[0] == "--plan-parse-test") {
            var nd = new List<string>(); var stp = new List<Tuple<int, string, string, string, string>>();
            string nm = Launcher.ParsePlan(File.ReadAllText(args[1], Encoding.UTF8), nd, stp);
            File.WriteAllText(args[2], "need=" + nm + "\nneeds=" + nd.Count + "\n" + string.Join("\n", nd.Select(x => "  - " + x)) + "\nstates=" + string.Join(" ", new[] { "완료", "진행", "대기", "승인전" }.Select(k => k + ":" + stp.Count(x => x.Item3 == k))) + " top=" + stp.Count(x => x.Item1 == 0) + " topfin=" + stp.Count(x => x.Item1 == 0 && (x.Item3 == "완료" || x.Item3 == "승인전")) + " topok=" + stp.Count(x => x.Item1 == 0 && x.Item3 == "완료") + "\nsteps=" + string.Join(" | ", stp.Select(x => x.Item2 + " " + x.Item3 + " " + x.Item4)), new UTF8Encoding(false)); return;
        }
        // 편지 옮기기 시험: --mail-move-test <기준 폴더> <옛 키> <새 키>
        if (args.Length >= 4 && args[0] == "--mail-move-test") { int mv = Launcher.MoveMail(args[1], args[2], args[3], !(args.Length >= 5 && args[4] == "sweep")); File.WriteAllText(System.IO.Path.Combine(args[1], "mail-move-result.txt"), "moved=" + mv, new UTF8Encoding(false)); return; }
        if (args.Length >= 4 && args[0] == "--carry-test") { File.WriteAllText(args[3], Launcher.SkillSection(args[1], args[2]) + "\n\n[goal] " + (Launcher.ActiveGoal(args[1]) ?? "(없음)"), new UTF8Encoding(false)); return; }
        string shot = args.Length >= 2 && args[0] == "--shot" ? args[1] : null;
        bool demo = args.Contains("--demo") || args.Contains("--np") || args.Contains("--selftest") || args.Contains("--showcase");
        bool np = args.Contains("--np");
        int sti = Array.IndexOf(args, "--selftest");
        string selftest = sti >= 0 && sti + 1 < args.Length ? args[sti + 1] : null;
        int tzi = Array.IndexOf(args, "--teaser"); string teaser = tzi >= 0 && tzi + 1 < args.Length ? args[tzi + 1] : null;
        Launcher.CompactTest = args.Contains("--compact-test"); Launcher.UltraTest = args.Contains("--ultra-test"); Launcher.TeamTest = args.Contains("--team-test"); Launcher.MailTest = args.Contains("--mail-test"); Launcher.GemChipTest = args.Contains("--gem-chip-test"); Launcher.OpenTest = args.Contains("--open-test"); Launcher.BusyMailTest = args.Contains("--busymail-test"); Launcher.AcctTest = args.Contains("--acct-test"); Launcher.HandoffTest = args.Contains("--handoff-test"); Launcher.IntentTest = args.Contains("--intent-test");
        int adi = Array.IndexOf(args, "--advisor-test"); if (adi >= 0 && adi + 1 < args.Length) Launcher.AdvisorTest = args[adi + 1];
        int swi = Array.IndexOf(args, "--switch-to"); if (swi >= 0 && swi + 1 < args.Length) Launcher.SwitchTo = args[swi + 1];
        if (shot != null) Launcher.LogPath = shot + ".log.txt";
        // Claude 세션 안에서 런처를 띄웠을 때 그 세션의 표시를 물려주지 않는다. 물려주면 새 세션이 하위 세션으로 여겨져 기록 저장·상태줄이 꺼진다.
        // NO_COLOR 도 뺀다. Claude의 도구 셸에는 NO_COLOR=1 이 걸려 있어, 그대로 물려받으면 터미널이 흑백으로 나온다.
        foreach (var k in new[] { "CLAUDE_CODE_CHILD_SESSION", "CLAUDE_CODE_SESSION_ID", "CLAUDECODE", "CLAUDE_PID", "CLAUDE_EFFORT", "CLAUDE_CODE_MESSAGING_SOCKET", "CLAUDE_CODE_MESSAGING_TOKEN", "CLAUDE_CODE_CHILD_NOTES_DIR", "CLAUDE_CODE_SESSION_ATTENDED", "CLAUDE_CODE_ENTRYPOINT", "CLAUDE_CODE_EXECPATH", "CLAUDE_LAUNCHER_TAB", "NO_COLOR" })
            Environment.SetEnvironmentVariable(k, null);
        // 다른 계정 탭 안에서 런처를 띄웠으면 그 계정 폴더(CLAUDE_CONFIG_DIR)를 물려받지 않는다. 기본 계정 탭과 바깥 창이 그 계정으로 열리는 것을 막는다.
        if (!string.IsNullOrEmpty(Environment.GetEnvironmentVariable("CLAUDE_CONFIG_DIR")) && Scanner.MainConfigEnv() == null) Environment.SetEnvironmentVariable("CLAUDE_CONFIG_DIR", null);
        Environment.SetEnvironmentVariable("COLORTERM", "truecolor");
        Environment.SetEnvironmentVariable("CLAUDE_LAUNCHER", "1");
        Environment.SetEnvironmentVariable("CLAUDE_LAUNCHER_DIR", Launcher.BaseDir);
        AddKoreanHud();
        AppDomain.CurrentDomain.UnhandledException += (s, e) => { try { File.AppendAllText(System.IO.Path.Combine(Launcher.BaseDir, "crash.txt"), DateTime.Now + " " + e.ExceptionObject + "\r\n"); } catch { } };
        if (shot == null) PendingMove.Run();
        try { Directory.CreateDirectory(Scanner.Root); } catch { }
        WriteClaudeSettings();
        Gfx.Detect(); Gfx.Apply();
        var app = new Application();
        app.DispatcherUnhandledException += (s, e) => {
            if (shot != null) File.AppendAllText(shot + ".err.txt", e.Exception.ToString() + "\n");
            else {
                // 1초 타이머에서 같은 예외가 되풀이되면 오류 창이 초마다 쌓인다(감사 5번). 같은 예외는 한 번만 띄우고 나머지는 crash.txt 에만 남긴다.
                string key = e.Exception.GetType().Name + "|" + e.Exception.Message;
                try { File.AppendAllText(System.IO.Path.Combine(Launcher.BaseDir, "cache", "crash.txt"), DateTime.Now.ToString("s") + " " + e.Exception + "\n"); } catch { }
                if (shownErrors.Add(key) && shownErrors.Count < 20) MessageBox.Show(e.Exception.ToString(), "Claude 런처 오류");
            }
            e.Handled = true;
        };
        try {
            app.Resources = (ResourceDictionary)Load("res.xaml");
            var w = (Window)Load("main.xaml");
            var l = new Launcher(w, shot, demo);
            Launcher.Log("그래픽: " + (Gfx.Lite ? "가볍게" : "전부") + (Gfx.Why.Length > 0 ? " (" + Gfx.Why + ")" : ""));
            int pji = Array.IndexOf(args, "--proj"); if (pji >= 0 && pji + 1 < args.Length) l.PreSelect(args[pji + 1]);
            int nwi = Array.IndexOf(args, "--width"); if (nwi >= 0 && nwi + 1 < args.Length) w.Width = double.Parse(args[nwi + 1]);
            w.Loaded += delegate {
                l.Rescan(); l.InitWeb();
                if (args.Contains("--showcase")) {
                    var sc = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
                    sc.Tick += delegate { sc.Stop(); l.Showcase(); };
                    sc.Start();
                } else if (teaser != null) {
                    var tz = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
                    tz.Tick += delegate { tz.Stop(); l.Teaser(teaser); };
                    tz.Start();
                } else if (selftest != null) {
                    var t0 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(2500) };
                    t0.Tick += delegate { t0.Stop(); l.SelfTest(selftest); };
                    t0.Start();
                } else if (demo && !args.Contains("--selftest")) {
                    var t1 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(1500) };
                    t1.Tick += delegate { t1.Stop(); if (np) l.DemoNewProj(); else { l.Demo(); l.DemoData(); int ci = Array.IndexOf(args, "--cat"); if (ci >= 0) l.SetCat(args[ci + 1]); if (args.Contains("--compact")) l.OpenCompact(); } };
                    t1.Start();
                    var t2 = new DispatcherTimer { Interval = TimeSpan.FromMilliseconds(6000) };
                    t2.Tick += delegate { t2.Stop(); l.Shot(); w.Close(); };
                    t2.Start();
                }
            };
            app.Run(w);
        } catch (Exception ex) {
            if (shot != null) File.WriteAllText(shot + ".err.txt", ex.ToString());
            else MessageBox.Show(ex.ToString(), "Claude 런처 오류");
        }
    }
}


// 런처를 옮긴 뒤 처음 켤 때 한 번 하는 일: 세션 기록을 새 프로젝트로 옮기고 예전 프로그램 폴더를 지운다.
// 예전 런처가 아직 켜져 있으면(세션이 기록을 쓰는 중일 수 있으면) 다음에 켤 때 다시 한다.
static class PendingMove {
    public static void Run() {
        string file = Path.Combine(Launcher.BaseDir, "pending-move.json");
        if (!File.Exists(file)) return;
        var log = new StringBuilder();
        try {
            var ser = new JavaScriptSerializer();
            var o = ser.DeserializeObject(File.ReadAllText(file)) as Dictionary<string, object>;
            string oldDir = Convert.ToString(o["oldDir"]);
            int me = Process.GetCurrentProcess().Id;
            foreach (var p in Process.GetProcessesByName("ClaudeLauncher")) {
                if (p.Id == me) continue;
                string path = null; try { path = p.MainModule.FileName; } catch { }
                if (path == null || path.StartsWith(oldDir, StringComparison.OrdinalIgnoreCase)) {
                    MessageBox.Show("예전 위치의 Claude 런처가 아직 켜져 있어 세션 기록을 옮기지 못했습니다.\n예전 런처를 닫은 뒤 이 런처를 다시 켜 주세요.", "Claude 런처", MessageBoxButton.OK, MessageBoxImage.Information);
                    return;
                }
            }
            bool allOk = true;
            foreach (var s in ((object[])o["sessions"]).Cast<Dictionary<string, object>>()) {
                string id = Convert.ToString(s["id"]), from = Convert.ToString(s["fromDir"]), to = Convert.ToString(s["toDir"]);
                string oldCwd = Convert.ToString(s["oldCwd"]), newCwd = Convert.ToString(s["newCwd"]);
                string src = Path.Combine(from, id + ".jsonl"), dst = Path.Combine(to, id + ".jsonl");
                if (!File.Exists(src)) { log.AppendLine("없음(이미 옮김?): " + src); continue; }
                try {
                    Directory.CreateDirectory(to);
                    // 기록 안의 작업 폴더(cwd)를 새 폴더로 바꾼다. 정확히 그 폴더인 것만 바꾸고 하위 폴더는 건드리지 않는다.
                    string oldJ = "\"cwd\":\"" + oldCwd.Replace("\\", "\\\\") + "\"", newJ = "\"cwd\":\"" + newCwd.Replace("\\", "\\\\") + "\"";
                    // 그 폴더 아래 하위 폴더(예: build)에서 쓴 줄도 새 경로로 바꾼다.
                    string oldSub = "\"cwd\":\"" + oldCwd.Replace("\\", "\\\\") + "\\\\", newSub = "\"cwd\":\"" + newCwd.Replace("\\", "\\\\") + "\\\\";
                    string text = File.ReadAllText(src, Encoding.UTF8).Replace(oldJ, newJ).Replace(oldSub, newSub);
                    File.WriteAllText(dst, text, new UTF8Encoding(false));
                    string srcDir = Path.Combine(from, id), dstDir = Path.Combine(to, id);
                    if (Directory.Exists(srcDir) && !Directory.Exists(dstDir)) Directory.Move(srcDir, dstDir);
                    File.Delete(src);
                    log.AppendLine("옮김: " + id + " → " + to);
                } catch (Exception ex) { allOk = false; log.AppendLine("실패: " + id + " · " + ex.Message); }
            }
            if (allOk && Directory.Exists(oldDir)) {
                try { Directory.Delete(oldDir, true); log.AppendLine("예전 폴더 지움: " + oldDir); }
                catch (Exception ex) { log.AppendLine("예전 폴더 일부를 지우지 못함: " + ex.Message); }
            }
            File.WriteAllText(Path.Combine(Launcher.BaseDir, "pending-move.log.txt"), log.ToString(), new UTF8Encoding(false));
            if (allOk) File.Move(file, Path.Combine(Launcher.BaseDir, "pending-move.done.json"));
        } catch (Exception ex) {
            try { File.WriteAllText(Path.Combine(Launcher.BaseDir, "pending-move.log.txt"), log + "\n오류: " + ex, new UTF8Encoding(false)); } catch { }
        }
    }
}
