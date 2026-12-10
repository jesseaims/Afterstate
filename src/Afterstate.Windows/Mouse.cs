using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Afterstate.Core;
using Microsoft.Win32.SafeHandles;

namespace Afterstate.Windows;

// ---- Velocità del puntatore di Windows ------------------------------------------------

public sealed class PointerSpeedAdapter : IResourceAdapter
{
    public const string KindId = "pointer.speed";
    public string Kind => KindId;

    public Task<JsonNode> ReadAsync(string id, CancellationToken ct) =>
        SystemParametersInfoGet(0x70, 0, out int speed, 0) ? Task.FromResult<JsonNode>(JsonValue.Create(speed)) : throw new ActionException(L.T("Velocità del puntatore non leggibile"));

    // Ultimo argomento 0: il valore non viene scritto nel profilo utente, quindi non sopravvive a un riavvio.
    public Task ApplyAsync(string id, JsonNode value, CancellationToken ct) =>
        SystemParametersInfoSet(0x71, 0, int.Parse(value.ToString()), 0) ? Task.CompletedTask : throw new ActionException(L.T("Windows ha rifiutato la velocità del puntatore"));

    public bool AreEqual(JsonNode a, JsonNode b) => a.ToString() == b.ToString();
    public string Format(JsonNode value) => $"{value} / 20";
    public string DescribeResource(string id) => L.T("Velocità puntatore");

    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)] private static extern bool SystemParametersInfoGet(uint action, uint param, out int value, uint ini);
    [DllImport("user32.dll", EntryPoint = "SystemParametersInfoW", SetLastError = true)] private static extern bool SystemParametersInfoSet(uint action, uint param, nint value, uint ini);
}

public sealed class PointerSpeedAction : ISettingHandler
{
    public string Type => "pointer.speed";
    public string Category => "Mouse";
    public string Title => L.T("Velocità del puntatore di Windows");
    public string ShortTitle => L.T("Velocità puntatore");
    public bool WindowsNative => true;
    public IEnumerable<string> Touches(JsonObject p, Profile _) => [Type];
    public string Help => L.T("È il cursore delle Impostazioni di Windows (1–20, predefinito 10). Non cambia i DPI del mouse e i giochi con input grezzo la ignorano.");
    public bool RequiresReview => false;
    public bool Experimental => false;
    public IReadOnlyList<ParamSpec> Specs => [new("speed", L.T("Velocità (1–20)"), ParamKind.Integer) { Required = true, Default = 10, Min = 1, Max = 20 }];
    public IEnumerable<string> ValidateExtra(JsonObject p) => [];
    public ActionSummary Describe(JsonObject p) => new("Windows", $"{p.Int("speed")} / 20");
    public Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ResourceTarget>>([new(new(PointerSpeedAdapter.KindId, "windows"), JsonValue.Create(p.Int("speed")))]);
}

// ---- DPI hardware Razer -----------------------------------------------------------------

/// <summary>
/// Protocollo HID documentato dal progetto OpenRazer. I DPI sono
/// temporanei (NOSTORE): la memoria del mouse non viene toccata.
/// </summary>
public static class RazerMouse
{
    private const int ReportLength = 91;
    private static readonly object Gate = new();
    private static (string Path, byte Transaction, string Name)? _device;

    /// <summary>Nome del mouse che risponde al comando DPI, oppure null.</summary>
    public static string? Detect()
    {
        lock (Gate)
            try { return Find()?.Name; } catch (ResourceUnavailableException) { return null; }
    }

    public static (int X, int Y) Read()
    {
        lock (Gate)
        {
            var d = Find() ?? throw NotFound();
            return Query(d) ?? Retry(() => Query(Find() ?? throw NotFound()));
        }
    }

    /// <summary>Un solo tentativo sul mouse già trovato: se sta dormendo non risponde e non va cercato ogni volta.</summary>
    public static (int X, int Y)? Probe()
    {
        lock (Gate) return _device is { } d ? Query(d) : null;
    }

    public static void Write(int x, int y)
    {
        lock (Gate)
        {
            byte[] args = [0x00, (byte)(x >> 8), (byte)x, (byte)(y >> 8), (byte)y, 0, 0];
            Retry<int>(() =>
            {
                var d = Find() ?? throw NotFound();
                return Send(d.Path, d.Transaction, 0x05, args) is { } r && r[0] == 0x02 ? 0 : null;
            });
        }
    }

    private static ResourceUnavailableException NotFound() => new(L.T("Nessun mouse Razer compatibile risponde (spento, scollegato o modello non supportato)"));

    /// <summary>Un mouse wireless a riposo può ignorare i primi comandi.</summary>
    private static T Retry<T>(Func<T?> f) where T : struct
    {
        for (int i = 0; i < 4; i++)
        {
            if (f() is { } ok) return ok;
            _device = null;
            Thread.Sleep(100);
        }
        throw new ResourceUnavailableException(L.T("Il mouse Razer non ha risposto"));
    }

    private static (int, int)? Query((string Path, byte Transaction, string Name) d) =>
        Send(d.Path, d.Transaction, 0x85, [0]) is { } r && r[0] == 0x02 ? (r[9] << 8 | r[10], r[11] << 8 | r[12]) : null;

    private static (string Path, byte Transaction, string Name)? Find()
    {
        if (_device is not null) return _device;
        foreach (var path in HidPaths().Where(p => p.Contains("vid_1532", StringComparison.OrdinalIgnoreCase)))
        {
            using var h = Open(path);
            if (h.IsInvalid || FeatureLength(h) != ReportLength) continue;
            foreach (byte t in new byte[] { 0x1F, 0xFF, 0x3F, 0x9F })
                if (Send(path, t, 0x85, [0]) is { } r && r[0] == 0x02)
                {
                    var name = new byte[254];
                    var text = HidD_GetProductString(h, name, name.Length) ? System.Text.Encoding.Unicode.GetString(name).Split('\0')[0] : "";
                    _device = (path, t, text.Length > 0 ? text : L.T("Mouse Razer"));
                    return _device;
                }
        }
        return null;
    }

    /// <summary>Classe 0x04 (DPI). Restituisce i 90 byte di risposta solo se appartengono a questo comando.</summary>
    private static byte[]? Send(string path, byte transaction, byte command, byte[] args)
    {
        using var h = Open(path);
        if (h.IsInvalid) return null;
        var r = new byte[ReportLength];
        (r[2], r[6], r[7], r[8]) = (transaction, 0x07, 0x04, command);
        args.CopyTo(r, 9);
        for (int i = 3; i < 89; i++) r[89] ^= r[i];
        if (!HidD_SetFeature(h, r, r.Length)) return null;
        for (int i = 0; i < 10; i++)
        {
            Thread.Sleep(15);
            var resp = new byte[ReportLength];
            if (!HidD_GetFeature(h, resp, resp.Length)) return null;
            // Synapse può usare lo stesso canale: ignora le risposte altrui.
            if (resp[1] is 0x00 or 0x01 || resp[7] != 0x04 || resp[8] != command) continue;
            return resp[1..];
        }
        return null;
    }

    // Accesso 0: i report "feature" non richiedono lettura/scrittura, così si evita il conflitto con altri programmi.
    private static SafeFileHandle Open(string path) => CreateFile(path, 0, 3, IntPtr.Zero, 3, 0, IntPtr.Zero);

    private static int FeatureLength(SafeFileHandle h)
    {
        if (!HidD_GetPreparsedData(h, out var data)) return -1;
        try { var caps = new byte[64]; HidP_GetCaps(data, caps); return BitConverter.ToUInt16(caps, 8); }
        finally { HidD_FreePreparsedData(data); }
    }

    private static List<string> HidPaths()
    {
        HidD_GetHidGuid(out var guid);
        if (CM_Get_Device_Interface_List_Size(out int len, ref guid, null, 0) != 0) return [];
        var buffer = new char[len];
        return CM_Get_Device_Interface_List(ref guid, null, buffer, len, 0) != 0 ? [] : [.. new string(buffer).Split('\0', StringSplitOptions.RemoveEmptyEntries)];
    }

    [DllImport("hid.dll")] private static extern void HidD_GetHidGuid(out Guid g);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_SetFeature(SafeFileHandle h, byte[] b, int n);
    [DllImport("hid.dll", SetLastError = true)] private static extern bool HidD_GetFeature(SafeFileHandle h, byte[] b, int n);
    [DllImport("hid.dll")] private static extern bool HidD_GetProductString(SafeFileHandle h, byte[] b, int n);
    [DllImport("hid.dll")] private static extern bool HidD_GetPreparsedData(SafeFileHandle h, out IntPtr d);
    [DllImport("hid.dll")] private static extern bool HidD_FreePreparsedData(IntPtr d);
    [DllImport("hid.dll")] private static extern int HidP_GetCaps(IntPtr d, byte[] caps);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_List_SizeW")] private static extern int CM_Get_Device_Interface_List_Size(out int len, ref Guid g, string? id, int flags);
    [DllImport("cfgmgr32.dll", CharSet = CharSet.Unicode, EntryPoint = "CM_Get_Device_Interface_ListW")] private static extern int CM_Get_Device_Interface_List(ref Guid g, string? id, [Out] char[] buffer, int len, int flags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)] private static extern SafeFileHandle CreateFile(string name, uint access, uint share, IntPtr sec, uint disp, uint flags, IntPtr template);
}

public sealed class RazerDpiAdapter : IResourceAdapter
{
    public const string KindId = "mouse.razer.dpi";
    public string Kind => KindId;

    public Task<JsonNode> ReadAsync(string id, CancellationToken ct)
    {
        var (x, y) = RazerMouse.Read();
        return Task.FromResult<JsonNode>(new JsonObject { ["x"] = x, ["y"] = y });
    }

    /// <summary>Dopo un riposo un mouse wireless riparte con i DPI che ha in memoria, e nessun evento lo segnala.</summary>
    public JsonNode? Probe(string id) => RazerMouse.Probe() is var (x, y) ? new JsonObject { ["x"] = x, ["y"] = y } : null;

    public Task ApplyAsync(string id, JsonNode value, CancellationToken ct)
    {
        var v = (JsonObject)value;
        RazerMouse.Write(v.Int("x"), v.Int("y"));
        return Task.CompletedTask;
    }

    public bool AreEqual(JsonNode a, JsonNode b) => a is JsonObject x && b is JsonObject y && x.Int("x") == y.Int("x") && x.Int("y") == y.Int("y");
    public string Format(JsonNode value) { var v = (JsonObject)value; return v.Int("x") == v.Int("y") ? $"{v.Int("x")} DPI" : $"{v.Int("x")} × {v.Int("y")} DPI"; }
    public string DescribeResource(string id) => L.T("DPI hardware mouse Razer");
}

public sealed class RazerDpiAction : ISettingHandler
{
    public string Type => "mouse.razer.dpi";
    public string Category => "Mouse";
    public string Title => L.T("DPI hardware del mouse Razer");
    public string ShortTitle => L.T("DPI mouse");
    public string NotNativeReason => L.T("parla direttamente con il mouse, non passa dalle impostazioni di Windows");
    public IEnumerable<string> Touches(JsonObject p, Profile _) => [Type];
    public string Help => L.T("Cambia la sensibilità del sensore. Non viene salvata nel mouse. Se cambi profilo in Razer Synapse mentre giochi, Synapse può sovrascriverla.");
    public bool RequiresReview => false;
    public bool Experimental => false;
    public IReadOnlyList<ParamSpec> Specs => [new("dpi", "DPI", ParamKind.Integer) { Required = true, Default = 800, Min = 100, Max = 35000 }];
    public IEnumerable<string> ValidateExtra(JsonObject p) => [];
    public ActionSummary Describe(JsonObject p) => new(L.T("Mouse Razer (sensore)"), $"{p.Int("dpi")} DPI");
    public Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ResourceTarget>>([new(new(RazerDpiAdapter.KindId, "razer"), new JsonObject { ["x"] = p.Int("dpi"), ["y"] = p.Int("dpi") })]);
}
