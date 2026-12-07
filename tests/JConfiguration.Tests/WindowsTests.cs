using System.Diagnostics;
using System.Text.Json.Nodes;
using JConfiguration.Core;
using JConfiguration.Windows;
using Xunit;
using Xunit.Abstractions;
using static JConfiguration.Tests.EngineTests;

namespace JConfiguration.Tests;

/// <summary>Windows reale, ma senza modificare alcuna impostazione: solo letture e processi di prova.</summary>
public class WindowsTests(ITestOutputHelper output) : IDisposable
{
    private static readonly string TestApp = Path.Combine(AppContext.BaseDirectory, "JCfgTestApp.exe");
    private readonly List<Process> _started = [];
    private readonly ProcessList _processes = new();
    private readonly LaunchedProcesses _launched = new();
    private readonly Profile _profile = new() { Name = "Prova" };

    private Process Run(string args = "")
    {
        var p = Process.Start(new ProcessStartInfo(TestApp, args) { UseShellExecute = false })!;
        _started.Add(p);
        return p;
    }

    private Task<string> Execute(ICommandHandler h, JsonObject p) => h.ExecuteAsync(p, new() { Profile = _profile, Action = new(), Baseline = _ => null, Launched = _launched }, default);

    public void Dispose()
    {
        foreach (var p in Process.GetProcessesByName("JCfgTestApp")) { try { p.Kill(); } catch (InvalidOperationException) { } p.Dispose(); }
    }

    [Fact]
    public void Process_list_matches_the_system()
    {
        using var me = Process.GetCurrentProcess();
        var info = _processes.Snapshot().Single(p => p.Pid == me.Id);
        Assert.Equal(me.StartTime.ToFileTimeUtc(), info.StartTime);
        Assert.Equal(Environment.ProcessPath, info.Path, ignoreCase: true);
        var sw = Stopwatch.StartNew();
        for (int i = 0; i < 50; i++) _processes.Snapshot();
        output.WriteLine($"Controllo processi: {sw.Elapsed.TotalMilliseconds / 50:0.00} ms, {_processes.Snapshot().Count} processi");
    }

    [Fact]
    public async Task Real_launcher_and_child_drive_the_engine()
    {
        using var rig = new Rig();
        using var monitor = new ProcessMonitor();
        var engine = new AutomationEngine(rig.Registry, rig.Arbiter, monitor, rig.Conditions, rig.Log);
        monitor.ProcessesChanged += engine.RequestRefresh;
        monitor.Start(200);
        // Il "launcher" è cmd.exe, il gioco è JCfgTestApp: il launcher si chiude subito.
        var p = Rig.Profile("Gioco", TestApp, 50, Rig.Set("mode", "m1", "1680"));
        await engine.StartAsync([p], false);
        var first = Run("--exit-after 60000");
        await Until(() => rig.Mode.Values["m1"] == "1680");
        var second = Run();
        await Until(() => engine.Status[0].Reason.Contains("altre 1"));
        first.Kill();
        await Task.Delay(500);
        Assert.Equal("1680", rig.Mode.Values["m1"]);
        second.Kill();
        await Until(() => rig.Mode.Values["m1"] == "1920");
        await engine.StopAsync(TimeSpan.FromSeconds(3));
    }

    [Fact]
    public async Task Launch_avoids_duplicates_and_close_targets_only_own_instance()
    {
        var foreign = Run("--title estranea");
        var launch = new LaunchAppAction(_processes);
        var close = new CloseAppAction(_processes);
        Assert.Contains("già aperto", await Execute(launch, new() { ["path"] = TestApp }));
        Assert.Contains("avviato", await Execute(launch, new() { ["path"] = TestApp, ["single"] = false, ["args"] = "--title mia" }));
        var mine = Assert.Single(_launched.Snapshot());
        using var p = Process.GetProcessById(mine.Pid);
        p.WaitForInputIdle(5000);
        await Task.Delay(300);
        Assert.Contains("chiuso", await Execute(close, new() { ["target"] = TestApp, ["onlyLaunched"] = true, ["timeout"] = 5 }));
        Assert.True(p.HasExited);
        Assert.False(foreign.HasExited);
        Assert.Contains("nessuna istanza", await Execute(close, new() { ["target"] = TestApp, ["onlyLaunched"] = true }));
    }

    [Fact]
    public async Task Forced_stop_only_when_explicitly_allowed()
    {
        var p = Run("--ignore-close");
        p.WaitForInputIdle(5000);
        await Task.Delay(300);
        var close = new CloseAppAction(_processes);
        var ex = await Assert.ThrowsAsync<ActionException>(() => Execute(close, new() { ["target"] = "JCfgTestApp.exe", ["timeout"] = 1 }));
        Assert.Contains("non si è chiuso", ex.Message);
        Assert.False(p.HasExited);
        Assert.Contains("forzatamente", await Execute(close, new() { ["target"] = "JCfgTestApp.exe", ["timeout"] = 1, ["force"] = true }));
        Assert.True(p.HasExited);
    }

    [Fact]
    public async Task Scripts_report_exit_code_and_support_spaces()
    {
        var dir = Directory.CreateTempSubdirectory("jcfg con spazi").FullName;
        var bat = Path.Combine(dir, "prova script.cmd");
        File.WriteAllText(bat, "@echo %~1> \"%~dp0out.txt\"\r\n@exit /b %2\r\n");
        var run = new RunProgramAction();
        Assert.Contains("completato", await Execute(run, new() { ["path"] = bat, ["args"] = "\"ciao mondo\" 0" }));
        Assert.Equal("ciao mondo", File.ReadAllText(Path.Combine(dir, "out.txt")).Trim());
        Assert.Contains("codice 3", (await Assert.ThrowsAsync<ActionException>(() => Execute(run, new() { ["path"] = bat, ["args"] = "x 3" }))).Message);
        Directory.Delete(dir, true);
    }

    [Fact]
    public void Examples_are_valid_and_disabled()
    {
        var registry = Catalog.Create(() => new(), (_, _) => { });
        foreach (var p in Catalog.Examples())
        {
            Assert.False(p.Enabled);
            Assert.Empty(registry.Validate(p));
        }
        foreach (var h in registry.Handlers) Assert.NotNull(h.Describe(Catalog.NewAction(h).Params));
    }

    [Theory]
    [InlineData("explorer")]
    [InlineData(@"C:\Windows\explorer.exe")]
    public void System_processes_cannot_be_targeted(string target)
    {
        var registry = Catalog.Create(() => new(), (_, _) => { });
        Assert.NotEmpty(registry.Validate(new ActionItem { Type = "app.close", Params = new() { ["target"] = target } }));
    }

    [Theory]
    [InlineData("display.mode", """{"monitor":"primary"}""")]
    [InlineData("display.mode", """{"monitor":"primary","mode":"grande"}""")]
    [InlineData("pointer.speed", """{"speed":21}""")]
    [InlineData("mouse.razer.dpi", """{"dpi":50}""")]
    [InlineData("audio.output", """{"device":"default"}""")]
    [InlineData("audio.output", """{"device":"default","volume":101}""")]
    [InlineData("audio.output", """{"device":"default","volume":{"a":1}}""")]
    [InlineData("app.launch", """{"path":"relativo.exe"}""")]
    [InlineData("system.open", """{"target":"boh"}""")]
    public void Bad_parameters_are_rejected(string type, string json) =>
        Assert.NotEmpty(Catalog.Create(() => new(), (_, _) => { }).Validate(new ActionItem { Type = type, Params = (JsonObject)JsonNode.Parse(json)! }));

    [Fact]
    public void Read_only_hardware_report()
    {
        foreach (var m in Displays.All(true))
        {
            var modes = Displays.Modes(m);
            var now = Displays.Read(m);
            output.WriteLine($"{m.Name} {(m.Primary ? "[principale]" : "")} {m.GdiName} {now.ToJsonString()} modalità={modes.Count} scala={Displays.ReadScale(m)} id={m.Id}");
            output.WriteLine("   " + string.Join(", ", modes.GroupBy(x => (x.Width, x.Height)).Select(g => $"{g.Key.Width}x{g.Key.Height}@{g.Max(x => x.Hz)}")));
            Assert.True(Displays.Test(m, now), "la modalità attuale deve essere accettata da CDS_TEST");
        }
        foreach (bool capture in new[] { false, true })
            foreach (var d in CoreAudio.Devices(capture, true)) output.WriteLine($"{(capture ? "IN " : "OUT")} {d.Name} {(d.Default ? "[predefinito]" : "")} vol={CoreAudio.GetVolume(d.Id)} mute={CoreAudio.GetMute(d.Id)}");
        output.WriteLine($"Razer: {RazerMouse.Detect()}  Script ROB RUN attivo={LegacyScript.IsRunning} installato={LegacyScript.IsInstalled}  Runtime {Environment.Version}");
    }
}

/// <summary>
/// Cambia davvero le impostazioni e le ripristina subito. Non gira per default: serve JCFG_HARDWARE con l'elenco
/// dei gruppi da provare, es. "pointer,razer,audio,session,default,display,scale".
/// </summary>
public class HardwareTests(ITestOutputHelper output)
{
    private static bool Enabled(string group) => (Environment.GetEnvironmentVariable("JCFG_HARDWARE") ?? "").Split(',').Contains(group);

    private async Task RoundTrip(IResourceAdapter a, string id, JsonNode value, int holdMs = 300)
    {
        var log = new ActivityLog(null);
        var journal = Path.Combine(Directory.CreateTempSubdirectory("jcfg").FullName, "recovery.json");
        var arbiter = new ResourceArbiter(new ActionRegistry().Add(a), log, journal);
        var before = await a.ReadAsync(id, default);
        Assert.False(a.AreEqual(before, value), "serve un valore diverso da quello attuale");
        try
        {
            await arbiter.ClaimAsync(new(new(a.Kind, id), value), new() { ProfileName = "hw" }, null, default);
            var during = await a.ReadAsync(id, default);
            await Task.Delay(holdMs);
            await arbiter.ReleaseAsync(_ => true);
            var after = await a.ReadAsync(id, default);
            output.WriteLine($"{a.DescribeResource(id)}: {a.Format(before)} → {a.Format(during)} → {a.Format(after)}");
            Assert.True(a.AreEqual(during, value));
            Assert.True(a.AreEqual(after, before));
            Assert.Empty(arbiter.Status);
        }
        finally { await arbiter.RestoreAllAsync(); }
    }

    [Fact]
    public async Task Pointer_speed()
    {
        if (!Enabled("pointer")) return;
        var a = new PointerSpeedAdapter();
        int now = int.Parse((await a.ReadAsync("windows", default)).ToString());
        await RoundTrip(a, "windows", JsonValue.Create(now == 11 ? 10 : 11));
    }

    [Fact]
    public async Task Razer_dpi()
    {
        if (!Enabled("razer")) return;
        var a = new RazerDpiAdapter();
        var now = (JsonObject)await a.ReadAsync("razer", default);
        int dpi = now.Int("x") == 1500 ? 1600 : 1500;
        await RoundTrip(a, "razer", new JsonObject { ["x"] = dpi, ["y"] = dpi });
    }

    [Fact]
    public async Task Audio_devices()
    {
        if (!Enabled("audio")) return;
        foreach (var d in CoreAudio.Devices(false, true).Where(d => d.Default).Concat(CoreAudio.Devices(true, true)).ToList())
        {
            double v = CoreAudio.GetVolume(d.Id);
            try { await RoundTrip(new DeviceVolumeAdapter(), d.Id, JsonValue.Create(Math.Round(v > 0.1 ? v - 0.05 : v + 0.05, 2))); }
            catch (ActionException ex) when (ex.Message.Contains("driver")) { output.WriteLine(ex.Message); Assert.Equal(v, CoreAudio.GetVolume(d.Id)); }
            await RoundTrip(new DeviceMuteAdapter(), d.Id, JsonValue.Create(!CoreAudio.GetMute(d.Id)), 100);
        }
    }

    [Fact]
    public async Task Display_mode()
    {
        if (!Enabled("display")) return;
        var before = Displays.All(true).Select(m => (m.Id, m.Primary, Displays.Read(m).ToJsonString())).ToList();
        foreach (var m in Displays.All(true))
        {
            var now = Displays.Read(m);
            var other = Displays.Modes(m).First(x => x.Width == 1680 && x.Height == 1050 || x.Width == 1600 && x.Height == 900);
            await RoundTrip(new DisplayModeAdapter(), m.Id, new JsonObject { ["w"] = other.Width, ["h"] = other.Height, ["hz"] = other.Hz, ["orientation"] = now.Int("orientation"), ["fixed"] = 1 }, 1500);
        }
        Assert.Equal(before, Displays.All(true).Select(m => (m.Id, m.Primary, Displays.Read(m).ToJsonString())).ToList());
    }

    [Fact]
    public async Task Display_scale()
    {
        if (!Enabled("scale")) return;
        foreach (var m in Displays.All(true))
        {
            var s = Displays.ReadScale(m);
            Assert.NotNull(s);
            await RoundTrip(new DisplayScaleAdapter(), m.Id, JsonValue.Create(s.Available.First(x => x != s.Current)), 1000);
        }
    }

    [Fact]
    public async Task App_session_created_late_and_restored_on_reopen()
    {
        if (!Enabled("session")) return;
        var exe = Path.Combine(AppContext.BaseDirectory, "JCfgTestApp.exe");
        var log = new ActivityLog(null);
        var registry = Catalog.Create(() => new(), (_, _) => { });
        var arbiter = new ResourceArbiter(registry, log, Path.Combine(Directory.CreateTempSubdirectory("jcfg").FullName, "recovery.json"));
        using var monitor = new ProcessMonitor();
        var engine = new AutomationEngine(registry, arbiter, monitor, new WindowsConditions(), log);
        monitor.ProcessesChanged += engine.RequestRefresh;
        monitor.Start(200);
        var p = Rig.Profile("Sessione", exe, 50, new ActionItem { Type = "audio.app", Params = new() { ["volume"] = 35, ["wait"] = 15 } });
        await engine.StartAsync([p], false);
        try
        {
            using (var first = System.Diagnostics.Process.Start(exe, "--audio-after 2500"))
            {
                await Until(() => CoreAudio.GetSession(exe) is { Volume: < 0.36 and > 0.34 }, 12);
                output.WriteLine("Sessione tardiva: volume app portato al 35%");
                first.Kill();
            }
            await Until(() => arbiter.Status.Count == 0 || arbiter.Status[0].PendingRestore, 5);
            output.WriteLine("Dopo la chiusura: " + (arbiter.Status.Count == 0 ? "ripristinato subito" : "in attesa che l'app riapra"));
            p.Enabled = false;
            await engine.UpdateProfilesAsync([p]);
            using var second = System.Diagnostics.Process.Start(exe, "--audio-after 0");
            await Until(() => CoreAudio.GetSession(exe) is not null, 10);
            await arbiter.RetryPendingAsync();
            output.WriteLine($"Riaperta: {CoreAudio.GetSession(exe)}");
            Assert.Equal(1, CoreAudio.GetSession(exe)!.Value.Volume);
            Assert.Empty(arbiter.Status);
        }
        finally
        {
            foreach (var x in System.Diagnostics.Process.GetProcessesByName("JCfgTestApp")) x.Kill();
            foreach (var l in log.Snapshot()) output.WriteLine($"  {l.Level} {l.Source}: {l.Message}");
        }

        static async Task Until(Func<bool> f, int seconds)
        {
            for (int i = 0; i < seconds * 10 && !f(); i++) await Task.Delay(100);
            Assert.True(f());
        }
    }

    [Fact]
    public async Task Default_device()
    {
        if (!Enabled("default")) return;
        var a = new DefaultDeviceAdapter();
        var now = (JsonObject)await a.ReadAsync("render", default);
        var other = CoreAudio.Devices(false, true).First(d => d.Id != now.Str("0"));
        var want = now.Copy();
        want["0"] = other.Id;
        want["1"] = other.Id;
        await RoundTrip(a, "render", want);
    }
}
