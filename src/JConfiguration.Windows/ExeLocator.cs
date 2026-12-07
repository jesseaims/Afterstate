using JConfiguration.Core;
using Microsoft.Win32;

namespace JConfiguration.Windows;

/// <summary>
/// Trova dove si trova un eseguibile di cui si conosce solo il nome, per leggerne l'icona. Guarda i processi aperti,
/// le app registrate in Windows e i giochi che Windows ha già riconosciuto. Non cerca nei dischi.
/// </summary>
public static class ExeLocator
{
    private const string AppPaths = @"Software\Microsoft\Windows\CurrentVersion\App Paths";

    /// <summary>Il primo percorso esistente, nell'ordine in cui il profilo elenca i nomi.</summary>
    public static string? Find(IEnumerable<string> names, IReadOnlyList<string> known) =>
        names.Select(n => known.FirstOrDefault(p => ProcessTracker.SameName(n, Path.GetFileName(p)) && ProfileLogo.Local(p) && File.Exists(p))).FirstOrDefault(p => p is not null);

    public static List<string> KnownPaths()
    {
        var found = new ProcessList().Snapshot().Select(p => p.Path).OfType<string>().ToList();
        foreach (var root in new[] { Registry.CurrentUser, Registry.LocalMachine }) Read(root, AppPaths, "");
        Read(Registry.CurrentUser, @"System\GameConfigStore\Children", "MatchedExeFullPath");
        return found;

        void Read(RegistryKey root, string path, string value)
        {
            try
            {
                using var key = root.OpenSubKey(path);
                foreach (var name in key?.GetSubKeyNames() ?? [])
                {
                    using var sub = key!.OpenSubKey(name);
                    if (sub?.GetValue(value) is string s && s.Trim().Trim('"') is { Length: > 0 } exe) found.Add(exe);
                }
            }
            catch (Exception ex) when (ex is System.Security.SecurityException or UnauthorizedAccessException or IOException) { /* manca solo un'icona */ }
        }
    }
}
