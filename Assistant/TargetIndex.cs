using System.Diagnostics;
using System.Text.RegularExpressions;

namespace Visor.Assistant;

/// <summary>
/// What Jarvis can open by name: every installed app (Start menu, including Store apps via
/// shell:AppsFolder), folders in the user profile and on the drives, and files on the Desktop,
/// in Documents and in Downloads. Built on a low-priority background thread at startup and refreshed
/// every 15 minutes, so a voice command never waits for a disk scan.
/// </summary>
internal static class TargetIndex
{
    public enum Kind { App, Folder, File }
    public sealed record Target(Kind Kind, string Name, string Launch, int Depth)
    {
        public string Key { get; } = Normalize(Name);
    }

    private static volatile List<Target> _apps = new(), _folders = new(), _files = new();
    private static DateTime _built = DateTime.MinValue;
    private static int _building;

    private static readonly string Home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
    private static readonly HashSet<string> SkipDirs = new(StringComparer.OrdinalIgnoreCase)
    {
        "AppData", "node_modules", ".git", ".vs", ".idea", "bin", "obj", "$Recycle.Bin", "System Volume Information",
        "Windows", "WinSxS", "ProgramData", "Recovery", "PerfLogs", "__pycache__", ".nuget", ".cache", "packages",
    };

    /// <summary>Folders people ask for by a common name.</summary>
    private static readonly Dictionary<string, string> Known = new(StringComparer.OrdinalIgnoreCase)
    {
        ["downloads"] = Path.Combine(Home, "Downloads"),
        ["documents"] = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
        ["desktop"] = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
        ["pictures"] = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        ["photos"] = Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
        ["music"] = Environment.GetFolderPath(Environment.SpecialFolder.MyMusic),
        ["videos"] = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
        ["home"] = Home, ["user folder"] = Home, ["profile"] = Home,
        ["this pc"] = "shell:MyComputerFolder", ["my computer"] = "shell:MyComputerFolder", ["computer"] = "shell:MyComputerFolder",
        ["recycle bin"] = "shell:RecycleBinFolder", ["trash"] = "shell:RecycleBinFolder",
        ["startup"] = "shell:Startup", ["app data"] = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        ["program files"] = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
        ["temp"] = Path.GetTempPath(), ["screenshots"] = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyPictures), "Screenshots"),
        ["visor"] = AppConfig.Dir, ["visor settings"] = AppConfig.Dir,
    };

    public static void EnsureFresh()
    {
        if (DateTime.Now - _built < TimeSpan.FromMinutes(15) || Interlocked.Exchange(ref _building, 1) == 1) return;
        // Shell.Application needs an STA thread.
        var t = new Thread(Build) { IsBackground = true, Priority = ThreadPriority.Lowest, Name = "Visor.TargetIndex" };
        t.SetApartmentState(ApartmentState.STA);
        t.Start();
    }

    /// <summary>Waits briefly for the first index (only right after startup).</summary>
    public static void WaitForFirstBuild(int ms)
    {
        var sw = Stopwatch.StartNew();
        while (_built == DateTime.MinValue && sw.ElapsedMilliseconds < ms) Thread.Sleep(50);
    }

    private static void Build()
    {
        try
        {
            var apps = new List<Target>();
            AddAppsFolder(apps);
            AddShortcuts(apps); // classic shortcuts catch a few apps AppsFolder hides

            var folders = new List<Target>();
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType is DriveType.Fixed or DriveType.Removable))
            {
                string letter = drive.Name.Substring(0, 1);
                folders.Add(new Target(Kind.Folder, $"drive {letter}", drive.Name, 0));
                folders.Add(new Target(Kind.Folder, $"{letter} drive", drive.Name, 0));
                folders.Add(new Target(Kind.Folder, $"disk {letter}", drive.Name, 0));
                folders.Add(new Target(Kind.Folder, $"local disk {letter}", drive.Name, 0));
                ScanDirs(drive.Name, folders, depth: 0, maxDepth: 2);
            }
            ScanDirs(Home, folders, 0, 4);

            var files = new List<Target>();
            foreach (var root in new[] { "desktop", "documents", "downloads", "pictures", "videos", "music" })
                if (Directory.Exists(Known[root])) ScanFiles(Known[root], files, 0, 3);
            // Programs and games: executables in the usual install places and on each drive.
            var exeRoots = new List<string>
            {
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86),
                Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs"),
            };
            foreach (var drive in DriveInfo.GetDrives().Where(d => d.IsReady && d.DriveType == DriveType.Fixed))
                exeRoots.Add(drive.Name);
            foreach (var root in exeRoots.Where(Directory.Exists).Distinct(StringComparer.OrdinalIgnoreCase))
                ScanExes(root, files, 0, root.Length <= 3 ? 4 : 3);

            _apps = apps;
            _folders = folders;
            _files = files;
            _built = DateTime.Now;
        }
        catch { }
        finally { Volatile.Write(ref _building, 0); }
    }

    private static void AddAppsFolder(List<Target> apps)
    {
        try
        {
            var type = Type.GetTypeFromProgID("Shell.Application");
            if (type == null) return;
            dynamic shell = Activator.CreateInstance(type)!;
            dynamic folder = shell.NameSpace("shell:AppsFolder");
            foreach (dynamic item in folder.Items())
            {
                string name = item.Name;
                string id = item.Path; // AppUserModelID or a file path
                if (string.IsNullOrWhiteSpace(name) || name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                apps.Add(new Target(Kind.App, name, "shell:AppsFolder\\" + id, 0));
            }
        }
        catch { }
    }

    private static void AddShortcuts(List<Target> apps)
    {
        var options = new EnumerationOptions { RecurseSubdirectories = true, IgnoreInaccessible = true, AttributesToSkip = FileAttributes.ReparsePoint };
        foreach (var root in new[] { Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu) })
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                foreach (var f in Directory.EnumerateFiles(root, "*.lnk", options))
                {
                    string name = Path.GetFileNameWithoutExtension(f);
                    if (name.Contains("uninstall", StringComparison.OrdinalIgnoreCase)) continue;
                    if (apps.Any(a => string.Equals(a.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
                    apps.Add(new Target(Kind.App, name, f, 1));
                }
            }
            catch { }
        }
    }

    private static void ScanDirs(string dir, List<Target> into, int depth, int maxDepth)
    {
        if (depth >= maxDepth || into.Count > 60000) return;
        IEnumerable<string> subs;
        try { subs = Directory.EnumerateDirectories(dir); } catch { return; }
        foreach (var sub in subs)
        {
            try
            {
                var info = new DirectoryInfo(sub);
                if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                if (SkipDirs.Contains(info.Name) || info.Name.StartsWith('.')) continue;
                into.Add(new Target(Kind.Folder, info.Name, sub, depth + 1));
                ScanDirs(sub, into, depth + 1, maxDepth);
            }
            catch { }
        }
    }

    private static readonly string[] NotMainExe = { "unins", "uninstall", "crash", "update", "updater", "setup", "install", "helper",
        "service", "vc_redist", "vcredist", "dxsetup", "dotnet", "report", "elevate", "notification", "webhelper", "cefsharp", "squirrel" };

    private static bool IsHelperExe(string name) => NotMainExe.Any(n => name.Contains(n, StringComparison.OrdinalIgnoreCase));

    private static void ScanExes(string dir, List<Target> into, int depth, int maxDepth)
    {
        if (depth > maxDepth || into.Count > 60000) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir, "*.exe"))
            {
                string name = Path.GetFileNameWithoutExtension(f);
                if (!IsHelperExe(name)) into.Add(new Target(Kind.File, name, f, depth));
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var info = new DirectoryInfo(sub);
                if ((info.Attributes & (FileAttributes.Hidden | FileAttributes.System | FileAttributes.ReparsePoint)) != 0) continue;
                if (SkipDirs.Contains(info.Name) || info.Name.StartsWith('.') || info.Name.StartsWith("Windows", StringComparison.OrdinalIgnoreCase)) continue;
                ScanExes(sub, into, depth + 1, maxDepth);
            }
        }
        catch { }
    }

    private static void ScanFiles(string dir, List<Target> into, int depth, int maxDepth)
    {
        if (depth > maxDepth || into.Count > 20000) return;
        try
        {
            foreach (var f in Directory.EnumerateFiles(dir))
            {
                var attr = File.GetAttributes(f);
                if ((attr & (FileAttributes.Hidden | FileAttributes.System)) != 0) continue;
                into.Add(new Target(Kind.File, Path.GetFileNameWithoutExtension(f), f, depth));
            }
            foreach (var sub in Directory.EnumerateDirectories(dir))
            {
                var name = Path.GetFileName(sub);
                if (SkipDirs.Contains(name) || name.StartsWith('.')) continue;
                ScanFiles(sub, into, depth + 1, maxDepth);
            }
        }
        catch { }
    }

    // ---------- Lookup ----------

    public static string Normalize(string s)
    {
        s = s.ToLowerInvariant().Replace('_', ' ').Replace('-', ' ').Replace('.', ' ');
        s = Regex.Replace(s, @"[^\p{L}\p{Nd}\s+#]", " ");
        return Regex.Replace(s, @"\s+", " ").Trim();
    }

    /// <summary>Best match for a spoken name. <paramref name="kind"/> restricts the search when the user said "folder", "file" or "app".</summary>
    public static Target? Find(string spoken, Kind? kind)
    {
        string q = Normalize(spoken);
        if (q.Length == 0) return null;

        if (kind is null or Kind.Folder && Known.TryGetValue(q, out var known))
            return new Target(Kind.Folder, Titled(q), known, 0);

        Target? best = null;
        int bestScore = int.MaxValue;
        void Search(List<Target> list, int bias)
        {
            foreach (var t in list)
            {
                int s = Score(t.Key, q);
                if (s == int.MaxValue) continue;
                s = s * 10 + bias + Math.Min(t.Depth, 5);
                if (s < bestScore) { bestScore = s; best = t; }
            }
        }

        // Without a hint, apps win ties over folders, folders over files.
        if (kind is null or Kind.App) Search(_apps, 0);
        if (kind is null or Kind.File) Search(_files, 1);
        if (kind is null or Kind.Folder) Search(_folders, 2);
        return best;
    }

    /// <summary>0 exact, 1 starts with, 2 all words present, 3 substring, 4+ close misspelling, MaxValue no match.</summary>
    private static int Score(string name, string q)
    {
        if (name == q) return 0;
        if (name.StartsWith(q + " ", StringComparison.Ordinal) || name.StartsWith(q, StringComparison.Ordinal) && q.Length >= 4) return 1;
        var words = q.Split(' ');
        if (words.Length > 1 && words.All(w => Regex.IsMatch(name, $@"\b{Regex.Escape(w)}\b"))) return 2;
        if (q.Length >= 4 && name.Contains(q, StringComparison.Ordinal)) return 3;
        if (q.Length < 4) return int.MaxValue;
        // Speech misspellings ("spatifi"): compare with the whole name and with its first word.
        int d = Math.Min(Distance(name, q), Distance(name.Split(' ')[0], q));
        return d <= Math.Max(1, q.Length / 4) ? 4 + d : int.MaxValue;
    }

    private static int Distance(string a, string b)
    {
        if (Math.Abs(a.Length - b.Length) > 4) return 99;
        var prev = new int[b.Length + 1];
        var cur = new int[b.Length + 1];
        for (int j = 0; j <= b.Length; j++) prev[j] = j;
        for (int i = 1; i <= a.Length; i++)
        {
            cur[0] = i;
            for (int j = 1; j <= b.Length; j++)
                cur[j] = Math.Min(Math.Min(cur[j - 1] + 1, prev[j] + 1), prev[j - 1] + (a[i - 1] == b[j - 1] ? 0 : 1));
            (prev, cur) = (cur, prev);
        }
        return prev[b.Length];
    }

    private static string Titled(string s) => s.Length == 0 ? s : char.ToUpperInvariant(s[0]) + s[1..];

    /// <summary>VISOR_DRYRUN_COMMANDS=1: log what would be opened instead of opening it (for testing).</summary>
    public static readonly bool DryRun = Environment.GetEnvironmentVariable("VISOR_DRYRUN_COMMANDS") == "1";

    /// <summary>
    /// A program's install folder ("Genshin Impact") usually means "run the program": find its main exe
    /// (named like the folder or the request, or a launcher), two levels deep. Null if there isn't a clear one.
    /// </summary>
    public static string? MainExe(string folder, string request)
    {
        if (!Directory.Exists(folder)) return null;
        var options = new EnumerationOptions { RecurseSubdirectories = true, MaxRecursionDepth = 2, IgnoreInaccessible = true };
        List<string> exes;
        try { exes = Directory.EnumerateFiles(folder, "*.exe", options).Where(f => !IsHelperExe(Path.GetFileNameWithoutExtension(f))).Take(200).ToList(); }
        catch { return null; }
        if (exes.Count == 0) return null;
        if (exes.Count == 1) return exes[0];

        string want = Normalize(request).Replace(" ", ""), dirName = Normalize(Path.GetFileName(folder.TrimEnd('\\'))).Replace(" ", "");
        string? best = null;
        int bestScore = int.MaxValue;
        foreach (var e in exes)
        {
            string n = Normalize(Path.GetFileNameWithoutExtension(e)).Replace(" ", "");
            int s = n == want || n == dirName ? 0
                : n.Contains(want) || want.Contains(n) && n.Length >= 4 || n.Contains(dirName) ? 1
                : n.Contains("launcher") ? 2
                : Math.Min(Distance(n, want), Distance(n, dirName)) is var d && d <= Math.Max(2, want.Length / 3) ? 3 + d
                : int.MaxValue;
            s = s == int.MaxValue ? s : s * 10 + (e.Count(c => c == '\\') - folder.Count(c => c == '\\'));
            if (s < bestScore) { bestScore = s; best = e; }
        }
        return best;
    }

    /// <summary>Opens a target. A matched program folder runs the program instead, unless the user asked for the folder.</summary>
    public static void Open(Target t, bool folderRequested)
    {
        if (t.Kind == Kind.Folder && !folderRequested && !t.Launch.StartsWith("shell:") && MainExe(t.Launch, t.Name) is { } exe)
            t = new Target(Kind.File, Path.GetFileNameWithoutExtension(exe), exe, t.Depth);
        Open(t);
    }

    public static void Open(Target t)
    {
        if (DryRun)
        {
            try { File.AppendAllText(Path.Combine(AppConfig.Dir, "commands.log"), $"[{DateTime.Now:HH:mm:ss}] {t.Kind}: {t.Name} -> {t.Launch}\r\n"); } catch { }
            return;
        }
        try
        {
            if (t.Kind == Kind.Folder || t.Launch.StartsWith("shell:", StringComparison.OrdinalIgnoreCase))
                Process.Start(new ProcessStartInfo("explorer.exe", $"\"{t.Launch}\"") { UseShellExecute = true });
            else
            {
                // Run the file itself (programs, pictures, videos open in their default app).
                var psi = new ProcessStartInfo(t.Launch) { UseShellExecute = true };
                if (t.Launch.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    psi.WorkingDirectory = Path.GetDirectoryName(t.Launch) ?? ""; // games expect their own folder
                Process.Start(psi);
            }
        }
        catch { }
    }
}
