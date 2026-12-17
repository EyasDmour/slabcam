using System.Security.Cryptography;

namespace SlabCam.Discovery;

/// <summary>
/// What the phone's "Pair device with QR code" scanner reads: once scanned, the phone advertises
/// a pairing service under <see cref="ServiceName"/> that accepts <see cref="Password"/>.
/// </summary>
public sealed record AdbPairingCode(string ServiceName, string Password)
{
    // Letters and digits only, so nothing needs escaping in the QR text.
    private const string Alphabet = "abcdefghijkmnpqrstuvwxyzABCDEFGHJKLMNPQRSTUVWXYZ23456789";

    /// <summary>The format Android's Settings app parses.</summary>
    public string QrText => $"WIFI:T:ADB;S:{ServiceName};P:{Password};;";

    public static AdbPairingCode Create() =>
        new(
            $"slabcam-{RandomNumberGenerator.GetString(Alphabet, 8)}",
            RandomNumberGenerator.GetString(Alphabet, 12)
        );
}
