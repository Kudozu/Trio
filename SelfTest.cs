namespace Trio;

/// <summary>Vérifications de la logique non triviale : <c>Trio.exe --selftest</c> (code de sortie 0 = OK).</summary>
static class SelfTest
{
    public static int Run()
    {
        int fails = 0;
        void Check(bool ok, string name) { if (!ok) { fails++; Console.Error.WriteLine("ÉCHEC : " + name); } }

        Check(KeyboardHook.Format((int)(Keys.Control | Keys.Alt | Keys.M)) == "Ctrl + Alt + M", "format raccourci");
        Check(KeyboardHook.Format(0) == "Aucun", "raccourci vide");
        Check(KeyboardHook.Format((int)(Keys.Control | Keys.Alt | Keys.D1)) == "Ctrl + Alt + 1", "raccourci chiffre");

        // Placement sur la barre : jamais sur une zone de Windows, au plus près de l'endroit voulu.
        var zones = new List<(int L, int R)> { (100, 200), (300, 400) };
        Check(TaskbarBar.Fit(50, 30, 0, 500, zones) == 50, "placement libre");
        Check(TaskbarBar.Fit(120, 30, 0, 500, zones) == 70, "placement poussé à gauche de la zone");
        Check(TaskbarBar.Fit(185, 30, 0, 500, zones) == 200, "placement poussé à droite de la zone");
        Check(TaskbarBar.Fit(210, 120, 0, 600, zones) == 400, "trou trop étroit : saut après la zone");
        Check(TaskbarBar.Fit(480, 30, 0, 500, zones) == 470, "bord droit de la barre");
        Check(TaskbarBar.Fit(185, 30, 0, 500, zones, -1) == 70, "poussé vers la gauche seulement");
        Check(TaskbarBar.Fit(120, 30, 0, 500, zones, 1) == 200, "poussé vers la droite seulement");
        Check(TaskbarBar.Fit(20, 30, 0, 500, new List<(int L, int R)> { (0, 60) }, -1) == 60, "pas de place à gauche : au plus près");
        // Chaîne collée : un absent garde sa place dans l'ordre (ici « dictate », masqué, entre « player » et « mic »).
        var oldGlue = new Dictionary<string, string> { ["player"] = "c-0", ["dictate"] = "c-195", ["mic"] = "c-255", ["bat"] = "t-0", ["cap"] = "t-60" };
        var newGlue = new Dictionary<string, string> { ["player"] = "c-0", ["mic"] = "c-195", ["cap"] = "t-0" };
        TaskbarBar.KeepAbsentInOrder(newGlue, oldGlue, new() { "player", "mic", "cap" });
        int D(string k) => int.Parse(newGlue[k][2..]);
        Check(D("player") < D("dictate") && D("dictate") < D("mic"), "absent gardé au milieu de sa chaîne");
        Check(D("bat") < D("cap"), "absent en tête : les présents passent derrière");

        Check(HidPP.VoltageToPercent(4200) == 100 && HidPP.VoltageToPercent(3400) == 0, "tension bornes");
        Check(HidPP.VoltageToPercent(3811) == 50 && HidPP.VoltageToPercent(3835) is > 50 and < 60, "tension interpolation");
        Check(HidPP.ParseUnified(new byte[] { 0x11, 1, 4, 0x1A, 73, 4, 0, 0 }) == (73, false), "unified pourcentage");
        Check(HidPP.ParseUnified(new byte[] { 0x11, 1, 4, 0x1A, 0, 2, 1, 0 }) == (20, true), "unified niveau + charge");

        // Choix d'écran : 2 écrans → Masqué, Écran 1, Écran 2, Les deux ; 3 écrans → … Écran 3, Tous.
        // Boutons collés A B C contre les icônes de Windows (à droite, dès 200) : C glissé entre A et B → A C B, toujours collés à 200.
        var grp = new Dictionary<string, (int L, int R)> { ["A"] = (110, 140), ["B"] = (140, 170), ["C"] = (170, 200) };
        var ins = TaskbarBar.Insert("C", 125, 30, grp, new() { (200, 300) }, 6, 0, 1000);
        Check(ins != null && ins["A"] == 110 && ins["C"] == 140 && ins["B"] == 170, "insérer entre deux boutons");
        // Bouton venu d'ailleurs : le groupe s'agrandit du côté libre (gauche), le bord contre Windows ne bouge pas.
        ins = TaskbarBar.Insert("D", 135, 30, grp, new() { (200, 300) }, 6, 0, 1000);
        Check(ins != null && ins["A"] == 80 && ins["D"] == 110 && ins["B"] == 140 && ins["C"] == 170, "groupe qui s'écarte");
        Check(TaskbarBar.Insert("D", 500, 30, grp, new() { (200, 300) }, 6, 0, 1000) == null, "hors du groupe : place libre");

        // Barre cachée : une appli non épinglée de plus = une icône de plus ; groupe centré qui s'élargit des deux côtés.
        var cmp = StringComparer.OrdinalIgnoreCase;
        Check(TaskbarGuess.Delta(new(new[] { "a" }, cmp), new(new[] { "A", "b", "c" }, cmp), new(new[] { "c" }, cmp)) == 1, "icônes estimées");
        Check(TaskbarGuess.Grow((100, 200), 2, 40, 0) == (60, 240) && TaskbarGuess.Grow((10, 200), 2, 40, 0) == (10, 280), "groupe estimé");

        Check(TaskbarGuess.Button("Firefox - 1 fenêtre en cours d'exécution épinglé") == ("Firefox", true)
            && TaskbarGuess.Button("Paint - 1 fenêtre en cours d'exécution") == ("Paint", false)
            && TaskbarGuess.Button("Arke épinglé") == ("Arke", true), "icône épinglée reconnue");

        // Extension Firefox : clé de l'exemple du RFC 6455 ; une page web (Origin https://…) est refusée.
        Check(BrowserTabs.Handshake("GET / HTTP/1.1\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nOrigin: moz-extension://abc\r\n\r\n", out var acc) && acc == "s3pPLMBiTxaQ9kYGzzhZRbK+xOo=", "lien extension");
        Check(!BrowserTabs.Handshake("GET / HTTP/1.1\r\nSec-WebSocket-Key: dGhlIHNhbXBsZSBub25jZQ==\r\nOrigin: https://evil.example\r\n\r\n", out _), "page web refusée");
        Check(BrowserTabs.Parse("{\"type\":\"tabs\",\"tabs\":[{\"id\":3,\"title\":\"A\",\"playing\":true,\"volume\":2}]}"u8.ToArray()) is [{ Id: 3, Playing: true, Volume: 1 }]
            && BrowserTabs.Parse("{\"type\":\"x\"}"u8.ToArray()) == null, "onglets reçus");

        Check(Taskbars.Choices(2).Length == 4 && Taskbars.Choices(3).Length == 5 && Taskbars.Choices(1).Length == 2, "choix d'écrans");
        Check(Taskbars.IndexOf(1, 2) == 1 && Taskbars.IndexOf(2, 2) == 2 && Taskbars.IndexOf(3, 2) == 3 && Taskbars.IndexOf(-1, 3) == 4 && Taskbars.IndexOf(0, 3) == 0, "écran → choix");
        Check(Taskbars.IndexOf(4, 2) == 0 && Taskbars.ValueOf(3, 3) == 4 && Taskbars.ValueOf(4, 3) == -1 && Taskbars.ValueOf(0, 3) == 0, "choix → écran");

        // Autonomie : 80 % → 70 % en 2 h depuis la dernière recharge = 5 %/h, donc 14 h pour les 70 % restants.
        var hist = new List<BatteryHistory.Sample> { new(0, 40), new(60, 80), new(120, 75), new(180, 70) };
        Check(BatteryHistory.HoursLeft(hist, 180) is double hl && Math.Abs(hl - 14) < 0.01, "autonomie depuis la recharge");
        Check(BatteryHistory.HoursLeft(new() { new(0, 80), new(10, 79) }, 10) == null, "autonomie : trop peu de recul");
        Check(BatteryHistory.Format(14) == "~14 h restantes" && BatteryHistory.Format(72) == "~3 j restants", "autonomie : texte");

        // La barre refuse le bouton (ouverture de session) : pas de plantage, et le bouton s'insère à l'essai suivant.
        using (var parent = new Form())
        using (var strip = new TaskbarStrip("test", new TaskbarBar(null!, 0)))
        {
            var items = new List<TaskbarStrip.Item> { new("", null, "test", () => { }, "") };
            TaskbarStrip.ParentForTest = 0xDEAD;
            strip.SetItems(items);
            Check(!strip.IsHandleCreated && strip.StripWidth > 0, "bouton refusé par la barre : pas de plantage");
            TaskbarStrip.ParentForTest = parent.Handle; // fenêtre à nous : la vraie barre refuse les boutons de l'autotest
            strip.SetItems(items);
            Check(strip.IsHandleCreated, "bouton refusé par la barre : nouvel essai");
            TaskbarStrip.ParentForTest = null;
        }

        Console.WriteLine(fails == 0 ? "Tous les tests sont OK" : $"{fails} échec(s)");
        return fails;
    }

    /// <summary>
    /// <c>Trio.exe --appmute-test</c> : enregistre le micro, coupe la session de CE processus, vérifie qu'il ne
    /// reçoit plus que du silence, puis la rétablit. Prouve que couper une appli ne touche pas les autres.
    /// </summary>
    public static int AppMute()
    {
        using var en = new NAudio.CoreAudioApi.MMDeviceEnumerator();
        using var dev = en.GetDefaultAudioEndpoint(NAudio.CoreAudioApi.DataFlow.Capture, NAudio.CoreAudioApi.Role.Console);
        using var cap = new NAudio.CoreAudioApi.WasapiCapture(dev);
        float peak = 0;
        cap.DataAvailable += (_, e) =>
        {
            for (int i = 0; i + 4 <= e.BytesRecorded; i += 4) peak = Math.Max(peak, Math.Abs(BitConverter.ToSingle(e.Buffer, i)));
        };
        float Measure() { peak = 0; Thread.Sleep(1500); return peak; }
        cap.StartRecording();
        Thread.Sleep(500);
        float before = Measure();
        var mgr = dev.AudioSessionManager;
        mgr.RefreshSessions();
        NAudio.CoreAudioApi.AudioSessionControl? mine = null;
        for (int i = 0; i < mgr.Sessions.Count; i++) if (mgr.Sessions[i].GetProcessID == Environment.ProcessId) mine = mgr.Sessions[i];
        if (mine == null) { Console.WriteLine("pas de session micro pour ce processus"); return 1; }
        mine.SimpleAudioVolume.Mute = true;
        Thread.Sleep(300);
        float muted = Measure();
        mine.SimpleAudioVolume.Mute = false;
        Thread.Sleep(300);
        float after = Measure();
        cap.StopRecording();
        Console.WriteLine($"crête avant {before:N5}  coupée {muted:N5}  après {after:N5}");
        return before > 0 && muted < before / 100 ? 0 : 1; // coupé = silence (au plus un reste de tampon)
    }
}
