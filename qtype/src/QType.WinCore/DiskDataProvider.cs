using System.IO;
using System.IO.Compression;

namespace QType.WinCore;

// Locates shared language tables on disk (next to qtype.exe in ./data,
// in the repo's engine/data folder, or in %LocalAppData%\qtype\data).
public static class DiskDataProvider
{
    private static string? _resolvedDir;

    public static string ResolveDataDirectory()
    {
        if (_resolvedDir is not null && Directory.Exists(_resolvedDir))
            return _resolvedDir;

        foreach (string candidate in GetCandidateDirectories())
        {
            if (HasCoreTables(candidate))
            {
                _resolvedDir = candidate;
                return candidate;
            }
        }

        string searched = string.Join("\n  - ", GetCandidateDirectories().Distinct(StringComparer.OrdinalIgnoreCase));
        throw new DirectoryNotFoundException(
            $"Could not find qtype engine data (words-en.js / words-en.js.gz).\nSearched:\n  - {searched}");
    }

    public static byte[] ReadAsset(string fileName)
    {
        string dir = ResolveDataDirectory();
        string exact = Path.Combine(dir, fileName);
        if (File.Exists(exact))
            return File.ReadAllBytes(exact);

        string gzPath = exact + ".gz";
        if (File.Exists(gzPath))
        {
            using var fs = File.OpenRead(gzPath);
            using var gz = new GZipStream(fs, CompressionMode.Decompress);
            using var ms = new MemoryStream();
            gz.CopyTo(ms);
            return ms.ToArray();
        }

        throw new FileNotFoundException($"Missing engine asset '{fileName}' in '{dir}'.", exact);
    }

    private static bool HasCoreTables(string dir)
    {
        if (string.IsNullOrEmpty(dir) || !Directory.Exists(dir)) return false;
        bool hasEn = File.Exists(Path.Combine(dir, "words-en.js")) || File.Exists(Path.Combine(dir, "words-en.js.gz"));
        bool hasCs = File.Exists(Path.Combine(dir, "words-cs.js")) || File.Exists(Path.Combine(dir, "words-cs.js.gz"));
        return hasEn && hasCs;
    }

    private static IEnumerable<string> GetCandidateDirectories()
    {
        string baseDir = AppContext.BaseDirectory;
        if (!string.IsNullOrEmpty(baseDir))
        {
            yield return Path.Combine(baseDir, "data");
            yield return Path.GetFullPath(Path.Combine(baseDir, "..", "data"));

            // Walk upward from the executable (e.g. desktop-prototypes/dist/*.exe -> engine/data).
            var dir = new DirectoryInfo(baseDir);
            for (int depth = 0; depth < 7 && dir is not null; depth++)
            {
                yield return Path.Combine(dir.FullName, "engine", "data");
                dir = dir.Parent;
            }
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        if (!string.IsNullOrEmpty(localAppData))
        {
            yield return Path.Combine(localAppData, "qtype", "data");
            yield return Path.Combine(localAppData, "PhonekeebDesktop", "data");
        }
    }
}
