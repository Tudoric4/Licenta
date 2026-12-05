using Licenta.Core.Data;
using Licenta.Core.Dataset;

namespace Licenta.Tests.Fakes;

/// <summary>
/// In-memory <see cref="IInspectionRepository"/> that answers like migrations 007 and 008: the same
/// statuses for the same cases (session, rules of the table, archived project, Champion, image
/// key, retention, list filters and paging). Calls are recorded; any call can be made to throw,
/// be held, or (for Add) be answered by a script.
/// </summary>
internal sealed class FakeInspectionRepository : IInspectionRepository
{
    private readonly Dictionary<string, (int UserId, string Username)> _sessions = [];
    private long _nextInspectionId = 1;

    public FakeInspectionRepository(List<string>? journal = null) => Journal = journal ?? [];

    /// <summary>Can be shared with the other fakes to check the order of calls across them.</summary>
    public List<string> Journal { get; }

    /// <summary>The projects, by id. A project's Champion is null when it has none.</summary>
    public Dictionary<int, FakeInspectionProject> Projects { get; } = [];

    /// <summary>The recorded inspections, oldest first (as the table holds them).</summary>
    public List<InspectionRow> Inspections { get; } = [];

    /// <summary>The newest inspections kept per project (the database keeps 10 000; a test may lower it).</summary>
    public int KeptPerProject { get; set; } = InspectionDbRules.KeptPerProject;

    /// <summary>The time written as CreatedAt; it never goes backwards within the fake.</summary>
    public Func<DateTime> Clock { get; set; } = static () => DateTime.UtcNow;

    /// <summary>Answers of the next Add calls, one each, instead of the in-memory rules.</summary>
    public Queue<AddInspectionRecord> AddScript { get; } = new();

    /// <summary>Thrown by every call, or only by <see cref="ThrowOnCall"/> when that is set.</summary>
    public Exception? Exception { get; set; }

    public string? ThrowOnCall { get; set; }

    /// <summary>Runs before a call answers, with the name of the call.</summary>
    public Action<string>? OnCall { get; set; }

    /// <summary>When set, the call with this name does not answer until <see cref="HeldCallGate"/> is completed.</summary>
    public string? HeldCall { get; set; }

    public TaskCompletionSource HeldCallGate { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public List<string> Calls { get; } = [];

    /// <summary>The token arrays exactly as received, so a test can check they were zeroed afterwards.</summary>
    public List<byte[]> ReceivedTokens { get; } = [];

    /// <summary>A copy of each token taken when it arrived.</summary>
    public List<byte[]> TokenValues { get; } = [];

    /// <summary>Whether each call could still be cancelled by the caller.</summary>
    public List<(string Call, bool Cancellable)> Cancellation { get; } = [];

    public List<NewInspection> Added { get; } = [];

    public List<InspectionFilter> Filters { get; } = [];

    /// <summary>A session of an active user (any role); every other token is refused (1).</summary>
    public void AddSession(byte[] token, int userId, string username) => _sessions[Convert.ToHexString(token)] = (userId, username);

    /// <summary>The session ends: revoked, expired, or its user deactivated.</summary>
    public void EndSession(byte[] token) => _sessions.Remove(Convert.ToHexString(token));

    public FakeInspectionProject AddProject(int projectId, string name, ChampionModelRecord? champion = null, params InspectionDefectTypeRow[] defectTypes)
    {
        var project = new FakeInspectionProject(projectId, Guid.NewGuid(), name) { Champion = champion };
        project.DefectTypes.AddRange(defectTypes);
        Projects.Add(projectId, project);
        return project;
    }

    /// <summary>A Champion with plausible files, for tests that do not look at them.</summary>
    public static ChampionModelRecord Champion(Guid modelKey, int version = 1)
    {
        var file = new ModelFileRecord(new byte[32], 1);
        return new ChampionModelRecord(modelKey, version, file, file, file, file, "0.1.0", new DateTime(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc));
    }

    public Task<InspectionProjectListRecord> ListInspectionProjectsAsync(byte[] sessionToken, bool includeArchived, CancellationToken cancellationToken) =>
        Run(nameof(ListInspectionProjectsAsync), sessionToken, () =>
        {
            if (User(sessionToken) is null)
            {
                return new InspectionProjectListRecord(InspectionDbStatus.Unauthorized, []);
            }

            var rows = Projects.Values
                .Where(p => includeArchived || !p.IsArchived)
                .OrderBy(p => p.Name, StringComparer.OrdinalIgnoreCase)
                .ThenBy(p => p.ProjectId)
                .Select(p => new InspectionProjectRow(p.ProjectId, p.StorageKey, p.Name, p.IsArchived, p.Roi, p.Champion?.Version, p.Champion?.CreatedAtUtc)
                {
                    AutoRecordSeconds = p.AutoRecordSeconds,
                })
                .ToList();
            return new InspectionProjectListRecord(InspectionDbStatus.Done, rows);
        }, cancellationToken);

    public Task<InspectionDbStatus> SetAutoRecordAsync(byte[] sessionToken, int projectId, int seconds, CancellationToken cancellationToken) =>
        Run(nameof(SetAutoRecordAsync), sessionToken, () =>
        {
            // The order of usp_Inspection_AutoRecord_Set: session, range, project.
            if (User(sessionToken) is null)
            {
                return InspectionDbStatus.Unauthorized;
            }

            if (seconds is < 0 or > InspectionDbRules.MaxAutoRecordSeconds)
            {
                return InspectionDbStatus.InvalidInput;
            }

            if (!Projects.TryGetValue(projectId, out var project) || project.IsArchived)
            {
                return InspectionDbStatus.ProjectUnavailable;
            }

            project.AutoRecordSeconds = seconds;
            return InspectionDbStatus.Done;
        }, cancellationToken);

    public Task<ChampionRecord> GetChampionAsync(byte[] sessionToken, int projectId, CancellationToken cancellationToken) =>
        Run(nameof(GetChampionAsync), sessionToken, () =>
        {
            if (User(sessionToken) is null)
            {
                return new ChampionRecord(InspectionDbStatus.Unauthorized, null, []);
            }

            if (!Projects.TryGetValue(projectId, out var project) || project.IsArchived)
            {
                return new ChampionRecord(InspectionDbStatus.ProjectUnavailable, null, []);
            }

            return project.Champion is { } champion
                ? new ChampionRecord(InspectionDbStatus.Done, champion, [.. project.DefectTypes.OrderBy(t => t.ClassIndex)])
                : new ChampionRecord(InspectionDbStatus.NoChampion, null, []);
        }, cancellationToken);

    public Task<AddInspectionRecord> AddInspectionAsync(byte[] sessionToken, NewInspection inspection, CancellationToken cancellationToken)
    {
        Added.Add(inspection);
        return Run(nameof(AddInspectionAsync), sessionToken, () =>
        {
            if (AddScript.TryDequeue(out var scripted))
            {
                return scripted;
            }

            // The order of usp_Inspections_Add: session, rules, project, image key, Champion, class.
            if (User(sessionToken) is not { } user)
            {
                return Refused(InspectionDbStatus.Unauthorized);
            }

            if (!FollowsRules(inspection))
            {
                return Refused(InspectionDbStatus.InvalidInput);
            }

            if (!Projects.TryGetValue(inspection.ProjectId, out var project) || project.IsArchived)
            {
                return Refused(InspectionDbStatus.ProjectUnavailable);
            }

            if (Inspections.Any(i => i.ImageKey == inspection.ImageKey))
            {
                return Refused(InspectionDbStatus.AlreadyRecorded);
            }

            if (project.Champion is not { } champion || champion.ModelKey != inspection.ModelKey)
            {
                return Refused(InspectionDbStatus.NotChampion);
            }

            InspectionDefectTypeRow? type = null;
            if (inspection.DefectClassIndex is { } classIndex)
            {
                type = project.DefectTypes.FirstOrDefault(t => t.ClassIndex == classIndex);
                if (type is null)
                {
                    return Refused(InspectionDbStatus.InvalidInput);
                }
            }

            var createdAt = Truncate(Clock());
            var row = new InspectionRow(
                _nextInspectionId++, project.ProjectId, inspection.ImageKey, inspection.HasMask, inspection.Source, inspection.OriginalName,
                champion.ModelKey, champion.Version, inspection.IsDefect, inspection.DefectProbability, inspection.Threshold, type?.DefectTypeId,
                inspection.PatchcoreScore, inspection.SegformerScore, inspection.UnetppScore, inspection.DefectPixels, inspection.InferenceMs,
                user.UserId, createdAt, project.Name, project.StorageKey, user.Username, type?.Name, type?.ClassIndex);
            Inspections.Add(row);

            // Retention: the newest KeptPerProject of the project stay.
            var old = Inspections.Where(i => i.ProjectId == project.ProjectId)
                .OrderByDescending(i => i.InspectionId)
                .Skip(KeptPerProject)
                .ToList();
            foreach (var removed in old)
            {
                Inspections.Remove(removed);
            }

            return new AddInspectionRecord(
                InspectionDbStatus.Done, row.InspectionId, createdAt, [.. old.Select(static i => new RemovedInspection(i.ImageKey, i.HasMask))]);
        }, cancellationToken);
    }

    public Task<InspectionListRecord> ListInspectionsAsync(byte[] sessionToken, InspectionFilter filter, CancellationToken cancellationToken)
    {
        Filters.Add(filter);
        return Run(nameof(ListInspectionsAsync), sessionToken, () =>
        {
            if (User(sessionToken) is null)
            {
                return new InspectionListRecord(InspectionDbStatus.Unauthorized, []);
            }

            DateTime? from = filter.FromUtc is { } f ? Truncate(f) : null;
            DateTime? to = filter.ToUtc is { } t ? Truncate(t) : null;
            if (filter.Take is < 1 or > InspectionDbRules.MaxTake
                || filter.ProjectId < 1
                || (filter.Source is { } source && !Enum.IsDefined(source))
                || from > to
                || filter.BeforeId < 1)
            {
                return new InspectionListRecord(InspectionDbStatus.InvalidInput, []);
            }

            var rows = Inspections
                .Where(i => i.InspectionId < (filter.BeforeId ?? long.MaxValue)
                    && (filter.ProjectId is null || i.ProjectId == filter.ProjectId)
                    && (filter.IsDefect is null || i.IsDefect == filter.IsDefect)
                    && (filter.Source is null || i.Source == filter.Source)
                    && (from is null || i.CreatedAtUtc >= from)
                    && (to is null || i.CreatedAtUtc < to))
                .OrderByDescending(i => i.InspectionId)
                .Take(filter.Take)
                .ToList();
            return new InspectionListRecord(InspectionDbStatus.Done, rows);
        }, cancellationToken);
    }

    /// <summary>The checks of usp_Inspections_Add that refuse with 2 (and CK_Inspections_*).</summary>
    public static bool FollowsRules(NewInspection n)
    {
        static bool Probability(double v) => v is >= 0 and <= 1;

        var nameOk = n.Source switch
        {
            InspectionDbSource.Folder => n.OriginalName is { Length: >= 1 and <= InspectionDbRules.OriginalNameMaxLength } name
                && !name.Any(char.IsControl) && name.IndexOfAny(['\\', '/']) < 0,
            InspectionDbSource.Camera => n.OriginalName is null,
            _ => false,
        };

        return n.ImageKey != Guid.Empty
            && n.ModelKey != Guid.Empty
            && nameOk
            && Probability(n.DefectProbability)
            && Probability(n.Threshold)
            && n.IsDefect == (n.DefectProbability >= n.Threshold)
            && n.PatchcoreScore >= 0 && double.IsFinite(n.PatchcoreScore)
            && Probability(n.SegformerScore)
            && Probability(n.UnetppScore)
            && n.DefectPixels is >= 0 and <= InspectionDbRules.MaxDefectPixels
            && n.HasMask == (n.DefectPixels > 0)
            && n.InferenceMs is >= 0 and <= InspectionDbRules.MaxInferenceMs
            && (n.DefectClassIndex is { } c ? c >= 1 && n.IsDefect && n.DefectPixels > 0 : !(n.IsDefect && n.DefectPixels > 0));
    }

    private static AddInspectionRecord Refused(InspectionDbStatus status) => new(status, null, null, []);

    private static DateTime Truncate(DateTime value) =>
        new(value.Ticks - (value.Ticks % TimeSpan.TicksPerMillisecond), DateTimeKind.Utc);

    private (int UserId, string Username)? User(byte[] token) =>
        _sessions.TryGetValue(Convert.ToHexString(token), out var user) ? user : null;

    private Task<T> Run<T>(string call, byte[] token, Func<T> answer, CancellationToken cancellationToken)
    {
        Calls.Add(call);
        ReceivedTokens.Add(token);
        TokenValues.Add([.. token]);
        Cancellation.Add((call, cancellationToken.CanBeCanceled));
        Journal.Add("inspection:" + call);
        OnCall?.Invoke(call);
        if (Exception is { } exception && (ThrowOnCall is null || ThrowOnCall == call))
        {
            return Task.FromException<T>(exception);
        }

        return HeldCall == call ? HeldAsync(answer) : Task.FromResult(answer());
    }

    private async Task<T> HeldAsync<T>(Func<T> answer)
    {
        await HeldCallGate.Task;
        return answer();
    }
}

/// <summary>A project of <see cref="FakeInspectionRepository"/>.</summary>
internal sealed class FakeInspectionProject(int projectId, Guid storageKey, string name)
{
    public int ProjectId { get; } = projectId;

    public Guid StorageKey { get; } = storageKey;

    public string Name { get; set; } = name;

    public bool IsArchived { get; set; }

    public RegionOfInterest? Roi { get; set; }

    public int AutoRecordSeconds { get; set; }

    /// <summary>Changing it makes Adds with the previous model key answer NotChampion.</summary>
    public ChampionModelRecord? Champion { get; set; }

    public List<InspectionDefectTypeRow> DefectTypes { get; } = [];
}
