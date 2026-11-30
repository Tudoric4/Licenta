using Licenta.Core.Ui;
using Licenta.Resources;
using Microsoft.Win32;

namespace Licenta.Services;

/// <summary>
/// The Windows dialogs for choosing image files or a folder. The extensions offered are only a
/// convenience for the user: what a file really is gets decided from its content at import.
/// </summary>
public sealed class FilePicker : IFilePicker
{
    private const string ImagePatterns = "*.jpg;*.jpeg;*.png;*.bmp;*.webp";

    public Task<IReadOnlyList<string>> PickImageFilesAsync(CancellationToken cancellationToken = default)
    {
        var dialog = new OpenFileDialog
        {
            Title = Texts.Get(TextKeys.DatasetPickerFilesTitle),
            Filter = $"{Texts.Get(TextKeys.DatasetPickerFilesFilter)}|{ImagePatterns}",
            Multiselect = true,
            CheckFileExists = true,
            DereferenceLinks = true,
        };

        IReadOnlyList<string> files = dialog.ShowDialog() == true ? dialog.FileNames : [];
        return Task.FromResult(files);
    }

    public Task<string?> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        var dialog = new OpenFolderDialog
        {
            Title = Texts.Get(TextKeys.DatasetPickerFolderTitle),
            Multiselect = false,
        };

        return Task.FromResult(dialog.ShowDialog() == true ? dialog.FolderName : null);
    }
}
