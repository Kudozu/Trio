using System.Drawing.Drawing2D;
using System.Drawing.Imaging;
using System.Drawing.Text;
using System.Windows.Automation;
using Microsoft.Win32;

namespace Trio;

/// <summary>
/// Les boutons posés sur les barres des tâches. Chaque bouton (logo, micro, dictée, sortie audio, lecteur, batteries)
/// se met sur l'écran 1, l'écran 2 ou les deux (<see cref="AppSettings.TaskbarScreens"/>). Chaque barre place ses
/// boutons à part : on peut les glisser, et ils ne recouvrent jamais les boutons de Windows.
/// </summary>
sealed class TaskbarWidgets : IDisposable
{
    public static readonly string[] MediaKeys = { "trio", "mic", "dictate", "output", "player" };
    static readonly Bitmap logo = AppInfo.LogoBitmap(64); // bouton de l'appli (redimensionné au dessin)

    readonly TrayApp app;
    readonly List<TaskbarBar> bars = new(); // une par barre des tâches détectée (écran 1 = principale)
    readonly WinTimer zoneWatch = new() { Interval = 15000 };
    readonly WinTimer trayWatch = new() { Interval = 1000 }; // shortcut: Windows ne signale pas quand la zone de notification change de largeur
    readonly WinTimer micMeter = new() { Interval = 100 };   // niveau du micro sur son bouton, seulement micro actif
    readonly ShellWatcher shell;

    public TaskbarWidgets(TrayApp app)
    {
        this.app = app;
        EnsureBars();
        app.Mic.Changed += Refresh;
        app.Volume.Media.Changed += Refresh;
        app.Battery.Changed += Refresh;
        app.Audio.DefaultChanged += _ => Refresh();
        Theme.Changed += Refresh;
        SystemEvents.DisplaySettingsChanged += OnDisplay;
        // Une icône apparaît près de l'horloge : les boutons proches se décalent.
        trayWatch.Tick += (_, _) => { foreach (var b in bars) b.CheckTray(); };
        // Une appli s'ouvre ou se ferme : les icônes du centre changent de largeur.
        // Windows anime l'élargissement des icônes du centre : on relit leurs places pendant et après l'animation.
        shell = new ShellWatcher(() =>
        {
            Debounce.Run("taskbar-zones", 250, RescanZones);
            Debounce.Run("taskbar-zones-2", 1200, RescanZones);
            Debounce.Run("taskbar-zones-3", 3000, RescanZones);
        });
        // shortcut: filet de sécurité (icône ajoutée sans nouvelle fenêtre…), relu toutes les 15 s (~20 ms) ; à remplacer si Windows signale un jour ces changements
        zoneWatch.Tick += (_, _) => RescanZones();
        micMeter.Tick += (_, _) =>
        {
            float peak = 0;
            try { peak = app.Mic.Device?.AudioMeterInformation.MasterPeakValue ?? 0; } catch { }
            foreach (var b in bars) b.SetMicLevel(peak);
        };
        foreach (var b in bars) b.ReadZones();
        Refresh();
    }

    /// <summary>Relit les places des icônes de Windows ; replace nos boutons seulement si elles ont changé.</summary>
    void RescanZones()
    {
        if (EnsureBars()) { foreach (var b in bars) b.ReadZones(); Refresh(); return; } // barre ajoutée ou retirée
        foreach (var b in bars) if (b.HasStrips && b.ReadZones()) b.Layout();
    }

    /// <summary>Bouton micro : panneau pour couper le micro partout ou appli par appli (reclic : le ferme).</summary>
    void OpenMicPanel()
    {
        var f = app.Mic.Flyout;
        if (f.Visible && f.Host == null) { f.Hide(); return; }
        f.ShowTab(0);
    }

    void OnDisplay(object? s, EventArgs e) => app.Ui.Post(_ => { EnsureBars(); foreach (var b in bars) b.ReadZones(); Refresh(); }, null);

    /// <summary>Une <see cref="TaskbarBar"/> par barre des tâches présente ; vrai si leur nombre a changé.</summary>
    bool EnsureBars()
    {
        int n = Taskbars.All(refresh: true).Count;
        if (n == bars.Count) return false;
        while (bars.Count > n) { bars[^1].Dispose(); bars.RemoveAt(bars.Count - 1); }
        while (bars.Count < n) bars.Add(new TaskbarBar(app, bars.Count));
        return true;
    }

    /// <summary>Famille du bouton (toutes les batteries partagent le même choix d'écran).</summary>
    public static string Kind(string key) => key.StartsWith("battery:") ? "battery" : key;

    /// <summary>Écrans du bouton : 0 masqué, 1 écran 1, 2 écran 2, 3 les deux.</summary>
    public int Screens(string kind) => app.Settings.TaskbarScreens.TryGetValue(kind, out int v) ? v : 1;

    public void SetScreens(string kind, int v)
    {
        app.Settings.TaskbarScreens[kind] = v;
        app.Settings.Save();
        Refresh();
    }

    public void Refresh()
    {
        var groups = new Dictionary<string, List<TaskbarStrip.Item>>();
        var s = app.Settings;
        groups["trio"] = new() { new("", null, null, app.ShowMain, "Ouvrir " + AppInfo.Name, Image: logo) }; // logo qui ouvre l'appli
        bool muted = app.Mic.Muted || app.Mic.Device == null;
        var dim = Theme.TaskbarDark ? Color.FromArgb(150, 150, 150) : Color.FromArgb(110, 110, 110);
        var micMenu = app.Mic.Icon.Notify.ContextMenuStrip;
        var volMenu = app.Volume.Icon.Notify.ContextMenuStrip;
        groups["mic"] = new() { new(muted ? Glyphs.MicOff : Glyphs.Mic, muted ? Theme.Danger : Theme.Ok, null, OpenMicPanel,
            (muted ? "Micro coupé" : "Micro actif") + " — cliquer pour couper le micro de chaque appli", Menu: micMenu) };
        groups["dictate"] = new() { new(Glyphs.Dictate, app.Mic.Dictating ? AppInfo.Brand : null, null, app.Mic.ToggleDictation,
            app.Mic.Dictating ? "Dictée continue active : cliquez dans un champ de texte pour y écrire en parlant. Cliquer ici pour arrêter."
                              : "Dictée continue : cliquer, puis cliquer dans les champs de texte où écrire en parlant", Menu: micMenu) };
        var dev = app.Volume.Device?.FriendlyName ?? "Aucune sortie audio";
        groups["output"] = new() { new(VolumeModule.OutputGlyph(dev), null, null, app.Volume.NextOutput,
            $"Sortie : {dev}\nCliquer pour passer à la sortie suivante, clic droit pour choisir", Menu: app.Volume.OutputMenu) };
        var md = app.Volume.Media;
        if (md.HasSession)
        {
            // Lecteur : icône de l'appli + précédent / lecture / suivant, un seul bloc qu'on déplace d'un coup.
            groups["player"] = new()
            {
                new(Glyphs.Music, null, null, () => app.Volume.Flyout.ShowTab(0), $"{md.AppName} : {md.Title}", Image: md.AppIcon, Menu: volMenu),
                new(Glyphs.Prev, dim, null, md.Previous, "Précédent", Cell: 30, Px: 10, Menu: volMenu),
                new(md.Playing ? Glyphs.PauseSolid : Glyphs.PlaySolid, null, null, md.PlayPause, md.Playing ? "Pause" : "Lecture", Cell: 30, Px: 11, Menu: volMenu),
                new(Glyphs.Next, dim, null, md.Next, "Suivant", Cell: 30, Px: 10, Menu: volMenu),
            };
        }
        var batteryKeys = new List<string>();
        var menu = app.Battery.Icon.Notify.ContextMenuStrip;
        foreach (var d in app.Battery.TrayDevices) // un bouton par appareil épinglé (sinon le plus faible)
        {
            int p = d.Percent!.Value;
            string key = "battery:" + d.Id;
            batteryKeys.Add(key);
            // Ce qui s'affiche se choisit par l'exemple (Réglages des batteries), comme les couleurs.
            var (_, icon, gauge, pctText) = BatteryFlyout.TaskbarShows[Math.Clamp(s.TaskbarBatteryShow, 0, BatteryFlyout.TaskbarShows.Length - 1)];
            Color? level = s.BatteryColors ? Theme.BatteryColor(p, s.LowBatteryThreshold) : null; // mêmes couleurs que le panneau
            Action open = () => app.Battery.Flyout.Toggle();
            string tip = $"{d.Name} : {p} %" + (app.Battery.Estimate(d.Id) is { } left ? $" · {left}" : "");
            var items = new List<TaskbarStrip.Item>();
            if (icon) items.Add(new(d.Glyph, level, !gauge && pctText ? $"{p}%" : null, open, tip, Cell: 30, Px: 13, Menu: menu));
            if (gauge) items.Add(new(Theme.BatteryGlyph(p), level, pctText ? $"{p}%" : null, open, tip, Cell: 32, Px: 15, Menu: menu));
            if (!icon && !gauge) items.Add(new("", null, $"{p}%", open, tip, Cell: 14, Menu: menu));
            groups[key] = items;
        }

        for (int i = 0; i < bars.Count; i++)
        {
            int bit = 1 << i;
            var mine = groups.Where(g => (Screens(Kind(g.Key)) & bit) != 0).ToDictionary(g => g.Key, g => g.Value);
            bars[i].Apply(mine, batteryKeys.Where(mine.ContainsKey).ToList());
        }
        trayWatch.Enabled = bars.Any(b => b.HasStrips);
        zoneWatch.Enabled = trayWatch.Enabled;
        micMeter.Enabled = s.TaskbarMicLevel && !muted && bars.Any(b => b.Shows("mic"));
        if (!micMeter.Enabled) foreach (var b in bars) b.SetMicLevel(0);
        Memory.TrimSoon(10_000); // une fois l'activité retombée (titre, batterie, micro…), on rend la mémoire
    }

    /// <summary>Remet tous les boutons à leur place par défaut, sur les deux écrans.</summary>
    public void ResetPositions()
    {
        app.Settings.TaskbarX.Clear();
        app.Settings.Save();
        foreach (var b in bars) b.Layout();
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplay;
        trayWatch.Dispose();
        zoneWatch.Dispose();
        micMeter.Dispose();
        shell.Dispose();
        foreach (var b in bars) b.Dispose();
    }
}

/// <summary>
/// Barres des tâches présentes : la principale (écran 1), puis les secondaires de gauche à droite. Windows n'en met
/// sur les autres écrans que si « Afficher ma barre des tâches sur tous les écrans » est activé.
/// </summary>
static class Taskbars
{
    static List<IntPtr> cache = new();

    public static List<IntPtr> All(bool refresh = false)
    {
        if (!refresh && cache.Count > 0 && cache.All(Native.IsWindow)) return cache;
        var list = new List<IntPtr>();
        var main = Native.FindWindow("Shell_TrayWnd", null);
        if (main != IntPtr.Zero) list.Add(main);
        var others = new List<(IntPtr H, int Left)>();
        for (IntPtr h = IntPtr.Zero; (h = Native.FindWindowEx(IntPtr.Zero, h, "Shell_SecondaryTrayWnd", null)) != IntPtr.Zero;)
            others.Add((h, Native.GetWindowRect(h, out var r) ? r.Left : 0));
        list.AddRange(others.OrderBy(o => o.Left).Select(o => o.H));
        return cache = list;
    }

    /// <summary>Choix proposés pour un bouton : Masqué, Écran 1 … Écran N, puis Les deux / Tous (à partir de 2 écrans).</summary>
    public static string[] Choices(int n)
    {
        var c = new List<string> { "Masqué" };
        for (int i = 1; i <= Math.Max(1, n); i++) c.Add(n <= 1 ? "Affiché" : $"Écran {i}" + (i == 1 ? " (principal)" : ""));
        if (n >= 2) c.Add(n == 2 ? "Les deux" : "Tous les écrans");
        return c.ToArray();
    }

    /// <summary>Réglage (masque d'écrans, -1 = tous) → position dans <see cref="Choices"/>.</summary>
    public static int IndexOf(int value, int n)
    {
        n = Math.Max(1, n);
        int full = (1 << n) - 1;
        if (value == 0) return 0;
        if (n >= 2 && (value & full) == full) return n + 1;
        int bit = System.Numerics.BitOperations.TrailingZeroCount(value);
        return bit < n ? bit + 1 : 0;
    }

    /// <summary>Position dans <see cref="Choices"/> → réglage.</summary>
    public static int ValueOf(int index, int n) => index <= 0 ? 0 : index > Math.Max(1, n) ? -1 : 1 << (index - 1);
}

/// <summary>
/// Une barre des tâches (écran 1 : celle de Windows principale ; écran 2 : la barre secondaire, qui n'existe que si
/// « Afficher la barre des tâches sur tous les écrans » est activé). Positions enregistrées à part pour chaque barre.
/// Numérotation : écran 1 = barre principale, puis les autres de gauche à droite.
/// </summary>
sealed class TaskbarBar : IDisposable
{
    readonly TrayApp app;
    readonly int screen;
    readonly Dictionary<string, TaskbarStrip> strips = new();
    readonly Dictionary<string, (int L, int R)> placed = new();
    List<string> batteryKeys = new();
    List<(int L, int R)> windowsZones = new();
    int trayLeft;

    public TaskbarBar(TrayApp app, int screen) => (this.app, this.screen) = (app, screen);

    public IntPtr Handle() { var all = Taskbars.All(); return screen < all.Count ? all[screen] : IntPtr.Zero; }
    public Rectangle Rect() => Native.GetWindowRect(Handle(), out var r) ? r.ToRect() : Rectangle.Empty;
    /// <summary>Échelle tirée de la hauteur de cette barre (48 px à 100 %) : les boutons suivent la taille de chaque écran.</summary>
    public float Scale { get { int h = Rect().Height; return h > 0 ? h / 48f : 1; } }

    string SaveKey(string key) => screen == 0 ? key : $"{screen + 1}:{key}";
    public bool HasStrips => strips.Values.Any(x => x.StripWidth > 0);
    public bool Shows(string key) => strips.TryGetValue(key, out var st) && st.StripWidth > 0;

    public void SetMicLevel(float peak) { if (strips.TryGetValue("mic", out var st)) st.SetLevel(peak); }

    public void Apply(Dictionary<string, List<TaskbarStrip.Item>> groups, List<string> batteryKeys)
    {
        this.batteryKeys = batteryKeys;
        var s = app.Settings;
        bool present = Handle() != IntPtr.Zero;
        foreach (var key in TaskbarWidgets.MediaKeys.Concat(strips.Keys.Where(k => k.StartsWith("battery:"))).Concat(batteryKeys).Distinct().ToList())
        {
            if (!strips.TryGetValue(key, out var st))
            {
                if (!present || !groups.ContainsKey(key)) continue;
                strips[key] = st = new TaskbarStrip(key, this);
            }
            int oldW = st.StripWidth;
            st.SetItems(present && groups.TryGetValue(key, out var items) ? items : new());
            // Batterie déplacée à la main : quand sa largeur change (affichage choisi, 100 % → 99 %…), son bord droit
            // reste en place, comme pour celles rangées près de l'horloge.
            if (key.StartsWith("battery:") && oldW > 0 && st.StripWidth > 0 && st.StripWidth != oldW && s.TaskbarX.TryGetValue(SaveKey(key), out int x))
                s.TaskbarX[SaveKey(key)] = x + oldW - st.StripWidth;
        }
        trayLeft = TrayLeft();
        Layout();
    }

    public void CheckTray() { if (!HasStrips) return; int l = TrayLeft(); if (l != trayLeft) { trayLeft = l; Layout(); } }


    /// <summary>Place tous les boutons : d'abord ceux déplacés à la main, puis les autres à leur place par défaut.</summary>
    public void Layout()
    {
        var tb = Rect();
        if (tb.IsEmpty) return;
        float sc = Scale;
        var windows = Blocked(sc);
        var blocked = new List<(int L, int R)>(windows);
        var saved = app.Settings.TaskbarX;
        placed.Clear();

        void Put(string key, int desired, int dir = 0)
        {
            var st = strips[key];
            int left = Fit(desired, st.StripWidth, tb.Left, tb.Right, blocked, dir);
            // Plus aucune place libre sur la barre : masqué plutôt que posé sur un bouton de Windows.
            if (Overlaps(left, st.StripWidth, windows) || Overlaps(left, st.StripWidth, placed.Values)) { st.HideStrip(); return; }
            blocked.Add((left, left + st.StripWidth));
            placed[key] = (left, left + st.StripWidth);
            st.Place(left);
        }

        var visible = strips.Where(p => p.Value.StripWidth > 0).Select(p => p.Key).ToList();

        // Boutons placés à la main : une icône de Windows qui s'élargit les pousse juste assez, dans l'ordre, sans qu'aucun saute par-dessus
        // un autre ; ils reviennent à leur place dès qu'elle est libre (la place choisie reste enregistrée).
        var mine = visible.Where(k => saved.ContainsKey(SaveKey(k))).Select(k => (Key: k, X: saved[SaveKey(k)], W: strips[k].StripWidth)).ToList();
        int Away((string Key, int X, int W) s) // -1 : poussé vers la gauche (obstacle le plus proche à droite), +1 : vers la droite
        {
            int mid = s.X + s.W / 2;
            var near = windows.OrderBy(z => mid < z.L ? z.L - mid : mid > z.R ? mid - z.R : 0).FirstOrDefault();
            return windows.Count == 0 || mid < near.L + (near.R - near.L) / 2L ? -1 : 1; // déjà dessus : vers le bord le plus proche
        }
        int edge = int.MaxValue;
        foreach (var s in mine.Where(s => Away(s) < 0).OrderByDescending(s => s.X))
        {
            Put(s.Key, Math.Min(s.X, edge - s.W), -1);
            if (placed.TryGetValue(s.Key, out var p)) edge = p.L;
        }
        edge = int.MinValue;
        foreach (var s in mine.Where(s => Away(s) > 0).OrderBy(s => s.X))
        {
            Put(s.Key, Math.Max(s.X, edge), 1);
            if (placed.TryGetValue(s.Key, out var p)) edge = p.R;
        }

        // Par défaut : logo, micro, sortie et lecteur juste à gauche des icônes du centre, batteries juste à gauche de la zone de notification.
        int center = tb.Left + tb.Width / 2;
        int anchor = windowsZones.Where(z => z.L <= center && center <= z.R).Select(z => z.L).DefaultIfEmpty(center - (int)(260 * sc)).First() - (int)(8 * sc);
        foreach (var k in Enumerable.Reverse(TaskbarWidgets.MediaKeys).Where(k => visible.Contains(k) && !saved.ContainsKey(SaveKey(k))))
        {
            Put(k, anchor - strips[k].StripWidth);
            if (placed.TryGetValue(k, out var pl)) anchor = pl.L;
        }
        anchor = (trayLeft > 0 ? trayLeft : tb.Right - (int)(240 * sc)) - (int)(8 * sc);
        foreach (var k in Enumerable.Reverse(batteryKeys).Where(k => visible.Contains(k) && !saved.ContainsKey(SaveKey(k))))
        {
            Put(k, anchor - strips[k].StripWidth);
            if (placed.TryGetValue(k, out var pl)) anchor = pl.L;
        }
    }

    /// <summary>Place libre la plus proche pour ce bouton pendant qu'on le glisse : jamais sur un bouton de Windows ni sur un autre bouton Trio.</summary>
    public int FitFor(TaskbarStrip st, int desired)
    {
        var tb = Rect();
        var blocked = Blocked(Scale);
        blocked.AddRange(placed.Where(p => p.Key != st.Key).Select(p => p.Value));
        return Fit(desired, st.StripWidth, tb.Left, tb.Right, blocked);
    }

    /// <summary>Lâché à cette place (elle était libre) : c'est sa place choisie ; les autres gardent la leur.</summary>
    public void DropAt(TaskbarStrip st, int left)
    {
        app.Settings.TaskbarX[SaveKey(st.Key)] = left;
        Layout();
        app.Settings.Save();
    }

    static bool Overlaps(int left, int w, IEnumerable<(int L, int R)> zones) => zones.Any(z => left < z.R && left + w > z.L);

    /// <summary>Zones interdites : boutons de Windows (avec une petite marge) et zone de notification à jour.</summary>
    List<(int L, int R)> Blocked(float sc)
    {
        int m = (int)(4 * sc);
        var list = windowsZones.Select(z => (z.L - m, z.R + m)).ToList();
        if (trayLeft > 0) list.Add((trayLeft - m, int.MaxValue / 2));
        return list;
    }

    /// <summary>
    /// Lit où sont les boutons de Windows sur la barre (Démarrer, recherche, applis, zone de notification, heure)
    /// avec UI Automation. Seulement au démarrage et quand une appli s'ouvre ou se ferme : rien ne tourne entre-temps.
    /// </summary>
    public bool ReadZones()
    {
        var res = new List<(int L, int R)>();
        var h = Handle();
        var tb = Rect();
        if (h == IntPtr.Zero) { bool had = windowsZones.Count > 0; windowsZones = res; return had; }
        try
        {
            var all = AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants, Condition.TrueCondition);
            foreach (AutomationElement e in all)
            {
                var c = e.Current;
                var r = c.BoundingRectangle;
                if (r.IsEmpty || r.Width <= 0 || r.Width > tb.Width / 2.0) continue; // cadres qui couvrent toute la barre
                if (c.ClassName.StartsWith("WindowsForms") || c.ClassName is "ReBarWindow32" or "MSTaskSwWClass") continue; // nos boutons ; anciens rectangles périmés
                res.Add(((int)r.Left, (int)Math.Ceiling(r.Right)));
            }
        }
        catch { }
        var merged = Merge(res);
        bool changed = !merged.SequenceEqual(windowsZones);
        windowsZones = merged;
        Memory.TrimSoon(); // UI Automation charge des bibliothèques : on rend la mémoire ensuite
        return changed;
    }

    static List<(int L, int R)> Merge(List<(int L, int R)> zones)
    {
        var res = new List<(int L, int R)>();
        foreach (var z in zones.OrderBy(z => z.L))
        {
            if (res.Count > 0 && z.L <= res[^1].R) res[^1] = (res[^1].L, Math.Max(res[^1].R, z.R));
            else res.Add(z);
        }
        return res;
    }

    /// <summary>
    /// Position la plus proche de <paramref name="x"/> où un bouton de largeur <paramref name="w"/> tient
    /// entre <paramref name="min"/> et <paramref name="max"/> sans toucher aucune zone bloquée.
    /// </summary>
    /// <param name="dir">-1 : seulement à gauche de x (ou sur x), +1 : seulement à droite, 0 : au plus près. Sans place de ce côté : au plus près.</param>
    public static int Fit(int x, int w, int min, int max, IEnumerable<(int L, int R)> blocked, int dir = 0)
    {
        int best = Math.Clamp(x, min, Math.Max(min, max - w));
        long bestDist = long.MaxValue;
        int start = min;
        foreach (var (l, r) in blocked.OrderBy(b => b.L).Append((max, max)))
        {
            int end = Math.Min(l, max);
            if (end - start >= w && !(dir < 0 && start > x) && !(dir > 0 && end - w < x))
            {
                int c = Math.Clamp(x, start, end - w);
                long dist = Math.Abs((long)c - x);
                if (dist < bestDist) { bestDist = dist; best = c; }
            }
            start = Math.Max(start, r);
        }
        return bestDist == long.MaxValue && dir != 0 ? Fit(x, w, min, max, blocked) : best;
    }

    /// <summary>Bord gauche de la zone de notification (la barre secondaire a seulement l'horloge, sans zone de notification).</summary>
    int TrayLeft()
    {
        var h = Handle();
        var tray = Native.FindWindowEx(h, IntPtr.Zero, "TrayNotifyWnd", null);
        if (tray == IntPtr.Zero) tray = Native.FindWindowEx(h, IntPtr.Zero, "ClockButton", null);
        return tray != IntPtr.Zero && Native.GetWindowRect(tray, out var r) && r.Right > r.Left ? r.Left : 0;
    }

    public void Dispose() { foreach (var st in strips.Values) st.Dispose(); }
}

/// <summary>Prévient quand une fenêtre (donc un bouton de la barre) apparaît ou disparaît : crochet du shell, sans scrutation.</summary>
sealed class ShellWatcher : NativeWindow, IDisposable
{
    readonly Action changed;
    readonly int msg;

    public ShellWatcher(Action changed)
    {
        this.changed = changed;
        CreateHandle(new CreateParams());
        msg = Native.RegisterWindowMessage("SHELLHOOK");
        Native.RegisterShellHookWindow(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        // Créée, détruite, activée, remplacée, changée d'écran : une appli qui s'ouvre envoie surtout « activée » (pas toujours « créée »).
        if (m.Msg == msg && ((int)m.WParam & 0x7FFF) is 1 or 2 or 4 or 13 or 16) changed();
        base.WndProc(ref m);
    }

    public void Dispose()
    {
        Native.DeregisterShellHookWindow(Handle);
        DestroyHandle();
    }
}

/// <summary>
/// Fenêtre transparente (alpha par pixel) insérée DANS la barre des tâches (fenêtre enfant) : elle en fait partie,
/// reste visible quand une autre appli est active, glisse avec elle quand elle se masque et disparaît
/// avec elle devant un jeu plein écran. Glisser pour la déplacer horizontalement.
/// </summary>
sealed class TaskbarStrip : Form
{
    public sealed record Item(string Glyph, Color? Color, string? Text, Action OnClick, string Tip, float Cell = 40, float Px = 14, Image? Image = null, ContextMenuStrip? Menu = null);

    public readonly string Key;
    readonly ToolTip tip = new();
    List<Item> items = new();
    List<Rectangle> rects = new();
    readonly WinTimer reattach = new() { Interval = 2000 };
    int hover = -1, downX = -1, downLeft, screenLeft = int.MinValue;
    bool dragged, dirty = true;
    string sig = "";

    /// <summary>Largeur en pixels (0 : rien à afficher).</summary>
    public int StripWidth { get; private set; }

    readonly TaskbarBar bar;
    float level; // niveau du micro (bouton micro), 0 sinon

    public TaskbarStrip(string key, TaskbarBar bar)
    {
        (Key, this.bar) = (key, bar);
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        TopLevel = false; // fenêtre enfant (WS_CHILD), insérée dans la barre à la création
        // L'Explorateur a redémarré : notre fenêtre a disparu avec l'ancienne barre, on se réinsère dans la nouvelle.
        reattach.Tick += (_, _) => { if (bar.Handle() != IntPtr.Zero) { reattach.Stop(); Render(); } };
        anim.Tick += (_, _) => Step();
    }

    protected override bool ShowWithoutActivation => true;

    // Clic sur le bouton : ne pas activer la barre des tâches, la fenêtre où l'on écrit garde le focus (dictée, raccourcis).
    protected override void WndProc(ref Message m)
    {
        if (m.Msg == 0x21) { m.Result = 3; return; } // WM_MOUSEACTIVATE -> MA_NOACTIVATE
        base.WndProc(ref m);
    }

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x08000000; cp.Style |= 0x04000000; cp.Parent = bar?.Handle() ?? IntPtr.Zero; return cp; } // bar : null pendant le constructeur de Form // LAYERED | NOACTIVATE, CLIPSIBLINGS
    }

    protected override void OnHandleDestroyed(EventArgs e)
    {
        base.OnHandleDestroyed(e);
        if (!Disposing && !IsDisposed) reattach.Start();
    }

    /// <summary>Change le contenu et recalcule la largeur ; la position vient ensuite avec <see cref="Place"/>.</summary>
    public void SetItems(List<Item> newItems)
    {
        // Même apparence qu'avant : pas besoin de redessiner (la musique, le micro… préviennent souvent).
        string sig = string.Join("|", newItems.Select(i => $"{i.Glyph}{i.Color}{i.Text}{i.Tip}{System.Runtime.CompilerServices.RuntimeHelpers.GetHashCode(i.Image)}")) + Theme.TaskbarDark + bar.Rect().Height;
        dirty |= sig != this.sig;
        this.sig = sig;
        items = newItems;
        if (items.Count == 0) { StripWidth = 0; if (Visible) Hide(); return; }
        if (!IsHandleCreated) CreateHandle();
        float sc = bar.Scale; // suit la taille de la barre de cet écran
        var font = Theme.TextFont(12, sc);
        int h = bar.Rect().Height, x = 0;
        rects = new();
        foreach (var it in items)
        {
            int w = (int)(it.Cell * sc) + (it.Text != null ? TextRenderer.MeasureText(it.Text, font).Width : 0);
            rects.Add(new Rectangle(x, 0, w, h));
            x += w;
        }
        StripWidth = x;
    }

    /// <summary>Niveau du micro (0 à 1) : petite barre sous le symbole, redessinée seulement quand elle change visiblement.</summary>
    public void SetLevel(float peak)
    {
        float q = MathF.Round(Math.Clamp(peak * 2.5f, 0, 1) * 8) / 8; // la voix dépasse rarement 0,4 : on amplifie
        if (q == level) return;
        level = q;
        if (Visible) Render();
    }

    // Déplacement animé : le bouton glisse vers sa nouvelle place (on le voit bouger).
    readonly WinTimer anim = new() { Interval = 15 };
    int target = int.MinValue;
    byte alpha = 255;

    public void Place(int left)
    {
        if (dragged) return; // en plein glissement : la souris décide
        parked = false;
        if (!Visible || screenLeft == int.MinValue) { anim.Stop(); (screenLeft, target, alpha, dirty) = (left, left, 255, false); Render(); return; }
        if (dirty) { dirty = false; Render(); }
        if (left == target) return;
        target = left;
        if (!anim.Enabled) anim.Start();
    }

    /// <summary>Plus de place libre : caché (jamais posé sur un bouton de Windows).</summary>
    public void HideStrip() { anim.Stop(); target = int.MinValue; parked = true; if (Visible) Hide(); }
    bool parked; // caché faute de place : ne se réaffiche pas tout seul (micro qui bouge, survol…) avant d'avoir une place

    void Step()
    {
        if (dragged) { DragStep(); return; }
        int d = target - screenLeft;
        int step = Math.Abs(d) <= 2 ? d : (int)Math.Round(d * 0.4);
        screenLeft += step;
        Blend();
        if (screenLeft == target) anim.Stop();
    }

    /// <summary>Redessine à la nouvelle place (comme au début : un déplacement « sans redessiner » sans image était refusé en silence par Windows).</summary>
    void Blend() => Render();

    void Render()
    {
        if (parked) return;
        var tb = bar.Rect();
        var scr = Screen.FromRectangle(tb).Bounds;
        bool bottom = tb.Width > tb.Height && tb.Top > scr.Top + scr.Height / 2; // barre en bas seulement
        if (items.Count == 0 || StripWidth == 0 || !bottom) { if (Visible) Hide(); return; }
        if (!IsHandleCreated) CreateHandle();

        float sc = bar.Scale; // suit la taille de la barre de cet écran
        int h = tb.Height, width = StripWidth;
        var font = Theme.TextFont(12, sc);

        using var bmp = new Bitmap(width, h, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.Clear(Color.FromArgb(1, 0, 0, 0)); // presque invisible mais cliquable
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
            var fore = Theme.TaskbarDark ? Color.White : Color.Black;
            using var sf = new StringFormat { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
            bool moving = downX >= 0 && dragged;
            if (moving || (Single && hover >= 0)) // en déplacement, ou appareil Bluetooth : tout le module est surligné d'un seul bloc
                Theme.FillRound(g, Color.FromArgb(Theme.TaskbarDark ? 36 : 26, fore), new RectangleF(2 * sc, 6 * sc, width - 4 * sc, h - 12 * sc), 5 * sc);
            for (int i = 0; i < items.Count; i++)
            {
                var it = items[i];
                var r = rects[i];
                if (i == hover && !moving && !Single)
                    Theme.FillRound(g, Color.FromArgb(Theme.TaskbarDark ? 28 : 20, fore), new RectangleF(r.X + 2 * sc, r.Y + 6 * sc, r.Width - 4 * sc, r.Height - 12 * sc), 5 * sc);
                using var b = new SolidBrush(it.Color ?? fore);
                float cell = it.Cell * sc;
                var gr = new RectangleF(r.X, 0, cell, h);
                if (it.Image != null)
                {
                    float sz = 18 * sc;
                    g.InterpolationMode = InterpolationMode.HighQualityBicubic;
                    g.DrawImage(it.Image, gr.X + (cell - sz) / 2, (h - sz) / 2, sz, sz);
                }
                else
                {
                    using var gf = new Font(Theme.IconFamily, it.Px * sc, GraphicsUnit.Pixel);
                    g.DrawString(it.Glyph, gf, b, gr, sf);
                }
                if (i == 0 && level > 0) // on parle : la barre sous le micro bouge
                    Theme.FillRound(g, Theme.Ok, new RectangleF(gr.X + (cell - 16 * sc * level) / 2, h - 12 * sc, 16 * sc * level, 3 * sc), 1.5f * sc);
                if (it.Text != null)
                    using (var tbr = new SolidBrush(fore))
                        g.DrawString(it.Text, font, tbr, new RectangleF(r.X + cell - 6 * sc, 0, r.Width - cell + 6 * sc, h), new StringFormat { LineAlignment = StringAlignment.Center });
            }
        }

        IntPtr screen = Native.GetDC(IntPtr.Zero), mem = Native.CreateCompatibleDC(screen);
        IntPtr hbmp = bmp.GetHbitmap(Color.FromArgb(0)), old = Native.SelectObject(mem, hbmp);
        try
        {
            var pos = new Native.POINT { X = screenLeft - tb.Left, Y = 0 }; // fenêtre enfant : coordonnées dans la barre
            var size = new Native.SIZE { W = width, H = h };
            var src = new Native.POINT();
            var blend = new Native.BLENDFUNCTION { Op = 0, Flags = 0, Alpha = alpha, Format = 1 /* AC_SRC_ALPHA */ };
            Native.UpdateLayeredWindow(Handle, screen, ref pos, ref size, mem, ref src, 0, ref blend, 2 /* ULW_ALPHA */);
        }
        finally
        {
            Native.SelectObject(mem, old);
            Native.DeleteObject(hbmp);
            Native.DeleteDC(mem);
            Native.ReleaseDC(IntPtr.Zero, screen);
        }
        if (!Visible) Show();
        // Par sécurité : WinForms peut ranger une fenêtre enfant sans parent .NET dans sa fenêtre cachée.
        var taskbar = bar.Handle();
        if (Native.GetParent(Handle) != taskbar) Native.SetParent(Handle, taskbar);
        Native.SetWindowPos(Handle, IntPtr.Zero /* HWND_TOP */, 0, 0, 0, 0, 0x0001 | 0x0002 | 0x0010); // au-dessus du contenu de la barre
    }

    /// <summary>Appareil Bluetooth : symbole, jauge et pourcentage forment un seul bouton (survol et clic communs).</summary>
    bool Single => Key.StartsWith("battery:");

    int HitTest(Point p) => Single ? (ClientRectangle.Contains(p) ? 0 : -1) : rects.FindIndex(r => r.Contains(p));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (downX >= 0 && Math.Abs(Cursor.Position.X - downX) > 4)
        {
            if (!dragged) StartDrag();
            target = bar.FitFor(this, downLeft + Cursor.Position.X - downX);
            DragStep();
            return;
        }
        int h = HitTest(e.Location);
        if (h != hover)
        {
            hover = h;
            tip.SetToolTip(this, h >= 0 ? items[h].Tip + "\nGlisser pour déplacer" : "");
            Render();
        }
    }

    protected override void OnMouseLeave(EventArgs e) { hover = -1; Render(); }

    // Glisser : le bouton lui-même suit la souris en direct, à chaque mouvement (les minuteurs ne tournent pas tant que la souris bouge).
    // Il saute en glissant les boutons de Windows et les autres boutons Trio, qui eux ne bougent pas : jamais de superposition.
    void StartDrag() { dragged = true; anim.Stop(); target = screenLeft; }

    void DragStep()
    {
        int d = target - screenLeft;
        if (d == 0) { anim.Stop(); return; }
        screenLeft += Math.Abs(d) <= StripWidth ? d : (int)Math.Round(d * 0.35);
        Blend();
        if (screenLeft != target && !anim.Enabled) anim.Start(); // souris arrêtée : le saut finit tout seul
    }

    void EndDrag()
    {
        dragged = false;
        anim.Stop();
        screenLeft = target;
        Blend();
        bar.DropAt(this, target);
    }

    // Souris perdue en plein glissement (Échap, autre fenêtre…) : on pose le bouton là où est la copie.
    protected override void OnMouseCaptureChanged(EventArgs e) { base.OnMouseCaptureChanged(e); if (dragged && !Capture) { downX = -1; EndDrag(); } }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        downX = Cursor.Position.X;
        downLeft = screenLeft;
        dragged = false;
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        if (e.Button == MouseButtons.Right)
        {
            if (HitTest(e.Location) is int m and >= 0) items[m].Menu?.Show(Cursor.Position); // clic droit : menu du module
            return;
        }
        bool click = downX >= 0 && !dragged;
        downX = -1;
        if (dragged) { EndDrag(); return; }
        if (click && HitTest(e.Location) is int i and >= 0) items[i].OnClick();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { tip.Dispose(); reattach.Dispose(); anim.Dispose(); }
        base.Dispose(disposing);
    }
}

