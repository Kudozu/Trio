using System.Drawing.Drawing2D;

namespace Trio;

/// <summary>Pastille toujours visible (au-dessus des fenêtres, traversée par la souris) : micro coupé / dictée en cours.</summary>
sealed class MuteOverlay : Form
{
    readonly TrayApp app;
    readonly MicModule mic;
    string glyph = "", text = "";
    Color color;

    public MuteOverlay(TrayApp app, MicModule mic)
    {
        this.app = app;
        this.mic = mic;
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        // Pas de TopMost = true : WinForms appliquerait SetWindowPos sans NOACTIVATE et volerait le premier plan
        // (le panneau ouvert se fermait). WS_EX_TOPMOST dans CreateParams suffit.
        BackColor = Color.FromArgb(32, 32, 32);
        Opacity = 0.92;
        DoubleBuffered = true;
    }

    protected override bool ShowWithoutActivation => true;

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80 | 0x08000000 | 0x20 | 0x8; // TOOLWINDOW | NOACTIVATE | TRANSPARENT (clic traversant) | TOPMOST
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.ApplyWindowChrome(Handle);
    }

    public void Sync()
    {
        var s = app.Settings;
        if (!s.OverlayEnabled) { Hide(); return; }
        else if (mic.Muted) Set(Glyphs.MicOff, Color.FromArgb(255, 99, 97), "");
        else if (!s.OverlayOnlyMuted) Set(Glyphs.Mic, Color.FromArgb(108, 203, 95), "");
        else { Hide(); return; }
        if (!Visible) Show();
    }

    void Set(string g, Color c, string t)
    {
        glyph = g; color = c; text = t;
        float sc = DeviceDpi / 96f;
        int h = (int)(40 * sc);
        int w = t.Length == 0 ? h : h + TextRenderer.MeasureText(t, Theme.TextFont(13, sc)).Width + (int)(14 * sc);
        var wa = Screen.PrimaryScreen!.WorkingArea;
        int m = (int)(16 * sc);
        var p = app.Settings.OverlayPosition switch
        {
            0 => new Point(wa.Left + m, wa.Top + m),
            2 => new Point(wa.Left + m, wa.Bottom - h - m),
            3 => new Point(wa.Right - w - m, wa.Bottom - h - m),
            4 => new Point(wa.Left + (wa.Width - w) / 2, wa.Top + m),
            _ => new Point(wa.Right - w - m, wa.Top + m),
        };
        Bounds = new Rectangle(p, new Size(w, h));
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        float sc = DeviceDpi / 96f;
        int h = Height;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        Theme.DrawGlyph(e.Graphics, glyph, Theme.IconFont(18, sc), color, new Rectangle(0, 0, h, h));
        if (text.Length > 0)
            Theme.DrawLabel(e.Graphics, text, Theme.TextFont(13, sc), Color.White, new Rectangle(h - (int)(4 * sc), 0, Width - h, h));
    }
}
