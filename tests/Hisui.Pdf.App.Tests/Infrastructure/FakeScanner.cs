using System.Buffers.Binary;
using System.Runtime.CompilerServices;
using Hisui.Pdf.App.Imaging;
using Hisui.Pdf.App.Services;

namespace Hisui.Pdf.App.Tests.Infrastructure;

/// <summary>
/// A scanner with no hardware: two devices, a flatbed that gives one sheet per scan and a feeder that gives
/// <see cref="FeederSheets"/>. Sheets are <see cref="SheetInches"/> bitmaps as a driver delivers them (uncompressed BMP,
/// 1 bit per pixel in black and white), stored through the app's own <see cref="ScanImageEncoder"/>.
/// </summary>
public sealed class FakeScanner : IScannerService
{
    /// <summary>Sheet size in inches: small, so tests stay fast, and unlike any standard page.</summary>
    public static readonly (double Width, double Height) SheetInches = (2, 3);

    public bool IsSupported => true;

    public List<ScannerDevice> Devices { get; } = [new("fake:flatbed-1", "Scanner di prova"), new("fake:flatbed-2", "Secondo scanner")];

    /// <summary>Sheets in the feeder; 0 = empty (the scan fails as a driver does).</summary>
    public int FeederSheets { get; set; } = 3;

    /// <summary>When set: thrown after this many sheets of a scan were given (a jam mid-stack).</summary>
    public (int AfterSheets, ScanException Error)? Failure { get; set; }

    /// <summary>Every scan asked, in order.</summary>
    public List<(ScannerDevice Device, ScanSettings Settings)> Scans { get; } = [];

    public Task<IReadOnlyList<ScannerDevice>> ListDevicesAsync(CancellationToken ct = default) =>
        Task.FromResult<IReadOnlyList<ScannerDevice>>(Devices.ToList());

    public async IAsyncEnumerable<ScannedPage> ScanAsync(ScannerDevice device, ScanSettings settings,
        [EnumeratorCancellation] CancellationToken ct = default)
    {
        Scans.Add((device, settings));
        var sheets = settings.Source == ScanSource.Feeder ? FeederSheets : 1;
        if (sheets == 0) throw new ScanException(ScanError.NoPaper, "The feeder is empty.");
        for (var i = 0; i < sheets; i++)
        {
            if (Failure is { } failure && failure.AfterSheets == i) throw failure.Error;
            await Task.Yield(); // pages arrive one at a time, as from a device
            ct.ThrowIfCancellationRequested();
            yield return ScanImageEncoder.FromBitmap(Sheet(settings, i), settings.Color, settings.Dpi);
        }
    }

    /// <summary>A BMP of the sheet at the scan's resolution: 1 bit per pixel in black and white, else 24.</summary>
    public static byte[] Sheet(ScanSettings settings, int index = 0, bool withResolution = true)
    {
        var width = (int)(SheetInches.Width * settings.Dpi);
        var height = (int)(SheetInches.Height * settings.Dpi);
        return settings.Color == ScanColorMode.BlackAndWhite
            ? Bmp(width, height, 1, settings.Dpi, withResolution, (x, y) => ((x / 16) + (y / 16) + index) % 2 == 0 ? (byte)1 : (byte)0)
            : Bmp(width, height, 24, settings.Dpi, withResolution, (x, y) => (byte)((x + y + (index * 40)) % 256));
    }

    private static byte[] Bmp(int width, int height, int bits, int dpi, bool withResolution, Func<int, int, byte> pixel)
    {
        var palette = bits == 1 ? 8 : 0;
        var stride = ((width * bits) + 31) / 32 * 4;
        var offset = 14 + 40 + palette;
        var bmp = new byte[offset + (stride * height)];
        bmp[0] = (byte)'B';
        bmp[1] = (byte)'M';
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(2), bmp.Length);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(10), offset);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(14), 40);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(18), width);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(22), height); // bottom-up
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(26), 1);
        BinaryPrimitives.WriteInt16LittleEndian(bmp.AsSpan(28), (short)bits);
        BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(34), stride * height);
        if (withResolution)
        {
            var perMetre = (int)Math.Round(dpi / 0.0254);
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(38), perMetre);
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(42), perMetre);
        }
        if (bits == 1)
        {
            BinaryPrimitives.WriteInt32LittleEndian(bmp.AsSpan(46), 2);
            bmp.AsSpan(14 + 40 + 4, 3).Fill(0xFF); // palette: black, white
        }
        for (var y = 0; y < height; y++)
        {
            var row = bmp.AsSpan(offset + (y * stride), stride);
            for (var x = 0; x < width; x++)
            {
                var value = pixel(x, y);
                if (bits == 1) { if (value != 0) row[x / 8] |= (byte)(0x80 >> (x % 8)); }
                else { row[x * 3] = value; row[(x * 3) + 1] = (byte)(255 - value); row[(x * 3) + 2] = 128; }
            }
        }
        return bmp;
    }
}
