using Hisui.Pdf.App.Services;
using Xunit;

namespace Hisui.Pdf.App.Tests;

/// <summary>LaunchCoalescer: Explorer's classic menu starts the app once per selected file and single instance forwards
/// each launch; the merge and batch launches that arrive together must run as one operation. The clock is a fake:
/// <see cref="FakeScheduler.Elapse"/> fires what is due.</summary>
public class LaunchCoalescerTests
{
    private sealed class FakeScheduler
    {
        private readonly List<Entry> _entries = [];
        public TimeSpan Now { get; private set; }

        public IReadOnlyList<TimeSpan> Delays => _entries.Select(e => e.Delay).ToList();

        public IDisposable Schedule(TimeSpan delay, Action callback)
        {
            var entry = new Entry(Now + delay, delay, callback);
            _entries.Add(entry);
            return entry;
        }

        public void Elapse(TimeSpan by)
        {
            Now += by;
            foreach (var due in _entries.Where(e => !e.Cancelled && !e.Fired && e.At <= Now).ToList())
            {
                due.Fired = true;
                due.Callback();
            }
        }

        private sealed class Entry(TimeSpan at, TimeSpan delay, Action callback) : IDisposable
        {
            public TimeSpan At { get; } = at;
            public TimeSpan Delay { get; } = delay;
            public Action Callback { get; } = callback;
            public bool Cancelled { get; private set; }
            public bool Fired { get; set; }
            public void Dispose() => Cancelled = true;
        }
    }

    private static readonly TimeSpan Short = TimeSpan.FromMilliseconds(200);

    private static (LaunchCoalescer Coalescer, FakeScheduler Clock, List<LaunchAction> Ran) Make()
    {
        var clock = new FakeScheduler();
        var ran = new List<LaunchAction>();
        return (new LaunchCoalescer(clock.Schedule, ran.Add), clock, ran);
    }

    private static LaunchAction Merge(params string[] files) => new(LaunchActionKind.Merge, files);
    private static LaunchAction Batch(params string[] files) => new(LaunchActionKind.Batch, files);

    [Fact]
    public void PerFileMergeLaunches_ArrivingTogether_RunAsOneMerge_ByFileName()
    {
        // The per-file launches race each other to the pipe: their arrival order says nothing.
        var (coalescer, clock, ran) = Make();
        coalescer.Add(Merge(@"C:\docs\c.pdf"));
        clock.Elapse(Short);
        coalescer.Add(Merge(@"C:\docs\a.pdf"));
        clock.Elapse(Short);
        coalescer.Add(Merge(@"C:\docs\b.pdf"));
        Assert.Empty(ran);

        clock.Elapse(LaunchCoalescer.Window);
        var merged = Assert.Single(ran);
        Assert.Equal(LaunchActionKind.Merge, merged.Kind);
        Assert.Equal([@"C:\docs\a.pdf", @"C:\docs\b.pdf", @"C:\docs\c.pdf"], merged.Files);
    }

    [Fact]
    public void JoinedLaunches_SortAsExplorerDoes_NumbersByValue_CaseIgnored()
    {
        var (coalescer, clock, ran) = Make();
        foreach (var file in new[] { @"C:\s\Page 10.pdf", @"C:\s\page 2.pdf", @"C:\s\PAGE 01.pdf", @"C:\s\page 1b.pdf", @"C:\s\Annex.pdf", @"C:\s\page.pdf" })
            coalescer.Add(Merge(file));
        clock.Elapse(LaunchCoalescer.Window);
        Assert.Equal(
            [@"C:\s\Annex.pdf", @"C:\s\page.pdf", @"C:\s\PAGE 01.pdf", @"C:\s\page 1b.pdf", @"C:\s\page 2.pdf", @"C:\s\Page 10.pdf"],
            Assert.Single(ran).Files);
    }

    [Fact]
    public void ALaunchOfSeveralFiles_JoinedWithOthers_IsSortedToo()
    {
        var (coalescer, clock, ran) = Make();
        coalescer.Add(Merge("b.pdf", "a.pdf"));
        coalescer.Add(Merge("c.pdf"));
        clock.Elapse(LaunchCoalescer.Window);
        Assert.Equal(["a.pdf", "b.pdf", "c.pdf"], Assert.Single(ran).Files);
    }

    [Fact]
    public void NaturalNameComparer_ComparesTheFileName_ThenThePath()
    {
        var comparer = NaturalNameComparer.Instance;
        Assert.True(comparer.Compare(@"D:\z\a2.pdf", @"C:\a\a10.pdf") < 0); // the folder does not count before the name
        Assert.True(comparer.Compare(@"C:\a\x.pdf", @"D:\a\x.pdf") < 0); // same name: by path
        Assert.True(comparer.Compare("file.pdf", "file2.pdf") < 0); // the name before its extension
        Assert.Equal(0, comparer.Compare(@"C:\a.pdf", @"C:\a.pdf"));
        Assert.True(comparer.Compare("x 1.pdf", "x 01.pdf") < 0); // same value: fewer zeros first, only at the end
        Assert.True(comparer.Compare("x 01 b.pdf", "x 1 c.pdf") < 0); // ...the text after them counts first
    }

    [Fact]
    public void EachLaunch_RestartsTheWait_ItIsSevenHundredMilliseconds()
    {
        var (coalescer, clock, ran) = Make();
        coalescer.Add(Merge("a.pdf"));
        clock.Elapse(LaunchCoalescer.Window - TimeSpan.FromMilliseconds(1));
        coalescer.Add(Merge("b.pdf"));
        clock.Elapse(LaunchCoalescer.Window - TimeSpan.FromMilliseconds(1)); // past the first launch's deadline
        Assert.Empty(ran);
        clock.Elapse(TimeSpan.FromMilliseconds(1));
        Assert.Equal(["a.pdf", "b.pdf"], Assert.Single(ran).Files);
        Assert.Equal(TimeSpan.FromMilliseconds(700), LaunchCoalescer.Window);
        Assert.All(clock.Delays, d => Assert.Equal(LaunchCoalescer.Window, d));
    }

    [Fact]
    public void OneLaunchWithAllTheFiles_KeepsTheirOrder()
    {
        var (coalescer, clock, ran) = Make();
        coalescer.Add(Merge("c.pdf", "a.pdf", "b.pdf")); // a single command-line launch naming every file, in its order
        clock.Elapse(LaunchCoalescer.Window);
        Assert.Equal(["c.pdf", "a.pdf", "b.pdf"], Assert.Single(ran).Files);
    }

    [Fact]
    public void AMergeLeftWithOneFile_OpensIt()
    {
        var (coalescer, clock, ran) = Make();
        coalescer.Add(Merge("a.pdf"));
        clock.Elapse(LaunchCoalescer.Window);
        var action = Assert.Single(ran);
        Assert.Equal(LaunchActionKind.Open, action.Kind);
        Assert.Equal(["a.pdf"], action.Files);
    }

    [Fact]
    public void BatchLaunches_JoinToo_AndMergeAndBatchStayApart()
    {
        var (coalescer, clock, ran) = Make();
        coalescer.Add(Batch("a.pdf"));
        coalescer.Add(Merge("x.pdf"));
        coalescer.Add(Batch("b.pdf"));
        coalescer.Add(Merge("y.pdf"));
        clock.Elapse(LaunchCoalescer.Window);
        Assert.Equal(2, ran.Count);
        var batch = Assert.Single(ran, a => a.Kind == LaunchActionKind.Batch);
        Assert.Equal(["a.pdf", "b.pdf"], batch.Files);
        Assert.Equal(["x.pdf", "y.pdf"], Assert.Single(ran, a => a.Kind == LaunchActionKind.Merge).Files);
    }

    [Theory]
    [InlineData(LaunchActionKind.Open)]
    [InlineData(LaunchActionKind.Convert)]
    [InlineData(LaunchActionKind.Compress)]
    [InlineData(LaunchActionKind.Ocr)]
    [InlineData(LaunchActionKind.PdfA)]
    [InlineData(LaunchActionKind.Print)]
    public void OtherActions_RunAtOnce_EachLaunchOnItsOwn(LaunchActionKind kind)
    {
        var (coalescer, clock, ran) = Make();
        coalescer.Add(new LaunchAction(kind, ["a.pdf"], kind == LaunchActionKind.Convert ? "docx" : null));
        coalescer.Add(new LaunchAction(kind, ["b.pdf"], kind == LaunchActionKind.Convert ? "docx" : null));
        Assert.Equal(2, ran.Count);
        Assert.Equal(["a.pdf"], ran[0].Files);
        Assert.Equal(["b.pdf"], ran[1].Files);
        Assert.Empty(clock.Delays);
    }

    [Fact]
    public void ALaunchAfterTheMergeRan_StartsANewOne()
    {
        var (coalescer, clock, ran) = Make();
        coalescer.Add(Merge("a.pdf"));
        coalescer.Add(Merge("b.pdf"));
        clock.Elapse(LaunchCoalescer.Window);
        coalescer.Add(Merge("c.pdf"));
        coalescer.Add(Merge("d.pdf"));
        clock.Elapse(LaunchCoalescer.Window);
        Assert.Equal(2, ran.Count);
        Assert.Equal(["a.pdf", "b.pdf"], ran[0].Files);
        Assert.Equal(["c.pdf", "d.pdf"], ran[1].Files);
    }
}
