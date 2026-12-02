using System.Runtime.Versioning;
using System.Text;
using System.Text.RegularExpressions;

namespace Orinasako.Pulse.Core;

public static class StorageMarkerWriter
{
    public const int MaxContentBytes = 512;
    private static readonly Regex NamePattern = new("^\\.[a-z0-9][a-z0-9-]{0,62}$", RegexOptions.CultureInvariant);
    private static readonly Regex RootPattern = new("^[A-Za-z]:\\\\$", RegexOptions.CultureInvariant);

    public static bool IsValidName(string name) => NamePattern.IsMatch(name);

    public static bool IsVolumeRoot(string root) => RootPattern.IsMatch(root);

    public static bool IsValidContent(string content)
    {
        var length = Encoding.UTF8.GetByteCount(content);
        return length is > 0 and <= MaxContentBytes;
    }

    [SupportedOSPlatform("windows")]
    public static void Write(string root, string name, string content)
    {
        if (!IsVolumeRoot(root)) throw new ArgumentException("Racine de support refusée.");
        if (!IsValidName(name)) throw new ArgumentException("Nom de marqueur refusé.");
        if (!IsValidContent(content)) throw new ArgumentException("Contenu de marqueur refusé.");
        var path = Path.Combine(root, name);
        if (File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0)
            throw new IOException("Lien refusé.");
        var temporary = Path.Combine(root, name + "." + Guid.NewGuid().ToString("N") + ".tmp");
        File.WriteAllBytes(temporary, Encoding.UTF8.GetBytes(content));
        try
        {
            if (File.Exists(path)) File.SetAttributes(path, FileAttributes.Normal);
            File.Move(temporary, path, overwrite: true);
            File.SetAttributes(path, FileAttributes.Hidden | FileAttributes.ReadOnly);
        }
        finally
        {
            if (File.Exists(temporary)) File.Delete(temporary);
        }
    }
}
