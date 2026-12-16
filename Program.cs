using NAudio.CoreAudioApi;

namespace Trio;

static class Program
{
    [STAThread]
    static void Main(string[] args)
    {
        if (args.Contains("--selftest")) { Environment.Exit(SelfTest.Run()); return; }
        if (args.Contains("--appmute-test")) { Environment.Exit(SelfTest.AppMute()); return; }
        int ico = Array.IndexOf(args, "--make-icon"); // --make-icon <fichier.ico> : régénère l'icône de l'appli depuis AppInfo.DrawLogo
        if (ico >= 0 && ico + 1 < args.Length) { AppInfo.WriteIco(args[ico + 1]); return; }
        if (args.Contains("--logitech"))
        {
            HidPP.Log = Console.WriteLine;
            foreach (var d in HidPP.ReadAll()) Console.WriteLine($"{d.Name} : {d.Percent} %{(d.Charging ? " (en charge)" : "")}");
            return;
        }

        int snap = Array.IndexOf(args, "--snapshot"); // --snapshot <dossier> : capture chaque onglet de chaque panneau (vérification visuelle)
        using var mutex = new Mutex(true, snap >= 0 ? AppInfo.Id + ".Snapshot" : AppInfo.Id + ".SingleInstance", out bool first);
        // Relancer l'appli (menu Démarrer, raccourci) alors qu'il tourne déjà : on réveille l'instance qui ouvre sa fenêtre.
        using var showSignal = new EventWaitHandle(false, EventResetMode.AutoReset, AppInfo.Id + ".ShowWindow");
        if (!first) { if (snap < 0) showSignal.Set(); return; }
        ApplicationConfiguration.Initialize();
        // Une erreur imprévue dans un clic ou un minuteur est notée dans errors.log au lieu de fermer l'appli.
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += (_, e) =>
        {
            try { File.AppendAllText(Path.Combine(AppSettings.DataDir, "errors.log"), $"{DateTime.Now:s} {AppInfo.VersionText}\n{e.Exception}\n\n"); } catch { }
        };
        var app = new TrayApp();
        if (snap >= 0 && snap + 1 < args.Length) _ = Snapshot(app, args[snap + 1]);
        else
        {
            ThreadPool.RegisterWaitForSingleObject(showSignal, (_, _) => app.Ui.Post(_ => app.ShowMain(), null), null, -1, false);
            if (!args.Contains("--tray")) app.ShowMain(); // --tray : démarrage de Windows, discret
        }
        Application.Run(app);
    }

    static async Task Snapshot(TrayApp app, string dir)
    {
        Directory.CreateDirectory(dir);
        await Task.Delay(6000); // laisse le temps aux batteries et au lecteur de se charger
        var panels = new (string name, TabbedFlyout f, int tabs)[] { ("batterie", app.Battery.Flyout, 2), ("volume", app.Volume.Flyout, 3), ("micro", app.Mic.Flyout, 3) };
        foreach (var (name, f, tabs) in panels)
        {
            for (int t = 0; t < tabs; t++)
            {
                f.ShowTab(t);
                await Task.Delay(700);
                using var bmp = new Bitmap(f.Width, f.Height);
                f.DrawToBitmap(bmp, new Rectangle(0, 0, f.Width, f.Height));
                bmp.Save(Path.Combine(dir, $"{name}-{t}.png"));
            }
            f.Hide();
        }
        app.Quit();
    }
}

sealed class TrayApp : ApplicationContext
{
    public static TrayApp Instance { get; private set; } = null!;
    public readonly SynchronizationContext Ui;
    public readonly AppSettings Settings = AppSettings.Load();
    public readonly CoreAudio Audio;
    public readonly BatteryModule Battery;
    public readonly VolumeModule Volume;
    public readonly MicModule Mic;
    readonly KeyboardHook hook;
    public readonly TaskbarWidgets Taskbar;
    readonly NotifyIcon appIcon;

    /// <summary>Vrai pendant la saisie d'un raccourci dans les paramètres : les raccourcis sont ignorés.</summary>
    public bool CapturingHotkey;

    public TrayApp()
    {
        Instance = this;
        SynchronizationContext.SetSynchronizationContext(new WindowsFormsSynchronizationContext());
        Ui = SynchronizationContext.Current!;

        Theme.SetMode(Settings.ThemeMode);
        Audio = new CoreAudio(Ui);
        Volume = new VolumeModule(this);
        Mic = new MicModule(this);
        Battery = new BatteryModule(this);
        hook = new KeyboardHook((vk, down, mods) => !CapturingHotkey && (Mic.OnKey(vk, down, mods) | ToolHotkeys.OnKey(this, vk, down, mods)));
        Taskbar = new TaskbarWidgets(this);
        Updater.Start(this);
        appIcon = CreateAppIcon();
        Theme.Changed += () => { Volume.UpdateIcon(true); Mic.UpdateIcon(true); Battery.UpdateIcon(true); };
        Memory.TrimSoon(5000);
    }

    /// <summary>Une seule icône dans la zone de notification : le logo, qui ouvre la fenêtre de l'appli.</summary>
    NotifyIcon CreateAppIcon()
    {
        var ni = new NotifyIcon { Text = AppInfo.Name, Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) };
        ni.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) ShowMain(); };
        ni.BalloonTipClicked += (_, _) => { var a = balloonClick; balloonClick = null; a?.Invoke(); };
        var m = Menus.Create();
        m.Items.Add(Menus.Item("Ouvrir " + AppInfo.Name, ShowMain));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(Menus.Item("Couper / réactiver le micro", Mic.ToggleMute));
        m.Items.Add(Menus.Item("Couper / réactiver le son", () => Volume.Muted = !Volume.Muted));
        m.Items.Add(Menus.Item("Dictée continue (activer / arrêter)", Mic.ToggleDictation));
        m.Items.Add(new ToolStripSeparator());
        m.Items.Add(Menus.Item("Quitter " + AppInfo.Name, Quit));
        ni.ContextMenuStrip = m;
        ni.Visible = true;
        return ni;
    }

    Action? balloonClick;

    /// <summary>Notification Windows (bulle de l'icône de l'appli) ; un clic dessus lance <paramref name="onClick"/>.</summary>
    public void Notify(string title, string text, Action? onClick = null)
    {
        balloonClick = onClick;
        appIcon.ShowBalloonTip(6000, title, text, ToolTipIcon.Info);
    }

    /// <summary>Ouvre l'onglet Réglages du panneau concerné (0 batterie, 1 volume, 2 micro).</summary>
    public void ShowSettings(int panel)
    {
        if (panel == 0) Battery.Flyout.ShowTab(1);
        else if (panel == 1) Volume.Flyout.ShowTab(2);
        else Mic.Flyout.ShowTab(2);
    }

    ToolsFlyout? tools;
    SettingsFlyout? settingsPage;
    public ToolsFlyout Tools => tools ??= new ToolsFlyout();
    public SettingsFlyout SettingsPage => settingsPage ??= new SettingsFlyout();

    Flyout[]? mainPanels;
    /// <summary>Panneaux de la fenêtre de l'appli, à part de ceux de la barre : cliquer un bouton de la barre ouvre toujours sa petite page.</summary>
    public Flyout[] MainPanels => mainPanels ??= new Flyout[] { new BatteryFlyout(Battery, this), new VolumeFlyout(Volume, this), new MicFlyout(Mic, this), new ToolsFlyout(), new SettingsFlyout() };

    MainWindow? main;

    /// <summary>Ouvre la fenêtre Trio (les trois panneaux), ou la ramène devant.</summary>
    public void ShowMain()
    {
        MicModule.RememberWindow();
        if (main == null)
        {
            main = new MainWindow(this);
            main.FormClosed += (_, _) => main = null;
            main.Show();
        }
        if (main.WindowState == FormWindowState.Minimized) main.WindowState = FormWindowState.Normal;
        main.Activate();
        Native.SetForegroundWindow(main.Handle);
    }

    /// <summary>Menu clic droit commun aux trois icônes.</summary>
    public ContextMenuStrip TrayMenu(int settingsTab, params ToolStripItem[] extra)
    {
        var m = Menus.Create();
        m.Items.Add(Menus.Item("Ouvrir " + AppInfo.Name, ShowMain));
        m.Items.Add(new ToolStripSeparator());
        m.Items.AddRange(extra);
        if (extra.Length > 0) m.Items.Add(new ToolStripSeparator());
        m.Items.Add(Menus.Item("Paramètres…", () => ShowSettings(settingsTab)));
        m.Items.Add(Menus.Item("Quitter " + AppInfo.Name, Quit));
        return m;
    }

    public void Quit()
    {
        Settings.SaveNow();
        main?.Close();
        appIcon.Visible = false;
        appIcon.Dispose();
        hook.Dispose();
        Taskbar.Dispose();
        Battery.Dispose();
        Volume.Dispose();
        Mic.Dispose();
        ExitThread();
    }
}

/// <summary>Accès partagé aux périphériques audio et notification des changements (thread UI).</summary>
sealed class CoreAudio : NAudio.CoreAudioApi.Interfaces.IMMNotificationClient
{
    public readonly MMDeviceEnumerator Enumerator = new();
    readonly SynchronizationContext ui;
    public event Action<DataFlow>? DefaultChanged;
    public event Action? DevicesChanged;

    public CoreAudio(SynchronizationContext ui)
    {
        this.ui = ui;
        Enumerator.RegisterEndpointNotificationCallback(this);
    }

    public MMDevice? GetDefault(DataFlow flow, Role role = Role.Multimedia)
    {
        try { return Enumerator.HasDefaultAudioEndpoint(flow, role) ? Enumerator.GetDefaultAudioEndpoint(flow, role) : null; }
        catch { return null; }
    }

    public List<MMDevice> List(DataFlow flow)
    {
        try { return Enumerator.EnumerateAudioEndPoints(flow, DeviceState.Active).ToList(); }
        catch { return new(); }
    }

    void Post(string key, Action a) => ui.Post(_ => Debounce.Run(key, 150, a), null);

    public void OnDefaultDeviceChanged(DataFlow flow, Role role, string id) =>
        Post("default" + flow, () => DefaultChanged?.Invoke(flow));
    public void OnDeviceStateChanged(string id, DeviceState state) => Post("devices", () => DevicesChanged?.Invoke());
    public void OnDeviceAdded(string id) => Post("devices", () => DevicesChanged?.Invoke());
    public void OnDeviceRemoved(string id) => Post("devices", () => DevicesChanged?.Invoke());
    public void OnPropertyValueChanged(string id, PropertyKey key) { }
}

/// <summary>Change le périphérique audio par défaut (interface non documentée de Windows, utilisée par tous les mélangeurs).</summary>
static class PolicyConfig
{
    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    class PolicyConfigClient { }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    interface IPolicyConfig
    {
        void _0(); void _1(); void _2(); void _3(); void _4(); void _5(); void _6(); void _7(); void _8(); void _9();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, Role role);
    }

    public static void SetDefault(string deviceId)
    {
        var cfg = (IPolicyConfig)new PolicyConfigClient();
        try
        {
            foreach (var role in new[] { Role.Console, Role.Multimedia, Role.Communications })
                cfg.SetDefaultEndpoint(deviceId, role);
        }
        finally { Marshal.ReleaseComObject(cfg); }
    }
}

/// <summary>Hook clavier global : nécessaire pour détecter le relâchement (appuyer pour parler).</summary>
sealed class KeyboardHook : IDisposable
{
    readonly Native.LowLevelKeyboardProc proc;
    readonly Func<Keys, bool, Keys, bool> handler;
    IntPtr hook;
    bool ctrl, alt, shift;

    public KeyboardHook(Func<Keys, bool, Keys, bool> handler)
    {
        this.handler = handler;
        proc = Callback;
        hook = Native.SetWindowsHookEx(13 /* WH_KEYBOARD_LL */, proc, Native.GetModuleHandle(null), 0);
    }

    IntPtr Callback(int code, IntPtr w, IntPtr l)
    {
        if (code >= 0)
        {
            var vk = (Keys)Marshal.ReadInt32(l);
            int msg = (int)w;
            bool down = msg is 0x100 or 0x104;
            switch (vk)
            {
                case Keys.LControlKey or Keys.RControlKey or Keys.ControlKey: ctrl = down; break;
                case Keys.LMenu or Keys.RMenu or Keys.Menu: alt = down; break;
                case Keys.LShiftKey or Keys.RShiftKey or Keys.ShiftKey: shift = down; break;
            }
            var mods = (ctrl ? Keys.Control : 0) | (alt ? Keys.Alt : 0) | (shift ? Keys.Shift : 0);
            if (handler(vk, down, mods)) return 1;
        }
        return Native.CallNextHookEx(hook, code, w, l);
    }

    public void Dispose()
    {
        if (hook != IntPtr.Zero) Native.UnhookWindowsHookEx(hook);
        hook = IntPtr.Zero;
    }

    public static string Format(int hotkey)
    {
        var k = (Keys)hotkey;
        if ((k & Keys.KeyCode) == Keys.None) return "Aucun";
        var parts = new List<string>();
        if (k.HasFlag(Keys.Control)) parts.Add("Ctrl");
        if (k.HasFlag(Keys.Alt)) parts.Add("Alt");
        if (k.HasFlag(Keys.Shift)) parts.Add("Maj");
        var code = k & Keys.KeyCode;
        parts.Add(code is >= Keys.D0 and <= Keys.D9 ? ((char)code).ToString() : code.ToString()); // D1 → 1
        return string.Join(" + ", parts);
    }
}
