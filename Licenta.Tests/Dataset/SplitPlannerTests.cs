using Licenta.Core.Dataset;

namespace Licenta.Tests.Dataset;

public sealed class SplitPlannerTests
{
    private static readonly byte[] ShaLow = new byte[32];

    private static readonly byte[] ShaHigh = Enumerable.Repeat((byte)0xFF, 32).ToArray();

    private static byte[] RandomSha(Random random)
    {
        var sha = new byte[32];
        random.NextBytes(sha);
        return sha;
    }

    private static ulong RandomHash(Random random) => ((ulong)(uint)random.Next() << 32) | (uint)random.Next() | ((ulong)random.Next(0, 2) << 63);

    /// <summary>Fingerprints that are all more than <see cref="SplitPlanner.NearDuplicateBits"/> bits from each other.</summary>
    private static ulong[] FarApartHashes(int count, int seed)
    {
        var random = new Random(seed);
        var hashes = new List<ulong>();
        while (hashes.Count < count)
        {
            var candidate = RandomHash(random);
            if (hashes.All(h => PerceptualHash.Distance(h, candidate) > SplitPlanner.NearDuplicateBits))
            {
                hashes.Add(candidate);
            }
        }

        return [.. hashes];
    }

    private static DatasetImage Existing(
        ulong hash,
        Guid? group = null,
        DatasetSplit split = DatasetSplit.Train,
        ImageLabel label = ImageLabel.Ok,
        ImageSource source = ImageSource.File) =>
        new(
            ImageId: 1,
            ProjectId: 1,
            FileKey: Guid.NewGuid(),
            Format: ImageFormat.Png,
            OriginalName: "x.png",
            Label: label,
            Source: source,
            Split: split,
            Sha256: new string('0', 64),
            PerceptualHash: hash,
            GroupKey: group ?? Guid.NewGuid(),
            Width: 100,
            Height: 100,
            CreatedAtUtc: DateTime.UnixEpoch,
            MaskKey: null,
            DefectPixels: 0);

    private static ulong Flip(ulong hash, int bits)
    {
        for (var i = 0; i < bits; i++)
        {
            hash ^= 1UL << (i * 7 % 64);
        }

        return hash;
    }

    private static SplitDecision AddOne(SplitPlanner planner, ImageLabel label, byte[] sha, ulong hash)
    {
        var decision = planner.Plan(label, sha, hash);
        planner.Add(label, hash, decision);
        return decision;
    }

    // ----- determinism -----

    [Fact]
    public void The_same_inputs_in_the_same_order_give_the_same_splits()
    {
        var hashes = FarApartHashes(120, 1);
        var random = new Random(2);
        var inputs = hashes.Select(h => (Label: random.Next(2) == 0 ? ImageLabel.Ok : ImageLabel.Defect, Sha: RandomSha(random), Hash: h)).ToArray();

        DatasetSplit[] Run()
        {
            var planner = new SplitPlanner(25, []);
            return [.. inputs.Select(i => AddOne(planner, i.Label, i.Sha, i.Hash).Split)];
        }

        var first = Run();
        var second = Run();

        Assert.Equal(first, second);
        Assert.Contains(DatasetSplit.Test, first);
        Assert.Contains(DatasetSplit.Train, first);
    }

    [Fact]
    public void The_decision_depends_on_the_sha_and_not_on_a_random_source()
    {
        // p = 50 %, an empty project: the deficit is 0.5, so the content hash alone decides.
        var planner = new SplitPlanner(50, []);

        Assert.Equal(DatasetSplit.Test, planner.Plan(ImageLabel.Ok, ShaLow, 1).Split);
        Assert.Equal(DatasetSplit.Train, planner.Plan(ImageLabel.Ok, ShaHigh, 1).Split);

        for (var i = 0; i < 20; i++)
        {
            Assert.Equal(DatasetSplit.Test, planner.Plan(ImageLabel.Ok, ShaLow, 1).Split);
            Assert.Equal(DatasetSplit.Train, planner.Plan(ImageLabel.Ok, ShaHigh, 1).Split);
        }
    }

    [Fact]
    public void Only_the_first_eight_bytes_of_the_sha_matter()
    {
        var planner = new SplitPlanner(50, []);
        var a = (byte[])ShaLow.Clone();
        var b = (byte[])ShaLow.Clone();
        b.AsSpan(8).Fill(0xFF);

        Assert.Equal(planner.Plan(ImageLabel.Ok, a, 1).Split, planner.Plan(ImageLabel.Ok, b, 1).Split);
    }

    [Fact]
    public void Planning_does_not_change_the_state_but_adding_does()
    {
        var planner = new SplitPlanner(50, []);

        // Nothing recorded: planning again sees the same empty project.
        Assert.Equal(DatasetSplit.Train, planner.Plan(ImageLabel.Ok, ShaHigh, 1).Split);
        Assert.Equal(DatasetSplit.Train, planner.Plan(ImageLabel.Ok, ShaHigh, 1).Split);
        Assert.Equal(DatasetSplit.Train, planner.Plan(ImageLabel.Ok, ShaHigh, 1).Split);

        // One training image recorded: the share of test is now 0 of 1, 50 % of 2 is 1, so the next must be test.
        planner.Add(ImageLabel.Ok, 1, planner.Plan(ImageLabel.Ok, ShaHigh, 1));
        Assert.Equal(DatasetSplit.Test, planner.Plan(ImageLabel.Ok, ShaHigh, 0xFFFF_0000_0000_FFFFUL).Split);
    }

    [Fact]
    public void Planning_a_look_alike_twice_gives_the_same_group_and_part()
    {
        var group = Guid.NewGuid();
        var planner = new SplitPlanner(20, [Existing(0xABCDUL, group, DatasetSplit.Test)]);

        var first = planner.Plan(ImageLabel.Ok, ShaHigh, 0xABCDUL);
        var second = planner.Plan(ImageLabel.Ok, ShaLow, 0xABCDUL);

        Assert.Equal(group, first.GroupKey);
        Assert.Equal(group, second.GroupKey);
        Assert.Equal(DatasetSplit.Test, first.Split);
        Assert.Equal(DatasetSplit.Test, second.Split);
        Assert.True(first.JoinedGroup);
    }

    [Fact]
    public void A_new_group_gets_a_fresh_key_every_time_it_is_planned()
    {
        var planner = new SplitPlanner(20, []);

        var first = planner.Plan(ImageLabel.Ok, ShaHigh, 5);
        var second = planner.Plan(ImageLabel.Ok, ShaHigh, 5);

        Assert.False(first.JoinedGroup);
        Assert.NotEqual(Guid.Empty, first.GroupKey);
        Assert.NotEqual(first.GroupKey, second.GroupKey);
    }

    // ----- stratification -----

    [Theory]
    [InlineData(5)]
    [InlineData(10)]
    [InlineData(20)]
    [InlineData(25)]
    [InlineData(33)]
    [InlineData(40)]
    [InlineData(50)]
    public void The_test_count_of_each_label_stays_within_one_image_of_its_share_at_every_prefix(int percent)
    {
        foreach (var seed in new[] { 1, 2, 3 })
        {
            const int Count = 300;
            var hashes = FarApartHashes(Count, seed * 100);
            var random = new Random(seed);
            var planner = new SplitPlanner(percent, []);
            var total = new int[2];
            var test = new int[2];

            for (var i = 0; i < Count; i++)
            {
                // Uneven mixes of labels, including long runs of one label.
                var label = random.Next(10) < 3 || (i / 40) % 2 == 1 ? ImageLabel.Defect : ImageLabel.Ok;
                var decision = AddOne(planner, label, RandomSha(random), hashes[i]);
                Assert.False(decision.JoinedGroup);

                total[(int)label]++;
                if (decision.Split == DatasetSplit.Test)
                {
                    test[(int)label]++;
                }

                for (var l = 0; l < 2; l++)
                {
                    var expected = percent / 100.0 * total[l];
                    Assert.True(
                        Math.Abs(test[l] - expected) <= 1.0,
                        $"p={percent}, seed={seed}, after {i + 1} images, label {l}: {test[l]} test of {total[l]} (expected {expected:F2}).");
                }
            }
        }
    }

    [Theory]
    [InlineData(5, 20, 1)]
    [InlineData(20, 5, 1)]
    [InlineData(20, 10, 2)]
    [InlineData(50, 2, 1)]
    public void The_exact_count_follows_from_the_share_at_round_sizes(int percent, int count, int expectedTest)
    {
        var hashes = FarApartHashes(count, 9);
        var random = new Random(9);
        var planner = new SplitPlanner(percent, []);

        var test = hashes.Count(h => AddOne(planner, ImageLabel.Ok, RandomSha(random), h).Split == DatasetSplit.Test);

        Assert.InRange(test, expectedTest - 1, expectedTest + 1);
        Assert.True(Math.Abs(test - (percent / 100.0 * count)) <= 1.0);
    }

    [Fact]
    public void A_full_deficit_always_chooses_test_and_no_deficit_always_chooses_train_whatever_the_sha()
    {
        var hashes = FarApartHashes(10, 4);
        var planner = new SplitPlanner(20, hashes.Take(4).Select(h => Existing(h)));

        // Four training images, none in test: 20 % of 5 is 1, the deficit is a whole image.
        Assert.Equal(DatasetSplit.Test, planner.Plan(ImageLabel.Ok, ShaHigh, hashes[9]).Split);
        Assert.Equal(DatasetSplit.Test, planner.Plan(ImageLabel.Ok, ShaLow, hashes[9]).Split);

        // Four images with one in test: 20 % of 5 is 1, nothing missing.
        var even = new SplitPlanner(20, hashes.Take(3).Select(h => Existing(h)).Append(Existing(hashes[3], split: DatasetSplit.Test)));
        Assert.Equal(DatasetSplit.Train, even.Plan(ImageLabel.Ok, ShaLow, hashes[9]).Split);
        Assert.Equal(DatasetSplit.Train, even.Plan(ImageLabel.Ok, ShaHigh, hashes[9]).Split);
    }

    [Fact]
    public void The_labels_are_counted_separately()
    {
        var hashes = FarApartHashes(10, 5);

        // Four OK images, none in test: the next OK must be test, but the first defect image has only a small deficit.
        var planner = new SplitPlanner(20, hashes.Take(4).Select(h => Existing(h, label: ImageLabel.Ok)));

        Assert.Equal(DatasetSplit.Test, planner.Plan(ImageLabel.Ok, ShaHigh, hashes[9]).Split);
        Assert.Equal(DatasetSplit.Train, planner.Plan(ImageLabel.Defect, ShaHigh, hashes[9]).Split);
        Assert.Equal(DatasetSplit.Test, planner.Plan(ImageLabel.Defect, ShaLow, hashes[9]).Split);
    }

    // ----- near duplicates -----

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    [InlineData(3)]
    [InlineData(5)]
    public void A_picture_within_five_bits_joins_the_group_and_follows_its_part(int bits)
    {
        foreach (var split in new[] { DatasetSplit.Train, DatasetSplit.Test })
        {
            var group = Guid.NewGuid();
            var hash = 0x0123_4567_89AB_CDEFUL;
            var planner = new SplitPlanner(20, [Existing(hash, group, split)]);

            // Sha values that would pick the other part if the picture were on its own.
            var decision = planner.Plan(ImageLabel.Ok, split == DatasetSplit.Test ? ShaHigh : ShaLow, Flip(hash, bits));

            Assert.True(decision.JoinedGroup);
            Assert.Equal(group, decision.GroupKey);
            Assert.Equal(split, decision.Split);
        }
    }

    [Fact]
    public void A_picture_six_bits_away_is_not_a_near_duplicate()
    {
        var group = Guid.NewGuid();
        var hash = 0x0123_4567_89AB_CDEFUL;
        var planner = new SplitPlanner(20, [Existing(hash, group, DatasetSplit.Test)]);

        var decision = planner.Plan(ImageLabel.Ok, ShaHigh, Flip(hash, 6));

        Assert.False(decision.JoinedGroup);
        Assert.NotEqual(group, decision.GroupKey);
    }

    [Fact]
    public void An_added_picture_is_found_by_the_next_look_alike_and_exact_duplicates_share_the_group()
    {
        var planner = new SplitPlanner(20, []);
        var hash = 0xF0F0_F0F0_0F0F_0F0FUL;

        var first = AddOne(planner, ImageLabel.Ok, ShaHigh, hash);
        var exact = AddOne(planner, ImageLabel.Ok, ShaLow, hash);
        var near = AddOne(planner, ImageLabel.Ok, ShaLow, Flip(hash, 4));

        Assert.False(first.JoinedGroup);
        Assert.True(exact.JoinedGroup);
        Assert.True(near.JoinedGroup);
        Assert.Equal(first.GroupKey, exact.GroupKey);
        Assert.Equal(first.GroupKey, near.GroupKey);
        Assert.Equal(first.Split, exact.Split);
        Assert.Equal(first.Split, near.Split);
    }

    [Fact]
    public void The_look_alike_is_found_whatever_its_label()
    {
        var group = Guid.NewGuid();
        var planner = new SplitPlanner(20, [Existing(77, group, DatasetSplit.Test, ImageLabel.Ok)]);

        var decision = planner.Plan(ImageLabel.Defect, ShaHigh, 77);

        Assert.True(decision.JoinedGroup);
        Assert.Equal(DatasetSplit.Test, decision.Split);
    }

    [Fact]
    public void The_closest_look_alike_wins_and_the_earliest_among_equals()
    {
        var hash = 0x5555_5555_5555_5555UL;
        var far = Guid.NewGuid();
        var near = Guid.NewGuid();
        var tieA = Guid.NewGuid();
        var tieB = Guid.NewGuid();

        var closest = new SplitPlanner(20, [Existing(Flip(hash, 5), far, DatasetSplit.Train), Existing(Flip(hash, 2), near, DatasetSplit.Test)]);
        Assert.Equal(near, closest.Plan(ImageLabel.Ok, ShaHigh, hash).GroupKey);

        var tied = new SplitPlanner(20, [Existing(Flip(hash, 3), tieA, DatasetSplit.Train), Existing(hash ^ (1UL << 1) ^ (1UL << 8) ^ (1UL << 15), tieB, DatasetSplit.Test)]);
        var decision = tied.Plan(ImageLabel.Ok, ShaHigh, hash);
        Assert.Equal(tieA, decision.GroupKey);
        Assert.Equal(DatasetSplit.Train, decision.Split);
    }

    // ----- group size cap -----

    [Fact]
    public void The_ninth_look_alike_starts_a_new_group()
    {
        var planner = new SplitPlanner(20, []);
        const ulong Hash = 0x1111_2222_3333_4444UL;

        var decisions = Enumerable.Range(0, SplitPlanner.MaxGroupSize + 1).Select(_ => AddOne(planner, ImageLabel.Ok, ShaHigh, Hash)).ToArray();

        Assert.False(decisions[0].JoinedGroup);
        Assert.All(decisions.Skip(1).Take(SplitPlanner.MaxGroupSize - 1), d => Assert.True(d.JoinedGroup));
        Assert.All(decisions.Take(SplitPlanner.MaxGroupSize), d => Assert.Equal(decisions[0].GroupKey, d.GroupKey));
        Assert.All(decisions.Take(SplitPlanner.MaxGroupSize), d => Assert.Equal(decisions[0].Split, d.Split));
        Assert.False(decisions[SplitPlanner.MaxGroupSize].JoinedGroup);
        Assert.NotEqual(decisions[0].GroupKey, decisions[SplitPlanner.MaxGroupSize].GroupKey);
    }

    [Fact]
    public void A_full_group_in_the_existing_images_does_not_take_more()
    {
        var group = Guid.NewGuid();
        var existing = Enumerable.Range(0, SplitPlanner.MaxGroupSize).Select(_ => Existing(9, group, DatasetSplit.Test)).ToArray();
        var planner = new SplitPlanner(20, existing);

        Assert.False(planner.Plan(ImageLabel.Ok, ShaHigh, 9).JoinedGroup);

        var notFull = new SplitPlanner(20, existing.Take(SplitPlanner.MaxGroupSize - 1));
        Assert.True(notFull.Plan(ImageLabel.Ok, ShaHigh, 9).JoinedGroup);
    }

    [Fact]
    public void A_full_group_is_skipped_for_another_group_within_reach()
    {
        var full = Guid.NewGuid();
        var other = Guid.NewGuid();
        var existing = Enumerable.Range(0, SplitPlanner.MaxGroupSize).Select(_ => Existing(0x100, full, DatasetSplit.Train)).ToList();
        existing.Add(Existing(0x101, other, DatasetSplit.Test));
        var planner = new SplitPlanner(20, existing);

        var decision = planner.Plan(ImageLabel.Ok, ShaHigh, 0x100);

        Assert.True(decision.JoinedGroup);
        Assert.Equal(other, decision.GroupKey);
        Assert.Equal(DatasetSplit.Test, decision.Split);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(20)]
    [InlineData(33)]
    [InlineData(50)]
    public void A_hundred_identical_pictures_do_not_all_end_up_on_one_side(int percent)
    {
        foreach (var seed in new[] { 1, 2, 3, 4, 5 })
        {
            var random = new Random(seed);
            var planner = new SplitPlanner(percent, []);
            var decisions = Enumerable.Range(0, 100).Select(_ => AddOne(planner, ImageLabel.Ok, RandomSha(random), 0xDEAD_BEEFUL)).ToArray();

            var test = decisions.Count(d => d.Split == DatasetSplit.Test);

            // Groups of up to eight follow their first image, so the share can be off by at most one group.
            Assert.InRange(test, 1, 99);
            Assert.True(
                Math.Abs(test - percent) <= SplitPlanner.MaxGroupSize,
                $"p={percent}, seed={seed}: {test} of 100 in test.");
            Assert.True(decisions.Select(d => d.GroupKey).Distinct().Count() >= 100 / SplitPlanner.MaxGroupSize);
        }
    }

    // ----- existing images and feedback -----

    [Fact]
    public void Existing_images_count_towards_the_share()
    {
        var hashes = FarApartHashes(30, 6);
        var empty = new SplitPlanner(10, []);
        var filled = new SplitPlanner(10, hashes.Take(20).Select(h => Existing(h)));

        // Empty project: 10 % of 1 is a tenth of an image, the sha decides (high sha: train).
        Assert.Equal(DatasetSplit.Train, empty.Plan(ImageLabel.Ok, ShaHigh, hashes[25]).Split);

        // 20 training images and no test image: 10 % of 21 is 2.1, more than a whole missing image.
        Assert.Equal(DatasetSplit.Test, filled.Plan(ImageLabel.Ok, ShaHigh, hashes[25]).Split);
    }

    [Fact]
    public void Existing_test_images_count_as_test_and_their_groups_keep_their_part()
    {
        var hashes = FarApartHashes(30, 7);
        var group = Guid.NewGuid();
        var existing = hashes.Take(8).Select(h => Existing(h)).Append(Existing(0xAAAAUL, group, DatasetSplit.Test)).Append(Existing(0xAAABUL, group, DatasetSplit.Test)).ToArray();
        var planner = new SplitPlanner(20, existing);

        // 10 images, 2 in test: 20 % of 11 is 2.2, the deficit is 0.2: the sha decides.
        Assert.Equal(DatasetSplit.Train, planner.Plan(ImageLabel.Ok, ShaHigh, hashes[20]).Split);
        Assert.Equal(DatasetSplit.Test, planner.Plan(ImageLabel.Ok, ShaLow, hashes[20]).Split);

        // And a look-alike of the test group is test whatever the deficit says.
        var joined = planner.Plan(ImageLabel.Ok, ShaHigh, 0xAAACUL);
        Assert.True(joined.JoinedGroup);
        Assert.Equal(DatasetSplit.Test, joined.Split);
        Assert.Equal(group, joined.GroupKey);
    }

    [Fact]
    public void Feedback_images_are_not_counted_in_the_percentages()
    {
        var hashes = FarApartHashes(30, 8);
        var feedback = hashes.Take(20).Select(h => Existing(h, source: ImageSource.Feedback));
        var planner = new SplitPlanner(20, feedback);

        // If the twenty feedback images counted, the deficit would be a whole image and the answer test.
        // They do not: the project is empty as far as the share goes, and the high sha picks train.
        Assert.Equal(DatasetSplit.Train, planner.Plan(ImageLabel.Ok, ShaHigh, hashes[25]).Split);
    }

    [Fact]
    public void Feedback_images_still_anchor_their_group()
    {
        var group = Guid.NewGuid();
        var planner = new SplitPlanner(20, [Existing(0xBEEFUL, group, DatasetSplit.Train, source: ImageSource.Feedback)]);

        // The deficit alone would ask for a test image only with a low sha; the group says train.
        var decision = planner.Plan(ImageLabel.Ok, ShaLow, 0xBEEFUL);

        Assert.True(decision.JoinedGroup);
        Assert.Equal(group, decision.GroupKey);
        Assert.Equal(DatasetSplit.Train, decision.Split);
    }

    [Fact]
    public void Images_added_later_count_the_same_as_existing_ones()
    {
        var hashes = FarApartHashes(12, 3);
        var viaConstructor = new SplitPlanner(20, hashes.Take(4).Select(h => Existing(h)));
        var viaAdd = new SplitPlanner(20, []);
        foreach (var h in hashes.Take(4))
        {
            viaAdd.Add(ImageLabel.Ok, h, new SplitDecision(DatasetSplit.Train, Guid.NewGuid(), JoinedGroup: false));
        }

        Assert.Equal(viaConstructor.Plan(ImageLabel.Ok, ShaHigh, hashes[10]).Split, viaAdd.Plan(ImageLabel.Ok, ShaHigh, hashes[10]).Split);
        Assert.Equal(DatasetSplit.Test, viaAdd.Plan(ImageLabel.Ok, ShaHigh, hashes[10]).Split);
    }

    // ----- argument checks -----

    [Theory]
    [InlineData(4)]
    [InlineData(51)]
    [InlineData(0)]
    [InlineData(-20)]
    [InlineData(int.MaxValue)]
    public void An_invalid_percent_is_refused(int percent)
    {
        Assert.Throws<ArgumentOutOfRangeException>(() => new SplitPlanner(percent, []));
    }

    [Fact]
    public void A_null_list_of_existing_images_is_refused()
    {
        Assert.Throws<ArgumentNullException>(() => new SplitPlanner(20, null!));
    }

    [Theory]
    [InlineData(0)]
    [InlineData(7)]
    public void A_sha_shorter_than_eight_bytes_is_refused(int length)
    {
        var planner = new SplitPlanner(20, []);

        Assert.Throws<ArgumentException>(() => planner.Plan(ImageLabel.Ok, new byte[length], 1));
    }

    [Fact]
    public void A_sha_of_eight_bytes_is_enough()
    {
        var planner = new SplitPlanner(20, []);

        var decision = planner.Plan(ImageLabel.Ok, new byte[8], 1);

        Assert.False(decision.JoinedGroup);
    }
}
