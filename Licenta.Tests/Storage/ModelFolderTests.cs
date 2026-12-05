using System.Security.Cryptography;
using Licenta.Core.Storage;

namespace Licenta.Tests.Storage;

/// <summary>The model folders of a project: hashing the files the ML server wrote and deleting a folder, on real folders.</summary>
public sealed class ModelFolderTests : IDisposable
{
    private static readonly Guid Storage = Guid.Parse("00112233-4455-6677-8899-aabbccddeeff");
    private static readonly Guid Model = Guid.Parse("ffeeddcc-bbaa-9988-7766-554433221100");

    private readonly TempDirectory _temp = new();
    private readonly TempDirectory _outside = new();
    private readonly ProjectStore _store;

    public ModelFolderTests()
    {
        _store = new ProjectStore(new FixedRootGuard(SafeFile.CanonicalDirectory(_temp.Path)));
    }

    public void Dispose()
    {
        _temp.Dispose();
        _outside.Dispose();
    }

    private string Full(string relative) => Path.Combine(_temp.Path, relative.Replace('/', Path.DirectorySeparatorChar));

    private string ModelFolder => Full(ProjectPaths.ModelFolder(Storage, Model));

    private void WriteModel(params string[] names)
    {
        Directory.CreateDirectory(ModelFolder);
        foreach (var name in names)
        {
            File.WriteAllBytes(Path.Combine(ModelFolder, name), [1, 2, 3]);
        }
    }

    // ----- paths -----

    [Fact]
    public void The_model_paths_are_built_from_keys_and_the_four_fixed_names()
    {
        Assert.Equal("projects/00112233445566778899aabbccddeeff/models/ffeeddccbbaa99887766554433221100", ProjectPaths.ModelFolder(Storage, Model));
        Assert.Equal(
            "projects/00112233445566778899aabbccddeeff/models/ffeeddccbbaa99887766554433221100/meta.json",
            ProjectPaths.ModelFile(Storage, Model, ProjectPaths.MetaFile));
        Assert.Equal(["patchcore.safetensors", "segformer.safetensors", "unetpp.safetensors", "meta.json"], ProjectPaths.ModelFiles);
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectPaths.ModelFile(Storage, Model, "../../work/x.png"));
        Assert.Throws<ArgumentOutOfRangeException>(() => ProjectPaths.ModelFile(Storage, Model, "weights.pt"));

        var root = SafeFile.CanonicalDirectory(_temp.Path);
        foreach (var name in ProjectPaths.ModelFiles)
        {
            SafeFile.Resolve(root, ProjectPaths.ModelFile(Storage, Model, name));
        }
    }

    [Theory]
    [InlineData("patchcore.safetensors", true)]
    [InlineData("meta.json", true)]
    [InlineData(".meta.json.0123456789abcdef.partial", true)]
    [InlineData(".patchcore.safetensors.fedcba9876543210.partial", true)]
    [InlineData(".meta.json.0123456789abcde.partial", false)]
    [InlineData(".meta.json.0123456789ABCDEF.partial", false)]
    [InlineData(".meta.json.0123456789abcdeg.partial", false)]
    [InlineData(".notes.txt.0123456789abcdef.partial", false)]
    [InlineData("meta.json.0123456789abcdef.partial", false)]
    [InlineData(".meta.json.0123456789abcdef.partial.exe", false)]
    [InlineData("x.tmp", false)]
    [InlineData(".partial", false)]
    [InlineData("notes.txt", false)]
    [InlineData("META.JSON", false)]
    [InlineData("", false)]
    public void Only_the_known_files_and_temporary_files_belong_to_a_model_folder(string name, bool expected) =>
        Assert.Equal(expected, ProjectPaths.IsModelFolderEntry(name));

    // ----- hashing -----

    [Fact]
    public async Task A_file_is_hashed_with_its_size()
    {
        var content = Enumerable.Range(0, 3 * 1024 * 1024 + 17).Select(i => (byte)(i * 7)).ToArray();
        Directory.CreateDirectory(ModelFolder);
        await File.WriteAllBytesAsync(Path.Combine(ModelFolder, ProjectPaths.PatchcoreFile), content);

        var digest = await _store.HashAsync(ProjectPaths.ModelFile(Storage, Model, ProjectPaths.PatchcoreFile), ProjectPaths.MaxModelFileBytes, CancellationToken.None);

        Assert.Equal(SHA256.HashData(content), digest.Sha256);
        Assert.Equal(content.Length, digest.Size);
    }

    [Fact]
    public async Task An_empty_file_has_the_hash_of_nothing()
    {
        WriteModel();
        await File.WriteAllBytesAsync(Path.Combine(ModelFolder, ProjectPaths.MetaFile), []);

        var digest = await _store.HashAsync(ProjectPaths.ModelFile(Storage, Model, ProjectPaths.MetaFile), 10, CancellationToken.None);

        Assert.Equal(SHA256.HashData([]), digest.Sha256);
        Assert.Equal(0, digest.Size);
    }

    [Fact]
    public async Task A_file_over_the_limit_is_refused()
    {
        WriteModel(ProjectPaths.MetaFile);

        await Assert.ThrowsAsync<StorageException>(() => _store.HashAsync(ProjectPaths.ModelFile(Storage, Model, ProjectPaths.MetaFile), 2, CancellationToken.None));
    }

    [Fact]
    public async Task A_missing_file_is_a_storage_error()
    {
        await Assert.ThrowsAsync<StorageException>(() => _store.HashAsync(ProjectPaths.ModelFile(Storage, Model, ProjectPaths.MetaFile), 10, CancellationToken.None));
    }

    [Fact]
    public async Task Hashing_can_be_cancelled()
    {
        WriteModel(ProjectPaths.MetaFile);
        using var cancellation = new CancellationTokenSource();
        await cancellation.CancelAsync();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => _store.HashAsync(ProjectPaths.ModelFile(Storage, Model, ProjectPaths.MetaFile), 10, cancellation.Token));
    }

    [Fact]
    public async Task A_path_out_of_the_data_folder_is_refused()
    {
        await Assert.ThrowsAnyAsync<Exception>(() => _store.HashAsync("../outside.bin", 10, CancellationToken.None));
    }

    [WindowsFact]
    public async Task A_file_reached_through_a_junction_is_not_hashed()
    {
        // projects/<storage>/models is a junction to a folder outside the data folder.
        File.WriteAllBytes(Path.Combine(_outside.Path, ProjectPaths.MetaFile), [1, 2, 3]);
        var models = Full($"projects/{Storage:N}/models");
        Directory.CreateDirectory(Path.GetDirectoryName(models)!);
        Directory.CreateDirectory(Path.Combine(_outside.Path, Model.ToString("N")));
        File.WriteAllBytes(Path.Combine(_outside.Path, Model.ToString("N"), ProjectPaths.MetaFile), [1, 2, 3]);
        Links.Junction(models, _outside.Path);

        await Assert.ThrowsAnyAsync<Exception>(() => _store.HashAsync(ProjectPaths.ModelFile(Storage, Model, ProjectPaths.MetaFile), 10, CancellationToken.None));
    }

    // ----- deleting -----

    [Fact]
    public void A_model_folder_is_deleted_with_its_files_and_temporary_files()
    {
        WriteModel([.. ProjectPaths.ModelFiles, ".meta.json.0a1b2c3d4e5f6071.partial"]);

        _store.DeleteModelFolder(Storage, Model);

        Assert.False(Directory.Exists(ModelFolder));
        Assert.True(Directory.Exists(Full($"projects/{Storage:N}/models")));
    }

    [Fact]
    public void A_folder_that_does_not_exist_is_nothing_to_delete()
    {
        _store.DeleteModelFolder(Storage, Model);

        Assert.False(Directory.Exists(ModelFolder));
    }

    [Fact]
    public void A_folder_with_a_file_nobody_knows_is_kept_with_that_file()
    {
        WriteModel(ProjectPaths.MetaFile, "notes.txt");

        Assert.Throws<StorageException>(() => _store.DeleteModelFolder(Storage, Model));

        // The known file is gone; the unknown one and the folder stay for a person to look at.
        Assert.False(File.Exists(Path.Combine(ModelFolder, ProjectPaths.MetaFile)));
        Assert.True(File.Exists(Path.Combine(ModelFolder, "notes.txt")));
    }

    [Fact]
    public void A_sub_folder_is_never_deleted()
    {
        WriteModel(ProjectPaths.MetaFile);
        Directory.CreateDirectory(Path.Combine(ModelFolder, ".meta.json.0a1b2c3d4e5f6071.partial"));
        File.WriteAllText(Path.Combine(ModelFolder, ".meta.json.0a1b2c3d4e5f6071.partial", "keep.txt"), "x");

        Assert.Throws<StorageException>(() => _store.DeleteModelFolder(Storage, Model));

        Assert.True(File.Exists(Path.Combine(ModelFolder, ".meta.json.0a1b2c3d4e5f6071.partial", "keep.txt")));
    }

    // ----- listing -----

    [Fact]
    public void A_project_without_a_models_folder_has_no_model_folders()
    {
        Assert.Empty(_store.ListModelFolders(Storage));

        Directory.CreateDirectory(Full($"projects/{Storage:N}"));
        Assert.Empty(_store.ListModelFolders(Storage));
    }

    [Fact]
    public void Only_real_folders_named_by_a_key_are_listed()
    {
        WriteModel(ProjectPaths.MetaFile);
        var second = Guid.Parse("0a0b0c0d-0e0f-1011-1213-141516171819");
        var models = Full(ProjectPaths.ModelsFolder(Storage));
        Directory.CreateDirectory(Path.Combine(models, second.ToString("N")));
        Directory.CreateDirectory(Path.Combine(models, "notes"));
        Directory.CreateDirectory(Path.Combine(models, second.ToString("D")));
        Directory.CreateDirectory(Path.Combine(models, new string('g', 32)));
        File.WriteAllBytes(Path.Combine(models, new string('a', 32)), [1]);

        // Another project's folders are not this project's.
        Directory.CreateDirectory(Full(ProjectPaths.ModelFolder(Guid.NewGuid(), Guid.NewGuid())));

        Assert.Equal(new[] { Model, second }.Order(), _store.ListModelFolders(Storage).Order());
    }

    [WindowsFact]
    public void A_model_folder_that_is_a_junction_is_not_listed()
    {
        WriteModel(ProjectPaths.MetaFile);
        var linked = Guid.Parse("0a0b0c0d-0e0f-1011-1213-141516171819");
        Links.Junction(Path.Combine(Full(ProjectPaths.ModelsFolder(Storage)), linked.ToString("N")), _outside.Path);

        Assert.Equal([Model], _store.ListModelFolders(Storage));
    }

    [WindowsFact]
    public void A_models_folder_that_is_a_junction_is_refused()
    {
        Directory.CreateDirectory(Path.Combine(_outside.Path, Model.ToString("N")));
        var models = Full(ProjectPaths.ModelsFolder(Storage));
        Directory.CreateDirectory(Path.GetDirectoryName(models)!);
        Links.Junction(models, _outside.Path);

        Assert.Throws<StorageException>(() => _store.ListModelFolders(Storage));
    }

    [WindowsFact]
    public void A_model_folder_that_is_a_junction_is_refused_and_its_target_untouched()
    {
        var target = Path.Combine(_outside.Path, "elsewhere");
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(target, ProjectPaths.MetaFile), [1]);
        Directory.CreateDirectory(Path.GetDirectoryName(ModelFolder)!);
        Links.Junction(ModelFolder, target);

        Assert.ThrowsAny<Exception>(() => _store.DeleteModelFolder(Storage, Model));

        Assert.True(File.Exists(Path.Combine(target, ProjectPaths.MetaFile)));
    }

    [WindowsFact]
    public void A_model_folder_under_a_junction_is_refused_and_the_target_untouched()
    {
        var target = Path.Combine(_outside.Path, Model.ToString("N"));
        Directory.CreateDirectory(target);
        File.WriteAllBytes(Path.Combine(target, ProjectPaths.MetaFile), [1]);
        var models = Full($"projects/{Storage:N}/models");
        Directory.CreateDirectory(Path.GetDirectoryName(models)!);
        Links.Junction(models, _outside.Path);

        Assert.ThrowsAny<Exception>(() => _store.DeleteModelFolder(Storage, Model));

        Assert.True(File.Exists(Path.Combine(target, ProjectPaths.MetaFile)));
    }
}
