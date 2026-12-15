using System.Drawing.Drawing2D;

namespace Trio;

/// <summary>
/// Nom et logo de l'appli : pour renommer, changer <see cref="Name"/> (et AssemblyName/Product dans Trio.csproj
/// pour le nom du .exe), puis régénérer l'icône : Trio.exe --make-icon trio.ico.
/// </summary>
static class AppInfo
{
    public const string Name = "Trio";

    /// <summary>Identifiant interne, à ne pas changer : dossier des réglages, démarrage auto, instance unique.</summary>
    public const string Id = "Trio";

    /// <summary>Couleur de la marque (milieu du dégradé du logo), lisible en clair comme en sombre.</summary>
    public static readonly Color Brand = Color.FromArgb(108, 92, 240);
    public static readonly Version Version = typeof(AppInfo).Assembly.GetName().Version ?? new(1, 0);
#if TEST_BUILD
    /// <summary>Version de test (compilée sur ce PC, pas encore publiée) : la mise à jour automatique ne la remplace pas.</summary>
    public static readonly bool IsTest = true;
#else
    public static readonly bool IsTest = false;
#endif
    public static string VersionText => Version.ToString(3) + (IsTest ? " (version de test)" : "");
    /// <summary>Dépôt GitHub (« propriétaire/nom ») où chercher les nouvelles versions ; vide : pas encore publié.</summary>
    public const string Repo = "Kudozu/Trio";

    /// <summary>
    /// Le logo : carré arrondi dégradé bleu → violet, trois points reliés (les trois outils réunis).
    /// Couleurs fixes, indépendantes du thème, pour que l'icône reste reconnaissable.
    /// </summary>
    public static void DrawLogo(Graphics g, RectangleF r)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float s = r.Width;
        using (var path = Round(r, s * 0.24f))
        using (var bg = new LinearGradientBrush(r, Color.FromArgb(37, 99, 235), Color.FromArgb(147, 51, 234), 45f))
            g.FillPath(bg, path);

        // Trois points en triangle, reliés par un anneau discret.
        float cx = r.X + s / 2, cy = r.Y + s * 0.53f, rad = s * 0.22f, dot = s * (s < 24 ? 0.24f : 0.19f);
        var pts = Enumerable.Range(0, 3).Select(i =>
        {
            double a = -Math.PI / 2 + i * 2 * Math.PI / 3;
            return new PointF(cx + rad * (float)Math.Cos(a), cy + rad * (float)Math.Sin(a));
        }).ToArray();
        if (s >= 24)
            using (var ring = new Pen(Color.FromArgb(150, 255, 255, 255), s * 0.045f))
                g.DrawPolygon(ring, pts);
        using var white = new SolidBrush(Color.White);
        foreach (var p in pts) g.FillEllipse(white, p.X - dot / 2, p.Y - dot / 2, dot, dot);
    }

    static GraphicsPath Round(RectangleF r, float rad)
    {
        var p = new GraphicsPath();
        float d = rad * 2;
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static Bitmap LogoBitmap(int size)
    {
        var b = new Bitmap(size, size);
        using var g = Graphics.FromImage(b);
        DrawLogo(g, new RectangleF(0, 0, size, size));
        return b;
    }

    /// <summary>Écrit un .ico multi-taille (PNG dans l'ICO, accepté depuis Windows Vista).</summary>
    public static void WriteIco(string path)
    {
        int[] sizes = { 16, 20, 24, 32, 40, 48, 64, 256 };
        var pngs = sizes.Select(sz =>
        {
            using var b = LogoBitmap(sz);
            using var ms = new MemoryStream();
            b.Save(ms, System.Drawing.Imaging.ImageFormat.Png);
            return ms.ToArray();
        }).ToArray();
        using var w = new BinaryWriter(File.Create(path));
        w.Write((short)0); w.Write((short)1); w.Write((short)sizes.Length);
        int offset = 6 + 16 * sizes.Length;
        for (int i = 0; i < sizes.Length; i++)
        {
            w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i])); w.Write((byte)(sizes[i] >= 256 ? 0 : sizes[i]));
            w.Write((byte)0); w.Write((byte)0); w.Write((short)1); w.Write((short)32);
            w.Write(pngs[i].Length); w.Write(offset);
            offset += pngs[i].Length;
        }
        foreach (var p in pngs) w.Write(p);
    }
}
