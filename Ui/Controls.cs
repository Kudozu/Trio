using System.Drawing.Drawing2D;

namespace Trio;

abstract class PaintedControl : Control
{
    protected PaintedControl()
    {
        SetStyle(ControlStyles.UserPaint | ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer |
                 ControlStyles.ResizeRedraw | ControlStyles.SupportsTransparentBackColor, true);
    }

    protected float Sc => DeviceDpi / 96f;
    protected int S(float v) => (int)MathF.Round(v * Sc);
}

/// <summary>Curseur style Windows 11, avec affichage optionnel du niveau sonore.</summary>
sealed class Slider : PaintedControl
{
    int value;
    float peak;
    bool dragging;

    public event Action<int>? ValueChanged;
    public bool Dim { get; set; }

    public Slider()
    {
        Cursor = Cursors.Hand;
        TabStop = true;
    }

    public int Value
    {
        get => value;
        set { value = Math.Clamp(value, 0, 100); if (value != this.value) { this.value = value; Invalidate(); } }
    }

    public float Peak
    {
        set { if (MathF.Abs(value - peak) > 0.01f) { peak = value; Invalidate(); } }
    }

    float Radius => Height * 0.32f;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float r = Radius, left = r, right = Width - r, cy = Height / 2f, th = S(4);
        float x = left + (right - left) * value / 100f;

        Theme.FillRound(g, Theme.Track, new RectangleF(left, cy - th / 2, right - left, th), th / 2);
        var fill = Dim ? Theme.SubText : Theme.Accent;
        if (peak > 0)
            Theme.FillRound(g, Color.FromArgb(110, fill), new RectangleF(left, cy - th / 2, (x - left) * Math.Min(1, peak), th), th / 2);
        if (x > left)
            Theme.FillRound(g, peak > 0 ? Color.FromArgb(150, fill) : fill, new RectangleF(left, cy - th / 2, x - left, th), th / 2);
        if (peak > 0)
            Theme.FillRound(g, fill, new RectangleF(left, cy - th / 2, (x - left) * Math.Min(1, peak), th), th / 2);

        using (var b = new SolidBrush(Theme.Dark ? Color.FromArgb(69, 69, 69) : Color.White))
            g.FillEllipse(b, x - r, cy - r, r * 2, r * 2);
        using (var p = new Pen(Theme.Border))
            g.DrawEllipse(p, x - r, cy - r, r * 2, r * 2);
        float ir = r * (dragging ? 0.45f : 0.55f);
        using (var b = new SolidBrush(fill))
            g.FillEllipse(b, x - ir, cy - ir, ir * 2, ir * 2);
    }

    void SetFromX(int x)
    {
        float r = Radius;
        int v = (int)MathF.Round((x - r) / (Width - 2 * r) * 100);
        Commit(v);
    }

    void Commit(int v)
    {
        v = Math.Clamp(v, 0, 100);
        if (v == value) return;
        Value = v;
        ValueChanged?.Invoke(v);
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left) return;
        dragging = true;
        Capture = true;
        SetFromX(e.X);
        Invalidate();
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        if (dragging) SetFromX(e.X);
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        dragging = false;
        Capture = false;
        Invalidate();
    }

    protected override void OnMouseWheel(MouseEventArgs e) => Commit(value + Math.Sign(e.Delta) * 2);

    protected override bool IsInputKey(Keys k) => k is Keys.Left or Keys.Right or Keys.Up or Keys.Down || base.IsInputKey(k);

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode is Keys.Right or Keys.Up) Commit(value + 1);
        else if (e.KeyCode is Keys.Left or Keys.Down) Commit(value - 1);
    }
}

/// <summary>Bouton à icône (et texte optionnel).</summary>
sealed class GlyphButton : PaintedControl
{
    bool hover, pressed;
    string glyph = "";
    Color? glyphColor;
    bool isChecked;

    public float GlyphPx { get; set; } = 16;
    public float TextPx { get; set; } = 14;
    public bool Filled { get; set; }   // fond carte visible même sans survol

    public GlyphButton(string glyph, string? text = null)
    {
        this.glyph = glyph;
        Text = text ?? "";
        Cursor = Cursors.Hand;
    }

    public string Glyph { get => glyph; set { if (glyph != value) { glyph = value; Invalidate(); } } }
    public Color? GlyphColor { get => glyphColor; set { glyphColor = value; Invalidate(); } }
    public bool Checked { get => isChecked; set { if (isChecked != value) { isChecked = value; Invalidate(); } } }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var rect = new RectangleF(0, 0, Width - 1, Height - 1);
        Color bg = isChecked ? Theme.Accent : pressed ? Theme.Pressed : hover ? Theme.Hover : Filled ? Theme.Card : BackColor;
        if (bg != BackColor) Theme.FillRound(g, bg, rect, S(4));
        if (Filled && !isChecked)
            using (var p = new Pen(Theme.Border)) using (var path = Theme.RoundRect(rect, S(4))) g.DrawPath(p, path);

        Color fg = isChecked ? Theme.AccentText : Enabled ? (glyphColor ?? Theme.Text) : Theme.SubText;
        if (string.IsNullOrEmpty(Text))
        {
            Theme.DrawGlyph(g, glyph, Theme.IconFont(GlyphPx, Sc), fg, ClientRectangle);
        }
        else
        {
            int pad = S(10), gw = string.IsNullOrEmpty(glyph) ? 0 : S(GlyphPx + 8);
            if (gw > 0) Theme.DrawGlyph(g, glyph, Theme.IconFont(GlyphPx, Sc), fg, new Rectangle(pad, 0, S(GlyphPx), Height));
            Theme.DrawLabel(g, Text, Theme.TextFont(TextPx, Sc), isChecked ? Theme.AccentText : Theme.Text,
                new Rectangle(pad + gw, 0, Width - pad * 2 - gw, Height));
        }
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; pressed = false; Invalidate(); }
    protected override void OnMouseDown(MouseEventArgs e) { pressed = true; Invalidate(); base.OnMouseDown(e); }
    protected override void OnMouseUp(MouseEventArgs e) { pressed = false; Invalidate(); base.OnMouseUp(e); }
}

/// <summary>Texte simple peint (pas de fond gris des Label WinForms).</summary>
sealed class TextLabel : PaintedControl
{
    public float Px { get; set; } = 14;
    public bool Bold { get; set; }
    public bool Sub { get; set; }
    public Color? Color { get; set; }
    public bool AlignRight { get; set; }
    public bool Wrap { get; set; }

    public TextLabel(string text = "") { Text = text; }

    protected override void OnTextChanged(EventArgs e) { base.OnTextChanged(e); Invalidate(); }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        var color = Color ?? (Sub ? Theme.SubText : Theme.Text);
        if (Wrap) TextRenderer.DrawText(e.Graphics, Text, Theme.TextFont(Px, Sc, Bold), ClientRectangle, color, TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        else Theme.DrawLabel(e.Graphics, Text, Theme.TextFont(Px, Sc, Bold), color, ClientRectangle, AlignRight);
    }
}

/// <summary>Panneau "carte" arrondi.</summary>
class Card : PaintedControl
{
    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(Parent?.BackColor ?? Theme.Back);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0, 0, Width - 1, Height - 1);
        Theme.FillRound(g, Theme.Card, r, S(6));
        using var p = new Pen(Theme.Border);
        using var path = Theme.RoundRect(r, S(6));
        g.DrawPath(p, path);
    }
}
