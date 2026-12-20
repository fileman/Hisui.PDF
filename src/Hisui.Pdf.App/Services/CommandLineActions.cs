namespace Hisui.Pdf.App.Services;

/// <summary>What a command-line switch does to the files after it.</summary>
public enum LaunchActionKind { Open, Convert, Merge, Compress, Ocr, PdfA, Print, Batch }

/// <summary>One switch of a launch and the files it applies to (<see cref="Format"/>: the <c>--convert</c> value).</summary>
public sealed record LaunchAction(LaunchActionKind Kind, IReadOnlyList<string> Files, string? Format = null);

/// <summary>
/// Reads the app's command line (the shared contract with the Explorer menu): an action switch applies to every file
/// after it, until the next switch; files before any switch are opened. <c>--convert</c> takes a format
/// (<see cref="ConvertFormats"/>). An unknown switch, or <c>--convert</c> with a missing or unknown format, is ignored
/// (reported to <c>ignored</c>) and the files after it are opened: a switch or its value is never taken for a file, and
/// a mistyped switch never runs another action. A file argument without a .pdf extension (any case) is ignored and
/// reported too. A <c>--</c> argument (<see cref="EndOfOptions"/>) ends the switches: every argument after it is a file
/// for the action in force (a file named "--compress.pdf" from a shell glob is not a switch). Parsing only: nothing
/// here reads a file.
/// </summary>
public static class CommandLineActions
{
    /// <summary>The <c>--convert</c> formats (lower case).</summary>
    public static readonly IReadOnlyList<string> ConvertFormats = ["docx", "txt", "png", "xlsx", "pptx"];

    private static readonly Dictionary<string, LaunchActionKind> Switches = new(StringComparer.OrdinalIgnoreCase)
    {
        ["--convert"] = LaunchActionKind.Convert,
        ["--merge"] = LaunchActionKind.Merge,
        ["--compress"] = LaunchActionKind.Compress,
        ["--ocr"] = LaunchActionKind.Ocr,
        ["--pdfa"] = LaunchActionKind.PdfA,
        ["--print"] = LaunchActionKind.Print,
        ["--batch"] = LaunchActionKind.Batch,
    };

    /// <summary>Ends the switches: every argument after it is a file, even one named like a switch.</summary>
    public const string EndOfOptions = "--";

    private static bool IsSwitch(string arg) => arg.StartsWith("--", StringComparison.Ordinal);

    /// <summary>A file argument counts only with a .pdf extension (any case); any other is ignored, for every
    /// switch and for a plain open.</summary>
    private static bool IsPdf(string arg) => arg.TrimEnd().EndsWith(".pdf", StringComparison.OrdinalIgnoreCase);

    /// <summary>The actions of <paramref name="args"/> in order; a switch with no file after it yields none.</summary>
    public static IReadOnlyList<LaunchAction> Parse(IReadOnlyList<string> args, Action<string>? ignored = null)
    {
        var actions = new List<LaunchAction>();
        var kind = LaunchActionKind.Open;
        string? format = null;
        List<string>? files = null;

        void Close()
        {
            if (files is { Count: > 0 }) actions.Add(new LaunchAction(kind, files, format));
            files = null;
        }

        var optionsEnded = false;
        for (var i = 0; i < args.Count; i++)
        {
            var arg = args[i];
            if (string.IsNullOrWhiteSpace(arg)) continue;
            if (!optionsEnded && arg == EndOfOptions)
            {
                optionsEnded = true; // the action so far goes on, for files whose names may start with "--"
                continue;
            }
            if (optionsEnded || !IsSwitch(arg))
            {
                // Explorer's classic menu launches a verb once per selected item, PDF or not: only PDFs count.
                if (IsPdf(arg)) (files ??= []).Add(arg);
                else ignored?.Invoke(arg);
                continue;
            }

            Close();
            (kind, format) = (LaunchActionKind.Open, null); // an ignored switch opens what follows it
            if (!Switches.TryGetValue(arg, out var next))
            {
                ignored?.Invoke(arg);
                continue;
            }
            if (next == LaunchActionKind.Convert)
            {
                // The value is taken even when unknown (never a file), unless it is the next switch.
                var value = i + 1 < args.Count && !IsSwitch(args[i + 1]) ? args[++i] : null;
                var known = value is null ? null : ConvertFormats.FirstOrDefault(f => f.Equals(value, StringComparison.OrdinalIgnoreCase));
                if (known is null)
                {
                    ignored?.Invoke(value is null ? arg : $"{arg} {value}");
                    continue;
                }
                format = known;
            }
            kind = next;
        }
        Close();
        return actions;
    }

    /// <summary>True when an action opens a file in a tab (open, convert, print): the startup marks then wait for its
    /// first page.</summary>
    public static bool OpensPage(IEnumerable<LaunchAction> actions) =>
        actions.Any(a => a.Kind is (LaunchActionKind.Open or LaunchActionKind.Convert or LaunchActionKind.Print) && a.Files.Count > 0);

    /// <summary>True when <paramref name="args"/>[<paramref name="index"/>] is the value of a <c>--convert</c> before it,
    /// not a file (single instance forwards files as absolute paths, never a switch value).</summary>
    public static bool IsSwitchValue(IReadOnlyList<string> args, int index) =>
        index > 0 && string.Equals(args[index - 1], "--convert", StringComparison.OrdinalIgnoreCase) && !IsSwitch(args[index])
        && !args.Take(index - 1).Contains(EndOfOptions); // after "--" that "--convert" is a file name
}
