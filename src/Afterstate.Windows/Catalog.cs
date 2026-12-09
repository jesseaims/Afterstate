using System.Text.Json.Nodes;
using Afterstate.Core;
using Microsoft.Win32;

namespace Afterstate.Windows;

/// <summary>Elenco delle azioni disponibili. Per aggiungerne una basta registrarla qui: l'editor si genera dai parametri.</summary>
public static class Catalog
{
    public static ActionRegistry Create(Func<AppSettings> settings, Action<string, string> notify)
    {
        var processes = new ProcessList();
        return new ActionRegistry()
            .Add(new DisplayModeAdapter()).Add(new DisplayScaleAdapter())
            .Add(new PointerSpeedAdapter()).Add(new RazerDpiAdapter())
            .Add(new DeviceVolumeAdapter()).Add(new DeviceMuteAdapter())
            .Add(new SessionVolumeAdapter()).Add(new SessionMuteAdapter()).Add(new DefaultDeviceAdapter())
            .Add(new DisplayModeAction())
            .Add(new DisplayScaleAction(() => settings().ExperimentalDisplayScale))
            .Add(new PointerSpeedAction())
            .Add(new RazerDpiAction())
            .Add(new DeviceVolumeAction(capture: false))
            .Add(new DeviceVolumeAction(capture: true))
            .Add(new AppVolumeAction())
            .Add(new DefaultDeviceAction(() => settings().ExperimentalDefaultDevice))
            .Add(new LaunchAppAction(processes))
            .Add(new CloseAppAction(processes))
            .Add(new NotifyAction(notify))
            .Add(new WaitAction())
            .Add(new OpenAction())
            .Add(new RunProgramAction());
    }

    /// <summary>Parametri iniziali di una nuova azione, presi dalle definizioni.</summary>
    public static ActionItem NewAction(IActionHandler h)
    {
        var p = new JsonObject();
        foreach (var s in h.Specs) if (s.Default is not null) p[s.Key] = s.Default.DeepClone();
        return new ActionItem { Type = h.Type, Params = p };
    }

    /// <summary>Esempi disattivati.</summary>
    public static List<Profile> Examples() =>
    [
        new()
        {
            Name = "ROB RUN",
            Priority = 50,
            Notes = L.T("Esempio con immagine stirata: 1680 × 1050 e mouse Razer a 800 DPI. Prima di attivarlo controlla che i valori vadano bene per il tuo schermo e il tuo mouse."),
            Matchers = [new() { Kind = MatchKind.Name, Value = "ROB RUN.exe" }],
            OnStart =
            [
                new() { Type = "display.mode", Params = new() { ["monitor"] = "primary", ["mode"] = "1680x1050@0", ["orientation"] = "", ["scaling"] = "stretch" } },
                new() { Type = "mouse.razer.dpi", Params = new() { ["dpi"] = 800 }, ContinueOnError = true },
            ],
        },
        new()
        {
            Name = "Rainbow Six Siege",
            Priority = 70,
            WindowsOnly = true,
            Notes = L.T("Esempio per un gioco competitivo: solo impostazioni native di Windows. Controlla il nome dell'eseguibile con «Dai processi aperti» mentre il gioco è avviato."),
            Matchers = [new() { Kind = MatchKind.Name, Value = "RainbowSix.exe" }, new() { Kind = MatchKind.Name, Value = "RainbowSix_Vulkan.exe" }],
            OnStart =
            [
                new() { Type = "display.mode", Params = new() { ["monitor"] = "primary", ["mode"] = "1920x1080@0", ["orientation"] = "", ["scaling"] = "default" } },
                new() { Type = "audio.output", Params = new() { ["device"] = "default", ["volume"] = 70 } },
            ],
        },
        new()
        {
            Name = "Minecraft",
            Priority = 60,
            Notes = L.T("Esempio per Minecraft Java: conta il gioco (javaw.exe) avviato dal launcher, non il launcher. Se usi un altro launcher aggiungilo con «Scegli .exe» e l'opzione «Solo i processi che avvia»."),
            Matchers =
            [
                new() { Kind = MatchKind.Name, Value = "MinecraftLauncher.exe", Scope = MatchScope.ChildrenOnly, ChildName = "javaw.exe" },
                new() { Kind = MatchKind.Name, Value = "Minecraft.exe", Scope = MatchScope.ChildrenOnly, ChildName = "javaw.exe" },
                new() { Kind = MatchKind.Name, Value = "prismlauncher.exe", Scope = MatchScope.ChildrenOnly, ChildName = "javaw.exe" },
            ],
            OnStart =
            [
                new() { Type = "display.mode", Params = new() { ["monitor"] = "primary", ["mode"] = "1920x1080@0", ["orientation"] = "", ["scaling"] = "default" } },
                new() { Type = "audio.output", Params = new() { ["device"] = "default", ["volume"] = 40 } },
            ],
        },
    ];
}

public sealed class WindowsConditions : IConditionEvaluator
{
    private readonly ProcessList _processes = new();

    public bool Evaluate(ActionCondition c) => c.Type switch
    {
        ConditionType.MonitorConnected => Displays.TryFind(c.Target, fresh: true) is not null,
        ConditionType.AudioDeviceAvailable => CoreAudio.Devices(false, true).Concat(CoreAudio.Devices(true, true)).Any(d => d.Id == c.Target),
        ConditionType.ProcessRunning => _processes.Snapshot().Any(p => c.Target.Contains('\\') ? string.Equals(p.Path, c.Target, StringComparison.OrdinalIgnoreCase) : ProcessTracker.SameName(p.Name, c.Target)),
        _ => false,
    };
}

/// <summary>Avvio con Windows tramite la chiave Run dell'utente. Lo stato vero è quello del registro, non un'impostazione salvata.</summary>
public static class Autostart
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string ValueName = "Afterstate";
    /// <summary>Voci dei nomi precedenti: JConfiguration fino alla 1.0.1, JConfigs fino alla 1.4.1.</summary>
    public static readonly string[] OldValueNames = ["JConfigs", "JConfiguration"];

    public static string Command => $"\"{Environment.ProcessPath}\" --login";

    public static bool IsEnabled
    {
        get
        {
            using var run = Registry.CurrentUser.OpenSubKey(RunKey);
            if (run?.GetValue(ValueName) is not string) return false;
            // Gestione attività disattiva le app scrivendo un byte dispari in StartupApproved.
            using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey);
            return approved?.GetValue(ValueName) is not byte[] { Length: > 0 } b || (b[0] & 1) == 0;
        }
    }

    public static void Set(bool enabled)
    {
        using var run = Registry.CurrentUser.CreateSubKey(RunKey);
        using var approved = Registry.CurrentUser.OpenSubKey(ApprovedKey, writable: true);
        approved?.DeleteValue(ValueName, throwOnMissingValue: false);
        if (enabled) run.SetValue(ValueName, Command);
        else run.DeleteValue(ValueName, throwOnMissingValue: false);
    }

    /// <summary>Se l'eseguibile è stato spostato aggiorna il percorso registrato. Porta al nome nuovo le voci di JConfigs e JConfiguration.</summary>
    public static void Repair() => Repair(Registry.CurrentUser);

    public static void Repair(RegistryKey user)
    {
        using var run = user.OpenSubKey(RunKey, writable: true);
        if (run is null) return;
        // Nell'ordine: la voce più recente vince, le altre vengono solo tolte. Così non restano mai due avvii.
        foreach (var old in OldValueNames)
        {
            if (run.GetValue(old) is not string) continue;
            using var approved = user.OpenSubKey(ApprovedKey, writable: true);
            if (run.GetValue(ValueName) is null)
            {
                // Se era stata disattivata da Gestione attività deve restarlo.
                if (approved?.GetValue(old) is byte[] state) approved.SetValue(ValueName, state, RegistryValueKind.Binary);
                run.SetValue(ValueName, Command);
            }
            run.DeleteValue(old, throwOnMissingValue: false);
            approved?.DeleteValue(old, throwOnMissingValue: false);
        }
        if (run.GetValue(ValueName) is string s && s != Command) run.SetValue(ValueName, Command);
    }
}
