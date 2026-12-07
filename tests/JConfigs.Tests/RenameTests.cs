using JConfigs.Core;
using JConfigs.Windows;
using Microsoft.Win32;
using Xunit;

namespace JConfigs.Tests;

/// <summary>Passaggio dal vecchio nome, JConfiguration, senza perdere dati né avvio con Windows.</summary>
public sealed class RenameTests : IDisposable
{
    private const string Run = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Approved = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private readonly string _dir = Directory.CreateTempSubdirectory("jconfigs-").FullName;
    private readonly string _keyName = @"Software\JConfigs.Tests." + Guid.NewGuid().ToString("N");
    private readonly RegistryKey _user;

    public RenameTests() => _user = Registry.CurrentUser.CreateSubKey(_keyName);

    public void Dispose()
    {
        _user.Dispose();
        Registry.CurrentUser.DeleteSubKeyTree(_keyName);
        Directory.Delete(_dir, true);
    }

    private object? Value(string key, string name) { using var k = _user.OpenSubKey(key); return k?.GetValue(name); }
    private void Put(string key, string name, object value) { using var k = _user.CreateSubKey(key); k.SetValue(name, value); }

    [Fact]
    public void I_dati_passano_alla_cartella_nuova()
    {
        string old = Path.Combine(_dir, "vecchia"), now = Path.Combine(_dir, "nuova");
        new DataStore(old).SaveProfiles([new Profile { Name = "Mio" }]);
        Assert.True(DataStore.MoveOldData(old, now));
        Assert.Equal("Mio", Assert.Single(new DataStore(now).LoadProfiles()!).Name);
        Assert.False(Directory.Exists(old));
        Assert.False(DataStore.MoveOldData(old, now));
    }

    [Fact]
    public void I_dati_nuovi_non_vengono_sovrascritti()
    {
        string old = Path.Combine(_dir, "vecchia"), now = Path.Combine(_dir, "nuova");
        new DataStore(old).SaveProfiles([new Profile { Name = "Vecchio" }]);
        new DataStore(now).SaveProfiles([new Profile { Name = "Nuovo" }]);
        Assert.False(DataStore.MoveOldData(old, now));
        Assert.Equal("Nuovo", Assert.Single(new DataStore(now).LoadProfiles()!).Name);
        Assert.True(Directory.Exists(old));
    }

    [Fact]
    public void L_avvio_con_Windows_passa_al_nome_nuovo_e_resta_disattivato_se_lo_era()
    {
        Put(Run, "JConfiguration", "\"C:\\vecchio.exe\" --login");
        Put(Approved, "JConfiguration", new byte[] { 3, 0, 0, 0 });
        Autostart.Repair(_user);
        Assert.Equal(Autostart.Command, Value(Run, "JConfigs"));
        Assert.Null(Value(Run, "JConfiguration"));
        Assert.Equal(new byte[] { 3, 0, 0, 0 }, Value(Approved, "JConfigs"));
        Assert.Null(Value(Approved, "JConfiguration"));
    }

    [Fact]
    public void L_avvio_con_Windows_spento_resta_spento()
    {
        Put(Run, "AltraApp", "x");
        Autostart.Repair(_user);
        Assert.Null(Value(Run, "JConfigs"));
        Assert.Equal("x", Value(Run, "AltraApp"));
    }
}
