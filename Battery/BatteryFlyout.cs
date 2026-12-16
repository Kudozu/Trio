using System.Drawing.Drawing2D;

namespace Trio;

sealed class BatteryFlyout : TabbedFlyout
{
    readonly BatteryModule m;

    public BatteryFlyout(BatteryModule m, TrayApp app)
        : base(Theme.BatteryGlyph(80), Theme.Ok, "Batteries", new[] { "Appareils", "Réglages" })
    {
        this.m = m;
        GlyphButton? refresh = null;
        refresh = HeaderButton(Glyphs.Refresh, async () => { refresh!.Enabled = false; await m.RefreshAsync(); refresh.Enabled = true; });
        m.Changed += () => { UpdateSubtitle(); if (Visible && Tab == 0) Rebuild(); };
        UpdateSubtitle();
    }

    void UpdateSubtitle()
    {
        int n = m.Devices.Count(d => d.Connected);
        Subtitle.Text = n == 0 ? "Aucun appareil connecté" : n == 1 ? "1 appareil connecté" : $"{n} appareils connectés";
    }

    protected override void BuildTab(int tab, List<Control> rows)
    {
        var s = App.Settings;
        if (tab == 0)
        {
            var on = m.Devices.Where(d => d.Connected).ToList();
            var off = m.Devices.Where(d => !d.Connected).ToList();
            rows.Add(Section("Connectés"));
            if (on.Count == 0) rows.Add(Row("Aucun appareil connecté", "Allumez votre casque, souris ou manette : il apparaîtra ici automatiquement."));
            foreach (var d in on) rows.Add(Device(d));
            if (off.Count > 0)
            {
                rows.Add(Section($"Déconnectés ({off.Count})"));
                foreach (var d in off) rows.Add(Device(d));
            }
            return;
        }

        rows.Add(Section("Affichage sur la barre"));
        rows.Add(TaskbarPicker());
        rows.Add(Section("Apparence"));
        rows.Add(StylePicker());
        rows.Add(Section("Alertes"));
        rows.Add(ToggleRow("Prévenir quand la batterie est faible", null, s.LowBatteryNotify, v => s.LowBatteryNotify = v));
        rows.Add(ToggleRow("Prévenir quand la charge est finie", "Notification quand un appareil en charge atteint 100 %.", s.BatteryFullNotify, v => s.BatteryFullNotify = v));
        rows.Add(ToggleRow("Rappel du soir", "À 21 h, rappelle de charger les appareils sous le seuil pour le lendemain.", s.BatteryEveningReminder, v => s.BatteryEveningReminder = v));
        rows.Add(StepperRow("Seuil de batterie faible", null, 5, 50, 5, s.LowBatteryThreshold, " %", v => { s.LowBatteryThreshold = v; m.UpdateIcon(true); }));
        GeneralRows(rows);
    }

    DeviceCard Device(BtDevice d) => new(d, m, App) { Height = S(76) };

    /// <summary>Carte d'un appareil ; un clic l'affiche dans la barre des tâches.</summary>
    sealed class DeviceCard : Card
    {
        readonly BtDevice d;
        readonly BatteryModule m;
        readonly TrayApp app;
        bool hover;

        public DeviceCard(BtDevice d, BatteryModule m, TrayApp app) { this.d = d; this.m = m; this.app = app; Cursor = Cursors.Hand; }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            if (hover) Theme.FillRound(g, Theme.Hover, new RectangleF(1, 1, Width - 3, Height - 3), S(6));
            bool pinned = app.Settings.BatteryPinned.Contains(d.Id);
            var dim = d.Connected ? Theme.Text : Theme.SubText;

            var tile = new RectangleF(S(14), (Height - S(44)) / 2f, S(44), S(44));
            DrawDeviceIcon(g, d, tile, app.Settings.BatteryColors, app.Settings.LowBatteryThreshold, Sc);

            bool wide = Width > S(560); // assez de place pour le petit graphique
            int tx = S(72), tw = Width - tx - S(wide ? 276 : 140);
            Theme.DrawLabel(g, d.Name, Theme.TextFont(15, Sc, true), dim, new Rectangle(tx, S(16), tw, S(22)));
            string sub = d.Connected
                ? (d.Charging ? "En charge · " : "Connecté · ") + d.Via
                : d.LastPercent is int lp ? $"Déconnecté · dernier niveau {lp} %" : "Déconnecté";
            if (m.Estimate(d.Id) is { } left) sub += " · " + left;
            if (pinned) sub += " · épinglé";
            Theme.DrawLabel(g, sub, Theme.TextFont(12, Sc), Theme.SubText, new Rectangle(tx, S(40), tw, S(20)));

            int? pct = d.Connected ? d.Percent : d.LastPercent;
            var color = !d.Connected ? Theme.SubText : pct is int p ? Theme.BatteryColor(p, app.Settings.LowBatteryThreshold) : Theme.SubText;
            if (wide) DrawHistory(g, m.History.Recent(d.Id), new RectangleF(Width - S(262), Height / 2f - S(14), S(96), S(28)), color); // un peu à l'écart de la jauge, de sa couleur
            Theme.DrawBattery(g, new RectangleF(Width - S(126), Height / 2f - S(9), S(44), S(18)), pct, color, Sc);
            Theme.DrawLabel(g, pct is int v ? v + "%" : "—", Theme.TextFont(16, Sc, true), color, new Rectangle(Width - S(76), 0, S(60), Height), right: true);
        }

        /// <summary>Petit graphique des 48 dernières heures (rien sans au moins deux points).</summary>
        void DrawHistory(Graphics g, List<BatteryHistory.Sample> pts, RectangleF r, Color color)
        {
            if (pts.Count < 2) return;
            long t0 = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 - 48 * 60;
            var line = pts.Select(p => new PointF(r.X + r.Width * Math.Clamp((p.Minute - t0) / (48f * 60), 0, 1), r.Bottom - r.Height * p.Percent / 100f)).ToList();
            line.Add(new PointF(r.Right, line[^1].Y)); // jusqu'à maintenant
            using var pen = new Pen(color, 1.8f * Sc);
            g.DrawLines(pen, line.ToArray());
        }

        protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
        protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); }

        protected override void OnClick(EventArgs e)
        {
            if (!app.Settings.BatteryPinned.Remove(d.Id)) app.Settings.BatteryPinned.Add(d.Id); // plusieurs appareils épinglables
            app.Settings.BatteryAuto = false; // choix fait à la main : plus de « le plus faible » d'office
            app.Settings.Save();
            m.UpdateIcon();
            app.Taskbar.Refresh();
            Parent?.Invalidate(true);
        }
    }

    public static readonly string[] IconStyles = { "Avec couleur", "Sans couleur" };

    /// <summary>Ce qu'affiche le bouton batterie sur la barre : nom, symbole, jauge, pourcentage.</summary>
    public static readonly (string Name, bool Icon, bool Gauge, bool Pct)[] TaskbarShows =
    {
        ("Complet", true, true, true),
        ("Compact", true, false, true),
        ("Jauge", false, true, true),
        ("Minimaliste", false, true, false),
        ("Pourcentage", false, false, true),
        ("Symbole", true, false, false),
    };

    /// <summary>Icône d'un appareil : anneau qui se remplit avec la batterie ; sans couleurs, dans la couleur du texte.</summary>
    public static void DrawDeviceIcon(Graphics g, BtDevice d, RectangleF r, bool colors, int low, float sc)
    {
        g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
        int? pct = d.Connected ? d.Percent : d.LastPercent;
        var fore = d.Connected ? Theme.Text : Theme.SubText;
        var level = !d.Connected || pct == null ? Theme.SubText : colors ? Theme.BatteryColor(pct.Value, low) : Theme.Text;
        var box = Rectangle.Round(r);
        float w = 3.5f * sc;
        var ring = RectangleF.Inflate(r, -w / 2, -w / 2);
        using (var track = new Pen(Theme.Track, w))
            g.DrawEllipse(track, ring);
        if (pct is int p && p > 0)
            using (var arc = new Pen(level, w) { StartCap = System.Drawing.Drawing2D.LineCap.Round, EndCap = System.Drawing.Drawing2D.LineCap.Round })
                g.DrawArc(arc, ring, -90, 360f * Math.Clamp(p, 0, 100) / 100);
        Theme.DrawGlyph(g, d.Glyph, Theme.IconFont(17, sc), fore, box);
    }

    static readonly BtDevice sample = new() { Id = "", Name = "", Percent = 72, Connected = true, Glyph = Glyphs.Headphones };

    /// <summary>Choix par l'exemple : une case par option, dessinée telle qu'elle apparaîtra ; un clic la choisit.</summary>
    sealed class Picker : Card
    {
        readonly int count, perRow;
        readonly Func<int> get;
        readonly Action<int> set;
        readonly Action<Graphics, int, RectangleF> draw;
        readonly Func<int, string> label;
        int hover = -1;

        public Picker(int count, int perRow, Func<int> get, Action<int> set, Func<int, string> label, Action<Graphics, int, RectangleF> draw)
        {
            (this.count, this.perRow, this.get, this.set, this.label, this.draw) = (count, perRow, get, set, label, draw);
            Cursor = Cursors.Hand;
        }

        RectangleF Cell(int i)
        {
            int rows = (count + perRow - 1) / perRow;
            float w = (Width - S(8)) / (float)perRow, h = (Height - S(8)) / (float)rows;
            return new RectangleF(S(8) + i % perRow * w, S(8) + i / perRow * h, w - S(8), h - S(8));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = System.Drawing.Drawing2D.SmoothingMode.AntiAlias;
            for (int i = 0; i < count; i++)
            {
                var c = Cell(i);
                bool sel = get() == i;
                if (sel || hover == i) Theme.FillRound(g, sel ? Theme.Hover : Theme.Back, c, S(6));
                if (sel) using (var pen = new Pen(AppInfo.Brand, S(2))) g.DrawRectangle(pen, Rectangle.Round(RectangleF.Inflate(c, -S(1), -S(1))));
                draw(g, i, new RectangleF(c.X, c.Y + S(6), c.Width, c.Height - S(30)));
                Theme.DrawLabel(g, label(i), Theme.TextFont(12, Sc, sel), sel ? Theme.Text : Theme.SubText, new Rectangle((int)c.X, (int)c.Bottom - S(24), (int)c.Width, S(20)), center: true);
            }
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            int h = Enumerable.Range(0, count).FirstOrDefault(i => Cell(i).Contains(e.Location), -1);
            if (h != hover) { hover = h; Invalidate(); }
        }

        protected override void OnMouseLeave(EventArgs e) { hover = -1; Invalidate(); }

        protected override void OnMouseClick(MouseEventArgs e)
        {
            if (hover < 0) return;
            set(hover);
            TrayApp.Instance.Settings.Save();
            TrayApp.Instance.Taskbar.Refresh();
            Invalidate();
        }
    }

    /// <summary>Style des icônes (pastille / détaillé), dessinés sur un casque d'exemple.</summary>
    Picker StylePicker() => new(IconStyles.Length, 2, () => App.Settings.BatteryColors ? 0 : 1, v => { App.Settings.BatteryColors = v == 0; Rebuild(); }, i => IconStyles[i],
        (g, i, r) => DrawDeviceIcon(g, sample, new RectangleF(r.X + (r.Width - S(40)) / 2, r.Y + (r.Height - S(40)) / 2, S(40), S(40)), i == 0, App.Settings.LowBatteryThreshold, DeviceDpi / 96f))
    { Height = S(96) };

    /// <summary>Ce qu'affiche la barre des tâches, chaque option dessinée comme sur la barre (fond de la barre compris).</summary>
    Picker TaskbarPicker() => new(TaskbarShows.Length, 3, () => App.Settings.TaskbarBatteryShow, v => App.Settings.TaskbarBatteryShow = v, i => TaskbarShows[i].Name,
        (g, i, r) =>
        {
            float sc = DeviceDpi / 96f;
            var (_, icon, gauge, pct) = TaskbarShows[i];
            var bar = new RectangleF(r.X + S(10), r.Y + (r.Height - S(34)) / 2, r.Width - S(20), S(34));
            Theme.FillRound(g, Theme.TaskbarDark ? Color.FromArgb(32, 32, 32) : Color.FromArgb(238, 238, 238), bar, S(6));
            var fore = Theme.TaskbarDark ? Color.White : Color.Black;
            var level = App.Settings.BatteryColors ? Theme.BatteryColor(72, App.Settings.LowBatteryThreshold) : fore;
            var parts = new List<(string Text, Font Font, Color Color)>();
            if (icon) parts.Add((Glyphs.Headphones, Theme.IconFont(13, sc), level));
            if (gauge) parts.Add((Theme.BatteryGlyph(72), Theme.IconFont(15, sc), level));
            if (pct) parts.Add(("72%", Theme.TextFont(12, sc), fore));
            float total = parts.Sum(p => TextRenderer.MeasureText(p.Text, p.Font).Width) + S(4) * (parts.Count - 1);
            float x = bar.X + (bar.Width - total) / 2;
            foreach (var (text, font, color) in parts)
            {
                int w = TextRenderer.MeasureText(text, font).Width;
                TextRenderer.DrawText(g, text, font, new Rectangle((int)x, (int)bar.Y, w, (int)bar.Height), color, TextFormatFlags.VerticalCenter | TextFormatFlags.HorizontalCenter | TextFormatFlags.NoPadding);
                x += w + S(4);
            }
        })
    { Height = S(176) };
}
