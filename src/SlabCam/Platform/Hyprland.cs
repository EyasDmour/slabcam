using System.Net.Sockets;
using System.Text;
using System.Text.Json;

namespace SlabCam.Platform;

/// <summary>Asks Hyprland, over its IPC socket, how it lays out this app's window.</summary>
public static class Hyprland
{
    /// <summary>
    /// Under Hyprland, whether this app's window floats (only one can be in use at a time: the
    /// app's other window is a modal dialog); null anywhere else, or if Hyprland can't be asked.
    /// </summary>
    public static async Task<bool?> IsWindowFloatingAsync()
    {
        string? runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        string? instance = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
        if (string.IsNullOrEmpty(runtimeDir) || string.IsNullOrEmpty(instance))
            return null;

        // Hyprland answers in a millisecond; don't hang on one that doesn't.
        using var timeout = new CancellationTokenSource(TimeSpan.FromSeconds(1));
        try
        {
            using var socket = new Socket(
                AddressFamily.Unix,
                SocketType.Stream,
                ProtocolType.Unspecified
            );
            await socket.ConnectAsync(
                new UnixDomainSocketEndPoint(
                    Path.Combine(runtimeDir, "hypr", instance, ".socket.sock")
                ),
                timeout.Token
            );
            await socket.SendAsync(Encoding.ASCII.GetBytes("j/clients"), timeout.Token);
            await using var reply = new NetworkStream(socket);
            using JsonDocument clients = await JsonDocument.ParseAsync(
                reply,
                cancellationToken: timeout.Token
            );

            int pid = Environment.ProcessId;
            foreach (JsonElement client in clients.RootElement.EnumerateArray())
            {
                if (client.GetProperty("pid").GetInt32() == pid)
                    return client.GetProperty("floating").GetBoolean();
            }
            return null;
        }
        catch (Exception ex)
            when (ex
                    is SocketException
                        or IOException
                        or JsonException
                        or InvalidOperationException
                        or KeyNotFoundException
                        or OperationCanceledException
            )
        {
            return null;
        }
    }
}
