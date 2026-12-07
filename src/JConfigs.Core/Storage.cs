using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace JConfigs.Core;

public static class Json
{
    public static readonly JsonSerializerOptions Options = Create(true);
    public static readonly JsonSerializerOptions Compact = Create(false);

    private static JsonSerializerOptions Create(bool indented) => new()
    {
        WriteIndented = indented,
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
        Converters = { new JsonStringEnumConverter(JsonNamingPolicy.CamelCase, allowIntegerValues: false) },
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true,
        MaxDepth = 32,
    };

    public static T Clone<T>(T value) => JsonSerializer.Deserialize<T>(JsonSerializer.Serialize(value, Compact), Compact)!;
}

/// <summary>Scritture atomiche: file temporaneo, flush su disco, sostituzione. Conserva una copia .bak.</summary>
public static class AtomicFile
{
    public static void Write(string path, string content, bool backup = true)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        var tmp = path + ".tmp";
        using (var fs = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            fs.Write(Encoding.UTF8.GetBytes(content));
            fs.Flush(flushToDisk: true);
        }
        for (int attempt = 0; ; attempt++)
        {
            try
            {
                if (backup && File.Exists(path)) File.Replace(tmp, path, path + ".bak", ignoreMetadataErrors: true);
                else File.Move(tmp, path, overwrite: true);
                return;
            }
            // Antivirus e indicizzazione possono tenere aperto il file per qualche istante.
            catch (Exception ex) when (attempt < 5 && ex is IOException or UnauthorizedAccessException) { Thread.Sleep(20 * (attempt + 1)); }
        }
    }

    /// <summary>Legge il file; se è danneggiato lo mette da parte e prova la copia .bak.</summary>
    public static T? Read<T>(string path, Action<string>? warn = null, bool backup = true) where T : class
    {
        foreach (var candidate in backup ? new[] { path, path + ".bak" } : [path])
        {
            if (!File.Exists(candidate)) continue;
            try
            {
                if (JsonSerializer.Deserialize<T>(File.ReadAllText(candidate), Json.Options) is not { } value) continue;
                if (candidate != path) warn?.Invoke($"Recuperata la copia di riserva di {Path.GetFileName(path)}");
                return value;
            }
            catch (JsonException)
            {
                warn?.Invoke($"{Path.GetFileName(candidate)} è danneggiato e viene ignorato");
                try { File.Copy(candidate, path + ".corrotto", overwrite: true); } catch (IOException) { }
            }
        }
        return null;
    }
}

public sealed class DataStore(string folder)
{
    public string Folder { get; } = folder;
    public string ProfilesPath => Path.Combine(Folder, "profiles.json");
    public string SettingsPath => Path.Combine(Folder, "settings.json");
    public string JournalPath => Path.Combine(Folder, "recovery.json");
    public string LogPath => Path.Combine(Folder, "activity.log");

    private sealed class ProfilesFile
    {
        public int Version { get; set; } = 1;
        public List<Profile> Profiles { get; set; } = [];
    }

    public List<Profile>? LoadProfiles(Action<string>? warn = null)
    {
        var list = AtomicFile.Read<ProfilesFile>(ProfilesPath, warn)?.Profiles;
        if (list is null) return null;
        list.RemoveAll(p => p is null);
        list.ForEach(ProfileExchange.Normalize);
        return list;
    }

    public void SaveProfiles(IEnumerable<Profile> profiles) =>
        AtomicFile.Write(ProfilesPath, JsonSerializer.Serialize(new ProfilesFile { Profiles = [.. profiles] }, Json.Options));

    public AppSettings LoadSettings(Action<string>? warn = null)
    {
        var s = AtomicFile.Read<AppSettings>(SettingsPath, warn) ?? new();
        s.PollIntervalMs = Math.Clamp(s.PollIntervalMs, 1000, 10_000);
        return s;
    }

    public void SaveSettings(AppSettings s) => AtomicFile.Write(SettingsPath, JsonSerializer.Serialize(s, Json.Options));

    public static string DefaultFolder => InLocalAppData("JConfigs");

    /// <summary>Cartella usata fino alla 1.0.1, quando l'app si chiamava JConfiguration.</summary>
    public static string OldFolder => InLocalAppData("JConfiguration");

    private static string InLocalAppData(string name) =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), name);

    /// <summary>Porta i dati nella cartella con il nome nuovo. Se quella esiste già non tocca nulla.</summary>
    public static bool MoveOldData(string from, string to)
    {
        if (!Directory.Exists(from) || Directory.Exists(to)) return false;
        Directory.Move(from, to);
        return true;
    }
}

/// <summary>Registro attività: ultime voci in memoria, file di testo con rotazione (massimo due file).</summary>
public sealed class ActivityLog(string? path, long maxBytes = 512 * 1024, int memoryEntries = 400)
{
    private readonly object _gate = new();
    private readonly LinkedList<LogEntry> _entries = new();
    public event Action<LogEntry>? Added;

    public void Write(LogLevel level, string source, string message)
    {
        var e = new LogEntry(DateTimeOffset.Now, level, source, message);
        lock (_gate)
        {
            _entries.AddLast(e);
            if (_entries.Count > memoryEntries) _entries.RemoveFirst();
            if (path is not null)
            {
                try
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(path)!);
                    var info = new FileInfo(path);
                    if (info.Exists && info.Length > maxBytes) File.Move(path, path + ".1", overwrite: true);
                    File.AppendAllText(path, $"{e.Time:yyyy-MM-dd HH:mm:ss.fff} [{level}] {source}: {message.ReplaceLineEndings(" ")}{Environment.NewLine}");
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* il log non deve mai fermare il motore */ }
            }
        }
        Added?.Invoke(e);
    }

    public void Info(string source, string m) => Write(LogLevel.Info, source, m);
    public void Success(string source, string m) => Write(LogLevel.Success, source, m);
    public void Warn(string source, string m) => Write(LogLevel.Warning, source, m);
    public void Error(string source, string m) => Write(LogLevel.Error, source, m);

    public List<LogEntry> Snapshot() { lock (_gate) return [.. _entries]; }
}
