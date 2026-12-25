namespace PartitionPilot.Tests;

/// <summary>An <see cref="IRawDisk"/> held in memory, with reads and writes that can be made to fail.</summary>
internal sealed class MemoryDisk : IRawDisk
{
    private readonly List<(long Offset, long Length)> _unreadable = [];

    // A pass starts with the write at offset 0.
    private int _pass;

    public required byte[] Data { get; init; }
    public int SectorSize { get; init; } = 512;
    public long? FailWriteAt { get; set; }
    public int FailFromPass { get; set; } = 1;
    public long? StuckByteAt { get; set; }
    public int Writes { get; private set; }
    public long BytesWritten { get; private set; }

    public long Length => Data.LongLength;

    public static MemoryDisk Filled(long length, byte value)
    {
        var data = new byte[length];
        Array.Fill(data, value);
        return new MemoryDisk { Data = data };
    }

    /// <summary>A disk whose bytes follow a pattern that differs at every offset, so a shifted copy shows.</summary>
    public static MemoryDisk Patterned(long length)
    {
        var data = new byte[length];
        for (long i = 0; i < length; i++)
            data[i] = (byte)(i * 31 + (i >> 9));
        return new MemoryDisk { Data = data };
    }

    /// <summary>Any read that touches this range fails, the way a bad sector does.</summary>
    public void MakeUnreadable(long offset, long length) => _unreadable.Add((offset, length));

    public void WriteAt(long offset, ReadOnlySpan<byte> data)
    {
        if (offset == 0)
            _pass++;
        if (_pass >= FailFromPass && FailWriteAt is { } failAt && failAt >= offset && failAt < offset + data.Length)
            throw new IOException("The request could not be performed because of an I/O device error.");

        Writes++;
        BytesWritten += data.Length;
        data.CopyTo(Data.AsSpan(checked((int)offset), data.Length));
        if (StuckByteAt is { } stuck && stuck >= offset && stuck < offset + data.Length)
            Data[stuck] = 0xAB;
    }

    /// <summary>Called with the offset of every read before it happens, so a test can make one slow.</summary>
    public Action<long>? BeforeRead { get; set; }

    /// <summary>When set, every read's offset and length is added to it, failed ones included.</summary>
    public List<(long Offset, int Length)>? ReadLog { get; set; }

    public void ReadAt(long offset, Span<byte> buffer)
    {
        BeforeRead?.Invoke(offset);
        ReadLog?.Add((offset, buffer.Length));
        var end = offset + buffer.Length;
        if (_unreadable.Any(range => range.Offset < end && range.Offset + range.Length > offset))
            throw new IOException("Data error (cyclic redundancy check).");

        Data.AsSpan(checked((int)offset), buffer.Length).CopyTo(buffer);
    }

    public void Dispose()
    {
    }
}
