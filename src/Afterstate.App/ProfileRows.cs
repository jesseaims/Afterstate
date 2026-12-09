using System.IO;
using System.Windows;
using System.Windows.Media;
using Afterstate.Core;

namespace Afterstate.App;

/// <summary>Voce dell'elenco a sinistra: icona, nome, stato e numero di azioni.</summary>
public sealed class ProfileRow : Observable
{
    public Profile Profile { get; }
    public string Name => Profile.Name;
    public string Letter => Icon is null && Name.Length > 0 ? Name[..1].ToUpperInvariant() : "";
    public ImageSource? Icon { get; private set; }
    public ProfileState State { get; private set; }
    public string StateText { get; private set; } = "";
    public Brush Color { get; private set; } = Brushes.Gray;
    public string Reason { get; private set; } = "";
    public string Info => StateText + (Profile.AllActions().Count() is var n && n == 1 ? L.T("  ·  1 azione") : L.F($"  ·  {n} azioni"));

    public ProfileRow(Profile p) => Profile = p;

    public async Task LoadIcon()
    {
        Icon = await AppIcons.For(Profile);
        RaiseAll();
    }

    public void Update(ProfileStatus? s)
    {
        State = Profile.NeedsReview ? ProfileState.NeedsReview : !Profile.Enabled ? ProfileState.Disabled : s?.State is null or ProfileState.Disabled ? ProfileState.Waiting : s.State;
        (StateText, Color) = Ui.State(State);
        Reason = s is not null && s.State == State ? s.Reason : "";
        RaiseAll();
    }
}

/// <summary>Eseguibile associato al profilo.</summary>
public sealed class MatcherRow(ProcessMatcher m, Profile profile, Action changed) : Observable
{
    public ProcessMatcher Matcher => m;
    public string[] Kinds { get; } = [L.T("Percorso completo"), L.T("Nome")];
    public string[] Scopes { get; } = [L.T("Questa applicazione"), L.T("Solo i processi che avvia"), L.T("App e processi che avvia")];

    public int Kind
    {
        get => (int)m.Kind;
        set
        {
            if (value < 0 || value == (int)m.Kind) return;
            m.Kind = (MatchKind)value;
            if (m.Kind == MatchKind.Name && m.Value.Contains('\\'))
            {
                if (profile.IconPath.Length == 0) profile.IconPath = m.Value;
                m.Value = Path.GetFileName(m.Value);
            }
            Raise(nameof(Value));
            Commit();
        }
    }

    // Gli spazi si tolgono al salvataggio: farlo mentre si scrive impedirebbe nomi come «ROB RUN.exe».
    public string Value { get => m.Value; set { if (value == m.Value) return; m.Value = value.Replace("\"", ""); Commit(); } }
    public int Scope { get => (int)m.Scope; set { if (value < 0 || value == (int)m.Scope) return; m.Scope = (MatchScope)value; Commit(); } }
    public string ChildName { get => m.ChildName; set { if (value == m.ChildName) return; m.ChildName = value; Commit(); } }
    public bool HasChild => m.Scope != MatchScope.ProcessOnly;

    public string Warning =>
        m.Value.Trim().Length == 0 ? L.T("Indica un eseguibile") :
        m.Kind == MatchKind.FullPath && ProfileLogo.Local(m.Value.Trim()) && !File.Exists(m.Value.Trim()) ? L.T("Il file non esiste in questa posizione. Scegli di nuovo l'.exe oppure passa a «Nome».") :
        m.Kind == MatchKind.Name && ProcessTracker.SameName(m.Value, "javaw") && m.Scope == MatchScope.ProcessOnly ? L.T("Corrisponde a qualunque programma Java. Meglio indicare il launcher e «Solo i processi che avvia».") : "";

    private void Commit()
    {
        Raise(nameof(HasChild));
        Raise(nameof(Warning));
        changed();
    }
}

/// <summary>Azione nella bozza: testo compatto, linea di ripristino ed editor quando è aperta.</summary>
public sealed class ActionRow(ActionItem a, ProfileEvent ev, ProfilesPage page) : Observable
{
    private readonly ActionRegistry _registry = page.Registry;
    private IActionHandler? Handler => _registry.Find(a.Type);
    private ActionSummary Description => Handler?.Describe(a.Params) ?? new("", "");

    public ActionItem Item => a;
    public ProfileEvent Event => ev;
    public string Title => Handler?.ShortTitle ?? a.Type;
    public string Device => Description.Device;
    public string FullValue => Description.Value;
    /// <summary>Di un'impostazione si legge prima il valore, poi i dettagli: «1680 × 1050» e «Hz massimi · stirata».</summary>
    public string Value => Handler is ISettingHandler ? FullValue.Split(" · ")[0] : FullValue;
    public string ValueRest => FullValue.Length > Value.Length ? FullValue[(Value.Length + 3)..].Replace(" · ", ", ") : "";
    public string DevicePart => Description.Device is { Length: > 0 } d ? "  ·  " + d : "";
    public string ValuePart => Description.Value is { Length: > 0 } v ? " · " + (v.Length > 60 ? v[..59] + "…" : v) : "";
    public string Summary => Title + DevicePart + ValuePart;
    public string Blocked => _registry.Blocked(page.Draft!, a) ?? "";
    public string Error => Blocked.Length == 0 && _registry.Validate(a) is { Count: > 0 } e ? e[0] : "";
    public double Dim => a.Enabled && Blocked.Length == 0 ? 1 : 0.6;
    public string Notes => string.Join(". ", new[] { Error, Blocked, Conflict, Extra }.Where(x => x.Length > 0));
    public bool Enabled { get => a.Enabled; set { if (a.Enabled == value) return; a.Enabled = value; page.Touched(); } }

    // ---- Ripristino: la linea accanto al valore ----

    public bool HasRestore => Handler is ISettingHandler && ev is ProfileEvent.Start or ProfileEvent.Focus;

    public bool RestoreOn
    {
        get => a.Restore != RestoreMode.Keep;
        set
        {
            if (value == RestoreOn) return;
            a.Restore = !value ? RestoreMode.Keep : a.RestoreParams is null ? RestoreMode.Previous : RestoreMode.Explicit;
            Editor?.SyncRestore();
            page.Touched();
        }
    }

    /// <summary>Dove finisce la linea: in basso se torna com'era, a metà se torna a un valore scelto, in alto se resta.</summary>
    public double Back => a.Restore switch { RestoreMode.Previous => 1, RestoreMode.Explicit => 0.5, _ => 0 };
    /// <summary>Programmi e file aperti non si annullano.</summary>
    public bool Stays => ev == ProfileEvent.Start && a.Type is "app.launch" or "system.run" or "system.open";
    public string RestoreName => ev == ProfileEvent.Focus ? L.T("Ripristina all'uscita") : L.T("Ripristina alla chiusura");
    public string RestoreText => a.Restore switch { RestoreMode.Keep => L.T("Resta così"), RestoreMode.Explicit => L.T("Torna a ") + RestoreValue.Split(" · ")[0], _ => L.T("Torna com'era") };
    public string RestoreTip => RestoreName + (a.Restore switch { RestoreMode.Keep => L.T(": spento, il nuovo valore resta"), RestoreMode.Explicit => L.T(": torna a ") + RestoreValue, _ => L.T(": torna al valore precedente") });

    public string RestoreValue => a.RestoreParams is not null && Handler is { } h ? h.Describe(ActionRegistry.MergeRestore(h, a)).Value : "";

    public string Conflict => string.Join(". ", _registry.Conflicts(page.ProfilesWithDraft(), page.Draft!, a).Select(c =>
        L.F($"Anche «{c.Other.Name}» (priorità {c.Priority}) agisce qui: ") + (c.OtherWins ? L.T("se sono aperti insieme ha la precedenza") : L.T("se sono aperti insieme la precedenza è di questo profilo"))));

    public string Extra
    {
        get
        {
            var parts = new List<string>();
            if (a.DelayMs > 0) parts.Add(L.F($"dopo {a.DelayMs / 1000.0:0.#} s"));
            if (a.Priority is { } n) parts.Add(L.F($"priorità {n}"));
            foreach (var c in a.Conditions) parts.Add(L.T("solo se ") + ConditionText(c));
            if (a.ContinueOnError) parts.Add(L.T("prosegue in caso di errore"));
            return string.Join(" · ", parts);
        }
    }

    // ---- Editor ----

    public ActionForm? Editor { get; private set; }
    public bool IsOpen => Editor is not null;
    /// <summary>L'ultimo editor aperto: resta visibile finché la riga non ha finito di chiudersi.</summary>
    public ActionForm? Form { get; private set; }

    public void Open(Window owner, AppHost host)
    {
        if (Handler is null) return;
        Form = Editor = new ActionForm(owner, host, page.Draft!, a, ev, Blocked.Length > 0 ? Blocked : null);
        Editor.Changed += page.Touched;
        RaiseAll();
    }

    public void Close() { Editor?.Retire(); Editor = null; RaiseAll(); }

    public static string ConditionText(ActionCondition c)
    {
        var what = c.Label.Length > 0 ? c.Label : c.Target;
        return c.Type switch
        {
            ConditionType.MonitorConnected => L.F($"{what} {(c.Negate ? L.T("non è") : L.T("è"))} collegato"),
            ConditionType.AudioDeviceAvailable => L.F($"{what} {(c.Negate ? L.T("non è") : L.T("è"))} disponibile"),
            _ => L.F($"{what} {(c.Negate ? L.T("non è") : L.T("è"))} in esecuzione"),
        };
    }
}

public sealed record SectionRow(ProfileEvent Event, string Name, string Hint, System.Collections.ObjectModel.ObservableCollection<ActionRow> Actions)
{
    public bool HasActions => Actions.Count > 0;
}

/// <summary>Ripristino riepilogato in «Alla chiusura». Appartiene all'azione di avvio, non è un'azione a sé.</summary>
public sealed record RestoreRow(string What, string Device, string Then, ActionItem Item)
{
    public string Full => What + Device + Then;
}
