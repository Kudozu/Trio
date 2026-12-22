using System.Drawing.Drawing2D;

namespace Trio;

/// <summary>Panneau à onglets : en-tête (icône, titre, sous-titre), barre d'onglets, contenu en cartes défilant.</summary>
abstract class TabbedFlyout : Flyout
{
    readonly GlyphTile tile;
    readonly TextLabel title = new() { Px = 17, Bold = true };
    protected readonly TextLabel Subtitle = new() { Px = 12, Sub = true };
    readonly GlyphButton close = new(Glyphs.Close) { GlyphPx = 12 };
    readonly List<GlyphButton> headerButtons = new();
    readonly TabStrip tabs;
    readonly Panel content = new() { AutoScroll = true };
    protected TrayApp App => TrayApp.Instance;
    protected int Tab => tabs.Index;

    protected TabbedFlyout(string glyph, Color? glyphColor, string titleText, string[] tabNames)
    {
        tile = new GlyphTile(glyph) { GlyphColor = glyphColor };
        title.Text = titleText;
        tabs = new TabStrip(tabNames);
        foreach (var c in new Control[] { tile, title, Subtitle, close, tabs, content }) Add(this, c);
        tabs.Selected += _ => Rebuild(resetScroll: true);
        close.Click += (_, _) => Hide();
        content.HandleCreated += (_, _) => Native.SetWindowTheme(content.Handle, Theme.Dark ? "DarkMode_Explorer" : "Explorer", null);
    }

    protected GlyphButton HeaderButton(string glyph, Action onClick)
    {
        var b = new GlyphButton(glyph) { GlyphPx = 15 };
        b.Click += (_, _) => onClick();
        headerButtons.Add(b);
        Add(this, b);
        return b;
    }

    public void ShowTab(int i)
    {
        tabs.Index = Math.Clamp(i, 0, tabs.Count - 1);
        if (Visible) Rebuild(resetScroll: true);
        if (!Visible || Host != null) ShowFlyout();
    }

    protected override void OnHidden() => ClearContent(); // rien ne reste en mémoire panneau fermé

    /// <summary>Remplit l'onglet avec des contrôles empilés verticalement (hauteur déjà fixée).</summary>
    protected abstract void BuildTab(int tab, List<Control> rows);

    protected int RowWidth => content.Width - SystemInformation.VerticalScrollBarWidth - S(4);

    protected void Rebuild(bool resetScroll = false)
    {
        if (!IsHandleCreated) return;
        var scroll = content.AutoScrollPosition;
        content.SuspendLayout();
        ClearContent();
        content.AutoScrollPosition = Point.Empty; // sinon les lignes se posent sous l'ancien défilement : vide en haut
        var rows = new List<Control>();
        BuildTab(Tab, rows);
        int y = 0, gap = S(10), w = RowWidth;
        foreach (var r in rows)
        {
            r.BackColor = Theme.Back;
            content.Controls.Add(r);
            r.SetBounds(0, y, w, r.Height);
            y += r.Height + gap;
        }
        content.ResumeLayout();
        content.AutoScrollPosition = resetScroll ? Point.Empty : new Point(-scroll.X, -scroll.Y);
    }

    void ClearContent()
    {
        while (content.Controls.Count > 0)
        {
            var c = content.Controls[0];
            content.Controls.RemoveAt(0);
            c.Dispose();
        }
    }

    protected override void Relayout()
    {
        int w = Host != null && !EmbedSize.IsEmpty ? EmbedSize.Width : S(420), h = Host != null && !EmbedSize.IsEmpty ? EmbedSize.Height : S(640), p = Pad;
        tile.SetBounds(p, p, S(40), S(40));
        close.SetBounds(w - p - S(32), p + S(4), S(32), S(32));
        close.Visible = Host == null; // dans la fenêtre Trio, on ferme la fenêtre
        int bx = Host == null ? close.Left - S(4) : w - p;
        foreach (var b in headerButtons) { bx -= S(32); b.SetBounds(bx, p + S(4), S(32), S(32)); bx -= S(4); }
        title.SetBounds(p + S(52), p, bx - p - S(56), S(24));
        Subtitle.SetBounds(p + S(52), p + S(23), bx - p - S(56), S(18));
        tabs.SetBounds(p, p + S(56), w - p * 2, S(40));
        int top = tabs.Bottom + S(14);
        content.SetBounds(p, top, w - p * 2 + S(6), h - top - S(10));
        ClientSize = new Size(w, h);
        Rebuild(resetScroll: !Visible);
    }

    // ---------- Fabriques de lignes ----------

    protected TextLabel Section(string text) => new(text.ToUpperInvariant()) { Px = 12, Bold = true, Height = S(24) };

    protected RowCard Row(string title, string? desc = null, Control? right = null) =>
        new(title, desc, right) { Height = S(desc == null ? 54 : 72) };

    protected RowCard ToggleRow(string title, string? desc, bool value, Action<bool> set)
    {
        var t = new Toggle(value) { Size = new Size(S(46), S(26)) };
        t.Toggled += v => { set(v); App.Settings.Save(); };
        return Row(title, desc, t);
    }

    protected RowCard ChoiceRow(string title, string? desc, string[] items, int index, Action<int> set)
    {
        var c = new ChoiceButton(items, index) { Size = new Size(S(170), S(32)) };
        c.Changed += i => { set(i); App.Settings.Save(); };
        return Row(title, desc, c);
    }

    protected RowCard StepperRow(string title, string? desc, int min, int max, int step, int value, string unit, Action<int> set)
    {
        var s = new Stepper(min, max, step, value, unit) { Size = new Size(S(120), S(32)) };
        s.Changed += v => { set(v); App.Settings.Save(); };
        return Row(title, desc, s);
    }

    protected RowCard HotkeyRow(string title, string? desc, int value, Action<int> set)
    {
        var h = new HotkeyBox(value) { Size = new Size(S(160), S(32)) };
        h.Changed += v => { set(v); App.Settings.Save(); };
        return Row(title, desc, h);
    }

    protected RowCard ButtonRow(string title, string? desc, string button, Action onClick)
    {
        var b = TextButton(button, onClick);
        return Row(title, desc, b);
    }

    protected GlyphButton TextButton(string text, Action onClick, string glyph = "")
    {
        var b = new GlyphButton(glyph, text) { Filled = true, TextPx = 13, GlyphPx = 14 };
        int tw = TextRenderer.MeasureText(text, Theme.TextFont(13, Sc)).Width;
        b.Size = new Size(tw + S(glyph.Length > 0 ? 50 : 24), S(34));
        b.Click += (_, _) => onClick();
        return b;
    }

    /// <summary>Choix de l'écran d'un bouton de la barre des tâches (chaque bouton a le sien).</summary>
    protected RowCard ScreenRow(string title, string? desc, string kind) =>
        ChoiceRow(title, desc, Taskbars.Choices(Taskbars.All().Count), Taskbars.IndexOf(App.Taskbar.Screens(kind), Taskbars.All().Count),
            i => App.Taskbar.SetScreens(kind, Taskbars.ValueOf(i, Taskbars.All().Count))); // autant de choix que de barres détectées

    /// <summary>Bas de chaque onglet Réglages : le reste est dans la page Paramètres de l'appli.</summary>
    protected void GeneralRows(List<Control> rows)
    {
        rows.Add(Section("Général"));
        rows.Add(ButtonRow("Paramètres de l'appli", "Thème, démarrage, boutons de la barre sur chaque écran, raccourcis, mises à jour.", "Ouvrir", () => { if (Host is MainWindow w) w.Select(4); else App.SettingsPage.ShowTab(0); }));
    }
}

/// <summary>Icône carrée arrondie de l'en-tête.</summary>
sealed class GlyphTile : PaintedControl
{
    readonly string glyph;
    public Color? GlyphColor { get; set; }
    public GlyphTile(string glyph) => this.glyph = glyph;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0, 0, Width - 1, Height - 1);
        Theme.FillRound(g, Theme.Card, r, S(8));
        using (var p = new Pen(Theme.Border)) using (var path = Theme.RoundRect(r, S(8))) g.DrawPath(p, path);
        Theme.DrawGlyph(g, glyph, Theme.IconFont(18, Sc), GlyphColor ?? Theme.Text, ClientRectangle);
    }
}

/// <summary>Barre d'onglets en pastilles.</summary>
sealed class TabStrip : PaintedControl
{
    readonly string[] tabs;
    int index, hover = -1;
    public event Action<int>? Selected;

    public TabStrip(string[] tabs) { this.tabs = tabs; Cursor = Cursors.Hand; }
    public int Count => tabs.Length;
    public int Index { get => index; set { index = value; Invalidate(); } }

    RectangleF TabRect(int i)
    {
        float pad = S(4), w = (Width - pad * 2) / tabs.Length;
        return new RectangleF(pad + i * w, pad, w, Height - pad * 2);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var bg = new RectangleF(0, 0, Width - 1, Height - 1);
        Theme.FillRound(g, Theme.Card, bg, S(8));
        using (var p = new Pen(Theme.Border)) using (var path = Theme.RoundRect(bg, S(8))) g.DrawPath(p, path);
        for (int i = 0; i < tabs.Length; i++)
        {
            var r = TabRect(i);
            if (i == index)
            {
                Theme.FillRound(g, Theme.Back, r, S(6));
                using var p = new Pen(Color.FromArgb(150, Theme.Text));
                using var path = Theme.RoundRect(r, S(6));
                g.DrawPath(p, path);
            }
            else if (i == hover) Theme.FillRound(g, Theme.Hover, r, S(6));
            Theme.DrawLabel(g, tabs[i], Theme.TextFont(14, Sc, i == index), i == index ? Theme.Text : Theme.SubText, Rectangle.Round(r), center: true);
        }
    }

    int HitTest(Point p) { for (int i = 0; i < tabs.Length; i++) if (TabRect(i).Contains(p)) return i; return -1; }
    protected override void OnMouseMove(MouseEventArgs e) { int h = HitTest(e.Location); if (h != hover) { hover = h; Invalidate(); } }
    protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); }
    protected override void OnMouseClick(MouseEventArgs e) { int h = HitTest(e.Location); if (h >= 0 && h != index) { Index = h; Selected?.Invoke(h); } }
}

/// <summary>Carte d'un réglage : titre, description, contrôle à droite.</summary>
sealed class RowCard : Card
{
    readonly TextLabel title, desc;
    readonly Control? right;

    public RowCard(string titleText, string? descText, Control? right)
    {
        title = new TextLabel(titleText) { Px = 14, Bold = true, BackColor = Theme.Card };
        desc = new TextLabel(descText ?? "") { Px = 12, Sub = true, Wrap = true, BackColor = Theme.Card, Visible = descText != null };
        this.right = right;
        Controls.Add(title);
        Controls.Add(desc);
        if (right != null) { right.BackColor = Theme.Card; Controls.Add(right); }
    }

    protected override void OnLayout(LayoutEventArgs e)
    {
        int p = S(16), rw = right?.Width ?? 0;
        right?.SetBounds(Width - p - rw, (Height - right.Height) / 2, rw, right.Height);
        int tw = Width - p * 2 - (rw > 0 ? rw + S(12) : 0);
        if (!desc.Visible) title.SetBounds(p, 0, tw, Height);
        else
        {
            title.SetBounds(p, S(12), tw, S(20));
            desc.SetBounds(p, S(34), tw, Height - S(34) - S(6));
        }
    }
}

/// <summary>Interrupteur.</summary>
sealed class Toggle : PaintedControl
{
    bool on;
    public event Action<bool>? Toggled;
    public Toggle(bool on) { this.on = on; Cursor = Cursors.Hand; }

    protected override void OnClick(EventArgs e) { on = !on; Invalidate(); Toggled?.Invoke(on); }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float h = S(22), w = S(44), y = (Height - h) / 2f, x = Width - w - 1;
        var r = new RectangleF(x, y, w, h);
        if (on) Theme.FillRound(g, Theme.Accent, r, h / 2);
        else using (var p = new Pen(Theme.SubText, S(1))) using (var path = Theme.RoundRect(r, h / 2)) g.DrawPath(p, path);
        float d = h * 0.55f, cx = on ? r.Right - h / 2 : r.X + h / 2;
        using var b = new SolidBrush(on ? Theme.AccentText : Theme.SubText);
        g.FillEllipse(b, cx - d / 2, y + h / 2 - d / 2, d, d);
    }
}

/// <summary>Liste déroulante (menu) au style du thème.</summary>
sealed class ChoiceButton : PaintedControl
{
    readonly string[] items;
    int index;
    bool hover;
    public event Action<int>? Changed;

    public ChoiceButton(string[] items, int index) { this.items = items; this.index = Math.Clamp(index, 0, items.Length - 1); Cursor = Cursors.Hand; }

    protected override void OnClick(EventArgs e)
    {
        var m = Menus.Create();
        for (int i = 0; i < items.Length; i++)
        {
            int k = i;
            m.Items.Add(Menus.Item(items[i], () => { index = k; Invalidate(); Changed?.Invoke(k); }, i == index));
        }
        m.Show(this, new Point(0, Height));
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Theme.FillRound(g, hover ? Theme.Pressed : Theme.Hover, new RectangleF(0, 0, Width - 1, Height - 1), S(6));
        Theme.DrawLabel(g, items[index], Theme.TextFont(13, Sc), Theme.Text, new Rectangle(S(10), 0, Width - S(34), Height));
        Theme.DrawGlyph(g, Glyphs.Chevron, Theme.IconFont(10, Sc), Theme.SubText, new Rectangle(Width - S(26), 0, S(20), Height));
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); }
}

/// <summary>Valeur numérique avec boutons − et +.</summary>
sealed class Stepper : PaintedControl
{
    readonly int min, max, step;
    readonly string unit;
    int value;
    public event Action<int>? Changed;

    public Stepper(int min, int max, int step, int value, string unit)
    {
        (this.min, this.max, this.step, this.unit) = (min, max, step, unit);
        this.value = Math.Clamp(value, min, max);
        Cursor = Cursors.Hand;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        int v = Math.Clamp(value + (e.X < Width / 2 ? -step : step), min, max);
        if (v == value) return;
        value = v;
        Invalidate();
        Changed?.Invoke(v);
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        Theme.FillRound(g, Theme.Hover, new RectangleF(0, 0, Width - 1, Height - 1), S(6));
        int b = S(30);
        Theme.DrawLabel(g, "−", Theme.TextFont(16, Sc, true), Theme.Text, new Rectangle(0, 0, b, Height), center: true);
        Theme.DrawLabel(g, "+", Theme.TextFont(16, Sc, true), Theme.Text, new Rectangle(Width - b, 0, b, Height), center: true);
        Theme.DrawLabel(g, value == 0 && unit == " min" ? "Jamais" : value + unit, Theme.TextFont(13, Sc, true), Theme.Text, new Rectangle(b, 0, Width - b * 2, Height), center: true);
    }
}

/// <summary>Saisie d'un raccourci : cliquer, puis appuyer sur la combinaison (Retour arrière = aucun).</summary>
sealed class HotkeyBox : PaintedControl
{
    int value;
    public event Action<int>? Changed;

    public HotkeyBox(int value) { this.value = value; TabStop = true; Cursor = Cursors.Hand; }

    protected override void OnClick(EventArgs e) => Focus();
    protected override void OnGotFocus(EventArgs e) { TrayApp.Instance.CapturingHotkey = true; Invalidate(); }
    protected override void OnLostFocus(EventArgs e) { TrayApp.Instance.CapturingHotkey = false; Invalidate(); }
    protected override bool IsInputKey(Keys k) => true;

    protected override void OnKeyDown(KeyEventArgs e)
    {
        e.SuppressKeyPress = true;
        e.Handled = true;
        if (e.KeyCode is Keys.ControlKey or Keys.ShiftKey or Keys.Menu or Keys.LWin or Keys.RWin) return;
        if (e.KeyCode == Keys.Escape) { Parent?.Focus(); return; }
        value = e.KeyCode == Keys.Back ? 0 : (int)(e.KeyCode | e.Modifiers);
        Changed?.Invoke(value);
        Parent?.Focus();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(0, 0, Width - 1, Height - 1);
        Theme.FillRound(g, Theme.Hover, r, S(6));
        if (Focused) using (var p = new Pen(Theme.Accent, S(1.5f))) using (var path = Theme.RoundRect(r, S(6))) g.DrawPath(p, path);
        Theme.DrawLabel(g, Focused ? "Appuyez sur les touches…" : KeyboardHook.Format(value), Theme.TextFont(13, Sc, !Focused), Focused ? Theme.SubText : Theme.Text, ClientRectangle, center: true);
    }
}

/// <summary>Barre de progression / niveau.</summary>
sealed class LevelBar : PaintedControl
{
    float value;
    public Color? Fill { get; set; }
    public float Value { get => value; set { value = Math.Clamp(value, 0, 1); Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        float h = S(5), y = (Height - h) / 2f;
        Theme.FillRound(g, Theme.Track, new RectangleF(0, y, Width, h), h / 2);
        if (value > 0) Theme.FillRound(g, Fill ?? Theme.Accent, new RectangleF(0, y, Math.Max(h, Width * value), h), h / 2);
    }
}
