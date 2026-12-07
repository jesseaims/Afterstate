using System.Buffers.Binary;

namespace JConfiguration.Core;

/// <summary>Da dove viene il logo di un profilo: immagine scelta dall'utente, altrimenti icona dell'eseguibile.</summary>
public static class ProfileLogo
{
    /// <summary>Lato massimo in pixel con cui viene salvata un'immagine scelta dall'utente.</summary>
    public const int Size = 128;
    private const int MaxText = 120_000;

    /// <summary>Nomi degli eseguibili indicati nel profilo.</summary>
    public static IEnumerable<string> Names(Profile p) => p.Matchers.Select(m => Path.GetFileName(m.Value.Trim())).Where(n => n.Length > 0);

    /// <summary>Eseguibile da cui leggere l'icona, oppure null se non si sa ancora dove si trova.</summary>
    public static string? Executable(Profile p) =>
        p.Matchers.Where(m => m.Kind == MatchKind.FullPath).Select(m => m.Value.Trim()).Append(Fits(p, p.IconPath) ? p.IconPath : "").FirstOrDefault(x => Local(x) && File.Exists(x));

    /// <summary>Un percorso trovato in passato non vale più se il profilo ora indica un'altra app.</summary>
    public static bool Fits(Profile p, string path) => path.Length > 0 && Names(p).Any(n => ProcessTracker.SameName(n, Path.GetFileName(path)));

    /// <summary>Solo unità locali o mappate: un percorso di rete importato non viene contattato.</summary>
    public static bool Local(string path) => path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\';

    /// <summary>Il logo può arrivare da un file importato: si accettano solo PNG piccoli.</summary>
    public static bool IsValid(string? logo)
    {
        if (logo is null || logo.Length is 0 or > MaxText) return false;
        var b = new byte[logo.Length];
        if (!Convert.TryFromBase64String(logo, b, out int n) || n < 33) return false;
        if (!b.AsSpan(0, 8).SequenceEqual((ReadOnlySpan<byte>)[0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A]) || !b.AsSpan(12, 4).SequenceEqual("IHDR"u8)) return false;
        return BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(16)) is > 0 and <= Size && BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(20)) is > 0 and <= Size;
    }
}
