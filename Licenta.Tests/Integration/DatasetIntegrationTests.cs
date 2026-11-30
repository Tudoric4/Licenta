using System.Data;
using System.Globalization;
using System.Security.Cryptography;
using Licenta.Core.Auth;
using Licenta.Core.Data;
using Licenta.Core.Dataset;
using Microsoft.Data.SqlClient;
using Microsoft.Extensions.Options;

namespace Licenta.Tests.Integration;

/// <summary>
/// Migration 003 (docs/dataset.md): every procedure of projects, defect types, images and
/// annotations, through <see cref="IDatasetRepository"/> and directly as the low-privilege login.
/// </summary>
[Collection(SqlServerTests.Name)]
public sealed class DatasetIntegrationTests(SharedDatabaseFixture fixture)
{
    private DatasetTestKit Kit { get; } = new(fixture.Database);

    private IDatasetRepository Repo => Kit.Repository;

    private static CancellationToken None => CancellationToken.None;

    // ----- Projects -----

    [SqlFact]
    public async Task Project_create_list_update_and_archive_round_trip()
    {
        var token = await Kit.AdminTokenAsync();
        var name = DatasetTestKit.UniqueName("Line");

        var created = await Repo.CreateProjectAsync(token, name, "Bottle caps, station 3", 25, None);
        Assert.Equal(DatasetDbStatus.Done, created.Status);
        Assert.True(created.ProjectId > 0);
        Assert.NotEqual(Guid.Empty, created.StorageKey!.Value);
        var id = created.ProjectId!.Value;

        var listed = Assert.Single((await Repo.ListProjectsAsync(token, false, None)).Projects, p => p.ProjectId == id);
        Assert.Equal(name, listed.Name);
        Assert.Equal("Bottle caps, station 3", listed.Description);
        Assert.False(listed.IsArchived);
        Assert.Equal(created.StorageKey, listed.StorageKey);
        Assert.Equal(25, listed.TestPercent);
        Assert.Null(listed.Roi);
        Assert.Equal(DateTimeKind.Utc, listed.CreatedAtUtc.Kind);
        Assert.InRange(listed.CreatedAtUtc, DateTime.UtcNow.AddMinutes(-5), DateTime.UtcNow.AddMinutes(1));
        Assert.Equal(new ProjectCounts(0, 0, 0, 0, 0), listed.Counts);

        // Ordered by name.
        var all = (await Repo.ListProjectsAsync(token, true, None)).Projects;
        Assert.Equal(all.Select(p => p.Name).Order(StringComparer.OrdinalIgnoreCase), all.Select(p => p.Name));

        var renamed = name + " v2";
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateProjectAsync(token, id, renamed, null, None));
        listed = Assert.Single((await Repo.ListProjectsAsync(token, false, None)).Projects, p => p.ProjectId == id);
        Assert.Equal(renamed, listed.Name);
        Assert.Null(listed.Description);

        // The same values again: done, nothing written.
        var updatedAt = await Kit.ProjectUpdatedAtAsync(id);
        await Task.Delay(20);
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateProjectAsync(token, id, renamed, null, None));
        Assert.Equal(updatedAt, await Kit.ProjectUpdatedAtAsync(id));

        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectArchivedAsync(token, id, true, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectArchivedAsync(token, id, true, None));
        Assert.DoesNotContain((await Repo.ListProjectsAsync(token, false, None)).Projects, p => p.ProjectId == id);
        Assert.True(Assert.Single((await Repo.ListProjectsAsync(token, true, None)).Projects, p => p.ProjectId == id).IsArchived);

        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectArchivedAsync(token, id, false, None));
        Assert.False(Assert.Single((await Repo.ListProjectsAsync(token, false, None)).Projects, p => p.ProjectId == id).IsArchived);
    }

    [SqlFact]
    public async Task Project_names_are_unique_without_regard_to_case()
    {
        var token = await Kit.AdminTokenAsync();
        var name = DatasetTestKit.UniqueName("Case");
        var first = await Kit.CreateProjectAsync(token, name);
        var second = await Kit.CreateProjectAsync(token);

        var before = await Kit.CountProjectsAsync();
        Assert.Equal(DatasetDbStatus.Duplicate, (await Repo.CreateProjectAsync(token, name.ToUpperInvariant(), null, 20, None)).Status);
        Assert.Equal(DatasetDbStatus.Duplicate, (await Repo.CreateProjectAsync(token, name.ToLowerInvariant(), null, 20, None)).Status);
        Assert.Equal(DatasetDbStatus.Duplicate, await Repo.UpdateProjectAsync(token, second, name.ToLowerInvariant(), null, None));
        Assert.Equal(before, await Kit.CountProjectsAsync());

        // A change of case of the project's own name is a change, and allowed.
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateProjectAsync(token, first, name.ToUpperInvariant(), null, None));
        Assert.Equal(name.ToUpperInvariant(), Assert.Single((await Repo.ListProjectsAsync(token, true, None)).Projects, p => p.ProjectId == first).Name);
    }

    [SqlFact]
    public async Task Project_create_and_update_refuse_invalid_input()
    {
        var token = await Kit.AdminTokenAsync();
        var existing = await Kit.CreateProjectAsync(token);
        var good = DatasetTestKit.UniqueName("Valid");

        var cases = new (string Label, string? Name, string? Description, int TestPercent)[]
        {
            ("empty name", "", null, 20),
            ("leading space", " " + good, null, 20),
            ("trailing space", good + " ", null, 20),
            ("trailing no-break space", good + " ", null, 20),
            ("leading ideographic space", "　" + good, null, 20),
            ("tab inside", "a\tb" + good, null, 20),
            ("control character", good + "\u0001x", null, 20),
            ("C1 control character", good + "\u0085x", null, 20),
            ("NUL", good + "\0x", null, 20),
            ("101 characters", new string('n', 101), null, 20),
            ("300 characters", new string('n', 300), null, 20),
            ("empty description", good, "", 20),
            ("untrimmed description", good, " text", 20),
            ("description with a newline", good, "line 1\nline 2", 20),
            ("501-character description", good, new string('d', 501), 20),
            ("test percent 4", good, null, 4),
            ("test percent 51", good, null, 51),
            ("test percent 0", good, null, 0),
            ("test percent 255", good, null, 255),
            ("test percent -1", good, null, -1),
            ("test percent 1000", good, null, 1000),
        };

        var before = await Kit.CountProjectsAsync();
        var failures = new List<string>();
        foreach (var c in cases)
        {
            var create = await Repo.CreateProjectAsync(token, c.Name!, c.Description, c.TestPercent, None);
            if (create.Status != DatasetDbStatus.InvalidInput || create.ProjectId is not null || create.StorageKey is not null)
            {
                failures.Add($"create, {c.Label}: {create}");
            }

            if (c.TestPercent == 20)
            {
                var update = await Repo.UpdateProjectAsync(token, existing, c.Name!, c.Description, None);
                if (update != DatasetDbStatus.InvalidInput)
                {
                    failures.Add($"update, {c.Label}: {update}");
                }
            }
        }

        // NULL name and NULL test percent can only come from a direct call.
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Projects_Create", DatasetTestKit.Token(token), DatasetTestKit.NVarChar("@Name", null), DatasetTestKit.NVarChar("@Description", null), DatasetTestKit.TinyInt("@TestPercent", 20)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Projects_Create", DatasetTestKit.Token(token), DatasetTestKit.NVarChar("@Name", good), DatasetTestKit.NVarChar("@Description", null), DatasetTestKit.TinyInt("@TestPercent", null)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Projects_Update", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null), DatasetTestKit.NVarChar("@Name", good), DatasetTestKit.NVarChar("@Description", null)));

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.CountProjectsAsync());

        // The limits themselves are accepted.
        var longest = DatasetTestKit.UniqueName("L") + new string('x', 100);
        longest = longest[..100];
        var maxed = await Repo.CreateProjectAsync(token, longest, new string('d', 500), 50, None);
        Assert.Equal(DatasetDbStatus.Done, maxed.Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CreateProjectAsync(token, DatasetTestKit.UniqueName("Min"), null, 5, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.CreateProjectAsync(token, "Ünïcødé " + DatasetTestKit.UniqueName("名前"), "Descriere cu diacritice: ăîșț", 20, None)).Status);
    }

    [SqlFact]
    public async Task Region_of_interest_is_validated_and_frozen_once_the_project_has_images()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);

        var roi = new RegionOfInterest(1000, 2000, 5000, 4000);
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectRoiAsync(token, id, roi, None));
        Assert.Equal(roi, (await Kit.ProjectAsync(token, id)).Roi);
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectRoiAsync(token, id, null, None));
        Assert.Null((await Kit.ProjectAsync(token, id)).Roi);

        var full = new RegionOfInterest(0, 0, RegionOfInterest.Full, RegionOfInterest.Full);
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectRoiAsync(token, id, full, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectRoiAsync(token, id, new RegionOfInterest(9500, 9500, 500, 500), None));

        var invalid = new[]
        {
            new RegionOfInterest(-1, 0, 5000, 5000),
            new RegionOfInterest(0, -1, 5000, 5000),
            new RegionOfInterest(0, 0, 499, 5000),
            new RegionOfInterest(0, 0, 5000, 499),
            new RegionOfInterest(5001, 0, 5000, 5000),
            new RegionOfInterest(0, 5001, 5000, 5000),
            new RegionOfInterest(int.MaxValue, 0, int.MaxValue, 5000),
            new RegionOfInterest(0, 0, int.MaxValue, 5000),
            new RegionOfInterest(int.MinValue, 0, 5000, 5000),
            new RegionOfInterest(0, 0, int.MinValue, int.MinValue),
        };
        foreach (var r in invalid)
        {
            Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.SetProjectRoiAsync(token, id, r, None));
        }

        // Partly NULL: only a direct call can send it.
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Projects_SetRoi", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", id),
            DatasetTestKit.Int("@RoiX", 0), DatasetTestKit.Int("@RoiY", 0), DatasetTestKit.Int("@RoiWidth", 5000), DatasetTestKit.Int("@RoiHeight", null)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Projects_SetRoi", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", id),
            DatasetTestKit.Int("@RoiX", null), DatasetTestKit.Int("@RoiY", null), DatasetTestKit.Int("@RoiWidth", null), DatasetTestKit.Int("@RoiHeight", 5000)));
        Assert.Equal(new RegionOfInterest(9500, 9500, 500, 500), (await Kit.ProjectAsync(token, id)).Roi);

        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).Status);

        // The working copies were cut with this region: it can no longer change.
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.SetProjectRoiAsync(token, id, roi, None));
        Assert.Equal(DatasetDbStatus.Conflict, await Repo.SetProjectRoiAsync(token, id, null, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectRoiAsync(token, id, new RegionOfInterest(9500, 9500, 500, 500), None));
        Assert.Equal(new RegionOfInterest(9500, 9500, 500, 500), (await Kit.ProjectAsync(token, id)).Roi);
    }

    // ----- Defect types -----

    [SqlFact]
    public async Task Defect_types_get_increasing_class_indexes_that_are_never_reused()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);

        var scratch = await Repo.AddDefectTypeAsync(token, id, "Scratch", None);
        var dent = await Repo.AddDefectTypeAsync(token, id, "Dent", None);
        var crack = await Repo.AddDefectTypeAsync(token, id, "Crack", None);
        Assert.Equal([(byte)1, (byte)2, (byte)3], new[] { scratch.ClassIndex!.Value, dent.ClassIndex!.Value, crack.ClassIndex!.Value });
        Assert.All(new[] { scratch, dent, crack }, r => Assert.Equal(DatasetDbStatus.Done, r.Status));

        // Deactivated, not deleted: its index is never given again.
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateDefectTypeAsync(token, crack.DefectTypeId!.Value, "Crack", false, None));
        var stain = await Repo.AddDefectTypeAsync(token, id, "Stain", None);
        Assert.Equal((byte)4, stain.ClassIndex);

        // Rename and re-activate; the same values again write nothing and are done.
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateDefectTypeAsync(token, dent.DefectTypeId!.Value, "Deep dent", true, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateDefectTypeAsync(token, dent.DefectTypeId!.Value, "Deep dent", true, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateDefectTypeAsync(token, crack.DefectTypeId!.Value, "Crack", true, None));

        var list = await Repo.ListDefectTypesAsync(token, id, None);
        Assert.Equal(DatasetDbStatus.Done, list.Status);
        Assert.Equal(
            [
                new DefectType(scratch.DefectTypeId!.Value, id, 1, "Scratch", true),
                new DefectType(dent.DefectTypeId!.Value, id, 2, "Deep dent", true),
                new DefectType(crack.DefectTypeId!.Value, id, 3, "Crack", true),
                new DefectType(stain.DefectTypeId!.Value, id, 4, "Stain", true),
            ],
            list.Types);

        // Names are unique in the project without regard to case, and only in the project.
        Assert.Equal(DatasetDbStatus.Duplicate, (await Repo.AddDefectTypeAsync(token, id, "SCRATCH", None)).Status);
        Assert.Equal(DatasetDbStatus.Duplicate, await Repo.UpdateDefectTypeAsync(token, stain.DefectTypeId!.Value, "deep DENT", true, None));
        Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateDefectTypeAsync(token, scratch.DefectTypeId!.Value, "SCRATCH", true, None));
        var other = await Kit.CreateProjectAsync(token);
        var otherScratch = await Repo.AddDefectTypeAsync(token, other, "Scratch", None);
        Assert.Equal(DatasetDbStatus.Done, otherScratch.Status);
        Assert.Equal((byte)1, otherScratch.ClassIndex);
        Assert.Equal(4, (await Repo.ListDefectTypesAsync(token, id, None)).Types.Count);
    }

    [SqlFact]
    public async Task A_project_has_at_most_32_defect_types_counting_inactive_ones()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);
        for (var i = 1; i <= DatasetRules.MaxDefectTypesPerProject; i++)
        {
            var added = await Repo.AddDefectTypeAsync(token, id, string.Create(CultureInfo.InvariantCulture, $"Type {i}"), None);
            Assert.Equal(DatasetDbStatus.Done, added.Status);
            Assert.Equal((byte)i, added.ClassIndex);
            if (i % 3 == 0)
            {
                Assert.Equal(DatasetDbStatus.Done, await Repo.UpdateDefectTypeAsync(token, added.DefectTypeId!.Value, added.ClassIndex!.Value.ToString(CultureInfo.InvariantCulture) + " off", false, None));
            }
        }

        var refused = await Repo.AddDefectTypeAsync(token, id, "Type 33", None);
        Assert.Equal(new AddDefectTypeRecord(DatasetDbStatus.Conflict, null, null), refused);

        // Duplicate is checked before the limit.
        Assert.Equal(DatasetDbStatus.Duplicate, (await Repo.AddDefectTypeAsync(token, id, "type 1", None)).Status);
        Assert.Equal(32, (await Repo.ListDefectTypesAsync(token, id, None)).Types.Count);
    }

    [SqlFact]
    public async Task Defect_type_procedures_refuse_invalid_input_and_unknown_ids()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);
        var type = await Repo.AddDefectTypeAsync(token, id, "Burr", None);

        foreach (var name in new[] { "", " Burr2", "Burr2 ", "Bu\u0007rr", "Bu\nrr", new string('b', 61), new string('b', 200) })
        {
            Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.AddDefectTypeAsync(token, id, name, None)).Status);
            Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.UpdateDefectTypeAsync(token, type.DefectTypeId!.Value, name, true, None));
        }

        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddDefectTypeAsync(token, id, new string('b', 60), None)).Status);

        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_DefectTypes_Add", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null), DatasetTestKit.NVarChar("@Name", "Fine")));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_DefectTypes_Update", DatasetTestKit.Token(token), DatasetTestKit.Int("@DefectTypeId", type.DefectTypeId), DatasetTestKit.NVarChar("@Name", "Fine"), DatasetTestKit.Bit("@IsActive", null)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_DefectTypes_Update", DatasetTestKit.Token(token), DatasetTestKit.Int("@DefectTypeId", null), DatasetTestKit.NVarChar("@Name", "Fine"), DatasetTestKit.Bit("@IsActive", true)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_DefectTypes_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null)));

        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.AddDefectTypeAsync(token, int.MaxValue, "Fine", None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, await Repo.UpdateDefectTypeAsync(token, int.MaxValue, "Fine", true, None));
        var missing = await Repo.ListDefectTypesAsync(token, int.MaxValue, None);
        Assert.Equal(DatasetDbStatus.NotFound, missing.Status);
        Assert.Empty(missing.Types);
    }

    // ----- Images -----

    [SqlFact]
    public async Task Image_fields_round_trip_including_hashes_with_the_top_bit_set()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);

        var hashes = new ulong[] { 0, 1, 0x7FFF_FFFF_FFFF_FFFF, 0x8000_0000_0000_0000, 0xFFFF_FFFF_FFFF_FFFF, 0xDEAD_BEEF_0BAD_F00D };
        var rows = new List<NewImageRow>();
        for (var i = 0; i < hashes.Length; i++)
        {
            var sha = RandomNumberGenerator.GetBytes(32);
            if (i == 0)
            {
                sha[0] = 0x00;
                sha[31] = 0xFF;
            }

            var row = DatasetTestKit.NewImage(id) with
            {
                PerceptualHash = hashes[i],
                Sha256 = sha,
                Format = (ImageFormat)(i % 4),
                Label = i % 2 == 0 ? ImageLabel.Ok : ImageLabel.Defect,
                Source = i % 3 == 0 ? ImageSource.Camera : ImageSource.File,
                Split = i % 2 == 0 ? DatasetSplit.Train : DatasetSplit.Test,
                OriginalName = i == 1 ? " leading space is fine.png" : string.Create(CultureInfo.InvariantCulture, $"piesă {i}.png"),
                Width = 16 + i,
                Height = 12000 - i,
                FileSize = i == 0 ? 1 : DatasetRules.MaxImageFileBytes,
            };
            var added = await Repo.AddImageAsync(token, row, None);
            Assert.Equal(DatasetDbStatus.Done, added.Status);
            Assert.True(added.ImageId > 0);
            rows.Add(row);
        }

        // The largest picture the rules allow.
        var largest = DatasetTestKit.NewImage(id) with { Width = 8000, Height = 5000 };
        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, largest, None)).Status);

        var page = await Repo.ListImagesAsync(token, id, 0, 500, None);
        Assert.Equal(DatasetDbStatus.Done, page.Status);
        Assert.Equal(hashes.Length + 1, page.Images.Count);
        for (var i = 0; i < rows.Count; i++)
        {
            var expected = rows[i];
            var actual = page.Images[i];
            Assert.Equal(id, actual.ProjectId);
            Assert.Equal(expected.FileKey, actual.FileKey);
            Assert.Equal(expected.Format, actual.Format);
            Assert.Equal(expected.OriginalName, actual.OriginalName);
            Assert.Equal(expected.Label, actual.Label);
            Assert.Equal(expected.Source, actual.Source);
            Assert.Equal(expected.Split, actual.Split);
            Assert.Equal(Convert.ToHexString(expected.Sha256), actual.Sha256);
            Assert.Equal(64, actual.Sha256.Length);
            Assert.Equal(actual.Sha256.ToUpperInvariant(), actual.Sha256);
            Assert.Equal(expected.PerceptualHash, actual.PerceptualHash);
            Assert.Equal(expected.GroupKey, actual.GroupKey);
            Assert.Equal(expected.Width, actual.Width);
            Assert.Equal(expected.Height, actual.Height);
            Assert.Equal(DateTimeKind.Utc, actual.CreatedAtUtc.Kind);
            Assert.Null(actual.MaskKey);
            Assert.Equal(0, actual.DefectPixels);
        }

        // The stored bigint holds exactly the bits of the unsigned value.
        Assert.Equal(unchecked((long)0x8000_0000_0000_0000), await Kit.StoredPerceptualHashAsync(page.Images[3].ImageId));
        Assert.Equal(-1L, await Kit.StoredPerceptualHashAsync(page.Images[4].ImageId));
    }

    [SqlFact]
    public async Task Keyset_paging_returns_every_image_exactly_once()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);
        var other = await Kit.CreateProjectAsync(token);
        var expected = new List<long>();
        for (var i = 0; i < 23; i++)
        {
            expected.Add((await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id), None)).ImageId!.Value);

            // Interleaved images of another project must not appear.
            if (i % 4 == 0)
            {
                Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(other), None)).Status);
            }
        }

        foreach (var pageSize in new[] { 1, 5, 23, 500 })
        {
            var seen = new List<long>();
            var after = 0L;
            var pages = 0;
            while (true)
            {
                var page = await Repo.ListImagesAsync(token, id, after, pageSize, None);
                Assert.Equal(DatasetDbStatus.Done, page.Status);
                Assert.InRange(page.Images.Count, 0, pageSize);
                if (page.Images.Count == 0)
                {
                    break;
                }

                seen.AddRange(page.Images.Select(i => i.ImageId));
                after = page.Images[^1].ImageId;
                Assert.True(++pages <= 30, "Paging does not end.");
            }

            Assert.Equal(expected, seen);
        }

        // Starting in the middle.
        var tail = await Repo.ListImagesAsync(token, id, expected[9], 500, None);
        Assert.Equal(expected.Skip(10), tail.Images.Select(i => i.ImageId));

        foreach (var (after, size) in new[] { (0L, 0), (0L, 501), (0L, -1), (-1L, 10), (long.MinValue, 10) })
        {
            var refused = await Repo.ListImagesAsync(token, id, after, size, None);
            Assert.Equal(DatasetDbStatus.InvalidInput, refused.Status);
            Assert.Empty(refused.Images);
        }

        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Images_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", null), DatasetTestKit.BigInt("@AfterImageId", 0), DatasetTestKit.Int("@PageSize", 10)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Images_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", id), DatasetTestKit.BigInt("@AfterImageId", null), DatasetTestKit.Int("@PageSize", 10)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Images_List", DatasetTestKit.Token(token), DatasetTestKit.Int("@ProjectId", id), DatasetTestKit.BigInt("@AfterImageId", 0), DatasetTestKit.Int("@PageSize", null)));
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.ListImagesAsync(token, int.MaxValue, 0, 10, None)).Status);
    }

    [SqlFact]
    public async Task Image_add_refuses_duplicate_content_reused_keys_and_a_group_on_the_other_side()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);
        var other = await Kit.CreateProjectAsync(token);

        var first = DatasetTestKit.NewImage(id, DatasetSplit.Test);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, first, None)).Status);

        // Same content in the same project: Duplicate. In another project: fine.
        var sameContent = DatasetTestKit.NewImage(id) with { Sha256 = first.Sha256 };
        Assert.Equal(new AddImageRecord(DatasetDbStatus.Duplicate, null), await Repo.AddImageAsync(token, sameContent, None));
        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(other) with { Sha256 = first.Sha256 }, None)).Status);

        // A FileKey already used, in any project: InvalidInput.
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id) with { FileKey = first.FileKey }, None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(other) with { FileKey = first.FileKey }, None)).Status);

        // The group of the first image is in test: a near-duplicate in train is refused, in test accepted.
        Assert.Equal(DatasetDbStatus.Conflict, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Train) with { GroupKey = first.GroupKey }, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Test) with { GroupKey = first.GroupKey }, None)).Status);

        // The same GroupKey in another project is another group.
        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(other, DatasetSplit.Train) with { GroupKey = first.GroupKey }, None)).Status);

        // Duplicate is checked before the group conflict.
        Assert.Equal(DatasetDbStatus.Duplicate, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id, DatasetSplit.Train) with { GroupKey = first.GroupKey, Sha256 = first.Sha256 }, None)).Status);

        Assert.Equal(2, (await Repo.ListImagesAsync(token, id, 0, 500, None)).Images.Count);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(int.MaxValue), None)).Status);
    }

    [SqlFact]
    public async Task Image_add_refuses_every_invalid_value()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);
        var baseline = new AddImageArgs(token, id);

        var cases = new (string Label, AddImageArgs Args)[]
        {
            ("NULL project", baseline with { ProjectId = null }),
            ("NULL FileKey", baseline with { FileKey = null }),
            ("zero FileKey", baseline with { FileKey = Guid.Empty }),
            ("NULL GroupKey", baseline with { GroupKey = null }),
            ("zero GroupKey", baseline with { GroupKey = Guid.Empty }),
            ("format 'JPG'", baseline with { Format = "JPG" }),
            ("format 'jpg '", baseline with { Format = "jpg " }),
            ("format 'jpeg'", baseline with { Format = "jpeg" }),
            ("format 'gif'", baseline with { Format = "gif" }),
            ("format ''", baseline with { Format = "" }),
            ("format NULL", baseline with { Format = null }),
            ("format 'pngxx' (longer than the parameter)", baseline with { Format = "pngxx" }),
            ("label 'OK'", baseline with { Label = "OK" }),
            ("label 'ok '", baseline with { Label = "ok " }),
            ("label 'Defect'", baseline with { Label = "Defect" }),
            ("label 'defects'", baseline with { Label = "defects" }),
            ("label NULL", baseline with { Label = null }),
            ("source 'File'", baseline with { Source = "File" }),
            ("source 'file '", baseline with { Source = "file " }),
            ("source 'feedback'", baseline with { Source = "feedback" }),
            ("source 'feedback' in train", baseline with { Source = "feedback", Split = "train" }),
            ("source 'cameraaaa'", baseline with { Source = "cameraaaa" }),
            ("source NULL", baseline with { Source = null }),
            ("split 'Train'", baseline with { Split = "Train" }),
            ("split 'test '", baseline with { Split = "test " }),
            ("split 'testing'", baseline with { Split = "testing" }),
            ("split 'trained'", baseline with { Split = "trained" }),
            ("split 'validation'", baseline with { Split = "validation" }),
            ("split NULL", baseline with { Split = null }),
            ("original name ''", baseline with { OriginalName = "" }),
            ("original name with a control character", baseline with { OriginalName = "a\u001Fb.png" }),
            ("original name with a newline", baseline with { OriginalName = "a\r\nb.png" }),
            ("original name of 151 characters", baseline with { OriginalName = new string('o', 151) }),
            ("original name NULL", baseline with { OriginalName = null }),
            ("Sha256 NULL", baseline with { Sha256 = null }),
            ("PerceptualHash NULL", baseline with { PerceptualHash = null }),
            ("width 15", baseline with { Width = 15 }),
            ("width 12001", baseline with { Width = 12001 }),
            ("width NULL", baseline with { Width = null }),
            ("height 15", baseline with { Height = 15 }),
            ("height 12001", baseline with { Height = 12001 }),
            ("height -100", baseline with { Height = -100 }),
            ("height NULL", baseline with { Height = null }),
            ("more than 40 megapixels", baseline with { Width = 8000, Height = 5001 }),
            ("int overflow of width x height", baseline with { Width = int.MaxValue, Height = int.MaxValue }),
            ("file size 0", baseline with { FileSize = 0 }),
            ("file size -1", baseline with { FileSize = -1 }),
            ("file size 50 MiB + 1", baseline with { FileSize = DatasetRules.MaxImageFileBytes + 1 }),
            ("file size NULL", baseline with { FileSize = null }),
        };

        var before = await Kit.CountImagesAsync();
        var failures = new List<string>();
        foreach (var (label, args) in cases)
        {
            var status = await Kit.StatusAsync("app.usp_Images_Add", args.ToParameters());
            if (status != 2)
            {
                failures.Add($"{label}: status {status}");
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.CountImagesAsync());

        // Sanity: the baseline itself is accepted, so each refusal above is about its one change.
        Assert.Equal((byte)0, await Kit.StatusAsync("app.usp_Images_Add", baseline.ToParameters()));

        // Feedback through the repository too; and a too-long name is not cut into a valid one.
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id) with { Source = ImageSource.Feedback }, None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id) with { OriginalName = new string('o', 400) }, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id) with { OriginalName = new string('o', 150) }, None)).Status);
        Assert.Equal(before + 2, await Kit.CountImagesAsync());
    }

    [SqlFact]
    public async Task Repository_refuses_malformed_arguments_before_calling_the_database()
    {
        var token = await Kit.AdminTokenAsync();
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.AddImageAsync(token, DatasetTestKit.NewImage(1) with { Sha256 = new byte[31] }, None));
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.SaveAnnotationAsync(token, 1, Guid.NewGuid(), new byte[33], 10, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Repo.AddImageAsync(token, DatasetTestKit.NewImage(1) with { Format = (ImageFormat)42 }, None));
        await Assert.ThrowsAsync<ArgumentOutOfRangeException>(() => Repo.SetImageLabelAsync(token, 1, (ImageLabel)7, None));
        await Assert.ThrowsAsync<ArgumentException>(() => Repo.ListProjectsAsync(new byte[16], true, None));
    }

    // ----- Labels and annotations -----

    [SqlFact]
    public async Task Annotations_are_saved_replaced_and_removed_with_the_right_mask_keys()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);
        var image = (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id) with { Label = ImageLabel.Defect }, None)).ImageId!.Value;

        var maskA = Guid.NewGuid();
        var shaA = RandomNumberGenerator.GetBytes(32);
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Done, null), await Repo.SaveAnnotationAsync(token, image, maskA, shaA, 1234, None));
        var listed = Assert.Single((await Repo.ListImagesAsync(token, id, 0, 10, None)).Images);
        Assert.Equal(maskA, listed.MaskKey);
        Assert.Equal(1234, listed.DefectPixels);
        Assert.Equal(shaA, await Kit.StoredMaskShaAsync(image));

        // Replacing returns the previous key: the caller deletes that file.
        var maskB = Guid.NewGuid();
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Done, maskA), await Repo.SaveAnnotationAsync(token, image, maskB, RandomNumberGenerator.GetBytes(32), 262144, None));
        listed = Assert.Single((await Repo.ListImagesAsync(token, id, 0, 10, None)).Images);
        Assert.Equal(maskB, listed.MaskKey);
        Assert.Equal(262144, listed.DefectPixels);
        Assert.Equal(1, await Kit.CountAnnotationsAsync(image));

        // A key already used (also this image's own) would make the caller delete the live mask.
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.InvalidInput, null), await Repo.SaveAnnotationAsync(token, image, maskB, RandomNumberGenerator.GetBytes(32), 10, None));
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.SaveAnnotationAsync(token, image, Guid.Empty, RandomNumberGenerator.GetBytes(32), 10, None)).Status);
        foreach (var pixels in new[] { 0, -1, 262145, int.MaxValue })
        {
            Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.SaveAnnotationAsync(token, image, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), pixels, None)).Status);
        }

        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Annotations_Save", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ImageId", image), DatasetTestKit.UniqueIdentifier("@MaskKey", Guid.NewGuid()), DatasetTestKit.Binary("@MaskSha256", null), DatasetTestKit.Int("@DefectPixels", 5)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Annotations_Save", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ImageId", null), DatasetTestKit.UniqueIdentifier("@MaskKey", Guid.NewGuid()), DatasetTestKit.Binary("@MaskSha256", RandomNumberGenerator.GetBytes(32)), DatasetTestKit.Int("@DefectPixels", 5)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Annotations_Delete", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ImageId", null)));
        Assert.Equal(maskB, Assert.Single((await Repo.ListImagesAsync(token, id, 0, 10, None)).Images).MaskKey);

        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Done, maskB), await Repo.DeleteAnnotationAsync(token, image, None));
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Done, null), await Repo.DeleteAnnotationAsync(token, image, None));
        Assert.Equal(0, await Kit.CountAnnotationsAsync(image));
        Assert.Null(Assert.Single((await Repo.ListImagesAsync(token, id, 0, 10, None)).Images).MaskKey);

        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.SaveAnnotationAsync(token, long.MaxValue, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 5, None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.DeleteAnnotationAsync(token, long.MaxValue, None)).Status);
    }

    [SqlFact]
    public async Task Setting_the_label_to_ok_removes_the_annotation_and_returns_its_mask()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);
        var image = (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id) with { Label = ImageLabel.Defect }, None)).ImageId!.Value;
        var mask = Guid.NewGuid();
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveAnnotationAsync(token, image, mask, RandomNumberGenerator.GetBytes(32), 77, None)).Status);

        // Same label: done, nothing changes.
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Done, null), await Repo.SetImageLabelAsync(token, image, ImageLabel.Defect, None));
        Assert.Equal(1, await Kit.CountAnnotationsAsync(image));

        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Done, mask), await Repo.SetImageLabelAsync(token, image, ImageLabel.Ok, None));
        Assert.Equal(0, await Kit.CountAnnotationsAsync(image));
        var listed = Assert.Single((await Repo.ListImagesAsync(token, id, 0, 10, None)).Images);
        Assert.Equal(ImageLabel.Ok, listed.Label);
        Assert.Null(listed.MaskKey);

        // An OK image has nothing to mark.
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Conflict, null), await Repo.SaveAnnotationAsync(token, image, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 5, None));

        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Done, null), await Repo.SetImageLabelAsync(token, image, ImageLabel.Defect, None));
        Assert.Equal(ImageLabel.Defect, Assert.Single((await Repo.ListImagesAsync(token, id, 0, 10, None)).Images).Label);

        foreach (var label in new[] { "OK", "ok ", "Defect", "defect ", "bad", "", "defects" })
        {
            Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Images_SetLabel", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ImageId", image), DatasetTestKit.VarChar("@Label", label)));
        }

        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Images_SetLabel", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ImageId", image), DatasetTestKit.VarChar("@Label", null)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Images_SetLabel", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ImageId", null), DatasetTestKit.VarChar("@Label", "ok")));
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.SetImageLabelAsync(token, long.MaxValue, ImageLabel.Ok, None)).Status);
    }

    [SqlFact]
    public async Task Deleting_an_image_returns_its_files_and_removes_its_rows()
    {
        var token = await Kit.AdminTokenAsync();
        var created = await Repo.CreateProjectAsync(token, DatasetTestKit.UniqueName("Del"), null, 20, None);
        var id = created.ProjectId!.Value;
        var withMask = DatasetTestKit.NewImage(id) with { Format = ImageFormat.Webp, Label = ImageLabel.Defect };
        var withoutMask = DatasetTestKit.NewImage(id) with { Format = ImageFormat.Bmp };
        var maskedId = (await Repo.AddImageAsync(token, withMask, None)).ImageId!.Value;
        var plainId = (await Repo.AddImageAsync(token, withoutMask, None)).ImageId!.Value;
        var mask = Guid.NewGuid();
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveAnnotationAsync(token, maskedId, mask, RandomNumberGenerator.GetBytes(32), 9, None)).Status);

        Assert.Equal(
            new DeleteImageRecord(DatasetDbStatus.Done, created.StorageKey, withMask.FileKey, ImageFormat.Webp, mask),
            await Repo.DeleteImageAsync(token, maskedId, None));
        Assert.Equal(0, await Kit.CountAnnotationsAsync(maskedId));
        Assert.Equal(
            new DeleteImageRecord(DatasetDbStatus.Done, created.StorageKey, withoutMask.FileKey, ImageFormat.Bmp, null),
            await Repo.DeleteImageAsync(token, plainId, None));
        Assert.Empty((await Repo.ListImagesAsync(token, id, 0, 10, None)).Images);

        Assert.Equal(new DeleteImageRecord(DatasetDbStatus.NotFound, null, null, null, null), await Repo.DeleteImageAsync(token, maskedId, None));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Images_Delete", DatasetTestKit.Token(token), DatasetTestKit.BigInt("@ImageId", null)));

        // The content can be added again once its row is gone.
        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id) with { Sha256 = withMask.Sha256 }, None)).Status);
    }

    [SqlFact]
    public async Task Project_list_counts_images_by_label_split_and_annotation()
    {
        var token = await Kit.AdminTokenAsync();
        var id = await Kit.CreateProjectAsync(token);
        var defectIds = new List<long>();
        for (var i = 0; i < 7; i++)
        {
            var label = i < 3 ? ImageLabel.Ok : ImageLabel.Defect;
            var split = i is 0 or 3 or 4 ? DatasetSplit.Test : DatasetSplit.Train;
            var added = await Repo.AddImageAsync(token, DatasetTestKit.NewImage(id, split) with { Label = label }, None);
            if (label == ImageLabel.Defect)
            {
                defectIds.Add(added.ImageId!.Value);
            }
        }

        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveAnnotationAsync(token, defectIds[0], Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 3, None)).Status);
        Assert.Equal(DatasetDbStatus.Done, (await Repo.SaveAnnotationAsync(token, defectIds[1], Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 3, None)).Status);

        Assert.Equal(new ProjectCounts(7, 3, 4, 3, 2), (await Kit.ProjectAsync(token, id)).Counts);
    }

    // ----- Status rules shared by every procedure -----

    [SqlFact]
    public async Task Every_procedure_refuses_callers_without_an_admin_session_and_writes_nothing()
    {
        var admin = await Kit.AdminTokenAsync();
        var (projectId, imageId, typeId) = await Kit.CreateProjectWithDataAsync(admin);
        var operatorToken = await Kit.OperatorTokenAsync();
        var before = await Kit.SnapshotAsync();

        var callers = new (string Label, byte[]? Token)[]
        {
            ("no session (NULL token)", null),
            ("garbage token", RandomNumberGenerator.GetBytes(32)),
            ("valid Operator session", operatorToken),
        };

        var failures = new List<string>();
        foreach (var (label, token) in callers)
        {
            foreach (var procedure in DatasetTestKit.Procedures)
            {
                var sets = await Kit.Db.CallAsAppAllAsync(procedure, DatasetTestKit.WellFormedParameters(procedure, token, projectId, imageId, typeId));
                var status = (byte)sets[0][0]["Status"]!;
                var nonNull = sets[0][0].Where(kv => kv.Key != "Status" && kv.Value is not null).Select(kv => kv.Key).ToList();
                if (status != 1 || sets.Count != 1 || sets[0].Count != 1 || nonNull.Count != 0)
                {
                    failures.Add($"{label}, {procedure}: status {status}, {sets.Count} result sets, non-null {string.Join(",", nonNull)}");
                }
            }

            // Through the repository as well (the token cannot be NULL there).
            if (token is not null)
            {
                Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.ListProjectsAsync(token, true, None)).Status);
                Assert.Empty((await Repo.ListProjectsAsync(token, true, None)).Projects);
                Assert.Equal(new CreateProjectRecord(DatasetDbStatus.Unauthorized, null, null), await Repo.CreateProjectAsync(token, DatasetTestKit.UniqueName("No"), null, 20, None));
                Assert.Equal(DatasetDbStatus.Unauthorized, await Repo.UpdateProjectAsync(token, projectId, DatasetTestKit.UniqueName("No"), null, None));
                Assert.Equal(DatasetDbStatus.Unauthorized, await Repo.SetProjectArchivedAsync(token, projectId, true, None));
                Assert.Equal(DatasetDbStatus.Unauthorized, await Repo.SetProjectRoiAsync(token, projectId, null, None));
                Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.ListDefectTypesAsync(token, projectId, None)).Status);
                Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.AddDefectTypeAsync(token, projectId, "No", None)).Status);
                Assert.Equal(DatasetDbStatus.Unauthorized, await Repo.UpdateDefectTypeAsync(token, typeId, "No", false, None));
                Assert.Equal(DatasetDbStatus.Unauthorized, (await Repo.ListImagesAsync(token, projectId, 0, 10, None)).Status);
                Assert.Equal(new AddImageRecord(DatasetDbStatus.Unauthorized, null), await Repo.AddImageAsync(token, DatasetTestKit.NewImage(projectId), None));
                Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Unauthorized, null), await Repo.SetImageLabelAsync(token, imageId, ImageLabel.Ok, None));
                Assert.Equal(new DeleteImageRecord(DatasetDbStatus.Unauthorized, null, null, null, null), await Repo.DeleteImageAsync(token, imageId, None));
                Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Unauthorized, null), await Repo.SaveAnnotationAsync(token, imageId, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 5, None));
                Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Unauthorized, null), await Repo.DeleteAnnotationAsync(token, imageId, None));
            }
        }

        Assert.Empty(failures);
        Assert.Equal(before, await Kit.SnapshotAsync());
    }

    [SqlFact]
    public async Task Authorization_is_checked_before_input_and_input_before_existence()
    {
        var admin = await Kit.AdminTokenAsync();
        var garbage = RandomNumberGenerator.GetBytes(32);

        // Unauthorized and invalid at once: 1.
        Assert.Equal((byte)1, await Kit.StatusAsync("app.usp_Projects_Create", DatasetTestKit.Token(garbage), DatasetTestKit.NVarChar("@Name", " bad "), DatasetTestKit.NVarChar("@Description", null), DatasetTestKit.TinyInt("@TestPercent", 99)));
        Assert.Equal((byte)1, await Kit.StatusAsync("app.usp_Projects_SetRoi", DatasetTestKit.Token(garbage), DatasetTestKit.Int("@ProjectId", null), DatasetTestKit.Int("@RoiX", -5), DatasetTestKit.Int("@RoiY", null), DatasetTestKit.Int("@RoiWidth", 1), DatasetTestKit.Int("@RoiHeight", 1)));
        Assert.Equal((byte)1, await Kit.StatusAsync("app.usp_Images_List", DatasetTestKit.Token(garbage), DatasetTestKit.Int("@ProjectId", int.MaxValue), DatasetTestKit.BigInt("@AfterImageId", -1), DatasetTestKit.Int("@PageSize", 0)));
        Assert.Equal((byte)1, await Kit.StatusAsync("app.usp_Images_Add", (new AddImageArgs(garbage, int.MaxValue) with { Source = "feedback", Width = 1 }).ToParameters()));

        // Invalid and missing at once: 2.
        Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.UpdateProjectAsync(admin, int.MaxValue, "", null, None));
        Assert.Equal(DatasetDbStatus.InvalidInput, await Repo.SetProjectRoiAsync(admin, int.MaxValue, new RegionOfInterest(0, 0, 1, 1), None));
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.AddDefectTypeAsync(admin, int.MaxValue, " x", None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.ListImagesAsync(admin, int.MaxValue, 0, 0, None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.SaveAnnotationAsync(admin, long.MaxValue, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 0, None)).Status);

        // Archived before duplicate and conflict (6 before 3 and 5); a reused FileKey (2) before archived.
        var (projectId, imageId, _) = await Kit.CreateProjectWithDataAsync(admin);
        var existingName = (await Repo.ListDefectTypesAsync(admin, projectId, None)).Types[0].Name;
        var existingImage = Assert.Single((await Repo.ListImagesAsync(admin, projectId, 0, 10, None)).Images);
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectArchivedAsync(admin, projectId, true, None));
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.AddDefectTypeAsync(admin, projectId, existingName, None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, await Repo.SetProjectRoiAsync(admin, projectId, new RegionOfInterest(0, 0, 5000, 5000), None));
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.AddImageAsync(admin, DatasetTestKit.NewImage(projectId) with { Sha256 = Convert.FromHexString(existingImage.Sha256) }, None)).Status);
        Assert.Equal(DatasetDbStatus.InvalidInput, (await Repo.AddImageAsync(admin, DatasetTestKit.NewImage(projectId) with { FileKey = existingImage.FileKey }, None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.SetImageLabelAsync(admin, imageId, ImageLabel.Ok, None)).Status);

        // Missing before archived.
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.SetImageLabelAsync(admin, long.MaxValue, ImageLabel.Ok, None)).Status);
    }

    [SqlFact]
    public async Task An_archived_project_can_be_read_and_unarchived_but_not_changed()
    {
        var admin = await Kit.AdminTokenAsync();
        var (projectId, imageId, typeId) = await Kit.CreateProjectWithDataAsync(admin);
        var otherImage = (await Repo.AddImageAsync(admin, DatasetTestKit.NewImage(projectId) with { Label = ImageLabel.Defect }, None)).ImageId!.Value;
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectArchivedAsync(admin, projectId, true, None));
        var before = await Kit.SnapshotAsync();

        Assert.Equal(DatasetDbStatus.Archived, await Repo.UpdateProjectAsync(admin, projectId, DatasetTestKit.UniqueName("Arch"), null, None));
        Assert.Equal(DatasetDbStatus.Archived, await Repo.SetProjectRoiAsync(admin, projectId, null, None));
        Assert.Equal(DatasetDbStatus.Archived, (await Repo.AddDefectTypeAsync(admin, projectId, "New type", None)).Status);
        Assert.Equal(DatasetDbStatus.Archived, await Repo.UpdateDefectTypeAsync(admin, typeId, "Renamed", false, None));
        Assert.Equal(new AddImageRecord(DatasetDbStatus.Archived, null), await Repo.AddImageAsync(admin, DatasetTestKit.NewImage(projectId), None));
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Archived, null), await Repo.SetImageLabelAsync(admin, imageId, ImageLabel.Ok, None));
        Assert.Equal(new DeleteImageRecord(DatasetDbStatus.Archived, null, null, null, null), await Repo.DeleteImageAsync(admin, imageId, None));
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Archived, null), await Repo.SaveAnnotationAsync(admin, otherImage, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 5, None));
        Assert.Equal(new MaskChangeRecord(DatasetDbStatus.Archived, null), await Repo.DeleteAnnotationAsync(admin, imageId, None));
        Assert.Equal(before, await Kit.SnapshotAsync());

        // Reading works.
        Assert.Equal(DatasetDbStatus.Done, (await Repo.ListDefectTypesAsync(admin, projectId, None)).Status);
        Assert.Equal(2, (await Repo.ListImagesAsync(admin, projectId, 0, 10, None)).Images.Count);

        // Unarchiving works, and then changes are allowed again.
        Assert.Equal(DatasetDbStatus.Done, await Repo.SetProjectArchivedAsync(admin, projectId, false, None));
        Assert.Equal(DatasetDbStatus.Done, (await Repo.AddDefectTypeAsync(admin, projectId, "New type", None)).Status);
    }

    [SqlFact]
    public async Task Unknown_ids_are_not_found()
    {
        var admin = await Kit.AdminTokenAsync();
        Assert.Equal(DatasetDbStatus.NotFound, await Repo.UpdateProjectAsync(admin, int.MaxValue, DatasetTestKit.UniqueName("Nf"), null, None));
        Assert.Equal(DatasetDbStatus.NotFound, await Repo.SetProjectArchivedAsync(admin, int.MaxValue, true, None));
        Assert.Equal(DatasetDbStatus.NotFound, await Repo.SetProjectRoiAsync(admin, int.MaxValue, null, None));
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.ListDefectTypesAsync(admin, int.MaxValue, None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.AddDefectTypeAsync(admin, int.MaxValue, "x", None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, await Repo.UpdateDefectTypeAsync(admin, int.MaxValue, "x", true, None));
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.ListImagesAsync(admin, int.MaxValue, 0, 10, None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.AddImageAsync(admin, DatasetTestKit.NewImage(int.MaxValue), None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.SetImageLabelAsync(admin, long.MaxValue, ImageLabel.Ok, None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.DeleteImageAsync(admin, long.MaxValue, None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.SaveAnnotationAsync(admin, long.MaxValue, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 5, None)).Status);
        Assert.Equal(DatasetDbStatus.NotFound, (await Repo.DeleteAnnotationAsync(admin, long.MaxValue, None)).Status);
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Projects_SetArchived", DatasetTestKit.Token(admin), DatasetTestKit.Int("@ProjectId", null), DatasetTestKit.Bit("@IsArchived", true)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Projects_SetArchived", DatasetTestKit.Token(admin), DatasetTestKit.Int("@ProjectId", 1), DatasetTestKit.Bit("@IsArchived", null)));
        Assert.Equal((byte)2, await Kit.StatusAsync("app.usp_Projects_List", DatasetTestKit.Token(admin), DatasetTestKit.Bit("@IncludeArchived", null)));
    }
}

/// <summary>Arguments of a direct call to <c>app.usp_Images_Add</c>, valid unless changed.</summary>
internal sealed record AddImageArgs(byte[]? SessionToken, int? ProjectId)
{
    public Guid? FileKey { get; init; } = Guid.NewGuid();

    public string? Format { get; init; } = "png";

    public string? OriginalName { get; init; } = "part.png";

    public string? Label { get; init; } = "defect";

    public string? Source { get; init; } = "file";

    public string? Split { get; init; } = "test";

    public byte[]? Sha256 { get; init; } = RandomNumberGenerator.GetBytes(32);

    public long? PerceptualHash { get; init; } = long.MinValue;

    public Guid? GroupKey { get; init; } = Guid.NewGuid();

    public int? Width { get; init; } = 640;

    public int? Height { get; init; } = 480;

    public long? FileSize { get; init; } = 1000;

    public SqlParameter[] ToParameters() =>
    [
        DatasetTestKit.Token(SessionToken),
        DatasetTestKit.Int("@ProjectId", ProjectId),
        DatasetTestKit.UniqueIdentifier("@FileKey", FileKey),
        DatasetTestKit.VarChar("@Format", Format),
        DatasetTestKit.NVarChar("@OriginalName", OriginalName),
        DatasetTestKit.VarChar("@Label", Label),
        DatasetTestKit.VarChar("@Source", Source),
        DatasetTestKit.VarChar("@Split", Split),
        DatasetTestKit.Binary("@Sha256", Sha256),
        DatasetTestKit.BigInt("@PerceptualHash", PerceptualHash),
        DatasetTestKit.UniqueIdentifier("@GroupKey", GroupKey),
        DatasetTestKit.Int("@Width", Width),
        DatasetTestKit.Int("@Height", Height),
        DatasetTestKit.BigInt("@FileSize", FileSize),
    ];
}

/// <summary>
/// Shared by the dataset tests: the repository under test (running as the low-privilege login),
/// sign-in helpers, inspection as the server administrator and direct-call parameters.
/// </summary>
internal sealed class DatasetTestKit
{
    public const string OperatorPassword = "dataset operator pass 1";

    /// <summary>The 14 procedures of migration 003.</summary>
    public static readonly string[] Procedures =
    [
        "app.usp_Projects_List",
        "app.usp_Projects_Create",
        "app.usp_Projects_Update",
        "app.usp_Projects_SetArchived",
        "app.usp_Projects_SetRoi",
        "app.usp_DefectTypes_List",
        "app.usp_DefectTypes_Add",
        "app.usp_DefectTypes_Update",
        "app.usp_Images_List",
        "app.usp_Images_Add",
        "app.usp_Images_SetLabel",
        "app.usp_Images_Delete",
        "app.usp_Annotations_Save",
        "app.usp_Annotations_Delete",
    ];

    public static readonly string[] Tables = ["dbo.Projects", "dbo.DefectTypes", "dbo.Images", "dbo.Annotations"];

    public DatasetTestKit(SqlTestDatabase db)
    {
        Db = db;
        Repository = new SqlAuthRepository(new SqlConnectionFactory(Options.Create(new DatabaseOptions { ConnectionString = db.AppConnectionString })));
    }

    public SqlTestDatabase Db { get; }

    internal IDatasetRepository Repository { get; }

    public static string UniqueName(string prefix) => prefix + " " + Guid.NewGuid().ToString("N")[..12];

    /// <summary>A new session of the fixture's administrator. The session stays valid after the app is disposed.</summary>
    public Task<byte[]> AdminTokenAsync() => TokenAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword);

    /// <summary>A valid session of a new Operator account.</summary>
    public async Task<byte[]> OperatorTokenAsync()
    {
        var name = "dsop." + Guid.NewGuid().ToString("N")[..12];
        using (var admin = Db.CreateApp())
        {
            Assert.Equal(LoginStatus.Success, (await admin.Auth.LoginAsync(SharedDatabaseFixture.AdminName, SharedDatabaseFixture.AdminPassword)).Status);
            Assert.Equal(CreateUserStatus.Created, await admin.Auth.CreateUserAsync(name, OperatorPassword, Role.Operator));
        }

        return await TokenAsync(name, OperatorPassword);
    }

    public async Task<byte[]> TokenAsync(string username, string password)
    {
        using var app = Db.CreateApp();
        Assert.Equal(LoginStatus.Success, (await app.Auth.LoginAsync(username, password)).Status);
        return app.SessionInternal.CopyToken()!;
    }

    public async Task<int> CreateProjectAsync(byte[] token, string? name = null, int testPercent = 20)
    {
        var created = await Repository.CreateProjectAsync(token, name ?? UniqueName("Project"), null, testPercent, CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, created.Status);
        return created.ProjectId!.Value;
    }

    /// <summary>A project with one defect type and one annotated defect image.</summary>
    public async Task<(int ProjectId, long ImageId, int DefectTypeId)> CreateProjectWithDataAsync(byte[] token)
    {
        var projectId = await CreateProjectAsync(token);
        var type = await Repository.AddDefectTypeAsync(token, projectId, "Scratch", CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, type.Status);
        var image = await Repository.AddImageAsync(token, NewImage(projectId) with { Label = ImageLabel.Defect }, CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, image.Status);
        var mask = await Repository.SaveAnnotationAsync(token, image.ImageId!.Value, Guid.NewGuid(), RandomNumberGenerator.GetBytes(32), 100, CancellationToken.None);
        Assert.Equal(DatasetDbStatus.Done, mask.Status);
        return (projectId, image.ImageId!.Value, type.DefectTypeId!.Value);
    }

    public async Task<ProjectInfo> ProjectAsync(byte[] token, int projectId) =>
        Assert.Single((await Repository.ListProjectsAsync(token, true, CancellationToken.None)).Projects, p => p.ProjectId == projectId);

    public static NewImageRow NewImage(int projectId, DatasetSplit split = DatasetSplit.Train) => new(
        projectId,
        Guid.NewGuid(),
        ImageFormat.Png,
        "image.png",
        ImageLabel.Ok,
        ImageSource.File,
        split,
        RandomNumberGenerator.GetBytes(32),
        0x0123_4567_89AB_CDEF,
        Guid.NewGuid(),
        640,
        480,
        123_456);

    public async Task<byte> StatusAsync(string procedure, params SqlParameter[] parameters)
    {
        var row = await Db.CallAsAppAsync(procedure, parameters);
        Assert.NotNull(row);
        return (byte)row["Status"]!;
    }

    /// <summary>Parameters of the right types and shapes for each procedure, with the given token.</summary>
    public static SqlParameter[] WellFormedParameters(string procedure, byte[]? token, int projectId = int.MaxValue, long imageId = long.MaxValue, int defectTypeId = int.MaxValue) => procedure switch
    {
        "app.usp_Projects_List" => [Token(token), Bit("@IncludeArchived", true)],
        "app.usp_Projects_Create" => [Token(token), NVarChar("@Name", UniqueName("Wf")), NVarChar("@Description", null), TinyInt("@TestPercent", 20)],
        "app.usp_Projects_Update" => [Token(token), Int("@ProjectId", projectId), NVarChar("@Name", UniqueName("Wf")), NVarChar("@Description", "d")],
        "app.usp_Projects_SetArchived" => [Token(token), Int("@ProjectId", projectId), Bit("@IsArchived", true)],
        "app.usp_Projects_SetRoi" => [Token(token), Int("@ProjectId", projectId), Int("@RoiX", 0), Int("@RoiY", 0), Int("@RoiWidth", 5000), Int("@RoiHeight", 5000)],
        "app.usp_DefectTypes_List" => [Token(token), Int("@ProjectId", projectId)],
        "app.usp_DefectTypes_Add" => [Token(token), Int("@ProjectId", projectId), NVarChar("@Name", UniqueName("T"))],
        "app.usp_DefectTypes_Update" => [Token(token), Int("@DefectTypeId", defectTypeId), NVarChar("@Name", UniqueName("T")), Bit("@IsActive", false)],
        "app.usp_Images_List" => [Token(token), Int("@ProjectId", projectId), BigInt("@AfterImageId", 0), Int("@PageSize", 10)],
        "app.usp_Images_Add" => new AddImageArgs(token, projectId).ToParameters(),
        "app.usp_Images_SetLabel" => [Token(token), BigInt("@ImageId", imageId), VarChar("@Label", "ok")],
        "app.usp_Images_Delete" => [Token(token), BigInt("@ImageId", imageId)],
        "app.usp_Annotations_Save" => [Token(token), BigInt("@ImageId", imageId), UniqueIdentifier("@MaskKey", Guid.NewGuid()), Binary("@MaskSha256", RandomNumberGenerator.GetBytes(32)), Int("@DefectPixels", 10)],
        "app.usp_Annotations_Delete" => [Token(token), BigInt("@ImageId", imageId)],
        _ => throw new ArgumentOutOfRangeException(nameof(procedure), procedure, "Unknown procedure."),
    };

    // ----- Direct-call parameters (NULL for null). Text parameters are sized generously, so that
    // the procedure's own declaration decides what arrives, as for any client. -----

    public static SqlParameter Token(byte[]? token) => new("@SessionToken", SqlDbType.Binary, 32) { Value = (object?)token ?? DBNull.Value };

    public static SqlParameter Int(string name, int? value) => new(name, SqlDbType.Int) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter BigInt(string name, long? value) => new(name, SqlDbType.BigInt) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter TinyInt(string name, byte? value) => new(name, SqlDbType.TinyInt) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter Bit(string name, bool? value) => new(name, SqlDbType.Bit) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter NVarChar(string name, string? value) => new(name, SqlDbType.NVarChar, 1000) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter VarChar(string name, string? value) => new(name, SqlDbType.VarChar, 100) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter UniqueIdentifier(string name, Guid? value) => new(name, SqlDbType.UniqueIdentifier) { Value = (object?)value ?? DBNull.Value };

    public static SqlParameter Binary(string name, byte[]? value) => new(name, SqlDbType.Binary, 32) { Value = (object?)value ?? DBNull.Value };

    // ----- Inspection as the server administrator -----

    /// <summary>Every row of the four tables, as JSON per table: equal snapshots mean nothing was written.</summary>
    public async Task<string> SnapshotAsync()
    {
        var parts = new List<string>();
        foreach (var table in Tables)
        {
            // Table names come from the fixed list above.
            parts.Add(await ScalarAsAdminAsync<string>($"SELECT ISNULL((SELECT * FROM {table} ORDER BY 1 FOR JSON PATH, INCLUDE_NULL_VALUES), N'[]');") ?? "[]");
        }

        return string.Join("\n", parts);
    }

    public Task<int> CountProjectsAsync() => ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Projects;");

    public Task<int> CountImagesAsync() => ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Images;");

    public Task<int> CountAnnotationsAsync(long imageId) =>
        ScalarAsAdminAsync<int>("SELECT COUNT(*) FROM dbo.Annotations WHERE ImageId = @ImageId;", BigInt("@ImageId", imageId));

    public Task<DateTime> ProjectUpdatedAtAsync(int projectId) =>
        ScalarAsAdminAsync<DateTime>("SELECT UpdatedAt FROM dbo.Projects WHERE ProjectId = @ProjectId;", Int("@ProjectId", projectId));

    public Task<long> StoredPerceptualHashAsync(long imageId) =>
        ScalarAsAdminAsync<long>("SELECT PerceptualHash FROM dbo.Images WHERE ImageId = @ImageId;", BigInt("@ImageId", imageId));

    public Task<byte[]> StoredMaskShaAsync(long imageId) =>
        ScalarAsAdminAsync<byte[]>("SELECT MaskSha256 FROM dbo.Annotations WHERE ImageId = @ImageId;", BigInt("@ImageId", imageId));

    /// <summary>The server administrator's connection to the test database (never the application's).</summary>
    public string AdminConnectionString =>
        new SqlConnectionStringBuilder(Environment.GetEnvironmentVariable(SqlFactAttribute.EnvironmentVariable)) { InitialCatalog = Db.DatabaseName }.ConnectionString;

    public async Task<T> ScalarAsAdminAsync<T>(string sql, params SqlParameter[] parameters)
    {
        var connection = new SqlConnection(AdminConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            command.Parameters.AddRange(parameters);
            return (T)(await command.ExecuteScalarAsync())!;
        }
    }

    public async Task<List<object?[]>> RowsAsAdminAsync(string sql, params SqlParameter[] parameters)
    {
        var connection = new SqlConnection(AdminConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            command.Parameters.AddRange(parameters);
            using var reader = await command.ExecuteReaderAsync();
            var rows = new List<object?[]>();
            while (await reader.ReadAsync())
            {
                var row = new object?[reader.FieldCount];
                for (var i = 0; i < row.Length; i++)
                {
                    row[i] = reader.IsDBNull(i) ? null : reader.GetValue(i);
                }

                rows.Add(row);
            }

            return rows;
        }
    }

    public async Task ExecuteAsAdminAsync(string sql, params SqlParameter[] parameters)
    {
        var connection = new SqlConnection(AdminConnectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync();
            using var command = new SqlCommand(sql, connection) { CommandTimeout = 120 };
            command.Parameters.AddRange(parameters);
            await command.ExecuteNonQueryAsync();
        }
    }
}
