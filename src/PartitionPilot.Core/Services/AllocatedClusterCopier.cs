namespace PartitionPilot;

/// <summary>A run of clusters a volume's bitmap marks in use.</summary>
public readonly record struct ClusterRun(long FirstCluster, long Count);

/// <summary>
/// Copies only the clusters a file system uses. Free clusters hold nothing the file system will read, so
/// skipping them turns a copy of a mostly empty 1 TB volume into a copy of what's on it.
/// </summary>
public static class AllocatedClusterCopier
{
    public const int MaxChunkBytes = 8 * 1024 * 1024;

    /// <summary>
    /// The runs of set bits in a volume bitmap as <c>FSCTL_GET_VOLUME_BITMAP</c> returns it: bit n of the
    /// buffer (least significant bit of each byte first) is cluster <paramref name="firstCluster"/> + n.
    /// </summary>
    public static List<ClusterRun> RunsFromBitmap(ReadOnlySpan<byte> bitmap, long clusterCount, long firstCluster = 0)
    {
        var runs = new List<ClusterRun>();
        long runStart = -1;
        for (long bit = 0; bit < clusterCount; bit++)
        {
            var used = (bitmap[(int)(bit >> 3)] & (1 << (int)(bit & 7))) != 0;
            if (used && runStart < 0)
                runStart = bit;
            else if (!used && runStart >= 0)
            {
                runs.Add(new ClusterRun(firstCluster + runStart, bit - runStart));
                runStart = -1;
            }
        }

        if (runStart >= 0)
            runs.Add(new ClusterRun(firstCluster + runStart, clusterCount - runStart));
        return runs;
    }

    /// <summary>
    /// Copies the used clusters of the volume at <paramref name="sourceOffset"/> to <paramref name="destinationOffset"/>,
    /// plus the volume's tail past its last whole cluster, where NTFS keeps its backup boot sector.
    /// Returns the bytes copied.
    /// </summary>
    /// <param name="volumeBytes">The volume's size: the copy never reads or writes past it.</param>
    public static long Copy(
        IRawDisk source, long sourceOffset, IRawDisk destination, long destinationOffset,
        IReadOnlyList<ClusterRun> runs, int clusterSize, long volumeBytes,
        Action<long, long>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(source);
        ArgumentNullException.ThrowIfNull(destination);
        ArgumentNullException.ThrowIfNull(runs);
        var sectorSize = Math.Max(source.SectorSize, destination.SectorSize);
        if (clusterSize <= 0 || clusterSize % sectorSize != 0)
            throw new ArgumentOutOfRangeException(nameof(clusterSize), "The cluster size must be a whole number of sectors.");
        if (volumeBytes <= 0 || volumeBytes % sectorSize != 0)
            throw new ArgumentOutOfRangeException(nameof(volumeBytes), "The volume size must be a whole number of sectors.");

        var wholeClusters = volumeBytes / clusterSize;
        var ranges = runs
            .Select(run => (Start: run.FirstCluster * clusterSize, Length: Math.Min(run.Count, wholeClusters - run.FirstCluster) * clusterSize))
            .Where(range => range.Length > 0)
            .ToList();
        var tailStart = wholeClusters * clusterSize;
        // NTFS ends the volume one sector before the partition does and keeps a copy of its boot sector in
        // that sector, outside every cluster, so the last sector is always copied.
        var tail = (Start: Math.Min(tailStart, volumeBytes - sectorSize), Length: volumeBytes - Math.Min(tailStart, volumeBytes - sectorSize));
        ranges.Add(tail);

        var total = ranges.Sum(range => range.Length);
        var buffer = new AlignedBuffer(MaxChunkBytes);
        long copied = 0;
        foreach (var (start, length) in ranges)
        {
            for (long done = 0; done < length;)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var span = buffer.Span[..(int)Math.Min(MaxChunkBytes, length - done)];
                source.ReadAt(sourceOffset + start + done, span);
                destination.WriteAt(destinationOffset + start + done, span);
                done += span.Length;
                copied += span.Length;
                progress?.Invoke(copied, total);
            }
        }

        return copied;
    }
}
