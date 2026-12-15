namespace Hisui.Pdf.App.Services;

/// <summary>Abstracts platform file-picker and folder-picker dialogs.</summary>
public interface IFileDialogService
{
    Task<string?> OpenPdfAsync();
    Task<IReadOnlyList<string>> OpenPdfsAsync();
    Task<string?> SavePdfAsync(string suggestedFileName);
    Task<string?> PickFolderAsync();
    /// <summary>Save-file picker for a non-PDF export (e.g. ".docx"; "" = any file); null if cancelled.</summary>
    Task<string?> SaveFileAsync(string suggestedFileName, string extension, string typeName);
    Task<string?> OpenImageAsync();
    /// <summary>Multi-select picker for images to turn into pages (PNG, JPEG, TIFF, BMP, GIF); empty if cancelled.</summary>
    Task<IReadOnlyList<string>> OpenImagesAsync();
    /// <summary>Open-file picker for one of <paramref name="patterns"/> (e.g. "*.xfdf"); null if cancelled.</summary>
    Task<string?> OpenFileAsync(string typeName, params string[] patterns);
}
