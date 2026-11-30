using System.Buffers.Binary;

namespace Licenta.Core.Dataset;

/// <summary>Where a new image goes. <see cref="JoinedGroup"/> is true when it follows a near-duplicate already in the project.</summary>
internal readonly record struct SplitDecision(DatasetSplit Split, Guid GroupKey, bool JoinedGroup);

/// <summary>
/// Decides once, when an image is added, whether it belongs to the training part or to the
/// fixed test part (docs/dataset.md, "Setul fix de test").
/// <list type="bullet">
/// <item>An image that looks like one already in the project (fingerprints at most
/// <see cref="NearDuplicateBits"/> bits apart) joins that image's group and gets its part, so the
/// same picture can never be in both.</item>
/// <item>Otherwise the part is chosen per label so that the test share stays within one image of
/// the project's percentage, using only the content hash of the file: importing the same files
/// into the same project state gives the same parts.</item>
/// </list>
/// A group stops growing at <see cref="MaxGroupSize"/> images. Pictures of identical parts in a
/// fixed position can all look alike to the fingerprint; without the limit they would all follow
/// the first one into the same part and the other part would stay empty.
/// </summary>
internal sealed class SplitPlanner
{
    public const int NearDuplicateBits = 5;
    public const int MaxGroupSize = 8;

    private readonly int _testPercent;
    private readonly List<(ulong Hash, Guid GroupKey)> _images = [];
    private readonly Dictionary<Guid, (DatasetSplit Split, int Count)> _groups = [];
    private readonly int[] _total = new int[2];
    private readonly int[] _test = new int[2];

    public SplitPlanner(int testPercent, IEnumerable<DatasetImage> existing)
    {
        ArgumentNullException.ThrowIfNull(existing);
        if (!DatasetRules.IsValidTestPercent(testPercent))
        {
            throw new ArgumentOutOfRangeException(nameof(testPercent), testPercent, "The test percentage is out of range.");
        }

        _testPercent = testPercent;
        foreach (var image in existing)
        {
            Register(image.Label, image.Source, image.PerceptualHash, image.GroupKey, image.Split);
        }
    }

    /// <summary>The decision for a new image. Nothing is recorded until <see cref="Add"/>.</summary>
    public SplitDecision Plan(ImageLabel label, ReadOnlySpan<byte> sha256, ulong perceptualHash)
    {
        if (sha256.Length < sizeof(ulong))
        {
            throw new ArgumentException("A SHA-256 hash is expected.", nameof(sha256));
        }

        if (FindGroup(perceptualHash) is { } group)
        {
            return new SplitDecision(_groups[group].Split, group, JoinedGroup: true);
        }

        // In hundredths of an image: how far the test part of this label is below its share,
        // counting the new image.
        var index = (int)label;
        var deficit = ((long)_testPercent * (_total[index] + 1)) - (100L * _test[index]);

        DatasetSplit split;
        if (deficit >= 100)
        {
            split = DatasetSplit.Test;
        }
        else if (deficit <= 0)
        {
            split = DatasetSplit.Train;
        }
        else
        {
            // A number in [0, 1) that depends only on the content of the file.
            var u = (BinaryPrimitives.ReadUInt64BigEndian(sha256) >> 11) * (1.0 / (1UL << 53));
            split = u * 100 < deficit ? DatasetSplit.Test : DatasetSplit.Train;
        }

        return new SplitDecision(split, Guid.NewGuid(), JoinedGroup: false);
    }

    /// <summary>Records an image that was stored with <paramref name="decision"/>.</summary>
    public void Add(ImageLabel label, ulong perceptualHash, SplitDecision decision) =>
        Register(label, ImageSource.File, perceptualHash, decision.GroupKey, decision.Split);

    private void Register(ImageLabel label, ImageSource source, ulong hash, Guid groupKey, DatasetSplit split)
    {
        _images.Add((hash, groupKey));
        _groups[groupKey] = _groups.TryGetValue(groupKey, out var group) ? (group.Split, group.Count + 1) : (split, 1);

        // Feedback images are always training images and are added outside this planner: they
        // are not part of the population the percentage applies to.
        if (source != ImageSource.Feedback)
        {
            _total[(int)label]++;
            if (split == DatasetSplit.Test)
            {
                _test[(int)label]++;
            }
        }
    }

    /// <summary>The group of the closest look-alike that still has room; the earliest one when several are equally close.</summary>
    private Guid? FindGroup(ulong hash)
    {
        Guid? best = null;
        var bestDistance = NearDuplicateBits + 1;
        foreach (var (otherHash, groupKey) in _images)
        {
            var distance = PerceptualHash.Distance(hash, otherHash);
            if (distance < bestDistance && _groups[groupKey].Count < MaxGroupSize)
            {
                best = groupKey;
                bestDistance = distance;
                if (distance == 0)
                {
                    break;
                }
            }
        }

        return best;
    }
}
