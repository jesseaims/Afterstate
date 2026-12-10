using System.Collections.Concurrent;
using System.Text.Json.Nodes;
using Afterstate.Core;

namespace Afterstate.Tests;

/// <summary>Risorse finte in memoria: permettono di provare il motore senza toccare il PC.</summary>
public sealed class FakeAdapter(string kind, int order = 100) : IResourceAdapter
{
    public readonly ConcurrentDictionary<string, string> Values = new();
    public readonly ConcurrentQueue<string> Writes = new();
    public readonly HashSet<string> Missing = [];
    public readonly HashSet<string> RejectValues = [];
    public Action<string>? OnApply;
    public bool Probed;
    public Func<string, IEnumerable<ResourceKey>>? DependentsOf;
    public int Concurrent, MaxConcurrent;

    public string Kind => kind;
    public int RestoreOrder => order;
    public Task<JsonNode> ReadAsync(string id, CancellationToken ct) =>
        Missing.Contains(id) ? throw new ResourceUnavailableException($"{id} scollegato") : Task.FromResult<JsonNode>(JsonValue.Create(Values[id]));

    public async Task ApplyAsync(string id, JsonNode value, CancellationToken ct)
    {
        if (Missing.Contains(id)) throw new ResourceUnavailableException($"{id} scollegato");
        MaxConcurrent = Math.Max(MaxConcurrent, Interlocked.Increment(ref Concurrent));
        await Task.Delay(2, ct);
        Interlocked.Decrement(ref Concurrent);
        var v = value.ToString();
        if (RejectValues.Contains(v)) throw new ActionException($"valore {v} rifiutato");
        Values[id] = v;
        Writes.Enqueue($"{id}={v}");
        OnApply?.Invoke(v);
    }

    public JsonNode? Probe(string id) => Probed && !Missing.Contains(id) ? JsonValue.Create(Values[id]) : null;
    public string Format(JsonNode value) => value.ToString();
    public string DescribeResource(string id) => $"{kind} {id}";
    public IEnumerable<ResourceKey> Dependents(string id) => DependentsOf?.Invoke(id) ?? [];
}

public sealed class FakeSetting(string type) : ISettingHandler
{
    public string Type => type;
    public string Category => "Test";
    public string Title => type;
    public string Help => "";
    public bool RequiresReview => false;
    public bool Experimental => false;
    public bool WindowsNative => type != "scale";
    public IEnumerable<string> Touches(JsonObject p, Profile _) => [$"{type}:{p.Str("id")}"];
    public IReadOnlyList<ParamSpec> Specs { get; } = [new("id", "Id", ParamKind.Text) { Required = true, IsTarget = true }, new("value", "Valore", ParamKind.Text) { Required = true }];
    public IEnumerable<string> ValidateExtra(JsonObject p) => [];
    public ActionSummary Describe(JsonObject p) => new(p.Str("id"), p.Str("value"));
    public Task<IReadOnlyList<ResourceTarget>> ResolveAsync(JsonObject p, ActionContext ctx, CancellationToken ct) =>
        Task.FromResult<IReadOnlyList<ResourceTarget>>([new(new(type, p.Str("id")), JsonValue.Create(p.Str("value")))]);
}

public sealed class FakeCommand : ICommandHandler
{
    public readonly ConcurrentQueue<string> Runs = new();
    public string Type => "cmd";
    public string Category => "Test";
    public string Title => "Comando";
    public string Help => "";
    public bool RequiresReview => true;
    public bool Experimental => false;
    public IReadOnlyList<ParamSpec> Specs { get; } = [new("name", "Nome", ParamKind.Text) { Required = true }];
    public IEnumerable<string> ValidateExtra(JsonObject p) => [];
    public ActionSummary Describe(JsonObject p) => new("", p.Str("name"));
    public Task<string> ExecuteAsync(JsonObject p, ActionContext ctx, CancellationToken ct)
    {
        Runs.Enqueue(p.Str("name"));
        if (p.Str("name") == "fail") throw new ActionException("errore voluto");
        return Task.FromResult("ok");
    }
}

public sealed class FakeProcesses : IProcessSource
{
    private readonly object _gate = new();
    private readonly List<ProcessInfo> _list = [];
    private long _clock = 100;
    private int _pid = 1000;
    public int Foreground;

    public ProcessInfo Start(string path, int parent = 0, bool hidePath = false)
    {
        lock (_gate)
        {
            var p = new ProcessInfo(_pid += 4, ++_clock, parent, Path.GetFileName(path), hidePath ? null : path);
            _list.Add(p);
            return p;
        }
    }

    public void Kill(ProcessInfo p) { lock (_gate) _list.Remove(p); }
    public IReadOnlyList<ProcessInfo> Snapshot() { lock (_gate) return [.. _list]; }
    public int ForegroundPid() => Foreground;
    public void WatchExit(IReadOnlyCollection<ProcessInfo> processes) { }
}

public sealed class FakeConditions : IConditionEvaluator
{
    public readonly HashSet<string> True = [];
    public bool Evaluate(ActionCondition c) => True.Contains(c.Target);
}

/// <summary>Motore completo su risorse finte, con registro di ripristino vero in una cartella temporanea.</summary>
public sealed class Rig : IDisposable
{
    public readonly string Folder;
    public readonly FakeAdapter Mode = new("mode", 0), Scale = new("scale", 10), Volume = new("volume");
    public readonly FakeCommand Command = new();
    public readonly FakeProcesses Processes;
    public readonly FakeConditions Conditions = new();
    public readonly ActivityLog Log = new(null);
    public readonly ActionRegistry Registry;
    public ResourceArbiter Arbiter;
    public AutomationEngine Engine;
    public string Journal => Path.Combine(Folder, "recovery.json");

    public Rig(Rig? previous = null)
    {
        Folder = previous?.Folder ?? Directory.CreateTempSubdirectory("jcfg").FullName;
        Processes = previous?.Processes ?? new();
        (Mode.Values["m1"], Scale.Values["m1"], Volume.Values["spk"]) = ("1920", "100", "60");
        if (previous is not null) // stesso "PC" dopo un riavvio dell'app
            foreach (var (from, to) in new[] { (previous.Mode, Mode), (previous.Scale, Scale), (previous.Volume, Volume) })
                foreach (var kv in from.Values) to.Values[kv.Key] = kv.Value;
        Registry = new ActionRegistry().Add(Mode).Add(Scale).Add(Volume).Add(Command)
            .Add(new FakeSetting("mode")).Add(new FakeSetting("scale")).Add(new FakeSetting("volume"));
        Arbiter = new(Registry, Log, Journal);
        Engine = new(Registry, Arbiter, Processes, Conditions, Log, focusDebounceMs: 5);
    }

    public async Task Settle()
    {
        Engine.RequestRefresh();
        await Engine.DrainAsync();
        await Task.Delay(60); // periodo di tolleranza della chiusura
        await Engine.DrainAsync();
    }

    public static ActionItem Set(string type, string id, string value, RestoreMode restore = RestoreMode.Previous, string? explicitValue = null) => new()
    {
        Type = type,
        Params = new() { ["id"] = id, ["value"] = value },
        Restore = restore,
        RestoreParams = explicitValue is null ? null : new() { ["value"] = explicitValue },
    };

    public static ActionItem Cmd(string name) => new() { Type = "cmd", Params = new() { ["name"] = name } };

    public static Profile Profile(string name, string exe, int priority, params ActionItem[] start) => new()
    {
        Name = name, Enabled = true, Priority = priority, ExitGraceMs = 15,
        Matchers = [new() { Kind = MatchKind.FullPath, Value = exe }],
        OnStart = [.. start],
    };

    public void Dispose() { try { Directory.Delete(Folder, true); } catch (IOException) { } }
}
