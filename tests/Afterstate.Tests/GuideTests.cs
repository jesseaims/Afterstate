using System.Runtime.CompilerServices;
using System.Text.RegularExpressions;
using Afterstate.Core;
using Afterstate.Windows;
using Xunit;

namespace Afterstate.Tests;

/// <summary>La guida integrata deve seguire l'app: un'azione, un campo o un'impostazione nuovi senza spiegazione fanno fallire questi test.</summary>
[Collection("Lingua")]
public sealed class GuideTests : IDisposable
{
    private readonly ActionRegistry _registry = Catalog.Create(() => new(), (_, _) => { });

    public GuideTests() => L.Language = L.Italian;
    public void Dispose() => L.Language = L.Italian;

    private static string App(string file, [CallerFilePath] string me = "") => File.ReadAllText(Path.Combine(Path.GetDirectoryName(me)!, "..", "..", "src", "Afterstate.App", file));
    private static GuideSection Section(string chapter, string id) => Guide.Chapters().Single(c => c.Id == chapter).Sections.Single(s => s.Id == id);
    private static IEnumerable<string> RowNames(GuideSection s) => s.Blocks.Where(b => b.Kind == GuideKind.Rows).SelectMany(b => b.Items).Select(i => i.Name);
    private static List<string> Names(string text) => [.. Regex.Matches(text, @"\[([^\]]+)\]").Select(m => m.Groups[1].Value)];
    private static List<string> Texts() => [.. Guide.Chapters().SelectMany(c => c.Sections.SelectMany(s => s.Blocks.SelectMany(b => b.Items).SelectMany(i => new[] { i.Name, i.Text }).Prepend(s.Title)).Prepend(c.Intro).Prepend(c.Title))];

    [Fact]
    public void Commands_are_named_exactly_as_the_app_shows_them_in_both_languages()
    {
        static string Bare(string s) => s.Trim(' ', ':', '.');
        var known = L.Entries.GroupBy(e => Bare(e.Key)).ToDictionary(g => g.Key, g => g.Select(e => Bare(e.Value)).ToHashSet());
        // Uguali nelle due lingue, quindi assenti dal catalogo dei testi.
        foreach (var same in new[] { "Volume", "No", "Italiano", "English" }) known[same] = [same];
        var italian = Texts();
        L.Language = L.English;
        var english = Texts();
        Assert.Equal(italian.Count, english.Count);
        Assert.Contains(italian, t => Names(t).Count > 0);
        foreach (var (it, en) in italian.Zip(english))
        {
            var names = Names(it);
            Assert.All(names, n => Assert.True(known.ContainsKey(n), $"«{n}» non è una voce dell'app: {it}"));
            var left = Names(en);
            foreach (var n in names) Assert.True(left.RemoveAll(e => known[n].Contains(e)) > 0 || names.Count(x => x == n) > 1, $"{n}: {en}");
            Assert.True(left.Count == 0, $"{string.Join(", ", left)}: {en}");
            Assert.Equal(it.Count(c => c == '`'), en.Count(c => c == '`'));
            Assert.Equal(0, it.Count(c => c == '`') % 2);
        }
    }

    [Theory, InlineData(L.Italian), InlineData(L.English)]
    public void Every_action_and_every_field_is_explained(string language)
    {
        L.Language = language;
        var sections = Guide.Chapters().Single(c => c.Id == "actions").Sections;
        Assert.Equal(_registry.Handlers.Select(h => h.Type), sections.Select(s => s.Id).Where(id => _registry.Find(id) is not null));
        foreach (var h in _registry.Handlers)
        {
            var s = sections.Single(x => x.Id == h.Type);
            Assert.Equal(h.Title, s.Title);
            Assert.Equal(h.Specs.Select(p => p.Label), RowNames(s));
            Assert.Contains(s.Blocks, b => b.Kind == GuideKind.Example);
            Assert.Contains(s.Blocks, b => b.Kind == GuideKind.Warning);
            foreach (var (spec, row) in h.Specs.Zip(s.Blocks.Single(b => b.Kind == GuideKind.Rows).Items))
            {
                if (spec.Kind == ParamKind.Integer) Assert.All([spec.Min, spec.Max], n => Assert.Contains($"`{n}`", row.Text));
                if (spec.Kind == ParamKind.Choice) Assert.All([spec.Choices[0], spec.Choices[^1]], c => Assert.Contains(c.Label, row.Text));
                if (spec.Kind == ParamKind.Choice && spec.Choices.Any(c => !c.Label.EndsWith('%'))) Assert.All(spec.Choices, c => Assert.Contains($"[{c.Label}]", row.Text));
            }
        }
    }

    [Fact]
    public void Every_setting_is_explained_in_the_order_of_its_page()
    {
        var page = App("SettingsPage.cs");
        var s = Section("activity", "settings");
        var rows = Regex.Matches(page, @"Row\((?:_autostart|poll|Toggle\([^\n]*?\)), L\.T\(""(.+?)""\)").Select(m => m.Groups[1].Value).ToList();
        var buttons = Regex.Matches(page, @"new Button \{ Content = L\.T\(""(.+?)""\)").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal((Regex.Count(page, @"(?<!FrameworkElement )\bRow\("), Regex.Count(page, "new Button")), (rows.Count, buttons.Count));
        Assert.Equal(rows.Concat(buttons).Order(), RowNames(s).Order());
        Assert.Equal(rows, RowNames(s).Where(rows.Contains));
        Assert.Equal(Regex.Matches(page, @"Group\(L\.T\(""(.+?)""\)").Select(m => m.Groups[1].Value), s.Blocks.Where(b => b.Kind == GuideKind.Heading).Select(b => b.Items[0].Text));
    }

    [Fact]
    public void Every_profile_state_is_explained()
    {
        var states = Regex.Matches(App("Ui.cs"), @"=> \(L\.T\(""(.+?)""\), Brush").Select(m => m.Groups[1].Value).ToList();
        Assert.Equal(Enum.GetValues<ProfileState>().Length, states.Count);
        Assert.Equal(states.Order(), RowNames(Section("concepts", "states")).Order());
    }

    [Fact]
    public void Restricted_and_reviewed_actions_match_the_engine()
    {
        var native = Section("competitive", "native").Blocks.Single(b => b.Kind == GuideKind.Rows).Items;
        var p = new Profile { WindowsOnly = true };
        bool Blocked(IActionHandler h) => _registry.Blocked(p, new ActionItem { Type = h.Type }) is not null;
        Assert.Equal(_registry.Handlers.Where(h => !Blocked(h)).Select(h => h.Title).Order(), Names(native[0].Text).Order());
        Assert.Equal(_registry.Handlers.Where(Blocked).Select(h => h.Title).Append("Ritardo (secondi)").Order(), native.Skip(1).SelectMany(r => Names(r.Text)).Order());
        Assert.Equal(_registry.Handlers.Where(h => h.RequiresReview).Select(h => h.Title), Section("competitive", "imported").Blocks.Single(b => b.Kind == GuideKind.Bullets).Items.Select(i => i.Text));
    }

    [Fact]
    public void Links_lead_somewhere()
    {
        var chapters = Guide.Chapters();
        Assert.Equal("first", chapters[0].Id);
        var targets = chapters.SelectMany(c => c.Sections.Select(s => $"{c.Id}/{s.Id}").Prepend(c.Id)).ToList();
        Assert.Equal(targets.Count, targets.Distinct().Count());
        // Dentro un capitolo il titolo si trova per id: una sezione non può chiamarsi come il suo capitolo.
        Assert.DoesNotContain(chapters, c => c.Sections.Any(s => s.Id == c.Id));
        var blocks = chapters.SelectMany(c => c.Sections).SelectMany(s => s.Blocks).ToList();
        Assert.Empty(blocks.Where(b => b.Kind == GuideKind.See).SelectMany(b => b.Items).Select(i => i.Text).Except(targets));
        Assert.Empty(blocks.Where(b => b.Kind == GuideKind.Open).Select(b => b.Items[0].Text).Except(["profiles", "activity", "settings", "wooting"]));
    }
}
