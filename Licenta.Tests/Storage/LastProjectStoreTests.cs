using System.Text;
using Licenta.Core.Auth;
using Licenta.Core.Storage;
using Licenta.Core.ViewModels;
using Licenta.Tests.Fakes;

namespace Licenta.Tests.Storage;

/// <summary>The last project of each user on this computer, and the window selection that uses it.</summary>
public sealed class LastProjectStoreTests : IDisposable
{
    private readonly FakeProjectStore _files = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly LastProjectStore _store;

    public LastProjectStoreTests()
    {
        _store = new LastProjectStore(_files, _logs.CreateLogger<LastProjectStore>());
    }

    public void Dispose()
    {
        _store.Dispose();
        _logs.Dispose();
    }

    [Fact]
    public async Task A_saved_project_is_read_back_for_its_user_only()
    {
        await _store.SaveAsync(7, 42);

        Assert.Equal(42, await _store.LoadAsync(7));
        Assert.Null(await _store.LoadAsync(8));
        Assert.Equal("42", Encoding.ASCII.GetString(_files.Files[LastProjectStore.PathFor(7)]));
    }

    [Fact]
    public async Task Saving_again_replaces_the_value()
    {
        await _store.SaveAsync(7, 42);
        await _store.SaveAsync(7, 3);

        Assert.Equal(3, await _store.LoadAsync(7));
    }

    [Fact]
    public async Task The_last_of_quick_saves_is_the_one_kept()
    {
        for (var i = 1; i <= 50; i++)
        {
            _store.Save(7, i);
        }

        // Read back at once: the newest choice, written or not yet.
        Assert.Equal(50, await _store.LoadAsync(7));
        var until = DateTime.UtcNow.AddSeconds(15);
        while (!_files.Files.TryGetValue(LastProjectStore.PathFor(7), out var content) || Encoding.ASCII.GetString(content) != "50")
        {
            Assert.True(DateTime.UtcNow < until, "The newest value was not written.");
            await Task.Delay(5);
        }
    }

    [Fact]
    public async Task Save_runs_in_the_background()
    {
        _store.Save(7, 42);

        var until = DateTime.UtcNow.AddSeconds(15);
        while (!_files.Files.ContainsKey(LastProjectStore.PathFor(7)))
        {
            Assert.True(DateTime.UtcNow < until);
            await Task.Delay(5);
        }

        Assert.Equal(42, await _store.LoadAsync(7));
    }

    [Theory]
    [InlineData(0, 5)]
    [InlineData(-1, 5)]
    [InlineData(7, 0)]
    [InlineData(7, -3)]
    public async Task Invalid_ids_are_not_stored(int userId, int projectId)
    {
        _store.Save(userId, projectId);
        await Task.Delay(50);

        Assert.Empty(_files.Files);
        Assert.Null(await _store.LoadAsync(userId));
    }

    [Theory]
    [InlineData("abc")]
    [InlineData("-5")]
    [InlineData("0")]
    [InlineData(" 5")]
    [InlineData("99999999999")]
    [InlineData("")]
    public async Task A_damaged_file_counts_as_nothing_stored(string content)
    {
        _files.Files[LastProjectStore.PathFor(7)] = Encoding.ASCII.GetBytes(content);

        Assert.Null(await _store.LoadAsync(7));
    }

    [Fact]
    public async Task A_file_over_the_limit_counts_as_nothing_stored()
    {
        _files.Files[LastProjectStore.PathFor(7)] = new byte[LastProjectStore.MaxFileBytes + 1];

        Assert.Null(await _store.LoadAsync(7));
        Assert.Contains(_logs.Entries, e => e.EventId.Id == 8210);
    }

    [Fact]
    public async Task A_disk_failure_is_logged_and_never_thrown()
    {
        _files.FailReads = true;
        Assert.Null(await _store.LoadAsync(7));

        _files.FailDeletes = true;
        await _store.SaveAsync(7, 42);

        Assert.Equal(2, _logs.Entries.Count(e => e.EventId.Id == 8210));
    }

    [Fact]
    public async Task A_save_after_the_store_is_disposed_is_dropped_quietly()
    {
        _store.Dispose();

        await _store.SaveAsync(7, 42);

        Assert.Empty(_files.Files);
    }

    [Fact]
    public void The_constructor_refuses_missing_dependencies()
    {
        Assert.Throws<ArgumentNullException>(() => new LastProjectStore(null!, _logs.CreateLogger<LastProjectStore>()));
        Assert.Throws<ArgumentNullException>(() => new LastProjectStore(_files, null!));
    }

    // ----- ProjectSelection -----

    private static FakeSessionContext Session(int userId = 7) => new(new AuthenticatedUser(userId, "operator", Role.Operator));

    [Fact]
    public async Task A_window_starts_with_the_project_kept_for_its_user()
    {
        var store = new FakeLastProjectStore();
        store.Projects[7] = 42;
        var selection = new ProjectSelection(store, Session());

        Assert.Null(selection.ProjectId);
        Assert.Equal(42, await selection.GetProjectIdAsync(CancellationToken.None));
        Assert.Equal(42, await selection.GetProjectIdAsync(CancellationToken.None));
        Assert.Equal(1, store.Loads);
    }

    [Fact]
    public async Task Choosing_a_project_keeps_it_and_wins_over_a_load_still_running()
    {
        var store = new FakeLastProjectStore { LoadGate = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously) };
        store.Projects[7] = 42;
        var selection = new ProjectSelection(store, Session());

        var loading = selection.GetProjectIdAsync(CancellationToken.None);
        selection.ProjectId = 5;
        store.LoadGate.SetResult();

        Assert.Equal(5, await loading);
        Assert.Equal(5, selection.ProjectId);
        Assert.Equal([(7, 5)], store.Saves);
    }

    [Fact]
    public async Task Clearing_the_choice_keeps_the_last_project_stored()
    {
        var store = new FakeLastProjectStore();
        var selection = new ProjectSelection(store, Session()) { ProjectId = 5 };

        selection.ProjectId = null;
        selection.ProjectId = 5;
        selection.ProjectId = 5;

        Assert.Equal([(7, 5), (7, 5)], store.Saves);
        Assert.Equal(5, await selection.GetProjectIdAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Without_a_user_nothing_is_loaded()
    {
        var store = new FakeLastProjectStore();
        store.Projects[0] = 42;
        var selection = new ProjectSelection(store, new FakeSessionContext());

        Assert.Null(await selection.GetProjectIdAsync(CancellationToken.None));
        Assert.Equal(0, store.Loads);
    }

    [Fact]
    public async Task A_selection_without_a_store_only_remembers_in_memory()
    {
        var selection = new ProjectSelection { ProjectId = 3 };

        Assert.Equal(3, await selection.GetProjectIdAsync(CancellationToken.None));
    }
}
