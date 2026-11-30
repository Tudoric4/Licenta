using Licenta.Core.Dataset;

namespace Licenta.Tests.Fakes;

/// <summary>Scripted <see cref="IDatasetService"/> that records what it was asked.</summary>
internal sealed class FakeDatasetService : IDatasetService
{
    public ImageListResult ListResult { get; set; } = new(DatasetStatus.Done, []);

    public IReadOnlyList<string> FoundFiles { get; set; } = [];

    public ImportResult ImportResult { get; set; } = new(DatasetStatus.Done, 1, 0, 0, 0, 0, Cancelled: false);

    /// <summary>Overrides <see cref="ImportResult"/> for file imports (receives the cancellation token).</summary>
    public Func<IReadOnlyList<string>, IProgress<ImportProgress>?, CancellationToken, Task<ImportResult>>? ImportHandler { get; set; }

    public DatasetStatus DeleteStatus { get; set; } = DatasetStatus.Done;

    public byte[]? WorkImage { get; set; } = [1, 2, 3];

    public Func<DatasetImage, MaskResult>? MaskHandler { get; set; }

    /// <summary>Null: behaves like the real service (Done, the label changed, the mask dropped for OK).</summary>
    public ImageUpdateResult? SetLabelResult { get; set; }

    /// <summary>Null: Done with a new mask key and the count of marked pixels.</summary>
    public ImageUpdateResult? SaveMaskResult { get; set; }

    public Exception? Exception { get; set; }

    public List<string> Calls { get; } = [];

    public List<string> FoundIn { get; } = [];

    public List<(IReadOnlyList<string> Files, ImageLabel Label)> Imports { get; } = [];

    public List<(CameraFrame Frame, ImageLabel Label)> Frames { get; } = [];

    public List<(DatasetImage Image, byte[] Pixels)> SavedMasks { get; } = [];

    /// <summary>Runs after the pixels of a save were taken and before the save answers.</summary>
    public Action? DuringSave { get; set; }

    public List<(DatasetImage Image, ImageLabel Label)> LabelChanges { get; } = [];

    public List<DatasetImage> Deleted { get; } = [];

    public Task<ImageListResult> ListImagesAsync(int projectId, CancellationToken cancellationToken = default) =>
        Run(nameof(ListImagesAsync), () => ListResult);

    public Task<IReadOnlyList<string>> FindImageFilesAsync(string folder, CancellationToken cancellationToken = default)
    {
        FoundIn.Add(folder);
        return Run(nameof(FindImageFilesAsync), () => FoundFiles);
    }

    public Task<ImportResult> ImportFilesAsync(
        ProjectInfo project,
        IReadOnlyList<string> files,
        ImageLabel label,
        IProgress<ImportProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        Imports.Add((files, label));
        if (ImportHandler is { } handler)
        {
            Calls.Add(nameof(ImportFilesAsync));
            return handler(files, progress, cancellationToken);
        }

        return Run(nameof(ImportFilesAsync), () => ImportResult);
    }

    public Task<ImportResult> ImportFrameAsync(ProjectInfo project, CameraFrame frame, ImageLabel label, CancellationToken cancellationToken = default)
    {
        Frames.Add((frame, label));
        return Run(nameof(ImportFrameAsync), () => ImportResult);
    }

    public Task<ImageUpdateResult> SetLabelAsync(ProjectInfo project, DatasetImage image, ImageLabel label, CancellationToken cancellationToken = default)
    {
        LabelChanges.Add((image, label));
        return Run(nameof(SetLabelAsync), () => SetLabelResult
            ?? new ImageUpdateResult(
                DatasetStatus.Done,
                label == ImageLabel.Ok ? image with { Label = label, MaskKey = null, DefectPixels = 0 } : image with { Label = label }));
    }

    public Task<DatasetStatus> DeleteImageAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default)
    {
        Deleted.Add(image);
        return Run(nameof(DeleteImageAsync), () => DeleteStatus);
    }

    public Task<byte[]?> ReadWorkImageAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default) =>
        Run(nameof(ReadWorkImageAsync), () => WorkImage);

    public Task<MaskResult> LoadMaskAsync(ProjectInfo project, DatasetImage image, CancellationToken cancellationToken = default) =>
        Run(nameof(LoadMaskAsync), () => MaskHandler?.Invoke(image) ?? new MaskResult(DatasetStatus.Done, new byte[MaskDocument.Size * MaskDocument.Size]));

    public Task<ImageUpdateResult> SaveMaskAsync(ProjectInfo project, DatasetImage image, ReadOnlyMemory<byte> pixels, CancellationToken cancellationToken = default)
    {
        var copy = pixels.ToArray();
        SavedMasks.Add((image, copy));
        DuringSave?.Invoke();
        return Run(nameof(SaveMaskAsync), () => SaveMaskResult
            ?? new ImageUpdateResult(
                DatasetStatus.Done,
                image with { MaskKey = Guid.NewGuid(), DefectPixels = copy.Count(b => b != 0) }));
    }

    private Task<T> Run<T>(string call, Func<T> answer)
    {
        Calls.Add(call);
        return Exception is { } exception ? Task.FromException<T>(exception) : Task.FromResult(answer());
    }
}
