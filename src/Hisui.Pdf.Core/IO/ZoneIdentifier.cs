using System.Runtime.Versioning;
using System.Text;

namespace Hisui.Pdf.Core.IO;

/// <summary>
/// Windows' Mark of the Web: the "Zone.Identifier" alternate data stream that records where a file came from (written
/// by browsers and mail clients). A file saved out of a downloaded document carries its zone on, so SmartScreen, Office
/// Protected View and the macro block treat it as downloaded too. NTFS (and ReFS) only; other volumes have no streams.
/// Blocking I/O: call off the UI thread.
/// </summary>
public static class ZoneIdentifier
{
    private const string StreamName = ":Zone.Identifier";

    // A zone stream is a few lines of text; anything bigger is not one.
    private const int MaxLength = 64 * 1024;

    /// <summary>The zone stream of <paramref name="path"/>; null when it has none (or its volume has no streams).</summary>
    [SupportedOSPlatform("windows")]
    public static string? Read(string path)
    {
        try
        {
            using var stream = new FileStream(path + StreamName, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
            if (stream.Length > MaxLength) return null;
            using var reader = new StreamReader(stream, Encoding.UTF8);
            var text = reader.ReadToEnd();
            return text.Contains("ZoneId=", StringComparison.OrdinalIgnoreCase) ? text : null;
        }
        catch (Exception ex) when (ex is FileNotFoundException or DirectoryNotFoundException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return null; // no stream, or a volume or share without streams: nothing to carry on
        }
    }

    /// <summary>Gives <paramref name="target"/> the zone stream of <paramref name="source"/>. False (and nothing written)
    /// when the source has none; writing errors are thrown for the caller to log.</summary>
    [SupportedOSPlatform("windows")]
    public static bool Copy(string source, string target)
    {
        if (Read(source) is not { } zone) return false;
        Write(target, zone);
        return true;
    }

    /// <summary>Gives <paramref name="target"/> the zone stream <paramref name="zone"/> (as <see cref="Read"/> returned it);
    /// writing errors are thrown for the caller to log.</summary>
    [SupportedOSPlatform("windows")]
    public static void Write(string target, string zone) => File.WriteAllText(target + StreamName, zone, new UTF8Encoding(false));

    /// <summary>The ZoneId a zone stream gives (0 this computer, 1 intranet, 2 trusted, 3 internet, 4 restricted); null
    /// when it gives none that can be read.</summary>
    public static int? ZoneId(string? zone)
    {
        if (zone is null) return null;
        foreach (var line in zone.Split('\n'))
        {
            var text = line.Trim();
            if (text.StartsWith("ZoneId=", StringComparison.OrdinalIgnoreCase) &&
                int.TryParse(text.AsSpan(7), System.Globalization.NumberStyles.None, System.Globalization.CultureInfo.InvariantCulture, out var id))
                return id;
        }
        return null;
    }

    /// <summary>Of several zone streams, the one that trusts least (highest ZoneId; one whose ZoneId can't be read counts
    /// as the internet zone); null when none is given.</summary>
    public static string? MostRestrictive(IEnumerable<string?> zones)
    {
        string? result = null;
        var worst = -1;
        foreach (var zone in zones)
        {
            if (zone is null) continue;
            var id = ZoneId(zone) ?? 3;
            if (id > worst)
            {
                worst = id;
                result = zone;
            }
        }
        return result;
    }
}
