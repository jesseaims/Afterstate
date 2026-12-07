using JConfiguration.Core;
using Xunit;

namespace JConfiguration.Tests;

public class MatchingTests
{
    private const string Launcher = @"C:\Games\Launcher.exe", Java = @"C:\Games\rt\bin\javaw.exe";
    private readonly FakeProcesses _p = new();
    private readonly ProcessTracker _t = new();

    private string? Match(ProcessMatcher m, ProcessInfo p)
    {
        _t.Update(_p.Snapshot());
        return ProcessTracker.Match(new Profile { Matchers = [m] }, _t.Find(p.Pid)!);
    }

    [Fact]
    public void FullPath_ignores_case_and_other_folders()
    {
        var good = _p.Start(@"C:\Games\ROB RUN.exe");
        var other = _p.Start(@"D:\Copia\ROB RUN.exe");
        var m = new ProcessMatcher { Value = @"c:\games\rob run.exe" };
        Assert.Contains("percorso completo", Match(m, good));
        Assert.Null(Match(m, other));
    }

    [Theory]
    [InlineData("ROB RUN")]
    [InlineData("rob run.exe")]
    public void Name_matches_anywhere_with_or_without_extension(string name)
    {
        var p = _p.Start(@"E:\Nuova cartella\ROB RUN.exe");
        Assert.Contains("per nome", Match(new() { Kind = MatchKind.Name, Value = name }, p));
        Assert.Null(Match(new() { Kind = MatchKind.Name, Value = "ROB" }, p));
    }

    [Fact]
    public void Unreadable_path_falls_back_to_file_name()
    {
        var p = _p.Start(@"C:\Games\Protetto.exe", hidePath: true);
        Assert.Contains("percorso non leggibile", Match(new() { Value = @"C:\Games\Protetto.exe" }, p));
    }

    [Fact]
    public void Launcher_is_distinct_from_child_game()
    {
        var l = _p.Start(Launcher);
        var game = _p.Start(Java, l.Pid);
        var unrelated = _p.Start(Java);
        var m = new ProcessMatcher { Value = Launcher, Scope = MatchScope.ChildrenOnly, ChildName = "javaw.exe" };
        Assert.Null(Match(m, l));
        Assert.Contains("avviato da Launcher.exe", Match(m, game));
        Assert.Null(Match(m, unrelated));
    }

    [Fact]
    public void Child_is_still_recognised_after_launcher_exits()
    {
        var l = _p.Start(Launcher);
        _t.Update(_p.Snapshot());
        var helper = _p.Start(@"C:\Games\helper.exe", l.Pid);
        _t.Update(_p.Snapshot());
        _p.Kill(l);
        _t.Update(_p.Snapshot());
        var game = _p.Start(Java, helper.Pid);
        _p.Kill(helper);
        Assert.NotNull(Match(new() { Value = Launcher, Scope = MatchScope.ChildrenOnly, ChildName = "javaw" }, game));
    }

    [Fact]
    public void Reused_parent_pid_is_not_a_parent()
    {
        var child = new ProcessInfo(50, 10, 40, "javaw.exe", Java);
        var youngerLauncher = new ProcessInfo(40, 20, 0, "Launcher.exe", Launcher);
        _t.Update([child, youngerLauncher]);
        Assert.Null(ProcessTracker.Match(new Profile { Matchers = [new() { Value = Launcher, Scope = MatchScope.ChildrenOnly }] }, _t.Find(50)!));
    }

    [Fact]
    public void Reused_pid_counts_as_a_different_process()
    {
        _t.Update([new(50, 10, 0, "a.exe", null)]);
        var (added, removed) = _t.Update([new(50, 30, 0, "a.exe", null)]);
        Assert.Single(added);
        Assert.Single(removed);
    }
}
