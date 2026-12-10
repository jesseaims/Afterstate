using Afterstate.Core;
using Xunit;
using static Afterstate.Tests.Rig;

namespace Afterstate.Tests;

public class EngineTests : IDisposable
{
    private const string RobRun = @"D:\Rob Run\ROB RUN.exe", Minecraft = @"C:\mc\javaw.exe";
    private readonly Rig _r = new();
    public void Dispose() => _r.Dispose();

    private static Profile RobProfile(int priority = 50) => Profile("ROB RUN", RobRun, priority, Set("mode", "m1", "1680"), Set("scale", "m1", "125"));
    private static Profile McProfile(int priority = 80) => Profile("Minecraft", Minecraft, priority, Set("mode", "m1", "1280"), Set("volume", "spk", "30"));
    private (string Mode, string Scale, string Volume) State => (_r.Mode.Values["m1"], _r.Scale.Values["m1"], _r.Volume.Values["spk"]);
    private ProfileState StateOf(string name) => _r.Engine.Status.Single(s => s.Name == name).State;

    [Fact]
    public async Task Requested_scenario_robrun_and_minecraft()
    {
        await _r.Engine.StartAsync([RobProfile(), McProfile()], false);
        var rob = _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal(("1680", "125", "60"), State);
        var mc = _r.Processes.Start(Minecraft);
        await _r.Settle();
        Assert.Equal(("1280", "125", "30"), State);
        _r.Processes.Kill(mc);
        await _r.Settle();
        Assert.Equal(("1680", "125", "60"), State);   // torna a ROB RUN, volume ripristinato, scala ancora attiva
        _r.Processes.Kill(rob);
        await _r.Settle();
        Assert.Equal(("1920", "100", "60"), State);
        Assert.Empty(_r.Arbiter.Status);
    }

    [Fact]
    public async Task Lower_priority_profile_waits_and_never_flickers()
    {
        await _r.Engine.StartAsync([RobProfile(), McProfile()], false);
        var mc = _r.Processes.Start(Minecraft);
        await _r.Settle();
        var rob = _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal("1280", State.Mode);
        _r.Processes.Kill(rob);
        await _r.Settle();
        Assert.Equal("1280", State.Mode);
        _r.Processes.Kill(mc);
        await _r.Settle();
        Assert.Equal(["m1=1280", "m1=1920"], _r.Mode.Writes);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Equal_priority_is_decided_by_list_order_not_by_timing(bool firstStartsFirst)
    {
        await _r.Engine.StartAsync([RobProfile(50), McProfile(50)], false);
        foreach (var exe in firstStartsFirst ? new[] { RobRun, Minecraft } : [Minecraft, RobRun]) { _r.Processes.Start(exe); await _r.Settle(); }
        Assert.Equal("1680", State.Mode);
    }

    [Fact]
    public async Task Exit_runs_only_after_last_instance()
    {
        var p = RobProfile();
        p.OnStart.Add(Cmd("start"));
        p.OnExit.Add(Cmd("exit"));
        await _r.Engine.StartAsync([p], false);
        var a = _r.Processes.Start(RobRun);
        await _r.Settle();
        var b = _r.Processes.Start(RobRun);
        await _r.Settle();
        _r.Processes.Kill(a);
        await _r.Settle();
        Assert.Equal(["start"], _r.Command.Runs);
        Assert.Equal("1680", State.Mode);
        _r.Processes.Kill(b);
        await _r.Settle();
        Assert.Equal(["start", "exit"], _r.Command.Runs);
        Assert.Equal("1920", State.Mode);
    }

    [Fact]
    public async Task Rapid_restart_within_grace_does_not_repeat_actions()
    {
        var p = RobProfile();
        p.ExitGraceMs = 400;
        p.OnStart.Add(Cmd("start"));
        p.OnExit.Add(Cmd("exit"));
        await _r.Engine.StartAsync([p], false);
        for (int i = 0; i < 4; i++)
        {
            var x = _r.Processes.Start(RobRun);
            await _r.Settle();
            _r.Processes.Kill(x);
            _r.Engine.RequestRefresh();
            await _r.Engine.DrainAsync();
        }
        Assert.Equal(["start"], _r.Command.Runs);
        await Task.Delay(500);
        await _r.Engine.DrainAsync();
        Assert.Equal(["start", "exit"], _r.Command.Runs);
        Assert.Equal(["m1=1680", "m1=1920"], _r.Mode.Writes);
    }

    [Fact]
    public async Task Failed_sequence_rolls_back_only_its_own_changes()
    {
        var bad = McProfile();
        bad.OnStart.Add(Set("scale", "m1", "999"));
        _r.Scale.RejectValues.Add("999");
        (LogLevel, string, string)? notice = null;
        _r.Engine.Notify += (l, t, m) => { if (l == LogLevel.Error) notice = (l, t, m); };
        await _r.Engine.StartAsync([RobProfile(), bad], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        _r.Processes.Start(Minecraft);
        await _r.Settle();
        Assert.Equal(("1680", "125", "60"), State);
        Assert.Equal(ProfileState.Failed, StateOf("Minecraft"));
        Assert.Equal(ProfileState.Active, StateOf("ROB RUN"));
        Assert.Contains("scale (azione 3, All'avvio)", notice!.Value.Item3);
    }

    [Fact]
    public async Task Rollback_ignores_keep_mode()
    {
        var p = Profile("X", RobRun, 50, Set("volume", "spk", "10", RestoreMode.Keep), Cmd("fail"));
        await _r.Engine.StartAsync([p], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal("60", State.Volume);
    }

    [Fact]
    public async Task ContinueOnError_keeps_the_rest()
    {
        var fail = Cmd("fail");
        fail.ContinueOnError = true;
        await _r.Engine.StartAsync([Profile("X", RobRun, 50, Set("mode", "m1", "1680"), fail, Set("volume", "spk", "5"))], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal(("1680", "100", "5"), State);
    }

    [Theory]
    [InlineData(RestoreMode.Previous, "60")]
    [InlineData(RestoreMode.Keep, "20")]
    [InlineData(RestoreMode.Explicit, "45")]
    public async Task Restore_modes(RestoreMode mode, string expected)
    {
        await _r.Engine.StartAsync([Profile("X", RobRun, 50, Set("volume", "spk", "20", mode, mode == RestoreMode.Explicit ? "45" : null))], false);
        var p = _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal("20", State.Volume);
        _r.Processes.Kill(p);
        await _r.Settle();
        Assert.Equal(expected, State.Volume);
    }

    [Fact]
    public async Task Exit_value_does_not_disturb_a_profile_still_active()
    {
        var rob = RobProfile();
        rob.OnExit.Add(Set("volume", "spk", "77"));
        await _r.Engine.StartAsync([rob, McProfile()], false);
        var a = _r.Processes.Start(RobRun);
        var b = _r.Processes.Start(Minecraft);
        await _r.Settle();
        _r.Processes.Kill(a);
        await _r.Settle();
        Assert.Equal("30", State.Volume);
        _r.Processes.Kill(b);
        await _r.Settle();
        Assert.Equal("77", State.Volume);
    }

    [Fact]
    public async Task Failed_exit_sequence_is_undone()
    {
        var rob = RobProfile();
        rob.OnExit.AddRange([Set("volume", "spk", "77"), Cmd("fail")]);
        await _r.Engine.StartAsync([rob], false);
        var a = _r.Processes.Start(RobRun);
        await _r.Settle();
        _r.Processes.Kill(a);
        await _r.Settle();
        Assert.Equal(("1920", "100", "60"), State);
    }

    [Fact]
    public async Task Focus_events_are_independent_from_process_exit()
    {
        var p = RobProfile();
        p.OnFocus.Add(Set("volume", "spk", "15"));
        p.OnBlur.Add(Cmd("blur"));
        await _r.Engine.StartAsync([p], false);
        var a = _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal("60", State.Volume);
        await Focus(a.Pid);
        Assert.Equal("15", State.Volume);
        await Focus(1);
        Assert.Equal(("1680", "125", "60"), State);
        Assert.Equal(["blur"], _r.Command.Runs);
        await Focus(a.Pid);
        _r.Processes.Kill(a);
        await _r.Settle();
        Assert.Equal(("1920", "100", "60"), State);
        Assert.Equal(["blur", "blur"], _r.Command.Runs);

        async Task Focus(int pid)
        {
            _r.Processes.Foreground = pid;
            _r.Engine.RequestFocusCheck();
            await Task.Delay(60);
            await _r.Engine.DrainAsync();
        }
    }

    [Fact]
    public async Task Closing_during_a_delay_cancels_the_rest()
    {
        var p = RobProfile();
        p.OnStart.Add(Set("volume", "spk", "1"));
        p.OnStart[^1].DelayMs = 30_000;
        await _r.Engine.StartAsync([p], false);
        var a = _r.Processes.Start(RobRun);
        _r.Engine.RequestRefresh();
        await Until(() => State.Scale == "125");
        _r.Processes.Kill(a);
        _r.Engine.RequestRefresh();
        await Until(() => State.Mode == "1920");
        await _r.Engine.DrainAsync();
        Assert.Equal(("1920", "100", "60"), State);
    }

    [Fact]
    public async Task Unmet_condition_skips_the_action()
    {
        var p = RobProfile();
        p.OnStart[0].Conditions.Add(new() { Type = ConditionType.MonitorConnected, Target = "m9" });
        p.OnStart[1].Conditions.Add(new() { Type = ConditionType.MonitorConnected, Target = "m9", Negate = true });
        await _r.Engine.StartAsync([p], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal(("1920", "125", "60"), State);
    }

    [Fact]
    public async Task Pause_restores_and_resume_reapplies_settings_only()
    {
        var p = RobProfile();
        p.OnStart.Add(Cmd("start"));
        p.OnExit.Add(Cmd("exit"));
        await _r.Engine.StartAsync([p], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        await _r.Engine.SetPausedAsync(true);
        Assert.Equal(("1920", "100", "60"), State);
        Assert.Equal(ProfileState.Paused, StateOf("ROB RUN"));
        await _r.Engine.SetPausedAsync(false);
        await _r.Settle();
        Assert.Equal(("1680", "125", "60"), State);
        Assert.Equal(["start"], _r.Command.Runs);
    }

    [Fact]
    public async Task RestoreAll_holds_profiles_until_next_launch()
    {
        await _r.Engine.StartAsync([RobProfile()], false);
        var a = _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal(2, await _r.Engine.RestoreAllAsync());
        await _r.Settle();
        Assert.Equal(("1920", "100", "60"), State);
        Assert.Equal(ProfileState.Held, StateOf("ROB RUN"));
        _r.Processes.Kill(a);
        await _r.Settle();
        _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal("1680", State.Mode);
    }

    [Fact]
    public async Task Profile_enabled_while_app_is_open_can_apply_settings_without_commands()
    {
        var p = RobProfile();
        p.OnStart.Add(Cmd("start"));
        (p.Enabled, p.AlreadyRunning) = (false, AlreadyRunningBehavior.SettingsOnly);
        await _r.Engine.StartAsync([p], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        p.Enabled = true;
        await _r.Engine.UpdateProfilesAsync([p]);
        await _r.Settle();
        Assert.Equal("1680", State.Mode);
        Assert.Empty(_r.Command.Runs);
        p.Enabled = false;
        await _r.Engine.UpdateProfilesAsync([p]);
        await _r.Settle();
        Assert.Equal("1920", State.Mode);
    }

    [Fact]
    public async Task Priority_change_is_applied_live()
    {
        var (rob, mc) = (RobProfile(50), McProfile(80));
        await _r.Engine.StartAsync([rob, mc], false);
        _r.Processes.Start(RobRun);
        _r.Processes.Start(Minecraft);
        await _r.Settle();
        Assert.Equal("1280", State.Mode);
        rob.Priority = 90;
        await _r.Engine.UpdateProfilesAsync([rob, mc]);
        Assert.Equal("1680", State.Mode);
    }

    [Fact]
    public async Task Profile_needing_review_never_runs()
    {
        var p = RobProfile();
        p.NeedsReview = true;
        await _r.Engine.StartAsync([p], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal("1920", State.Mode);
    }

    [Fact]
    public async Task Changes_are_serialized_under_concurrent_starts()
    {
        var profiles = Enumerable.Range(0, 12).Select(i => Profile($"P{i}", $@"C:\g\{i}.exe", i, Set("mode", "m1", $"{1000 + i}"))).ToList();
        await _r.Engine.StartAsync(profiles, false);
        var all = Enumerable.Range(0, 12).Select(i => _r.Processes.Start($@"C:\g\{i}.exe")).ToList();
        await _r.Settle();
        Assert.Equal("1011", State.Mode);
        all.ForEach(_r.Processes.Kill);
        await _r.Settle();
        await Until(() => State.Mode == "1920");
        Assert.Equal(1, _r.Mode.MaxConcurrent);
    }

    [Fact]
    public async Task Originals_are_captured_before_the_first_change_alters_others()
    {
        // Come Windows: cambiare risoluzione sposta anche la scala.
        _r.Mode.OnApply = v => _r.Scale.Values["m1"] = v == "1920" ? "100" : "150";
        _r.Mode.DependentsOf = id => [new("scale", id)];
        await _r.Engine.StartAsync([RobProfile(), McProfile()], false);
        var rob = _r.Processes.Start(RobRun);
        await _r.Settle();
        var mc = _r.Processes.Start(Minecraft);
        await _r.Settle();
        Assert.Equal("125", State.Scale); // riaffermata dopo il cambio risoluzione di Minecraft
        _r.Processes.Kill(mc);
        _r.Processes.Kill(rob);
        await _r.Settle();
        Assert.Equal(("1920", "100", "60"), State);
    }

    [Fact]
    public async Task Manual_test_wins_and_always_reverts()
    {
        await _r.Engine.StartAsync([McProfile(100)], false);
        _r.Processes.Start(Minecraft);
        await _r.Settle();
        var t = Profile("Prova", RobRun, 1, Set("mode", "m1", "800", RestoreMode.Keep), Cmd("start"));
        var result = await _r.Engine.TestAsync(t, ProfileEvent.Start, false, default);
        Assert.True(result.Success);
        Assert.Equal("800", State.Mode);
        Assert.Empty(_r.Command.Runs);
        await _r.Engine.EndTestAsync(result.SequenceId);
        Assert.Equal("1280", State.Mode);
    }

    internal static async Task Until(Func<bool> condition)
    {
        for (int i = 0; i < 300 && !condition(); i++) await Task.Delay(10);
        Assert.True(condition());
    }
}

public class RecoveryTests : IDisposable
{
    private const string RobRun = @"D:\Rob Run\ROB RUN.exe";
    private readonly Rig _r = new();
    public void Dispose() => _r.Dispose();
    private static Profile P(RestoreMode mode = RestoreMode.Previous) => Profile("ROB RUN", RobRun, 50, Set("mode", "m1", "1680", mode), Set("volume", "spk", "20", mode));

    /// <summary>Avvia il gioco, applica il profilo e poi "abbandona" il motore senza chiuderlo, come in un crash.</summary>
    private async Task<(ProcessInfo Game, Rig After)> Crash(Profile p)
    {
        await _r.Engine.StartAsync([p], false);
        var game = _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.True(File.Exists(_r.Journal));
        return (game, new Rig(_r));
    }

    [Fact]
    public async Task Crash_then_game_closed_restores_originals()
    {
        var p = P();
        var (game, after) = await Crash(p);
        _r.Processes.Kill(game);
        await after.Engine.StartAsync([p], false);
        Assert.Equal(("1920", "60"), (after.Mode.Values["m1"], after.Volume.Values["spk"]));
        Assert.Empty(after.Arbiter.Status);
        Assert.Empty(new Rig(after).Arbiter.Status); // il registro su disco è vuoto
    }

    [Fact]
    public async Task Crash_with_game_still_open_keeps_the_real_originals()
    {
        var p = P();
        var (game, after) = await Crash(p);
        await after.Engine.StartAsync([p], false);
        Assert.Equal("1680", after.Mode.Values["m1"]);
        Assert.Empty(after.Mode.Writes); // nessuno sfarfallio: era già applicata
        _r.Processes.Kill(game);
        await after.Settle();
        Assert.Equal(("1920", "60"), (after.Mode.Values["m1"], after.Volume.Values["spk"]));
    }

    [Fact]
    public async Task Crash_recovery_also_runs_when_paused()
    {
        var (_, after) = await Crash(P());
        await after.Engine.StartAsync([P()], paused: true);
        Assert.Equal("1920", after.Mode.Values["m1"]);
    }

    [Fact]
    public async Task Recovery_respects_changes_made_by_the_user_meanwhile()
    {
        var (game, after) = await Crash(P());
        _r.Processes.Kill(game);
        after.Volume.Values["spk"] = "42";
        await after.Engine.StartAsync([], false);
        Assert.Equal(("1920", "42"), (after.Mode.Values["m1"], after.Volume.Values["spk"]));
    }

    [Fact]
    public async Task Recovery_respects_keep()
    {
        var (game, after) = await Crash(P(RestoreMode.Keep));
        _r.Processes.Kill(game);
        await after.Engine.StartAsync([], false);
        Assert.Equal("20", after.Volume.Values["spk"]);
        Assert.Empty(after.Arbiter.Status);
    }

    [Fact]
    public async Task Journal_is_on_disk_before_the_change_happens()
    {
        string? seen = null;
        _r.Mode.OnApply = _ => seen ??= File.ReadAllText(_r.Journal);
        await _r.Engine.StartAsync([P()], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Contains("1920", seen);
        Assert.Contains("1680", seen);
    }

    [Fact]
    public async Task No_journal_means_no_change()
    {
        Directory.CreateDirectory(_r.Journal); // impossibile scrivere il registro
        await _r.Engine.StartAsync([P()], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        Assert.Equal("1920", _r.Mode.Values["m1"]);
        Assert.Empty(_r.Mode.Writes);
    }

    [Fact]
    public async Task Corrupt_journal_does_not_block_startup()
    {
        File.WriteAllText(_r.Journal, "{ rotto");
        var after = new Rig(_r);
        await after.Engine.StartAsync([P()], false);
        _r.Processes.Start(RobRun);
        await after.Settle();
        Assert.Equal("1680", after.Mode.Values["m1"]);
    }

    [Fact]
    public async Task Disconnected_monitor_is_restored_when_it_returns()
    {
        await _r.Engine.StartAsync([P()], false);
        var game = _r.Processes.Start(RobRun);
        await _r.Settle();
        _r.Mode.Missing.Add("m1");
        _r.Processes.Kill(game);
        await _r.Settle();
        Assert.Equal("60", _r.Volume.Values["spk"]); // il resto viene ripristinato comunque
        Assert.True(Assert.Single(_r.Arbiter.Status).PendingRestore);
        _r.Mode.Missing.Clear();
        await _r.Engine.OnDevicesChangedAsync();
        Assert.Equal("1920", _r.Mode.Values["m1"]);
        Assert.Empty(_r.Arbiter.Status);
    }

    [Fact]
    public async Task Resume_from_sleep_reapplies_what_windows_reset()
    {
        await _r.Engine.StartAsync([P()], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        _r.Mode.Values["m1"] = "1920";
        await _r.Engine.OnDevicesChangedAsync();
        Assert.Equal("1920", _r.Mode.Values["m1"]); // un cambio di dispositivi non contrasta il gioco
        await _r.Engine.OnResumeAsync();
        Assert.Equal("1680", _r.Mode.Values["m1"]);
    }

    [Fact]
    public async Task Device_that_forgets_its_value_gets_it_back()
    {
        await _r.Engine.StartAsync([P()], false);
        var game = _r.Processes.Start(RobRun);
        await _r.Settle();
        _r.Mode.Values["m1"] = "1920";
        await _r.Arbiter.ReassertLostAsync();
        Assert.Equal("1920", _r.Mode.Values["m1"]); // le altre risorse non si toccano
        _r.Mode.Probed = true;
        _r.Mode.Missing.Add("m1");
        await _r.Arbiter.ReassertLostAsync();       // addormentato: nessun errore
        Assert.Null(_r.Arbiter.Status.Single(s => s.Kind == "mode").Error);
        _r.Mode.Missing.Clear();
        await _r.Arbiter.ReassertLostAsync();
        Assert.Equal("1680", _r.Mode.Values["m1"]);
        _r.Mode.Values["m1"] = "1440";              // scelto dall'utente
        await _r.Arbiter.ReassertLostAsync();
        Assert.Equal("1440", _r.Mode.Values["m1"]);
        _r.Processes.Kill(game);
        await _r.Settle();
        Assert.Equal("1920", _r.Mode.Values["m1"]);
    }

    [Fact]
    public async Task Engine_checks_forgetful_devices_only_while_the_app_is_open()
    {
        _r.Mode.Probed = true;
        await _r.Engine.StartAsync([P()], false);
        var game = _r.Processes.Start(RobRun);
        await _r.Settle();
        _r.Mode.Values["m1"] = "1920";
        for (int i = 0; i < 80 && _r.Mode.Values["m1"] != "1680"; i++)
        {
            await Task.Delay(100);
            await _r.Settle(); // nessun processo cambia: deve bastare il controllo periodico
        }
        Assert.Equal("1680", _r.Mode.Values["m1"]);
        _r.Processes.Kill(game);
        await _r.Settle();
        int writes = _r.Mode.Writes.Count;
        await _r.Arbiter.ReassertLostAsync();
        Assert.Equal(writes, _r.Mode.Writes.Count);
    }

    [Fact]
    public async Task Clean_stop_restores_everything()
    {
        await _r.Engine.StartAsync([P()], false);
        _r.Processes.Start(RobRun);
        await _r.Settle();
        await _r.Engine.StopAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(("1920", "60"), (_r.Mode.Values["m1"], _r.Volume.Values["spk"]));
        Assert.Empty(new Rig(_r).Arbiter.Status);
    }
}
