namespace Hisui.Pdf.App.Services;

/// <summary>Where the scanner takes the sheet from.</summary>
public enum ScanSource
{
    /// <summary>The glass: one page per scan.</summary>
    Flatbed,

    /// <summary>The document feeder: every sheet loaded, one page each.</summary>
    Feeder,
}

public enum ScanColorMode { Color, Grayscale, BlackAndWhite }

/// <summary>A scanner as the system lists it: <paramref name="Id"/> names it to the driver, <paramref name="Name"/> to the user.</summary>
public sealed record ScannerDevice(string Id, string Name);

/// <param name="Dpi">Resolution on both axes.</param>
public sealed record ScanSettings(ScanSource Source, ScanColorMode Color, int Dpi)
{
    /// <summary>Resolutions offered (every scanner in use takes these; a driver refusing one says so).</summary>
    public static readonly IReadOnlyList<int> Resolutions = [75, 100, 150, 200, 300, 600];

    public static ScanSettings Default { get; } = new(ScanSource.Flatbed, ScanColorMode.Color, 200);
}

/// <summary>One page as scanned: an image file in memory (BMP, JPEG or PNG) that carries its resolution, so the page made
/// from it has the size of the sheet.</summary>
public sealed record ScannedPage(byte[] Image);

public enum ScanError
{
    /// <summary>Scanning is not available on this system (no implementation, or the system's scanning service is missing).</summary>
    Unavailable,
    /// <summary>The feeder is empty.</summary>
    NoPaper,
    /// <summary>The device is off or unplugged.</summary>
    Offline,
    /// <summary>The device is in use or warming up.</summary>
    Busy,
    PaperJam,
    CoverOpen,
    /// <summary>The device has no such source (a feeder asked of a flatbed-only scanner).</summary>
    SourceUnavailable,
    /// <summary>Anything else: see the detail.</summary>
    Failed,
}

/// <summary>A scan that could not be made; <see cref="Detail"/> is the driver's own words (technical, not localized).</summary>
public sealed class ScanException(ScanError reason, string detail, Exception? inner = null) : Exception(detail, inner)
{
    public ScanError Reason { get; } = reason;
    public string Detail { get; } = detail;
}

/// <summary>
/// Access to the scanners of the machine. The Windows implementation is <c>WiaScannerService</c> (Windows Image
/// Acquisition); where there is none, <see cref="UnsupportedScannerService"/> says so through <see cref="IsSupported"/>
/// and the command is disabled with a message. Tests use a fake device.
/// </summary>
public interface IScannerService
{
    /// <summary>False where the platform has no implementation: nothing else is to be called then.</summary>
    bool IsSupported { get; }

    /// <summary>The scanners installed (connected or not: a device that is off fails when scanned).</summary>
    /// <exception cref="ScanException">The system's scanning service can't be reached.</exception>
    Task<IReadOnlyList<ScannerDevice>> ListDevicesAsync(CancellationToken ct = default);

    /// <summary>
    /// Scans with <paramref name="settings"/> and gives each page as soon as it is read: one from the flatbed, every sheet
    /// loaded from the feeder. Cancelling stops before the next sheet (a sheet being read is finished); the pages already
    /// given stay good.
    /// </summary>
    /// <exception cref="ScanException">Thrown while enumerating: the device can't scan (the pages given before it stay good).</exception>
    IAsyncEnumerable<ScannedPage> ScanAsync(ScannerDevice device, ScanSettings settings, CancellationToken ct = default);
}

/// <summary>The scanner service of a platform with no implementation.</summary>
public sealed class UnsupportedScannerService : IScannerService
{
    public bool IsSupported => false;

    public Task<IReadOnlyList<ScannerDevice>> ListDevicesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ScannerDevice>>([]);

    public async IAsyncEnumerable<ScannedPage> ScanAsync(ScannerDevice device, ScanSettings settings,
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct = default)
    {
        await Task.CompletedTask;
        throw new ScanException(ScanError.Unavailable, "Scanning is not implemented on this platform.");
#pragma warning disable CS0162 // an iterator needs a yield
        yield break;
#pragma warning restore CS0162
    }
}
