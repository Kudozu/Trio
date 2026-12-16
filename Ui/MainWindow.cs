namespace Trio;

/// <summary>
/// Fenêtre de l'appli : barre latérale (logo, nom, sections) et la section choisie à droite.
/// La section est le même panneau que celui de la barre des tâches, prêté à la fenêtre ; une seule est
/// remplie à la fois, réduite elle se vide. Fermée, la fenêtre est détruite : rien ne reste en mémoire.
/// </summary>
sealed class MainWindow : Form
{
    readonly Flyout[] panels;
    readonly NavItem[] nav;
    readonly Logo logo = new();
    readonly NavItem reset = new(Glyphs.Refresh, "Replacer les boutons"); // en bas à gauche : boutons de la barre à leur place d'origine
    int current = Math.Max(0, lastSection);
    static int lastSection;

    public MainWindow(TrayApp app)
    {
        panels = app.MainPanels;
        nav = new[]
        {
            new NavItem(Theme.BatteryGlyph(80), "Batteries"),
            new NavItem(Glyphs.Volume3, "Son"),
            new NavItem(Glyphs.Mic, "Micro"),
            new NavItem(Glyphs.Widget, "Outils"),
            new NavItem(Glyphs.Settings, "Paramètres"),
        };
        Text = AppInfo.Name;
        Icon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!);
        StartPosition = FormStartPosition.CenterScreen;
        AutoScaleMode = AutoScaleMode.None;
        Controls.Add(logo);
        reset.Click += (_, _) => app.Taskbar.ResetPositions();
        Controls.Add(reset);
        for (int i = 0; i < nav.Length; i++)
        {
            int k = i;
            nav[i].Click += (_, _) => Select(k);
            Controls.Add(nav[i]);
        }
        Recolor();
        Theme.Changed += OnTheme;
    }

    int S(float v) => (int)MathF.Round(v * DeviceDpi / 96f);
    int SideW => S(220);

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.ApplyWindowChrome(Handle);
        MinimumSize = new Size(S(720), S(560));
        ClientSize = new Size(S(980), S(700));
    }

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        CenterToScreen(); // la taille dépend du DPI, connue seulement une fois la fenêtre créée
        Select(current);
    }

    /// <summary>Affiche une section : l'ancienne rend son panneau à la barre (vidé), la nouvelle est remplie.</summary>
    public void Select(int i)
    {
        if (panels[current].Host == this && current != i) panels[current].Detach();
        current = lastSection = i;
        for (int k = 0; k < nav.Length; k++) nav[k].Selected = k == i;
        var p = panels[i];
        p.EmbedSize = PanelSize();
        if (p.Host == this) { p.Location = PanelAt(); p.Reflow(); }
        else p.Embed(this, PanelAt());
    }


    Point PanelAt() => new(SideW + S(8), S(8));
    Size PanelSize() => new(Math.Max(S(420), ClientSize.Width - SideW - S(16)), Math.Max(S(480), ClientSize.Height - S(16)));

    protected override void OnLayout(LayoutEventArgs e)
    {
        base.OnLayout(e);
        logo.SetBounds(S(16), S(16), SideW - S(32), S(56));
        for (int i = 0; i < nav.Length; i++) nav[i].SetBounds(S(10), S(96) + i * S(48), SideW - S(20), S(42));
        reset.SetBounds(S(10), ClientSize.Height - S(56), SideW - S(20), S(42));
    }

    protected override void OnResizeEnd(EventArgs e)
    {
        base.OnResizeEnd(e);
        if (IsHandleCreated && WindowState != FormWindowState.Minimized) Select(current); // un seul relayout à la fin du glisser
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!IsHandleCreated) return;
        var p = panels[current];
        if (WindowState == FormWindowState.Minimized) { if (p.Visible) p.Hide(); }
        else if (p.Host == this && (!p.Visible || p.EmbedSize != PanelSize())) { p.EmbedSize = PanelSize(); if (p.Visible) p.Reflow(); else p.Open(); }
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        var old = Size; // avant que la taille minimale (nouveau DPI) ne la change
        // Même taille à l'œil sur chaque écran : plus de pixels sur un écran plus dense (Windows propose la place).
        MinimumSize = new Size(S(720), S(560));
        float k = (float)e.DeviceDpiNew / e.DeviceDpiOld; // WinForms ne la change pas seul (AutoScaleMode.None)
        Bounds = new Rectangle(e.SuggestedRectangle.Location, new Size((int)(old.Width * k), (int)(old.Height * k)));
        PerformLayout();
        Select(current);
    }

    void Recolor()
    {
        BackColor = Theme.Back;
        foreach (Control c in Controls) if (c is NavItem or Logo) { c.BackColor = Theme.Back; c.Invalidate(); }
    }

    void OnTheme()
    {
        Recolor();
        if (IsHandleCreated) Native.ApplyWindowChrome(Handle);
    }

    protected override void OnFormClosed(FormClosedEventArgs e)
    {
        Theme.Changed -= OnTheme;
        foreach (var p in panels) if (p.Host == this) p.Detach();
        base.OnFormClosed(e);
        Memory.TrimSoon();
    }

    /// <summary>Logo et nom de l'appli en haut de la barre latérale.</summary>
    sealed class Logo : PaintedControl
    {
        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            int s = S(40);
            AppInfo.DrawLogo(g, new Rectangle(0, (Height - s) / 2, s, s));
            Theme.DrawLabel(g, AppInfo.Name, Theme.TextFont(20, Sc, true), Theme.Text, new Rectangle(s + S(12), 0, Width - s - S(12), Height));
        }
    }

    /// <summary>Entrée de la barre latérale, style Paramètres de Windows 11.</summary>
    sealed class NavItem : PaintedControl
    {
        readonly string glyph, label;
        bool hover, selected;
        public bool Selected { get => selected; set { selected = value; Invalidate(); } }

        public NavItem(string glyph, string label) { (this.glyph, this.label) = (glyph, label); Cursor = Cursors.Hand; }

        protected override void OnPaint(PaintEventArgs e)
        {
            var g = e.Graphics;
            g.Clear(BackColor);
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            if (selected || hover) Theme.FillRound(g, selected ? Theme.Card : Theme.Hover, new RectangleF(0, 0, Width - 1, Height - 1), S(6));
            if (selected) Theme.FillRound(g, AppInfo.Brand, new RectangleF(0, Height / 2f - S(9), S(3), S(18)), S(2));
            Theme.DrawGlyph(g, glyph, Theme.IconFont(16, Sc), selected ? AppInfo.Brand : Theme.Text, new Rectangle(S(12), 0, S(24), Height));
            Theme.DrawLabel(g, label, Theme.TextFont(14, Sc, selected), Theme.Text, new Rectangle(S(48), 0, Width - S(52), Height));
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); }
    }
}
