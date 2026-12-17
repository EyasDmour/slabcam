using System.Diagnostics;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using SlabCam.Discovery;
using SlabCam.Models;

namespace SlabCam.ViewModels;

/// <summary>
/// Pairs a phone for wireless debugging: by its scanning a QR code, or by its pairing code.
/// Either way adb connects to the phone after pairing, so this waits for it to appear.
/// </summary>
public sealed partial class AdbPairingViewModel(IAdbDiscoveryService adb, Labels labels)
    : ObservableObject
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromSeconds(1);
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private CancellationToken _lifetime;
    private bool _paired;

    [ObservableProperty]
    public partial AdbPairingCode Code { get; private set; } = AdbPairingCode.Create();

    [ObservableProperty]
    public partial string Status { get; private set; } = labels.PairingWaiting;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PairWithCodeCommand))]
    public partial string Address { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PairWithCodeCommand))]
    public partial string PairingCode { get; set; } = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(PairWithCodeCommand))]
    public partial bool IsPairing { get; private set; }

    /// <summary>Raised once the newly paired phone is connected.</summary>
    public event Action? Paired;

    /// <summary>Watches the network for the phone until it is paired or <paramref name="ct"/> ends.</summary>
    public async Task RunAsync(CancellationToken ct)
    {
        _lifetime = ct;
        while (!_paired && await TryStepAsync(LookForPhoneAsync)) { }
    }

    // Both ways of pairing run through here: closing the dialog ends them quietly, and adb
    // missing shows as the status rather than an unhandled error.
    private async Task<bool> TryStepAsync(Func<CancellationToken, Task> step)
    {
        try
        {
            await step(_lifetime);
            return true;
        }
        catch (OperationCanceledException) when (_lifetime.IsCancellationRequested)
        {
            return false;
        }
        catch (FileNotFoundException ex)
        {
            Status = ex.Message;
            return false;
        }
    }

    private async Task LookForPhoneAsync(CancellationToken ct)
    {
        if (!IsPairing)
            await CheckNetworkAsync(ct);
        if (!_paired)
            await Task.Delay(PollInterval, ct);
    }

    private async Task CheckNetworkAsync(CancellationToken ct)
    {
        IReadOnlyList<MdnsService> pairing =
        [
            .. (await adb.ListMdnsServicesAsync(ct)).Where(s => s.Type == MdnsService.PairingType),
        ];
        if (pairing.FirstOrDefault(s => s.Name == Code.ServiceName) is { } scanned)
        {
            await PairAndConnectAsync(scanned.Address, Code.Password, ct);
            return;
        }
        // Another pairing service is a phone showing its pairing code: save typing its address.
        if (Address.Length == 0 && pairing.Count > 0)
            Address = pairing[0].Address;
    }

    [RelayCommand(CanExecute = nameof(CanPairWithCode))]
    private Task PairWithCodeAsync() =>
        TryStepAsync(ct => PairAndConnectAsync(Address.Trim(), PairingCode.Trim(), ct));

    private bool CanPairWithCode() =>
        !IsPairing && Address.Trim().Length > 0 && PairingCode.Trim().Length > 0;

    private async Task PairAndConnectAsync(string address, string secret, CancellationToken ct)
    {
        IsPairing = true;
        try
        {
            Status = labels.PairingInProgress;
            HashSet<string> before = ConnectedSerials(await adb.ListDevicesAsync(ct));
            (bool paired, string message) = await adb.PairAsync(address, secret, ct);
            if (!paired)
            {
                // The phone stops listening after a failed attempt, so offer a fresh code.
                Code = AdbPairingCode.Create();
                Status = string.Format(
                    labels.PairingFailed,
                    message.Length > 0 ? message : labels.PairingNoAnswer
                );
                return;
            }

            Status = labels.PairingConnecting;
            if (await WaitForNewPhoneAsync(before, ct))
            {
                _paired = true;
                Paired?.Invoke();
            }
            else
            {
                Status = labels.PairingNotConnected;
            }
        }
        finally
        {
            IsPairing = false;
        }
    }

    private async Task<bool> WaitForNewPhoneAsync(HashSet<string> before, CancellationToken ct)
    {
        long start = Stopwatch.GetTimestamp();
        while (true)
        {
            if (ConnectedSerials(await adb.ListDevicesAsync(ct)).Except(before).Any())
                return true;
            if (Stopwatch.GetElapsedTime(start) > ConnectTimeout)
                return false;
            await Task.Delay(PollInterval, ct);
        }
    }

    private static HashSet<string> ConnectedSerials(IEnumerable<DeviceInfo> devices) =>
        [.. devices.Where(d => d.State == "device").Select(d => d.Serial)];
}
