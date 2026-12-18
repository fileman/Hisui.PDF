using System.Globalization;

namespace Hisui.Pdf.Core.Tests;

/// <summary>
/// Wall-clock limits of the tests that check work stays linear or stops on cancellation (#82). They were chosen on a
/// developer machine; shared CI runners are several times slower, so there the limits are widened. Each limit still
/// sits well below the time the slow behaviour it guards against takes. HISUI_TEST_TIME_FACTOR sets the factor
/// explicitly; otherwise it is 3 where CI is set (GitHub Actions sets CI=true), 1 elsewhere.
/// </summary>
internal static class TimeLimit
{
    public static readonly double Factor = ReadFactor();

    public static TimeSpan Seconds(double seconds) => TimeSpan.FromSeconds(seconds * Factor);

    private static double ReadFactor()
    {
        if (double.TryParse(Environment.GetEnvironmentVariable("HISUI_TEST_TIME_FACTOR"), NumberStyles.Float,
                CultureInfo.InvariantCulture, out var f) && f > 0)
            return f;
        return Environment.GetEnvironmentVariable("CI") is { Length: > 0 } ci && !ci.Equals("false", StringComparison.OrdinalIgnoreCase) ? 3 : 1;
    }
}
