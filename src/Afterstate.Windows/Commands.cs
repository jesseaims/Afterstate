using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text.Json.Nodes;
using Afterstate.Core;

namespace Afterstate.Windows;

public abstract class CommandBase : ICommandHandler
{
    public abstract string Type { get; }
    public virtual string Category => L.T("Avanzate");
    public abstract string Title { get; }
    public virtual string Help => "";
    public virtual bool RequiresReview => true;
    public bool Experimental => false;
    public virtual string ShortTitle => Title;
    public virtual string NotNativeReason => L.T("avvia, apre o chiude altri programmi");
    public abstract IReadOnlyList<ParamSpec> Specs { get; }
    public virtual IEnumerable<string> ValidateExtra(JsonObject p) => [];
    public abstract ActionSummary Describe(JsonObject p);
    public abstract Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct);

    protected static Process? Start(ProcessStartInfo info)
    {
        try { return Process.Start(info); }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { throw new ActionException(L.T("Richiesta di autorizzazione annullata")); }
        catch (Exception ex) when (ex is Win32Exception or FileNotFoundException or InvalidOperationException) { throw new ActionException(L.F($"Avvio non riuscito: {Errors.Text(ex)}")); }
    }

    protected static string WorkingDirectory(JsonObject p, string file)
    {
        var dir = p.Str("cwd");
        if (dir == "") return Path.GetDirectoryName(file) ?? "";
        return Directory.Exists(dir) ? dir : throw new ActionException(L.F($"La directory di lavoro non esiste: {dir}"));
    }
}

public sealed class LaunchAppAction(ProcessList processes) : CommandBase
{
    public override string Type => "app.launch";
    public override string Category => L.T("Applicazioni");
    public override string Title => L.T("Avvia un'applicazione");
    public override string ShortTitle => L.T("Applicazione");
    public override string Help => L.T("Il programma parte con i tuoi permessi. Se usa un avviatore che si chiude subito, Afterstate può seguire solo l'avviatore.");
    public override IReadOnlyList<ParamSpec> Specs =>
    [
        new("path", L.T("Programma"), ParamKind.File) { Required = true, IsTarget = true },
        new("args", L.T("Argomenti"), ParamKind.Text),
        new("cwd", L.T("Directory di lavoro"), ParamKind.Folder) { Help = L.T("Vuoto = cartella del programma") },
        new("single", L.T("Non avviare se è già aperto"), ParamKind.Toggle) { Default = true },
    ];

    public override IEnumerable<string> ValidateExtra(JsonObject p)
    {
        if (!Path.IsPathFullyQualified(p.Str("path"))) yield return L.T("Indica il percorso completo del programma");
    }

    public override ActionSummary Describe(JsonObject p) => new(Path.GetFileName(p.Str("path")), p.Str("args") is { Length: > 0 } a ? L.T("Avvia con ") + a : L.T("Avvia"));

    public override Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        var path = Path.GetFullPath(p.Str("path"));
        var name = Path.GetFileName(path);
        if (!File.Exists(path)) throw new ActionException(L.F($"Programma non trovato: {path}"));
        if (p.Bool("single", true) && processes.Snapshot().Any(x => string.Equals(x.Path, path, StringComparison.OrdinalIgnoreCase))) return Task.FromResult(L.F($"{name} era già aperto"));
        using var process = Start(new(path, p.Str("args")) { UseShellExecute = true, WorkingDirectory = WorkingDirectory(p, path) });
        if (process is not null)
            try { ctx.Launched.Add(new(ctx.Profile.Id, process.Id, process.StartTime.ToFileTimeUtc(), path)); }
            catch (Exception ex) when (ex is InvalidOperationException or Win32Exception) { /* già terminato o elevato: non potremo chiuderlo in modo mirato */ }
        return Task.FromResult(L.F($"{name} avviato"));
    }
}

public sealed class CloseAppAction(ProcessList processes) : CommandBase
{
    private static readonly HashSet<string> Protected = new(StringComparer.OrdinalIgnoreCase)
        { "explorer.exe", "csrss.exe", "winlogon.exe", "dwm.exe", "sihost.exe", "svchost.exe", "lsass.exe", "services.exe", "smss.exe", "wininit.exe", "fontdrvhost.exe", "ctfmon.exe", "taskmgr.exe" };

    public override string Type => "app.close";
    public override string Category => L.T("Applicazioni");
    public override string Title => L.T("Chiudi un'applicazione");
    public override string ShortTitle => L.T("Applicazione");
    public override string Help => L.T("Prima chiede la chiusura normale, come premere la X. L'arresto forzato interrompe il programma di colpo e può far perdere dati non salvati.");
    public override IReadOnlyList<ParamSpec> Specs =>
    [
        new("target", L.T("Applicazione"), ParamKind.Process) { Required = true, IsTarget = true, Help = L.T("Percorso completo oppure nome, es. obs64.exe") },
        new("onlyLaunched", L.T("Solo l'istanza avviata da questo profilo"), ParamKind.Toggle) { Default = false },
        new("timeout", L.T("Attesa della chiusura (secondi)"), ParamKind.Integer) { Default = 10, Min = 1, Max = 120 },
        new("force", L.T("Arresto forzato se non si chiude (può perdere dati non salvati)"), ParamKind.Toggle) { Default = false },
    ];

    public override IEnumerable<string> ValidateExtra(JsonObject p)
    {
        if (Protected.Contains(FileName(p))) yield return L.T("Questo processo serve a Windows e non può essere chiuso da Afterstate");
    }

    private static string FileName(JsonObject p)
    {
        var n = Path.GetFileName(p.Str("target").Trim());
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n : n + ".exe";
    }

    public override ActionSummary Describe(JsonObject p) =>
        new(FileName(p), (p.Bool("onlyLaunched") ? L.T("Chiudi solo se avviata da qui") : L.T("Chiudi")) + (p.Bool("force") ? L.T(" · forzato se serve") : ""));

    public override async Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        var target = p.Str("target").Trim();
        var name = FileName(p);
        bool byPath = target.Contains('\\');
        var all = processes.Snapshot().Where(x => x.Pid != Environment.ProcessId && !Protected.Contains(x.Name) &&
            (byPath ? string.Equals(x.Path, target, StringComparison.OrdinalIgnoreCase) : ProcessTracker.SameName(x.Name, target))).ToList();
        if (p.Bool("onlyLaunched"))
        {
            var mine = ctx.Launched.Snapshot().Where(l => l.ProfileId == ctx.Profile.Id).ToList();
            all = all.Where(x => mine.Exists(l => l.Pid == x.Pid && l.StartTime == x.StartTime)).ToList();
            if (all.Count == 0) return L.F($"{name}: nessuna istanza avviata da questo profilo");
        }
        if (all.Count == 0) return L.F($"{name} non era aperto");

        var open = new List<(ProcessInfo Info, Process Process)>();
        try
        {
            foreach (var info in all)
                try { open.Add((info, Process.GetProcessById(info.Pid))); } catch (ArgumentException) { /* appena chiuso */ }
            var pids = open.Select(o => o.Info.Pid).ToHashSet();
            int windows = RequestClose(pids);
            if (windows > 0)
            {
                using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
                limit.CancelAfter(TimeSpan.FromSeconds(p.Int("timeout", 10)));
                try { foreach (var o in open) await o.Process.WaitForExitAsync(limit.Token); }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested) { }
            }
            var alive = open.Where(o => !o.Process.HasExited).ToList();
            bool forced = false;
            if (alive.Count > 0)
            {
                if (!p.Bool("force"))
                    throw new ActionException(windows == 0 ? L.F($"{name} non ha finestre a cui chiedere la chiusura; serve l'arresto forzato") : L.F($"{name} non si è chiuso (forse chiede di salvare)"));
                foreach (var o in alive) { o.Process.Kill(); await o.Process.WaitForExitAsync(ct).WaitAsync(TimeSpan.FromSeconds(5), ct); }
                forced = true;
            }
            foreach (var l in ctx.Launched.Snapshot().Where(l => pids.Contains(l.Pid))) ctx.Launched.Remove(l);
            return forced ? L.F($"{name} arrestato forzatamente") : L.F($"{name} chiuso");
        }
        catch (Win32Exception) { throw new ActionException(L.F($"{name}: accesso negato (il programma è eseguito come amministratore?)")); }
        catch (TimeoutException) { throw new ActionException(L.F($"{name} non si è arrestato")); }
        finally { open.ForEach(o => o.Process.Dispose()); }
    }

    private static int RequestClose(HashSet<int> pids)
    {
        int n = 0;
        EnumWindows((w, _) =>
        {
            GetWindowThreadProcessId(w, out int pid);
            if (pids.Contains(pid) && IsWindowVisible(w) && !IsWindowVisible(GetWindow(w, 4)) && PostMessage(w, 0x10, 0, 0)) n++;
            return true;
        }, 0);
        return n;
    }

    private delegate bool EnumProc(nint hwnd, nint param);
    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumProc proc, nint param);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out int pid);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint msg, nint w, nint l);
}

public sealed class NotifyAction(Action<string, string> show) : CommandBase
{
    public override string Type => "system.notify";
    public override string Title => L.T("Mostra una notifica");
    public override string ShortTitle => L.T("Notifica");
    public override string NotNativeReason => L.T("non è un'impostazione di schermo, audio o puntatore");
    public override bool RequiresReview => false;
    public override IReadOnlyList<ParamSpec> Specs => [new("text", L.T("Testo"), ParamKind.Text) { Required = true }];
    public override ActionSummary Describe(JsonObject p) => new(L.T("Notifica locale"), p.Str("text"));
    public override Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct) { show(ctx.Profile.Name, p.Str("text")); return Task.FromResult(L.T("notifica mostrata")); }
}

public sealed class WaitAction : CommandBase
{
    public override string Type => "system.wait";
    public override string Title => L.T("Attendi");
    public override string NotNativeReason => L.T("non è un'impostazione. Usa il ritardo in «Opzioni avanzate» dell'azione");
    public override bool RequiresReview => false;
    public override IReadOnlyList<ParamSpec> Specs => [new("seconds", L.T("Secondi"), ParamKind.Integer) { Required = true, Default = 3, Min = 1, Max = 600 }];
    public override ActionSummary Describe(JsonObject p) => new(L.T("Pausa"), $"{p.Int("seconds")} s");
    public override async Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct) { await Task.Delay(p.Int("seconds") * 1000, ct); return L.F($"attesi {p.Int("seconds")} s"); }
}

public sealed class OpenAction : CommandBase
{
    public override string Type => "system.open";
    public override string Title => L.T("Apri un file o un URL");
    public override string ShortTitle => L.T("Apri");
    public override string Help => L.T("Usa il programma associato in Windows.");
    public override IReadOnlyList<ParamSpec> Specs => [new("target", L.T("File o URL"), ParamKind.File) { Required = true }];

    private static bool IsUrl(string t) => Uri.TryCreate(t, UriKind.Absolute, out var u) && !u.IsFile;

    public override IEnumerable<string> ValidateExtra(JsonObject p)
    {
        var t = p.Str("target");
        if (!IsUrl(t) && !Path.IsPathFullyQualified(t)) yield return L.T("Indica un percorso completo o un URL (es. https://…)");
    }

    public override ActionSummary Describe(JsonObject p) => new(IsUrl(p.Str("target")) ? "URL" : "File", p.Str("target"));

    public override Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        var t = p.Str("target");
        if (!IsUrl(t) && !File.Exists(t) && !Directory.Exists(t)) throw new ActionException(L.F($"File non trovato: {t}"));
        using var _ = Start(new(t) { UseShellExecute = true });
        return Task.FromResult(L.F($"aperto {t}"));
    }
}

public sealed class RunProgramAction : CommandBase
{
    public override string Type => "system.run";
    public override string Title => L.T("Esegui un programma o uno script");
    public override string ShortTitle => L.T("Comando");
    public override string Help => L.T("Per strumenti da riga di comando, .ps1, .bat o .cmd. Se attendi la fine, un codice di uscita diverso da 0 è un errore. Utile anche per programmi compatibili con altre periferiche, es. tastiere.");
    public override IReadOnlyList<ParamSpec> Specs =>
    [
        new("path", L.T("Programma o script"), ParamKind.File) { Required = true },
        new("args", L.T("Argomenti"), ParamKind.Text),
        new("cwd", L.T("Directory di lavoro"), ParamKind.Folder) { Help = L.T("Vuoto = cartella del programma") },
        new("hidden", L.T("Senza finestra"), ParamKind.Toggle) { Default = true },
        new("wait", L.T("Attendi la fine"), ParamKind.Toggle) { Default = true },
        new("timeout", L.T("Attesa massima (secondi)"), ParamKind.Integer) { Default = 30, Min = 1, Max = 600 },
    ];

    public override IEnumerable<string> ValidateExtra(JsonObject p)
    {
        if (!Path.IsPathFullyQualified(p.Str("path"))) yield return L.T("Indica il percorso completo");
    }

    public override ActionSummary Describe(JsonObject p) => new(Path.GetFileName(p.Str("path")), p.Str("args") is { Length: > 0 } a ? L.T("Esegui con ") + a : L.T("Esegui"));

    public override async Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        var path = Path.GetFullPath(p.Str("path"));
        var name = Path.GetFileName(path);
        if (!File.Exists(path)) throw new ActionException(L.F($"File non trovato: {path}"));
        var system = Environment.SystemDirectory;
        // Gli script PowerShell rispettano la policy di esecuzione dell'utente: Afterstate non la aggira.
        var (file, args) = Path.GetExtension(path).ToLowerInvariant() switch
        {
            ".ps1" => (Path.Combine(system, @"WindowsPowerShell\v1.0\powershell.exe"), $"-NoProfile -NonInteractive -File \"{path}\" {p.Str("args")}"),
            ".bat" or ".cmd" => (Path.Combine(system, "cmd.exe"), $"/d /s /c \"\"{path}\" {p.Str("args")}\""),
            _ => (path, p.Str("args")),
        };
        using var process = Start(new(file, args) { UseShellExecute = false, CreateNoWindow = p.Bool("hidden", true), WorkingDirectory = WorkingDirectory(p, path) })
            ?? throw new ActionException(L.F($"{name}: avvio non riuscito"));
        if (!p.Bool("wait", true)) return L.F($"{name} avviato");
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(p.Int("timeout", 30)));
        try { await process.WaitForExitAsync(limit.Token); }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested) { throw new ActionException(L.F($"{name} non è terminato entro {p.Int("timeout", 30)} secondi (è ancora in esecuzione)")); }
        return process.ExitCode == 0 ? L.F($"{name} completato") : throw new ActionException(L.F($"{name} è terminato con codice {process.ExitCode}"));
    }
}
