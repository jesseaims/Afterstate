using System.Net;
using System.Security.Cryptography;
using System.Text;
using Afterstate.Core;
using Xunit;

namespace Afterstate.Tests;

[Collection("Lingua")]
public sealed class UpdateTests : IDisposable
{
    private const string Server = "http://prova";
    private readonly string _folder = Directory.CreateTempSubdirectory("jcfg-upd").FullName;
    private readonly ECDsa _key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
    private readonly byte[] _exe = RandomNumberGenerator.GetBytes(300_000);
    private readonly Dictionary<string, byte[]> _pages = [];
    private bool _offline;

    public UpdateTests() => L.Language = L.Italian;
    public void Dispose() { _key.Dispose(); Directory.Delete(_folder, true); }

    private sealed class Handler(UpdateTests t) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage r, CancellationToken ct) => t._offline ? throw new HttpRequestException()
            : Task.FromResult(t._pages.TryGetValue(r.RequestUri!.ToString(), out var b) ? new HttpResponseMessage { Content = new ByteArrayContent(b) } : new(HttpStatusCode.NotFound));
    }

    private UpdateClient Client(string current = "1.3.0.0") => new(new(current), UpdateManifest.PublicText(_key), Server, new Handler(this));
    private UpdateManifest Manifest(string version) => new(new(version), _exe.Length, Convert.ToHexStringLower(SHA256.HashData(_exe)));

    private void Publish(string tag, string signature, string body = "")
    {
        _pages[Server + "/latest"] = Encoding.UTF8.GetBytes(new System.Text.Json.Nodes.JsonObject { ["tag_name"] = tag, ["body"] = body }.ToJsonString());
        _pages[$"{Server}/download/{tag}/Afterstate.exe.sig"] = Encoding.UTF8.GetBytes(signature);
        _pages[$"{Server}/download/{tag}/Afterstate.exe"] = _exe;
    }

    [Theory]
    [InlineData("1.3.1", true)]
    [InlineData("1.10.0", true)]
    [InlineData("1.3.0", false)]
    [InlineData("1.2.9", false)]
    public async Task Only_a_newer_version_is_offered(string version, bool offered)
    {
        Publish("v" + version, Manifest(version).Sign(_key));
        using var c = Client();
        Assert.Equal(offered, await c.CheckAsync() is not null);
    }

    [Fact]
    public async Task No_release_is_not_an_error_but_no_network_is()
    {
        using var c = Client();
        Assert.Null(await c.CheckAsync());
        _offline = true;
        await Assert.ThrowsAsync<UpdateException>(() => c.CheckAsync());
    }

    [Fact]
    public async Task Unsigned_tampered_or_replayed_releases_are_refused()
    {
        using var other = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var good = Manifest("1.4.0").Sign(_key);
        using var c = Client();
        foreach (var bad in new[]
        {
            Manifest("1.4.0").Sign(other),                                  // chiave di un altro
            good.Replace("size: 300000", "size: 300001"),                   // contenuto cambiato dopo la firma
            Manifest("1.3.5").Sign(_key),                                   // firma vera, ma di un'altra versione
            good.Replace("\n", "\r\n"), "extra\n" + good, good + "extra\n", "", "signature: AAAA",
        })
        {
            Publish("v1.4.0", bad);
            await Assert.ThrowsAsync<UpdateException>(() => c.CheckAsync());
        }
        Publish("v1.4.0", good);
        Assert.NotNull(await c.CheckAsync());
        _pages.Remove(Server + "/download/v1.4.0/Afterstate.exe.sig");
        await Assert.ThrowsAsync<UpdateException>(() => c.CheckAsync());
    }

    [Fact]
    public void JConfigs_up_to_1_4_1_gets_its_own_signature_format()
    {
        // Il testo che verificano JConfigs 1.3.0–1.4.1: deve restare identico, carattere per carattere.
        var legacy = new UpdateManifest(new(1, 5, 0), 300000, new string('a', 64), Legacy: true).Sign(_key);
        Assert.StartsWith($"JConfigs update v1\nversion: 1.5.0\nfile: JConfigs.exe\nsize: 300000\nsha256: {new string('a', 64)}\nsignature: ", legacy);
        Assert.NotNull(UpdateManifest.Verify(legacy, _key, legacy: true));
        // I due formati non si scambiano: Afterstate non accetta la firma pensata per JConfigs.exe, né il contrario.
        Assert.Null(UpdateManifest.Verify(legacy, _key));
        Assert.Null(UpdateManifest.Verify(Manifest("1.5.0").Sign(_key), _key, legacy: true));
    }

    [Fact]
    public async Task The_legacy_files_are_never_downloaded()
    {
        Publish("v1.5.0", Manifest("1.5.0").Sign(_key));
        using var c = Client();
        var update = (await c.CheckAsync())!;
        Assert.EndsWith("/download/v1.5.0/Afterstate.exe", update.Url);
        _pages.Remove(Server + "/download/v1.5.0/Afterstate.exe.sig");
        _pages[Server + "/download/v1.5.0/JConfigs.exe.sig"] = Encoding.UTF8.GetBytes(Manifest("1.5.0").Sign(_key));
        await Assert.ThrowsAsync<UpdateException>(() => c.CheckAsync());
    }

    [Theory]
    [InlineData("v1.4.0-beta")]
    [InlineData("../../altro")]
    [InlineData("")]
    public async Task Strange_tags_are_never_followed(string tag)
    {
        Publish(tag, Manifest("1.4.0").Sign(_key));
        using var c = Client();
        await Assert.ThrowsAsync<UpdateException>(() => c.CheckAsync());
    }

    [Fact]
    public async Task Short_notes_come_in_both_languages_and_may_be_missing()
    {
        using var c = Client();
        Publish("v1.4.0", Manifest("1.4.0").Sign(_key), "Testo\n\n```samware\n{\n  \"it\": \"Novità {utile}\",\n  \"en\": \"News\"\n}\n```\n");
        var notes = (await c.CheckAsync())!.Notes;
        Assert.Equal(("Novità {utile}", "News"), (notes["it"], notes["en"]));
        foreach (var body in new[] { "", "```samware\n{ rotto }\n```", "```samware\n{\"it\": 5}\n```" })
        {
            Publish("v1.4.0", Manifest("1.4.0").Sign(_key), body);
            Assert.Empty((await c.CheckAsync())!.Notes);
        }
    }

    [Fact]
    public async Task Only_the_signed_file_survives_the_download()
    {
        var path = Path.Combine(_folder, "Afterstate.exe.new");
        Publish("v1.4.0", Manifest("1.4.0").Sign(_key));
        using var c = Client();
        var update = (await c.CheckAsync())!;
        await c.DownloadAsync(update, path, null, default);
        Assert.Equal(_exe, File.ReadAllBytes(path));

        var changed = (byte[])_exe.Clone();
        changed[1000] ^= 1;
        foreach (var bad in new[] { changed, _exe[..^1], [.. _exe, 0], [] })
        {
            _pages[update.Url] = bad;
            await Assert.ThrowsAsync<UpdateException>(() => c.DownloadAsync(update, path, null, default));
            Assert.False(File.Exists(path));
        }
        _pages[update.Url] = _exe;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.DownloadAsync(update, path, null, new(canceled: true)));
        Assert.False(File.Exists(path));
    }

    [Fact]
    public void Swap_replaces_the_exe_or_leaves_it_as_it_was()
    {
        var exe = Path.Combine(_folder, "Afterstate.exe");
        File.WriteAllText(exe, "vecchio");
        Assert.ThrowsAny<IOException>(() => UpdateFiles.Swap(exe)); // manca il file nuovo
        Assert.Equal("vecchio", File.ReadAllText(exe));

        File.WriteAllText(UpdateFiles.New(exe), "nuovo");
        UpdateFiles.Swap(exe);
        Assert.Equal(("nuovo", "vecchio"), (File.ReadAllText(exe), File.ReadAllText(UpdateFiles.Old(exe))));
        UpdateFiles.Undo(exe);
        Assert.Equal("vecchio", File.ReadAllText(exe));

        File.WriteAllText(UpdateFiles.New(exe), "nuovo");
        UpdateFiles.Swap(exe);
        UpdateFiles.Clean(exe);
        Assert.Equal([exe], Directory.GetFiles(_folder));
    }
}
