using System.Globalization;
using System.IO;

namespace Hisui.Pdf.App.Services;

/// <summary>
/// Joins the <c>--merge</c> and <c>--batch</c> launches that arrive close together into one operation: Explorer's
/// classic menu starts the app once per selected file, and single instance hands each launch to the running one.
/// Such an action waits <see cref="Window"/> after the last one of its kind; then all their files run as one action.
/// A merge joined from several launches takes its files by name (<see cref="NaturalNameComparer"/>, as Explorer sorts
/// them): the launches arrive in no set order. One launch with all the files keeps their order. A merge left with a
/// single file opens it instead. Every other action runs at once. Not thread-safe: call <see cref="Add"/> and let
/// <c>schedule</c> call back on one thread (the UI thread).
/// </summary>
/// <param name="schedule">Runs the callback once after the delay; disposing the result cancels it.</param>
/// <param name="run">Runs an action.</param>
public sealed class LaunchCoalescer(Func<TimeSpan, Action, IDisposable> schedule, Action<LaunchAction> run)
{
    /// <summary>How long a merge or batch launch waits for the next one of its kind.</summary>
    public static readonly TimeSpan Window = TimeSpan.FromMilliseconds(700);

    private readonly Dictionary<LaunchActionKind, (List<string> Files, int Launches, IDisposable Timer)> _pending = [];

    public void Add(LaunchAction action)
    {
        if (action.Kind is not (LaunchActionKind.Merge or LaunchActionKind.Batch))
        {
            run(action);
            return;
        }
        if (action.Files.Count == 0) return;

        var kind = action.Kind;
        List<string> files;
        var launches = 0;
        if (_pending.Remove(kind, out var pending))
        {
            pending.Timer.Dispose();
            (files, launches) = (pending.Files, pending.Launches);
        }
        else files = [];
        files.AddRange(action.Files);
        _pending[kind] = (files, launches + 1, schedule(Window, () => Flush(kind)));
    }

    private void Flush(LaunchActionKind kind)
    {
        if (!_pending.Remove(kind, out var pending)) return;
        if (kind != LaunchActionKind.Merge)
        {
            run(new LaunchAction(kind, pending.Files));
            return;
        }
        if (pending.Files.Count < 2)
        {
            run(new LaunchAction(LaunchActionKind.Open, pending.Files));
            return;
        }
        var files = pending.Launches > 1
            ? pending.Files.Order(NaturalNameComparer.Instance).ToList()
            : pending.Files;
        run(new LaunchAction(kind, files));
    }
}

/// <summary>
/// Orders paths by file name (without its extension first) as Explorer's default sort does: runs of digits compare by
/// value ("2" before "10"; "1" and "01" alike, fewer zeros first only when all else is equal), the text between them
/// case-insensitively in the current culture. Equal names fall back to the whole
/// path, ordinal and case-insensitive, then exact, so the order is total.
/// </summary>
public sealed class NaturalNameComparer : IComparer<string>
{
    public static readonly NaturalNameComparer Instance = new();

    public int Compare(string? x, string? y)
    {
        if (ReferenceEquals(x, y)) return 0;
        if (x is null) return -1;
        if (y is null) return 1;
        // The name without its extension first: "file" before "file2" whatever the dot after it compares as.
        var byStem = CompareNatural(Path.GetFileNameWithoutExtension(x), Path.GetFileNameWithoutExtension(y));
        if (byStem != 0) return byStem;
        var byName = CompareNatural(Path.GetFileName(x), Path.GetFileName(y));
        if (byName != 0) return byName;
        var byPath = string.Compare(x, y, StringComparison.OrdinalIgnoreCase);
        return byPath != 0 ? byPath : string.CompareOrdinal(x, y);
    }

    private static int CompareNatural(string a, string b)
    {
        var compare = CultureInfo.CurrentCulture.CompareInfo;
        int i = 0, j = 0, zeros = 0; // zeros: the first difference in leading zeros, the last word
        while (i < a.Length && j < b.Length)
        {
            var digitsA = char.IsAsciiDigit(a[i]);
            var digitsB = char.IsAsciiDigit(b[j]);
            if (digitsA != digitsB) return digitsA ? -1 : 1; // a number before text, as Explorer puts "1a" before "a1"
            var endA = Run(a, i, digitsA);
            var endB = Run(b, j, digitsB);
            int result;
            if (digitsA)
            {
                var valueA = a.AsSpan(i, endA - i).TrimStart('0');
                var valueB = b.AsSpan(j, endB - j).TrimStart('0');
                result = valueA.Length != valueB.Length ? valueA.Length.CompareTo(valueB.Length) : valueA.SequenceCompareTo(valueB);
                if (result == 0 && zeros == 0) zeros = (endA - i).CompareTo(endB - j); // same value: fewer zeros first, at the end
            }
            else result = compare.Compare(a, i, endA - i, b, j, endB - j, CompareOptions.IgnoreCase);
            if (result != 0) return Math.Sign(result);
            (i, j) = (endA, endB);
        }
        var rest = (a.Length - i).CompareTo(b.Length - j); // the shorter one, a prefix of the other, first
        return rest != 0 ? rest : Math.Sign(zeros);
    }

    private static int Run(string s, int start, bool digits)
    {
        var end = start;
        while (end < s.Length && char.IsAsciiDigit(s[end]) == digits) end++;
        return end;
    }
}
