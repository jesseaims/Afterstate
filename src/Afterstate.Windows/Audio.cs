using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Afterstate.Core;

namespace Afterstate.Windows;

public sealed record AudioDevice(string Id, string Name, bool Default);

/// <summary>Accesso a Windows Core Audio. Ogni chiamata apre e rilascia i propri oggetti COM.</summary>
public static class CoreAudio
{
    public const string DefaultId = "default";
    private static Guid _context = new("6d1b5c0e-4b5e-4d0a-9a5e-4a434f4e4647");
    private static readonly object Gate = new();
    private static readonly Dictionary<bool, (long Time, List<AudioDevice> List)> Cache = [];

    public static void Invalidate() { lock (Gate) Cache.Clear(); }

    public static IReadOnlyList<AudioDevice> Devices(bool capture, bool fresh = false)
    {
        lock (Gate)
        {
            if (!fresh && Cache.TryGetValue(capture, out var c) && Environment.TickCount64 - c.Time < 2000) return c.List;
            var list = new List<AudioDevice>();
            var e = Enumerator();
            try
            {
                var def = DefaultDeviceId(capture, 0);
                if (e.EnumAudioEndpoints(capture ? 1 : 0, 1, out var col) == 0)
                {
                    col.GetCount(out uint n);
                    for (uint i = 0; i < n; i++)
                    {
                        if (col.Item(i, out var d) != 0) continue;
                        d.GetId(out var id);
                        list.Add(new(id, FriendlyName(d), id == def));
                        Marshal.ReleaseComObject(d);
                    }
                    Marshal.ReleaseComObject(col);
                }
            }
            finally { Marshal.ReleaseComObject(e); }
            Cache[capture] = (Environment.TickCount64, list);
            return list;
        }
    }

    /// <summary>Ruoli: 0 = console, 1 = multimedia, 2 = comunicazioni.</summary>
    public static string? DefaultDeviceId(bool capture, int role)
    {
        var e = Enumerator();
        try
        {
            if (e.GetDefaultAudioEndpoint(capture ? 1 : 0, role, out var d) != 0) return null;
            d.GetId(out var id);
            Marshal.ReleaseComObject(d);
            return id;
        }
        finally { Marshal.ReleaseComObject(e); }
    }

    /// <summary>Traduce "default" nel dispositivo concreto di adesso, così il ripristino agisce sempre sullo stesso.</summary>
    public static string Resolve(string id, bool capture)
    {
        if (id is "" or DefaultId)
            return DefaultDeviceId(capture, 0) ?? throw new ResourceUnavailableException(capture ? L.T("Nessun microfono disponibile") : L.T("Nessuna uscita audio disponibile"));
        return Devices(capture, fresh: true).Any(d => d.Id == id) ? id : throw new ResourceUnavailableException(L.T("Il dispositivo audio non è collegato"));
    }

    public static string NameOf(string id) => Devices(false).Concat(Devices(true)).FirstOrDefault(d => d.Id == id)?.Name ?? L.T("dispositivo scollegato");

    private static T WithEndpoint<T>(string id, Func<IAudioEndpointVolume, T> f)
    {
        var e = Enumerator();
        try
        {
            if (e.GetDevice(id, out var d) != 0) throw new ResourceUnavailableException(L.T("Il dispositivo audio non è collegato"));
            try
            {
                d.GetState(out int state);
                if (state != 1) throw new ResourceUnavailableException(L.T("Il dispositivo audio non è attivo"));
                var iid = typeof(IAudioEndpointVolume).GUID;
                Check(d.Activate(ref iid, 23, IntPtr.Zero, out var o));
                try { return f((IAudioEndpointVolume)o); } finally { Marshal.ReleaseComObject(o); }
            }
            finally { Marshal.ReleaseComObject(d); }
        }
        finally { Marshal.ReleaseComObject(e); }
    }

    public static double GetVolume(string id) => WithEndpoint(id, v => { Check(v.GetMasterVolumeLevelScalar(out float x)); return Math.Round(x, 4); });
    public static void SetVolume(string id, double value) => WithEndpoint(id, v => { Check(v.SetMasterVolumeLevelScalar((float)Math.Clamp(value, 0, 1), ref _context)); return 0; });
    public static bool GetMute(string id) => WithEndpoint(id, v => { Check(v.GetMute(out bool m)); return m; });
    public static void SetMute(string id, bool mute) => WithEndpoint(id, v => { Check(v.SetMute(mute, ref _context)); return 0; });

    /// <summary>Esegue f sulle sessioni audio dei processi indicati, su tutte le uscite. Restituisce quante ne ha trovate.</summary>
    private static int ForSessions(Func<int, bool> isTarget, Action<ISimpleAudioVolume> f)
    {
        int found = 0;
        var e = Enumerator();
        try
        {
            if (e.EnumAudioEndpoints(0, 1, out var col) != 0) return 0;
            col.GetCount(out uint n);
            for (uint i = 0; i < n; i++)
            {
                if (col.Item(i, out var d) != 0) continue;
                var iid = typeof(IAudioSessionManager2).GUID;
                if (d.Activate(ref iid, 23, IntPtr.Zero, out var o) == 0)
                {
                    if (((IAudioSessionManager2)o).GetSessionEnumerator(out var sessions) == 0)
                    {
                        sessions.GetCount(out int count);
                        for (int s = 0; s < count; s++)
                        {
                            if (sessions.GetSession(s, out var session) != 0) continue;
                            if (session is IAudioSessionControl2 c && c.GetProcessId(out uint pid) >= 0 && pid != 0 && c.GetState(out int state) == 0 && state != 2 && isTarget((int)pid))
                            {
                                found++;
                                f((ISimpleAudioVolume)session);
                            }
                            Marshal.ReleaseComObject(session);
                        }
                        Marshal.ReleaseComObject(sessions);
                    }
                    Marshal.ReleaseComObject(o);
                }
                Marshal.ReleaseComObject(d);
            }
            Marshal.ReleaseComObject(col);
        }
        finally { Marshal.ReleaseComObject(e); }
        return found;
    }

    /// <summary>L'app è indicata dal percorso completo o dal nome dell'eseguibile.</summary>
    private static Func<int, bool> App(string exe)
    {
        var known = new Dictionary<int, bool>();
        return pid => known.TryGetValue(pid, out var hit) ? hit : known[pid] = ProcessList.PathOf(pid) is { } path &&
            (exe.Contains('\\') ? string.Equals(path, exe, StringComparison.OrdinalIgnoreCase) : ProcessTracker.SameName(Path.GetFileName(path), exe));
    }

    public static (double Volume, bool Mute)? GetSession(string exe)
    {
        (double, bool)? result = null;
        ForSessions(App(exe), v => { if (result is null && v.GetMasterVolume(out float x) == 0 && v.GetMute(out bool m) == 0) result = (Math.Round(x, 4), m); });
        return result;
    }

    public static void SetSession(string exe, double? volume, bool? mute)
    {
        int n = ForSessions(App(exe), v =>
        {
            if (volume is { } x) Check(v.SetMasterVolume((float)Math.Clamp(x, 0, 1), ref _context));
            if (mute is { } m) Check(v.SetMute(m, ref _context));
        });
        if (n == 0) throw new ResourceUnavailableException(L.T("L'applicazione non ha una sessione audio attiva"));
    }

    /// <summary>Interfaccia non documentata, la stessa usata dal pannello Audio. Il risultato viene sempre riletto.</summary>
    public static void SetDefaultDevice(string id, int role)
    {
        var o = Activator.CreateInstance(Type.GetTypeFromCLSID(new("870af99c-171d-4f9e-af0d-e63df40c2bc9"))!)!;
        try { Check(((IPolicyConfig)o).SetDefaultEndpoint(id, role)); }
        catch (InvalidCastException) { throw new ActionException(L.T("Il cambio del dispositivo predefinito non è supportato da questa versione di Windows")); }
        finally { Marshal.ReleaseComObject(o); }
        Invalidate();
    }

    private static string FriendlyName(IMMDevice d)
    {
        if (d.OpenPropertyStore(0, out var store) != 0) return L.T("Dispositivo audio");
        var key = new PropertyKey { Id = new("a45c254e-df1c-4efd-8020-67d146a850e0"), Pid = 14 };
        try
        {
            if (store.GetValue(ref key, out var v) != 0) return L.T("Dispositivo audio");
            try { return v.Type == 31 ? Marshal.PtrToStringUni(v.Pointer) ?? L.T("Dispositivo audio") : L.T("Dispositivo audio"); }
            finally { PropVariantClear(ref v); }
        }
        finally { Marshal.ReleaseComObject(store); }
    }

    private static void Check(int hr) { if (hr < 0) throw new ActionException(L.F($"Errore audio di Windows (0x{hr:X8})")); }

    private static IMMDeviceEnumerator Enumerator() =>
        (IMMDeviceEnumerator)Activator.CreateInstance(Type.GetTypeFromCLSID(new("BCDE0395-E52F-467C-8E3D-C4579291692E"))!)!;

    // ---- COM -------------------------------------------------------------------------

    [StructLayout(LayoutKind.Sequential)] private struct PropertyKey { public Guid Id; public int Pid; }
    [StructLayout(LayoutKind.Sequential)] private struct PropVariant { public ushort Type, R1, R2, R3; public IntPtr Pointer, Extra; }
    [DllImport("ole32.dll")] private static extern int PropVariantClear(ref PropVariant v);

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int flow, int stateMask, out IMMDeviceCollection devices);
        [PreserveSig] int GetDefaultAudioEndpoint(int flow, int role, out IMMDevice device);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string id, out IMMDevice device);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int Item(uint index, out IMMDevice device);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int context, IntPtr parameters, [MarshalAs(UnmanagedType.IUnknown)] out object o);
        [PreserveSig] int OpenPropertyStore(int access, out IPropertyStore store);
        [PreserveSig] int GetId([MarshalAs(UnmanagedType.LPWStr)] out string id);
        [PreserveSig] int GetState(out int state);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint count);
        [PreserveSig] int GetAt(uint index, out PropertyKey key);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant value);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(IntPtr n);
        [PreserveSig] int UnregisterControlChangeNotify(IntPtr n);
        [PreserveSig] int GetChannelCount(out uint n);
        [PreserveSig] int SetMasterVolumeLevel(float db, ref Guid context);
        [PreserveSig] int SetMasterVolumeLevelScalar(float level, ref Guid context);
        [PreserveSig] int GetMasterVolumeLevel(out float db);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float level);
        [PreserveSig] int SetChannelVolumeLevel(uint channel, float db, ref Guid context);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint channel, float level, ref Guid context);
        [PreserveSig] int GetChannelVolumeLevel(uint channel, out float db);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint channel, out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(IntPtr id, uint flags, out IntPtr control);
        [PreserveSig] int GetSimpleAudioVolume(IntPtr id, uint flags, out IntPtr volume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator sessions);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int count);
        [PreserveSig] int GetSession(int index, [MarshalAs(UnmanagedType.IUnknown)] out object session);
    }

    [ComImport, Guid("bfb7ff88-7239-4fc9-8fa2-07c950be9c6d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int state);
        [PreserveSig] int GetDisplayName(out IntPtr name);
        [PreserveSig] int SetDisplayName(IntPtr name, IntPtr context);
        [PreserveSig] int GetIconPath(out IntPtr path);
        [PreserveSig] int SetIconPath(IntPtr path, IntPtr context);
        [PreserveSig] int GetGroupingParam(out Guid id);
        [PreserveSig] int SetGroupingParam(IntPtr id, IntPtr context);
        [PreserveSig] int RegisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int UnregisterAudioSessionNotification(IntPtr n);
        [PreserveSig] int GetSessionIdentifier(out IntPtr id);
        [PreserveSig] int GetSessionInstanceIdentifier(out IntPtr id);
        [PreserveSig] int GetProcessId(out uint pid);
    }

    [ComImport, Guid("87CE5498-68D6-44E5-9215-6DA47EF883D8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ISimpleAudioVolume
    {
        [PreserveSig] int SetMasterVolume(float level, ref Guid context);
        [PreserveSig] int GetMasterVolume(out float level);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool mute, ref Guid context);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool mute);
    }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        void Slot0(); void Slot1(); void Slot2(); void Slot3(); void Slot4(); void Slot5(); void Slot6(); void Slot7(); void Slot8(); void Slot9();
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string id, int role);
    }
}

// ---- Adattatori ---------------------------------------------------------------------

public abstract class VolumeAdapter : IResourceAdapter
{
    public abstract string Kind { get; }
    public abstract Task<JsonNode> ReadAsync(string id, CancellationToken ct);
    public abstract Task ApplyAsync(string id, JsonNode value, CancellationToken ct);
    public abstract string DescribeResource(string id);
    protected static double Number(JsonNode v) => double.Parse(v.ToString(), CultureInfo.InvariantCulture);
    public bool AreEqual(JsonNode a, JsonNode b) => Math.Abs(Number(a) - Number(b)) < 0.006;
    public string Format(JsonNode v) => $"{Math.Round(Number(v) * 100)}%";
}

public abstract class MuteAdapter : IResourceAdapter
{
    public abstract string Kind { get; }
    public abstract Task<JsonNode> ReadAsync(string id, CancellationToken ct);
    public abstract Task ApplyAsync(string id, JsonNode value, CancellationToken ct);
    public abstract string DescribeResource(string id);
    protected static bool Flag(JsonNode v) => bool.Parse(v.ToString());
    public bool AreEqual(JsonNode a, JsonNode b) => Flag(a) == Flag(b);
    public string Format(JsonNode v) => Flag(v) ? L.T("muto") : L.T("audio attivo");
}

public sealed class DeviceVolumeAdapter : VolumeAdapter
{
    public override string Kind => "audio.volume";
    public override Task<JsonNode> ReadAsync(string id, CancellationToken ct) => Task.FromResult<JsonNode>(JsonValue.Create(CoreAudio.GetVolume(id)));
    public override string DescribeResource(string id) => "Volume " + CoreAudio.NameOf(id);

    public override async Task ApplyAsync(string id, JsonNode v, CancellationToken ct)
    {
        double before = CoreAudio.GetVolume(id), want = Number(v);
        CoreAudio.SetVolume(id, want);
        if (Math.Abs(before - want) < 0.006) return;
        // Alcune cuffie USB accettano il comando ma non hanno un controllo di volume.
        for (int i = 0; i < 4 && CoreAudio.GetVolume(id) == before; i++) await Task.Delay(50, ct);
        if (CoreAudio.GetVolume(id) == before) throw new ActionException(L.F($"Il driver di {CoreAudio.NameOf(id)} non permette di cambiare il volume (resta al {before * 100:0}%)"));
    }
}

public sealed class DeviceMuteAdapter : MuteAdapter
{
    public override string Kind => "audio.mute";
    public override Task<JsonNode> ReadAsync(string id, CancellationToken ct) => Task.FromResult<JsonNode>(JsonValue.Create(CoreAudio.GetMute(id)));
    public override Task ApplyAsync(string id, JsonNode v, CancellationToken ct) { CoreAudio.SetMute(id, Flag(v)); return Task.CompletedTask; }
    public override string DescribeResource(string id) => "Mute " + CoreAudio.NameOf(id);
}

public sealed class SessionVolumeAdapter : VolumeAdapter
{
    public override string Kind => "audio.app.volume";
    public override Task<JsonNode> ReadAsync(string id, CancellationToken ct) => Task.FromResult<JsonNode>(JsonValue.Create(SessionMuteAdapter.Session(id).Volume));
    public override Task ApplyAsync(string id, JsonNode v, CancellationToken ct) { CoreAudio.SetSession(id, Number(v), null); return Task.CompletedTask; }
    public override string DescribeResource(string id) => L.T("Volume app ") + Path.GetFileName(id);
}

public sealed class SessionMuteAdapter : MuteAdapter
{
    internal static (double Volume, bool Mute) Session(string id) => CoreAudio.GetSession(id) ?? throw new ResourceUnavailableException(L.T("sessione audio chiusa: il valore tornerà alla prossima apertura dell'app"));
    public override string Kind => "audio.app.mute";
    public override Task<JsonNode> ReadAsync(string id, CancellationToken ct) => Task.FromResult<JsonNode>(JsonValue.Create(Session(id).Mute));
    public override Task ApplyAsync(string id, JsonNode v, CancellationToken ct) { CoreAudio.SetSession(id, null, Flag(v)); return Task.CompletedTask; }
    public override string DescribeResource(string id) => L.T("Mute app ") + Path.GetFileName(id);
}

public sealed class DefaultDeviceAdapter : IResourceAdapter
{
    public string Kind => "audio.default";

    public Task<JsonNode> ReadAsync(string id, CancellationToken ct)
    {
        var o = new JsonObject();
        for (int role = 0; role < 3; role++) o[role.ToString()] = CoreAudio.DefaultDeviceId(id == "capture", role) ?? throw new ResourceUnavailableException(L.T("Nessun dispositivo audio predefinito"));
        return Task.FromResult<JsonNode>(o);
    }

    public Task ApplyAsync(string id, JsonNode value, CancellationToken ct)
    {
        var v = (JsonObject)value;
        var available = CoreAudio.Devices(id == "capture", fresh: true);
        for (int role = 0; role < 3; role++)
        {
            var want = v.Str(role.ToString());
            if (available.All(d => d.Id != want)) throw new ResourceUnavailableException(L.T("Il dispositivo audio non è collegato"));
            if (CoreAudio.DefaultDeviceId(id == "capture", role) != want) CoreAudio.SetDefaultDevice(want, role);
        }
        return Task.CompletedTask;
    }

    public string Format(JsonNode value) => CoreAudio.NameOf(((JsonObject)value).Str("0"));
    public string DescribeResource(string id) => id == "capture" ? L.T("Microfono predefinito") : L.T("Uscita audio predefinita");
}

// ---- Azioni --------------------------------------------------------------------------

public sealed class DeviceVolumeAction(bool capture) : ISettingHandler
{
    public string Type => capture ? "audio.input" : "audio.output";
    public string Category => "Audio";
    public string Title => capture ? L.T("Volume del microfono") : L.T("Volume di uscita");
    public string ShortTitle => capture ? L.T("Microfono") : "Volume";
    public bool WindowsNative => true;

    public IEnumerable<string> Touches(JsonObject p, Profile _)
    {
        var id = p.Str("device") == CoreAudio.DefaultId ? CoreAudio.Devices(capture).FirstOrDefault(d => d.Default)?.Id ?? Type : p.Str("device");
        if (p.OptInt("volume") is not null) yield return "audio.volume:" + id;
        if (p.OptBool("mute") is not null) yield return "audio.mute:" + id;
    }

    public string Help => L.T("Agisce sul dispositivo. «Predefinito» indica quello in uso quando l'azione parte; il ripristino torna sempre sullo stesso.");
    public bool RequiresReview => false;
    public bool Experimental => false;

    public IReadOnlyList<ParamSpec> Specs =>
    [
        new("device", L.T("Dispositivo"), capture ? ParamKind.CaptureDevice : ParamKind.RenderDevice) { IsTarget = true, Required = true, Default = CoreAudio.DefaultId },
        new("volume", "Volume", ParamKind.Percent) { Default = 50, Help = L.T("Spegni l'interruttore per non cambiarlo") },
        new("mute", L.T("Muto"), ParamKind.OptionalToggle),
    ];

    public IEnumerable<string> ValidateExtra(JsonObject p)
    {
        if (p.OptInt("volume") is null && p.OptBool("mute") is null) yield return L.T("Imposta il volume, il muto o entrambi");
    }

    public ActionSummary Describe(JsonObject p) => new(DeviceLabel(p, capture), ValueLabel(p));

    internal static string ValueLabel(JsonObject p) =>
        string.Join(" · ", new[] { p.OptInt("volume") is { } v ? v + "%" : null, p.OptBool("mute") is { } m ? (m ? L.T("muto") : L.T("audio attivo")) : null }.OfType<string>());

    internal static string DeviceLabel(JsonObject p, bool capture)
    {
        var id = p.Str("device");
        if (id == CoreAudio.DefaultId) return capture ? L.T("Microfono predefinito") : L.T("Uscita predefinita");
        return CoreAudio.Devices(capture).FirstOrDefault(d => d.Id == id)?.Name ?? (p.Str("deviceLabel") is { Length: > 0 } l ? l + L.T(" (non collegato)") : L.T("Dispositivo non collegato"));
    }

    public Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        var id = CoreAudio.Resolve(p.Str("device"), capture);
        var list = new List<ResourceTarget>();
        if (p.OptInt("volume") is { } v) list.Add(new(new("audio.volume", id), JsonValue.Create(v / 100.0)));
        if (p.OptBool("mute") is { } m) list.Add(new(new("audio.mute", id), JsonValue.Create(m)));
        return Task.FromResult<IReadOnlyList<ResourceTarget>>(list);
    }
}

public sealed class AppVolumeAction : ISettingHandler
{
    public string Type => "audio.app";
    public string Category => "Audio";
    public string Title => L.T("Volume dell'applicazione");
    public string ShortTitle => L.T("Volume app");
    public bool WindowsNative => true;

    public IEnumerable<string> Touches(JsonObject p, Profile profile)
    {
        var apps = p.Str("app") is { Length: > 0 } a ? [a] : profile.Matchers.Select(m => m.Scope != MatchScope.ProcessOnly && m.ChildName.Length > 0 ? m.ChildName : m.Value);
        foreach (var app in apps.Select(Path.GetFileNameWithoutExtension))
        {
            if (p.OptInt("volume") is not null) yield return "audio.app.volume:" + app;
            if (p.OptBool("mute") is not null) yield return "audio.app.mute:" + app;
        }
    }

    public string Help => L.T("Come il mixer di Windows. L'app deve aver aperto una sessione audio: Afterstate la attende per il tempo indicato.");
    public bool RequiresReview => false;
    public bool Experimental => false;

    public IReadOnlyList<ParamSpec> Specs =>
    [
        new("app", L.T("Applicazione"), ParamKind.Process) { IsTarget = true, Help = L.T("Vuoto = l'app che ha attivato il profilo") },
        new("volume", "Volume", ParamKind.Percent) { Default = 50, Help = L.T("Spegni l'interruttore per non cambiarlo") },
        new("mute", L.T("Muto"), ParamKind.OptionalToggle),
        new("wait", L.T("Attesa massima (secondi)"), ParamKind.Integer) { IsTarget = true, Default = 20, Min = 0, Max = 120 },
    ];

    public IEnumerable<string> ValidateExtra(JsonObject p)
    {
        if (p.OptInt("volume") is null && p.OptBool("mute") is null) yield return L.T("Imposta il volume, il muto o entrambi");
    }

    public ActionSummary Describe(JsonObject p) =>
        new(p.Str("app") is { Length: > 0 } a ? Path.GetFileName(a) : L.T("App del profilo"), DeviceVolumeAction.ValueLabel(p));

    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        var candidates = p.Str("app") is { Length: > 0 } app ? [app] : ctx.Triggers.Select(t => t.Path ?? t.Name).Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        if (candidates.Count == 0) throw new ResourceUnavailableException(L.T("L'app del profilo non è aperta"));
        var deadline = Environment.TickCount64 + (ctx.Probe ? 0 : p.Int("wait", 20) * 1000L);
        while (true)
        {
            var found = candidates.Where(c => CoreAudio.GetSession(c) is not null).ToList();
            if (found.Count > 0)
            {
                var list = new List<ResourceTarget>();
                foreach (var id in found.Select(f => f.ToLowerInvariant()))
                {
                    if (p.OptInt("volume") is { } v) list.Add(new(new("audio.app.volume", id), JsonValue.Create(v / 100.0)));
                    if (p.OptBool("mute") is { } m) list.Add(new(new("audio.app.mute", id), JsonValue.Create(m)));
                }
                return list;
            }
            if (Environment.TickCount64 >= deadline)
                throw new ResourceUnavailableException(ctx.Probe ? L.T("Nessuna sessione audio aperta adesso: verrà attesa all'avvio") : L.F($"{Path.GetFileName(candidates[0])} non ha aperto una sessione audio entro {p.Int("wait", 20)} secondi"));
            await Task.Delay(500, ct);
        }
    }
}

public sealed class DefaultDeviceAction(Func<bool> enabled) : ISettingHandler
{
    public string Type => "audio.default";
    public string Category => "Audio";
    public string Title => L.T("Uscita audio predefinita");
    public string ShortTitle => L.T("Uscita audio");
    public IEnumerable<string> Touches(JsonObject p, Profile _) => [Type];
    public string Help => L.T("Cambia il dispositivo usato da Windows. Usa un'interfaccia non documentata: va abilitata nelle Impostazioni. Alcune app già aperte possono restare sul dispositivo precedente.");
    public bool RequiresReview => false;
    public bool Experimental => true;

    public IReadOnlyList<ParamSpec> Specs =>
    [
        new("device", L.T("Dispositivo"), ParamKind.RenderDevice) { Required = true },
        new("communications", L.T("Anche per le comunicazioni"), ParamKind.Toggle) { Default = false },
    ];

    public IEnumerable<string> ValidateExtra(JsonObject p)
    {
        if (p.Str("device") == CoreAudio.DefaultId) yield return L.T("Scegli un dispositivo specifico");
    }

    public ActionSummary Describe(JsonObject p) => new(L.T("Uscita predefinita"), DeviceVolumeAction.DeviceLabel(p, false));

    public async Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        if (!enabled()) throw new ActionException(L.T("Il cambio dell'uscita predefinita è sperimentale: abilitalo in Impostazioni"));
        var id = CoreAudio.Resolve(p.Str("device"), false);
        var key = new ResourceKey("audio.default", "render");
        var v = (JsonObject)(ctx.Baseline(key) ?? await new DefaultDeviceAdapter().ReadAsync("render", ct));
        v["0"] = id;
        v["1"] = id;
        if (p.Bool("communications")) v["2"] = id;
        return [new(key, v)];
    }
}
