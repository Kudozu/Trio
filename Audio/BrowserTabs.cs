using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Trio;

/// <summary>
/// Onglets de Firefox qui jouent du son, reçus de l'extension « Trio » (dossier firefox/).
/// Lien WebSocket sur 127.0.0.1 seulement ; refusé si la demande ne vient pas d'une extension (en-tête Origin).
/// </summary>
sealed class BrowserTabs : IDisposable
{
    public const int Port = 47321; // shortcut: port fixe ; si une autre appli le prend, l'extension ne se connecte pas
    public sealed record Tab(int Id, string Title, bool Playing, double Volume);

    readonly SynchronizationContext ui;
    readonly TcpListener listener = new(IPAddress.Loopback, Port);
    readonly CancellationTokenSource stop = new();
    WebSocket? ws;

    public List<Tab> Tabs { get; private set; } = new();
    public bool Connected => ws?.State == WebSocketState.Open;
    /// <summary>Liste d'onglets, titres ou lecture changés (pas le volume : le curseur qu'on tire ne doit pas être reconstruit).</summary>
    public event Action? Changed;
    /// <summary>Seul le volume d'un ou plusieurs onglets a changé (dans Firefox ou depuis Trio) : les curseurs suivent sans reconstruire.</summary>
    public event Action? VolumeChanged;

    public BrowserTabs(SynchronizationContext ui)
    {
        this.ui = ui;
        try { listener.Start(); _ = AcceptLoop(); }
        catch (SocketException) { } // port déjà pris : pas d'onglets, le reste de Trio marche
    }

    async Task AcceptLoop()
    {
        while (!stop.IsCancellationRequested)
        {
            TcpClient client;
            try { client = await listener.AcceptTcpClientAsync(stop.Token); }
            catch { return; }
            _ = Serve(client);
        }
    }

    async Task Serve(TcpClient client)
    {
        using var _ = client;
        try
        {
            var stream = client.GetStream();
            var head = await ReadHead(stream);
            if (head == null || !Handshake(head, out var accept)) return;
            var reply = "HTTP/1.1 101 Switching Protocols\r\nUpgrade: websocket\r\nConnection: Upgrade\r\nSec-WebSocket-Accept: " + accept + "\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(reply), stop.Token);
            var socket = WebSocket.CreateFromStream(stream, new WebSocketCreationOptions { IsServer = true, KeepAliveInterval = TimeSpan.FromSeconds(30) });
            var old = ws;
            ws = socket;
            old?.Abort(); // une seule extension à la fois : la dernière connectée
            Post(() => Changed?.Invoke());
            await Receive(socket);
        }
        catch { }
        finally { Post(() => { if (ws == null || ws.State != WebSocketState.Open) { ws = null; Set(new()); } }); }
    }

    /// <summary>En-têtes HTTP de la demande (4 Ko au plus).</summary>
    static async Task<string?> ReadHead(NetworkStream s)
    {
        var buf = new byte[4096];
        int n = 0;
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        while (n < buf.Length)
        {
            int r = await s.ReadAsync(buf.AsMemory(n), cts.Token);
            if (r == 0) return null;
            n += r;
            var text = Encoding.ASCII.GetString(buf, 0, n);
            if (text.Contains("\r\n\r\n")) return text;
        }
        return null;
    }

    /// <summary>Vérifie que c'est une demande WebSocket venant d'une extension ; calcule la clé de réponse.</summary>
    public static bool Handshake(string head, out string accept)
    {
        accept = "";
        string? key = null, origin = null;
        foreach (var line in head.Split("\r\n"))
        {
            int i = line.IndexOf(':');
            if (i <= 0) continue;
            var name = line[..i].Trim();
            var value = line[(i + 1)..].Trim();
            if (name.Equals("Sec-WebSocket-Key", StringComparison.OrdinalIgnoreCase)) key = value;
            else if (name.Equals("Origin", StringComparison.OrdinalIgnoreCase)) origin = value;
        }
        // Une page web ne peut pas mentir sur son Origin : seules les extensions ont « moz-extension:// ».
        if (key == null || origin == null || !origin.StartsWith("moz-extension://", StringComparison.Ordinal)) return false;
        accept = Convert.ToBase64String(SHA1.HashData(Encoding.ASCII.GetBytes(key + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11")));
        return true;
    }

    async Task Receive(WebSocket socket)
    {
        var buf = new byte[64 * 1024];
        var msg = new MemoryStream();
        while (socket.State == WebSocketState.Open)
        {
            var r = await socket.ReceiveAsync(buf, stop.Token);
            if (r.MessageType == WebSocketMessageType.Close) return;
            msg.Write(buf, 0, r.Count);
            if (msg.Length > 1 << 20) return; // message anormalement gros : on coupe
            if (!r.EndOfMessage) continue;
            var tabs = Parse(msg.ToArray());
            msg.SetLength(0);
            if (tabs != null) Post(() => Set(tabs));
        }
    }

    public static List<Tab>? Parse(byte[] json)
    {
        try
        {
            using var doc = JsonDocument.Parse(json);
            if (doc.RootElement.GetProperty("type").GetString() != "tabs") return null;
            var list = new List<Tab>();
            foreach (var t in doc.RootElement.GetProperty("tabs").EnumerateArray())
                list.Add(new Tab(t.GetProperty("id").GetInt32(), t.GetProperty("title").GetString() ?? "", t.GetProperty("playing").GetBoolean(),
                    Math.Clamp(t.GetProperty("volume").GetDouble(), 0, 1)));
            return list;
        }
        catch { return null; }
    }

    void Set(List<Tab> tabs)
    {
        bool same = tabs.Count == Tabs.Count && tabs.Zip(Tabs).All(p => p.First with { Volume = 0 } == p.Second with { Volume = 0 });
        Tabs = tabs;
        if (!same) Changed?.Invoke();
        else VolumeChanged?.Invoke();
    }

    /// <summary>Ouvre l'extension signée (jointe à chaque version sur GitHub) dans Firefox, qui propose de l'ajouter.</summary>
    public static void Install()
    {
        // shortcut: chaque release GitHub doit contenir trio-tabs.xpi, sinon « latest » ne la trouve pas
        const string url = "https://github.com/Kudozu/Trio/releases/latest/download/trio-tabs.xpi";
        try { Process.Start(new ProcessStartInfo("firefox.exe", url) { UseShellExecute = true }); }
        catch { try { Process.Start(new ProcessStartInfo(url) { UseShellExecute = true }); } catch { } }
    }

    /// <summary>Demande la liste à jour (panneau qui s'ouvre) : pas d'attente du prochain changement.</summary>
    public void RequestList() => Send(new { cmd = "list" });
    public void Toggle(int tab) => Send(new { cmd = "toggle", tab });
    public void Focus(int tab) => Send(new { cmd = "focus", tab });
    public void SetVolume(int tab, int percent) => Send(new { cmd = "volume", tab, volume = percent / 100.0 });

    readonly SemaphoreSlim sending = new(1, 1); // un WebSocket n'accepte qu'un envoi à la fois : le curseur tiré en fait beaucoup

    async void Send(object m)
    {
        var s = ws;
        if (s?.State != WebSocketState.Open) return;
        var bytes = JsonSerializer.SerializeToUtf8Bytes(m);
        await sending.WaitAsync();
        try { await s.SendAsync(bytes, WebSocketMessageType.Text, true, stop.Token); }
        catch { }
        finally { sending.Release(); }
    }

    void Post(Action a) => ui.Post(_ => a(), null);

    public void Dispose()
    {
        stop.Cancel();
        try { listener.Stop(); } catch { }
        ws?.Abort();
    }
}
