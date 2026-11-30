using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

internal sealed class FakeFilePicker : IFilePicker
{
    public IReadOnlyList<string> Files { get; set; } = [];

    public string? Folder { get; set; }

    public int FilePicks { get; private set; }

    public int FolderPicks { get; private set; }

    public Task<IReadOnlyList<string>> PickImageFilesAsync(CancellationToken cancellationToken = default)
    {
        FilePicks++;
        return Task.FromResult(Files);
    }

    public Task<string?> PickFolderAsync(CancellationToken cancellationToken = default)
    {
        FolderPicks++;
        return Task.FromResult(Folder);
    }
}
