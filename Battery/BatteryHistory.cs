namespace Trio;

/// <summary>
/// Historique des niveaux de batterie (7 jours) : un point quand le niveau change, ou toutes les 30 min au plus.
/// Sert au petit graphique et à l'autonomie estimée. Fichier texte simple : « appareil, minute, % » par ligne.
/// </summary>
sealed class BatteryHistory
{
    public readonly record struct Sample(long Minute, int Percent);

    readonly Dictionary<string, List<Sample>> data = new();
    static string FilePath => Path.Combine(AppSettings.DataDir, "battery-history.txt");
    static long Now => DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60;

    public BatteryHistory()
    {
        try
        {
            if (!File.Exists(FilePath)) return;
            foreach (var line in File.ReadLines(FilePath))
            {
                var p = line.Split('\t');
                if (p.Length == 3 && long.TryParse(p[1], out long m) && int.TryParse(p[2], out int v)) List(p[0]).Add(new(m, v));
            }
        }
        catch { }
    }

    List<Sample> List(string id) => data.TryGetValue(id, out var l) ? l : data[id] = new();

    public void Add(string id, int percent)
    {
        var l = List(id);
        long now = Now;
        if (l.Count > 0 && l[^1].Percent == percent && now - l[^1].Minute < 30) return;
        l.Add(new(now, percent));
        l.RemoveAll(s => now - s.Minute > 7 * 24 * 60);
        Debounce.Run("battery-history", 2000, Save);
    }

    void Save()
    {
        try
        {
            Directory.CreateDirectory(AppSettings.DataDir);
            File.WriteAllLines(FilePath, data.SelectMany(kv => kv.Value.Select(s => $"{kv.Key}\t{s.Minute}\t{s.Percent}")));
        }
        catch { }
    }

    /// <summary>Points des dernières <paramref name="hours"/> heures.</summary>
    public List<Sample> Recent(string id, int hours = 48)
    {
        long from = Now - hours * 60;
        return data.TryGetValue(id, out var l) ? l.Where(s => s.Minute >= from).ToList() : new();
    }

    /// <summary>Heures restantes, d'après la décharge depuis la dernière recharge (null : pas assez de recul).</summary>
    public double? HoursLeft(string id) => HoursLeft(data.TryGetValue(id, out var l) ? l : new(), Now);

    public static double? HoursLeft(List<Sample> l, long now)
    {
        if (l.Count < 2) return null;
        int i = l.Count - 1;
        while (i > 0 && l[i - 1].Percent >= l[i].Percent) i--; // début de la décharge en cours (après la dernière hausse)
        var first = l[i];
        var last = l[^1];
        int drop = first.Percent - last.Percent;
        double hours = (now - first.Minute) / 60.0;
        if (drop < 3 || hours < 0.5) return null; // trop peu pour estimer
        return last.Percent / (drop / hours);
    }

    public static string Format(double h) =>
        h >= 48 ? $"~{Math.Round(h / 24)} j restants" : h >= 1 ? $"~{Math.Round(h)} h restantes" : $"~{Math.Max(1, Math.Round(h * 60))} min restantes";
}
