using System.Globalization;
using System.Runtime.Versioning;
using System.Text;

namespace Hisui.Pdf.Core.IO;

/// <summary>
/// Windows' Mark of the Web: the "Zone.Identifier" alternate data stream that records where a file came from (written
/// by browsers and mail clients). A file saved out of a downloaded document carries its zone on, so SmartScreen, Office
/// Protected View and the macro block treat it as downloaded too. NTFS (and ReFS) only; other volumes have no streams.
/// Only the zone number is carried: what is written is always a stream rebuilt from it (<see cref="Format"/>), never the
/// source's text, so its HostUrl / ReferrerUrl (signed links included) or anything else in it don't travel with the
/// files made from it. Blocking I/O: call off the UI thread.
/// </summary>
public static class ZoneIdentifier
{
    private const string StreamName = ":Zone.Identifier";

    // A zone stream is a few lines of text: characters read of one, at most (the rest is never looked at).
    internal const int MaxLength = 64 * 1024;

    // Win32 errors of a stream that is there but held by another handle.
    private const int ErrorSharingViolation = 32;
    private const int ErrorLockViolation = 33;

    /// <summary>The internet zone: what a zone stream that can't be read counts as.</summary>
    public const int Internet = 3;

    /// <summary>The restricted-sites zone, the most restrictive standard one: higher numbers count as it.</summary>
    public const int Restricted = 4;

    /// <summary>
    /// The zone of <paramref name="path"/>; null when it has no zone stream (or its volume or share has no streams, or the
    /// file can't be opened). A stream that is there counts as at least <see cref="Internet"/> whenever it can't be read as
    /// a lower zone (fail closed: see <see cref="Read(Stream)"/>), also when another handle holds it or reading it fails
    /// part-way. Never throws for I/O.
    /// </summary>
    [SupportedOSPlatform("windows")]
    public static int? Read(string path)
    {
        FileStream stream;
        try
        {
            stream = new FileStream(path + StreamName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        }
        catch (IOException ex) when ((ex.HResult & 0xFFFF) is ErrorSharingViolation or ErrorLockViolation)
        {
            return Internet; // there, but held by a writer: nothing says it is less
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null; // no stream, or a volume or share without streams: nothing to carry on
        }
        using (stream)
        {
            try { return Read(stream); }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return Internet; }
        }
    }

    /// <summary>
    /// The zone a zone stream's content gives. Only its first <see cref="MaxLength"/> characters are read (browsers write
    /// ZoneId before HostUrl / ReferrerUrl, so a long URL can't hide it). Fail closed: content with no ZoneId in its
    /// [ZoneTransfer] section (see <see cref="ZoneId"/>), empty content included, counts as <see cref="Internet"/>, and
    /// so does longer content whose ZoneId reads lower (it is not a stream Windows wrote).
    /// </summary>
    internal static int Read(Stream stream)
    {
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true, bufferSize: 4096, leaveOpen: true);
        var buffer = new char[MaxLength + 1];
        var length = reader.ReadBlock(buffer, 0, buffer.Length);
        var zone = ZoneId(new string(buffer, 0, Math.Min(length, MaxLength))) ?? Internet;
        return length > MaxLength ? Math.Max(zone, Internet) : zone;
    }

    /// <summary>Gives <paramref name="target"/> the zone of <paramref name="source"/> (rebuilt: see <see cref="Format"/>).
    /// False (and nothing written) when the source has none; writing errors are thrown for the caller to log.</summary>
    [SupportedOSPlatform("windows")]
    public static bool Copy(string source, string target)
    {
        if (Read(source) is not { } zone) return false;
        Write(target, zone);
        return true;
    }

    /// <summary>Gives <paramref name="target"/> the zone stream <see cref="Format"/>(<paramref name="zoneId"/>), replacing
    /// any it had; writing errors are thrown for the caller to log.</summary>
    [SupportedOSPlatform("windows")]
    public static void Write(string target, int zoneId) =>
        File.WriteAllText(target + StreamName, Format(zoneId), new UTF8Encoding(false));

    /// <summary>The zone stream written for <paramref name="zoneId"/>: the [ZoneTransfer] section with ZoneId only.</summary>
    public static string Format(int zoneId) => $"[ZoneTransfer]\r\nZoneId={Normalize(zoneId)}\r\n";

    /// <summary>A zone number from outside (a stored one) as a standard zone: above <see cref="Restricted"/> counts as
    /// restricted, below 0 (no zone at all) as <see cref="Internet"/>.</summary>
    public static int Normalize(int zoneId) => zoneId < 0 ? Internet : Math.Min(zoneId, Restricted);

    /// <summary>
    /// The ZoneId of a zone stream (0 this computer, 1 intranet, 2 trusted, 3 internet, 4 restricted), read as Windows
    /// reads it: the first ZoneId key of the [ZoneTransfer] section, names in any case, spaces around names and values
    /// allowed. A key outside that section counts for nothing; a value in it that is not a number counts as
    /// <see cref="Internet"/>, one above <see cref="Restricted"/> as restricted. Null when the section has no ZoneId.
    /// </summary>
    public static int? ZoneId(string? zone)
    {
        if (zone is null) return null;
        var inSection = false;
        foreach (var raw in zone.Split('\n'))
        {
            var line = raw.Trim();
            if (line.StartsWith('['))
            {
                var end = line.IndexOf(']');
                inSection = end > 0 && line[1..end].Trim().Equals("ZoneTransfer", StringComparison.OrdinalIgnoreCase);
                continue;
            }
            if (!inSection) continue;
            var equals = line.IndexOf('=');
            if (equals <= 0 || !line[..equals].Trim().Equals("ZoneId", StringComparison.OrdinalIgnoreCase)) continue;
            return int.TryParse(line[(equals + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var id)
                ? Math.Min(id, Restricted)
                : Internet;
        }
        return null;
    }

    /// <summary>Of several zones, the one that trusts least (the highest); null when none is given.</summary>
    public static int? MostRestrictive(IEnumerable<int?> zones)
    {
        int? result = null;
        foreach (var zone in zones)
            if (zone is { } id && (result is null || id > result)) result = id;
        return result;
    }
}
