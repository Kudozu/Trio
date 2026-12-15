using NAudio.CoreAudioApi;

namespace Trio;

sealed class MicFlyout : TabbedFlyout
{

    readonly MicModule m;
    MicCard? mic;
    TestCard? test;
    readonly List<MicAppRow> appRows = new();

    List<string> listening = new();
    readonly WinTimer meter = new() { Interval = 50 };
    readonly WinTimer apps = new() { Interval = 2000 };

    public MicFlyout(MicModule m, TrayApp app)
        : base(Glyphs.Mic, null, "Microphone", new[] { "Microphone", "Dictée", "Réglages" })
    {
        this.m = m;
        m.Changed += () => { UpdateSubtitle(); mic?.Sync(listening); };
        meter.Tick += (_, _) =>
        {
            float peak = 0;
            try { peak = m.Muted ? 0 : m.Device?.AudioMeterInformation.MasterPeakValue ?? 0; } catch { }
            mic?.SetVoice(peak);
            test?.Feed(peak);
            foreach (var r in appRows) r.UpdatePeak();
        };
        apps.Tick += (_, _) => RefreshListening();
    }


    void RefreshListening()
    {
        listening = MicModule.AppsListening();
        UpdateSubtitle();
        mic?.Sync(listening);
    }

    void UpdateSubtitle() =>
        Subtitle.Text = m.Device == null ? "Aucun microphone" : m.Muted ? "Micro coupé"
            : listening.Count == 0 ? "Microphone libre" : "Utilisé par " + string.Join(", ", listening);

    protected override void OnOpening()
    {
        listening = MicModule.AppsListening();
        UpdateSubtitle();
        meter.Start();
        apps.Start();
    }

    protected override void OnHidden()
    {
        meter.Stop();
        apps.Stop();
        test?.Stop();
        mic = null; test = null; appRows.Clear();
        m.ReleaseMicApps();
        base.OnHidden();
    }

    protected override void BuildTab(int tab, List<Control> rows)
    {
        test?.Stop();
        mic = null; test = null; appRows.Clear();
        var s = App.Settings;

        if (tab == 0)
        {
            rows.Add(mic = new MicCard(m, App) { Height = S(256) });
            mic.Sync(listening);
            rows.Add(test = new TestCard(m, this) { Height = S(112) });
            rows.Add(Section("Micro par application"));
            var micApps = m.MicApps();
            if (micApps.Count == 0) rows.Add(Row("Aucune appli n'a encore utilisé le micro", "Lancez Discord, un jeu… : il apparaîtra ici."));
            foreach (var a in micApps)
            {
                var r = new MicAppRow(m, a) { Height = S(76) };
                appRows.Add(r);
                rows.Add(r);
            }
            rows.Add(Section("Tous les microphones de l'ordinateur"));
            var current = m.Device?.ID;
            foreach (var d in App.Audio.List(DataFlow.Capture))
            {
                string id = d.ID, name = d.FriendlyName;
                d.Dispose();
                rows.Add(id == current
                    ? Row(name, null, new TextLabel("★ Par défaut") { Px = 13, Bold = true, Color = Theme.Ok, AlignRight = true, Size = new Size(S(110), S(30)) })
                    : ButtonRow(name, null, "Utiliser", () => PolicyConfig.SetDefault(id)));
            }
            return;
        }

        if (tab == 1)
        {
            rows.Add(Section("Dictée de Windows"));
            rows.Add(ButtonRow("Dictée continue", "Activez-la, puis cliquez dans n'importe quel champ de texte : la dictée de Windows s'y ouvre à chaque fois. Recliquez pour l'arrêter. Aucune IA ne tourne dans " + AppInfo.Name + ".", m.Dictating ? "Arrêter" : "Activer", () => { m.ToggleDictation(); Rebuild(); }));
            rows.Add(HotkeyRow("Raccourci", "Cliquez, puis tapez la combinaison. Un appui ouvre ou ferme la dictée.", s.DictationHotkey, v => { s.DictationHotkey = v; m.UpdateIcon(true); }));
            rows.Add(ToggleRow("Réactiver le micro pour dicter", "S'il était coupé.", s.DictationUnmute, v => s.DictationUnmute = v));
            rows.Add(ButtonRow("Langue et options de la dictée", "Réglées dans Windows.", "Ouvrir", () => Process.Start(new ProcessStartInfo("ms-settings:speech") { UseShellExecute = true })));
            return;
        }

        rows.Add(Section("Raccourci micro"));
        rows.Add(HotkeyRow("Raccourci", "Cliquez, puis tapez la combinaison.", s.MicHotkey, v => { s.MicHotkey = v; m.UpdateIcon(true); }));
        rows.Add(ChoiceRow("Mode", null, new[] { "Couper / réactiver", "Appuyer pour parler", "Appuyer pour couper" }, s.MicMode, v => { s.MicMode = v; if (v == 1) m.SetMute(true, false); }));
        rows.Add(ChoiceRow("Clic sur l'icône", null, new[] { "Couper / réactiver", "Ouvrir ce panneau" }, s.MicLeftClick, v => s.MicLeftClick = v));
        rows.Add(Section("Barre des tâches"));
        rows.Add(ScreenRow("Bouton micro", "Couper / réactiver. Glissez-le pour le déplacer.", "mic"));
        rows.Add(ToggleRow("Montrer quand je parle", "Une petite barre bouge sous le bouton micro (micro actif seulement).", s.TaskbarMicLevel, v => { s.TaskbarMicLevel = v; App.Taskbar.Refresh(); }));
        rows.Add(ScreenRow("Bouton dictée", "Dictée continue de Windows.", "dictate"));
        rows.Add(Section("Automatique"));
        rows.Add(ToggleRow("Couper le micro au démarrage", null, s.MicMuteOnStartup, v => s.MicMuteOnStartup = v));
        rows.Add(ToggleRow("Couper quand le PC est verrouillé", null, s.MicMuteOnLock, v => s.MicMuteOnLock = v));
        rows.Add(ToggleRow("Réactiver au déverrouillage", null, s.MicUnmuteOnUnlock, v => s.MicUnmuteOnUnlock = v));
        rows.Add(StepperRow("Couper après inactivité", null, 0, 240, 5, s.MicAfkMinutes, " min", v => { s.MicAfkMinutes = v; m.ApplySettings(); }));
        rows.Add(ToggleRow("Couper tous les micros", "Pas seulement celui par défaut.", s.MicAllDevices, v => s.MicAllDevices = v));
        rows.Add(ToggleRow("Son de confirmation", null, s.MicSoundFeedback, v => s.MicSoundFeedback = v));
        rows.Add(Section("Indicateur à l'écran"));
        rows.Add(ToggleRow("Afficher l'indicateur", "Pastille visible par-dessus les jeux et les fenêtres.", s.OverlayEnabled, v => { s.OverlayEnabled = v; m.ApplySettings(); }));
        rows.Add(ToggleRow("Seulement quand le micro est coupé", null, s.OverlayOnlyMuted, v => { s.OverlayOnlyMuted = v; m.ApplySettings(); }));
        rows.Add(ChoiceRow("Position", null, new[] { "En haut à gauche", "En haut à droite", "En bas à gauche", "En bas à droite", "En haut au centre" }, s.OverlayPosition, v => { s.OverlayPosition = v; m.ApplySettings(); }));
        GeneralRows(rows);
    }

    /// <summary>Grande carte : bouton rond, état, volume, niveau de la voix.</summary>
    sealed class MicCard : Card
    {
        readonly MicModule m;
        readonly TrayApp app;
        readonly RoundButton button = new() { GlyphPx = 34 };
        readonly TextLabel title = new() { Px = 22, Bold = true };
        readonly TextLabel desc = new() { Px = 13, Sub = true, Wrap = true };
        readonly TextLabel device = new() { Px = 13, Sub = true };
        readonly TextLabel volLabel = new("Volume") { Px = 13, Sub = true }, voiceLabel = new("Votre voix") { Px = 13, Sub = true };
        readonly Slider volume = new();
        readonly LevelBar voice = new();
        readonly TextLabel volValue = new() { Px = 13, Bold = true, AlignRight = true }, voiceValue = new() { Px = 13, Bold = true, AlignRight = true };

        public MicCard(MicModule m, TrayApp app)
        {
            this.m = m;
            this.app = app;
            foreach (var c in new Control[] { button, title, desc, device, volLabel, voiceLabel, volume, voice, volValue, voiceValue }) { c.BackColor = Theme.Card; Controls.Add(c); }
            button.Click += (_, _) => m.ToggleMute();
            volume.ValueChanged += v => { m.Volume = v; volValue.Text = v + " %"; };
        }

        public void Sync(List<string> listening)
        {
            bool muted = m.Muted, none = m.Device == null;
            button.Glyph = muted || none ? Glyphs.MicOff : Glyphs.Mic;
            button.Fill = Theme.Back;
            button.Ring = muted || none ? Theme.Danger : Theme.Ok; // vert = actif, comme sur la barre des tâches
            button.GlyphColor = muted || none ? Theme.Danger : Theme.Text;
            title.Text = none ? "Aucun microphone" : muted ? "Micro coupé" : "Microphone prêt";
            string who = listening.Count == 0 ? "Aucune app n'écoute." : string.Join(", ", listening) + (listening.Count > 1 ? " écoutent." : " écoute.");
            desc.Text = muted
                ? $"Personne ne vous entend. Réactivez-le d'un clic ici, sur la barre ou avec {KeyboardHook.Format(app.Settings.MicHotkey)}."
                : $"{who} Coupez le micro d'un clic ici, sur la barre ou avec {KeyboardHook.Format(app.Settings.MicHotkey)}.";
            device.Text = "🎙  " + (m.Device?.FriendlyName ?? "—");
            int v = m.Volume;
            volume.Value = v;
            volume.Dim = muted;
            volValue.Text = v + " %";
        }

        public void SetVoice(float peak)
        {
            voice.Value = peak;
            voiceValue.Text = (int)(peak * 100) + " %";
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            int p = S(20), b = S(104);
            button.SetBounds(p, p, b, b);
            int tx = p + b + S(20), tw = Width - tx - p;
            title.SetBounds(tx, p, tw, S(30));
            desc.SetBounds(tx, p + S(36), tw, S(56));
            device.SetBounds(tx, p + S(96), tw, S(20));
            int y = p + b + S(40);
            volLabel.SetBounds(p, y, S(90), S(24));
            volume.SetBounds(p + S(90), y, Width - p * 2 - S(150), S(24));
            volValue.SetBounds(Width - p - S(56), y, S(56), S(24));
            y += S(36);
            voiceLabel.SetBounds(p, y, S(90), S(24));
            voice.SetBounds(p + S(100), y, Width - p * 2 - S(170), S(24));
            voiceValue.SetBounds(Width - p - S(56), y, S(56), S(24));
        }
    }

    /// <summary>Test du micro de 3 secondes avec verdict.</summary>
    sealed class TestCard : Card
    {
        readonly MicModule m;
        readonly TextLabel title = new("🎙  Testez votre micro") { Px = 14, Bold = true };
        readonly TextLabel hint = new("Cliquez sur le bouton pour lancer un test rapide.") { Px = 12, Sub = true };
        readonly GlyphButton start;
        readonly LevelBar bar = new();
        WasapiCapture? capture;
        long startedAt;
        float max;

        public TestCard(MicModule m, MicFlyout f)
        {
            this.m = m;
            start = new GlyphButton("", "Tester le micro (3 s)") { Filled = true, TextPx = 13, BackColor = Theme.Card };
            foreach (var c in new Control[] { title, hint, bar }) { c.BackColor = Theme.Card; Controls.Add(c); }
            Controls.Add(start);
            start.Click += (_, _) => Start();
        }

        void Start()
        {
            if (capture != null || m.Device == null) return;
            try
            {
                capture = new WasapiCapture(m.Device); // le niveau n'est mesuré que si le micro est ouvert
                capture.StartRecording();
                startedAt = Environment.TickCount64;
                max = 0;
                hint.Text = "Parlez normalement…";
            }
            catch { Stop(); hint.Text = "Impossible d'ouvrir le micro."; }
        }

        public void Feed(float peak)
        {
            if (capture == null) return;
            max = Math.Max(max, peak);
            float t = (Environment.TickCount64 - startedAt) / 3000f;
            bar.Value = t;
            if (t < 1) return;
            Stop();
            int pct = (int)(max * 100);
            hint.Text = m.Muted ? "Le micro est coupé : réactivez-le pour tester."
                : pct < 5 ? "Aucun son détecté : vérifiez que c'est le bon micro."
                : pct < 20 ? $"Son faible ({pct} %) : rapprochez-vous ou montez le volume."
                : $"Parfait, votre micro fonctionne (niveau max {pct} %).";
        }

        public void Stop()
        {
            try { capture?.StopRecording(); } catch { }
            capture?.Dispose();
            capture = null;
        }

        protected override void OnLayout(LayoutEventArgs e)
        {
            int p = S(20);
            int bw = TextRenderer.MeasureText(start.Text, Theme.TextFont(13, Sc)).Width + S(24);
            start.SetBounds(Width - p - bw, S(16), bw, S(36));
            title.SetBounds(p, S(16), Width - p * 2 - bw - S(10), S(36));
            hint.SetBounds(p, S(58), Width - p * 2, S(20));
            bar.SetBounds(p, S(82), Width - p * 2, S(16));
        }
    }

    /// <summary>Une appli du micro : icône, nom, état, volume (avec le niveau de votre voix) et interrupteur.</summary>
    sealed class MicAppRow : Card
    {
        readonly MicModule m;
        readonly MicModule.MicApp a;
        readonly ImageBox icon = new() { Glyph = Glyphs.Mic };
        readonly TextLabel name = new() { Px = 13, Bold = true };
        readonly TextLabel state = new() { Px = 12, Bold = true };
        readonly Slider slider = new();
        readonly TextLabel value = new() { AlignRight = true, Px = 13 };
        readonly Toggle toggle;

        public MicAppRow(MicModule m, MicModule.MicApp a)
        {
            (this.m, this.a) = (m, a);
            toggle = new Toggle(a.Enabled);
            foreach (var c in new Control[] { icon, name, state, slider, value, toggle }) { c.BackColor = Theme.Card; Controls.Add(c); }
            icon.Image = a.Icon;
            name.Text = a.Name;
            slider.ValueChanged += v => { m.SetAppVolume(a, v); value.Text = v + " %"; };
            toggle.Toggled += on => { m.SetAppEnabled(a, on); Sync(); };
            Sync();
        }

        void Sync()
        {
            bool on = a.Enabled;
            state.Text = on ? (a.Active ? "Activé · vous entend" : "Activé") : "Désactivé";
            state.Color = on ? Theme.Ok : Theme.Danger;
            state.Invalidate();
            slider.Value = a.Volume;
            slider.Dim = !on;
            value.Text = a.Volume + " %";
        }

        public void UpdatePeak() => slider.Peak = a.Peak;

        protected override void OnLayout(LayoutEventArgs e)
        {
            icon.SetBounds(S(14), (Height - S(30)) / 2, S(30), S(30));
            int right = Width - S(70);
            name.SetBounds(S(56), S(10), right - S(56) - S(150), S(20));
            state.SetBounds(right - S(150), S(10), S(150) - S(8), S(20));
            state.AlignRight = true;
            slider.SetBounds(S(52), S(36), right - S(52) - S(58), S(26));
            value.SetBounds(right - S(56), S(36), S(50), S(26));
            toggle.SetBounds(Width - S(60), (Height - S(26)) / 2, S(46), S(26));
        }
    }
}
