using System.Runtime.Versioning;
using SlabCam.Platform;

namespace SlabCam.Sinks;

/// <summary>
/// Lists a v4l2loopback device as a PipeWire camera. PipeWire looks at a video device once, when
/// it appears, and a loopback only reads as a camera while something writes to it, so apps that
/// take their cameras from PipeWire (Discord, for one) never see it otherwise.
/// </summary>
internal static class PipeWireCamera
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(2);

    public static string NodeName(string devicePath) => "slabcam-" + Path.GetFileName(devicePath);

    // object.linger keeps the camera after pw-cli exits, until Remove.
    public static string NodeProperties(string devicePath) =>
        $"{{ factory.name=api.v4l2.source api.v4l2.path=\"{devicePath}\" node.name=\"{NodeName(devicePath)}\" "
        + "node.description=\"SlabCam\" media.class=Video/Source media.role=Camera object.linger=true }";

    /// <summary>Best effort: without PipeWire, apps that open the device directly still see it.</summary>
    [SupportedOSPlatform("linux")]
    public static void Add(string devicePath)
    {
        Remove(devicePath); // one a crash left behind
        RunPwCli(["create-node", "spa-node-factory", NodeProperties(devicePath)]);
    }

    [SupportedOSPlatform("linux")]
    public static void Remove(string devicePath)
    {
        // Each destroy removes one camera by that name; pw-cli exits 0 either way.
        for (int i = 0; i < 4; i++)
        {
            string? output = RunPwCli(["destroy", NodeName(devicePath)]);
            if (output is null || output.Contains("unknown global", StringComparison.Ordinal))
                return;
        }
    }

    /// <summary>pw-cli's output, or null if it couldn't run.</summary>
    [SupportedOSPlatform("linux")]
    private static string? RunPwCli(string[] args)
    {
        string pwCli = ToolPaths.FindBundledTool("pw-cli");
        if (string.IsNullOrEmpty(pwCli))
            return null;
        try
        {
            using var proc = System.Diagnostics.Process.Start(
                ToolPaths.CreateStartInfo(pwCli, args)
            );
            if (proc is null)
                return null;
            Task<string> stderr = proc.StandardError.ReadToEndAsync();
            Task<string> stdout = proc.StandardOutput.ReadToEndAsync();
            if (!proc.WaitForExit(Timeout))
            {
                proc.Kill();
                return null;
            }
            return stdout.Result + stderr.Result;
        }
        catch (Exception ex) when (ex is IOException or System.ComponentModel.Win32Exception)
        {
            return null;
        }
    }
}
