using System.Drawing.Drawing2D;
using System.Drawing.Text;
using Microsoft.Win32;

namespace Trio;

static class Glyphs
{
    public const string Volume0 = "", Volume1 = "", Volume2 = "", Volume3 = "", Mute = "";
    public const string Mic = "", MicOff = "";
    public const string Play = "", Pause = "", Next = "", Prev = "";
    public const string PlaySolid = "\uF5B0", PauseSolid = "\uF8AE", Dictate = "\uE77F", Capture = "\uE722"; // lecture/pause pleins, presse-papiers, appareil photo
    public const string Settings = "", Refresh = "", More = "", Chevron = "", Close = "";
    public const string Bluetooth = "", Headphones = "", Mouse = "", Keyboard = "",
        Gamepad = "", Phone = "", Speaker = "", Device = "", Pin = "", Pinned = "";
    public const string Widget = "", Copy = "", Record = "", Stop = "", Document = "", Check = "";
    public const string Music = "", SystemSounds = "";
}

static class Theme
{
    public static bool Dark { get; private set; }
    public static bool TaskbarDark { get; private set; }
    public static Color Back, Card, Hover, Pressed, Text, SubText, Accent, AccentText, Track, Border, Danger, Ok, Warn;

    public static readonly string IconFamily;
    public static readonly string TextFamily;

    public static event Action? Changed;

    /// <summary>0 = suivre Windows, 1 = clair, 2 = sombre (panneaux seulement : la barre des tâches reste à Windows).</summary>
    public static int Mode { get; private set; }

    public static void SetMode(int mode)
    {
        Mode = mode;
        Load();
        Changed?.Invoke();
    }

    static readonly Dictionary<(string, float, FontStyle), Font> fonts = new();

    static Theme()
    {
        IconFamily = FontExists("Segoe Fluent Icons") ? "Segoe Fluent Icons" : "Segoe MDL2 Assets";
        TextFamily = FontExists("Segoe UI Variable Text") ? "Segoe UI Variable Text" : "Segoe UI";
        Load();
        SystemEvents.UserPreferenceChanged += (_, e) =>
        {
            if (e.Category is UserPreferenceCategory.General or UserPreferenceCategory.Color or UserPreferenceCategory.VisualStyle)
            {
                Load();
                Changed?.Invoke();
            }
        };
    }

    static bool FontExists(string name)
    {
        try { using var f = new FontFamily(name); return true; } catch { return false; }
    }

    public static void Load()
    {
        using (var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize"))
        {
            Dark = Mode == 0 ? (k?.GetValue("AppsUseLightTheme") as int? ?? 1) == 0 : Mode == 2;
            TaskbarDark = (k?.GetValue("SystemUsesLightTheme") as int? ?? 0) == 0;
        }

        // Couleur d'accent réelle de Windows (la valeur du registre DWM peut être périmée).
        // En sombre, la nuance foncée : un accent gris donne des commandes noires, comme les applis d'origine.
        Color accent = Color.FromArgb(0, 120, 212);
        try
        {
            var a = new Windows.UI.ViewManagement.UISettings().GetColorValue(Dark ? Windows.UI.ViewManagement.UIColorType.AccentDark3 : Windows.UI.ViewManagement.UIColorType.Accent);
            accent = Color.FromArgb(a.R, a.G, a.B);
        }
        catch { }
        Accent = accent;
        AccentText = (accent.R * 0.299 + accent.G * 0.587 + accent.B * 0.114) > 150 ? Color.Black : Color.White;

        if (Dark)
        {
            Back = Color.FromArgb(26, 26, 31);
            Card = Color.FromArgb(36, 36, 43);
            Hover = Color.FromArgb(46, 46, 54);
            Pressed = Color.FromArgb(52, 52, 60);
            Text = Color.FromArgb(255, 255, 255);
            SubText = Color.FromArgb(150, 150, 160);
            Track = Color.FromArgb(56, 56, 66);
            Border = Color.FromArgb(52, 52, 60);
            Danger = Color.FromArgb(255, 99, 97);
            Ok = Color.FromArgb(16, 185, 129);
            Warn = Color.FromArgb(252, 225, 0);
        }
        else
        {
            Back = Color.FromArgb(243, 243, 243);
            Card = Color.FromArgb(255, 255, 255);
            Hover = Color.FromArgb(234, 234, 234);
            Pressed = Color.FromArgb(224, 224, 224);
            Text = Color.FromArgb(27, 27, 27);
            SubText = Color.FromArgb(96, 96, 96);
            Track = Color.FromArgb(190, 190, 190);
            Border = Color.FromArgb(224, 224, 224);
            Danger = Color.FromArgb(196, 43, 28);
            Ok = Color.FromArgb(15, 123, 15);
            Warn = Color.FromArgb(157, 93, 0);
        }
    }

    public static Font TextFont(float px, float scale, bool bold = false) =>
        Get(TextFamily, px * scale, bold ? FontStyle.Bold : FontStyle.Regular);

    public static Font IconFont(float px, float scale) => Get(IconFamily, px * scale, FontStyle.Regular);

    static Font Get(string family, float px, FontStyle style)
    {
        px = MathF.Round(px * 2) / 2;
        var key = (family, px, style);
        if (!fonts.TryGetValue(key, out var f))
        {
            f = new Font(family, px, style, GraphicsUnit.Pixel);
            fonts[key] = f;
        }
        return f;
    }

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = radius * 2;
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }

    public static void FillRound(Graphics g, Color c, RectangleF r, float radius)
    {
        using var b = new SolidBrush(c);
        using var p = RoundRect(r, radius);
        g.FillPath(b, p);
    }

    public static void DrawGlyph(Graphics g, string glyph, Font font, Color color, Rectangle r)
    {
        TextRenderer.DrawText(g, glyph, font, r, color,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);
    }

    public static void DrawLabel(Graphics g, string text, Font font, Color color, Rectangle r, bool right = false, bool center = false)
    {
        var flags = TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding | TextFormatFlags.SingleLine | TextFormatFlags.NoPrefix;
        if (right) flags |= TextFormatFlags.Right;
        if (center) flags |= TextFormatFlags.HorizontalCenter;
        TextRenderer.DrawText(g, text, font, r, color, flags);
    }

    public static Color BatteryColor(int pct, int threshold) =>
        pct <= threshold ? Danger : pct <= threshold + 20 ? Warn : Ok;

    /// <summary>Pile dessinée (contour + remplissage proportionnel), comme une jauge.</summary>
    public static void DrawBattery(Graphics g, RectangleF r, int? pct, Color fill, float scale)
    {
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float nub = 3 * scale, rad = 3 * scale;
        var body = new RectangleF(r.X, r.Y, r.Width - nub, r.Height);
        using (var p = new Pen(SubText, 1.5f * scale))
        using (var path = RoundRect(body, rad))
            g.DrawPath(p, path);
        FillRound(g, SubText, new RectangleF(body.Right + scale, r.Y + r.Height * 0.3f, nub - scale, r.Height * 0.4f), scale);
        if (pct is int v && v > 0)
        {
            float pad = 3 * scale;
            FillRound(g, fill, new RectangleF(body.X + pad, body.Y + pad, (body.Width - pad * 2) * Math.Min(100, v) / 100f, body.Height - pad * 2), rad / 2);
        }
    }

    public static string BatteryGlyph(int pct) => char.ConvertFromUtf32(0xEBA0 + Math.Clamp((pct + 5) / 10, 0, 10));
}

/// <summary>Menus contextuels aux couleurs du thème.</summary>
static class Menus
{
    sealed class Colors : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.Card;
        public override Color ImageMarginGradientBegin => Theme.Card;
        public override Color ImageMarginGradientMiddle => Theme.Card;
        public override Color ImageMarginGradientEnd => Theme.Card;
        public override Color MenuBorder => Theme.Border;
        public override Color MenuItemBorder => Theme.Hover;
        public override Color MenuItemSelected => Theme.Hover;
        public override Color MenuItemSelectedGradientBegin => Theme.Hover;
        public override Color MenuItemSelectedGradientEnd => Theme.Hover;
        public override Color SeparatorDark => Theme.Border;
        public override Color SeparatorLight => Theme.Border;
        public override Color CheckBackground => Theme.Hover;
        public override Color CheckSelectedBackground => Theme.Hover;
        public override Color CheckPressedBackground => Theme.Hover;
    }

    sealed class Renderer : ToolStripProfessionalRenderer
    {
        public Renderer() : base(new Colors()) { RoundedEdges = true; }

        protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
        {
            e.TextColor = e.Item.Enabled ? Theme.Text : Theme.SubText;
            base.OnRenderItemText(e);
        }

        protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
        {
            var r = e.ImageRectangle;
            var f = Theme.IconFont(12, e.Item.Owner?.DeviceDpi / 96f ?? 1);
            Theme.DrawGlyph(e.Graphics, Glyphs.Check, f, Theme.Accent, r);
        }

        protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
        {
            e.ArrowColor = Theme.Text;
            base.OnRenderArrow(e);
        }
    }

    public static ContextMenuStrip Create()
    {
        var m = new ContextMenuStrip { Renderer = new Renderer(), ShowImageMargin = true, ShowCheckMargin = false };
        m.Opening += (_, _) => { m.Renderer = new Renderer(); m.BackColor = Theme.Card; m.ForeColor = Theme.Text; };
        return m;
    }

    public static ToolStripMenuItem Item(string text, Action onClick, bool isChecked = false, bool bold = false)
    {
        var it = new ToolStripMenuItem(text) { Checked = isChecked, ForeColor = Theme.Text };
        if (bold) it.Font = new Font(it.Font, FontStyle.Bold);
        it.Click += (_, _) => onClick();
        return it;
    }
}
