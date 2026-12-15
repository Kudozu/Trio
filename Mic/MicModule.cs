using System.Media;
using Microsoft.Win32;
using NAudio.CoreAudioApi;

namespace Trio;

sealed class MicModule : IDisposable
{
    readonly TrayApp app;
    AppSettings S => app.Settings;
    public readonly TrayIcon Icon = new();
    public MMDevice? Device { get; private set; }
    public event Action? Changed;
    MicFlyout? flyout;
    readonly MuteOverlay overlay;
    readonly WinTimer afk = new() { Interval = 30_000 };
    bool micKeyDown, dictKeyDown, mutedByLock;

    public MicModule(TrayApp app)
    {
        this.app = app;
        overlay = new MuteOverlay(app, this);
        Icon.Notify.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) { if (S.MicLeftClick == 0) ToggleMute(); else Flyout.Toggle(); }
            else if (e.Button == MouseButtons.Middle) Flyout.Toggle();
        };
        Icon.Notify.ContextMenuStrip = app.TrayMenu(2,
            Menus.Item("Ouvrir le panneau micro", () => Flyout.ShowFlyout()),
            Menus.Item("Couper / réactiver le micro", ToggleMute),
            Menus.Item("Dictée continue (activer / arrêter)", ToggleDictation));

        app.Audio.DefaultChanged += f => { if (f == DataFlow.Capture) Attach(); };
        app.Audio.DevicesChanged += WatchAppSessions;
        SystemEvents.SessionSwitch += OnSessionSwitch;
        afk.Tick += (_, _) => CheckAfk();
        Attach();
        WatchAppSessions();
        ApplySettings();
        if (S.MicMuteOnStartup || S.MicMode == 1) SetMute(true, feedback: false);
    }

    public MicFlyout Flyout => flyout ??= new MicFlyout(this, app);

    /// <summary>Applications qui utilisent le micro en ce moment (registre de confidentialité de Windows).</summary>
    public static List<string> AppsListening()
    {
        var res = new List<string>();
        using var root = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\microphone");
        if (root == null) return res;
        void Scan(RegistryKey key, bool desktop)
        {
            foreach (var name in key.GetSubKeyNames())
            {
                if (name == "NonPackaged") continue;
                using var k = key.OpenSubKey(name);
                if (k?.GetValue("LastUsedTimeStop") is not long stop || stop != 0 || k.GetValue("LastUsedTimeStart") is not long start || start == 0) continue;
                string label = desktop ? AppLabel(name.Replace('#', '\\')) : name.Split('_')[0].Split('.')[^1];
                if (!label.Equals(AppInfo.Name, StringComparison.OrdinalIgnoreCase) && !res.Contains(label)) res.Add(label);
            }
        }
        Scan(root, false);
        using (var np = root.OpenSubKey("NonPackaged")) if (np != null) Scan(np, true);
        return res;
    }

    static string AppLabel(string path)
    {
        try { var d = FileVersionInfo.GetVersionInfo(path).FileDescription; if (!string.IsNullOrWhiteSpace(d)) return d; } catch { }
        return Path.GetFileNameWithoutExtension(path);
    }

    void Attach()
    {
        if (Device != null)
        {
            try { Device.AudioEndpointVolume.OnVolumeNotification -= OnNotify; } catch { }
            Device.Dispose();
        }
        Device = app.Audio.GetDefault(DataFlow.Capture, Role.Console);
        if (Device != null) Device.AudioEndpointVolume.OnVolumeNotification += OnNotify;
        if (S.MicMode == 1 && !micKeyDown) SetMute(true, feedback: false);
        Sync();
    }

    void OnNotify(AudioVolumeNotificationData d) => app.Ui.Post(_ => Sync(), null);

    void Sync()
    {
        UpdateIcon();
        overlay.Sync();
        Changed?.Invoke();
    }

    public void ApplySettings()
    {
        afk.Enabled = S.MicAfkMinutes > 0;
        overlay.Sync();
        UpdateIcon(true);
    }

    public bool Muted
    {
        get { try { return Device?.AudioEndpointVolume.Mute ?? true; } catch { return true; } }
    }

    public int Volume
    {
        get { try { return (int)MathF.Round((Device?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0) * 100); } catch { return 0; } }
        set { try { if (Device != null) Device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(value, 0, 100) / 100f; } catch { } }
    }

    /// <summary>Coupe le micro par défaut, celui des communications (Discord, Teams…) et, si demandé, tous les micros.</summary>
    public void SetMute(bool mute, bool feedback = true)
    {
        var targets = S.MicAllDevices
            ? app.Audio.List(DataFlow.Capture)
            : new[] { app.Audio.GetDefault(DataFlow.Capture, Role.Console), app.Audio.GetDefault(DataFlow.Capture, Role.Communications) }
                .OfType<MMDevice>().ToList();
        var done = new HashSet<string>();
        foreach (var d in targets)
        {
            try { if (done.Add(d.ID)) d.AudioEndpointVolume.Mute = mute; } catch { }
            d.Dispose();
        }
        if (feedback && S.MicSoundFeedback) Sounds.Play(mute);
        Sync();
    }

    public void ToggleMute() => SetMute(!Muted);

    public void UpdateIcon(bool force = false)
    {
        if (force) Icon.Refresh();
        if (Device == null) Icon.SetGlyph(Glyphs.MicOff, Theme.SubText);
        else if (Muted) Icon.SetGlyph(Glyphs.MicOff, Theme.Danger);
        else Icon.SetGlyph(Glyphs.Mic);
        Icon.Tooltip = Device == null ? "Aucun microphone" : $"{(Muted ? "Micro coupé" : $"Micro actif : {Volume} %")}\n{Device.FriendlyName}\n{KeyboardHook.Format(S.MicHotkey)}";
    }

    /// <summary>Appelé par le hook clavier ; renvoie vrai pour avaler la touche.</summary>
    public bool OnKey(Keys vk, bool down, Keys mods)
    {
        bool handled = false;
        var mic = (Keys)S.MicHotkey;
        if ((mic & Keys.KeyCode) == vk)
        {
            if (down && !micKeyDown && (mic & Keys.Modifiers) == mods)
            {
                micKeyDown = true;
                Post(() => { if (S.MicMode == 0) ToggleMute(); else SetMute(S.MicMode == 2); });
                handled = S.MicMode == 0 && mods != Keys.None; // les touches seules (jeux) ne sont jamais avalées
            }
            else if (!down && micKeyDown)
            {
                micKeyDown = false;
                if (S.MicMode != 0) Post(() => SetMute(S.MicMode == 1));
            }
        }

        var dict = (Keys)S.DictationHotkey;
        if ((dict & Keys.KeyCode) != Keys.None && (dict & Keys.KeyCode) == vk)
        {
            if (down && !dictKeyDown && (dict & Keys.Modifiers) == mods)
            {
                dictKeyDown = true;
                Post(ToggleDictation);
                handled = mods != Keys.None;
            }
            else if (!down) dictKeyDown = false;
        }
        return handled;
    }

    void Post(Action a) => app.Ui.Post(_ => a(), null);

    /// <summary>
    /// Dictée de Windows (Win+H) : rien à télécharger, aucune IA dans Trio ; elle s'ouvre et se ferme
    /// elle-même. On attend que Ctrl/Alt/Maj soient relâchés, sinon Windows recevrait Ctrl+Alt+Win+H.
    /// </summary>
    /// <summary>
    /// Dictée continue : un clic l'active, un autre l'arrête. Tant qu'elle est active, chaque fois qu'on clique
    /// dans une autre fenêtre, la dictée de Windows (qui se ferme quand la fenêtre change) y est rouverte.
    /// Le suivi des fenêtres n'existe que pendant ce mode : rien ne tourne sinon.
    /// </summary>
    public bool Dictating { get; private set; }
    IntPtr fgHook, barHook;
    Native.WinEventProc? fgProc, barProc; // gardés en champs : le GC ne doit pas les libérer pendant que Windows les appelle
    IntPtr pending, target;
    /// <summary>
    /// Barre de dictée affichée : suivie par les signaux masquée / affichée de TextInputHost (la barre est faite
    /// de plusieurs fenêtres internes, l'état de l'une d'elles ne suffit pas).
    /// </summary>
    bool barShown;
    Rectangle barRect; // position de la barre de dictée (pour reconnaître un clic sur sa croix)

    public async void ToggleDictation()
    {
        if (Dictating) { await StopDictation(closeBar: true); return; }
        Dictating = true;
        barShown = false;
        fgProc ??= (_, _, hwnd, _, _, _, _) => OnForeground(hwnd);
        barProc ??= (_, ev, hwnd, obj, _, _, _) => { if (obj == 0) OnBar(hwnd, shown: ev == 0x8018); };
        fgHook = Native.SetWinEventHook(3, 3, IntPtr.Zero, fgProc, 0, 0, 0); // EVENT_SYSTEM_FOREGROUND, hors processus
        var host = System.Diagnostics.Process.GetProcessesByName("TextInputHost");
        if (host.Length > 0) barHook = Native.SetWinEventHook(0x8017, 0x8018, IntPtr.Zero, barProc, (uint)host[0].Id, 0, 0); // EVENT_OBJECT_CLOAKED / UNCLOAKED
        foreach (var p in host) p.Dispose();
        Changed?.Invoke();

        // Lancée depuis un panneau Trio : on rend d'abord la main à la fenêtre où l'on était avant d'ouvrir Trio.
        Native.GetWindowThreadProcessId(Native.GetForegroundWindow(), out uint pid);
        if (pid == Environment.ProcessId && Native.IsWindow(LastWindow))
        {
            Native.SetForegroundWindow(LastWindow);
            await Task.Delay(150);
        }
        // Si une fenêtre à texte est devant, on y dicte tout de suite ; sinon on attend le clic dans un champ.
        await Task.Delay(400); // le clic sur le bouton a pu fermer une barre de dictée : on la laisse disparaître
        var fg = Native.GetForegroundWindow();
        if (Dictating && fg != IntPtr.Zero && !IgnoredWindow(fg)) await OpenDictation();
    }

    /// <summary>Arrête le mode ; avec closeBar, referme aussi la barre de Windows si elle est encore ouverte.</summary>
    async Task StopDictation(bool closeBar)
    {
        if (!Dictating) return;
        Dictating = false;
        pending = IntPtr.Zero;
        Changed?.Invoke(); // le bouton reprend sa couleur normale
        // Cliquer sur le bouton ferme souvent la barre tout seul : on regarde une fois qu'elle a eu le temps de disparaître.
        if (closeBar) await Task.Delay(400);
        if (fgHook != IntPtr.Zero) Native.UnhookWinEvent(fgHook);
        if (barHook != IntPtr.Zero) Native.UnhookWinEvent(barHook);
        fgHook = barHook = IntPtr.Zero;
        if (closeBar && barShown)
        {
            var t = target;
            if (Native.IsWindow(t) && Native.GetForegroundWindow() != t) { Native.SetForegroundWindow(t); await Task.Delay(120); }
            await OpenDictation(open: false); // Win+H sur la fenêtre de la dictée la referme
        }
        barShown = false;
    }

    /// <summary>
    /// La barre de dictée s'affiche ou se masque. Masquée parce qu'on a cliqué ailleurs : on la rouvre là-bas (OnForeground).
    /// Masquée alors qu'on est toujours dans la même fenêtre : on l'a fermée (croix, Échap…), on arrête le mode.
    /// </summary>
    async void OnBar(IntPtr hwnd, bool shown)
    {
        barShown = shown;
        if (!Dictating) return;
        // Seules les petites fenêtres de la barre comptent (TextInputHost a aussi des fenêtres plein écran invisibles).
        bool small = Native.GetWindowRect(hwnd, out var r) && r.ToRect().Width < Screen.PrimaryScreen!.Bounds.Width / 3;
        if (shown) { if (small) barRect = r.ToRect(); return; }
        // Fermée à la main : la souris était sur la barre (sa croix) ou Échap est enfoncée. Les autres fermetures
        // (clic dans un champ, changement de fenêtre) sont celles que Windows ou Trio rouvrent : on ne touche à rien.
        Native.GetCursorPos(out var c);
        bool onBar = !barRect.IsEmpty && Rectangle.Inflate(barRect, 4, 4).Contains(c.X, c.Y);
        if (onBar || Native.GetAsyncKeyState(0x1B) < 0)
        {
            await Task.Delay(100);
            await StopDictation(closeBar: false);
        }
    }

    /// <summary>Une autre fenêtre passe devant : on y rouvre la dictée, une fois le clic terminé.</summary>
    async void OnForeground(IntPtr hwnd)
    {
        if (!Dictating || IgnoredWindow(hwnd)) return;
        pending = hwnd;
        for (int i = 0; i < 80 && Native.GetAsyncKeyState(0x01) < 0; i++) await Task.Delay(25); // bouton gauche relâché
        await Task.Delay(250); // le clic place le curseur dans le champ de texte
        for (int i = 0; i < 30 && barShown; i++) await Task.Delay(50); // l'ancienne barre se ferme d'abord
        if (Dictating && pending == hwnd && Native.GetForegroundWindow() == hwnd && !barShown) await OpenDictation();
        if (pending == hwnd) pending = IntPtr.Zero;
    }

    /// <summary>Fenêtres qui ne reçoivent pas de texte : Trio, la barre des tâches, le bureau, la barre de dictée elle-même…</summary>
    static bool IgnoredWindow(IntPtr hwnd)
    {
        Native.GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid == Environment.ProcessId) return true;
        var sb = new System.Text.StringBuilder(64);
        Native.GetClassName(hwnd, sb, sb.Capacity);
        return sb.ToString() is "Shell_TrayWnd" or "Shell_SecondaryTrayWnd" or "Progman" or "WorkerW" or "NotifyIconOverflowWindow"
            or "TopLevelWindowForOverflowXamlIsland" or "Windows.UI.Core.CoreWindow" or "XamlExplorerHostIslandWindow" or "ApplicationFrameInputSinkWindow";
    }

    /// <summary>Win+H, après le relâchement de Ctrl/Alt/Maj (sinon Windows recevrait Ctrl+Alt+Win+H).</summary>
    async Task OpenDictation(bool open = true)
    {
        if (open && barShown) return; // Win+H la fermerait
        if (open) target = Native.GetForegroundWindow();
        if (Muted && S.DictationUnmute) SetMute(false, feedback: false);
        for (int i = 0; i < 40 && (Native.GetAsyncKeyState(0x11) < 0 || Native.GetAsyncKeyState(0x12) < 0 || Native.GetAsyncKeyState(0x10) < 0); i++)
            await Task.Delay(25);
        TextTyper.Keys(0x5B, 0x48); // Win + H
    }

    /// <summary>Fenêtre active juste avant l'ouverture d'un panneau ou de la fenêtre Trio (cible de la dictée).</summary>
    public static IntPtr LastWindow;

    /// <summary>À appeler avant que Trio prenne le focus.</summary>
    public static void RememberWindow()
    {
        var fg = Native.GetForegroundWindow();
        Native.GetWindowThreadProcessId(fg, out uint pid);
        if (pid != Environment.ProcessId) LastWindow = fg;
    }

    void OnSessionSwitch(object? s, SessionSwitchEventArgs e) => Post(() =>
    {
        if (e.Reason == SessionSwitchReason.SessionLock && S.MicMuteOnLock && !Muted) { mutedByLock = true; SetMute(true, false); }
        else if (e.Reason == SessionSwitchReason.SessionUnlock && mutedByLock) { mutedByLock = false; if (S.MicUnmuteOnUnlock) SetMute(false, false); }
    });

    void CheckAfk()
    {
        var info = new Native.LASTINPUTINFO { cbSize = (uint)Marshal.SizeOf<Native.LASTINPUTINFO>() };
        if (!Native.GetLastInputInfo(ref info)) return;
        uint idleMs = (uint)Environment.TickCount - info.dwTime;
        if (idleMs > S.MicAfkMinutes * 60_000u && !Muted && S.MicMode == 0) SetMute(true, false);
    }

    // ---------- Micro appli par appli : activé / désactivé et volume ----------
    // Chaque appli qui écoute le micro a sa propre « session » Windows. La couper ne lui envoie que du silence,
    // baisser son volume ne baisse que ce qu'elle entend ; les autres applis ne changent pas
    // (vérifié par Trio.exe --appmute-test).

    readonly List<MMDevice> watched = new();
    readonly List<MMDevice> shown = new(); // micros gardés ouverts tant que la liste est affichée

    /// <summary>Nom stable d'une appli : son .exe sans extension, en minuscules (ex. « discord »).</summary>
    static string AppKey(string path) => Path.GetFileNameWithoutExtension(path).ToLowerInvariant();

    /// <summary>Surveille les nouvelles sessions micro, seulement s'il y a des réglages par appli (sinon rien ne tourne).</summary>
    void WatchAppSessions()
    {
        foreach (var d in watched) d.Dispose();
        watched.Clear();
        if (S.MicMutedApps.Count == 0 && S.MicAppVolumes.Count == 0) return;
        foreach (var d in app.Audio.List(DataFlow.Capture))
        {
            try { d.AudioSessionManager.OnSessionCreated += (_, _) => Post(() => Debounce.Run("appmute", 300, ApplyAppSettings)); watched.Add(d); }
            catch { d.Dispose(); }
        }
        ApplyAppSettings();
    }

    /// <summary>Réapplique les réglages par appli (une appli relancée ouvre une nouvelle session).</summary>
    void ApplyAppSettings()
    {
        foreach (var d in watched)
            foreach (var (s, key) in Sessions(d))
            {
                try
                {
                    if (S.MicMutedApps.Contains(key) && !s.SimpleAudioVolume.Mute) s.SimpleAudioVolume.Mute = true;
                    if (S.MicAppVolumes.TryGetValue(key, out int v)) s.SimpleAudioVolume.Volume = v / 100f;
                }
                catch { }
            }
    }

    static IEnumerable<(AudioSessionControl session, string key)> Sessions(MMDevice d)
    {
        var res = new List<(AudioSessionControl, string)>();
        try
        {
            var m = d.AudioSessionManager;
            m.RefreshSessions();
            for (int i = 0; i < m.Sessions.Count; i++)
            {
                var s = m.Sessions[i];
                uint pid = s.GetProcessID;
                if (pid == 0 || pid == Environment.ProcessId) continue;
                var (path, _) = ProcInfo.Get(pid);
                if (path != null) res.Add((s, AppKey(path)));
            }
        }
        catch { }
        return res;
    }

    /// <summary>Une appli qui a ouvert le micro (ou réglée par Trio, même fermée).</summary>
    public sealed class MicApp
    {
        public string Key = "", Name = "";
        public Bitmap? Icon;
        public bool Active;
        public readonly List<AudioSessionControl> Sessions = new();
        internal AppSettings S = null!;

        public bool Enabled => !S.MicMutedApps.Contains(Key);
        public int Volume => S.MicAppVolumes.TryGetValue(Key, out int v) ? v
            : Sessions.Count > 0 ? (int)MathF.Round(Try(() => Sessions[0].SimpleAudioVolume.Volume) * 100) : 100;

        /// <summary>Niveau de votre voix tel que l'appli le reçoit (0 à 1).</summary>
        public float Peak => Enabled ? Sessions.Select(s => Try(() => s.AudioMeterInformation.MasterPeakValue)).DefaultIfEmpty(0).Max() : 0;

        static float Try(Func<float> f) { try { return f(); } catch { return 0; } }
    }

    /// <summary>Applis du micro, les actives d'abord. Les micros restent ouverts jusqu'à <see cref="ReleaseMicApps"/>.</summary>
    public List<MicApp> MicApps()
    {
        ReleaseMicApps();
        var map = new Dictionary<string, MicApp>();
        foreach (var d in app.Audio.List(DataFlow.Capture))
        {
            shown.Add(d);
            foreach (var (s, key) in Sessions(d))
            {
                if (!map.TryGetValue(key, out var a))
                {
                    var (path, name) = ProcInfo.Get(s.GetProcessID);
                    map[key] = a = new MicApp { Key = key, Name = name, Icon = path != null ? ProcInfo.Icon(path) : null, S = S };
                }
                a.Sessions.Add(s);
                a.Active |= s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateActive;
            }
        }
        foreach (var k in S.MicMutedApps.Concat(S.MicAppVolumes.Keys))
            if (!map.ContainsKey(k)) map[k] = new MicApp { Key = k, Name = k, S = S };
        return map.Values.OrderByDescending(a => a.Active).ThenBy(a => a.Name).ToList();
    }

    public void ReleaseMicApps()
    {
        foreach (var d in shown) d.Dispose();
        shown.Clear();
    }

    /// <summary>Active ou désactive le micro pour une seule appli, sur tous les micros.</summary>
    public void SetAppEnabled(MicApp a, bool enabled)
    {
        S.MicMutedApps.Remove(a.Key);
        if (!enabled) S.MicMutedApps.Add(a.Key);
        S.Save();
        foreach (var s in a.Sessions) try { s.SimpleAudioVolume.Mute = !enabled; } catch { }
        WatchAppSessions();
    }

    /// <summary>Volume du micro pour une seule appli (100 % = comme les autres).</summary>
    public void SetAppVolume(MicApp a, int volume)
    {
        if (volume >= 100) S.MicAppVolumes.Remove(a.Key); else S.MicAppVolumes[a.Key] = volume;
        S.Save();
        foreach (var s in a.Sessions) try { s.SimpleAudioVolume.Volume = volume / 100f; } catch { }
        if (watched.Count == 0) WatchAppSessions();
    }

    public void Dispose()
    {
        SystemEvents.SessionSwitch -= OnSessionSwitch;
        if (fgHook != IntPtr.Zero) Native.UnhookWinEvent(fgHook);
        if (barHook != IntPtr.Zero) Native.UnhookWinEvent(barHook);
        foreach (var d in watched) d.Dispose();
        ReleaseMicApps();
        afk.Dispose();
        overlay.Dispose();
        Device?.Dispose();
        Icon.Dispose();
    }
}

/// <summary>Bips de confirmation générés en mémoire (aucun fichier).</summary>
static class Sounds
{
    static SoundPlayer? mute, unmute;

    public static void Play(bool muted)
    {
        var p = muted ? (mute ??= Make(660, 440)) : (unmute ??= Make(440, 660));
        try { p.Play(); } catch { }
    }

    static SoundPlayer Make(double f1, double f2)
    {
        const int rate = 22050;
        int n = rate * 160 / 1000;
        using var ms = new MemoryStream();
        using (var w = new BinaryWriter(ms, System.Text.Encoding.ASCII, true))
        {
            w.Write("RIFF"u8); w.Write(36 + n * 2); w.Write("WAVEfmt "u8); w.Write(16); w.Write((short)1); w.Write((short)1);
            w.Write(rate); w.Write(rate * 2); w.Write((short)2); w.Write((short)16); w.Write("data"u8); w.Write(n * 2);
            for (int i = 0; i < n; i++)
            {
                double f = i < n / 2 ? f1 : f2;
                double env = Math.Min(1, Math.Min(i, n - i) / (rate * 0.01));
                w.Write((short)(Math.Sin(2 * Math.PI * f * i / rate) * env * 7000));
            }
        }
        var p = new SoundPlayer(new MemoryStream(ms.ToArray()));
        p.Load();
        return p;
    }
}

/// <summary>Envoie une combinaison de touches à Windows.</summary>
static class TextTyper
{
    /// <summary>Appuie sur une combinaison (touches enfoncées dans l'ordre, relâchées dans l'ordre inverse).</summary>
    public static void Keys(params ushort[] vks)
    {
        var inputs = vks.Select(vk => Key(vk, false)).Concat(vks.Reverse().Select(vk => Key(vk, true))).ToArray();
        Native.SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Native.INPUT>());
    }

    static Native.INPUT Key(ushort vk, bool up) => new()
    {
        type = Native.INPUT_KEYBOARD,
        u = new Native.InputUnion { ki = new Native.KEYBDINPUT { wVk = vk, dwFlags = up ? Native.KEYEVENTF_KEYUP : 0 } },
    };
}
