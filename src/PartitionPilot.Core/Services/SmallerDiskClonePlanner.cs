namespace PartitionPilot;

/// <summary>A source partition as the smaller-disk planner sees it.</summary>
/// <param name="Resizable">
/// The volume can shrink: an NTFS data volume Windows reports a minimum size for. Everything else (EFI,
/// MSR, Recovery, other file systems) keeps its exact size on the destination.
/// </param>
/// <param name="MinimumSize">The smallest size Windows can shrink it to, in bytes. Ignored when not resizable.</param>
public sealed record ClonePartitionSource(int Number, long Offset, long Size, bool Resizable, long MinimumSize);

/// <summary>Where a source partition lands on the destination and how big it is there.</summary>
public sealed record ClonePartitionPlacement(int Number, long SourceOffset, long SourceSize, long Offset, long Size)
{
    /// <summary>The source volume has to shrink to <see cref="Size"/> before it's copied.</summary>
    public bool Shrinks => Size < SourceSize;
}

/// <summary>
/// Lays a disk's partitions out again on a smaller GPT disk. They keep their order and pack from 1 MB in,
/// each on a 1 MB boundary. Fixed partitions keep their size; the resizable ones share what's left in
/// proportion to their size on the source, none below its shrink minimum and none above its source size.
/// </summary>
public static class SmallerDiskClonePlanner
{
    public const long Alignment = 1024 * 1024;
    private const int GptEntryArrayBytes = 128 * 128;

    public static IReadOnlyList<ClonePartitionPlacement> Plan(
        IReadOnlyList<ClonePartitionSource> partitions, long destinationBytes, int sectorSize)
    {
        ArgumentNullException.ThrowIfNull(partitions);
        if (sectorSize < 512 || sectorSize % 512 != 0)
            throw new ArgumentOutOfRangeException(nameof(sectorSize));
        if (partitions.Count == 0)
            throw new InvalidOperationException(CoreStrings.Get("CloneSmallerNoPartitions"));

        // The backup GPT (its entry array, then its header) fills the disk's last sectors.
        var end = AlignDown(destinationBytes - GptEntryArrayBytes - sectorSize, Alignment);
        var available = end - Alignment;

        var ordered = partitions.OrderBy(p => p.Offset).ToList();
        var resizable = ordered.Where(p => p.Resizable).ToList();
        var fixedSpace = ordered.Where(p => !p.Resizable).Sum(p => AlignUp(p.Size, Alignment));
        var minimums = resizable.ToDictionary(p => p.Number, p => Math.Min(AlignUp(Math.Max(p.MinimumSize, Alignment), Alignment), AlignUp(p.Size, Alignment)));
        var needed = fixedSpace + minimums.Values.Sum();
        if (needed > available)
            throw new InvalidOperationException(CoreStrings.Format("CloneSmallerTooSmall",
                SizeUtil.Format(destinationBytes), SizeUtil.Format(needed + 2 * Alignment), SizeUtil.Format(needed - available)));

        var sizes = Share(resizable, minimums, available - fixedSpace);

        var placements = new List<ClonePartitionPlacement>();
        var offset = Alignment;
        foreach (var partition in ordered)
        {
            var size = partition.Resizable ? sizes[partition.Number] : partition.Size;
            placements.Add(new ClonePartitionPlacement(partition.Number, partition.Offset, partition.Size, offset, size));
            offset = AlignUp(offset + size, Alignment);
        }

        return placements;
    }

    /// <summary>
    /// Splits <paramref name="space"/> among the resizable partitions in proportion to their source size.
    /// A partition whose share falls under its minimum gets the minimum and drops out, and the rest is
    /// shared again; one whose share passes its source size keeps its source size. Rounding leftovers go to
    /// the largest partition that can still take them.
    /// </summary>
    private static Dictionary<int, long> Share(
        IReadOnlyList<ClonePartitionSource> resizable, IReadOnlyDictionary<int, long> minimums, long space)
    {
        var sizes = new Dictionary<int, long>();
        var pool = resizable.ToList();
        var remaining = space;

        while (pool.Count > 0)
        {
            var total = (double)pool.Sum(p => p.Size);
            var pinned = pool.FirstOrDefault(p => AlignDown((long)(p.Size / total * remaining), Alignment) < minimums[p.Number])
                         ?? pool.FirstOrDefault(p => AlignDown((long)(p.Size / total * remaining), Alignment) >= AlignUp(p.Size, Alignment));
            if (pinned is null)
                break;

            var share = AlignDown((long)(pinned.Size / total * remaining), Alignment);
            sizes[pinned.Number] = share < minimums[pinned.Number] ? minimums[pinned.Number] : AlignUp(pinned.Size, Alignment);
            remaining -= sizes[pinned.Number];
            pool.Remove(pinned);
        }

        if (pool.Count > 0)
        {
            var total = (double)pool.Sum(p => p.Size);
            foreach (var partition in pool)
                sizes[partition.Number] = AlignDown((long)(partition.Size / total * remaining), Alignment);

            var leftover = remaining - pool.Sum(p => sizes[p.Number]);
            var largest = pool.MaxBy(p => p.Size)!;
            sizes[largest.Number] = Math.Min(sizes[largest.Number] + AlignDown(leftover, Alignment), AlignUp(largest.Size, Alignment));
        }

        return sizes;
    }

    private static long AlignUp(long value, long alignment) => (value + alignment - 1) / alignment * alignment;

    private static long AlignDown(long value, long alignment) => value / alignment * alignment;
}
