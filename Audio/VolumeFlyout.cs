using System.Drawing.Drawing2D;
using NAudio.CoreAudioApi;

namespace Trio;

sealed class VolumeFlyout : TabbedFlyout
{
    readonly VolumeModule m;
    readonly List<MixerRow> rows = new();
    MasterCard? master;
    PlayerCard? player;
    readonly WinTimer meters = new() { Interval = 50 };
    readonly WinTimer progress = new() { Interval = 500 };

    public VolumeFlyout(VolumeModule m, TrayApp app)
        : base(Glyphs.Volume3, null, "Volume et lecteur", new[] { "Lecteur", "Volume", "Réglages" })
    {
        this.m = m;
        m.MasterChanged += () => { master?.Sync(); UpdateSubtitle(); };
        m.GroupsChanged += () => { if (Visible && Tab == 1) Rebuild(); };
        app.Audio.DefaultChanged += _ => { if (Visible && Tab == 1) Rebuild(); }; // l'étoile « Par défaut » suit la sortie choisie
        m.VolumesChanged += () => { foreach (var r in rows) r.Sync(); };
        m.Media.Changed += () => { UpdateSubtitle(); if (Visible && Tab == 0) Rebuild(); };
        m.Tabs.Changed += () => { if (Visible && Tab != 1) Rebuild(); };
        VisibleChanged += (_, _) => { if (Visible) m.Tabs.RequestList(); };
        meters.Tick += (_, _) =>
        {
            master?.UpdatePeak();
            foreach (var r in rows) r.UpdatePeak();
        };
        progress.Tick += (_, _) => player?.Invalidate();
        UpdateSubtitle();
    }

    void UpdateSubtitle()
    {
        var media = m.Media;
        Subtitle.Text = media.HasSession
            ? $"{(media.Playing ? "Lecture" : "En pause")} dans {media.AppName}"
            : m.Device?.FriendlyName ?? "Aucune sortie audio";
    }

    protected override void OnOpening() { meters.Start(); progress.Start(); }

    protected override void OnHidden()
    {
        meters.Stop();
        progress.Stop();
        rows.Clear();
        master = null;
        player = null;
        base.OnHidden();
    }

    protected override void BuildTab(int tab, List<Control> list)
    {
        rows.Clear();
        master = null;
        player = null;
        var s = App.Settings;

        if (tab == 0)
        {
            list.Add(Section("Lecture en cours"));
            if (!m.Media.HasSession) list.Add(Row("Rien en lecture", "Ouvrez une page avec du son (YouTube, Spotify…) dans n'importe quel navigateur : elle apparaîtra ici."));
            else
            {
                list.Add(player = new PlayerCard(m.Media) { Height = S(318) });
                if (m.Media.Others.Count > 0)
                {
                    list.Add(Section("Autres pages et applis qui font du son"));
                    foreach (var t in m.Media.Others)
                        list.Add(ButtonRow(t.Title, t.AppName + (t.Playing ? " · en lecture" : " · en pause"), "Afficher", () => m.Media.Choose(t)));
                }
                LyricsRows(list);
            }
            TabRows(list);
            return;
        }

        if (tab == 1)
        {
            // Comme le micro : toutes les sorties, celle par défaut marquée, les autres à un clic.
            list.Add(Section("Sortie audio"));
            var current = m.Device?.ID;
            foreach (var d in App.Audio.List(DataFlow.Render))
            {
                string id = d.ID, name = d.FriendlyName;
                d.Dispose();
                list.Add(id == current
                    ? Row(name, null, new TextLabel("★ Par défaut") { Px = 13, Bold = true, Color = Theme.Ok, AlignRight = true, Size = new Size(S(110), S(30)) })
                    : ButtonRow(name, null, "Utiliser", () => PolicyConfig.SetDefault(id)));
            }
            list.Add(master = new MasterCard(m) { Height = S(64) });
            list.Add(Section(m.Groups.Count == 0 ? "Aucune application n'émet de son" : "Volume de chaque application"));
            foreach (var g in m.Groups)
            {
                var r = new MixerRow(g) { Height = S(64) };
                rows.Add(r);
                list.Add(r);
            }
            return;
        }

        list.Add(Section("Firefox"));
        list.Add(ExtensionRow());
        list.Add(Section("Mélangeur"));
        list.Add(ToggleRow("Afficher les sons système", null, s.ShowSystemSounds, v => { s.ShowSystemSounds = v; m.ScheduleReload(); }));
        list.Add(ButtonRow("Mélangeur de volume Windows", null, "Ouvrir", () => Process.Start(new ProcessStartInfo("ms-settings:apps-volume") { UseShellExecute = true })));
        list.Add(ButtonRow("Paramètres son de Windows", null, "Ouvrir", () => Process.Start(new ProcessStartInfo("ms-settings:sound") { UseShellExecute = true })));
        GeneralRows(list);
    }

    // Paroles : demandées seulement quand on clique (le titre et l'artiste partent vers lrclib.net, service gratuit).
    string? lyricsFor, lyrics;
    bool lyricsLoading;

    void LyricsRows(List<Control> list)
    {
        var md = m.Media;
        string song = md.Title + "|" + md.Artist;
        list.Add(Section("Paroles"));
        if (lyricsFor != song)
        {
            list.Add(ButtonRow(lyricsLoading ? "Recherche…" : "Afficher les paroles", "Cherchées sur lrclib.net (titre et artiste seulement).", "Afficher", () => _ = LoadLyrics(md.Title, md.Artist, song)));
            return;
        }
        var text = lyrics ?? "Paroles introuvables pour ce morceau.";
        var font = Theme.TextFont(14, Sc);
        int w = RowWidth - S(32);
        int h = TextRenderer.MeasureText(text, font, new Size(w, int.MaxValue), TextFormatFlags.WordBreak | TextFormatFlags.NoPrefix).Height;
        var card = new Card { Height = h + S(32) };
        card.Controls.Add(new TextLabel(text) { Px = 14, Wrap = true, BackColor = Theme.Card, Bounds = new Rectangle(S(16), S(16), w, h) });
        list.Add(card);
    }

    async Task LoadLyrics(string title, string artist, string song)
    {
        if (lyricsLoading) return;
        lyricsLoading = true;
        if (Visible) Rebuild();
        string? found = null;
        try
        {
            using var http = new System.Net.Http.HttpClient { Timeout = TimeSpan.FromSeconds(15) };
            http.DefaultRequestHeaders.UserAgent.ParseAdd(AppInfo.Id + "-lyrics"); // nom d'appli seulement
            string q = Uri.EscapeDataString((title + " " + artist).Trim());
            using var doc = System.Text.Json.JsonDocument.Parse(await http.GetStringAsync("https://lrclib.net/api/search?q=" + q));
            found = doc.RootElement.EnumerateArray()
                .Select(e => e.TryGetProperty("plainLyrics", out var p) && p.ValueKind == System.Text.Json.JsonValueKind.String ? p.GetString() : null)
                .FirstOrDefault(t => !string.IsNullOrWhiteSpace(t));
        }
        catch { }
        (lyricsFor, lyrics, lyricsLoading) = (song, found, false);
        if (Visible && Tab == 0) Rebuild();
    }

    /// <summary>Grande carte du lecteur : pochette, appli, titre, progression, commandes.</summary>
    sealed class PlayerCard : Card
    {
        readonly MediaService media;
        readonly GlyphButton prev = new(Glyphs.Prev) { GlyphPx = 18 }, next = new(Glyphs.Next) { GlyphPx = 18 };
        readonly RoundButton play = new();

        public PlayerCard(MediaService media)
        {
            this.media = media;
            foreach (var c in new Control[] { prev, play, next }) { c.BackColor = Theme.Card; Controls.Add(c); }
            prev.Click += (_, _) => media.Previous();
            next.Click += (_, _) => media.Next();
            play.Click += (_, _) => media.PlayPause();
            play.Glyph = media.Playing ? Glyphs.Pause : Glyphs.Play;
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            int cy = Height - S(64), b = S(56);
            play.SetBounds((Width - b) / 2, cy - b / 2 + S(4), b, b);
            prev.SetBounds(play.Left - S(64), cy - S(18) + S(4), S(40), S(40));
            next.SetBounds(play.Right + S(24), cy - S(18) + S(4), S(40), S(40));
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            var g = e.Graphics;
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.InterpolationMode = InterpolationMode.HighQualityBicubic;
            int p = S(20), cover = S(140);
            var cr = new Rectangle(p, p, cover, cover);
            using (var path = Theme.RoundRect(cr, S(12)))
            {
                if (media.Thumbnail != null) { g.SetClip(path); g.DrawImage(media.Thumbnail, cr); g.ResetClip(); }
                else { Theme.FillRound(g, Theme.Back, cr, S(12)); Theme.DrawGlyph(g, Glyphs.Music, Theme.IconFont(40, Sc), Theme.SubText, cr); }
            }
            int tx = cr.Right + S(16), tw = Width - tx - p;
            Theme.DrawLabel(g, $"{media.AppName} · {(media.Playing ? "En lecture" : "En pause")}", Theme.TextFont(13, Sc), Theme.SubText, new Rectangle(tx, p + S(4), tw, S(20)));
            TextRenderer.DrawText(g, media.Title, Theme.TextFont(19, Sc, true), new Rectangle(tx, p + S(32), tw, S(54)), Theme.Text,
                TextFormatFlags.WordBreak | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPrefix | TextFormatFlags.NoPadding);
            Theme.DrawLabel(g, media.Artist, Theme.TextFont(13, Sc), Theme.SubText, new Rectangle(tx, p + S(90), tw, S(20)));

            int by = cr.Bottom + S(22);
            var tl = media.Timeline;
            float frac = tl is { } t ? (float)(t.Position.TotalSeconds / t.Duration.TotalSeconds) : 0;
            if (tl != null) Theme.FillRound(g, Theme.Track, new RectangleF(p, by, Width - p * 2, S(5)), S(2.5f)); // pas de barre vide sans durée
            if (frac > 0) Theme.FillRound(g, Theme.Text, new RectangleF(p, by, Math.Max(S(5), (Width - p * 2) * frac), S(5)), S(2.5f));
            if (tl is { } tt)
            {
                Theme.DrawLabel(g, Fmt(tt.Position), Theme.TextFont(12, Sc), Theme.SubText, new Rectangle(p, by + S(10), S(80), S(18)));
                Theme.DrawLabel(g, Fmt(tt.Duration), Theme.TextFont(12, Sc), Theme.SubText, new Rectangle(Width - p - S(80), by + S(10), S(80), S(18)), right: true);
            }
            else
            {
                // L'appli (Firefox…) ne donne ni position ni durée à Windows : temps écoulé compté par Trio, sans durée.
                Theme.DrawLabel(g, Fmt(media.Elapsed), Theme.TextFont(12, Sc), Theme.SubText, new Rectangle(p, by + S(10), S(80), S(18)));
                Theme.DrawLabel(g, $"durée non fournie par {media.AppName}", Theme.TextFont(12, Sc), Theme.SubText, new Rectangle(p + S(80), by + S(10), Width - p * 2 - S(80), S(18)), right: true);
            }
        }

        static string Fmt(TimeSpan t) => t.TotalHours >= 1 ? t.ToString(@"h\:mm\:ss") : t.ToString(@"m\:ss");
    }

    /// <summary>Chaque onglet de Firefox qui joue du son (avec l'extension), sinon la proposition de l'installer.</summary>
    void TabRows(List<Control> list)
    {
        var t = m.Tabs;
        if (!t.Connected) { list.Add(ExtensionRow()); return; }
        list.Add(Section("Onglets de Firefox"));
        if (t.Tabs.Count == 0) list.Add(Row("Aucun onglet avec du son ou de la vidéo", null));
        foreach (var tab in t.Tabs) list.Add(new TabRow(t, tab) { Height = S(64) });
    }

    /// <summary>Installer l'extension Firefox (aussi proposé dans l'onglet Réglages).</summary>
    RowCard ExtensionRow() => m.Tabs.Connected
        ? Row("Extension Firefox", "Connectée : chaque onglet qui fait du son apparaît dans l'onglet Lecteur.")
        : ButtonRow("Contrôler chaque onglet de Firefox", "Extension Firefox : pause et volume de chaque onglet.", "Installer", BrowserTabs.Install);

    /// <summary>Un onglet : titre (clic : l'afficher), lecture / pause, volume de l'onglet.</summary>
    sealed class TabRow : Card
    {
        readonly ImageBox icon = new() { Glyph = Glyphs.Music };
        readonly TextLabel name = new() { Px = 13, Bold = true, Cursor = Cursors.Hand };
        readonly Slider slider = new();
        readonly GlyphButton play = new(Glyphs.PlaySolid);
        readonly TextLabel value = new() { AlignRight = true, Px = 13 };

        public TabRow(BrowserTabs tabs, BrowserTabs.Tab t)
        {
            foreach (var c in new Control[] { icon, name, slider, play, value }) { c.BackColor = Theme.Card; Controls.Add(c); }
            name.Text = t.Title;
            name.Click += (_, _) => tabs.Focus(t.Id);
            play.Glyph = t.Playing ? Glyphs.PauseSolid : Glyphs.PlaySolid;
            play.Click += (_, _) => tabs.Toggle(t.Id);
            int v = (int)Math.Round(t.Volume * 100);
            slider.Value = v;
            value.Text = v + " %";
            slider.ValueChanged += nv => { tabs.SetVolume(t.Id, nv); value.Text = nv + " %"; };
            void Follow()
            {
                if (slider.Dragging || tabs.Tabs.Find(x => x.Id == t.Id) is not { } now) return; // on ne reprend pas le curseur qu'on tire
                int nv = (int)Math.Round(now.Volume * 100);
                slider.Value = nv;
                value.Text = nv + " %";
            }
            tabs.VolumeChanged += Follow;
            Disposed += (_, _) => tabs.VolumeChanged -= Follow;
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            icon.SetBounds(S(14), (Height - S(30)) / 2, S(30), S(30));
            name.SetBounds(S(56), S(8), Width - S(56) - S(110), S(20));
            slider.SetBounds(S(52), S(28), Width - S(52) - S(110), S(26));
            value.SetBounds(Width - S(104), 0, S(50), Height);
            play.SetBounds(Width - S(48), (Height - S(36)) / 2, S(36), S(36));
        }
    }

    /// <summary>Volume général.</summary>
    sealed class MasterCard : Card
    {
        readonly VolumeModule m;
        readonly GlyphButton mute = new(Glyphs.Volume3) { GlyphPx = 18 };
        readonly Slider slider = new();
        readonly TextLabel value = new() { AlignRight = true, Bold = true };
        readonly TextLabel label = new("Volume général") { Px = 12, Sub = true };

        public MasterCard(VolumeModule m)
        {
            this.m = m;
            foreach (var c in new Control[] { mute, slider, value, label }) { c.BackColor = Theme.Card; Controls.Add(c); }
            mute.Click += (_, _) => m.Muted = !m.Muted;
            slider.ValueChanged += v => { m.Master = v; if (m.Muted && v > 0) m.Muted = false; };
            Sync();
        }

        public void Sync()
        {
            int v = m.Master;
            slider.Value = v;
            slider.Dim = m.Muted;
            mute.Glyph = VolumeModule.GlyphFor(v, m.Muted);
            value.Text = v + " %";
        }

        public void UpdatePeak() => slider.Peak = m.Muted ? 0 : m.MasterPeak;

        protected override void OnLayout(LayoutEventArgs e)
        {
            mute.SetBounds(S(12), (Height - S(40)) / 2, S(40), S(40));
            label.SetBounds(S(60), S(8), Width - S(140), S(18));
            slider.SetBounds(S(56), S(26), Width - S(56) - S(70), S(28));
            value.SetBounds(Width - S(66), 0, S(52), Height);
        }
    }

    /// <summary>Une application : icône, nom, curseur avec niveau, bouton muet.</summary>
    sealed class MixerRow : Card
    {
        readonly AppGroup g;
        readonly ImageBox icon = new();
        readonly TextLabel name = new() { Px = 13, Bold = true };
        readonly Slider slider = new();
        readonly GlyphButton mute = new(Glyphs.Volume3);
        readonly TextLabel value = new() { AlignRight = true, Px = 13 };

        public MixerRow(AppGroup g)
        {
            this.g = g;
            foreach (var c in new Control[] { icon, name, slider, mute, value }) { c.BackColor = Theme.Card; Controls.Add(c); }
            icon.Image = g.Icon;
            icon.Glyph = g.IsSystem ? Glyphs.SystemSounds : Glyphs.Music;
            name.Text = g.Name;
            slider.ValueChanged += v => { g.Volume = v; if (g.Muted && v > 0) g.Muted = false; Sync(); };
            mute.Click += (_, _) => { g.Muted = !g.Muted; Sync(); };
            Sync();
        }

        public void Sync()
        {
            int v = g.Volume;
            bool muted = g.Muted;
            slider.Value = v;
            slider.Dim = muted;
            mute.Glyph = VolumeModule.GlyphFor(v, muted);
            value.Text = v + " %";
        }

        public void UpdatePeak() => slider.Peak = g.Muted ? 0 : g.Peak;

        protected override void OnLayout(LayoutEventArgs e)
        {
            icon.SetBounds(S(14), (Height - S(30)) / 2, S(30), S(30));
            name.SetBounds(S(56), S(8), Width - S(56) - S(110), S(20));
            slider.SetBounds(S(52), S(28), Width - S(52) - S(110), S(26));
            value.SetBounds(Width - S(104), 0, S(50), Height);
            mute.SetBounds(Width - S(48), (Height - S(36)) / 2, S(36), S(36));
        }
    }
}

/// <summary>Gros bouton rond (lecture, micro).</summary>
sealed class RoundButton : PaintedControl
{
    string glyph = Glyphs.Play;
    bool hover;
    public Color? Fill { get; set; }
    public Color? Ring { get; set; }
    public Color? GlyphColor { get; set; }
    public float GlyphPx { get; set; } = 20;
    public string Glyph { get => glyph; set { glyph = value; Invalidate(); } }

    public RoundButton() => Cursor = Cursors.Hand;

    protected override void OnPaint(PaintEventArgs e)
    {
        var g = e.Graphics;
        g.Clear(BackColor);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        var r = new RectangleF(1, 1, Width - 3, Height - 3);
        var fill = Fill ?? (Theme.Dark ? Color.Black : Theme.Text);
        if (hover) fill = Color.FromArgb(Math.Min(255, fill.R + 25), Math.Min(255, fill.G + 25), Math.Min(255, fill.B + 25));
        using (var b = new SolidBrush(fill)) g.FillEllipse(b, r);
        if (Ring is Color ring) using (var p = new Pen(ring, S(3))) g.DrawEllipse(p, r.X + S(1.5f), r.Y + S(1.5f), r.Width - S(3), r.Height - S(3));
        Theme.DrawGlyph(g, glyph, Theme.IconFont(GlyphPx, Sc), GlyphColor ?? (Theme.Dark ? Color.White : Theme.Back), ClientRectangle);
    }

    protected override void OnMouseEnter(EventArgs e) { hover = true; Invalidate(); }
    protected override void OnMouseLeave(EventArgs e) { hover = false; Invalidate(); }
}

/// <summary>Image (icône d'appli, pochette) ou glyphe de remplacement.</summary>
sealed class ImageBox : PaintedControl
{
    Image? image;
    public string Glyph { get; set; } = Glyphs.Music;
    public Image? Image { get => image; set { image = value; Invalidate(); } }

    protected override void OnPaint(PaintEventArgs e)
    {
        e.Graphics.Clear(BackColor);
        if (image != null)
        {
            e.Graphics.InterpolationMode = InterpolationMode.HighQualityBicubic;
            e.Graphics.DrawImage(image, ClientRectangle);
        }
        else Theme.DrawGlyph(e.Graphics, Glyph, Theme.IconFont(Height * 0.6f / Sc, Sc), Theme.SubText, ClientRectangle);
    }
}
