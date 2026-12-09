using System.Globalization;
using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;

namespace Afterstate.Core;

/// <summary>Aggiornamento non possibile. Il messaggio è già nella lingua dell'utente.</summary>
public sealed class UpdateException(string message) : Exception(message);

/// <summary>
/// Accompagna l'exe di ogni release (Afterstate.exe.sig): versione, dimensione e SHA-256, firmati con ECDSA P-256.
/// La chiave privata sta solo sul PC da cui si pubblica, quindi nemmeno chi controllasse la pagina delle release
/// potrebbe far installare un exe diverso.
/// </summary>
/// <param name="Legacy">
/// Il formato di JConfigs, il nome dell'app fino alla 1.4.1: quelle versioni scaricano solo JConfigs.exe e la sua firma.
/// Ogni release li allega accanto ad Afterstate.exe, così anche chi non ha ancora aggiornato passa ad Afterstate.
/// </param>
public sealed record UpdateManifest(Version Version, long Size, string Sha256, bool Legacy = false)
{
    public const string FileName = "Afterstate.exe", SignatureName = FileName + ".sig";
    public const string LegacyFileName = "JConfigs.exe", LegacySignatureName = LegacyFileName + ".sig";
    private const string Mark = "signature: ";
    private const long MaxSize = 1L << 30;

    private static string HeaderOf(bool legacy) => legacy ? "JConfigs update v1" : "Afterstate update v1";
    private static string FileOf(bool legacy) => legacy ? LegacyFileName : FileName;
    private string Body => $"{HeaderOf(Legacy)}\nversion: {Version}\nfile: {FileOf(Legacy)}\nsize: {Size}\nsha256: {Sha256}\n";

    public string Sign(ECDsa key) => Body + Mark + Convert.ToBase64String(key.SignData(Encoding.UTF8.GetBytes(Body), HashAlgorithmName.SHA256)) + "\n";

    /// <summary>Nullo se la firma non è valida o il testo non è esattamente quello previsto. L'app accetta solo il formato attuale.</summary>
    public static UpdateManifest? Verify(string text, ECDsa key, bool legacy = false)
    {
        var m = Regex.Match(text, $@"\A{HeaderOf(legacy)}\nversion: (?<v>[0-9.]+)\nfile: {Regex.Escape(FileOf(legacy))}\nsize: (?<s>[0-9]{{1,10}})\nsha256: (?<h>[0-9a-f]{{64}})\n{Mark}(?<sig>[A-Za-z0-9+/=]+)\n?\z", RegexOptions.CultureInvariant);
        if (!m.Success || ParseVersion(m.Groups["v"].Value) is not { } version) return null;
        var manifest = new UpdateManifest(version, long.Parse(m.Groups["s"].Value, CultureInfo.InvariantCulture), m.Groups["h"].Value, legacy);
        if (manifest.Size is 0 or > MaxSize) return null;
        try { return key.VerifyData(Encoding.UTF8.GetBytes(manifest.Body), Convert.FromBase64String(m.Groups["sig"].Value), HashAlgorithmName.SHA256) ? manifest : null; }
        catch (Exception ex) when (ex is FormatException or CryptographicException) { return null; }
    }

    /// <summary>Solo «1.2.3», con o senza «v» davanti: le versioni di prova non contano.</summary>
    public static Version? ParseVersion(string? text) =>
        Regex.Match(text ?? "", @"\Av?([0-9]{1,5})\.([0-9]{1,5})\.([0-9]{1,5})\z") is { Success: true } m
            ? new(int.Parse(m.Groups[1].Value), int.Parse(m.Groups[2].Value), int.Parse(m.Groups[3].Value)) : null;

    public static ECDsa PublicKey(string base64) => ECDsa.Create(new ECParameters
    {
        Curve = ECCurve.NamedCurves.nistP256,
        Q = Convert.FromBase64String(base64.Trim()) is { Length: 64 } q ? new() { X = q[..32], Y = q[32..] } : throw new CryptographicException(),
    });

    public static string PublicText(ECDsa key) => key.ExportParameters(false).Q is var q ? Convert.ToBase64String([.. q.X!, .. q.Y!]) : "";
}

/// <param name="Notes">Novità in breve per lingua, prese dalle note della release. Solo da mostrare: non sono firmate.</param>
public sealed record Update(UpdateManifest Manifest, string Url, IReadOnlyDictionary<string, string> Notes);

/// <summary>Cerca e scarica gli aggiornamenti dalle release pubbliche. Non invia nulla sull'utente o sui profili.</summary>
public sealed class UpdateClient : IDisposable
{
    public const string Page = "https://github.com/jesseaims/Afterstate/releases/latest";
    private const string Api = "https://api.github.com/repos/jesseaims/Afterstate/releases/latest", Files = "https://github.com/jesseaims/Afterstate/releases/download";
    private static readonly TimeSpan Patience = TimeSpan.FromSeconds(30);
    private readonly HttpClient _http;
    private readonly Version _current;
    private readonly string _key, _api, _files;

    /// <param name="server">Solo per le prove: indirizzo che sostituisce GitHub.</param>
    public UpdateClient(Version current, string publicKey, string? server = null, HttpMessageHandler? handler = null)
    {
        (_current, _key) = (new(current.Major, current.Minor, current.Build), publicKey);
        (_api, _files) = string.IsNullOrEmpty(server) ? (Api, Files) : (server + "/latest", server + "/download");
        _http = new(handler ?? new SocketsHttpHandler { ConnectTimeout = TimeSpan.FromSeconds(15) }) { Timeout = Timeout.InfiniteTimeSpan };
        _http.DefaultRequestHeaders.UserAgent.ParseAdd("Afterstate-Updater");
    }

    public void Dispose() => _http.Dispose();

    /// <summary>L'ultima release, se è più nuova e firmata. Nullo se questa è già l'ultima.</summary>
    public async Task<Update?> CheckAsync(CancellationToken ct = default)
    {
        JsonNode? release;
        // 404: nessuna release pubblicata.
        if (await TextAsync(_api, 1 << 20, ct).ConfigureAwait(false) is not { } json) return null;
        try { release = JsonNode.Parse(json); }
        catch (JsonException) { throw Unreachable(); }
        if (release is not JsonObject o || Str(o["tag_name"]) is not { } tag || UpdateManifest.ParseVersion(tag) is not { } version) throw Unreachable();
        if (version <= _current) return null;

        // L'indirizzo si costruisce qui: quelli nella risposta non vengono seguiti.
        var text = await TextAsync($"{_files}/{tag}/{UpdateManifest.SignatureName}", 4096, ct).ConfigureAwait(false)
            ?? throw new UpdateException(L.F($"La versione {version} non ha la firma per l'aggiornamento automatico."));
        using var key = UpdateManifest.PublicKey(_key);
        // La versione firmata deve essere quella annunciata, altrimenti si potrebbe riproporre un vecchio exe come nuovo.
        if (UpdateManifest.Verify(text, key) is not { } manifest || manifest.Version != version) throw new UpdateException(L.T("La firma dell'aggiornamento non è valida. Non è stato installato nulla."));
        return new(manifest, $"{_files}/{tag}/{UpdateManifest.FileName}", Notes(Str(o["body"])));
    }

    /// <summary>Scarica in <paramref name="path"/>. Se il contenuto non è quello firmato, o se si annulla, non resta alcun file.</summary>
    public async Task DownloadAsync(Update update, string path, IProgress<long>? progress, CancellationToken ct)
    {
        var (size, created) = (update.Manifest.Size, false);
        try
        {
            using var stall = CancellationTokenSource.CreateLinkedTokenSource(ct);
            stall.CancelAfter(Patience);
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long received = 0;
            // Prima il file: se la cartella non è scrivibile lo si scopre senza scaricare nulla.
            await using (var file = new FileStream(path, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                created = true;
                using var response = await _http.GetAsync(update.Url, HttpCompletionOption.ResponseHeadersRead, stall.Token).ConfigureAwait(false);
                response.EnsureSuccessStatusCode();
                await using var source = await response.Content.ReadAsStreamAsync(stall.Token).ConfigureAwait(false);
                var buffer = new byte[128 * 1024];
                while (true)
                {
                    int n;
                    try { n = await source.ReadAsync(buffer, stall.Token).ConfigureAwait(false); }
                    catch (IOException) { throw Interrupted(); }
                    if (n == 0) break;
                    stall.CancelAfter(Patience); // conta il tempo senza ricevere nulla, non la durata totale
                    if ((received += n) > size) throw Different();
                    hash.AppendData(buffer, 0, n);
                    await file.WriteAsync(buffer.AsMemory(0, n), ct).ConfigureAwait(false);
                    progress?.Report(received);
                }
                file.Flush(flushToDisk: true);
            }
            if (received < size) throw Interrupted();
            if (Convert.ToHexStringLower(hash.GetHashAndReset()) != update.Manifest.Sha256) throw Different();
        }
        catch (Exception ex)
        {
            if (created) try { File.Delete(path); } catch (Exception x) when (x is IOException or UnauthorizedAccessException) { }
            if (ex is HttpRequestException || ex is OperationCanceledException && !ct.IsCancellationRequested) throw Interrupted();
            throw;
        }

        static UpdateException Interrupted() => new(L.T("Il download si è interrotto. Controlla la connessione e riprova."));
        static UpdateException Different() => new(L.T("Il file scaricato non corrisponde alla firma ed è stato eliminato."));
    }

    private static UpdateException Unreachable() => new(L.T("Non riesco a contattare GitHub per cercare aggiornamenti. Controlla la connessione e riprova più tardi."));

    private async Task<string?> TextAsync(string url, int max, CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(Patience);
        try
        {
            using var r = await _http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, limit.Token).ConfigureAwait(false);
            if (r.StatusCode == HttpStatusCode.NotFound) return null;
            r.EnsureSuccessStatusCode();
            await r.Content.LoadIntoBufferAsync(max, limit.Token).ConfigureAwait(false);
            return await r.Content.ReadAsStringAsync(limit.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException || ex is OperationCanceledException && !ct.IsCancellationRequested) { throw Unreachable(); }
    }

    private static string? Str(JsonNode? n) => n is JsonValue v && v.TryGetValue(out string? s) ? s : null;

    /// <summary>Le note delle release finiscono con un blocco «samware»: un testo breve per lingua.</summary>
    private static Dictionary<string, string> Notes(string? body)
    {
        var notes = new Dictionary<string, string>();
        try
        {
            if (Regex.Match(body ?? "", @"```samware\s*(\{.*?\})\s*```", RegexOptions.Singleline) is { Success: true } m && JsonNode.Parse(m.Groups[1].Value) is JsonObject o)
                foreach (var l in new[] { L.Italian, L.English })
                    if (Str(o[l]) is { Length: > 0 } s) notes[l] = new string([.. s.Where(c => !char.IsControl(c)).Take(600)]);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException) { }
        return notes;
    }
}

/// <summary>Sostituzione dell'exe. Windows non lascia sovrascrivere un programma aperto, ma lascia rinominarlo.</summary>
public static class UpdateFiles
{
    public static string New(string exe) => exe + ".new";
    public static string Old(string exe) => exe + ".old";

    /// <summary>Mette la nuova versione al posto di quella in uso, che resta accanto. Se non riesce, tutto torna come prima.</summary>
    public static void Swap(string exe)
    {
        File.Move(exe, Old(exe), overwrite: true);
        try { File.Move(New(exe), exe); }
        catch { File.Move(Old(exe), exe); throw; }
    }

    public static void Undo(string exe) => File.Move(Old(exe), exe, overwrite: true);

    /// <summary>Elimina ciò che resta di un aggiornamento riuscito o interrotto.</summary>
    public static void Clean(string exe)
    {
        if (!File.Exists(exe)) return;
        foreach (var f in new[] { New(exe), Old(exe) })
            try { File.Delete(f); } catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { }
    }
}
