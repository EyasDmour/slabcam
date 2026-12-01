using System.Diagnostics;

namespace SlabCam.Core.Platform;

public static class ToolPaths
{
    public static string FindBundledTool(string name)
    {
        string baseDir = AppContext.BaseDirectory;
        string exeName = OperatingSystem.IsWindows() && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
            ? name + ".exe"
            : name;

        string[] localCandidates =
        [
            Path.Combine(baseDir, exeName),
            Path.Combine(baseDir, "tools", exeName),
        ];

        foreach (string candidate in localCandidates)
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return FindOnPath(exeName);
    }

    public static string FindScrcpyServerJar()
    {
        string baseDir = AppContext.BaseDirectory;
        List<string> candidates =
        [
            Path.Combine(baseDir, "scrcpy-server"),
            Path.Combine(baseDir, "tools", "scrcpy-server"),
        ];

        string scrcpyBin = FindBundledTool("scrcpy");
        if (!string.IsNullOrEmpty(scrcpyBin))
        {
            string? dir = Path.GetDirectoryName(scrcpyBin);
            if (!string.IsNullOrEmpty(dir))
                candidates.Add(Path.Combine(dir, "scrcpy-server"));
        }

        candidates.Add("/usr/share/scrcpy/scrcpy-server");
        candidates.Add("/usr/local/share/scrcpy/scrcpy-server");

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return string.Empty;
    }

    public static ProcessStartInfo CreateStartInfo(string fileName, IEnumerable<string> args)
    {
        var psi = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        foreach (string arg in args)
            psi.ArgumentList.Add(arg);
        return psi;
    }

    private static string FindOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return string.Empty;

        foreach (string segment in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            string candidate = Path.Combine(segment, exeName);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return string.Empty;
    }
}
