using System.Text;
using Hisui.Pdf.Core.IO;
using Xunit;

namespace Hisui.Pdf.Core.Tests;

/// <summary>Reading a file's Mark of the Web fails closed (a stream that is there but can't be read as a lower zone counts
/// as internet; no stream stays none), and the shared writer's temporary file has a name of its own and its errors name
/// the target.</summary>
public sealed class ZoneReadTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("hisui-zone-read-");

    public void Dispose()
    {
        try { _folder.Delete(recursive: true); } catch (IOException) { }
    }

    private static int FromText(string text) => ZoneIdentifier.Read(new MemoryStream(Encoding.UTF8.GetBytes(text)));

    [Theory]
    [InlineData("[ZoneTransfer]\r\nZoneId=1\r\n", 1)]
    [InlineData("[ZoneTransfer]\r\nZoneId=0\r\n", 0)]
    [InlineData("[ZoneTransfer]\r\nZoneId=x\r\n", 3)] // not a number
    [InlineData("[ZoneTransfer]\r\nHostUrl=https://example.invalid/\r\n", 3)] // no ZoneId
    [InlineData("ZoneId=1\r\n", 3)] // outside the section only
    [InlineData("", 3)] // empty
    [InlineData("\u0001\u0002 not a zone stream", 3)]
    public void Content_WithoutAReadableZone_CountsAsInternet(string text, int expected) => Assert.Equal(expected, FromText(text));

    [Fact]
    public void OversizedContent_IsReadFromItsStart_AndCountsAsInternetAtLeast()
    {
        var url = new string('a', ZoneIdentifier.MaxLength * 2);
        // A long HostUrl after ZoneId (as browsers write it) no longer drops the mark.
        Assert.Equal(3, FromText($"[ZoneTransfer]\r\nZoneId=3\r\nHostUrl=https://example.invalid/{url}\r\n"));
        Assert.Equal(4, FromText($"[ZoneTransfer]\r\nZoneId=4\r\nReferrerUrl=https://example.invalid/{url}\r\n"));
        // Not what Windows writes: a lower zone in it does not count.
        Assert.Equal(3, FromText($"[ZoneTransfer]\r\nZoneId=0\r\nHostUrl=https://example.invalid/{url}\r\n"));
        // ZoneId past the part read: internet.
        Assert.Equal(3, FromText($"[ZoneTransfer]\r\nHostUrl=https://example.invalid/{url}\r\nZoneId=1\r\n"));
    }

    [Fact]
    public void ContentOfExactlyTheLimit_IsNotOversized()
    {
        var head = "[ZoneTransfer]\r\nZoneId=1\r\nHostUrl=";
        var text = head + new string('a', ZoneIdentifier.MaxLength - head.Length);
        Assert.Equal(ZoneIdentifier.MaxLength, text.Length);
        Assert.Equal(1, FromText(text));
        Assert.Equal(3, FromText(text + "a"));
    }

    [Fact]
    public void FileStreams_Absent_Oversized_Unparsable()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Zone streams are a Windows feature.");
            return;
        }
        var plain = NewFile("plain", null);
        if (!TryStream(plain, "[ZoneTransfer]\r\nZoneId=2\r\n")) return;
        Assert.Equal(2, ZoneIdentifier.Read(plain));

        Assert.Null(ZoneIdentifier.Read(NewFile("none", null))); // no stream: none, the user's own local file stays unmarked
        Assert.Null(ZoneIdentifier.Read(Path.Combine(_folder.FullName, "missing.pdf")));

        var oversized = NewFile("oversized", null);
        TryStream(oversized, $"[ZoneTransfer]\r\nZoneId=0\r\nHostUrl=https://example.invalid/{new string('a', 70 * 1024)}\r\n");
        Assert.Equal(3, ZoneIdentifier.Read(oversized));

        var unparsable = NewFile("unparsable", null);
        TryStream(unparsable, "ZoneId=0\r\n");
        Assert.Equal(3, ZoneIdentifier.Read(unparsable));

        var empty = NewFile("empty", null);
        TryStream(empty, "");
        Assert.Equal(3, ZoneIdentifier.Read(empty));
    }

    [Fact]
    public void StreamHeldByAWriter_CountsAsInternet()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Zone streams are a Windows feature.");
            return;
        }
        var held = NewFile("held", null);
        if (!TryStream(held, "[ZoneTransfer]\r\nZoneId=0\r\n")) return;
        using (new FileStream(held + ":Zone.Identifier", FileMode.Open, FileAccess.ReadWrite, FileShare.None))
            Assert.Equal(3, ZoneIdentifier.Read(held));
        Assert.Equal(0, ZoneIdentifier.Read(held));
    }

    [Fact]
    public void Normalize_NeverWeakens()
    {
        Assert.Equal(0, ZoneIdentifier.Normalize(0));
        Assert.Equal(3, ZoneIdentifier.Normalize(3));
        Assert.Equal(4, ZoneIdentifier.Normalize(7));
        Assert.Equal(3, ZoneIdentifier.Normalize(-1));
        Assert.Equal("[ZoneTransfer]\r\nZoneId=3\r\n", ZoneIdentifier.Format(-1));
    }

    private string NewFile(string name, byte[]? content)
    {
        var path = Path.Combine(_folder.FullName, name + ".pdf");
        System.IO.File.WriteAllBytes(path, content ?? [1]);
        return path;
    }

    private static bool TryStream(string path, string text)
    {
        try
        {
            System.IO.File.WriteAllText(path + ":Zone.Identifier", text, new UTF8Encoding(false));
            return true;
        }
        catch (Exception ex) when (ex is IOException or NotSupportedException or UnauthorizedAccessException)
        {
            Assert.Skip($"The temp volume has no alternate data streams: {ex.Message}");
            return false;
        }
    }
}

public sealed class ReplacingFileTests : IDisposable
{
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("hisui-replacing-");

    public void Dispose()
    {
        try { _folder.Delete(recursive: true); } catch (IOException) { }
    }

    private string PathOf(string name) => Path.Combine(_folder.FullName, name);

    private string[] Names() => _folder.GetFiles().Select(f => f.Name).Order(StringComparer.Ordinal).ToArray();

    [Fact]
    public async Task Write_ReplacesTheTarget_AndLeavesNoTemporaryFile()
    {
        var target = PathOf("out.pdf");
        File.WriteAllBytes(target, [9, 9, 9, 9]);
        string? seen = null;

        await ReplacingFile.WriteAsync(target, s => s.WriteAsync(new byte[] { 1, 2 }).AsTask(), temp =>
        {
            seen = temp;
            Assert.Equal([1, 2], File.ReadAllBytes(temp)); // complete and closed before the move
        }, TestContext.Current.CancellationToken);

        Assert.Equal([1, 2], File.ReadAllBytes(target));
        Assert.Equal(["out.pdf"], Names());
        // A name of its own beside the target, not a fixed one.
        Assert.NotNull(seen);
        Assert.Equal(_folder.FullName, Path.GetDirectoryName(seen));
        Assert.Matches(@"^out\.pdf\.[0-9a-f]{32}\.tmp$", Path.GetFileName(seen));

        ReplacingFile.Write(target, [3]);
        Assert.Equal([3], File.ReadAllBytes(target));
        Assert.Equal(["out.pdf"], Names());
    }

    [Fact]
    public async Task AFileNamedAsTheOldTemporaryFile_IsLeftAlone()
    {
        var target = PathOf("pagina-001.pdf");
        var users = PathOf("pagina-001.pdf.tmp");
        File.WriteAllBytes(users, [7, 7]);

        await ReplacingFile.WriteAsync(target, s => s.WriteAsync(new byte[] { 1 }).AsTask(), null, TestContext.Current.CancellationToken);
        ReplacingFile.Write(target, [2]);

        Assert.Equal([7, 7], File.ReadAllBytes(users));
        Assert.Equal([2], File.ReadAllBytes(target));
        Assert.Equal(["pagina-001.pdf", "pagina-001.pdf.tmp"], Names());
    }

    [Fact]
    public async Task AFailingWriteOrACancel_LeavesTheEarlierFile()
    {
        var target = PathOf("out.pdf");
        File.WriteAllBytes(target, [5]);

        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            ReplacingFile.WriteAsync(target, async s =>
            {
                await s.WriteAsync(new byte[] { 1, 2, 3 });
                throw new InvalidOperationException("writer failed");
            }));
        Assert.Equal([5], File.ReadAllBytes(target));
        Assert.Equal(["out.pdf"], Names());

        using var cts = new CancellationTokenSource();
        var moved = false;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            ReplacingFile.WriteAsync(target, async s =>
            {
                await s.WriteAsync(new byte[] { 1 });
                cts.Cancel();
            }, _ => moved = true, cts.Token));
        Assert.False(moved);
        Assert.Equal([5], File.ReadAllBytes(target));
        Assert.Equal(["out.pdf"], Names());

        Assert.Throws<InvalidOperationException>(() => ReplacingFile.Write(target, [1], _ => throw new InvalidOperationException("mark failed")));
        Assert.Equal([5], File.ReadAllBytes(target));
        Assert.Equal(["out.pdf"], Names());
    }

    [Fact]
    public void ATargetHeldOpen_FailsWithAnErrorNamingIt()
    {
        if (!OperatingSystem.IsWindows())
        {
            Assert.Skip("Windows keeps an open file from being replaced.");
            return;
        }
        var target = PathOf("held.pdf");
        File.WriteAllBytes(target, [5]);
        Exception error;
        using (new FileStream(target, FileMode.Open, FileAccess.Read, FileShare.None))
            error = Assert.ThrowsAny<Exception>(() => ReplacingFile.Write(target, [1]));

        Assert.True(error is IOException or UnauthorizedAccessException, error.GetType().Name);
        Assert.Contains(target, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".tmp", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal([5], File.ReadAllBytes(target));
        Assert.Equal(["held.pdf"], Names());
    }

    [Fact]
    public async Task AFolderThatIsNotThere_FailsWithAnErrorNamingTheTarget()
    {
        var target = Path.Combine(_folder.FullName, "gone", "out.pdf");

        var error = await Assert.ThrowsAsync<IOException>(() =>
            ReplacingFile.WriteAsync(target, s => s.WriteAsync(new byte[] { 1 }).AsTask()));

        Assert.Contains(target, error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.DoesNotContain(".tmp", error.Message, StringComparison.OrdinalIgnoreCase);
        Assert.IsAssignableFrom<IOException>(error.InnerException);
    }

    [Fact]
    public void Naming_ReplacesTheTemporaryName_OrLeadsWithTheTarget()
    {
        const string target = @"C:\docs\out.pdf";
        const string temp = @"C:\docs\out.pdf.0123456789abcdef0123456789abcdef.tmp";

        var access = ReplacingFile.Naming(target, temp, new UnauthorizedAccessException($"Access to the path '{temp}' is denied."));
        Assert.IsType<UnauthorizedAccessException>(access);
        Assert.Equal($"Access to the path '{target}' is denied.", access.Message);

        var io = ReplacingFile.Naming(target, temp, new IOException("The process cannot access the file because it is being used by another process."));
        Assert.IsType<IOException>(io);
        Assert.Equal($"{target}: The process cannot access the file because it is being used by another process.", io.Message);
        Assert.NotNull(io.InnerException);
    }
}
