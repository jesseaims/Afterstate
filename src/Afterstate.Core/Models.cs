using System.Text.Json.Nodes;

namespace Afterstate.Core;

/// <summary>Cosa fare di un'impostazione reversibile quando il profilo smette di usarla.</summary>
public enum RestoreMode { Previous, Keep, Explicit }

public enum MatchKind { FullPath, Name }

/// <summary>Quali processi contano: l'eseguibile stesso, solo i processi che avvia, o entrambi.</summary>
public enum MatchScope { ProcessOnly, ChildrenOnly, ProcessAndChildren }

/// <summary>Cosa fare quando Afterstate parte (o riprende) e l'app è già aperta.</summary>
public enum AlreadyRunningBehavior { SettingsOnly, Everything, Ignore }

public enum ProfileEvent { Start, Exit, Focus, Blur }

public enum ConditionType { MonitorConnected, AudioDeviceAvailable, ProcessRunning }

public sealed class ProcessMatcher
{
    public MatchKind Kind { get; set; } = MatchKind.FullPath;
    public string Value { get; set; } = "";
    public MatchScope Scope { get; set; } = MatchScope.ProcessOnly;
    /// <summary>Nome del processo figlio (es. javaw.exe). Vuoto = qualunque figlio. Ignorato con ProcessOnly.</summary>
    public string ChildName { get; set; } = "";
}

public sealed class ActionCondition
{
    public ConditionType Type { get; set; }
    public string Target { get; set; } = "";
    /// <summary>Nome leggibile del dispositivo, solo per l'interfaccia.</summary>
    public string Label { get; set; } = "";
    public bool Negate { get; set; }
}

public sealed class ActionItem
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Type { get; set; } = "";
    public bool Enabled { get; set; } = true;
    public int DelayMs { get; set; }
    /// <summary>Priorità solo per questa azione. Vuota = quella del profilo.</summary>
    public int? Priority { get; set; }
    /// <summary>Se vero, un errore viene segnalato ma non annulla il resto della sequenza.</summary>
    public bool ContinueOnError { get; set; }
    public List<ActionCondition> Conditions { get; set; } = [];
    public JsonObject Params { get; set; } = [];
    public RestoreMode Restore { get; set; } = RestoreMode.Previous;
    /// <summary>Valori da applicare all'uscita quando Restore è Explicit (il dispositivo resta quello di Params).</summary>
    public JsonObject? RestoreParams { get; set; }
}

public sealed class Profile
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = L.T("Nuovo profilo");
    public string Notes { get; set; } = "";
    public bool Enabled { get; set; }
    /// <summary>Se Afterstate parte con Windows, inizia subito a cercare questa app. Non esegue nulla da sola.</summary>
    public bool MonitorAtLogin { get; set; }
    /// <summary>Ammette solo le azioni native su schermo, audio e puntatore. Il motore salta tutte le altre.</summary>
    public bool WindowsOnly { get; set; }
    /// <summary>Eseguibile da cui leggere l'icona, quando l'app è associata solo per nome.</summary>
    public string IconPath { get; set; } = "";
    /// <summary>Logo scelto dall'utente: un PNG piccolo in base64, così segue il profilo anche se il file originale sparisce. Vuoto = icona dell'app.</summary>
    public string Logo { get; set; } = "";
    /// <summary>Numero più alto = vince sulle risorse contese. A parità vince il profilo più in alto nell'elenco.</summary>
    public int Priority { get; set; } = 50;
    /// <summary>Profilo importato con azioni sensibili: il motore non lo esegue finché l'utente non lo esamina.</summary>
    public bool NeedsReview { get; set; }
    public AlreadyRunningBehavior AlreadyRunning { get; set; } = AlreadyRunningBehavior.Everything;
    /// <summary>Per quanto tempo non deve esistere alcuna istanza prima di considerare chiusa l'app.</summary>
    public int ExitGraceMs { get; set; } = 1500;
    public List<ProcessMatcher> Matchers { get; set; } = [];
    public List<ActionItem> OnStart { get; set; } = [];
    public List<ActionItem> OnExit { get; set; } = [];
    public List<ActionItem> OnFocus { get; set; } = [];
    public List<ActionItem> OnBlur { get; set; } = [];

    public List<ActionItem> ActionsFor(ProfileEvent e) => e switch
    {
        ProfileEvent.Start => OnStart,
        ProfileEvent.Exit => OnExit,
        ProfileEvent.Focus => OnFocus,
        _ => OnBlur,
    };

    public IEnumerable<ActionItem> AllActions() => OnStart.Concat(OnExit).Concat(OnFocus).Concat(OnBlur);
}

public sealed class AppSettings
{
    public bool Paused { get; set; }
    public bool CloseToTray { get; set; } = true;
    public bool NotifyOnApply { get; set; }
    public bool NotifyOnError { get; set; } = true;
    public bool ExperimentalDisplayScale { get; set; }
    public bool ExperimentalDefaultDevice { get; set; }
    public int PollIntervalMs { get; set; } = 2000;
    public bool TrayHintShown { get; set; }
    /// <summary>Cerca una nuova versione quando si apre la finestra.</summary>
    public bool CheckUpdates { get; set; } = true;
    /// <summary>«it» o «en». Manca nei file scritti fino alla 1.2.1, che erano solo in italiano.</summary>
    public string? Language { get; set; }
}

public sealed record ProcessInfo(int Pid, long StartTime, int ParentPid, string Name, string? Path);

public enum LogLevel { Info, Success, Warning, Error }

public sealed record LogEntry(DateTimeOffset Time, LogLevel Level, string Source, string Message);
