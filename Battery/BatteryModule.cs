using Windows.Devices.Bluetooth;
using Windows.Devices.Bluetooth.GenericAttributeProfile;
using Windows.Devices.Enumeration;
using Windows.Devices.Enumeration.Pnp;
using Windows.Storage.Streams;

namespace Trio;

sealed class BtDevice
{
    public required string Id { get; init; }
    public required string Name { get; init; }
    public int? Percent { get; set; }
    public bool Connected { get; init; }
    public bool Charging { get; set; }
    public string Glyph { get; init; } = Glyphs.Bluetooth;
    public string Via { get; init; } = "Bluetooth";
    public int? LastPercent { get; set; }  // dernier niveau connu (appareil déconnecté)
}

/// <summary>Lit la batterie des appareils Bluetooth : via Windows (casques, classique) ou via le service GATT Battery (BLE).</summary>
sealed class BatteryModule : IDisposable
{
    const string BatteryKey = "{104EA319-6EE2-4701-BD47-8DDBF425BBE5} 2";
    const string ContainerKey = "System.Devices.ContainerId";
    static readonly string[] AepProps = { "System.Devices.Aep.IsConnected", "System.Devices.Aep.ContainerId", "System.Devices.Aep.Bluetooth.Cod.Major" };

    readonly TrayApp app;
    public readonly TrayIcon Icon = new();
    public List<BtDevice> Devices { get; private set; } = new();
    public event Action? Changed;

    readonly Dictionary<string, LeBattery?> le = new();
    readonly Dictionary<string, int> lastPercent = new();
    readonly List<DeviceWatcher> watchers = new();
    readonly WinTimer periodic = new() { Interval = 5 * 60_000 };
    BatteryFlyout? flyout;
    bool refreshing, again;

    public BatteryModule(TrayApp app)
    {
        this.app = app;
        Icon.Notify.MouseClick += (_, e) => { if (e.Button == MouseButtons.Left) Flyout.Toggle(); };
        Icon.Notify.ContextMenuStrip = app.TrayMenu(0,
            Menus.Item("Ouvrir", () => Flyout.ShowFlyout()),
            Menus.Item("Actualiser", () => _ = RefreshAsync()));
        UpdateIcon();

        // Événements de connexion/déconnexion : pas d'interrogation en boucle.
        foreach (var sel in new[] { BluetoothDevice.GetDeviceSelectorFromPairingState(true), BluetoothLEDevice.GetDeviceSelectorFromPairingState(true) })
        {
            var w = DeviceInformation.CreateWatcher(sel, AepProps.Take(1), DeviceInformationKind.AssociationEndpoint);
            w.Added += (_, _) => Schedule();
            w.Updated += (_, _) => Schedule();
            w.Removed += (_, _) => Schedule();
            w.Start();
            watchers.Add(w);
        }
        // Le niveau des casques classiques n'émet pas d'événement fiable : relecture légère toutes les 5 min.
        periodic.Tick += (_, _) => _ = RefreshAsync();
        periodic.Start();
        _ = RefreshAsync();
    }

    public BatteryFlyout Flyout => flyout ??= new BatteryFlyout(this, app);

    void Schedule() => app.Ui.Post(_ => Debounce.Run("bt-refresh", 1500, () => _ = RefreshAsync()), null);

    public async Task RefreshAsync()
    {
        if (refreshing) { again = true; return; }
        refreshing = true;
        try
        {
            do { again = false; Devices = await ReadDevicesAsync(); } while (again);
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
        finally { refreshing = false; }
        CheckLowBattery();
        UpdateIcon();
        Changed?.Invoke();
        Memory.TrimSoon(); // la lecture Bluetooth (WinRT) charge des bibliothèques : on rend la mémoire ensuite
    }

    async Task<List<BtDevice>> ReadDevicesAsync()
    {
        // 1. Niveau publié par Windows (profil mains libres) par conteneur d'appareil.
        var byContainer = new Dictionary<Guid, int>();
        IReadOnlyList<PnpObject> nodes;
        try { nodes = await PnpObject.FindAllAsync(PnpObjectType.Device, new[] { BatteryKey, ContainerKey }, $"\"{BatteryKey}\":<>[]"); }
        catch { nodes = await PnpObject.FindAllAsync(PnpObjectType.Device, new[] { BatteryKey, ContainerKey }); }
        foreach (var n in nodes)
            if (n.Properties.TryGetValue(BatteryKey, out var b) && b is byte v && n.Properties.TryGetValue(ContainerKey, out var c) && c is Guid g)
                byContainer[g] = v;

        // 2. Appareils appairés (classiques + BLE).
        var result = new List<BtDevice>();
        var seen = new HashSet<Guid>();
        foreach (var (sel, isLe) in new[] { (BluetoothDevice.GetDeviceSelectorFromPairingState(true), false), (BluetoothLEDevice.GetDeviceSelectorFromPairingState(true), true) })
        {
            DeviceInformationCollection list;
            try { list = await DeviceInformation.FindAllAsync(sel, AepProps, DeviceInformationKind.AssociationEndpoint); }
            catch { list = await DeviceInformation.FindAllAsync(sel, AepProps.Take(2), DeviceInformationKind.AssociationEndpoint); }

            foreach (var d in list)
            {
                bool connected = d.Properties.TryGetValue(AepProps[0], out var ic) && ic is true;
                var container = d.Properties.TryGetValue(AepProps[1], out var ci) && ci is Guid cg ? cg : Guid.NewGuid();
                if (!connected && isLe && le.Remove(d.Id, out var gone)) gone?.Dispose();

                int? pct = connected && byContainer.TryGetValue(container, out var p) ? p : null;
                if (pct == null && isLe && connected) pct = await ReadLeAsync(d.Id);

                if (!seen.Add(container))
                {
                    // Appareil double (classique + BLE) : on garde l'entrée qui a une batterie.
                    var i = result.FindIndex(x => x.Id == container.ToString());
                    if (i >= 0 && result[i].Percent == null && pct != null) result[i].Percent = pct;
                    continue;
                }
                uint major = d.Properties.TryGetValue(AepProps[2], out var cod) && cod is uint u ? u : 0;
                result.Add(new BtDevice
                {
                    Id = container.ToString(),
                    Name = string.IsNullOrWhiteSpace(d.Name) ? "Appareil Bluetooth" : d.Name,
                    Percent = pct,
                    Connected = connected,
                    Glyph = GlyphFor(d.Name, major),
                    // Windows garde le dernier niveau publié d'un appareil déconnecté (ex. casque Sony).
                    LastPercent = !connected && byContainer.TryGetValue(container, out var stale) ? stale : null,
                });
            }
        }
        // 3. Appareils Logitech (dongle Lightspeed, filaire ou Bluetooth) via HID++.
        var hidpp = await Task.Run(HidPP.ReadAll);
        foreach (var h in hidpp)
        {
            var same = result.FirstOrDefault(d => d.Name.Contains(h.Name, StringComparison.OrdinalIgnoreCase) || h.Name.Contains(d.Name, StringComparison.OrdinalIgnoreCase));
            if (same is { Connected: true }) { same.Percent ??= h.Percent; same.Charging = h.Charging; continue; }
            if (same != null) result.Remove(same); // appairé en Bluetooth mais branché sur le dongle
            result.Add(new BtDevice { Id = "hidpp:" + h.Name, Name = h.Name, Percent = h.Percent, Charging = h.Charging, Connected = true, Glyph = h.Glyph, Via = h.Via });
        }

        // 4. Dernier niveau connu : affiché pour les appareils déconnectés, y compris ceux du dongle.
        var levels = app.Settings.LastLevels;
        bool changed = false;
        changed |= levels.Remove(HidPP.Unnamed); // nom illisible ce jour-là : ce n'était pas un autre appareil, ne pas le garder
        foreach (var d in result)
        {
            if (d.Id == HidPP.Unnamed) continue;
            if (d.Connected && d.Percent is int p) { changed |= !levels.TryGetValue(d.Id, out var old) || old != p; levels[d.Id] = p; }
            else if (levels.TryGetValue(d.Id, out var last)) d.LastPercent = last; // le niveau vu par Trio prime sur celui de Windows
        }
        foreach (var (id, last) in levels)
            if (id.StartsWith("hidpp:") && result.All(d => d.Id != id))
                result.Add(new BtDevice { Id = id, Name = id[6..], Connected = false, LastPercent = last, Glyph = GlyphFor(id, 5), Via = "Récepteur" });
        if (changed) app.Settings.Save();

        return result.OrderByDescending(x => x.Connected).ThenBy(x => x.Percent == null).ThenBy(x => x.Name).ToList();
    }

    async Task<int?> ReadLeAsync(string id)
    {
        if (!le.TryGetValue(id, out var reader))
        {
            reader = await LeBattery.CreateAsync(id, () => Schedule());
            le[id] = reader; // null = pas de service batterie : on ne réessaie pas à chaque fois
        }
        else if (reader != null) await reader.ReadAsync();
        return reader?.Value;
    }

    static string GlyphFor(string name, uint codMajor)
    {
        var n = name.ToLowerInvariant();
        if (n.Contains("mouse") || n.Contains("souris") || n.Contains(" mx ")) return Glyphs.Mouse;
        if (n.Contains("keyboard") || n.Contains("clavier") || n.Contains("keys")) return Glyphs.Keyboard;
        if (n.Contains("controller") || n.Contains("manette") || n.Contains("gamepad") || n.Contains("xbox") || n.Contains("dualsense")) return Glyphs.Gamepad;
        if (n.Contains("phone") || n.Contains("galaxy s") || n.Contains("iphone") || n.Contains("pixel")) return Glyphs.Phone;
        if (n.Contains("speaker") || n.Contains("enceinte") || n.Contains("jbl") || n.Contains("boom")) return Glyphs.Speaker;
        if (n.Contains("bud") || n.Contains("pods") || n.Contains("head") || n.Contains("casque") || n.Contains("wh-") || n.Contains("wf-")) return Glyphs.Headphones;
        return codMajor switch { 2 => Glyphs.Phone, 4 => Glyphs.Headphones, 5 => Glyphs.Mouse, _ => Glyphs.Bluetooth };
    }

    public readonly BatteryHistory History = new();

    /// <summary>Autonomie estimée (« ~6 h restantes »), null si en charge ou pas assez de recul.</summary>
    public string? Estimate(string id)
    {
        var d = Devices.FirstOrDefault(x => x.Id == id);
        if (d is null || !d.Connected || d.Charging) return null;
        return History.HoursLeft(id) is double h ? BatteryHistory.Format(h) : null;
    }

    /// <summary>Historique, et alertes : batterie faible, chargée à 100 %, rappel du soir.</summary>
    void CheckLowBattery()
    {
        var s = app.Settings;
        int th = s.LowBatteryThreshold;
        var low = new List<string>();
        foreach (var d in Devices)
        {
            if (d.Percent is not int p) continue;
            if (d.Id != HidPP.Unnamed) History.Add(d.Id, p);
            bool seen = lastPercent.TryGetValue(d.Id, out var prev);
            if (s.LowBatteryNotify && p <= th && (!seen || prev > th))
                app.Notify("Batterie faible", $"{d.Name} : {p} %", () => Flyout.ShowFlyout());
            if (s.BatteryFullNotify && p == 100 && seen && prev < 100)
                app.Notify("Batterie chargée", $"{d.Name} est à 100 %, vous pouvez le débrancher.");
            if (p <= th) low.Add($"{d.Name} ({p} %)");
            lastPercent[d.Id] = p;
        }
        // Le soir (à partir de 21 h), une fois par jour : rappeler de charger ce qui est faible pour demain.
        string today = DateTime.Now.ToString("yyyy-MM-dd");
        if (s.BatteryEveningReminder && DateTime.Now.Hour >= 21 && s.LastEveningReminder != today)
        {
            s.LastEveningReminder = today;
            s.Save();
            if (low.Count > 0) app.Notify("Pensez à charger ce soir", string.Join(", ", low), () => Flyout.ShowFlyout());
        }
    }

    /// <summary>Appareils affichés sur la barre : ceux épinglés (dans l'ordre), sinon le plus faible (tant qu'on n'a rien épinglé soi-même).</summary>
    public List<BtDevice> TrayDevices
    {
        get
        {
            var pinned = app.Settings.BatteryPinned.Select(id => Devices.FirstOrDefault(d => d.Id == id && d.Percent != null)).OfType<BtDevice>().ToList();
            if (pinned.Count > 0 || !app.Settings.BatteryAuto) return pinned; // tout désépinglé à la main : rien sur la barre
            return Devices.Where(d => d.Percent != null).MinBy(d => d.Percent) is { } low ? new() { low } : new();
        }
    }

    /// <summary>Appareil de l'icône de notification : le premier affiché.</summary>
    public BtDevice? TrayDevice =>
        TrayDevices.FirstOrDefault();

    public void UpdateIcon(bool force = false)
    {
        if (force) Icon.Refresh();
        var d = TrayDevice;
        if (d?.Percent is int p)
        {
            Color? c = p <= app.Settings.LowBatteryThreshold ? Theme.Danger : null;
            Icon.SetNumber(p, c);
        }
        else Icon.SetGlyph(Glyphs.Bluetooth);

        var lines = Devices.Where(x => x.Percent != null).Select(x => $"{x.Name} : {x.Percent} %").ToList();
        Icon.Tooltip = lines.Count == 0 ? "Batteries : aucun appareil" : string.Join("\n", lines);
    }

    public void Dispose()
    {
        periodic.Dispose();
        foreach (var w in watchers) try { w.Stop(); } catch { }
        foreach (var r in le.Values) r?.Dispose();
        Icon.Dispose();
    }
}

/// <summary>Batterie d'un appareil BLE via le service GATT 0x180F, avec notifications si l'appareil les propose.</summary>
sealed class LeBattery : IDisposable
{
    BluetoothLEDevice? device;
    GattCharacteristic? ch;
    public int? Value { get; private set; }

    public static async Task<LeBattery?> CreateAsync(string id, Action onChange)
    {
        try
        {
            var dev = await BluetoothLEDevice.FromIdAsync(id);
            if (dev == null) return null;
            var sr = await dev.GetGattServicesForUuidAsync(GattServiceUuids.Battery, BluetoothCacheMode.Uncached);
            if (sr.Status != GattCommunicationStatus.Success || sr.Services.Count == 0) { dev.Dispose(); return null; }
            var cr = await sr.Services[0].GetCharacteristicsForUuidAsync(GattCharacteristicUuids.BatteryLevel, BluetoothCacheMode.Uncached);
            if (cr.Status != GattCommunicationStatus.Success || cr.Characteristics.Count == 0) { dev.Dispose(); return null; }

            var r = new LeBattery { device = dev, ch = cr.Characteristics[0] };
            await r.ReadAsync();

            if (r.ch.CharacteristicProperties.HasFlag(GattCharacteristicProperties.Notify))
            {
                r.ch.ValueChanged += (_, a) => { r.Value = DataReader.FromBuffer(a.CharacteristicValue).ReadByte(); onChange(); };
                try { await r.ch.WriteClientCharacteristicConfigurationDescriptorAsync(GattClientCharacteristicConfigurationDescriptorValue.Notify); } catch { }
            }
            return r;
        }
        catch { return null; }
    }

    /// <summary>Relit le niveau : tous les appareils n'envoient pas de notification quand il baisse.</summary>
    public async Task ReadAsync()
    {
        try
        {
            var read = await ch!.ReadValueAsync(BluetoothCacheMode.Uncached);
            if (read.Status == GattCommunicationStatus.Success) Value = DataReader.FromBuffer(read.Value).ReadByte();
        }
        catch { }
    }

    public void Dispose()
    {
        ch?.Service.Dispose();
        device?.Dispose();
    }
}
