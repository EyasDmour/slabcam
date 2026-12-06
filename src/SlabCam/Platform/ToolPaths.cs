using System.Diagnostics;

namespace SlabCam.Platform;

public static class ToolPaths
{
    public static string FindBundledTool(string name)
    {
        string exeName =
            OperatingSystem.IsWindows()
            && !name.EndsWith(".exe", StringComparison.OrdinalIgnoreCase)
                ? name + ".exe"
                : name;

        foreach (string baseDir in GetBaseDirectories())
        {
            string direct = Path.Combine(baseDir, exeName);
            if (File.Exists(direct))
                return Path.GetFullPath(direct);

            string inTools = Path.Combine(baseDir, "tools", exeName);
            if (File.Exists(inTools))
                return Path.GetFullPath(inTools);
        }

        return FindOnPath(exeName);
    }

    public static string FindScrcpyServerJar()
    {
        List<string> candidates = [];
        foreach (string baseDir in GetBaseDirectories())
        {
            candidates.Add(Path.Combine(baseDir, "scrcpy-server"));
            candidates.Add(Path.Combine(baseDir, "tools", "scrcpy-server"));
        }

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

    private static List<string> GetBaseDirectories()
    {
        List<string> dirs = [];
        AddUniqueDir(dirs, AppContext.BaseDirectory);

        string? processPath = Environment.ProcessPath;
        if (!string.IsNullOrEmpty(processPath))
        {
            AddUniqueDir(dirs, Path.GetDirectoryName(processPath));
            try
            {
                FileSystemInfo? resolved = File.ResolveLinkTarget(
                    processPath,
                    returnFinalTarget: true
                );
                if (resolved is not null)
                    AddUniqueDir(dirs, Path.GetDirectoryName(resolved.FullName));
            }
            catch
            {
                // Best-effort symlink resolution.
            }
        }

        return dirs;
    }

    private static void AddUniqueDir(List<string> dirs, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
            return;

        string full = Path.TrimEndingDirectorySeparator(Path.GetFullPath(candidate));
        StringComparison cmp = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        foreach (string existing in dirs)
        {
            if (string.Equals(existing, full, cmp))
                return;
        }

        dirs.Add(full);
    }

    private static string FindOnPath(string exeName)
    {
        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrEmpty(pathEnv))
            return string.Empty;

        foreach (
            string segment in pathEnv.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries
            )
        )
        {
            string candidate = Path.Combine(segment, exeName);
            if (File.Exists(candidate))
                return Path.GetFullPath(candidate);
        }

        return string.Empty;
    }
}
