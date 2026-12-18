using Hisui.Pdf.Core.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Explorer's "Combine with Hisui PDF" (#86) starts one launch per file in no reliable order; the files are
/// combined in the order Explorer lists them by name.</summary>
public class CombineOrderTests
{
    [Fact]
    public void Numbers_compare_by_value()
    {
        var order = CombineOrder.Of([@"C:\d\scan 10.pdf", @"C:\d\scan 2.pdf", @"C:\d\scan 1.pdf"]);
        Assert.Equal([@"C:\d\scan 1.pdf", @"C:\d\scan 2.pdf", @"C:\d\scan 10.pdf"], order);
    }

    [Fact]
    public void Letters_ignore_case()
    {
        var order = CombineOrder.Of([@"C:\d\b.pdf", @"C:\d\A.pdf", @"C:\d\c.pdf"]);
        Assert.Equal([@"C:\d\A.pdf", @"C:\d\b.pdf", @"C:\d\c.pdf"], order);
    }

    [Fact]
    public void The_same_file_twice_is_kept_once()
    {
        var order = CombineOrder.Of([@"C:\d\a.pdf", @"c:\D\A.PDF", @"C:\d\x\..\b.pdf", @"C:\d\b.pdf"]);
        Assert.Equal(2, order.Count);
        Assert.Equal(@"C:\d\a.pdf", order[0]);
    }

    [Fact]
    public void Leading_zeros_and_longer_numbers()
    {
        var order = CombineOrder.Of([@"C:\d\p100.pdf", @"C:\d\p020.pdf", @"C:\d\p3.pdf"]);
        Assert.Equal([@"C:\d\p3.pdf", @"C:\d\p020.pdf", @"C:\d\p100.pdf"], order);
    }

    [Fact]
    public void Same_name_in_two_folders_orders_by_folder()
    {
        var order = CombineOrder.Of([@"C:\z\a.pdf", @"C:\b\a.pdf"]);
        Assert.Equal([@"C:\b\a.pdf", @"C:\z\a.pdf"], order);
    }
}
