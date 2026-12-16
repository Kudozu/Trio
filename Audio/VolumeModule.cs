using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace Trio;

/// <summary>Une application dans le mélangeur (toutes ses sessions audio regroupées).</summary>
sealed class AppGroup
{
    public required string Key { get; init; }
    public required string Name { get; init; }
    public Bitmap? Icon { get; init; }
    public bool IsSystem { get; init; }
    public readonly List<AudioSessionControl> Sessions = new();

    public int Volume
    {
        get { try { return (int)MathF.Round(Sessions[0].SimpleAudioVolume.Volume * 100); } catch { return 0; } }
        set { foreach (var s in Sessions) try { s.SimpleAudioVolume.Volume = value / 100f; } catch { } }
    }

    public bool Muted
    {
        get { try { return Sessions[0].SimpleAudioVolume.Mute; } catch { return false; } }
        set { foreach (var s in Sessions) try { s.SimpleAudioVolume.Mute = value; } catch { } }
    }

    public float Peak
    {
        get { float m = 0; foreach (var s in Sessions) try { m = Math.Max(m, s.AudioMeterInformation.MasterPeakValue); } catch { } return m; }
    }
}

sealed class VolumeModule : IDisposable
{
    readonly TrayApp app;
    public readonly TrayIcon Icon = new();
    public readonly MediaService Media;
    public readonly BrowserTabs Tabs;
    public MMDevice? Device { get; private set; }
    AudioSessionManager? sessions;
    public List<AppGroup> Groups { get; private set; } = new();
    public event Action? MasterChanged, GroupsChanged, VolumesChanged;
    VolumeFlyout? flyout;
    readonly SessionEvents events;

    public VolumeModule(TrayApp app)
    {
        this.app = app;
        events = new SessionEvents(this);
        Media = new MediaService(app.Ui);
        Tabs = new BrowserTabs(app.Ui);
        Icon.Notify.MouseClick += (_, e) =>
        {
            if (e.Button == MouseButtons.Left) Flyout.Toggle();
            else if (e.Button == MouseButtons.Middle) Muted = !Muted;
        };
        Icon.Notify.ContextMenuStrip = app.TrayMenu(1,
            Menus.Item("Ouvrir le mélangeur", () => Flyout.ShowFlyout()),
            Menus.Item("Couper / réactiver le son", () => Muted = !Muted),
            Menus.Item("Mélangeur de volume Windows", () => Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true })));
        app.Audio.DefaultChanged += f => { if (f == DataFlow.Render) Attach(); };
        Attach();
    }

    public VolumeFlyout Flyout => flyout ??= new VolumeFlyout(this, app);

    void Attach()
    {
        if (Device != null)
        {
            try { Device.AudioEndpointVolume.OnVolumeNotification -= OnMasterNotification; } catch { }
            if (sessions != null) sessions.OnSessionCreated -= OnSessionCreated;
            DisposeGroups();
            Device.Dispose();
        }
        Device = app.Audio.GetDefault(DataFlow.Render);
        sessions = null;
        if (Device != null)
        {
            Device.AudioEndpointVolume.OnVolumeNotification += OnMasterNotification;
            sessions = Device.AudioSessionManager;
            sessions.OnSessionCreated += OnSessionCreated;
        }
        ReloadSessions();
        UpdateIcon();
        MasterChanged?.Invoke();
    }

    // Callbacks COM sur un autre thread : on repasse sur le thread UI.
    void OnMasterNotification(AudioVolumeNotificationData d) => app.Ui.Post(_ => { UpdateIcon(); MasterChanged?.Invoke(); }, null);
    void OnSessionCreated(object sender, IAudioSessionControl s) => ScheduleReload();
    public void ScheduleReload() => app.Ui.Post(_ => Debounce.Run("sessions", 250, ReloadSessions), null);
    public void ScheduleVolumes() => app.Ui.Post(_ => Debounce.Run("session-vol", 30, () => VolumesChanged?.Invoke()), null);

    void ReloadSessions()
    {
        DisposeGroups();
        var map = new Dictionary<string, AppGroup>();
        if (sessions != null)
        {
            try
            {
                sessions.RefreshSessions();
                var all = sessions.Sessions;
                for (int i = 0; i < all.Count; i++)
                {
                    var s = all[i];
                    try
                    {
                        if (s.State == NAudio.CoreAudioApi.Interfaces.AudioSessionState.AudioSessionStateExpired) { s.Dispose(); continue; }
                        bool sys = s.IsSystemSoundsSession;
                        if (sys && !app.Settings.ShowSystemSounds) { s.Dispose(); continue; }
                        if (!sys && s.GetProcessID == Environment.ProcessId) { s.Dispose(); continue; } // Trio lui-même (bips)
                        var (path, name) = sys ? ("system", "Sons système") : ProcInfo.Get(s.GetProcessID);
                        if (path == null) { s.Dispose(); continue; } // processus terminé
                        if (!sys && !string.IsNullOrWhiteSpace(s.DisplayName) && !s.DisplayName.StartsWith('@')) name = s.DisplayName;
                        if (!map.TryGetValue(path, out var g))
                            map[path] = g = new AppGroup { Key = path, Name = name, IsSystem = sys, Icon = sys ? null : ProcInfo.Icon(path) };
                        s.RegisterEventClient(events);
                        g.Sessions.Add(s);
                    }
                    catch { s.Dispose(); }
                }
            }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
        Groups = map.Values.OrderBy(g => g.IsSystem).ThenBy(g => g.Name).ToList();
        GroupsChanged?.Invoke();
    }

    void DisposeGroups()
    {
        foreach (var g in Groups)
            foreach (var s in g.Sessions)
                try { s.UnRegisterEventClient(events); s.Dispose(); } catch { }
        Groups = new();
    }

    public int Master
    {
        get { try { return (int)MathF.Round((Device?.AudioEndpointVolume.MasterVolumeLevelScalar ?? 0) * 100); } catch { return 0; } }
        set { try { if (Device != null) Device.AudioEndpointVolume.MasterVolumeLevelScalar = Math.Clamp(value, 0, 100) / 100f; } catch { } }
    }

    public bool Muted
    {
        get { try { return Device?.AudioEndpointVolume.Mute ?? true; } catch { return true; } }
        set { try { if (Device != null) Device.AudioEndpointVolume.Mute = value; } catch { } }
    }

    public float MasterPeak
    {
        get { try { return Device?.AudioMeterInformation.MasterPeakValue ?? 0; } catch { return 0; } }
    }

    public static string GlyphFor(int v, bool muted) =>
        muted || v == 0 ? Glyphs.Mute : v < 33 ? Glyphs.Volume1 : v < 66 ? Glyphs.Volume2 : Glyphs.Volume3;

    /// <summary>Casque ou enceinte, d'après le nom de la sortie.</summary>
    public static string OutputGlyph(string name) =>
        System.Text.RegularExpressions.Regex.IsMatch(name, "casque|headphone|headset|écouteur|buds|wh-|wf-|airpods|arctis|hyperx|pro x", System.Text.RegularExpressions.RegexOptions.IgnoreCase)
            ? Glyphs.Headphones : Glyphs.Speaker;

    /// <summary>Passe à la sortie audio suivante (casque → enceintes → …).</summary>
    public void NextOutput()
    {
        var list = app.Audio.List(DataFlow.Render);
        try
        {
            if (list.Count < 2) return;
            int i = list.FindIndex(d => d.ID == Device?.ID);
            PolicyConfig.SetDefault(list[(i + 1) % list.Count].ID);
        }
        finally { foreach (var d in list) d.Dispose(); }
    }

    ContextMenuStrip? outputMenu;
    /// <summary>Menu des sorties audio (clic droit sur le bouton de la barre), rempli à l'ouverture.</summary>
    public ContextMenuStrip OutputMenu
    {
        get
        {
            if (outputMenu != null) return outputMenu;
            outputMenu = Menus.Create();
            outputMenu.Items.Add(new ToolStripSeparator()); // un élément : sinon le menu ne s'ouvre pas
            outputMenu.Opening += (_, _) =>
            {
                outputMenu.Items.Clear();
                var current = Device?.ID;
                foreach (var d in app.Audio.List(DataFlow.Render))
                {
                    var id = d.ID;
                    outputMenu.Items.Add(Menus.Item(d.FriendlyName, () => PolicyConfig.SetDefault(id), id == current));
                    d.Dispose();
                }
            };
            return outputMenu;
        }
    }

    public void UpdateIcon(bool force = false)
    {
        if (force) Icon.Refresh();
        int v = Master;
        Icon.SetGlyph(GlyphFor(v, Muted));
        Icon.Tooltip = Device == null ? "Aucune sortie audio" : $"{(Muted ? "Son coupé" : $"Volume : {v} %")}\n{Device.FriendlyName}";
    }

    public void Dispose()
    {
        DisposeGroups();
        Device?.Dispose();
        Icon.Dispose();
        Tabs.Dispose();
    }

    sealed class SessionEvents : IAudioSessionEventsHandler
    {
        readonly VolumeModule m;
        public SessionEvents(VolumeModule m) => this.m = m;
        public void OnVolumeChanged(float volume, bool isMuted) => m.ScheduleVolumes();
        public void OnDisplayNameChanged(string displayName) { }
        public void OnIconPathChanged(string iconPath) { }
        public void OnChannelVolumeChanged(uint channelCount, IntPtr newVolumes, uint channelIndex) { }
        public void OnGroupingParamChanged(ref Guid groupingId) { }
        public void OnStateChanged(AudioSessionState state) { if (state == AudioSessionState.AudioSessionStateExpired) m.ScheduleReload(); }
        public void OnSessionDisconnected(AudioSessionDisconnectReason disconnectReason) => m.ScheduleReload();
    }
}

/// <summary>Nom et icône d'un processus, mis en cache par chemin.</summary>
static class ProcInfo
{
    static readonly Dictionary<string, string> names = new();
    static readonly Dictionary<string, Bitmap?> icons = new();

    public static (string? path, string name) Get(uint pid)
    {
        IntPtr h = Native.OpenProcess(0x1000 /* QUERY_LIMITED_INFORMATION */, false, pid);
        if (h == IntPtr.Zero) return (null, "");
        try
        {
            var buf = new char[1024];
            int size = buf.Length;
            if (!Native.QueryFullProcessImageName(h, 0, buf, ref size)) return (null, "");
            var path = new string(buf, 0, size);
            if (!names.TryGetValue(path, out var name))
            {
                try { name = FileVersionInfo.GetVersionInfo(path).FileDescription; } catch { }
                if (string.IsNullOrWhiteSpace(name)) name = Path.GetFileNameWithoutExtension(path);
                names[path] = name!;
            }
            return (path, name!);
        }
        finally { Native.CloseHandle(h); }
    }

    public static Bitmap? Icon(string path)
    {
        if (icons.TryGetValue(path, out var b)) return b;
        try { using var ic = System.Drawing.Icon.ExtractAssociatedIcon(path); b = ic?.ToBitmap(); } catch { }
        return icons[path] = b;
    }
}
