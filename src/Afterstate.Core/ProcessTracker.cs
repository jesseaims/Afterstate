namespace Afterstate.Core;

/// <summary>
/// Tiene la parentela dei processi anche dopo che il launcher si è chiuso, e dice quali
/// processi corrispondono a un profilo. L'identità è PID + ora di avvio, perché Windows riusa i PID.
/// </summary>
public sealed class ProcessTracker
{
    public sealed class Node(ProcessInfo info, Node? parent)
    {
        public ProcessInfo Info { get; } = info;
        public Node? Parent { get; } = parent;
    }

    private static readonly TimeSpan DeadRetention = TimeSpan.FromMinutes(2);
    private readonly Dictionary<int, Node> _alive = [];
    private readonly Dictionary<int, (Node Node, DateTime Since)> _dead = [];

    public IReadOnlyCollection<Node> Alive => _alive.Values;
    public Node? Find(int pid) => _alive.GetValueOrDefault(pid);

    public (List<Node> Added, List<Node> Removed) Update(IReadOnlyList<ProcessInfo> current)
    {
        var now = DateTime.UtcNow;
        var added = new List<Node>();
        var removed = new List<Node>();
        var byPid = new Dictionary<int, ProcessInfo>(current.Count);
        foreach (var p in current) byPid[p.Pid] = p;

        foreach (var node in _alive.Values.ToList())
            if (!byPid.TryGetValue(node.Info.Pid, out var p) || p.StartTime != node.Info.StartTime)
            {
                _alive.Remove(node.Info.Pid);
                _dead[node.Info.Pid] = (node, now);
                removed.Add(node);
            }

        // In ordine di avvio, così il genitore è già noto quando arriva il figlio.
        foreach (var p in byPid.Values.Where(p => !_alive.ContainsKey(p.Pid)).OrderBy(p => p.StartTime).ToList())
        {
            var node = new Node(p, FindParent(p));
            _alive[p.Pid] = node;
            added.Add(node);
        }

        foreach (var pid in _dead.Where(d => now - d.Value.Since > DeadRetention).Select(d => d.Key).ToList()) _dead.Remove(pid);
        return (added, removed);
    }

    private Node? FindParent(ProcessInfo child)
    {
        if (child.ParentPid <= 4) return null;
        // Un "genitore" nato dopo il figlio è solo un PID riusato.
        if (_alive.TryGetValue(child.ParentPid, out var n) && n.Info.StartTime <= child.StartTime) return n;
        if (_dead.TryGetValue(child.ParentPid, out var d) && d.Node.Info.StartTime <= child.StartTime) return d.Node;
        return null;
    }

    /// <summary>Restituisce il motivo della corrispondenza, oppure null.</summary>
    public static string? Match(Profile profile, Node node) => Find(profile, node)?.Why;

    /// <summary>Percorso dell'app indicata nel profilo: per un gioco aperto da un launcher è il launcher, non il processo del gioco.</summary>
    public static string? AppPath(Profile profile, Node node) => Find(profile, node)?.App.Path;

    private static (string Why, ProcessInfo App)? Find(Profile profile, Node node)
    {
        foreach (var m in profile.Matchers)
        {
            if (m.Scope != MatchScope.ChildrenOnly && Direct(m, node.Info) is { } why)
                return (L.F($"{node.Info.Name} (PID {node.Info.Pid}) corrisponde per {why}"), node.Info);
            if (m.Scope == MatchScope.ProcessOnly) continue;
            if (m.ChildName.Length > 0 && !SameName(m.ChildName, node.Info.Name)) continue;
            int depth = 0;
            for (var a = node.Parent; a is not null && depth < 16; a = a.Parent, depth++)
                if (Direct(m, a.Info) is not null)
                    return (L.F($"{node.Info.Name} (PID {node.Info.Pid}) è stato avviato da {a.Info.Name}"), a.Info);
        }
        return null;
    }

    private static string? Direct(ProcessMatcher m, ProcessInfo p)
    {
        if (string.IsNullOrWhiteSpace(m.Value)) return null;
        if (m.Kind == MatchKind.Name) return SameName(m.Value, p.Name) ? L.T("nome") : null;
        if (p.Path is not null) return string.Equals(Normalize(m.Value), p.Path, StringComparison.OrdinalIgnoreCase) ? L.T("percorso completo") : null;
        // Alcuni processi protetti non rivelano il percorso: resta solo il nome.
        return SameName(Path.GetFileName(m.Value), p.Name) ? L.T("nome (percorso non leggibile)") : null;
    }

    private static string Normalize(string path)
    {
        try { return Path.GetFullPath(path); }
        catch (Exception ex) when (ex is ArgumentException or NotSupportedException or PathTooLongException) { return path; }
    }

    public static bool SameName(string a, string b) => string.Equals(Strip(a), Strip(b), StringComparison.OrdinalIgnoreCase);

    private static string Strip(string n)
    {
        n = n.Trim();
        return n.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) ? n[..^4] : n;
    }
}
