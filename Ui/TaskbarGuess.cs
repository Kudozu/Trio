using System.Runtime.InteropServices;

namespace Trio;

/// <summary>
/// Barre masquée : Windows ne place plus ses icônes, on ne peut pas les lire. On estime donc le groupe du centre
/// d'après les applis ouvertes : une appli de plus (non épinglée) = une icône de plus, groupe centré.
/// shortcut: suppose « toujours regrouper les fenêtres d'une appli » (réglage par défaut de Windows) ; la vraie lecture corrige à la sortie de la barre
/// </summary>
static class TaskbarGuess
{
    static readonly Dictionary<IntPtr, string?> keyOf = new(); // appli de chaque fenêtre déjà vue (évite d'ouvrir chaque processus à chaque fois)
    static readonly Dictionary<string, string> names = new(StringComparer.OrdinalIgnoreCase); // appli → nom affiché par Windows

    /// <summary>
    /// Applis qui ont une fenêtre dans la barre (fenêtres principales visibles, sur ce bureau) : leur chemin,
    /// ou « uwp:titre » pour les applis du Store, qui passent toutes par le même programme mais ont chacune leur icône.
    /// </summary>
    public static HashSet<string> Apps()
    {
        var res = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var alive = new HashSet<IntPtr>();
        var now = DateTime.UtcNow;
        foreach (var h in gone.Where(p => now - p.Value > TimeSpan.FromSeconds(3)).Select(p => p.Key).ToList()) gone.Remove(h);
        EnumWindows((h, _) =>
        {
            if (gone.ContainsKey(h)) return true; // fermée : son icône s'en va déjà
            if (!IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero || GetWindowTextLength(h) == 0) return true;
            long ex = GetWindowLongPtr(h, -20 /* GWL_EXSTYLE */).ToInt64();
            if ((ex & 0x80 /* WS_EX_TOOLWINDOW */) != 0 && (ex & 0x40000 /* WS_EX_APPWINDOW */) == 0) return true;
            if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return true; // autre bureau, appli suspendue
            alive.Add(h);
            if (KeyOf(h) is string key) res.Add(key);
            return true;
        }, IntPtr.Zero);
        // Fenêtres annoncées par Windows mais pas encore prêtes (sans titre, encore cachées) : leur icône arrive, on la compte déjà.
        foreach (var (h, at) in announced.ToList())
        {
            if (!IsWindow(h) || now - at > TimeSpan.FromSeconds(3)) { announced.Remove(h); continue; }
            alive.Add(h);
            if (KeyOf(h) is string key) res.Add(key);
        }
        foreach (var h in keyOf.Keys.Where(h => !alive.Contains(h) && !gone.ContainsKey(h)).ToList()) keyOf.Remove(h);
        return res;
    }

    static readonly Dictionary<IntPtr, DateTime> announced = new(), gone = new();
    /// <summary>Fenêtre qui aura une icône dans la barre (principale, visible, ni fenêtre-outil, ni cachée par Windows).</summary>
    public static bool Eligible(IntPtr h)
    {
        if (!IsWindowVisible(h) || GetWindow(h, 4 /* GW_OWNER */) != IntPtr.Zero || Native.GetParent(h) != IntPtr.Zero) return false;
        long ex = GetWindowLongPtr(h, -20 /* GWL_EXSTYLE */).ToInt64();
        if ((ex & 0x80 /* WS_EX_TOOLWINDOW */) != 0 && (ex & 0x40000 /* WS_EX_APPWINDOW */) == 0) return false;
        if (DwmGetWindowAttribute(h, 14 /* DWMWA_CLOAKED */, out int cloaked, 4) == 0 && cloaked != 0) return false;
        return KeyOf(h) != null;
    }

    /// <summary>Fenêtre déjà comptée comme ayant une icône.</summary>
    public static bool Known(IntPtr h) => keyOf.ContainsKey(h);


    /// <summary>
    /// Windows prévient la barre qu'une fenêtre aura (ou n'aura plus) d'icône, avant de l'animer :
    /// on la compte tout de suite, pour décaler nos boutons avant que l'icône arrive.
    /// </summary>
    public static void Announce(IntPtr h, bool created)
    {
        if (h == IntPtr.Zero) return;
        if (created) { gone.Remove(h); announced[h] = DateTime.UtcNow; KeyOf(h); }
        else { announced.Remove(h); gone[h] = DateTime.UtcNow; }
    }

    /// <summary>Appli d'une fenêtre (mise en cache) : son programme, ou « uwp:titre » pour une appli du Store.</summary>
    static string? KeyOf(IntPtr h)
    {
        if (keyOf.TryGetValue(h, out var key)) return key;
        var cls = new System.Text.StringBuilder(64);
        Native.GetClassName(h, cls, cls.Capacity);
        Native.GetWindowThreadProcessId(h, out uint pid);
        string c = cls.ToString();
        // CoreWindow : intérieur d'une appli du Store, son icône est celle de son cadre (ApplicationFrameWindow)
        if (c is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Windows.UI.Core.CoreWindow" || pid == (uint)Environment.ProcessId) key = null;
        else if (c == "ApplicationFrameWindow")
        {
            var t = new System.Text.StringBuilder(256);
            GetWindowText(h, t, t.Capacity);
            key = t.Length > 0 ? "uwp:" + t : "uwp#" + h; // encore sans titre : une appli à part
            names[key] = t.ToString();
        }
        else
        {
            var (path, name) = ProcInfo.Get(pid);
            key = path;
            if (path != null) names[path] = name;
        }
        return keyOf[h] = key;
    }

    /// <summary>Noms des icônes épinglées, lus sur la barre visible (Windows écrit « épinglé » / « pinned » dans leur nom).</summary>
    public static HashSet<string> PinnedNames = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>Nom d'une icône d'appli lue sur la barre, et si elle est épinglée : « Firefox - 1 fenêtre en cours d'exécution épinglé ».</summary>
    public static (string Label, bool Pinned) Button(string name)
    {
        bool pinned = name.EndsWith("épinglé", StringComparison.OrdinalIgnoreCase) || name.EndsWith("épinglée", StringComparison.OrdinalIgnoreCase)
            || name.EndsWith("pinned", StringComparison.OrdinalIgnoreCase);
        int dash = name.IndexOf(" - ", StringComparison.Ordinal);
        var label = dash >= 0 ? name[..dash] : name;
        foreach (var m in new[] { " épinglée", " épinglé", " pinned" })
            if (label.EndsWith(m, StringComparison.OrdinalIgnoreCase)) label = label[..^m.Length];
        return (label.Trim(), pinned);
    }

    static HashSet<string>? pinned;
    static DateTime pinnedAt;

    /// <summary>
    /// Applis épinglées (leur icône reste même fermées) : raccourcis du dossier des épinglés, plus celles que Windows
    /// nomme « épinglé » sur la barre (applis du Store comme Claude, qui n'ont pas de raccourci là).
    /// </summary>
    public static HashSet<string> Pinned()
    {
        var res = new HashSet<string>(Shortcuts(), StringComparer.OrdinalIgnoreCase);
        foreach (var (key, name) in names) if (PinnedNames.Contains(name)) res.Add(key);
        return res;
    }

    static HashSet<string> Shortcuts()
    {
        var dir = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), @"Microsoft\Internet Explorer\Quick Launch\User Pinned\TaskBar");
        var at = Directory.Exists(dir) ? Directory.GetLastWriteTimeUtc(dir) : default;
        if (pinned != null && at == pinnedAt) return pinned;
        pinnedAt = at;
        pinned = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("WScript.Shell")!)!;
            foreach (var lnk in Directory.Exists(dir) ? Directory.GetFiles(dir, "*.lnk") : Array.Empty<string>())
                try { string t = shell.CreateShortcut(lnk).TargetPath; if (!string.IsNullOrEmpty(t)) pinned.Add(t); } catch { }
        }
        catch { }
        return pinned;
    }

    /// <summary>Icônes en plus (ou en moins) par rapport au moment où la barre a été lue.</summary>
    public static int Delta(HashSet<string> before, HashSet<string> now, HashSet<string> pinned) =>
        now.Count(a => !before.Contains(a) && !pinned.Contains(a)) - before.Count(a => !now.Contains(a) && !pinned.Contains(a));

    /// <summary>Groupe du centre agrandi de <paramref name="delta"/> icônes : centré, ou vers la droite si la barre est alignée à gauche.</summary>
    public static (int L, int R) Grow((int L, int R) zone, int delta, int iconW, int barLeft)
    {
        int d = delta * iconW;
        return zone.L - barLeft < iconW * 2 ? (zone.L, zone.R + d) : (zone.L - d / 2, zone.R + d - d / 2);
    }

    delegate bool EnumProc(IntPtr h, IntPtr l);
    [DllImport("user32.dll")] static extern bool EnumWindows(EnumProc proc, IntPtr l);
    [DllImport("user32.dll")] static extern bool IsWindowVisible(IntPtr h);
    [DllImport("user32.dll")] static extern bool IsWindow(IntPtr h);
    [DllImport("user32.dll")] static extern IntPtr GetWindow(IntPtr h, uint cmd);
    [DllImport("user32.dll")] static extern int GetWindowTextLength(IntPtr h);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] static extern int GetWindowText(IntPtr h, System.Text.StringBuilder s, int max);
    [DllImport("user32.dll")] static extern IntPtr GetWindowLongPtr(IntPtr h, int index);
    [DllImport("dwmapi.dll")] static extern int DwmGetWindowAttribute(IntPtr h, int attr, out int value, int size);
}
