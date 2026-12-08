using System.IO;

namespace Hisui.Pdf.App;

internal static class AppDataPaths
{
    public static readonly string BaseDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "Hisui.PDF");

    public static readonly string SettingsFile = Path.Combine(BaseDir, "settings.json");
    public static readonly string LogFile      = Path.Combine(BaseDir, "hisui.log");

    /// <summary>Folder holding the reusable signature library (PNG files + manifest).</summary>
    public static readonly string SignaturesDir      = Path.Combine(BaseDir, "signatures");
    public static readonly string SignaturesManifest = Path.Combine(SignaturesDir, "signatures.json");

    /// <summary>OCR languages the user downloaded or imported (the bundled ones stay beside the executable).</summary>
    public static readonly string TessDataDir = Path.Combine(BaseDir, "tessdata");

    /// <summary>Crash-recovery copies of documents with unsaved changes (PDF + JSON per document). Local, not roaming: a
    /// copy belongs to a process on this machine (its owner is told apart by process id and start time), and documents
    /// must not travel with a roaming profile.</summary>
    public static readonly string RecoveryDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Hisui.PDF", "recovery");
}
