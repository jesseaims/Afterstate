using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using JConfigs.Core;

namespace JConfigs.Windows;

public sealed record MonitorInfo(string Id, string Name, string GdiName, bool Primary, ulong Adapter, uint SourceId);

/// <summary>Modalità espressa a schermo non ruotato.</summary>
public sealed record DisplayMode(int Width, int Height, int Hz)
{
    public override string ToString() => $"{Width}x{Height}@{Hz}";

    public static DisplayMode? Parse(string s)
    {
        var parts = s.Split('x', '@');
        return parts.Length == 3 && int.TryParse(parts[0], out var w) && int.TryParse(parts[1], out var h) && int.TryParse(parts[2], out var hz) && w > 0 && h > 0 && hz >= 0
            ? new(w, h, hz) : null;
    }

    public string Label => $"{Width} × {Height} · {(Hz == 0 ? L.T("Hz massimi") : Hz + " Hz")}";
}

public static class Displays
{
    private const int Current = -1;
    private const uint DM_ORIENTATION = 0x80, DM_WIDTH = 0x80000, DM_HEIGHT = 0x100000, DM_FREQUENCY = 0x400000, DM_FIXEDOUTPUT = 0x20000000, CDS_TEST = 2;

    private static readonly object Gate = new();
    private static (long Time, List<MonitorInfo> List) _cache = (long.MinValue, []);

    public static void Invalidate() { lock (Gate) _cache = (long.MinValue, []); }

    /// <summary>Monitor attivi, identificati dal percorso hardware e non da \\.\DISPLAYn, che può cambiare.</summary>
    public static IReadOnlyList<MonitorInfo> All(bool fresh = false)
    {
        lock (Gate)
        {
            if (!fresh && _cache.Time != long.MinValue && Environment.TickCount64 - _cache.Time < 2000) return _cache.List;
            _cache = (Environment.TickCount64, Query());
            return _cache.List;
        }
    }

    private static List<MonitorInfo> Query()
    {
        for (int attempt = 0; attempt < 4; attempt++)
        {
            if (GetDisplayConfigBufferSizes(2, out uint np, out uint nm) != 0) break;
            var paths = new PathInfo[np];
            var modes = new ModeInfo[nm];
            int r = QueryDisplayConfig(2, ref np, paths, ref nm, modes, IntPtr.Zero);
            if (r == 122) continue; // la configurazione è cambiata tra le due chiamate
            if (r != 0) break;
            var list = new List<MonitorInfo>();
            foreach (var p in paths.Take((int)np))
            {
                var source = new SourceName { Header = new(1, Marshal.SizeOf<SourceName>(), p.SourceAdapter, p.SourceId) };
                var target = new TargetName { Header = new(2, Marshal.SizeOf<TargetName>(), p.TargetAdapter, p.TargetId) };
                if (DisplayConfigGetDeviceInfo(ref source) != 0 || DisplayConfigGetDeviceInfo(ref target) != 0 || string.IsNullOrEmpty(target.DevicePath)) continue;
                var dm = DevMode.New();
                bool primary = EnumDisplaySettingsEx(source.GdiName, Current, ref dm, 0) && dm is { X: 0, Y: 0 };
                var name = string.IsNullOrWhiteSpace(target.FriendlyName) ? L.T("Schermo integrato") : target.FriendlyName;
                list.Add(new(target.DevicePath.ToLowerInvariant(), name, source.GdiName, primary, p.SourceAdapter, p.SourceId));
            }
            return list;
        }
        return [];
    }

    public static MonitorInfo? TryFind(string id, bool fresh = false) =>
        id is "" or "primary" ? All(fresh).FirstOrDefault(m => m.Primary) : All(fresh).FirstOrDefault(m => string.Equals(m.Id, id, StringComparison.OrdinalIgnoreCase));

    public static MonitorInfo Find(string id) => TryFind(id, fresh: true) ?? throw new ResourceUnavailableException(L.T("Il monitor non è collegato o è spento"));

    /// <summary>Modalità dichiarate dal driver per il monitor, comprese le risoluzioni personalizzate già create.</summary>
    public static List<DisplayMode> Modes(MonitorInfo m)
    {
        bool rotated = ReadRaw(m).Orientation % 2 == 1;
        var set = new HashSet<DisplayMode>();
        var dm = DevMode.New();
        for (int i = 0; EnumDisplaySettingsEx(m.GdiName, i, ref dm, 0); i++)
        {
            if (dm.BitsPerPel == 32) set.Add(rotated ? new(dm.Height, dm.Width, dm.Frequency) : new(dm.Width, dm.Height, dm.Frequency));
            dm = DevMode.New();
        }
        return [.. set.OrderByDescending(x => x.Width).ThenByDescending(x => x.Height).ThenByDescending(x => x.Hz)];
    }

    private static DevMode ReadRaw(MonitorInfo m)
    {
        var dm = DevMode.New();
        return EnumDisplaySettingsEx(m.GdiName, Current, ref dm, 0) ? dm : throw new ResourceUnavailableException(L.F($"{m.Name}: modalità corrente non leggibile"));
    }

    public static JsonObject Read(MonitorInfo m)
    {
        var dm = ReadRaw(m);
        return new() { ["w"] = dm.Width, ["h"] = dm.Height, ["hz"] = dm.Frequency, ["orientation"] = dm.Orientation, ["fixed"] = dm.FixedOutput };
    }

    public static void Apply(MonitorInfo m, JsonObject v)
    {
        int last = 0;
        // Come lo script originale: prima chiede lo stiramento, poi riprova lasciando decidere al driver.
        foreach (bool withFixed in new[] { true, false })
        {
            var dm = Build(m, v, withFixed);
            // CDS_TEST: il driver convalida la modalità prima che lo schermo cambi.
            if ((last = ChangeDisplaySettingsEx(m.GdiName, ref dm, IntPtr.Zero, CDS_TEST, IntPtr.Zero)) != 0) continue;
            // Flag 0: modifica non salvata nel registro, quindi un riavvio di Windows torna da solo alla modalità normale.
            if ((last = ChangeDisplaySettingsEx(m.GdiName, ref dm, IntPtr.Zero, 0, IntPtr.Zero)) == 0) { Invalidate(); return; }
        }
        throw new ActionException($"{m.Name}: {Explain(last)}");
    }

    /// <summary>Chiede al driver se accetterebbe la modalità, senza cambiarla.</summary>
    public static bool Test(MonitorInfo m, JsonObject v)
    {
        var dm = Build(m, v, false);
        return ChangeDisplaySettingsEx(m.GdiName, ref dm, IntPtr.Zero, CDS_TEST, IntPtr.Zero) == 0;
    }

    private static DevMode Build(MonitorInfo m, JsonObject v, bool withFixed)
    {
        var dm = ReadRaw(m);
        dm.Width = v.Int("w");
        dm.Height = v.Int("h");
        dm.Frequency = v.Int("hz");
        dm.Orientation = v.Int("orientation");
        dm.Fields = DM_WIDTH | DM_HEIGHT | DM_FREQUENCY | DM_ORIENTATION;
        if (withFixed) { dm.FixedOutput = v.Int("fixed"); dm.Fields |= DM_FIXEDOUTPUT; }
        return dm;
    }

    private static string Explain(int code) => code switch
    {
        1 => L.T("Windows chiede un riavvio per questa modalità"),
        -1 => L.T("il driver ha rifiutato la modalità"),
        -2 => L.T("modalità non supportata dal monitor o dal driver"),
        _ => L.F($"cambio modalità non riuscito (codice {code})"),
    };

    public static string CustomModeHelp =>
        L.T("Usa solo le modalità dichiarate dal driver. Se la risoluzione non è in elenco, creala dal pannello della GPU (NVIDIA: Cambia risoluzione → Personalizza; AMD e Intel: Schermo → Risoluzioni personalizzate), provala lì e poi aggiorna l'elenco.");

    // ---- Scala per monitor (sperimentale) --------------------------------------------

    private static readonly int[] ScaleSteps = [100, 125, 150, 175, 200, 225, 250, 300, 350, 400, 450, 500];

    public sealed record ScaleInfo(int Current, int Recommended, IReadOnlyList<int> Available);

    /// <summary>
    /// Windows non documenta come cambiare la scala di un singolo monitor. Questa è la richiesta usata dalle
    /// Impostazioni di Windows; viene considerata utilizzabile solo se il valore letto coincide con GetDpiForMonitor.
    /// </summary>
    public static ScaleInfo? ReadScale(MonitorInfo m)
    {
        var q = new ScaleGet { Header = new(-3, Marshal.SizeOf<ScaleGet>(), m.Adapter, m.SourceId) };
        if (DisplayConfigGetDeviceInfo(ref q) != 0) return null;
        int recommended = -q.Min, current = recommended + q.Current, last = recommended + q.Max;
        if (recommended < 0 || recommended >= ScaleSteps.Length || current < 0 || current >= ScaleSteps.Length || last < current || last >= ScaleSteps.Length) return null;
        var info = new ScaleInfo(ScaleSteps[current], ScaleSteps[recommended], ScaleSteps[..(last + 1)]);
        return EffectiveScale(m) == info.Current ? info : null;
    }

    private static int EffectiveScale(MonitorInfo m)
    {
        var old = SetThreadDpiAwarenessContext(-4);
        try
        {
            var dm = ReadRaw(m);
            var monitor = MonitorFromPoint(new() { X = dm.X + dm.Width / 2, Y = dm.Y + dm.Height / 2 }, 0);
            return monitor != 0 && GetDpiForMonitor(monitor, 0, out uint dpi, out _) == 0 ? (int)Math.Round(dpi * 100 / 96.0) : -1;
        }
        finally { SetThreadDpiAwarenessContext(old); }
    }

    public static void ApplyScale(MonitorInfo m, int percent)
    {
        var info = ReadScale(m) ?? throw new ActionException(L.T("La scala per monitor non è verificabile su questa versione di Windows"));
        if (!info.Available.Contains(percent)) throw new ActionException(L.F($"{m.Name}: scala {percent}% non disponibile (massimo {info.Available[^1]}% a questa risoluzione)"));
        var set = new ScaleSet { Header = new(-4, Marshal.SizeOf<ScaleSet>(), m.Adapter, m.SourceId), Relative = Array.IndexOf(ScaleSteps, percent) - Array.IndexOf(ScaleSteps, info.Recommended) };
        int r = DisplayConfigSetDeviceInfo(ref set);
        if (r != 0) throw new ActionException(L.F($"{m.Name}: Windows ha rifiutato la scala {percent}% (codice {r})"));
    }

    // ---- Win32 -----------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DevMode
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string DeviceName;
        public short SpecVersion, DriverVersion, Size, DriverExtra;
        public uint Fields;
        public int X, Y, Orientation, FixedOutput;
        public short Color, Duplex, YResolution, TTOption, Collate;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string FormName;
        public short LogPixels;
        public int BitsPerPel, Width, Height, Flags, Frequency, IcmMethod, IcmIntent, MediaType, DitherType, Reserved1, Reserved2, PanningWidth, PanningHeight;

        public static DevMode New() => new() { DeviceName = "", FormName = "", Size = (short)Marshal.SizeOf<DevMode>() };
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct PathInfo
    {
        public ulong SourceAdapter; public uint SourceId, SourceMode, SourceFlags;
        public ulong TargetAdapter; public uint TargetId, TargetMode, Technology, Rotation, Scaling, RateN, RateD, ScanLine, Available, TargetFlags;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential, Size = 64)]
    private struct ModeInfo { public uint Type; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct Header(int type, int size, ulong adapter, uint id) { public int Type = type; public int Size = size; public ulong Adapter = adapter; public uint Id = id; }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct SourceName { public Header Header; [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)] public string GdiName; }

    [StructLayout(LayoutKind.Sequential, Pack = 4, CharSet = CharSet.Unicode)]
    private struct TargetName
    {
        public Header Header;
        public uint Flags, Technology;
        public ushort Manufacturer, Product;
        public uint Connector;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string FriendlyName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string DevicePath;
    }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ScaleGet { public Header Header; public int Min, Current, Max; }

    [StructLayout(LayoutKind.Sequential, Pack = 4)]
    private struct ScaleSet { public Header Header; public int Relative; }

    private struct Point { public int X, Y; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool EnumDisplaySettingsEx(string device, int mode, ref DevMode dm, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int ChangeDisplaySettingsEx(string device, ref DevMode dm, IntPtr hwnd, uint flags, IntPtr param);
    [DllImport("user32.dll")] private static extern int GetDisplayConfigBufferSizes(uint flags, out uint paths, out uint modes);
    [DllImport("user32.dll")] private static extern int QueryDisplayConfig(uint flags, ref uint np, [Out] PathInfo[] paths, ref uint nm, [Out] ModeInfo[] modes, IntPtr topology);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref SourceName r);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref TargetName r);
    [DllImport("user32.dll")] private static extern int DisplayConfigGetDeviceInfo(ref ScaleGet r);
    [DllImport("user32.dll")] private static extern int DisplayConfigSetDeviceInfo(ref ScaleSet r);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(Point p, uint flags);
    [DllImport("user32.dll")] private static extern nint SetThreadDpiAwarenessContext(nint context);
    [DllImport("shcore.dll")] private static extern int GetDpiForMonitor(nint monitor, int type, out uint x, out uint y);
}

// ---- Adattatori e azioni ------------------------------------------------------------

public sealed class DisplayModeAdapter : IResourceAdapter
{
    public const string KindId = "display.mode";
    public string Kind => KindId;
    public int RestoreOrder => 0;
    public Task<JsonNode> ReadAsync(string id, CancellationToken ct) => Task.FromResult<JsonNode>(Displays.Read(Displays.Find(id)));
    public Task ApplyAsync(string id, JsonNode value, CancellationToken ct) { Displays.Apply(Displays.Find(id), (JsonObject)value); return Task.CompletedTask; }

    public bool AreEqual(JsonNode a, JsonNode b) => a is JsonObject x && b is JsonObject y
        && x.Int("w") == y.Int("w") && x.Int("h") == y.Int("h") && x.Int("orientation") == y.Int("orientation")
        && Math.Abs(x.Int("hz") - y.Int("hz")) <= 1; // 239,76 Hz può comparire come 239 o 240

    public string Format(JsonNode v)
    {
        var o = (JsonObject)v;
        int turn = o.Int("orientation");
        return $"{o.Int("w")} × {o.Int("h")} · {o.Int("hz")} Hz" + (turn > 0 ? $" · {turn * 90}°" : "");
    }

    public string DescribeResource(string id) => L.T("Risoluzione ") + (Displays.TryFind(id)?.Name ?? L.T("monitor scollegato"));
    public IEnumerable<ResourceKey> Dependents(string id) => [new(DisplayScaleAdapter.KindId, id)];
}

public sealed class DisplayModeAction : ISettingHandler
{
    public string Type => "display.mode";
    public string Category => L.T("Schermo");
    public string Title => L.T("Risoluzione e frequenza");
    public string ShortTitle => L.T("Risoluzione");
    public bool WindowsNative => true;
    public IEnumerable<string> Touches(JsonObject p, Profile _) => ["display.mode:" + MonitorKey(p)];
    /// <summary>«Principale» e lo stesso monitor scelto per nome sono la stessa risorsa.</summary>
    internal static string MonitorKey(JsonObject p) => Displays.TryFind(p.Str("monitor"))?.Id ?? p.Str("monitor");
    public string Help => Displays.CustomModeHelp;
    public bool RequiresReview => false;
    public bool Experimental => false;

    public IReadOnlyList<ParamSpec> Specs =>
    [
        new("monitor", "Monitor", ParamKind.Monitor) { IsTarget = true, Required = true, Default = "primary" },
        new("mode", L.T("Modalità"), ParamKind.DisplayMode) { Help = L.T("Solo modalità dichiarate dal driver.") },
        new("orientation", L.T("Orientamento"), ParamKind.Choice)
        {
            Default = "",
            Choices = [new("", L.T("Non cambiare")), new("0", L.T("Orizzontale")), new("1", L.T("Verticale")), new("2", L.T("Orizzontale capovolto")), new("3", L.T("Verticale capovolto"))],
        },
        new("scaling", L.T("Adattamento"), ParamKind.Choice)
        {
            Default = "default",
            Choices = [new("default", L.T("Decide il driver")), new("stretch", L.T("Stira a schermo intero")), new("center", L.T("Centra con bande nere"))],
            Help = L.T("Le impostazioni di ridimensionamento del pannello GPU possono avere la precedenza."),
        },
    ];

    public IEnumerable<string> ValidateExtra(JsonObject p)
    {
        var mode = p.Str("mode");
        if (mode == "" && p.Str("orientation") == "") yield return L.T("Scegli una modalità o un orientamento");
        if (mode != "" && DisplayMode.Parse(mode) is null) yield return L.F($"Modalità non valida: {mode}");
    }

    public ActionSummary Describe(JsonObject p)
    {
        var parts = new List<string>();
        if (DisplayMode.Parse(p.Str("mode")) is { } m) parts.Add(m.Label);
        if (p.Str("orientation") is { Length: > 0 } o) parts.Add(Specs[2].Choices.FirstOrDefault(c => c.Value == o)?.Label ?? o);
        if (p.Str("scaling") == "stretch") parts.Add(L.T("stirata"));
        if (p.Str("scaling") == "center") parts.Add(L.T("centrata"));
        return new(MonitorLabel(p), string.Join(" · ", parts));
    }

    public static string MonitorLabel(JsonObject p)
    {
        var id = p.Str("monitor");
        var found = Displays.TryFind(id);
        if (id == "primary") return L.T("Monitor principale") + (found is null ? "" : $" ({found.Name})");
        return found?.Name ?? (p.Str("monitorLabel") is { Length: > 0 } l ? l + L.T(" (non collegato)") : L.T("Monitor non collegato"));
    }

    public Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        var m = Displays.Find(p.Str("monitor"));
        var key = new ResourceKey(DisplayModeAdapter.KindId, m.Id);
        var v = (ctx.Baseline(key) as JsonObject) ?? Displays.Read(m);
        int before = v.Int("orientation");
        int turn = p.Str("orientation") is { Length: > 0 } o ? int.Parse(o) : before;
        // Larghezza e altezza a schermo non ruotato.
        var (w, h) = before % 2 == 1 ? (v.Int("h"), v.Int("w")) : (v.Int("w"), v.Int("h"));
        int hz = v.Int("hz");
        if (DisplayMode.Parse(p.Str("mode")) is { } want)
        {
            var same = Displays.Modes(m).Where(x => x.Width == want.Width && x.Height == want.Height).ToList();
            if (same.Count == 0) throw new ActionException(L.F($"{m.Name} non offre {want.Width} × {want.Height}. {Displays.CustomModeHelp}"));
            if (want.Hz != 0 && !same.Exists(x => Math.Abs(x.Hz - want.Hz) <= 1))
                throw new ActionException(L.F($"{m.Name} non offre {want.Hz} Hz a {want.Width} × {want.Height} (disponibili: {string.Join(", ", same.Select(x => x.Hz))})"));
            (w, h, hz) = (want.Width, want.Height, want.Hz == 0 ? same.Max(x => x.Hz) : same.MinBy(x => Math.Abs(x.Hz - want.Hz))!.Hz);
        }
        if (turn % 2 == 1) (w, h) = (h, w);
        int fixedOutput = p.Str("scaling") switch { "stretch" => 1, "center" => 2, _ => 0 };
        return Task.FromResult<IReadOnlyList<ResourceTarget>>([new(key, new JsonObject { ["w"] = w, ["h"] = h, ["hz"] = hz, ["orientation"] = turn, ["fixed"] = fixedOutput })]);
    }
}

public sealed class DisplayScaleAdapter : IResourceAdapter
{
    public const string KindId = "display.scale";
    public string Kind => KindId;
    public int RestoreOrder => 10;

    public Task<JsonNode> ReadAsync(string id, CancellationToken ct)
    {
        var info = Displays.ReadScale(Displays.Find(id)) ?? throw new ActionException(L.T("La scala per monitor non è verificabile su questa versione di Windows"));
        return Task.FromResult<JsonNode>(JsonValue.Create(info.Current));
    }

    public Task ApplyAsync(string id, JsonNode value, CancellationToken ct) { Displays.ApplyScale(Displays.Find(id), int.Parse(value.ToString())); return Task.CompletedTask; }
    public bool AreEqual(JsonNode a, JsonNode b) => a.ToString() == b.ToString();
    public string Format(JsonNode value) => value + "%";
    public string DescribeResource(string id) => L.T("Scala ") + (Displays.TryFind(id)?.Name ?? L.T("monitor scollegato"));
}

public sealed class DisplayScaleAction(Func<bool> enabled) : ISettingHandler
{
    public string Type => "display.scale";
    public string Category => L.T("Schermo");
    public string Title => L.T("Scala dello schermo di Windows");
    public string ShortTitle => L.T("Scala");
    public IEnumerable<string> Touches(JsonObject p, Profile _) => ["display.scale:" + DisplayModeAction.MonitorKey(p)];
    public string Help => L.T("Ingrandisce testo e finestre su un monitor. Non riguarda il mouse. Usa un metodo non documentato di Windows: va abilitato nelle Impostazioni.");
    public bool RequiresReview => false;
    public bool Experimental => true;

    public IReadOnlyList<ParamSpec> Specs =>
    [
        new("monitor", "Monitor", ParamKind.Monitor) { IsTarget = true, Required = true, Default = "primary" },
        new("scale", L.T("Scala"), ParamKind.Choice) { Required = true, Default = "100", Choices = [.. new[] { 100, 125, 150, 175, 200, 225, 250, 300, 350 }.Select(x => new ParamChoice(x.ToString(), x + "%"))] },
    ];

    public IEnumerable<string> ValidateExtra(JsonObject p) => [];
    public ActionSummary Describe(JsonObject p) => new(DisplayModeAction.MonitorLabel(p), p.Str("scale") + "%");

    public Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        if (!enabled()) throw new ActionException(L.T("La scala per monitor è sperimentale: abilitala in Impostazioni"));
        var m = Displays.Find(p.Str("monitor"));
        if (Displays.ReadScale(m) is null) throw new ActionException(L.T("La scala per monitor non è verificabile su questa versione di Windows"));
        return Task.FromResult<IReadOnlyList<ResourceTarget>>([new(new(DisplayScaleAdapter.KindId, m.Id), JsonValue.Create(p.Int("scale")))]);
    }
}
