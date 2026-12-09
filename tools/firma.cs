#:project ../src/Afterstate.Core/Afterstate.Core.csproj
#:property PublishAot=false
#:property UseWindowsForms=true

// Chiave che firma gli aggiornamenti automatici. Si usa dalla cartella del progetto:
//
//   dotnet run tools/firma.cs -- crea                 crea la chiave (mai se esiste già) e scrive quella pubblica nel progetto
//   dotnet run tools/firma.cs -- stato                dice se la chiave di questo PC è quella dell'app
//   dotnet run tools/firma.cs -- firma <Afterstate.exe> scrive accanto Afterstate.exe.sig e, per chi ha ancora JConfigs
//                                                     (fino alla 1.4.1), JConfigs.exe e JConfigs.exe.sig: tutti e quattro vanno nella release
//   dotnet run tools/firma.cs -- salva <file>         copia di riserva cifrata con una passphrase
//   dotnet run tools/firma.cs -- ripristina <file>    riprende la chiave dalla copia
//
// La privata è cifrata da Windows per l'utente corrente e non esce mai in chiaro. AFTERSTATE_KEY_DIR sposta entrambe, per le prove.
// La cartella della chiave ha ancora il nome di JConfigs: è quella creata il primo giorno, sul PC da cui si pubblica.
using System.Diagnostics;
using System.Security.Cryptography;
using Afterstate.Core;

var test = Environment.GetEnvironmentVariable("AFTERSTATE_KEY_DIR");
var folder = test ?? Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "JConfigs-Release");
var secret = Path.Combine(folder, "update-signing-key.dpapi");
var known = test is null ? Path.Combine("src", "Afterstate.App", "update-public-key.txt") : Path.Combine(folder, "update-public-key.txt");

try
{
    switch (args)
    {
        case ["crea"]:
            if (File.Exists(secret) || File.Exists(known)) throw new InvalidOperationException("Esiste già una chiave: non viene sostituita.");
            using (var key = ECDsa.Create(ECCurve.NamedCurves.nistP256))
            {
                Store(key);
                File.WriteAllText(known, UpdateManifest.PublicText(key) + "\n");
            }
            Console.WriteLine($"Chiave creata in {secret}\nFai subito una copia di riserva con «salva»: senza la chiave gli utenti non ricevono più aggiornamenti automatici.");
            return 0;
        case ["stato"]:
            using (Load()) Console.WriteLine("La chiave di questo PC è quella dell'app.");
            return 0;
        case ["firma", var exe]:
            if (Path.GetFileName(exe) != UpdateManifest.FileName) throw new InvalidOperationException($"Il file deve chiamarsi {UpdateManifest.FileName}.");
            var product = FileVersionInfo.GetVersionInfo(Path.GetFullPath(exe)).ProductVersion?.Split('+')[0];
            var version = UpdateManifest.ParseVersion(product) ?? throw new InvalidOperationException($"Versione dell'exe non valida: {product}");
            var legacyExe = Path.Combine(Path.GetDirectoryName(Path.GetFullPath(exe))!, UpdateManifest.LegacyFileName);
            File.Copy(exe, legacyExe, overwrite: true);
            using (var key = Load())
            {
                foreach (var (file, legacy) in new[] { (exe, false), (legacyExe, true) })
                {
                    using var stream = File.OpenRead(file);
                    var text = new UpdateManifest(version, stream.Length, Convert.ToHexStringLower(SHA256.HashData(stream)), legacy).Sign(key);
                    if (UpdateManifest.Verify(text, key, legacy) is null) throw new InvalidOperationException("La firma appena creata non risulta valida.");
                    File.WriteAllText(file + ".sig", text);
                    Console.WriteLine(text);
                }
            }
            return 0;
        case ["salva", var copy]:
            if (File.Exists(copy)) throw new InvalidOperationException("Il file esiste già: scegli un altro nome.");
            using (var key = Load())
            {
                var pass = Ask("Passphrase, almeno 12 caratteri: ");
                if (pass.Length < 12) throw new InvalidOperationException("Passphrase troppo corta.");
                if (pass != Ask("Ripetila: ")) throw new InvalidOperationException("Le due passphrase sono diverse.");
                File.WriteAllText(copy, key.ExportEncryptedPkcs8PrivateKeyPem(pass, new(PbeEncryptionAlgorithm.Aes256Cbc, HashAlgorithmName.SHA256, 600_000)) + "\n");
            }
            Console.WriteLine($"Copia cifrata in {copy}. Tienila fuori da questo PC.");
            return 0;
        case ["ripristina", var copy]:
            if (File.Exists(secret)) throw new InvalidOperationException("Su questo PC c'è già una chiave: non viene sostituita.");
            using (var key = ECDsa.Create())
            {
                key.ImportFromEncryptedPem(File.ReadAllText(copy), Ask("Passphrase: "));
                Match(key);
                Store(key);
            }
            Console.WriteLine("Chiave ripristinata.");
            return 0;
        default:
            Console.Error.WriteLine("Comandi: crea, stato, firma <exe>, salva <file>, ripristina <file>");
            return 2;
    }
}
catch (Exception ex) when (ex is InvalidOperationException or IOException or CryptographicException or UnauthorizedAccessException)
{
    Console.Error.WriteLine(ex.Message);
    return 1;
}

void Store(ECDsa key)
{
    Directory.CreateDirectory(folder);
    File.WriteAllBytes(secret, ProtectedData.Protect(key.ExportPkcs8PrivateKey(), null, DataProtectionScope.CurrentUser));
}

ECDsa Load()
{
    if (!File.Exists(secret)) throw new InvalidOperationException($"Manca la chiave di firma: {secret}");
    var key = ECDsa.Create();
    key.ImportPkcs8PrivateKey(ProtectedData.Unprotect(File.ReadAllBytes(secret), null, DataProtectionScope.CurrentUser), out _);
    Match(key);
    return key;
}

void Match(ECDsa key)
{
    if (UpdateManifest.PublicText(key) != File.ReadAllText(known).Trim()) throw new InvalidOperationException($"La chiave non corrisponde a {known}: l'app rifiuterebbe la firma.");
}

static string Ask(string text)
{
    Console.Write(text);
    var s = new System.Text.StringBuilder();
    while (Console.ReadKey(intercept: true) is var k && k.Key != ConsoleKey.Enter)
        if (k.Key == ConsoleKey.Backspace) { if (s.Length > 0) s.Length--; } else if (k.KeyChar != 0) s.Append(k.KeyChar);
    Console.WriteLine();
    return s.ToString();
}
