using System.Runtime.InteropServices;
using System.Text;
using JConfiguration.Core;

namespace JConfiguration.Windows;

/// <summary>
/// Elenco dei processi della sessione utente con una sola chiamata di sistema. Percorso e nome vengono
/// letti una volta per processo, quindi un controllo a vuoto non alloca quasi nulla.
/// </summary>
public sealed unsafe class ProcessList
{
    private readonly Dictionary<int, ProcessInfo> _known = [];
    private readonly uint _session;
    private byte[] _buffer = new byte[512 * 1024];

    public ProcessList() => ProcessIdToSessionId((uint)Environment.ProcessId, out _session);

    public IReadOnlyList<ProcessInfo> Snapshot()
    {
        lock (_known)
        {
            int status;
            while (true)
            {
                fixed (byte* p = _buffer) status = NtQuerySystemInformation(5, p, _buffer.Length, out int needed);
                if (status != unchecked((int)0xC0000004)) break;
                _buffer = new byte[_buffer.Length * 2];
            }
            if (status != 0) return [.. _known.Values];

            var result = new List<ProcessInfo>(_known.Count + 8);
            fixed (byte* start = _buffer)
                for (byte* p = start; ; p += *(uint*)p)
                {
                    int pid = (int)*(nint*)(p + 80);
                    long created = *(long*)(p + 32);
                    if (pid > 4 && *(uint*)(p + 100) == _session)
                    {
                        if (!_known.TryGetValue(pid, out var info) || info.StartTime != created)
                        {
                            var name = new string(*(char**)(p + 64), 0, *(ushort*)(p + 56) / 2);
                            _known[pid] = info = new(pid, created, (int)*(nint*)(p + 88), name, PathOf(pid));
                        }
                        result.Add(info);
                    }
                    if (*(uint*)p == 0) break;
                }
            if (_known.Count > result.Count)
            {
                var alive = result.Select(r => r.Pid).ToHashSet();
                foreach (var pid in _known.Keys.Where(k => !alive.Contains(k)).ToList()) _known.Remove(pid);
            }
            return result;
        }
    }

    public static string? PathOf(int pid)
    {
        var h = OpenProcess(0x1000, false, pid);
        if (h == 0) return null;
        try
        {
            var sb = new StringBuilder(1024);
            int n = sb.Capacity;
            return QueryFullProcessImageName(h, 0, sb, ref n) ? sb.ToString() : null;
        }
        finally { CloseHandle(h); }
    }

    [DllImport("ntdll.dll")] private static extern int NtQuerySystemInformation(int cls, byte* buffer, int length, out int needed);
    [DllImport("kernel32.dll")] private static extern bool ProcessIdToSessionId(uint pid, out uint session);
    [DllImport("kernel32.dll")] internal static extern nint OpenProcess(uint access, bool inherit, int pid);
    [DllImport("kernel32.dll")] internal static extern bool CloseHandle(nint h);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(nint h, int flags, StringBuilder name, ref int size);
}

/// <summary>
/// Rilevamento senza privilegi: avviso immediato dalla finestra in primo piano e dalla fine dei processi osservati,
/// più un controllo periodico leggero per ciò che parte senza finestra. Nessun codice entra negli altri processi.
/// </summary>
public sealed class ProcessMonitor : IProcessSource, IDisposable
{
    private sealed class ExitWaitHandle : WaitHandle
    {
        public ExitWaitHandle(nint h) => SafeWaitHandle = new(h, ownsHandle: true);
    }

    private readonly ProcessList _list = new();
    private readonly Dictionary<ProcessInfo, (ExitWaitHandle Handle, RegisteredWaitHandle Wait)> _watched = [];
    private readonly WinEventProc _callback;
    private Thread? _thread;
    private uint _threadId;
    private Timer? _timer;

    /// <summary>Qualcosa può essere cambiato nei processi.</summary>
    public event Action? ProcessesChanged;
    public event Action? ForegroundChanged;

    public ProcessMonitor() => _callback = (_, _, _, _, _, _, _) => { ForegroundChanged?.Invoke(); ProcessesChanged?.Invoke(); };

    public void Start(int intervalMs)
    {
        _thread = new Thread(() =>
        {
            _threadId = GetCurrentThreadId();
            // WINEVENT_OUTOFCONTEXT | SKIPOWNPROCESS: gli eventi arrivano qui, nessuna DLL viene caricata altrove.
            var hook = SetWinEventHook(3, 3, 0, _callback, 0, 0, 0);
            while (GetMessage(out _, 0, 0, 0) > 0) { }
            UnhookWinEvent(hook);
        }) { IsBackground = true, Name = "Primo piano" };
        _thread.Start();
        _timer = new Timer(_ => ProcessesChanged?.Invoke(), null, intervalMs, intervalMs);
    }

    public void SetInterval(int ms) => _timer?.Change(ms, ms);

    public IReadOnlyList<ProcessInfo> Snapshot() => _list.Snapshot();

    public int ForegroundPid()
    {
        var w = GetForegroundWindow();
        if (w == 0) return 0;
        GetWindowThreadProcessId(w, out int pid);
        // Le app dello Store vivono dentro una cornice di sistema: il processo vero è nella finestra figlia.
        if (ProcessList.PathOf(pid)?.EndsWith(@"\ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase) == true)
        {
            int inner = pid;
            EnumChildWindows(w, (child, _) => { GetWindowThreadProcessId(child, out int p); if (p == pid) return true; inner = p; return false; }, 0);
            return inner;
        }
        return pid;
    }

    public void WatchExit(IReadOnlyCollection<ProcessInfo> processes)
    {
        lock (_watched)
        {
            foreach (var gone in _watched.Keys.Where(k => !processes.Contains(k)).ToList())
            {
                _watched.Remove(gone, out var w);
                w.Wait.Unregister(null);
                w.Handle.Dispose();
            }
            foreach (var p in processes)
            {
                if (_watched.ContainsKey(p)) continue;
                var h = ProcessList.OpenProcess(0x00100000, false, p.Pid); // SYNCHRONIZE
                if (h == 0) continue; // ci pensa il controllo periodico
                var handle = new ExitWaitHandle(h);
                _watched[p] = (handle, ThreadPool.RegisterWaitForSingleObject(handle, (_, _) => ProcessesChanged?.Invoke(), null, Timeout.Infinite, executeOnlyOnce: true));
            }
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        if (_threadId != 0) PostThreadMessage(_threadId, 0x12, 0, 0);
        WatchExit([]);
    }

    private delegate void WinEventProc(nint hook, uint ev, nint hwnd, int obj, int child, uint thread, uint time);
    private delegate bool EnumProc(nint hwnd, nint param);
    [StructLayout(LayoutKind.Sequential)] private struct Msg { public nint Hwnd; public uint Message; public nint W, L; public uint Time; public int X, Y; public uint Private; }

    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint min, uint max, nint module, WinEventProc proc, uint pid, uint tid, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);
    [DllImport("user32.dll")] private static extern int GetMessage(out Msg m, nint hwnd, uint min, uint max);
    [DllImport("user32.dll")] private static extern bool PostThreadMessage(uint thread, uint msg, nint w, nint l);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint parent, EnumProc proc, nint param);
}
