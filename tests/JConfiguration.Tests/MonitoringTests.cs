using JConfiguration.Core;
using JConfiguration.Windows;
using Xunit;
using static JConfiguration.Tests.Rig;

namespace JConfiguration.Tests;

/// <summary>Monitoraggio per singola app: ROB RUN parte all'accesso, Siege solo a mano.</summary>
public class MonitoringTests : IDisposable
{
    private const string RobRun = @"D:\Rob Run\ROB RUN.exe", Siege = @"C:\Siege\RainbowSix.exe";
    private readonly Rig _r = new();
    public void Dispose() => _r.Dispose();

    private readonly Profile _rob = Profile("ROB RUN", RobRun, 50, Set("mode", "m1", "1680"), Cmd("rob"));
    private readonly Profile _siege = Profile("Siege", Siege, 50, Set("volume", "spk", "70"), Cmd("siege"));
    private (string Mode, string Volume) State => (_r.Mode.Values["m1"], _r.Volume.Values["spk"]);
    private ProfileState StateOf(string name) => _r.Engine.Status.Single(s => s.Name == name).State;

    private Task Login()
    {
        _rob.MonitorAtLogin = true;
        return _r.Engine.StartAsync([_rob, _siege], paused: false, atLogin: true);
    }

    [Fact]
    public async Task Login_alone_runs_nothing()
    {
        await Login();
        await _r.Settle();
        Assert.Equal(("1920", "60"), State);
        Assert.Empty(_r.Command.Runs);
        Assert.Equal((ProfileState.Waiting, ProfileState.Idle), (StateOf("ROB RUN"), StateOf("Siege")));
    }

    [Fact]
    public async Task After_login_only_the_opted_in_profile_reacts_until_the_other_is_started_by_hand()
    {
        await Login();
        var rob = _r.Processes.Start(RobRun);
        var siege = _r.Processes.Start(Siege);
        await _r.Settle();
        Assert.Equal(("1680", "60"), State);
        Assert.Equal(["rob"], _r.Command.Runs);

        await _r.Engine.SetMonitoredAsync(_siege.Id, true); // Siege è già aperto
        await _r.Settle();
        Assert.Equal(("1680", "70"), State);
        Assert.Equal(["rob", "siege"], _r.Command.Runs);

        _r.Processes.Kill(rob);
        await _r.Settle();
        Assert.Equal(("1920", "70"), State); // indipendenti
        _r.Processes.Kill(siege);
        await _r.Settle();
        Assert.Equal(("1920", "60"), State);
        _r.Processes.Start(Siege);
        await _r.Settle();
        Assert.Equal("70", State.Volume); // resta monitorato per tutta la sessione
    }

    [Fact]
    public async Task Process_already_open_at_login_gets_every_action()
    {
        _r.Processes.Start(RobRun);
        _r.Processes.Start(Siege);
        await Login();
        await _r.Settle();
        Assert.Equal(("1680", "60"), State);
        Assert.Equal(["rob"], _r.Command.Runs);
    }

    [Fact]
    public async Task Opening_the_app_by_hand_monitors_every_enabled_profile()
    {
        await _r.Engine.StartAsync([_rob, _siege], false);
        _r.Processes.Start(Siege);
        await _r.Settle();
        Assert.Equal("70", State.Volume);
    }

    [Fact]
    public async Task Stopping_monitoring_restores_and_does_not_touch_the_other_profile()
    {
        await _r.Engine.StartAsync([_rob, _siege], false);
        _r.Processes.Start(RobRun);
        _r.Processes.Start(Siege);
        await _r.Settle();
        await _r.Engine.SetMonitoredAsync(_siege.Id, false);
        await _r.Settle();
        Assert.Equal(("1680", "60"), State);
        Assert.Equal(ProfileState.Idle, StateOf("Siege"));
    }

    [Fact]
    public async Task Editing_a_profile_does_not_start_monitoring_but_enabling_it_does()
    {
        await Login();
        _r.Processes.Start(Siege);
        var edited = Json.Clone(_siege);
        (edited.Notes, edited.MonitorAtLogin) = ("x", true);
        await _r.Engine.UpdateProfilesAsync([_rob, edited]);
        await _r.Settle();
        Assert.Equal(ProfileState.Idle, StateOf("Siege")); // l'opzione vale dal prossimo accesso
        edited.Enabled = false;
        await _r.Engine.UpdateProfilesAsync([_rob, edited]);
        edited.Enabled = true;
        await _r.Engine.UpdateProfilesAsync([_rob, edited]);
        await _r.Settle();
        Assert.Equal("70", State.Volume);
    }

    [Fact]
    public async Task A_disabled_profile_cannot_be_monitored()
    {
        _siege.Enabled = false;
        _siege.MonitorAtLogin = true;
        _r.Processes.Start(Siege);
        await Login();
        await _r.Engine.SetMonitoredAsync(_siege.Id, true);
        await _r.Settle();
        Assert.Equal("60", State.Volume);
    }

    [Fact]
    public async Task Pause_and_resume_do_not_launch_programs_twice()
    {
        await _r.Engine.StartAsync([_rob], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        await _r.Engine.SetPausedAsync(true);
        Assert.Equal("1920", State.Mode);
        await _r.Engine.SetPausedAsync(false);
        await _r.Settle();
        Assert.Equal("1680", State.Mode);
        Assert.Equal(["rob"], _r.Command.Runs);
    }

    [Fact]
    public async Task Restart_after_a_crash_does_not_launch_programs_twice()
    {
        await _r.Engine.StartAsync([_rob], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        using var after = new Rig(_r);
        await after.Engine.StartAsync([_rob], false);
        await after.Settle();
        Assert.Equal("1680", after.Mode.Values["m1"]);
        Assert.Empty(after.Command.Runs);
    }

    [Fact]
    public void New_imported_and_duplicated_profiles_are_not_monitored_at_login()
    {
        Assert.False(new Profile().MonitorAtLogin);
        _rob.MonitorAtLogin = true;
        Assert.False(ProfileExchange.Duplicate(_rob, "copia").MonitorAtLogin);
        var imported = new ProfileExchange(_r.Registry).Import(ProfileExchange.Export([_rob])).Profiles.Single();
        Assert.False(imported.MonitorAtLogin || imported.Enabled);
        Assert.DoesNotContain(Catalog.Examples(), p => p.MonitorAtLogin || p.Enabled);
    }

    [Fact]
    public void Monitoring_options_survive_saving()
    {
        var store = new DataStore(_r.Folder);
        (_rob.MonitorAtLogin, _rob.WindowsOnly, _rob.OnStart[0].Priority) = (true, true, 90);
        store.SaveProfiles([_rob]);
        var p = store.LoadProfiles()!.Single();
        Assert.True(p.MonitorAtLogin && p.WindowsOnly);
        Assert.Equal(90, p.OnStart[0].Priority);
    }
}

/// <summary>«Solo impostazioni di Windows»: il blocco sta nel motore, non nell'editor.</summary>
public class WindowsOnlyTests : IDisposable
{
    private const string Siege = @"C:\Siege\RainbowSix.exe";
    private readonly Rig _r = new();
    public void Dispose() => _r.Dispose();

    /// <summary>Profilo già salvato con azioni vietate in ogni sequenza. «scale» fa la parte di un'integrazione non nativa.</summary>
    private static Profile Mixed(bool only) => new()
    {
        Name = "Siege", Enabled = true, WindowsOnly = only, ExitGraceMs = 15,
        Matchers = [new() { Value = Siege }],
        OnStart = [Cmd("start"), Set("scale", "m1", "150"), Set("volume", "spk", "70")],
        OnExit = [Cmd("exit")],
        OnFocus = [Cmd("focus")],
        OnBlur = [Cmd("blur")],
    };

    [Fact]
    public async Task Saved_incompatible_actions_never_run_and_allowed_ones_are_restored()
    {
        var store = new DataStore(_r.Folder);
        store.SaveProfiles([Mixed(true)]);
        await _r.Engine.StartAsync(store.LoadProfiles()!, false);
        var game = _r.Processes.Start(Siege);
        _r.Processes.Foreground = game.Pid;
        await _r.Settle();
        Assert.Equal("70", _r.Volume.Values["spk"]);
        _r.Processes.Foreground = 0;
        await _r.Settle();
        _r.Processes.Kill(game);
        await _r.Settle();
        Assert.Equal("60", _r.Volume.Values["spk"]);
        Assert.Empty(_r.Command.Runs);
        Assert.Empty(_r.Scale.Writes);
        Assert.Contains(_r.Log.Snapshot(), e => e.Level == LogLevel.Warning && e.Message.Contains("Solo impostazioni di Windows"));
    }

    [Fact]
    public async Task Without_the_mode_the_same_profile_runs_everything()
    {
        await _r.Engine.StartAsync([Mixed(false)], false);
        var game = _r.Processes.Start(Siege);
        await _r.Settle();
        _r.Processes.Kill(game);
        await _r.Settle();
        Assert.Equal(["start", "exit"], _r.Command.Runs);
        Assert.Equal(["m1=150", "m1=100"], _r.Scale.Writes);
    }

    [Fact]
    public async Task Manual_test_and_preview_respect_the_mode()
    {
        var p = Mixed(true);
        await _r.Engine.StartAsync([p], false);
        var t = await _r.Engine.TestAsync(p, ProfileEvent.Start, includeCommands: true, default);
        await _r.Engine.EndTestAsync(t.SequenceId);
        Assert.Equal(2, t.Actions.Count(a => a.Status == ActionStatus.Skipped));
        Assert.Empty(_r.Command.Runs);
        Assert.Empty(_r.Scale.Writes);
        Assert.Equal(2, (await _r.Engine.PreviewAsync(p, ProfileEvent.Start)).Count(l => l.Note.Contains("Solo impostazioni di Windows")));
    }

    [Fact]
    public async Task Turning_the_mode_on_while_the_game_is_open_blocks_the_exit_commands()
    {
        var p = Mixed(false);
        await _r.Engine.StartAsync([p], false);
        var game = _r.Processes.Start(Siege);
        await _r.Settle();
        var strict = Json.Clone(p);
        strict.WindowsOnly = true;
        await _r.Engine.UpdateProfilesAsync([strict]);
        _r.Processes.Kill(game);
        await _r.Settle();
        Assert.Equal(["start"], _r.Command.Runs);
        Assert.Equal(("100", "60"), (_r.Scale.Values["m1"], _r.Volume.Values["spk"])); // i ripristini restano
    }

    [Fact]
    public void Real_catalog_allows_only_native_screen_audio_and_pointer_actions()
    {
        var registry = Catalog.Create(() => new(), (_, _) => { });
        var p = new Profile { WindowsOnly = true };
        var allowed = registry.Handlers.Where(h => registry.Blocked(p, new() { Type = h.Type }) is null).Select(h => h.Type).Order();
        Assert.Equal(["audio.app", "audio.input", "audio.output", "display.mode", "pointer.speed"], allowed);
        Assert.NotNull(registry.Blocked(p, new() { Type = "sconosciuta" }));
        foreach (var example in Catalog.Examples().Where(x => x.WindowsOnly)) Assert.All(example.AllActions(), a => Assert.Null(registry.Blocked(example, a)));
        Assert.Contains(Catalog.Examples(), x => x.WindowsOnly);
    }
}

public class ConflictTests : IDisposable
{
    private readonly Rig _r = new();
    public void Dispose() => _r.Dispose();

    [Fact]
    public void Conflict_names_the_other_profile_and_who_wins()
    {
        var a = Profile("ROB RUN", @"C:\a.exe", 50, Set("mode", "m1", "1680"), Set("volume", "spk", "20"));
        var b = Profile("Siege", @"C:\b.exe", 70, Set("mode", "m1", "1920"));
        var c = _r.Registry.Conflicts([a, b], a, a.OnStart[0]).Single();
        Assert.Equal(("Siege", 70, true), (c.Other.Name, c.Priority, c.OtherWins));
        Assert.Empty(_r.Registry.Conflicts([a, b], a, a.OnStart[1]));
        Assert.False(_r.Registry.Conflicts([a, b], b, b.OnStart[0]).Single().OtherWins);

        a.OnStart[0].Priority = 90; // priorità della singola azione
        Assert.False(_r.Registry.Conflicts([a, b], a, a.OnStart[0]).Single().OtherWins);
        (a.OnStart[0].Priority, b.Priority) = (null, 50);
        Assert.False(_r.Registry.Conflicts([a, b], a, a.OnStart[0]).Single().OtherWins); // a parità vince il primo
        b.Enabled = false;
        Assert.Empty(_r.Registry.Conflicts([a, b], a, a.OnStart[0]));
    }

    [Fact]
    public async Task Action_priority_overrides_the_profile_and_survives_ranking_updates()
    {
        var a = Profile("A", @"C:\a.exe", 10, Set("mode", "m1", "1680"), Set("volume", "spk", "20"));
        var b = Profile("B", @"C:\b.exe", 50, Set("mode", "m1", "1280"), Set("volume", "spk", "30"));
        a.OnStart[0].Priority = 90;
        await _r.Engine.StartAsync([a, b], false);
        _r.Processes.Start(@"C:\a.exe");
        _r.Processes.Start(@"C:\b.exe");
        await _r.Settle();
        Assert.Equal(("1680", "30"), (_r.Mode.Values["m1"], _r.Volume.Values["spk"]));
        b.Priority = 60;
        await _r.Engine.UpdateProfilesAsync([a, b]);
        await _r.Settle();
        Assert.Equal(("1680", "30"), (_r.Mode.Values["m1"], _r.Volume.Values["spk"]));
    }

    [Fact]
    public void Primary_monitor_and_the_same_monitor_by_id_are_one_resource()
    {
        if (Displays.TryFind("primary") is not { } m) return;
        var h = new DisplayModeAction();
        Assert.Equal(((IActionHandler)h).Touches(new() { ["monitor"] = "primary" }, new()), ((IActionHandler)h).Touches(new() { ["monitor"] = m.Id }, new()));
    }
}
