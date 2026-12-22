using UmbraSync.Utils;

namespace UmbraSync.FileCache;

public static class StorageFilePath
{
    public static string Build(string folder, string relativePath)
    {
        string relative = relativePath.TrimStart('\\');
        int nameStart = relative.LastIndexOf('\\') + 1;
        int dot = relative.IndexOf('.', nameStart);
        int nameEnd = dot < 0 ? relative.Length : dot;
        string stem = relative[nameStart..nameEnd];
        if (FileHash.TryDetect(stem, out _))
            relative = relative[..nameStart] + stem.ToUpperInvariant() + relative[nameEnd..];

        return (folder.TrimEnd('\\') + "\\" + relative).Replace("\\\\", "\\", StringComparison.Ordinal);
    }
}
