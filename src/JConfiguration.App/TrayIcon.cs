using System.Runtime.InteropServices;
using System.Windows.Interop;

namespace JConfiguration.App;

/// <summary>Icona nell'area di notifica con la sola API di Windows, più la finestra nascosta che riceve gli eventi di sistema.</summary>
public sealed class TrayIcon : IDisposable
{
    private const int Callback = 0x8001;
    private static readonly uint TaskbarCreated = RegisterWindowMessage("TaskbarCreated");
    private readonly HwndSource _source;
    private nint _normal, _paused;
    private bool _added;
    private (bool Paused, string Tip) _state = (false, "JConfiguration");

    public event Action? Open, Menu, DevicesChanged, Resumed;

    public TrayIcon()
    {
        // Finestra di primo livello mai mostrata: quelle "solo messaggi" non ricevono i messaggi di sistema.
        _source = new HwndSource(new HwndSourceParameters("JConfiguration.Tray") { Width = 0, Height = 0, WindowStyle = unchecked((int)0x80000000), ExtendedWindowStyle = 0x80 });
        _source.AddHook(Hook);
        LoadIcons();
    }

    public void Foreground() => SetForegroundWindow(_source.Handle);

    public void Update(bool paused, string tip)
    {
        var next = (paused, tip.Length > 120 ? tip[..119] + "…" : tip);
        if (_added && next == _state) return;
        _state = next;
        Send();
    }

    public void Notify(string title, string text)
    {
        var d = Data();
        d.Flags = 0x10;
        d.InfoTitle = title.Length > 60 ? title[..60] : title;
        d.Info = text.Length > 250 ? text[..250] : text;
        d.InfoFlags = 0x84; // icona dell'app, rispetta "Non disturbare"
        d.BalloonIcon = _normal;
        Shell_NotifyIcon(1, ref d);
    }

    private void Send()
    {
        var d = Data();
        d.Flags = 0x1 | 0x2 | 0x4 | 0x80;
        if (_added && Shell_NotifyIcon(1, ref d)) return;
        _added = Shell_NotifyIcon(0, ref d);
        d.Version = 4;
        if (_added) Shell_NotifyIcon(4, ref d);
    }

    private NotifyData Data() => new()
    {
        Size = Marshal.SizeOf<NotifyData>(), Hwnd = _source.Handle, Id = 1, Message = Callback,
        Icon = _state.Paused ? _paused : _normal, Tip = _state.Tip, Info = "", InfoTitle = "",
    };

    private void LoadIcons()
    {
        int size = GetSystemMetricsForDpi(49, GetDpiForWindow(_source.Handle));
        if (_normal != 0) { DestroyIcon(_normal); DestroyIcon(_paused); }
        _normal = Load("jconfiguration.ico", size);
        _paused = Load("paused.ico", size);
    }

    private static nint Load(string name, int size)
    {
        using var s = System.Windows.Application.GetResourceStream(new Uri($"Assets/{name}", UriKind.Relative)).Stream;
        var ico = new byte[s.Length];
        s.ReadExactly(ico);
        int count = BitConverter.ToUInt16(ico, 4), best = 0;
        int Width(int i) => ico[6 + 16 * i] is 0 ? 256 : ico[6 + 16 * i];
        while (best < count - 1 && Width(best) < size) best++;
        int length = BitConverter.ToInt32(ico, 6 + 16 * best + 8), offset = BitConverter.ToInt32(ico, 6 + 16 * best + 12);
        return CreateIconFromResourceEx(ico[offset..(offset + length)], length, true, 0x30000, size, size, 0);
    }

    private nint Hook(nint hwnd, int msg, nint w, nint l, ref bool handled)
    {
        switch (msg)
        {
            case Callback:
                switch ((int)l & 0xFFFF)
                {
                    case 0x400 or 0x401: Open?.Invoke(); break;   // clic o Invio
                    case 0x7B: Menu?.Invoke(); break;             // menu contestuale
                }
                handled = true;
                break;
            case 0x219 or 0x7E: DevicesChanged?.Invoke(); break;  // WM_DEVICECHANGE, WM_DISPLAYCHANGE
            case 0x218 when w == 0x12: Resumed?.Invoke(); break;  // ripresa dalla sospensione
            case 0x2E0: LoadIcons(); Send(); break;               // scala del monitor cambiata
            default:
                if (msg == TaskbarCreated) { _added = false; Send(); } // Explorer riavviato
                break;
        }
        return 0;
    }

    public void Dispose()
    {
        var d = Data();
        Shell_NotifyIcon(2, ref d);
        _source.Dispose();
        DestroyIcon(_normal);
        DestroyIcon(_paused);
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyData
    {
        public int Size; public nint Hwnd; public int Id, Flags, Message; public nint Icon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)] public string Tip;
        public int State, StateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)] public string Info;
        public int Version;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)] public string InfoTitle;
        public int InfoFlags; public Guid Guid; public nint BalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(int message, ref NotifyData data);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint RegisterWindowMessage(string name);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint CreateIconFromResourceEx(byte[] bits, int size, bool icon, int version, int w, int h, int flags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint icon);
    [DllImport("user32.dll")] private static extern int GetSystemMetricsForDpi(int index, uint dpi);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
}
