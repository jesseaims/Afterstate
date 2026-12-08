using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using JConfigs.Core;
using JConfigs.Windows;
using Xunit;

namespace JConfigs.Tests;

/// <summary>La lingua è unica per tutto il processo: questi test non girano insieme agli altri.</summary>
[CollectionDefinition("Lingua", DisableParallelization = true)]
public sealed class LanguageCollection;

[Collection("Lingua")]
public sealed class LanguageTests : IDisposable
{
    private readonly string _folder = Directory.CreateTempSubdirectory("jcfg-lang").FullName;

    public LanguageTests() => L.Language = L.Italian;
    public void Dispose() { L.Language = L.Italian; Directory.Delete(_folder, true); }

    private static string Source([CallerFilePath] string me = "") => Path.GetFullPath(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src"));
    private static IEnumerable<string> Files(string pattern) => Directory.EnumerateFiles(Source(), pattern, SearchOption.AllDirectories).Where(f => !f.Contains(@"\obj\") && !f.Contains(@"\bin\"));

    private sealed record Literal(string File, int Line, string Text, bool Wrapped);

    /// <summary>Letterali di un sorgente C#. Le interpolate diventano il loro formato, «{0:0.#} s».</summary>
    private static int Scan(string file, string s, int i, List<Literal> found, bool hole = false)
    {
        int depth = 0;
        while (i < s.Length)
        {
            if (s[i] == '/' && s[i + 1] == '*') { i = s.IndexOf("*/", i) + 2; continue; }
            if (s[i] == '/' && s[i + 1] == '/') { while (i < s.Length && s[i] != '\n') i++; continue; }
            if (s[i] == '\'') { i += s[i + 1] == '\\' ? 3 : 2; while (s[i] != '\'') i++; i++; continue; }
            if (Regex.Match(s[i..Math.Min(s.Length, i + 3)], "^(\\$@|@\\$|\\$|@)?\"") is { Success: true } open)
            {
                int start = i;
                bool interpolated = open.Value.Contains('$'), verbatim = open.Value.Contains('@');
                var text = new StringBuilder();
                for (i += open.Length; ; i++)
                {
                    if (verbatim && s[i] == '"' && s[i + 1] == '"') { text.Append('"'); i++; }
                    else if (s[i] == '"') break;
                    else if (!verbatim && s[i] == '\\') { int n = s[i + 1] == 'u' ? 6 : 2; text.Append(Regex.Unescape(s.Substring(i, n))); i += n - 1; }
                    else if (interpolated && s[i] == '{')
                    {
                        int end = Scan(file, s, i + 1, found, hole: true);
                        var format = Regex.Match(s[(i + 1)..end], @"(?<=[\w)\]]):[0-9#.Xx%yMdHmsf: -]+$").Value;
                        text.Append('{').Append(Regex.Count(text.ToString(), @"\{\d+[^}]*\}")).Append(format).Append('}');
                        i = end;
                    }
                    else text.Append(s[i]);
                }
                i++;
                found.Add(new(Path.GetFileName(file), s.AsSpan(0, start).Count('\n') + 1, text.ToString(), s[..start].EndsWith("L.T(") || s[..start].EndsWith("L.F(")));
                continue;
            }
            if (hole)
            {
                if (s[i] is '(' or '[' or '{') depth++;
                else if (s[i] is ')' or ']') depth--;
                else if (s[i] == '}' && depth-- == 0) return i;
            }
            i++;
        }
        return i;
    }

    private static List<Literal> Literals()
    {
        var found = new List<Literal>();
        foreach (var f in Files("*.cs").Where(f => Path.GetFileName(f) != "L.cs")) Scan(f, File.ReadAllText(f), 0, found);
        return found;
    }

    private static IEnumerable<string> XamlTexts() => Files("*.xaml").SelectMany(f => Regex.Matches(File.ReadAllText(f), @"\{local:T '((?:[^'\\]|\\.)*)'\}")).Select(m => m.Groups[1].Value.Replace("\\'", "'"));

    [Fact]
    public void Every_text_has_an_English_version_and_nothing_is_left_over()
    {
        var used = Literals().Where(l => l.Wrapped).Select(l => l.Text).Concat(XamlTexts()).ToHashSet();
        Assert.True(used.Count > 600);
        Assert.Empty(used.Except(L.Entries.Keys));
        Assert.Empty(L.Entries.Keys.Except(used));
    }

    [Fact]
    public void Placeholders_and_outer_spaces_match()
    {
        static string Holes(string s) => string.Join(' ', Regex.Matches(s, @"\{\d+[^}]*\}").Select(m => m.Value).Order());
        static (int, int) Spaces(string s) => (s.Length - s.TrimStart(' ').Length, s.Length - s.TrimEnd(' ').Length);
        Assert.All(L.Entries, e =>
        {
            Assert.NotEmpty(e.Value);
            Assert.Equal((e.Key, Holes(e.Key), Spaces(e.Key)), (e.Key, Holes(e.Value), Spaces(e.Value)));
        });
    }

    [Fact]
    public void No_Italian_text_is_outside_the_catalogue()
    {
        // Parole che compaiono quasi in ogni frase italiana: bastano a scoprire un testo nuovo non tradotto.
        var italian = new Regex(@"[àèéìòù«]|\b(il|lo|la|gli|le|un|una|di|del|della|dei|non|per|con|che|al|alla|nessun|nessuna)\b|\w+(zione|zioni|mento)\b", RegexOptions.IgnoreCase);
        Assert.Empty(Literals().Where(l => !l.Wrapped && italian.IsMatch(l.Text)).ToList());
        Assert.Empty(Files("*.xaml").SelectMany(f => Regex.Matches(File.ReadAllText(f), @"(?<![\w:.])(?:Text|Content|ToolTip|Tag|Header|AutomationProperties\.(?:Name|HelpText))=""(?![{&])([^""]*[a-z]{2}[^""]*)""")
            .Select(m => Path.GetFileName(f) + ": " + m.Groups[1].Value)).Where(t => t is not ("MainWindow.xaml: JConfigs" or "MainWindow.xaml: Italiano" or "MainWindow.xaml: English" or "ProfilesPage.xaml: Ctrl+S")).ToList());
        // Nessuna traduzione contiene ancora italiano, a parte il nome di un file dello script esistente e di un comando della vecchia app.
        Assert.Empty(L.Entries.Values.Where(v => Regex.IsMatch(v.Replace("“Disinstalla avvio automatico.bat”", ""), @"[àèéìòù«»]|\b(il|gli|della|non|che|nessun|profilo|azione)\b", RegexOptions.IgnoreCase)).ToList());
    }

    [Fact]
    public void Action_catalogue_follows_the_language()
    {
        var registry = Catalog.Create(() => new(), (_, _) => { });
        string Texts() => string.Join('\n', registry.Handlers.SelectMany(h => new[] { h.Category, h.Title, h.ShortTitle, h.Help }.Concat(h.Specs.SelectMany(s => s.Choices.Select(c => c.Label).Prepend(s.Help).Prepend(s.Label)))));
        var italian = Texts();
        L.Language = L.English;
        Assert.Contains("Resolution and refresh rate", Texts());
        Assert.DoesNotMatch("[àèéìòù«]", Texts());
        L.Language = L.Italian;
        Assert.Equal(italian, Texts());
    }

    [Fact]
    public void Changing_language_does_not_alter_saved_profiles()
    {
        var store = new DataStore(_folder);
        store.SaveProfiles(Catalog.Examples());
        var before = File.ReadAllText(store.ProfilesPath);
        L.Language = L.English;
        store.SaveProfiles(store.LoadProfiles()!);
        Assert.Equal(before, File.ReadAllText(store.ProfilesPath));
        Assert.Contains("jconfiguration-profiles", ProfileExchange.Export(store.LoadProfiles()!));
    }

    [Fact]
    public void Examples_differ_only_in_their_notes()
    {
        static string Strip(List<Profile> list) { foreach (var p in list) { p.Id = default; p.Notes = ""; foreach (var a in p.AllActions()) a.Id = default; } return JsonSerializer.Serialize(list, Json.Compact); }
        var italian = Strip(Catalog.Examples());
        L.Language = L.English;
        Assert.Contains("Example", Catalog.Examples()[0].Notes);
        Assert.Equal(italian, Strip(Catalog.Examples()));
    }

    [Fact]
    public void Existing_users_stay_in_Italian_until_they_choose()
    {
        var store = new DataStore(_folder);
        Assert.Equal(L.System, store.ReadLanguage()); // primo avvio
        store.SaveProfiles([]);
        Assert.Equal(L.Italian, store.ReadLanguage()); // aveva profili, mai toccato le impostazioni
        File.WriteAllText(store.SettingsPath, """{"paused":false,"closeToTray":false}"""); // scritto dalla 1.2.1
        Assert.Equal(L.Italian, store.ReadLanguage());
        var s = store.LoadSettings();
        s.Language = L.English;
        store.SaveSettings(s);
        Assert.Equal(L.English, store.ReadLanguage());
        Assert.False(store.LoadSettings().CloseToTray);
        File.WriteAllText(store.SettingsPath, """{"language":"xx"}""");
        L.Language = store.ReadLanguage();
        Assert.Equal(L.Italian, L.Language);
    }

    [Fact]
    public async Task Status_reason_follows_the_language_without_touching_the_profile()
    {
        using var r = new Rig();
        r.Processes.Start(@"C:\a.exe");
        await r.Engine.StartAsync([Rig.Profile("A", @"C:\a.exe", 1, Rig.Set("volume", "spk", "10"))], false);
        Assert.Contains("corrisponde per percorso completo", r.Engine.Status[0].Reason);
        int writes = r.Volume.Writes.Count;
        L.Language = L.English;
        await r.Engine.RefreshStatusAsync();
        Assert.Contains("matches by full path", r.Engine.Status[0].Reason);
        Assert.Equal((ProfileState.Active, writes), (r.Engine.Status[0].State, r.Volume.Writes.Count));
    }
}
