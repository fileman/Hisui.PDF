using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using Hisui.Pdf.App.Imaging;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.Services;

/// <summary>
/// Scanners through Windows Image Acquisition, by its automation library (wiaaut.dll, part of Windows): late-bound COM,
/// so no interop assembly and no package. Every call runs on a thread of its own in a single-threaded apartment, as the
/// library asks; a page is read as an uncompressed bitmap (the one format every WIA driver gives) and stored by
/// <see cref="ScanImageEncoder"/>.
/// </summary>
[SupportedOSPlatform("windows")]
public sealed class WiaScannerService(ILogger<WiaScannerService> log) : IScannerService
{
    private const string BmpFormat = "{B96B3CAB-0728-11D3-9D7B-0000F81EF32E}";
    private const int ScannerDeviceType = 1;

    // Device properties.
    private const int HorizontalBedSize = 3074, VerticalBedSize = 3075, HorizontalSheetFeedSize = 3076, VerticalSheetFeedSize = 3077;
    private const int DocumentHandlingCapabilities = 3086, DocumentHandlingSelect = 3088, Pages = 3096;
    private const int FeederFlag = 1, FlatbedFlag = 2;

    // Item properties.
    private const int CurrentIntent = 6146, HorizontalResolution = 6147, VerticalResolution = 6148;
    private const int HorizontalStart = 6149, VerticalStart = 6150, HorizontalExtent = 6151, VerticalExtent = 6152;
    private const int IntentColor = 1, IntentGrayscale = 2, IntentText = 4;

    /// <summary>A feeder that never reports itself empty stops here.</summary>
    private const int MaxFeederPages = 500;

    public bool IsSupported => true;

    public Task<IReadOnlyList<ScannerDevice>> ListDevicesAsync(CancellationToken ct = default) =>
        RunStaAsync<IReadOnlyList<ScannerDevice>>(() =>
        {
            var devices = new List<ScannerDevice>();
            var infos = Get(CreateManager(), "DeviceInfos")!;
            var count = Convert.ToInt32(Get(infos, "Count"));
            for (var i = 1; i <= count; i++) // WIA collections are 1-based
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var info = Get(infos, "Item", i)!;
                    if (Convert.ToInt32(Get(info, "Type")) != ScannerDeviceType) continue;
                    var id = Convert.ToString(Get(info, "DeviceID")) ?? "";
                    if (id.Length == 0) continue;
                    devices.Add(new ScannerDevice(id, DeviceName(info) ?? id));
                }
                catch (Exception ex) when (Unwrap(ex) is COMException com)
                {
                    log.LogWarning(com, "WIA device {Index} could not be read", i); // one broken driver doesn't hide the others
                }
            }
            return devices;
        });

    public async IAsyncEnumerable<ScannedPage> ScanAsync(ScannerDevice device, ScanSettings settings,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        var pages = Channel.CreateUnbounded<ScannedPage>(new UnboundedChannelOptions { SingleReader = true, SingleWriter = true });
        _ = RunStaAsync(() =>
        {
            Scan(device, settings, pages.Writer, ct);
            return true;
        }).ContinueWith(t => pages.Writer.TryComplete(t.Exception?.GetBaseException()), TaskScheduler.Default);

        // The channel ends with the scan thread: a cancel is seen there before the next sheet, never mid-read here.
        await foreach (var page in pages.Reader.ReadAllAsync(CancellationToken.None))
            yield return page;
        ct.ThrowIfCancellationRequested();
    }

    private void Scan(ScannerDevice device, ScanSettings settings, ChannelWriter<ScannedPage> pages, CancellationToken ct)
    {
        object? connected = null, item = null;
        try
        {
            connected = Connect(device);
            var deviceProperties = Get(connected, "Properties")!;
            var feeder = settings.Source == ScanSource.Feeder;
            var capabilities = ReadInt(deviceProperties, DocumentHandlingCapabilities);
            if (feeder && capabilities is { } caps && (caps & FeederFlag) == 0)
                throw new ScanException(ScanError.SourceUnavailable, "The device reports no document feeder.");
            // A flatbed-only device has no such property, or refuses to write it: it scans from the glass anyway.
            var selected = TrySet(deviceProperties, DocumentHandlingSelect, feeder ? FeederFlag : FlatbedFlag);
            if (feeder && !selected && capabilities is null)
                throw new ScanException(ScanError.SourceUnavailable, "The device does not let the document feeder be selected.");
            if (feeder) TrySet(deviceProperties, Pages, 1); // one sheet per transfer: each is given as soon as it is read

            var items = Get(connected, "Items")!;
            if (Convert.ToInt32(Get(items, "Count")) < 1) throw new ScanException(ScanError.Failed, "The device exposes no scan item.");
            item = Get(items, "Item", 1)!;
            var properties = Get(item, "Properties")!;

            // The intent first: a driver resets the resolution when it changes.
            TrySet(properties, CurrentIntent, settings.Color switch
            {
                ScanColorMode.Grayscale => IntentGrayscale,
                ScanColorMode.BlackAndWhite => IntentText,
                _ => IntentColor,
            });
            var resolutionSet = TrySet(properties, HorizontalResolution, settings.Dpi) & TrySet(properties, VerticalResolution, settings.Dpi);
            if (!resolutionSet) log.LogWarning("WIA device {Device} refused {Dpi} DPI; scanning at its own resolution", device.Name, settings.Dpi);
            var dpi = ReadInt(properties, HorizontalResolution) is > 0 and var actual ? actual : settings.Dpi;

            // The scan area is in pixels and keeps its old count when the resolution changes (a quarter of the sheet at
            // twice the resolution): set to the whole bed, or the feeder's sheet, at this resolution.
            var width = ReadInt(deviceProperties, feeder ? HorizontalSheetFeedSize : HorizontalBedSize) ?? ReadInt(deviceProperties, HorizontalBedSize);
            var height = ReadInt(deviceProperties, feeder ? VerticalSheetFeedSize : VerticalBedSize) ?? ReadInt(deviceProperties, VerticalBedSize);
            if (width is > 0 && height is > 0) // thousandths of an inch
            {
                TrySet(properties, HorizontalStart, 0);
                TrySet(properties, VerticalStart, 0);
                TrySet(properties, HorizontalExtent, (int)((long)width.Value * dpi / 1000));
                TrySet(properties, VerticalExtent, (int)((long)height.Value * dpi / 1000));
            }

            for (var page = 0; page < (feeder ? MaxFeederPages : 1); page++)
            {
                ct.ThrowIfCancellationRequested();
                object image;
                try
                {
                    image = Call(item, "Transfer", BmpFormat)!;
                }
                catch (Exception ex) when (page > 0 && Unwrap(ex) is COMException { HResult: WiaErrorPaperEmpty })
                {
                    break; // the feeder ran out after at least one sheet: done
                }
                var data = (byte[])Get(Get(image, "FileData")!, "BinaryData")!;
                Release(image);
                pages.TryWrite(ScanImageEncoder.FromBitmap(data, settings.Color, dpi));
            }
        }
        catch (Exception ex) when (Unwrap(ex) is COMException com)
        {
            log.LogWarning(com, "WIA scan on {Device} failed", device.Name);
            throw new ScanException(ReasonOf(com.HResult), $"{com.Message} (0x{com.HResult:X8})", com);
        }
        finally
        {
            // Released now, not at some later collection: the device stays locked while a reference lives.
            Release(item);
            Release(connected);
        }
    }

    private static object CreateManager()
    {
        var type = Type.GetTypeFromProgID("WIA.DeviceManager");
        if (type is null || Activator.CreateInstance(type) is not { } manager)
            throw new ScanException(ScanError.Unavailable, "Windows Image Acquisition is not installed on this system.");
        return manager;
    }

    private static object Connect(ScannerDevice device)
    {
        var infos = Get(CreateManager(), "DeviceInfos")!;
        var count = Convert.ToInt32(Get(infos, "Count"));
        for (var i = 1; i <= count; i++)
        {
            var info = Get(infos, "Item", i)!;
            if (string.Equals(Convert.ToString(Get(info, "DeviceID")), device.Id, StringComparison.OrdinalIgnoreCase))
                return Call(info, "Connect")!;
        }
        throw new ScanException(ScanError.Offline, "The device is no longer listed.");
    }

    private static string? DeviceName(object info)
    {
        try
        {
            var name = Convert.ToString(Get(Get(Get(info, "Properties")!, "Item", "Name")!, "Value"));
            return string.IsNullOrWhiteSpace(name) ? null : name;
        }
        catch (Exception ex) when (Unwrap(ex) is COMException or ArgumentException)
        {
            return null;
        }
    }

    // ── WIA errors (wiadef.h) ────────────────────────────────────────────────

    private const int WiaErrorPaperJam = unchecked((int)0x80210002), WiaErrorPaperEmpty = unchecked((int)0x80210003),
        WiaErrorPaperProblem = unchecked((int)0x80210004), WiaErrorOffline = unchecked((int)0x80210005),
        WiaErrorBusy = unchecked((int)0x80210006), WiaErrorWarmingUp = unchecked((int)0x80210007),
        WiaErrorDeviceCommunication = unchecked((int)0x8021000A), WiaErrorDeviceLocked = unchecked((int)0x8021000D),
        WiaErrorCoverOpen = unchecked((int)0x80210016), WiaServiceStopped = unchecked((int)0x80210064);

    private static ScanError ReasonOf(int hresult) => hresult switch
    {
        WiaErrorPaperEmpty => ScanError.NoPaper,
        WiaErrorPaperJam or WiaErrorPaperProblem => ScanError.PaperJam,
        WiaErrorOffline or WiaErrorDeviceCommunication => ScanError.Offline,
        WiaErrorBusy or WiaErrorWarmingUp or WiaErrorDeviceLocked => ScanError.Busy,
        WiaErrorCoverOpen => ScanError.CoverOpen,
        WiaServiceStopped => ScanError.Unavailable,
        _ => ScanError.Failed,
    };

    // ── Late-bound COM ───────────────────────────────────────────────────────

    private static object? Get(object target, string name, params object?[] args) =>
        target.GetType().InvokeMember(name, BindingFlags.GetProperty, null, target, args);

    private static object? Call(object target, string name, params object?[] args) =>
        target.GetType().InvokeMember(name, BindingFlags.InvokeMethod, null, target, args);

    /// <summary>The property with WIA id <paramref name="id"/> in a Properties collection, or null.</summary>
    private static object? Find(object properties, int id)
    {
        var count = Convert.ToInt32(Get(properties, "Count"));
        for (var i = 1; i <= count; i++)
        {
            var property = Get(properties, "Item", i)!;
            if (Convert.ToInt32(Get(property, "PropertyID")) == id) return property;
        }
        return null;
    }

    private static int? ReadInt(object properties, int id)
    {
        try
        {
            return Find(properties, id) is { } property ? Convert.ToInt32(Get(property, "Value")) : null;
        }
        catch (Exception ex) when (Unwrap(ex) is COMException or InvalidCastException or FormatException or OverflowException)
        {
            return null;
        }
    }

    /// <summary>Writes a property; false when the device has none or refuses the value (a driver takes what it supports).</summary>
    private static bool TrySet(object properties, int id, int value)
    {
        try
        {
            if (Find(properties, id) is not { } property) return false;
            property.GetType().InvokeMember("Value", BindingFlags.SetProperty, null, property, [value]);
            return true;
        }
        catch (Exception ex) when (Unwrap(ex) is COMException or ArgumentException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static Exception Unwrap(Exception ex) =>
        ex is TargetInvocationException { InnerException: { } inner } ? Unwrap(inner) : ex;

    private static void Release(object? com)
    {
        if (com is not null && Marshal.IsComObject(com)) Marshal.FinalReleaseComObject(com);
    }

    /// <summary>Runs <paramref name="work"/> on a new single-threaded-apartment thread. A <see cref="ScanException"/>
    /// comes out as it is, a COM failure as a <see cref="ScanException"/>.</summary>
    private static Task<T> RunStaAsync<T>(Func<T> work)
    {
        var done = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        var thread = new Thread(() =>
        {
            try
            {
                done.SetResult(work());
            }
            catch (OperationCanceledException ex)
            {
                done.SetCanceled(ex.CancellationToken);
            }
            catch (Exception ex) when (Unwrap(ex) is COMException com)
            {
                done.SetException(new ScanException(ReasonOf(com.HResult), $"{com.Message} (0x{com.HResult:X8})", com));
            }
            catch (Exception ex)
            {
                done.SetException(Unwrap(ex));
            }
        }) { IsBackground = true, Name = "WIA scan" };
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        return done.Task;
    }
}
