using System.Text.Json;
using System.Text.Json.Serialization;

namespace Trio;

public sealed class AppSettings
{
    // Général

    // Batterie Bluetooth
    public int LowBatteryThreshold { get; set; } = 20;
    public bool LowBatteryNotify { get; set; } = true;
    public bool BatteryFullNotify { get; set; } = true;     // prévenir quand un appareil en charge atteint 100 %
    public bool BatteryEveningReminder { get; set; } = true; // le soir, rappeler de charger les appareils faibles
    public string LastEveningReminder { get; set; } = "";   // date du dernier rappel (un par jour)

    public bool BatteryColors { get; set; } = true;      // vert / jaune / rouge selon la batterie
    public int TaskbarBatteryShow { get; set; }          // ce qu'affiche la barre : index de BatteryFlyout.TaskbarShows
    public List<string> BatteryPinned { get; set; } = new(); // appareils épinglés : un bouton chacun sur la barre
    public bool BatteryAuto { get; set; } = true; // rien d'épinglé : montrer le plus faible (faux dès qu'on épingle ou désépingle à la main)
    /// <summary>Ancien réglage (un seul appareil épinglé) : lu une fois et versé dans <see cref="BatteryPinned"/>.</summary>
    [System.Text.Json.Serialization.JsonIgnore(Condition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull)]
    public string? BatteryPinnedDevice { get => null; set { if (value != null && !BatteryPinned.Contains(value)) BatteryPinned.Add(value); } }
    public Dictionary<string, int> LastLevels { get; set; } = new();
    public int ThemeMode { get; set; }          // 0 = suivre Windows, 1 = clair, 2 = sombre

    // Barre des tâches
    public Dictionary<string, int> TaskbarScreens { get; set; } = new(); // par bouton (trio, mic, dictate, output, player, battery) : masque des écrans (bit 0 = écran 1…), -1 = tous ; absent = écran 1 seul
    public bool TaskbarMicLevel { get; set; } = true;   // le bouton micro montre quand on parle
    public Dictionary<string, int> TaskbarX { get; set; } = new(); // position de chaque bouton de la barre (absent : place par défaut)
    public Dictionary<string, string> TaskbarGlue { get; set; } = new(); // bouton collé aux icônes de Windows : « c-120 » = 120 px à gauche du groupe du centre (c), « t » = zone de notification, « + » = à droite

    // Volume
    public bool ShowMediaControls { get; set; } = true;
    public bool ShowSystemSounds { get; set; } = true;

    // Micro
    public int MicMode { get; set; }            // 0 = basculer, 1 = appuyer pour parler, 2 = appuyer pour couper
    public int MicHotkey { get; set; } = (int)(Keys.Control | Keys.Alt | Keys.M);
    public bool MicMuteOnStartup { get; set; }
    public bool MicMuteOnLock { get; set; }
    public bool MicUnmuteOnUnlock { get; set; }
    public int MicAfkMinutes { get; set; }
    public bool MicAllDevices { get; set; }
    public List<string> MicMutedApps { get; set; } = new(); // applis (nom du .exe) qui ne reçoivent plus le micro
    public Dictionary<string, int> MicAppVolumes { get; set; } = new(); // volume du micro par appli (absent = 100 %)
    public bool MicSoundFeedback { get; set; } = true;
    public bool OverlayEnabled { get; set; } = true;
    public bool OverlayOnlyMuted { get; set; } = true;
    public int OverlayPosition { get; set; } = 1;   // 0 HG, 1 HD, 2 BG, 3 BD, 4 haut centre

    // Dictée : celle de Windows (Win+H), rien ne tourne dans Trio
    public int DictationHotkey { get; set; } = (int)(Keys.Control | Keys.Alt | Keys.D);
    public bool DictationUnmute { get; set; } = true;

    // Outils
    public List<AudioProfile> Profiles { get; set; } = new() { new() { Name = "Jeu" }, new() { Name = "Appel" }, new() { Name = "Musique" } };
    public List<int> ProfileHotkeys { get; set; } = new() { (int)(Keys.Control | Keys.Alt | Keys.D1), (int)(Keys.Control | Keys.Alt | Keys.D2), (int)(Keys.Control | Keys.Alt | Keys.D3) };
    public int OutputHotkey { get; set; } = (int)(Keys.Control | Keys.Alt | Keys.O); // sortie audio suivante
    public int CaptureHotkey { get; set; } = (int)(Keys.Control | Keys.Alt | Keys.S); // capture d'écran
    public bool CheckUpdates { get; set; } = true;

    public static string DataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), AppInfo.Id);

    static string FilePath => Path.Combine(DataDir, "settings.json");

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath))
                return JsonSerializer.Deserialize(File.ReadAllText(FilePath), SettingsJson.Default.AppSettings) ?? new();
        }
        catch { }
        return new();
    }

    public void Save() => Debounce.Run("save-settings", 400, SaveNow);

    public void SaveNow()
    {
        try
        {
            Directory.CreateDirectory(DataDir);
            File.WriteAllText(FilePath, JsonSerializer.Serialize(this, SettingsJson.Default.AppSettings));
        }
        catch { }
    }
}

/// <summary>Profil audio : sortie, micro, volumes et micro coupé ou non, appliqués d'un coup.</summary>
public sealed class AudioProfile
{
    public string Name { get; set; } = "";
    public bool Saved { get; set; }
    public string? OutputId { get; set; }
    public string? OutputName { get; set; }
    public string? InputId { get; set; }
    public string? InputName { get; set; }
    public int Volume { get; set; } = 50;
    public bool MicMuted { get; set; }
    public Dictionary<string, int> AppVolumes { get; set; } = new(); // volume de chaque appli qui jouait du son
}

[JsonSourceGenerationOptions(WriteIndented = true)]
[JsonSerializable(typeof(AppSettings))]
partial class SettingsJson : JsonSerializerContext { }

static class Startup
{
    const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";

    public static bool Enabled
    {
        get
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.OpenSubKey(RunKey);
            return k?.GetValue(AppInfo.Id) != null;
        }
        set
        {
            using var k = Microsoft.Win32.Registry.CurrentUser.CreateSubKey(RunKey);
            if (value) k.SetValue(AppInfo.Id, $"\"{Environment.ProcessPath}\" --tray"); // au démarrage : sans ouvrir la fenêtre
            else k.DeleteValue(AppInfo.Id, false);
        }
    }
}
