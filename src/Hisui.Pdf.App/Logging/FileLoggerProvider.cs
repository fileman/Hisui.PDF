using System.IO;
using Microsoft.Extensions.Logging;

namespace Hisui.Pdf.App.Logging;

/// <summary>
/// Appends log entries (Info and above) to a text file in %APPDATA%\Hisui.PDF, shared with other running instances.
/// At startup a log over <see cref="RotateAtBytes"/> is moved to hisui.1.log (replacing the previous one). If the file
/// can't be opened the app runs without file logging; the logger never throws.
/// Thread-safe via a single shared lock; one stream per provider instance.
/// </summary>
internal sealed class FileLoggerProvider : ILoggerProvider
{
    internal const long RotateAtBytes = 2 * 1024 * 1024;

    private readonly SharedLogFile? _file;

    public FileLoggerProvider()
    {
        try
        {
            Directory.CreateDirectory(AppDataPaths.BaseDir);
            RotateIfLarge(AppDataPaths.LogFile);
            // ReadWrite: another instance (or the log viewer) may have the file open; Delete: lets a later instance
            // rotate it while this one is still writing.
            var stream = new FileStream(AppDataPaths.LogFile, FileMode.OpenOrCreate, FileAccess.Write,
                FileShare.ReadWrite | FileShare.Delete);
            _file = new SharedLogFile(stream);
            _file.WriteLine($"--- session started {DateTime.Now:yyyy-MM-dd HH:mm:ss} (pid {Environment.ProcessId}) ---");
        }
        catch (Exception)
        {
            _file = null; // degrade to no file logging rather than failing startup
        }
    }

    public ILogger CreateLogger(string categoryName) => new FileLogger(categoryName, _file);

    public void Dispose() => _file?.Dispose();

    private static void RotateIfLarge(string path)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists || info.Length <= RotateAtBytes) return;
            File.Move(path, Path.ChangeExtension(path, ".1.log"), overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // Held open without delete sharing (e.g. an older build or the log viewer): keep appending, rotate next time.
        }
    }
}

/// <summary>The shared log stream. Every line goes to the current end of the file, so instances sharing it append.</summary>
internal sealed class SharedLogFile(FileStream stream) : IDisposable
{
    private readonly StreamWriter _writer = new(stream) { AutoFlush = true };
    private readonly object _lock = new();
    private bool _failed;

    public void WriteLine(string line)
    {
        lock (_lock)
        {
            if (_failed) return;
            try
            {
                stream.Seek(0, SeekOrigin.End); // another instance may have appended since the last line
                _writer.WriteLine(line);
            }
            catch (ObjectDisposedException)
            {
                _failed = true; // a late line during shutdown
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // Disk full, network profile gone, …: drop the line; logging must never throw into the caller.
            }
        }
    }

    public void Dispose()
    {
        lock (_lock)
        {
            _failed = true;
            try { _writer.Dispose(); }
            catch (IOException) { /* best effort on shutdown */ }
        }
    }
}

internal sealed class FileLogger(string category, SharedLogFile? file) : ILogger
{
    public bool IsEnabled(LogLevel logLevel) => file is not null && logLevel >= LogLevel.Information;

    public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

    public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel)) return;
        var line = $"[{DateTime.Now:HH:mm:ss}] [{logLevel,-11}] {category}: {formatter(state, exception)}";
        if (exception is not null) line += $"\n{exception}";
        file!.WriteLine(line);
    }
}
