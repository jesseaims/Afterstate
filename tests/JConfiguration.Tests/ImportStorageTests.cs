using JConfiguration.Core;
using Xunit;
using static JConfiguration.Tests.Rig;

namespace JConfiguration.Tests;

public class ImportStorageTests : IDisposable
{
    private readonly Rig _r = new();
    private ProfileExchange Exchange => new(_r.Registry);
    public void Dispose() => _r.Dispose();

    private static string Wrap(string profiles) => $$"""{"format":"jconfiguration-profiles","version":1,"profiles":[{{profiles}}]}""";

    [Fact]
    public void Round_trip_keeps_content_but_never_trust()
    {
        var p = Profile("Origine", @"C:\a.exe", 70, Set("volume", "spk", "20", RestoreMode.Explicit, "45"), Cmd("x"));
        p.OnStart[0].Conditions.Add(new() { Type = ConditionType.AudioDeviceAvailable, Target = "spk" });
        var q = Assert.Single(Exchange.Import(ProfileExchange.Export([p])).Profiles);
        Assert.Equal((p.Name, 70, 2), (q.Name, q.Priority, q.OnStart.Count));
        Assert.Equal("45", q.OnStart[0].RestoreParams!.Str("value"));
        Assert.Single(q.OnStart[0].Conditions);
        Assert.NotEqual(p.Id, q.Id);
        Assert.False(q.Enabled);
        Assert.True(q.NeedsReview); // contiene un comando
    }

    [Fact]
    public void Settings_only_profile_is_disabled_but_needs_no_review()
    {
        var q = Exchange.Import(ProfileExchange.Export([Profile("A", @"C:\a.exe", 1, Set("volume", "spk", "1"))])).Profiles[0];
        Assert.False(q.Enabled);
        Assert.False(q.NeedsReview);
    }

    [Fact]
    public void File_cannot_declare_itself_reviewed()
    {
        var q = Exchange.Import(Wrap("""{"name":"Furbo","enabled":true,"needsReview":false,"matchers":[{"kind":"name","value":"a"}],"onFocus":[{"type":"cmd","params":{"name":"x"}}]}""")).Profiles[0];
        Assert.False(q.Enabled);
        Assert.True(q.NeedsReview);
    }

    [Theory]
    [InlineData("non json")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("""{"format":"altro","version":1,"profiles":[{}]}""")]
    [InlineData("""{"format":"jconfiguration-profiles","version":99,"profiles":[{}]}""")]
    [InlineData("""{"format":"jconfiguration-profiles","version":1,"profiles":[]}""")]
    [InlineData("""{"format":"jconfiguration-profiles","version":1,"profiles":[{"onStart":[{"type":"ignoto"}]}]}""")]
    [InlineData("""{"format":"jconfiguration-profiles","version":1,"profiles":[{"matchers":[{"kind":"boh"}]}]}""")]
    public void Invalid_files_are_rejected_with_a_readable_error(string json) =>
        Assert.NotEmpty(Assert.Throws<ImportException>(() => Exchange.Import(json)).Message);

    [Fact]
    public void Nulls_and_extreme_numbers_are_normalised()
    {
        var q = Exchange.Import(Wrap("""{"name":null,"priority":9999,"exitGraceMs":-5,"matchers":null,"onStart":[null,{"type":"volume","params":null,"conditions":null}],"onExit":null}""")).Profiles[0];
        Assert.Equal((100, 0, 1), (q.Priority, q.ExitGraceMs, q.OnStart.Count));
        Assert.NotEmpty(q.Name);
        Assert.NotEmpty(_r.Registry.Validate(q));
    }

    [Fact]
    public void Invalid_parameters_are_reported_as_warnings() =>
        Assert.NotEmpty(Exchange.Import(Wrap("""{"name":"A","matchers":[{"kind":"fullPath","value":"relativo.exe"}],"onStart":[{"type":"volume","params":{"id":"spk"}}]}""")).Warnings);

    [Fact]
    public void Corrupt_profiles_fall_back_to_backup()
    {
        var store = new DataStore(_r.Folder);
        store.SaveProfiles([new Profile { Name = "Primo" }]);
        store.SaveProfiles([new Profile { Name = "Secondo" }]);
        File.WriteAllText(store.ProfilesPath, "{\"profiles\": [");
        var warnings = new List<string>();
        Assert.Equal("Primo", Assert.Single(store.LoadProfiles(warnings.Add)!).Name);
        Assert.NotEmpty(warnings);
    }

    [Fact]
    public void Log_is_bounded_on_disk_and_in_memory()
    {
        var path = Path.Combine(_r.Folder, "x.log");
        var log = new ActivityLog(path, maxBytes: 5000, memoryEntries: 20);
        for (int i = 0; i < 500; i++) log.Info("t", $"riga {i}");
        Assert.Equal(20, log.Snapshot().Count);
        Assert.True(new FileInfo(path).Length < 5200 && new FileInfo(path + ".1").Length < 5200);
        Assert.Equal(2, Directory.GetFiles(_r.Folder, "x.log*").Length);
    }

    [Fact]
    public void Duplicate_gets_new_ids_and_starts_disabled()
    {
        var p = Profile("A", @"C:\a.exe", 1, Cmd("x"));
        var d = ProfileExchange.Duplicate(p, "A (copia)");
        Assert.False(d.Enabled);
        Assert.NotEqual(p.Id, d.Id);
        Assert.NotEqual(p.OnStart[0].Id, d.OnStart[0].Id);
    }
}
