using System.Text;
using Microsoft.Win32.SafeHandles;

namespace Trio;

/// <summary>
/// Batterie des appareils Logitech (dongle Lightspeed/Unifying/Bolt, filaire ou Bluetooth)
/// via le protocole public HID++ 2.0 : features 0x1004 (Unified Battery), 0x1000 (niveau) et 0x1001 (tension).
/// </summary>
static class HidPP
{
    /// <summary>Nom donné quand le nom de l'appareil n'a pas pu être lu (lecture interrompue).</summary>
    public const string UnnamedName = "Appareil Logitech", Unnamed = "hidpp:" + UnnamedName;
    public sealed record Device(string Name, int Percent, bool Charging, string Glyph, string Via);

    const byte LongReport = 0x11, SwId = 0x0A;
    const int TimeoutMs = 300;
    public static Action<string>? Log;

    public static List<Device> ReadAll()
    {
        var found = new List<Device>();
        foreach (var (path, usage) in LongCollections())
        {
            try
            {
                Log?.Invoke("collection " + path);
                using var fs = Open(path);
                Log?.Invoke(fs == null ? "  ouverture impossible : " + Marshal.GetLastWin32Error() : "  ouverte");
                if (fs == null) continue;
                // 0xFF = appareil branché directement ; 1..6 = appareils appairés à un récepteur.
                string pid = path.ToLowerInvariant();
                string receiver = pid.Contains("pid_c52b") || pid.Contains("pid_c532") ? "Unifying" : pid.Contains("pid_c548") ? "Bolt" : "Lightspeed";
                var direct = ReadDevice(fs, 0xFF, usage == 0x0202 ? "Bluetooth" : "USB");
                if (direct != null) { found.Add(direct); continue; }
                for (byte i = 1; i <= 6; i++)
                    if (ReadDevice(fs, i, receiver) is { } d) found.Add(d);
            }
            catch (Exception ex) { Debug.WriteLine(ex); }
        }
        return found.GroupBy(d => d.Name).Select(g => g.First()).ToList();
    }

    static Device? ReadDevice(FileStream fs, byte idx, string via)
    {
        int? pct = null;
        bool charging = false;

        if (FeatureIndex(fs, idx, 0x1004) is byte unified && Request(fs, idx, unified, 1) is { } u)
            (pct, charging) = ParseUnified(u);
        else if (FeatureIndex(fs, idx, 0x1000) is byte level && Request(fs, idx, level, 0) is { } l)
            (pct, charging) = (l[4], l[6] is 1 or 2);
        else if (FeatureIndex(fs, idx, 0x1001) is byte volt && Request(fs, idx, volt, 0) is { } v)
            (pct, charging) = (VoltageToPercent(v[4] << 8 | v[5]), (v[6] & 0x80) != 0);
        if (pct == null) return null;

        string name = UnnamedName;
        string glyph = Glyphs.Mouse;
        if (FeatureIndex(fs, idx, 0x0005) is byte nameFeat && Request(fs, idx, nameFeat, 0) is { } c)
        {
            int len = c[4];
            var sb = new StringBuilder();
            while (sb.Length < len && Request(fs, idx, nameFeat, 1, (byte)sb.Length) is { } chunk)
            {
                int before = sb.Length;
                for (int k = 4; k < chunk.Length && sb.Length < len && chunk[k] != 0; k++) sb.Append((char)chunk[k]);
                if (sb.Length == before) break;
            }
            if (sb.Length > 0) name = sb.ToString().Trim();
            if (Request(fs, idx, nameFeat, 2) is { } t)
                glyph = t[4] switch { 0 or 2 => Glyphs.Keyboard, 3 or 4 or 5 => Glyphs.Mouse, 8 => Glyphs.Headphones, _ => Glyphs.Mouse };
        }
        // Sans nom, ce n'est pas un appareil à batterie : un clavier filaire (G413…) répond parfois n'importe quoi.
        if (name == UnnamedName) { Log?.Invoke("  sans nom : ignoré"); return null; }
        return new Device(name, Math.Clamp(pct.Value, 0, 100), charging, glyph, via);
    }

    /// <summary>Unified Battery (0x1004), fonction get_status : pourcentage, sinon niveau approximatif.</summary>
    public static (int pct, bool charging) ParseUnified(byte[] r)
    {
        int soc = r[4], levels = r[5], status = r[6];
        if (soc == 0) soc = (levels & 8) != 0 ? 100 : (levels & 4) != 0 ? 60 : (levels & 2) != 0 ? 20 : (levels & 1) != 0 ? 5 : 0;
        return (soc, status is 1 or 2 or 3);
    }

    /// <summary>Courbe de décharge d'une batterie Li-ion 1 cellule (tension en mV → %).</summary>
    public static int VoltageToPercent(int mv)
    {
        int[] v = { 4186, 4067, 3989, 3922, 3859, 3811, 3778, 3751, 3717, 3671, 3646, 3579, 3500 };
        int[] p = { 100, 90, 80, 70, 60, 50, 40, 30, 20, 10, 5, 2, 0 };
        if (mv >= v[0]) return 100;
        for (int i = 1; i < v.Length; i++)
            if (mv >= v[i]) return p[i] + (p[i - 1] - p[i]) * (mv - v[i]) / (v[i - 1] - v[i]);
        return 0;
    }

    static byte? FeatureIndex(FileStream fs, byte idx, ushort feature)
    {
        var r = Request(fs, idx, 0x00, 0, (byte)(feature >> 8), (byte)feature);
        return r == null || r[4] == 0 ? null : r[4];
    }

    static byte[]? Request(FileStream fs, byte idx, byte feat, int fn, params byte[] args)
    {
        var tx = new byte[20];
        tx[0] = LongReport; tx[1] = idx; tx[2] = feat; tx[3] = (byte)(fn << 4 | SwId);
        args.CopyTo(tx, 4);
        fs.Write(tx);
        Log?.Invoke($"  -> {Convert.ToHexString(tx, 0, 7)}");

        var rx = new byte[20];
        long deadline = Environment.TickCount64 + TimeoutMs;
        while (true)
        {
            long left = deadline - Environment.TickCount64;
            if (left <= 0) return null;
            int n;
            using (var cts = new CancellationTokenSource((int)left))
            {
                try { n = fs.ReadAsync(rx, cts.Token).AsTask().GetAwaiter().GetResult(); }
                catch (OperationCanceledException) { return null; }
            }
            Log?.Invoke($"  <- {Convert.ToHexString(rx, 0, Math.Min(n, 8))}");
            if (n < 7 || rx[1] != idx) continue;
            if (rx[2] == 0xFF && rx[3] == feat && rx[4] == tx[3]) return null;   // erreur HID++ 2.0
            if (rx[2] == feat && rx[3] == tx[3]) return (byte[])rx.Clone();     // notre réponse (pas une notification)
        }
    }

    static FileStream? Open(string path)
    {
        var h = CreateFile(path, 0xC0000000 /* lecture + écriture */, 3 /* partage */, IntPtr.Zero, 3 /* OPEN_EXISTING */, 0x40000000 /* OVERLAPPED */, IntPtr.Zero);
        if (h.IsInvalid) { h.Dispose(); return null; }
        return new FileStream(h, FileAccess.ReadWrite, 0, isAsync: true);
    }

    /// <summary>Collections HID Logitech "longues" (rapport 0x11, 20 octets) : page 0xFF00 ou 0xFF43.</summary>
    public static IEnumerable<(string path, ushort usage)> LongCollections()
    {
        HidD_GetHidGuid(out var guid);
        if (CM_Get_Device_Interface_List_Size(out int size, ref guid, null, 0) != 0 || size <= 1) yield break;
        var buf = new char[size];
        if (CM_Get_Device_Interface_List(ref guid, null, buf, size, 0) != 0) yield break;
        foreach (var path in new string(buf).Split('\0', StringSplitOptions.RemoveEmptyEntries))
        {
            if (!path.Contains("vid_046d", StringComparison.OrdinalIgnoreCase)) continue;
            using var h = CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);
            if (h.IsInvalid || !HidD_GetPreparsedData(h, out var pp)) { Log?.Invoke("illisible " + path); continue; }
            try
            {
                if (HidP_GetCaps(pp, out var caps) != 0x110000 /* HIDP_STATUS_SUCCESS */) continue;
                Log?.Invoke($"caps {caps.UsagePage:X4}/{caps.Usage:X4} in={caps.InputReportByteLength} out={caps.OutputReportByteLength} {path}");
                bool isLong = caps.UsagePage is 0xFF00 or 0xFF43 && (caps.Usage & 0xFF) == 0x02; // 0x0002, 0x0202 (BT), 0x0302 (récepteurs récents)
                if (isLong && caps.OutputReportByteLength == 20) yield return (path, caps.Usage);
            }
            finally { HidD_FreePreparsedData(pp); }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    struct HIDP_CAPS
    {
        public ushort Usage, UsagePage, InputReportByteLength, OutputReportByteLength, FeatureReportByteLength;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 27)] public ushort[] Rest;
    }

    [DllImport("hid.dll")] static extern void HidD_GetHidGuid(out Guid guid);
    [DllImport("hid.dll")] static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr pp);
    [DllImport("hid.dll")] static extern bool HidD_FreePreparsedData(IntPtr pp);
    [DllImport("hid.dll")] static extern int HidP_GetCaps(IntPtr pp, out HIDP_CAPS caps);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_List_Size(out int len, ref Guid cls, string? deviceId, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode)]
    static extern int CM_Get_Device_Interface_List(ref Guid cls, string? deviceId, char[] buffer, int len, int flags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disposition, uint flags, IntPtr template);
}
