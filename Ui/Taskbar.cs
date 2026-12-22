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
    public static readonly string[] MediaKeys = { "trio", "mic", "dictate", "capture", "output", "player" };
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
        // La barre masquée réapparaît : Windows n'a replacé ses icônes qu'à ce moment-là, on les relit.
        // Signal immédiat de Windows quand la barre bouge ; la vérification chaque seconde reste en secours (explorateur relancé).
        trayWatch.Tick += (_, _) => { foreach (var b in bars) b.CheckTray(); CheckShown(); };
        moveProc = (_, _, hwnd, obj, _, _, _) =>
        {
            if (obj != 0) return;
            if (bars.Any(b => b.Handle() == hwnd)) CheckShown();
            else if (bars.FirstOrDefault(b => b.Handle() == Native.GetParent(hwnd)) is { } bar) bar.CheckTray(); // zone de notification élargie (nouvelle icône) : tout de suite
        };
        Native.GetWindowThreadProcessId(Native.FindWindow("Shell_TrayWnd", null), out uint explorer);
        if (explorer != 0) moveHook = Native.SetWinEventHook(0x800B, 0x800B, IntPtr.Zero, moveProc, explorer, 0, 0); // EVENT_OBJECT_LOCATIONCHANGE, hors processus
        // Une fenêtre d'appli s'affiche ou disparaît (n'importe quel programme) : souvent avant que Windows ajoute ou retire son icône.
        showProc = (_, ev, hwnd, obj, child, _, _) =>
        {
            if (obj != 0 || child != 0) return;
            bool was = TaskbarGuess.Known(hwnd);
            if (ev is 0x8002 or 0x8018) { if (TaskbarGuess.Eligible(hwnd)) { TaskbarGuess.Announce(hwnd, true); if (!was) Burst(full: true); } }
            else if (was) Burst(full: true); // cachée un instant (démarrage, appli du Store) : on relit, sans la retirer — seule une vraie fermeture la retire
        };
        showHook = Native.SetWinEventHook(0x8002, 0x8003, IntPtr.Zero, showProc, 0, 0, 2); // EVENT_OBJECT_SHOW / HIDE, hors processus, sauf les nôtres
        cloakHook = Native.SetWinEventHook(0x8017, 0x8018, IntPtr.Zero, showProc, 0, 0, 2); // CLOAKED / UNCLOAKED (applis du Store)
        // Une appli s'ouvre ou se ferme : les icônes du centre changent de largeur, Windows anime le changement.
        shell = new ShellWatcher((code, hwnd) =>
        {
            if (code is 1 or 2) TaskbarGuess.Announce(hwnd, created: code == 1); // fenêtre qui aura (ou n'aura plus) d'icône : prévue avant l'animation
            Burst(full: code != 4); // simple activation (clic, Alt+Tab) : rafale courte
        });
        // shortcut: filet de sécurité (icône ajoutée sans nouvelle fenêtre…), relu toutes les 15 s (~20 ms) ; à remplacer si Windows signale un jour ces changements
        zoneWatch.Tick += (_, _) => RescanZones();
        micMeter.Tick += (_, _) =>
        {
            float peak = 0;
            try { peak = app.Mic.Device?.AudioMeterInformation.MasterPeakValue ?? 0; } catch { }
            foreach (var b in bars) b.SetMicLevel(peak);
        };
        Refresh();
        ReadAll();
    }

    /// <summary>Relit les places des icônes de Windows ; replace nos boutons seulement si elles ont changé.</summary>
    async void RescanZones()
    {
        if (EnsureBars()) { ReadAll(); return; } // barre ajoutée ou retirée
        foreach (var b in bars.ToList()) if (b.HasStrips && await b.ReadZones() && bars.Contains(b)) b.Layout();
    }

    readonly Native.WinEventProc moveProc;
    readonly IntPtr moveHook, showHook, cloakHook;
    readonly Native.WinEventProc showProc;

    /// <summary>Barre masquée qui réapparaît : relit tout de suite, puis une fois l'animation de Windows finie.</summary>
    void CheckShown()
    {
        bool any = false;
        foreach (var b in bars) any |= b.JustShown();
        if (any) Burst(full: true);
    }

    DateTime burstMin, burstEnd, burstSignal;
    bool bursting;

    /// <summary>
    /// Relit les icônes de Windows en continu (~20 ms par lecture, hors du fil de l'interface) pendant leur animation,
    /// et replace nos boutons tout de suite à chaque changement : ils suivent les icônes comme s'ils faisaient partie de la barre.
    /// S'arrête quand plus rien ne bouge (au moins 0,7 s, au plus 2 s après le dernier signal).
    /// </summary>
    async void Burst(bool full)
    {
        var now = DateTime.UtcNow;
        burstSignal = now;
        var min = now.AddMilliseconds(full ? 700 : 250);
        if (min > burstMin) burstMin = min;
        if (now.AddSeconds(2) > burstEnd) burstEnd = now.AddSeconds(2);
        if (bursting) return; // déjà en cours : on la prolonge seulement
        bursting = true;
        try
        {
            if (EnsureBars()) Refresh();
            int still = 0;
            while (DateTime.UtcNow < burstEnd && (DateTime.UtcNow < burstMin || still < 4))
            {
                bool changed = false;
                foreach (var b in bars.ToList())
                {
                    b.CheckTray(); // la zone de notification s'élargit ou rétrécit souvent à ce moment-là (barre qui réapparaît), sans signal
                    if (b.HasStrips && await b.ReadZones(burstSignal.AddMilliseconds(1500)) && bars.Contains(b)) { b.Layout(animate: true); changed = true; } // glisse en douceur, comme les icônes de Windows
                }
                still = changed || bars.Any(b => b.Moving) ? 0 : still + 1; // attendre que les icônes s'arrêtent : la place finale vient après
                await Task.Delay(bars.Any(b => b.Shown()) ? 15 : 40); // barre cachée : rien à suivre de près
            }
        }
        finally { bursting = false; }
    }

    async void ReadAll() { foreach (var b in bars.ToList()) await b.ReadZones(); Refresh(); }

    /// <summary>Bouton micro ou sortie audio : ouvre son panneau au-dessus du bouton (reclic : le ferme).</summary>
    static void OpenPanel(TabbedFlyout f, int tab)
    {
        if (f.Visible && f.Host == null) { f.Hide(); return; }
        f.ShowTab(tab);
    }

    void OnDisplay(object? s, EventArgs e) => app.Ui.Post(_ => { EnsureBars(); ReadAll(); }, null);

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
        groups["mic"] = new() { new(muted ? Glyphs.MicOff : Glyphs.Mic, muted ? Theme.Danger : Theme.Ok, null, () => OpenPanel(app.Mic.Flyout, 0),
            (muted ? "Micro coupé" : "Micro actif") + " — cliquer pour couper le micro de chaque appli", Menu: micMenu) };
        groups["dictate"] = new() { new(Glyphs.Dictate, app.Mic.Dictating ? AppInfo.Brand : null, null, app.Mic.ToggleDictation,
            app.Mic.Dictating ? "Dictée continue active : cliquez dans un champ de texte pour y écrire en parlant. Cliquer ici pour arrêter."
                              : "Dictée continue : cliquer, puis cliquer dans les champs de texte où écrire en parlant", Menu: micMenu) };
        groups["capture"] = new() { new(Glyphs.Capture, null, null, Screenshot.Take, $"Capture d'écran : choisir une zone, une fenêtre ou tout l'écran\n{KeyboardHook.Format(s.CaptureHotkey)}") };
        var dev = app.Volume.Device?.FriendlyName ?? "Aucune sortie audio";
        groups["output"] = new() { new(VolumeModule.OutputGlyph(dev), null, null, () => OpenPanel(app.Volume.Flyout, 1),
            $"Sortie : {dev}\nCliquer pour choisir la sortie et le volume de chaque appli", Menu: app.Volume.OutputMenu) };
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
        app.Settings.TaskbarGlue.Clear();
        app.Settings.Save();
        foreach (var b in bars) b.Layout();
    }

    public void Dispose()
    {
        SystemEvents.DisplaySettingsChanged -= OnDisplay;
        foreach (var hook in new[] { moveHook, showHook, cloakHook }) if (hook != IntPtr.Zero) Native.UnhookWinEvent(hook);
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
        if (TrayLeft() is > 0 and var tl) trayLeft = tl;
        Layout();
    }

    bool shown = true;
    /// <summary>Vrai une fois quand la barre masquée automatiquement vient de réapparaître.</summary>
    public bool JustShown()
    {
        bool now = Shown();
        bool r = now && !shown;
        shown = now;
        return r;
    }

    /// <summary>Faux quand la barre est masquée automatiquement : Windows y cache alors ses icônes et décale la zone de notification.</summary>
    public bool Shown() { var tb = Rect(); return tb.Height > 0 && Screen.FromRectangle(tb).Bounds.Contains(tb); } // entièrement sortie : pendant son glissement, les places lues sont fausses

    public void CheckTray() { if (!HasStrips) return; int l = TrayLeft(); if (l > 0 && l != trayLeft) { trayLeft = l; Layout(); } } // lisible même barre masquée (mesuré : même place)


    /// <summary>Place tous les boutons : d'abord ceux déplacés à la main, puis les autres à leur place par défaut.</summary>
    public void Layout(bool animate = false)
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
            // S'écarter des icônes de Windows : tout de suite (jamais dessous) ; s'en rapprocher : en glissant, à leur rythme.
            int mid = tb.Left + tb.Width / 2;
            bool inward = Math.Abs(left + st.StripWidth / 2 - mid) < Math.Abs(st.Target + st.StripWidth / 2 - mid);
            st.Place(left, animate && inward);
        }

        var visible = strips.Where(p => p.Value.StripWidth > 0).Select(p => p.Key).ToList();

        // Boutons placés à la main : une icône de Windows qui s'élargit les pousse juste assez, dans l'ordre, sans qu'aucun saute par-dessus
        // un autre ; ils reviennent à leur place dès qu'elle est libre (la place choisie reste enregistrée).
        // Boutons collés aux icônes de Windows (ou à un bouton collé) : ils suivent le bord, que le groupe grandisse ou rétrécisse.
        var glued = GluedPlaces(visible.Where(k => saved.ContainsKey(SaveKey(k))), sc);
        var mine = visible.Where(k => saved.ContainsKey(SaveKey(k)))
            .Select(k => (Key: k, X: glued.TryGetValue(k, out int gx) ? gx : saved[SaveKey(k)], W: strips[k].StripWidth)).ToList();
        int Away((string Key, int X, int W) s) // -1 : poussé vers la gauche (obstacle le plus proche à droite), +1 : vers la droite
        {
            int mid = s.X + s.W / 2;
            var near = windows.OrderBy(z => mid < z.L ? z.L - mid : mid > z.R ? mid - z.R : 0).FirstOrDefault();
            return windows.Count == 0 || mid < near.L + (near.R - near.L) / 2L ? -1 : 1; // déjà dessus : vers le bord le plus proche
        }
        // Les chaînes collées d'abord, puis les boutons libres autour : un bouton qui revient (casque reconnecté…)
        // reprend sa place sans s'intercaler dans une chaîne ni la pousser.
        foreach (var group in new[] { mine.Where(s => glued.ContainsKey(s.Key)), mine.Where(s => !glued.ContainsKey(s.Key)) })
        {
            int edge = int.MaxValue;
            foreach (var s in group.Where(s => Away(s) < 0).OrderByDescending(s => s.X))
            {
                Put(s.Key, Math.Min(s.X, edge - s.W), -1);
                if (placed.TryGetValue(s.Key, out var p)) edge = p.L;
            }
            edge = int.MinValue;
            foreach (var s in group.Where(s => Away(s) > 0).OrderBy(s => s.X))
            {
                Put(s.Key, Math.Max(s.X, edge), 1);
                if (placed.TryGetValue(s.Key, out var p)) edge = p.R;
            }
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

    /// <summary>Bord gauche et droit du groupe d'icônes du centre (avec la marge), s'il est lu.</summary>
    (int L, int R)? CentreZone(float sc)
    {
        var tb = Rect();
        int c = tb.Left + tb.Width / 2, m = (int)(4 * sc);
        foreach (var z in windowsZones) if (z.L <= c && c <= z.R) return (z.L - m, z.R + m);
        return null;
    }

    int? TrayEdge(float sc) => trayLeft > 0 ? trayLeft - (int)(4 * sc) : null;
    /// <summary>Bord gauche libre de la barre (après les boutons de Windows qui la commencent, s'il y en a).</summary>
    int LeftEdge(float sc)
    {
        var tb = Rect();
        int e = tb.Left;
        foreach (var z in windowsZones.OrderBy(z => z.L)) if (z.L <= e + (int)(4 * sc)) e = Math.Max(e, z.R + (int)(4 * sc));
        return e;
    }

    /// <summary>
    /// Places des boutons collés, d'après le bord actuel (icônes de Windows, zone de notification, bord gauche de la barre).
    /// Chaque chaîne est tassée contre son bord : si un bouton disparaît, ceux d'après prennent sa place.
    /// </summary>
    Dictionary<string, int> GluedPlaces(IEnumerable<string> visible, float sc)
    {
        var res = new Dictionary<string, int>();
        var chains = visible
            .Select(k => (Key: k, G: app.Settings.TaskbarGlue.TryGetValue(SaveKey(k), out var g) && g.Length >= 3 && int.TryParse(g[2..], out int d) ? (Zone: g[..2], D: d) : default))
            .Where(x => x.G.Zone != null).GroupBy(x => x.G.Zone);
        foreach (var chain in chains)
        {
            bool right = chain.Key[1] == '+';
            int? edge = chain.Key[0] switch
            {
                't' => right ? null : TrayEdge(sc),
                'l' => right ? LeftEdge(sc) : null,
                _ => CentreZone(sc) is { } cz ? (right ? cz.R : cz.L) : null,
            };
            if (edge is not int e) continue;
            bool first = true;
            foreach (var (key, g) in chain.OrderBy(x => x.G.D))
            {
                int w = strips[key].StripWidth;
                if (first) e += right ? Math.Min(g.D, (int)(6 * sc)) : -Math.Min(g.D, (int)(6 * sc)); // l'écart choisi au bord, s'il est petit
                first = false;
                res[key] = right ? e : e - w;
                e = right ? e + w : e - w;
            }
        }
        return res;
    }


    /// <summary>
    /// Après un déplacement : les boutons qui touchent un bord des icônes de Windows, ou un bouton qui y touche (de proche en proche),
    /// sont enregistrés comme collés à ce bord ; les autres gardent seulement leur place.
    /// </summary>
    void SaveGlue()
    {
        float sc = Scale;
        var glue = app.Settings.TaskbarGlue;
        var old = new Dictionary<string, string>(glue);
        foreach (var k in placed.Keys) glue.Remove(SaveKey(k)); // les absents (masqués, appareil éteint) restent collés
        int gap = (int)(6 * sc);
        var done = new HashSet<string>();
        void Chain(int edge, bool right, char zone)
        {
            int e = edge;
            while (placed.FirstOrDefault(p => !done.Contains(p.Key) && Math.Abs((right ? p.Value.L : p.Value.R) - e) <= gap) is { Key: not null } next)
            {
                done.Add(next.Key);
                int d = right ? next.Value.L - edge : edge - next.Value.R;
                glue[SaveKey(next.Key)] = $"{zone}{(right ? '+' : '-')}{d}";
                app.Settings.TaskbarX[SaveKey(next.Key)] = next.Value.L;
                e = right ? next.Value.R : next.Value.L;
            }
        }
        if (CentreZone(sc) is { } cz) { Chain(cz.L, false, 'c'); Chain(cz.R, true, 'c'); }
        if (TrayEdge(sc) is int t) Chain(t, false, 't');
        Chain(LeftEdge(sc), true, 'l'); // bord gauche de la barre
        KeepAbsentInOrder(glue, old, placed.Keys.Select(SaveKey).ToHashSet());
    }

    /// <summary>
    /// Un bouton collé absent garde sa place dans l'ordre de sa chaîne : juste après celui qui le précédait
    /// (les écarts ne servent qu'à l'ordre, la chaîne est tassée à l'affichage).
    /// </summary>
    internal static void KeepAbsentInOrder(Dictionary<string, string> glue, Dictionary<string, string> old, HashSet<string> present)
    {
        static (string Zone, int D)? Parse(string g) => g.Length >= 3 && int.TryParse(g[2..], out int d) ? (g[..2], d) : null;
        foreach (var chain in old.Where(p => Parse(p.Value) != null).GroupBy(p => Parse(p.Value)!.Value.Zone))
        {
            int last = -1, bump = 0;
            foreach (var (key, g) in chain.OrderBy(p => Parse(p.Value)!.Value.D))
            {
                if (present.Contains(key))
                {
                    // Toujours dans cette chaîne : on le décale d'autant que les absents passés devant lui.
                    if (glue.TryGetValue(key, out var now) && Parse(now) is { } n && n.Zone == chain.Key)
                    {
                        if (bump > 0) glue[key] = $"{n.Zone}{n.D + bump}";
                        last = n.D + bump;
                    }
                    continue;
                }
                if (last < 0) bump++; // absent en tête : les présents passent derrière lui
                glue[key] = $"{chain.Key}{last + 1}";
                last++;
            }
        }
    }

    Dictionary<string, int>? preview; // places des boutons écartés pour laisser entrer celui qu'on glisse

    /// <summary>
    /// Pendant le glissement : posé sur un groupe de boutons Trio collés, le bouton s'y insère et les autres s'écartent
    /// (du côté opposé aux icônes de Windows) ; ailleurs, place libre la plus proche.
    /// </summary>
    public int DragTo(TaskbarStrip st, int desired)
    {
        var tb = Rect();
        var ins = Insert(st.Key, desired, st.StripWidth, placed, Blocked(Scale), (int)(6 * Scale), tb.Left, tb.Right);
        preview = ins;
        foreach (var (k, p) in placed)
            if (k != st.Key && strips.TryGetValue(k, out var o)) o.Place(ins != null && ins.TryGetValue(k, out int nl) ? nl : p.L, animate: true);
        return ins != null ? ins[st.Key] : FitFor(st, desired);
    }

    /// <summary>
    /// Nouvelles places si le bouton <paramref name="key"/> (largeur <paramref name="w"/>) est glissé sur un groupe de boutons collés ;
    /// null s'il n'en touche aucun ou si le groupe ne peut pas s'écarter sans toucher Windows ou un autre bouton.
    /// </summary>
    public static Dictionary<string, int>? Insert(string key, int x, int w, IReadOnlyDictionary<string, (int L, int R)> placed,
        List<(int L, int R)> windows, int gap, int min, int max)
    {
        var others = placed.Where(p => p.Key != key).OrderBy(p => p.Value.L).ToList();
        int hit = others.FindIndex(p => x < p.Value.R && x + w > p.Value.L);
        if (hit < 0) return null;
        int a = hit, b = hit; // groupe : boutons qui se touchent (écart ≤ gap)
        while (a > 0 && others[a].Value.L - others[a - 1].Value.R <= gap) a--;
        while (b < others.Count - 1 && others[b + 1].Value.L - others[b].Value.R <= gap) b++;
        var group = others.GetRange(a, b - a + 1);
        int L = group[0].Value.L, R = group[^1].Value.R;
        if (placed.TryGetValue(key, out var own) && own.R >= L - gap && own.L <= R + gap) { L = Math.Min(L, own.L); R = Math.Max(R, own.R); } // il venait de ce groupe
        int total = group.Sum(p => p.Value.R - p.Value.L) + w;
        // Le groupe garde collé le bord qui touche Windows ; il grandit de l'autre côté.
        bool rightStuck = windows.Any(z => z.L >= R - gap && z.L - R <= gap) || R >= max - gap;
        int start = rightStuck ? R - total : L;
        if (start < min || start + total > max || windows.Any(z => start < z.R && start + total > z.L)) return null;
        if (others.Except(group).Any(p => start < p.Value.R && start + total > p.Value.L)) return null;
        // Ordre : le bouton glissé entre là où son milieu passe celui d'un voisin.
        var order = group.Select(p => (Key: p.Key, W: p.Value.R - p.Value.L, Mid: (p.Value.L + p.Value.R) / 2)).ToList();
        int at = order.Count(o => o.Mid < x + w / 2);
        order.Insert(at, (key, w, 0));
        var res = new Dictionary<string, int>();
        foreach (var o in order) { res[o.Key] = start; start += o.W; }
        return res;
    }

    /// <summary>Lâché : sa place devient sa place choisie ; s'il s'est inséré dans un groupe, les places du groupe aussi.</summary>
    public void DropAt(TaskbarStrip st, int left)
    {
        var glue = app.Settings.TaskbarGlue;
        if (preview != null && preview.TryGetValue(st.Key, out int pl) && pl == left)
            foreach (var (k, x) in preview) { app.Settings.TaskbarX[SaveKey(k)] = x; glue.Remove(SaveKey(k)); }
        else { app.Settings.TaskbarX[SaveKey(st.Key)] = left; glue.Remove(SaveKey(st.Key)); }
        preview = null;
        Layout(); // places choisies
        SaveGlue(); // puis qui est collé à quoi
        app.Settings.Save();
    }

    bool glueChecked;

    /// <summary>Premier lecture de la barre visible : les boutons déjà collés aux icônes le restent.</summary>
    void CheckGlueOnce()
    {
        if (glueChecked || !HasStrips) return;
        glueChecked = true;
        var old = new Dictionary<string, string>(app.Settings.TaskbarGlue);
        Layout();
        SaveGlue();
        // Ajoute seulement : un bouton écarté à cet instant (info-bulle, zone de notification pas encore à sa taille) restait décollé pour toujours
        foreach (var (k, g) in old) app.Settings.TaskbarGlue.TryAdd(k, g);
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
    /// Lu hors du fil de l'interface : nos boutons sont dans la barre, un appel bloquant ici gelait l'explorateur.
    /// </summary>
    /// <param name="trustAfter">En rafale (Windows anime ses icônes) : la place finale est prévue tout de suite d'après les applis ouvertes ;
    /// une lecture ne la remplace que si elle tombe juste, ou si elle est stable (deux fois la même) après ce moment.</param>
    public async Task<bool> ReadZones(DateTime? trustAfter = null)
    {
        var h = Handle();
        var tb = Rect();
        if (h == IntPtr.Zero) { bool had = windowsZones.Count > 0; windowsZones = new(); return had; }
        if (!Shown() && windowsZones.Count > 0) return Guess() is { } hidden && Use(hidden); // barre masquée : icônes illisibles, on estime
        var guess = trustAfter != null ? Guess() : null;
        if (reading) return false;
        reading = true;
        (List<(int L, int R)> Zones, int IconW, HashSet<string> Pinned) read;
        try { read = await Task.Run(() => Collect(h, tb)); }
        finally { reading = false; }
        if (!Shown()) return false; // cachée pendant la lecture : places fausses, on garde les dernières
        bool more = false;
        if (trustAfter != null)
        {
            if (!read.Zones.SequenceEqual(lastRead)) lastChange = DateTime.UtcNow;
            bool stable = DateTime.UtcNow - lastChange > TimeSpan.FromMilliseconds(120);
            // lectures toutes les 15 ms : deux pareilles ne veulent pas dire que les icônes sont arrêtées
            Moving = !stable;
            lastRead = read.Zones;
            // Icône prévue en plus : on la garde (Windows peut l'afficher bien après) ; prévue en moins : la lecture stable suffit.
            more = guess != null && !Merge(read.Zones.Concat(guess).ToList()).SequenceEqual(read.Zones);
            bool less = guess != null && !more && Merge(windowsZones.Concat(guess).ToList()).SequenceEqual(windowsZones);
            // En pleine animation, nos boutons ne font que s'écarter (prévision ou lecture, la plus grande) ; ils ne se rapprochent
            // qu'une fois les icônes immobiles : pas d'aller-retour, donc pas de clignotement.
            // Fermeture : Windows élargit un instant le groupe avant de le resserrer ; on ne suit pas cet aller-retour.
            var parts = new List<(int L, int R)>(windowsZones);
            if (guess != null) parts.AddRange(guess);
            if (!less) parts.AddRange(read.Zones);
            var mixed = Merge(parts);
            // Fermeture : Windows montre d'abord les icônes à leur place finale, immobiles, puis anime le groupe ~0,25 s plus tard.
            var since = DateTime.UtcNow - trustAfter.Value.AddMilliseconds(-1500); // temps depuis le signal
            bool done = more ? since > TimeSpan.FromMilliseconds(1500) : !less || since > TimeSpan.FromMilliseconds(650);
            if (!mixed.SequenceEqual(read.Zones) && !(stable && done))
                return Use(mixed);
        }
        bool changed = Use(read.Zones);
        if (more) return changed; // l'icône prévue n'est pas encore là : la base de l'estimation reste celle d'avant
        // Base de l'estimation : ce qu'on vient de lire et les applis ouvertes à cet instant.
        seenZones = read.Zones;
        if (read.IconW > 0) { iconW = read.IconW; TaskbarGuess.PinnedNames = read.Pinned; }
        seenApps = screen == 0 ? TaskbarGuess.Apps() : null; // shortcut: estimation seulement sur la barre principale (les autres montrent d'autres fenêtres selon un réglage)
        Memory.TrimSoon(); // UI Automation charge des bibliothèques : on rend la mémoire ensuite
        CheckGlueOnce();
        return changed;
    }


    /// <summary>Prend ces places pour les icônes de Windows ; vrai si elles ont changé.</summary>
    bool Use(List<(int L, int R)> zones)
    {
        bool changed = !zones.SequenceEqual(windowsZones);
        windowsZones = zones;
        return changed;
    }

    List<(int L, int R)> lastRead = new();
    DateTime lastChange;
    /// <summary>Les icônes de Windows bougeaient encore à la dernière lecture.</summary>
    public bool Moving;

    List<(int L, int R)> seenZones = new();
    HashSet<string>? seenApps;
    int iconW;

    /// <summary>Barre masquée : groupe du centre estimé d'après les applis ouvertes ou fermées depuis la dernière lecture.</summary>
    List<(int L, int R)>? Guess()
    {
        if (seenApps == null || iconW <= 0) return null;
        var tb = Rect();
        int c = tb.Left + tb.Width / 2;
        int i = seenZones.FindIndex(z => z.L <= c && c <= z.R);
        if (i < 0) return null;
        int d = TaskbarGuess.Delta(seenApps, TaskbarGuess.Apps(), TaskbarGuess.Pinned());
        return new List<(int L, int R)>(seenZones) { [i] = TaskbarGuess.Grow(seenZones[i], d, iconW, tb.Left) };
    }

    bool reading;

    static (List<(int L, int R)> Zones, int IconW, HashSet<string> Pinned) Collect(IntPtr h, Rectangle tb)
    {
        var res = new List<(int L, int R)>();
        var icons = new List<int>(); // largeur des boutons d'applis, pour estimer quand la barre est cachée
        var pins = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            var all = AutomationElement.FromHandle(h).FindAll(TreeScope.Descendants, Condition.TrueCondition);
            // Info-bulles (« Afficher les icônes cachées » au survol ou au clic de la flèche…) : ce ne sont pas des boutons, elles écartaient nos modules
            var tips = all.Cast<AutomationElement>().Where(e => e.Current.ControlType == ControlType.ToolTip).Select(e => e.Current.BoundingRectangle).ToList();
            foreach (AutomationElement e in all)
            {
                var c = e.Current;
                var r = c.BoundingRectangle;
                if (tips.Any(t => t.Contains(r))) continue;
                if (r.IsEmpty || r.Width <= 0 || r.Width > tb.Width / 2.0) continue; // cadres qui couvrent toute la barre
                double mid = r.Top + r.Height / 2;
                if (mid < tb.Top || mid > tb.Bottom) continue; // hors de la barre : menu du clic droit, aperçus, fenêtres surgissantes
                if (c.ClassName.StartsWith("WindowsForms") || c.ClassName is "ReBarWindow32" or "MSTaskSwWClass") continue; // nos boutons ; anciens rectangles périmés
                res.Add(((int)r.Left, (int)Math.Ceiling(r.Right)));
                if (c.ClassName == "Taskbar.TaskListButtonAutomationPeer")
                {
                    icons.Add((int)Math.Round(r.Width));
                    if (TaskbarGuess.Button(c.Name) is (var label, true)) pins.Add(label);
                }
            }
        }
        catch { }
        icons.Sort();
        return (Merge(res), icons.Count > 0 ? icons[icons.Count / 2] : 0, pins);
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
    readonly Action<int, IntPtr> changed;
    readonly int msg;

    public ShellWatcher(Action<int, IntPtr> changed)
    {
        this.changed = changed;
        CreateHandle(new CreateParams());
        msg = Native.RegisterWindowMessage("SHELLHOOK");
        Native.RegisterShellHookWindow(Handle);
    }

    protected override void WndProc(ref Message m)
    {
        // Créée, détruite, activée, remplacée, changée d'écran : une appli qui s'ouvre envoie surtout « activée » (pas toujours « créée »).
        if (m.Msg == msg && ((int)m.WParam & 0x7FFF) is var code && code is 1 or 2 or 4 or 13 or 16) changed(code, m.LParam);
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
        Text = key; // nom du bouton pour les outils (lecteurs d'écran, tests)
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
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80000 | 0x08000000; cp.Style |= 0x04000000; cp.Parent = ParentForTest ?? bar?.Handle() ?? IntPtr.Zero; return cp; } // bar : null pendant le constructeur de Form // LAYERED | NOACTIVATE, CLIPSIBLINGS
    }

    internal static IntPtr? ParentForTest; // autotest : simule une barre qui refuse nos boutons

    /// <summary>Insère le bouton dans la barre. Faux si Windows refuse (ouverture de session, Explorateur en plein démarrage) : on réessaie toutes les 2 s.</summary>
    bool EnsureHandle()
    {
        if (IsHandleCreated) return true;
        try { CreateHandle(); return true; }
        catch (System.ComponentModel.Win32Exception) { reattach.Start(); return false; }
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
        EnsureHandle();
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

    /// <summary>Met le bouton à sa place : tout de suite (comme une icône de Windows), ou en glissant quand un autre bouton s'insère.</summary>
    /// <summary>Place visée (celle où il va, ou où il est).</summary>
    public int Target => target;

    public void Place(int left, bool animate = false)
    {
        if (dragged) return; // en plein glissement : la souris décide
        parked = false;
        if (!Visible || screenLeft == int.MinValue) { anim.Stop(); (screenLeft, target, alpha, dirty) = (left, left, 255, false); Render(); return; }
        if (!animate)
        {
            anim.Stop();
            bool moved = screenLeft != left;
            (screenLeft, target) = (left, left);
            if (moved || dirty) { dirty = false; Render(); }
            return;
        }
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
        if (!EnsureHandle()) return;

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
            target = bar.DragTo(this, downLeft + Cursor.Position.X - downX);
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

