using Windows.Media.Control;

namespace Trio;

/// <summary>Lecteur en cours (Spotify, navigateur, etc.) via les contrôles média de Windows.</summary>
sealed class MediaService
{
    readonly SynchronizationContext ui;
    GlobalSystemMediaTransportControlsSessionManager? manager;
    GlobalSystemMediaTransportControlsSession? session;
    Windows.Storage.Streams.IRandomAccessStreamReference? thumbRef;

    public string Title { get; private set; } = "";
    public string Artist { get; private set; } = "";
    public bool Playing { get; private set; }
    public bool HasSession => session != null; // dès qu'une page ou une appli a un lecteur, même en pause

    /// <summary>Une autre lecture en cours (autre onglet, autre appli) : chaque page qui fait du son a la sienne.</summary>
    public sealed record Track(GlobalSystemMediaTransportControlsSession Session, string Title, string AppName, bool Playing);
    public List<Track> Others { get; private set; } = new();
    GlobalSystemMediaTransportControlsSession? chosen; // lecture choisie dans la liste (sinon : celle qui joue)
    readonly List<GlobalSystemMediaTransportControlsSession> watched = new();
    public Bitmap? Thumbnail { get; private set; }
    public string AppName { get; private set; } = "";
    public Bitmap? AppIcon { get; private set; }
    public event Action? Changed;

    public MediaService(SynchronizationContext ui)
    {
        this.ui = ui;
        _ = InitAsync();
    }

    async Task InitAsync()
    {
        try
        {
            manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            manager.CurrentSessionChanged += (_, _) => Post(Hook);
            manager.SessionsChanged += (_, _) => Post(Hook); // un onglet commence ou arrête d'avoir un lecteur
            Hook();
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
    }

    void Post(Action a) => ui.Post(_ => Debounce.Run("media", 100, a), null);

    /// <summary>Suit toutes les lectures ; affiche celle choisie, sinon celle qui joue, sinon celle de Windows.</summary>
    void Hook()
    {
        foreach (var s in watched) { s.MediaPropertiesChanged -= OnProps; s.PlaybackInfoChanged -= OnPlayback; }
        watched.Clear();
        List<GlobalSystemMediaTransportControlsSession> all;
        try { all = manager?.GetSessions().ToList() ?? new(); } catch { all = new(); }
        foreach (var s in all) { s.MediaPropertiesChanged += OnProps; s.PlaybackInfoChanged += OnPlayback; watched.Add(s); }
        if (chosen != null && !all.Contains(chosen)) chosen = null;
        static bool IsPlaying(GlobalSystemMediaTransportControlsSession s) { try { return s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing; } catch { return false; } }
        GlobalSystemMediaTransportControlsSession? current = null;
        try { current = manager?.GetCurrentSession(); } catch { }
        session = chosen
            ?? (current != null && all.Contains(current) && IsPlaying(current) ? current : null)
            ?? all.FirstOrDefault(IsPlaying) ?? (current != null && all.Contains(current) ? current : null) ?? all.FirstOrDefault();
        _ = RefreshAsync(all);
    }

    /// <summary>Affiche cette lecture à la place de la principale (lecteur et bouton de la barre).</summary>
    public void Choose(Track t) { chosen = t.Session; Hook(); }

    public static async void Toggle(Track t) { try { await t.Session.TryTogglePlayPauseAsync(); } catch { } }

    void OnProps(GlobalSystemMediaTransportControlsSession s, MediaPropertiesChangedEventArgs e) => Post(Hook);
    void OnPlayback(GlobalSystemMediaTransportControlsSession s, PlaybackInfoChangedEventArgs e) => Post(Hook); // une autre page démarre : elle passe devant

    async Task RefreshAsync(List<GlobalSystemMediaTransportControlsSession> all)
    {
        var others = new List<Track>();
        foreach (var s in all)
        {
            if (ReferenceEquals(s, session)) continue;
            try
            {
                var op = await s.TryGetMediaPropertiesAsync();
                string app = ResolveAppName(s.SourceAppUserModelId);
                others.Add(new(s, string.IsNullOrWhiteSpace(op?.Title) ? "Page sans titre" : op.Title, app, s.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing));
            }
            catch { }
        }
        Others = others;
        try
        {
            if (session == null) { Title = Artist = ""; Thumbnail = null; thumbRef = null; }
            else
            {
                var p = await session.TryGetMediaPropertiesAsync();
                string title = string.IsNullOrWhiteSpace(p?.Title) ? "Page sans titre" : p.Title, artist = p?.Artist ?? "";
                if (title != Title || artist != Artist) { elapsed = TimeSpan.Zero; playingSince = null; } // nouveau morceau
                Title = title;
                Artist = artist;
                AppName = ResolveAppName(session.SourceAppUserModelId);
                AppIcon = ResolveAppIcon(session.SourceAppUserModelId, AppName);
                Playing = session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
                if (Playing && playingSince == null) playingSince = DateTime.UtcNow;
                if (!Playing && playingSince is { } since) { elapsed += DateTime.UtcNow - since; playingSince = null; }
                if (!ReferenceEquals(thumbRef, p?.Thumbnail))
                {
                    thumbRef = p?.Thumbnail;
                    Thumbnail?.Dispose();
                    Thumbnail = await LoadThumbAsync(thumbRef);
                }
            }
        }
        catch (Exception ex) { Debug.WriteLine(ex); }
        Changed?.Invoke();
    }

    static async Task<Bitmap?> LoadThumbAsync(Windows.Storage.Streams.IRandomAccessStreamReference? r)
    {
        if (r == null) return null;
        try
        {
            using var s = await r.OpenReadAsync();
            using var ms = new MemoryStream();
            await s.AsStreamForRead().CopyToAsync(ms);
            ms.Position = 0;
            using var img = Image.FromStream(ms);
            return new Bitmap(img, 64, 64); // petite copie : pas besoin de garder l'image pleine taille en mémoire
        }
        catch { return null; }
    }

    // Temps écoulé compté par Trio, pour les lecteurs qui ne donnent pas leur position à Windows (Firefox…).
    TimeSpan elapsed;
    DateTime? playingSince;

    /// <summary>Temps écoulé depuis le début du morceau, pauses déduites (compté depuis que Trio voit le morceau).</summary>
    public TimeSpan Elapsed => elapsed + (playingSince is { } s ? DateTime.UtcNow - s : TimeSpan.Zero);

    /// <summary>Position et durée de la piste (estimée entre deux mises à jour du lecteur).</summary>
    public (TimeSpan Position, TimeSpan Duration)? Timeline
    {
        get
        {
            try
            {
                var t = session?.GetTimelineProperties();
                if (t == null || t.EndTime <= TimeSpan.Zero) return null;
                var pos = t.Position;
                if (Playing) pos += DateTimeOffset.Now - t.LastUpdatedTime;
                return (pos < t.EndTime ? pos : t.EndTime, t.EndTime);
            }
            catch { return null; }
        }
    }

    /// <summary>Icône de l'appli qui joue : son exe en cours d'exécution (cache partagé avec le mélangeur).</summary>
    static Bitmap? ResolveAppIcon(string aumid, string name)
    {
        var exe = Path.GetFileNameWithoutExtension(aumid.Split('!')[0]);
        foreach (var n in new[] { exe, name, name.Split(' ')[0] })
        {
            if (n.Length == 0) continue;
            foreach (var p in Process.GetProcessesByName(n))
            {
                using (p) if (ProcInfo.Get((uint)p.Id).path is string path) return ProcInfo.Icon(path);
            }
        }
        return null;
    }

    static string ResolveAppName(string aumid)
    {
        try { return Windows.ApplicationModel.AppInfo.GetFromAppUserModelId(aumid).DisplayInfo.DisplayName; } catch { }
        if (StartMenuNames().TryGetValue(aumid, out var start)) return start; // ex. Firefox : identifiant haché

        var n = Path.GetFileNameWithoutExtension(aumid.Split('!')[0]);
        if (n.Contains('.')) n = n.Split('.')[^1];
        return n.Length > 0 && !n.All(char.IsAsciiHexDigit) ? char.ToUpper(n[0]) + n[1..] : "Lecteur";
    }

    static Dictionary<string, string>? startMenu;

    /// <summary>Identifiant d'appli → nom affiché, depuis la liste des applis du menu Démarrer (lue une fois).</summary>
    static Dictionary<string, string> StartMenuNames()
    {
        if (startMenu != null) return startMenu;
        startMenu = new(StringComparer.OrdinalIgnoreCase);
        try
        {
            dynamic shell = Activator.CreateInstance(Type.GetTypeFromProgID("Shell.Application")!)!;
            foreach (dynamic item in shell.NameSpace("shell:AppsFolder").Items())
                startMenu.TryAdd((string)item.Path, (string)item.Name);
        }
        catch { }
        return startMenu;
    }

    public async void PlayPause() { try { if (session != null) await session.TryTogglePlayPauseAsync(); } catch { } }
    public async void Next() { try { if (session != null) await session.TrySkipNextAsync(); } catch { } }
    public async void Previous() { try { if (session != null) await session.TrySkipPreviousAsync(); } catch { } }
}
