using Licenta.Core.Dataset;
using Licenta.Core.Inspection;
using Licenta.Core.Ui;

namespace Licenta.Tests.Fakes;

/// <summary>An <see cref="IInspectionService"/> whose answers the test sets.</summary>
internal sealed class FakeInspectionService : IInspectionService
{
    public InspectionStatus ListStatus { get; set; } = InspectionStatus.Done;

    public List<InspectionProject> Projects { get; } = [];

    public InspectionStatus OpenStatus { get; set; } = InspectionStatus.Done;

    public Exception? OpenFailure { get; set; }

    public FakeInspectionSession Session { get; set; } = new();

    /// <summary>When set, <see cref="OpenAsync"/> waits for it (and for the caller's token).</summary>
    public TaskCompletionSource? OpenGate { get; set; }

    public int OpenCalls { get; private set; }

    public List<InspectionHistoryItem> History { get; } = [];

    public InspectionStatus HistoryStatus { get; set; } = InspectionStatus.Done;

    public Exception? HistoryFailure { get; set; }

    public int PageSize { get; set; } = InspectionRules.HistoryPageSize;

    public List<(InspectionHistoryFilter Filter, long? BeforeId)> HistoryRequests { get; } = [];

    public Dictionary<(Guid Storage, Guid Image), byte[]> Images { get; } = [];

    public Dictionary<(Guid Storage, Guid Image), byte[]> Masks { get; } = [];

    public List<(Guid Storage, Guid Image)> ReadRequests { get; } = [];

    public InspectionExportResult ExportResult { get; set; } = new(InspectionStatus.Done, 3, false);

    public List<(InspectionHistoryFilter Filter, string Path)> Exports { get; } = [];

    /// <summary>Row counts reported to the progress of <see cref="ExportCsvAsync"/>.</summary>
    public List<int> ExportProgress { get; } = [];

    /// <summary>Reports the export progress from a thread-pool thread, as the real service does.</summary>
    public bool ReportExportFromPool { get; set; }

    /// <summary>When set, <see cref="ExportCsvAsync"/> waits for it (and for the caller's token).</summary>
    public TaskCompletionSource? ExportGate { get; set; }

    public Task<InspectionProjectListResult> ListProjectsAsync(CancellationToken cancellationToken = default) =>
        Task.FromResult(new InspectionProjectListResult(ListStatus, ListStatus == InspectionStatus.Done ? [.. Projects] : []));

    public InspectionStatus AutoRecordStatus { get; set; } = InspectionStatus.Done;

    public Exception? AutoRecordFailure { get; set; }

    /// <summary>The intervals stored, in order. A stored one is what the next list answers for its project.</summary>
    public List<(int ProjectId, int Seconds)> AutoRecordCalls { get; } = [];

    /// <summary>The number of <see cref="OpenAsync"/> calls when each interval was stored.</summary>
    public List<int> OpenCallsAtAutoRecord { get; } = [];

    /// <summary>When set, <see cref="SetAutoRecordAsync"/> waits for it (and for the caller's token).</summary>
    public TaskCompletionSource? AutoRecordGate { get; set; }

    public async Task<InspectionStatus> SetAutoRecordAsync(InspectionProject project, int seconds, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        AutoRecordCalls.Add((project.ProjectId, seconds));
        OpenCallsAtAutoRecord.Add(OpenCalls);
        if (AutoRecordGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        if (AutoRecordFailure is { } failure)
        {
            throw failure;
        }

        if (AutoRecordStatus == InspectionStatus.Done)
        {
            var index = Projects.FindIndex(p => p.ProjectId == project.ProjectId);
            if (index >= 0)
            {
                Projects[index] = Projects[index] with { AutoRecordSeconds = seconds };
            }
        }

        return AutoRecordStatus;
    }

    public async Task<InspectionOpenResult> OpenAsync(InspectionProject project, CancellationToken cancellationToken = default)
    {
        OpenCalls++;
        cancellationToken.ThrowIfCancellationRequested();
        if (OpenGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        if (OpenFailure is { } failure)
        {
            throw failure;
        }

        Session.Project = project;
        return OpenStatus == InspectionStatus.Done
            ? new InspectionOpenResult(InspectionStatus.Done, Session)
            : new InspectionOpenResult(OpenStatus, null);
    }

    public Task<InspectionHistoryPage> ListHistoryAsync(InspectionHistoryFilter filter, long? beforeId, CancellationToken cancellationToken = default)
    {
        HistoryRequests.Add((filter, beforeId));
        cancellationToken.ThrowIfCancellationRequested();
        if (HistoryFailure is { } failure)
        {
            return Task.FromException<InspectionHistoryPage>(failure);
        }

        if (HistoryStatus != InspectionStatus.Done)
        {
            return Task.FromResult(new InspectionHistoryPage(HistoryStatus, [], false));
        }

        var rows = History
            .Where(i => i.InspectionId < (beforeId ?? long.MaxValue)
                && (filter.ProjectId is null || i.ProjectId == filter.ProjectId)
                && (filter.IsDefect is null || i.IsDefect == filter.IsDefect)
                && (filter.Source is null || i.Source == filter.Source))
            .OrderByDescending(i => i.InspectionId)
            .Take(PageSize)
            .ToList();
        return Task.FromResult(new InspectionHistoryPage(InspectionStatus.Done, rows, rows.Count == PageSize));
    }

    public Task<byte[]?> ReadImageAsync(Guid storageKey, Guid imageKey, CancellationToken cancellationToken = default)
    {
        ReadRequests.Add((storageKey, imageKey));
        return Task.FromResult(Images.GetValueOrDefault((storageKey, imageKey)));
    }

    public Task<byte[]?> ReadMaskAsync(Guid storageKey, Guid imageKey, CancellationToken cancellationToken = default) =>
        Task.FromResult(Masks.GetValueOrDefault((storageKey, imageKey)));

    public async Task<InspectionExportResult> ExportCsvAsync(InspectionHistoryFilter filter, string destinationPath, IProgress<int>? progress = null, CancellationToken cancellationToken = default)
    {
        Exports.Add((filter, destinationPath));
        foreach (var rows in ExportProgress)
        {
            if (ReportExportFromPool)
            {
                await Task.Run(() => progress?.Report(rows), CancellationToken.None).ConfigureAwait(false);
            }
            else
            {
                progress?.Report(rows);
            }
        }

        if (ExportGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return ExportResult;
    }
}

/// <summary>An <see cref="IInspectionSession"/> that answers from a script and records what it was asked.</summary>
internal sealed class FakeInspectionSession : IInspectionSession
{
    public InspectionProject Project { get; set; } = new(1, Guid.NewGuid(), "Project", null, 1, DateTime.UtcNow);

    public int ModelVersion { get; set; } = 1;

    public IReadOnlyList<InspectionDefectType> DefectTypes { get; set; } = [new(1, "Scratch", true), new(2, "Dent", false), new(3, "Stain", true)];

    public int Disposed { get; private set; }

    public List<string> InspectedFiles { get; } = [];

    public List<string> InspectedFolders { get; } = [];

    /// <summary>What a run on a folder reports, in order, then returns.</summary>
    public List<InspectionResult> FolderResults { get; } = [];

    public InspectionStatus FolderStatus { get; set; } = InspectionStatus.Done;

    public Exception? FolderFailure { get; set; }

    /// <summary>A run on a folder waits for the gate of an index before it reports the result at that index.</summary>
    public Dictionary<int, TaskCompletionSource> ResultGates { get; } = [];

    /// <summary>When set, a run on a folder waits for it (and for the caller's token) after reporting its results.</summary>
    public TaskCompletionSource? FolderGate { get; set; }

    /// <summary>Previews, one per call; when empty, <see cref="DefaultPreview"/>.</summary>
    public Queue<object> PreviewResults { get; } = new();

    public InspectionResult DefaultPreview { get; set; } = Result();

    /// <summary>When set, a preview waits for it (and for the caller's token).</summary>
    public TaskCompletionSource? PreviewGate { get; set; }

    public int Previews { get; private set; }

    public List<CameraFrame> PreviewedFrames { get; } = [];

    public int MaxConcurrentPreviews { get; private set; }

    private int _running;

    public InspectionResult? Recorded { get; private set; }

    /// <summary>How many times a result was asked to be recorded.</summary>
    public int Records { get; private set; }

    public InspectionResult? RecordAnswer { get; set; }

    public Exception? RecordFailure { get; set; }

    public TaskCompletionSource? RecordGate { get; set; }

    public static InspectionResult Result(
        bool isDefect = false,
        double probability = 0.1,
        string? fileName = null,
        InspectionSource source = InspectionSource.Camera,
        int pixels = 0,
        string? typeName = null,
        bool recorded = false,
        byte[]? work = null,
        byte[]? mask = null) =>
        new()
        {
            Source = source,
            FileName = fileName,
            IsDefect = isDefect,
            DefectProbability = probability,
            Threshold = 0.5,
            DefectPixels = pixels,
            DefectTypeName = typeName,
            DefectClassIndex = typeName is null ? null : 1,
            PatchcoreScore = 3.5,
            SegformerScore = 0.25,
            UnetppScore = 0.125,
            ModelVersion = 1,
            ServerMs = 40,
            TotalMs = 55,
            IsRecorded = recorded,
            ImageKey = recorded ? Guid.NewGuid() : Guid.Empty,
            WorkPng = work ?? [1, 2, 3],
            MaskPng = mask,
        };

    public Task<InspectionResult> InspectFileAsync(string path, CancellationToken cancellationToken = default)
    {
        InspectedFiles.Add(path);
        return Task.FromResult(Result(source: InspectionSource.Folder, fileName: Path.GetFileName(path)));
    }

    public async Task<InspectionBatchResult> InspectFolderAsync(string folder, IProgress<InspectionProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        InspectedFolders.Add(folder);
        if (FolderFailure is { } failure)
        {
            throw failure;
        }

        progress?.Report(new InspectionProgress(0, FolderResults.Count, null));
        int inspected = 0, defects = 0, skipped = 0;
        for (var i = 0; i < FolderResults.Count; i++)
        {
            if (ResultGates.TryGetValue(i, out var before))
            {
                await before.Task.WaitAsync(cancellationToken);
            }

            var result = FolderResults[i];
            if (result.IsInspected)
            {
                inspected++;
                defects += result.IsDefect ? 1 : 0;
            }
            else
            {
                skipped++;
            }

            progress?.Report(new InspectionProgress(i + 1, FolderResults.Count, result));
        }

        if (FolderGate is { } gate)
        {
            try
            {
                await gate.Task.WaitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                return new InspectionBatchResult(InspectionStatus.Done, inspected, defects, skipped, Cancelled: true);
            }
        }

        return new InspectionBatchResult(FolderStatus, inspected, defects, skipped, Cancelled: false);
    }

    public async Task<InspectionResult> PreviewAsync(CameraFrame frame, CancellationToken cancellationToken = default)
    {
        Previews++;
        PreviewedFrames.Add(frame);
        var running = Interlocked.Increment(ref _running);
        MaxConcurrentPreviews = Math.Max(MaxConcurrentPreviews, running);
        try
        {
            if (PreviewGate is { } gate)
            {
                await gate.Task.WaitAsync(cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            if (PreviewResults.TryDequeue(out var next))
            {
                return next switch
                {
                    Exception failure => throw failure,
                    InspectionResult result => result,
                    _ => throw new InvalidOperationException("A scripted preview is an InspectionResult or an Exception."),
                };
            }

            return DefaultPreview;
        }
        finally
        {
            Interlocked.Decrement(ref _running);
        }
    }

    public async Task<InspectionResult> RecordAsync(InspectionResult preview, CancellationToken cancellationToken = default)
    {
        Recorded = preview;
        Records++;
        if (RecordFailure is { } failure)
        {
            throw failure;
        }

        if (RecordGate is { } gate)
        {
            await gate.Task.WaitAsync(cancellationToken);
        }

        return RecordAnswer ?? preview with { IsRecorded = true, ImageKey = Guid.NewGuid(), InspectionId = 1 };
    }

    public ValueTask DisposeAsync()
    {
        Disposed++;
        return ValueTask.CompletedTask;
    }
}

internal sealed class FakeSaveFilePicker : ISaveFilePicker
{
    public string? Path { get; set; }

    public List<string> Suggested { get; } = [];

    public Task<string?> PickCsvSavePathAsync(string suggestedFileName, CancellationToken cancellationToken = default)
    {
        Suggested.Add(suggestedFileName);
        return Task.FromResult(Path);
    }
}

/// <summary>Counts the handles of <see cref="IUserActivity"/> that are held, and how many were ever taken.</summary>
internal sealed class FakeUserActivity : IUserActivity
{
    private int _held;
    private int _requests;

    public int Held => Volatile.Read(ref _held);

    public int Requests => Volatile.Read(ref _requests);

    public IDisposable HoldActive()
    {
        Interlocked.Increment(ref _requests);
        Interlocked.Increment(ref _held);
        return new Handle(this);
    }

    private sealed class Handle(FakeUserActivity owner) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                Interlocked.Decrement(ref owner._held);
            }
        }
    }
}
