using System.Drawing.Text;

namespace Trio;

/// <summary>Panneau qui s'ouvre au-dessus de la barre des tâches, comme les panneaux de Windows 11.</summary>
abstract class Flyout : Form
{
    long lastHide;
    protected bool HoldOpen;

    protected Flyout()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        AutoScaleMode = AutoScaleMode.None;
        KeyPreview = true;
        TopMost = true;
        BackColor = Theme.Back;
        DoubleBuffered = true;
        Theme.Changed += OnThemeChanged;
    }

    protected float Sc => DeviceDpi / 96f;
    protected int S(float v) => (int)MathF.Round(v * Sc);
    protected int Pad => S(16);

    protected override CreateParams CreateParams
    {
        get { var cp = base.CreateParams; cp.ExStyle |= 0x80; /* WS_EX_TOOLWINDOW : pas dans Alt+Tab */ return cp; }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        Native.ApplyWindowChrome(Handle);
    }

    void OnThemeChanged()
    {
        if (!IsHandleCreated) return;
        Recolor();
        Relayout();
    }

    void Recolor()
    {
        BackColor = Theme.Back;
        Native.ApplyWindowChrome(Handle);
        foreach (Control c in AllControls(this)) { c.BackColor = c is Card ? Theme.Card : c.Parent is Card ? Theme.Card : Theme.Back; c.Invalidate(); }
    }

    protected static IEnumerable<Control> AllControls(Control root)
    {
        foreach (Control c in root.Controls)
        {
            yield return c;
            foreach (var cc in AllControls(c)) yield return cc;
        }
    }

    /// <summary>Ajoute un contrôle au conteneur en reprenant la bonne couleur de fond.</summary>
    protected T Add<T>(Control parent, T c) where T : Control
    {
        c.BackColor = parent is Card ? Theme.Card : Theme.Back;
        parent.Controls.Add(c);
        return c;
    }

    public void Toggle()
    {
        if (Host == null && Visible) { Hide(); return; }
        if (Environment.TickCount64 - lastHide < 300) return; // le clic sur l'icône vient de le fermer
        ShowFlyout();
    }

    /// <summary>Fenêtre Trio qui affiche ce panneau (null : panneau au-dessus de la barre des tâches).</summary>
    /// <summary>Taille du panneau dans la fenêtre Trio (vide = taille d'un panneau de la barre).</summary>
    public Size EmbedSize;
    public Form? Host { get; private set; }

    public void ShowFlyout()
    {
        if (Host != null)
        {
            if (Host.WindowState == FormWindowState.Minimized) Host.WindowState = FormWindowState.Normal;
            Host.Activate();
            if (!Visible) Open(); // tab demandé par ShowTab alors que le panneau était en pause
            return;
        }
        MicModule.RememberWindow();
        Open();
        Activate();
        Native.SetForegroundWindow(Handle);
    }

    /// <summary>Met le panneau dans la fenêtre Trio, à la position donnée.</summary>
    public void Embed(Form host, Point at)
    {
        Hide();
        Host = host;
        TopLevel = false;
        host.Controls.Add(this);
        Location = at;
        Open();
    }

    /// <summary>Rend le panneau à la barre des tâches (fenêtre Trio fermée).</summary>
    public void Detach()
    {
        Hide();
        Host?.Controls.Remove(this);
        Host = null;
        TopLevel = true;
    }

    /// <summary>Remplit et affiche le panneau ; Hide() le vide et arrête ses minuteries.</summary>
    public void Open()
    {
        if (!IsHandleCreated) CreateHandle();
        Recolor();
        OnOpening();
        Relayout();
        if (Host == null) PlaceNearTray();
        Show();
    }

    public void Reflow() => Relayout();

    void PlaceNearTray()
    {
        var screen = Screen.FromPoint(Cursor.Position);
        Rectangle wa = screen.WorkingArea, b = screen.Bounds;
        int m = S(12);
        int x = wa.Right - Width - m, y = wa.Bottom - Height - m;
        // Ouvert depuis la barre des tâches (bouton Trio ou icône) : centré au-dessus du clic.
        // La barre masquée automatiquement ne réduit pas la zone de travail : on regarde donc la barre sous la souris.
        var cur = Cursor.Position;
        var bar = Taskbars.All().Select(h => Native.GetWindowRect(h, out var r) ? r.ToRect() : Rectangle.Empty)
            .FirstOrDefault(r => r.Contains(cur) && r.Width > r.Height);
        if (!bar.IsEmpty && bar.Top > b.Top + b.Height / 2) y = Math.Min(y, bar.Top - Height - m);
        if (cur.Y >= wa.Bottom || !bar.IsEmpty) x = Math.Clamp(cur.X - Width / 2, wa.Left + m, wa.Right - Width - m);
        if (wa.Top > b.Top) y = wa.Top + m;
        else if (wa.Left > b.Left) x = wa.Left + m;
        Location = new Point(x, Math.Max(wa.Top + m, y));
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        Relayout();
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (Host == null && Visible && !HoldOpen) Hide();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            lastHide = Environment.TickCount64;
            OnHidden();
            Memory.TrimSoon();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        if (e.KeyCode == Keys.Escape && Host == null) Hide();
        base.OnKeyDown(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        if (e.CloseReason == CloseReason.UserClosing) { e.Cancel = true; Hide(); }
        base.OnFormClosing(e);
    }

    /// <summary>Ouvre une boîte de dialogue sans que le panneau se ferme.</summary>
    protected T WithHold<T>(Func<T> f)
    {
        HoldOpen = true;
        try { return f(); } finally { HoldOpen = false; }
    }

    protected virtual void OnOpening() { }
    protected virtual void OnHidden() { }
    protected abstract void Relayout();
}

/// <summary>Icône de la zone de notification dessinée à la volée (glyphe ou nombre).</summary>
sealed class TrayIcon : IDisposable
{
    public readonly NotifyIcon Notify = new();
    IntPtr handle;
    string key = "";

    public void SetGlyph(string glyph, Color? color = null) => Render("g" + glyph + color, (g, s) =>
    {
        using var f = new Font(Theme.IconFamily, s * 0.85f, GraphicsUnit.Pixel);
        Draw(g, glyph, f, color ?? Fore, s);
    });

    public void SetNumber(int value, Color? color = null) => Render("n" + value + color, (g, s) =>
    {
        string t = value.ToString();
        using var f = new Font(Theme.TextFamily, s * (t.Length >= 3 ? 0.5f : 0.72f), FontStyle.Bold, GraphicsUnit.Pixel);
        Draw(g, t, f, color ?? Fore, s);
    });

    static Color Fore => Theme.TaskbarDark ? Color.White : Color.Black;

    static void Draw(Graphics g, string text, Font f, Color c, int s)
    {
        using var b = new SolidBrush(c);
        using var sf = new StringFormat(StringFormat.GenericTypographic)
        { Alignment = StringAlignment.Center, LineAlignment = StringAlignment.Center };
        g.TextRenderingHint = TextRenderingHint.AntiAliasGridFit;
        g.DrawString(text, f, b, new RectangleF(-2, 0, s + 4, s), sf);
    }

    void Render(string newKey, Action<Graphics, int> draw)
    {
        newKey += Theme.TaskbarDark;
        if (newKey == key) return;
        key = newKey;
        int s = SystemInformation.SmallIconSize.Width;
        using var bmp = new Bitmap(s, s);
        using (var g = Graphics.FromImage(bmp)) draw(g, s);
        var old = handle;
        handle = bmp.GetHicon();
        Notify.Icon = Icon.FromHandle(handle);
        if (old != IntPtr.Zero) Native.DestroyIcon(old);
    }

    public string Tooltip
    {
        set => Notify.Text = value.Length > 127 ? value[..127] : value;
    }

    public void Refresh() => key = "";

    public void Dispose()
    {
        Notify.Visible = false;
        Notify.Dispose();
        if (handle != IntPtr.Zero) Native.DestroyIcon(handle);
    }
}
