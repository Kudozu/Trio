using System.Net.Http;
using System.Text.Json;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace Trio;

/// <summary>Profils audio : sortie, micro, volume général, volume de chaque appli et micro coupé, appliqués d'un coup.</summary>
static class Profiles
{
    public static void Save(TrayApp app, AudioProfile p)
    {
        var o = app.Volume.Device;
        var i = app.Mic.Device;
        p.OutputId = o?.ID; p.OutputName = o?.FriendlyName;
        p.InputId = i?.ID; p.InputName = i?.FriendlyName;
        p.Volume = app.Volume.Master;
        p.MicMuted = app.Mic.Muted;
        p.AppVolumes = app.Volume.Groups.Where(g => !g.IsSystem).GroupBy(g => g.Key).ToDictionary(g => g.Key, g => g.First().Volume);
        p.Saved = true;
        app.Settings.Save();
    }

    public static async void Apply(TrayApp app, AudioProfile p)
    {
        if (!p.Saved) { app.Notify($"Profil « {p.Name} » vide", "Réglez le son comme vous voulez, puis « Enregistrer » dans Outils."); return; }
        var ids = app.Audio.List(DataFlow.Render).Concat(app.Audio.List(DataFlow.Capture)).Select(d => { var id = d.ID; d.Dispose(); return id; }).ToHashSet();
        if (p.OutputId != null && ids.Contains(p.OutputId)) PolicyConfig.SetDefault(p.OutputId);
        if (p.InputId != null && ids.Contains(p.InputId)) PolicyConfig.SetDefault(p.InputId);
        await Task.Delay(500); // Trio rebranche ses modules sur les nouveaux appareils par défaut
        app.Volume.Master = p.Volume;
        app.Mic.SetMute(p.MicMuted, feedback: false);
        foreach (var g in app.Volume.Groups)
            if (p.AppVolumes.TryGetValue(g.Key, out int v)) g.Volume = v;
        app.Notify($"Profil « {p.Name} »", Describe(p));
    }

    public static string Describe(AudioProfile p) => !p.Saved
        ? "Pas encore enregistré : réglez le son, puis « Enregistrer »."
        : $"{p.OutputName ?? "sortie ?"} · {p.Volume} % · micro {(p.MicMuted ? "coupé" : p.InputName ?? "?")}" + (p.AppVolumes.Count > 0 ? $" · {p.AppVolumes.Count} appli(s)" : "");
}

/// <summary>Ne pas déranger : coupe les notifications de Windows (le réglage « Notifications » de Windows).</summary>
static class Dnd
{
    const string Key = @"Software\Microsoft\Windows\CurrentVersion\Notifications\Settings";
    const string Value = "NOC_GLOBAL_SETTING_TOASTS_ENABLED";

    // shortcut: même réglage que l'interrupteur « Notifications » de Windows ; le vrai mode « Ne pas déranger » de Windows 11
    // n'a pas d'interface publique. À revoir si Microsoft en publie une.
    public static bool On
    {
        get { using var k = Registry.CurrentUser.OpenSubKey(Key); return k?.GetValue(Value) is int v && v == 0; }
        set { using var k = Registry.CurrentUser.CreateSubKey(Key); k.SetValue(Value, value ? 0 : 1, RegistryValueKind.DWord); }
    }
}

/// <summary>Luminosité des écrans par DDC/CI (le protocole des moniteurs de bureau). Les appels prennent ~50 ms : jamais sur l'interface.</summary>
static class Brightness
{
    delegate bool MonitorEnum(IntPtr hMon, IntPtr hdc, IntPtr rect, IntPtr data);
    [DllImport("user32.dll")] static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr clip, MonitorEnum cb, IntPtr data);
    [DllImport("dxva2.dll")] static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr h, out uint n);
    [DllImport("dxva2.dll")] static extern bool GetPhysicalMonitorsFromHMONITOR(IntPtr h, uint n, [Out] PhysicalMonitor[] a);
    [DllImport("dxva2.dll")] static extern bool DestroyPhysicalMonitors(uint n, PhysicalMonitor[] a);
    [DllImport("dxva2.dll")] static extern bool GetMonitorBrightness(IntPtr h, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] static extern bool SetMonitorBrightness(IntPtr h, uint v);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    struct PhysicalMonitor { public IntPtr Handle; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Desc; }

    public sealed record Monitor(int Index, string Name, int Percent);

    static readonly object gate = new();

    /// <summary>Appelle <paramref name="each"/> pour chaque écran physique (index, poignée, description).</summary>
    static void ForEach(Action<int, IntPtr, string> each)
    {
        lock (gate)
        {
            var hmons = new List<IntPtr>();
            EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, (h, _, _, _) => { hmons.Add(h); return true; }, IntPtr.Zero);
            int index = 0;
            foreach (var hm in hmons)
            {
                if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hm, out uint n) || n == 0) continue;
                var a = new PhysicalMonitor[n];
                if (!GetPhysicalMonitorsFromHMONITOR(hm, n, a)) continue;
                try { foreach (var pm in a) each(index++, pm.Handle, pm.Desc); }
                finally { DestroyPhysicalMonitors(n, a); }
            }
        }
    }

    // shortcut: seulement les écrans DDC/CI (moniteurs de bureau) ; l'écran d'un portable passe par WMI, non géré.
    public static List<Monitor> List()
    {
        var res = new List<Monitor>();
        ForEach((i, h, desc) =>
        {
            if (GetMonitorBrightness(h, out uint min, out uint cur, out uint max) && max > min)
                res.Add(new(i, $"Écran {i + 1}" + (string.IsNullOrWhiteSpace(desc) || desc.StartsWith("Generic") ? "" : $" · {desc}"), (int)((cur - min) * 100 / (max - min))));
        });
        return res;
    }

    public static void Set(int index, int percent) => ForEach((i, h, desc) =>
    {
        if (i == index && GetMonitorBrightness(h, out uint min, out _, out uint max)) SetMonitorBrightness(h, (uint)(min + (max - min) * percent / 100));
    });
}

/// <summary>Mises à jour : cherche la dernière release GitHub ; un clic sur la notification la télécharge et redémarre l'appli.</summary>
static class Updater
{
    static System.Threading.Timer? timer;

    /// <summary>Une minute après le lancement, puis chaque jour.</summary>
    public static void Start(TrayApp app) =>
        timer = new System.Threading.Timer(_ => app.Ui.Post(_ => { if (app.Settings.CheckUpdates) _ = Check(app, manual: false); }, null), null, 60_000, 24 * 3600_000);

    static HttpClient Http()
    {
        var h = new HttpClient { Timeout = TimeSpan.FromSeconds(30) };
        h.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.Id + "-updater"); // GitHub exige un nom d'appli, rien de personnel
        return h;
    }

    public static async Task Check(TrayApp app, bool manual)
    {
        if (AppInfo.Repo.Length == 0) { if (manual) app.Notify("Mises à jour", "L'appli n'est pas encore publiée sur GitHub."); return; }
        try
        {
            using var http = Http();
            using var doc = JsonDocument.Parse(await http.GetStringAsync($"https://api.github.com/repos/{AppInfo.Repo}/releases/latest"));
            var root = doc.RootElement;
            string tag = root.GetProperty("tag_name").GetString()!.TrimStart('v', 'V');
            string? url = root.GetProperty("assets").EnumerateArray()
                .Select(a => a.GetProperty("browser_download_url").GetString()).FirstOrDefault(u => u != null && u.EndsWith(".exe", StringComparison.OrdinalIgnoreCase));
            if (AppInfo.IsTest) { if (manual) app.Notify("Mises à jour", $"Version de test : pas de mise à jour automatique (dernière publiée : {tag})."); return; }
            if (Version.TryParse(tag, out var v) && v > AppInfo.Version && url != null)
                app.Notify($"{AppInfo.Name} {tag} est disponible", "Cliquer ici pour l'installer (l'appli redémarre).", () => _ = Install(app, url));
            else if (manual) app.Notify("Mises à jour", $"{AppInfo.Name} {AppInfo.VersionText} est à jour.");
        }
        catch (Exception ex) { if (manual) app.Notify("Mises à jour", "Vérification impossible : " + ex.Message); }
    }

    static async Task Install(TrayApp app, string url)
    {
        try
        {
            string tmp = Path.Combine(AppSettings.DataDir, "update.exe"), exe = Environment.ProcessPath!;
            using (var http = Http())
            await using (var f = File.Create(tmp))
                await (await http.GetStreamAsync(url)).CopyToAsync(f);
            // L'exe ne peut pas se remplacer lui-même : cmd attend sa fermeture, le remplace et le relance.
            Process.Start(new ProcessStartInfo("cmd.exe", $"/c ping -n 3 127.0.0.1 >nul & move /y \"{tmp}\" \"{exe}\" & start \"\" \"{exe}\"")
                { CreateNoWindow = true, UseShellExecute = false });
            app.Quit();
        }
        catch (Exception ex) { app.Notify("Mise à jour impossible", ex.Message); }
    }
}

/// <summary>Raccourcis globaux des outils : sortie audio suivante, profils 1 à 3.</summary>
/// <summary>Capture d'écran : l'outil de Windows (zone, fenêtre ou écran entier ; copiée, avec une notification pour l'enregistrer).</summary>
static class Screenshot
{
    public static void Take()
    {
        try { Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true }); }
        catch { } // outil de capture désinstallé : rien à faire
    }
}

static class ToolHotkeys
{
    static readonly HashSet<Keys> held = new();

    public static bool OnKey(TrayApp app, Keys vk, bool down, Keys mods)
    {
        if (!down) { held.Remove(vk); return false; }
        if (!held.Add(vk)) return false; // touche maintenue : une seule fois
        var s = app.Settings;
        bool Hit(int hk) => (hk & (int)Keys.KeyCode) != 0 && (Keys)(hk & (int)Keys.KeyCode) == vk && (Keys)(hk & (int)Keys.Modifiers) == mods;
        if (Hit(s.OutputHotkey)) { app.Ui.Post(_ => app.Volume.NextOutput(), null); return mods != Keys.None; }
        if (Hit(s.CaptureHotkey)) { app.Ui.Post(_ => Screenshot.Take(), null); return mods != Keys.None; }
        for (int i = 0; i < s.ProfileHotkeys.Count && i < s.Profiles.Count; i++)
        {
            if (!Hit(s.ProfileHotkeys[i])) continue;
            var p = s.Profiles[i];
            app.Ui.Post(_ => Profiles.Apply(app, p), null);
            return mods != Keys.None;
        }
        return false;
    }
}

/// <summary>Page Outils : profils audio, Ne pas déranger, luminosité des écrans.</summary>
sealed class ToolsFlyout : TabbedFlyout
{
    List<Brightness.Monitor>? monitors;
    bool loading;

    public ToolsFlyout() : base(Glyphs.Widget, null, "Outils", new[] { "Profils", "Écrans" })
    {
        Subtitle.Text = "Profils audio, notifications, luminosité";
    }

    protected override void OnHidden() { monitors = null; base.OnHidden(); }

    protected override void BuildTab(int tab, List<Control> rows)
    {
        var s = App.Settings;
        if (tab == 0)
        {
            rows.Add(Section("Profils audio"));
            for (int i = 0; i < s.Profiles.Count; i++)
            {
                var p = s.Profiles[i];
                var buttons = new Panel { Size = new Size(S(214), S(34)) };
                var save = TextButton("Enregistrer", () => { Profiles.Save(App, p); Rebuild(); });
                var apply = TextButton("Appliquer", () => Profiles.Apply(App, p));
                apply.Location = new Point(buttons.Width - apply.Width, 0);
                save.Location = new Point(apply.Left - save.Width - S(6), 0);
                buttons.Controls.Add(save);
                buttons.Controls.Add(apply);
                string key = i < s.ProfileHotkeys.Count ? KeyboardHook.Format(s.ProfileHotkeys[i]) : "";
                rows.Add(new RowCard(p.Name + (key.Length > 0 ? $"  ·  {key}" : ""), Profiles.Describe(p), buttons) { Height = S(78) });
            }
            rows.Add(Row("Comment faire", "Réglez la sortie, le micro et les volumes comme vous les voulez pour le jeu, puis « Enregistrer » sur Jeu. Ensuite un clic (ou le raccourci) remet tout d'un coup."));
            rows.Add(Section("Concentration"));
            rows.Add(ToggleRow("Ne pas déranger", "Coupe les notifications de Windows et des applis.", Dnd.On, v => Dnd.On = v));
            return;
        }

        rows.Add(Section("Luminosité"));
        if (monitors == null)
        {
            rows.Add(Row("Lecture des écrans…"));
            if (!loading)
            {
                loading = true;
                Task.Run(Brightness.List).ContinueWith(t => BeginInvoke(() => { loading = false; monitors = t.Result; if (Visible && Tab == 1) Rebuild(); }));
            }
            return;
        }
        if (monitors.Count == 0) rows.Add(Row("Aucun écran réglable", "Activez DDC/CI dans le menu de l'écran (boutons au dos), puis rouvrez cet onglet."));
        foreach (var mon in monitors)
        {
            var slider = new Slider { Value = mon.Percent, Size = new Size(S(200), S(32)), BackColor = Theme.Card };
            var label = new TextLabel(mon.Percent + " %") { Px = 13, Size = new Size(S(48), S(32)), AlignRight = true, BackColor = Theme.Card };
            var right = new Panel { Size = new Size(S(254), S(32)) };
            label.Location = new Point(right.Width - label.Width, 0);
            right.Controls.Add(slider);
            right.Controls.Add(label);
            int idx = mon.Index;
            slider.ValueChanged += v =>
            {
                label.Text = v + " %";
                Debounce.Run("brightness" + idx, 120, () => Task.Run(() => Brightness.Set(idx, v)));
            };
            rows.Add(Row(mon.Name, null, right));
        }
    }
}

/// <summary>Paramètres de l'appli, au même endroit : général, boutons de la barre sur chaque écran, raccourcis.</summary>
sealed class SettingsFlyout : TabbedFlyout
{
    public SettingsFlyout() : base(Glyphs.Settings, null, "Paramètres", new[] { "Général", "Barre des tâches", "Raccourcis" })
    {
        Subtitle.Text = $"{AppInfo.Name} {AppInfo.VersionText}";
    }

    protected override void BuildTab(int tab, List<Control> rows)
    {
        var s = App.Settings;
        if (tab == 0)
        {
            rows.Add(Section("Apparence"));
            rows.Add(ChoiceRow("Thème", null, new[] { "Suivre Windows", "Clair", "Sombre" }, s.ThemeMode, v => { s.ThemeMode = v; BeginInvoke(() => Theme.SetMode(v)); }));
            rows.Add(Section("Démarrage"));
            rows.Add(ToggleRow($"Lancer {AppInfo.Name} au démarrage de Windows", null, Startup.Enabled, v => Startup.Enabled = v));
            rows.Add(Section("Firefox"));
            rows.Add(App.Volume.Tabs.Connected
                ? Row("Extension Firefox", "Connectée : pause et volume de chaque onglet dans le panneau Volume.")
                : ButtonRow("Contrôler chaque onglet de Firefox", "Extension Firefox : pause et volume de chaque onglet.", "Installer", BrowserTabs.Install));
            rows.Add(Section("Mises à jour"));
            rows.Add(ToggleRow("Chercher les nouvelles versions", "Une fois par jour, sur GitHub. Une notification propose de l'installer.", s.CheckUpdates, v => s.CheckUpdates = v));
            rows.Add(ButtonRow($"Version {AppInfo.VersionText}", AppInfo.IsTest ? "Compilée sur ce PC pour être essayée avant d'être publiée." : null, "Vérifier", () => _ = Updater.Check(App, manual: true)));
            rows.Add(Section("Appli"));
            rows.Add(ButtonRow("Quitter " + AppInfo.Name, "Ferme l'appli et ses boutons de la barre des tâches.", "Quitter", App.Quit));
            return;
        }
        if (tab == 1)
        {
            rows.Add(Section("Où afficher chaque bouton"));
            rows.Add(ScreenRow("Logo " + AppInfo.Name, "Ouvre l'appli.", "trio"));
            rows.Add(ScreenRow("Micro", "Couper / réactiver.", "mic"));
            rows.Add(ScreenRow("Dictée", "Dictée continue de Windows.", "dictate"));
            rows.Add(ScreenRow("Capture d'écran", "Zone, fenêtre ou écran entier.", "capture"));
            rows.Add(ScreenRow("Sortie audio", "Choisir la sortie et le volume de chaque appli.", "output"));
            rows.Add(ScreenRow("Lecteur", "Musique ou vidéo en cours.", "player"));
            rows.Add(ScreenRow("Batteries", "Appareils épinglés (sinon le plus faible).", "battery"));
            int bars = Taskbars.All(refresh: true).Count, screens = Screen.AllScreens.Length;
            rows.Add(Row($"{screens} écran(s), {bars} barre(s) des tâches détectée(s)", bars < screens
                ? "Pour mettre des boutons sur les autres écrans, Windows doit y afficher la barre : Paramètres › Personnalisation › Barre des tâches › Comportements › « Afficher ma barre des tâches sur tous les écrans »."
                : "Écran 1 = écran principal, puis les autres de gauche à droite."));
            rows.Add(Section("Réglages"));
            rows.Add(ToggleRow("Montrer quand je parle", "Petite barre qui bouge sous le bouton micro.", s.TaskbarMicLevel, v => { s.TaskbarMicLevel = v; App.Taskbar.Refresh(); }));
            rows.Add(ButtonRow("Replacer les boutons", "Remet tous les boutons à leur place d'origine.", "Replacer", App.Taskbar.ResetPositions));
            return;
        }
        rows.Add(Section("Raccourcis clavier (partout, même en jeu)"));
        rows.Add(HotkeyRow("Micro", "Couper / réactiver, ou appuyer pour parler selon le mode ci-dessous.", s.MicHotkey, v => { s.MicHotkey = v; App.Mic.UpdateIcon(); }));
        rows.Add(ChoiceRow("Mode du raccourci micro", null, new[] { "Couper / réactiver", "Appuyer pour parler", "Appuyer pour couper" }, s.MicMode, v => { s.MicMode = v; if (v == 1) App.Mic.SetMute(true, false); }));
        rows.Add(HotkeyRow("Dictée continue", null, s.DictationHotkey, v => s.DictationHotkey = v));
        rows.Add(HotkeyRow("Sortie audio suivante", "Casque ↔ enceintes.", s.OutputHotkey, v => s.OutputHotkey = v));
        rows.Add(HotkeyRow("Capture d'écran", "Choisir une zone, une fenêtre ou tout l'écran.", s.CaptureHotkey, v => { s.CaptureHotkey = v; App.Taskbar.Refresh(); }));
        for (int i = 0; i < s.Profiles.Count && i < s.ProfileHotkeys.Count; i++)
        {
            int k = i;
            rows.Add(HotkeyRow($"Profil « {s.Profiles[i].Name} »", null, s.ProfileHotkeys[i], v => s.ProfileHotkeys[k] = v));
        }
    }
}
