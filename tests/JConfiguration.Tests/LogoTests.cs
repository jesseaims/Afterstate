using JConfiguration.Core;
using JConfiguration.Windows;
using Xunit;
using static JConfiguration.Tests.Rig;

namespace JConfiguration.Tests;

public class LogoTests : IDisposable
{
    private readonly Rig _r = new();
    private readonly string _exe = Environment.ProcessPath!;
    public void Dispose() => _r.Dispose();

    private static Profile Named(string name, MatchScope scope = MatchScope.ProcessOnly, string child = "") =>
        new() { Name = "App", Enabled = true, Matchers = [new() { Kind = MatchKind.Name, Value = name, Scope = scope, ChildName = child }] };

    private static string Png(int width, int height)
    {
        byte[] b = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A, 0, 0, 0, 13, .. "IHDR"u8, 0, 0, (byte)(width >> 8), (byte)width, 0, 0, (byte)(height >> 8), (byte)height, 8, 6, 0, 0, 0, 0, 0, 0, 0];
        return Convert.ToBase64String(b);
    }

    [Fact]
    public async Task Detecting_an_app_by_name_reports_its_path()
    {
        var found = new List<(Guid, string)>();
        _r.Engine.AppFound += (id, path) => { lock (found) found.Add((id, path)); };
        var p = Named("Game.exe");
        await _r.Engine.StartAsync([p], paused: false);
        _r.Processes.Start(@"D:\Games\Game.exe");
        await _r.Settle();
        Assert.Equal([(p.Id, @"D:\Games\Game.exe")], found);
    }

    [Fact]
    public async Task A_game_opened_by_a_launcher_uses_the_launcher()
    {
        string? found = null;
        _r.Engine.AppFound += (_, path) => found = path;
        await _r.Engine.StartAsync([Named("Launcher.exe", MatchScope.ChildrenOnly, "javaw.exe")], paused: false);
        var launcher = _r.Processes.Start(@"C:\L\Launcher.exe");
        _r.Processes.Start(@"C:\Java\javaw.exe", launcher.Pid);
        await _r.Settle();
        Assert.Equal(@"C:\L\Launcher.exe", found);
    }

    [Fact]
    public void A_remembered_path_is_dropped_when_the_profile_points_to_another_app()
    {
        var p = Named(Path.GetFileName(_exe));
        p.IconPath = _exe;
        Assert.Equal(_exe, ProfileLogo.Executable(p));
        p.Matchers[0].Value = "Other.exe";
        Assert.Null(ProfileLogo.Executable(p));
    }

    [Fact]
    public void Network_paths_are_never_read() =>
        Assert.Null(ProfileLogo.Executable(new() { Matchers = [new() { Value = @"\\localhost\c$\Windows\notepad.exe" }] }));

    [Fact]
    public void Locator_finds_a_running_program_and_skips_missing_files()
    {
        Assert.Equal(_exe, ExeLocator.Find([Path.GetFileName(_exe)], ExeLocator.KnownPaths()), ignoreCase: true);
        Assert.Equal(_exe, ExeLocator.Find(["gone", Path.GetFileName(_exe)], [@"C:\nope\gone.exe", _exe]));
        Assert.Null(ExeLocator.Find(["gone.exe"], [@"C:\nope\gone.exe"]));
    }

    [Fact]
    public void Only_small_png_logos_are_accepted()
    {
        Assert.True(ProfileLogo.IsValid(Png(128, 64)));
        Assert.False(ProfileLogo.IsValid(Png(4096, 64)));
        Assert.False(ProfileLogo.IsValid(Png(0, 64)));
        Assert.False(ProfileLogo.IsValid("non base64"));
        Assert.False(ProfileLogo.IsValid(Convert.ToBase64String(new byte[200])));
        Assert.False(ProfileLogo.IsValid(new string('A', 200_000)));
        Assert.False(ProfileLogo.IsValid(null));
    }

    [Fact]
    public void Export_and_import_keep_a_valid_logo_and_drop_a_bad_one()
    {
        Profile Trip(string logo)
        {
            var p = Named("a.exe");
            p.Logo = logo;
            return new ProfileExchange(_r.Registry).Import(ProfileExchange.Export([p])).Profiles.Single();
        }
        Assert.Equal(Png(64, 64), Trip(Png(64, 64)).Logo);
        Assert.Equal("", Trip(Png(9000, 9000)).Logo);
    }
}
