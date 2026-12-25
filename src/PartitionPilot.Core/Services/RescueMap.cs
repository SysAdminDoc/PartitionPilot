using System.Globalization;
using System.IO;
using System.Text;

namespace PartitionPilot;

/// <summary>A run of bytes in a <see cref="RescueMap"/> that share one status.</summary>
public readonly record struct RescueMapBlock(long Offset, long Length, char Status)
{
    public long End => Offset + Length;
}

/// <summary>
/// What a rescue clone has read so far, kept in GNU ddrescue's mapfile format so a stopped copy can carry on
/// where it left off and <c>ddrescueview</c> can draw it. Lines starting with '#' are comments. The first other
/// line holds the current position, the current pass status and the pass number; every line after it is a
/// block: position, size and status. The blocks cover the disk from 0 without gaps or overlaps.
/// </summary>
public sealed class RescueMap
{
    /// <summary>Not read yet.</summary>
    public const char NonTried = '?';
    /// <summary>A block whose whole-block read failed and that hasn't been reread sector by sector yet.</summary>
    public const char NonTrimmed = '*';
    /// <summary>ddrescue's other "failed, not split yet" state. Treated like <see cref="NonTrimmed"/>.</summary>
    public const char NonScraped = '/';
    /// <summary>Sectors that failed even when read one at a time.</summary>
    public const char BadSector = '-';
    /// <summary>Read and written to the copy.</summary>
    public const char Finished = '+';

    private const string BlockStatuses = "?*/-+";
    private const string PassStatuses = "?*/-FG+";
    private const string SourcePrefix = "# PartitionPilot source:";
    private const string DestinationPrefix = "# PartitionPilot destination:";

    private readonly List<RescueMapBlock> _blocks = new();

    private RescueMap()
    {
    }

    public long Size => _blocks.Count == 0 ? 0 : _blocks[^1].End;

    public long CurrentPosition { get; set; }

    /// <summary>ddrescue's pass status: '?' copying, '/' rereading failed blocks, '+' finished.</summary>
    public char CurrentStatus { get; set; } = NonTried;

    public int CurrentPass { get; set; } = 1;

    /// <summary>The disk the map was read from, written as a comment so a resume onto other disks is refused.</summary>
    public string? SourceIdentity { get; set; }

    public string? DestinationIdentity { get; set; }

    public IReadOnlyList<RescueMapBlock> Blocks => _blocks;

    /// <summary>Bytes the copy is done with: read, or given up on one sector at a time.</summary>
    public long BytesDone => BytesWith(Finished) + BytesWith(BadSector);

    public static RescueMap Create(long size)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(size);
        var map = new RescueMap();
        map._blocks.Add(new RescueMapBlock(0, size, NonTried));
        return map;
    }

    public long BytesWith(char status)
    {
        long total = 0;
        foreach (var block in _blocks)
        {
            if (block.Status == status)
                total += block.Length;
        }
        return total;
    }

    /// <summary>A copy of the blocks with any of these statuses, so the caller can mark while it walks them.</summary>
    public List<RescueMapBlock> BlocksWith(params char[] statuses) =>
        _blocks.Where(block => statuses.Contains(block.Status)).ToList();

    /// <summary>Gives a range one status, splitting the blocks it cuts and joining neighbors that match.</summary>
    public void Mark(long offset, long length, char status)
    {
        if (length <= 0)
            return;
        if (!BlockStatuses.Contains(status))
            throw new ArgumentOutOfRangeException(nameof(status));
        if (offset < 0 || offset + length > Size)
            throw new ArgumentOutOfRangeException(nameof(offset));

        var end = offset + length;
        var first = FindBlock(offset);
        var last = FindBlock(end - 1);
        var head = _blocks[first];
        var tail = _blocks[last];

        var replacement = new List<RescueMapBlock>(3);
        if (head.Offset < offset)
            replacement.Add(head with { Length = offset - head.Offset });
        replacement.Add(new RescueMapBlock(offset, length, status));
        if (tail.End > end)
            replacement.Add(new RescueMapBlock(end, tail.End - end, tail.Status));

        _blocks.RemoveRange(first, last - first + 1);
        _blocks.InsertRange(first, replacement);

        var index = first + (head.Offset < offset ? 1 : 0);
        if (index + 1 < _blocks.Count && _blocks[index + 1].Status == status)
        {
            _blocks[index] = _blocks[index] with { Length = _blocks[index].Length + _blocks[index + 1].Length };
            _blocks.RemoveAt(index + 1);
        }
        if (index > 0 && _blocks[index - 1].Status == status)
        {
            _blocks[index - 1] = _blocks[index - 1] with { Length = _blocks[index - 1].Length + _blocks[index].Length };
            _blocks.RemoveAt(index);
        }
    }

    private int FindBlock(long position)
    {
        int low = 0, high = _blocks.Count - 1;
        while (low < high)
        {
            var middle = (low + high) / 2;
            if (_blocks[middle].End <= position)
                low = middle + 1;
            else
                high = middle;
        }
        return low;
    }

    public static RescueMap Load(string path)
    {
        using var reader = new StreamReader(path, Encoding.UTF8);
        return Parse(reader);
    }

    public static RescueMap Parse(TextReader reader)
    {
        var map = new RescueMap();
        var haveStatus = false;
        var number = 0;
        while (reader.ReadLine() is { } line)
        {
            number++;
            var text = line.Trim();
            if (text.Length == 0)
                continue;
            if (text.StartsWith('#'))
            {
                if (text.StartsWith(SourcePrefix, StringComparison.Ordinal))
                    map.SourceIdentity = text[SourcePrefix.Length..].Trim();
                else if (text.StartsWith(DestinationPrefix, StringComparison.Ordinal))
                    map.DestinationIdentity = text[DestinationPrefix.Length..].Trim();
                continue;
            }

            var fields = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
            if (!haveStatus)
            {
                if (fields.Length is < 2 or > 3 || fields[1].Length != 1 || !PassStatuses.Contains(fields[1][0]))
                    throw BadLine(number);
                map.CurrentPosition = ParseNumber(fields[0], number);
                map.CurrentStatus = fields[1][0];
                map.CurrentPass = fields.Length == 3 ? checked((int)ParseNumber(fields[2], number)) : 1;
                haveStatus = true;
                continue;
            }

            if (fields.Length != 3 || fields[2].Length != 1 || !BlockStatuses.Contains(fields[2][0]))
                throw BadLine(number);
            var position = ParseNumber(fields[0], number);
            var size = ParseNumber(fields[1], number);
            if (size <= 0 || position != map.Size)
                throw BadLine(number);
            map._blocks.Add(new RescueMapBlock(position, size, fields[2][0]));
        }

        if (map._blocks.Count == 0)
            throw new FormatException(CoreStrings.Get("RescueMapEmpty"));
        return map;
    }

    private static FormatException BadLine(int number) =>
        new(CoreStrings.Format("RescueMapBadLine", number));

    /// <summary>Reads a number the way ddrescue does (C's strtoll with base 0): 0x for hex, a leading 0 for octal.</summary>
    private static long ParseNumber(string text, int line)
    {
        try
        {
            if (text.StartsWith("0x", StringComparison.OrdinalIgnoreCase))
                return long.Parse(text.AsSpan(2), NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture);
            if (text.Length > 1 && text[0] == '0')
                return Convert.ToInt64(text[1..], 8);
            return long.Parse(text, NumberStyles.None, CultureInfo.InvariantCulture);
        }
        catch (Exception ex) when (ex is FormatException or OverflowException or ArgumentException)
        {
            throw BadLine(line);
        }
    }

    public void Write(TextWriter writer, DateTimeOffset now)
    {
        writer.Write("# Mapfile. Created by PartitionPilot " + UpdateService.GetCurrentVersion() + "\n");
        writer.Write("# Current time: " + now.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture) + "\n");
        if (SourceIdentity is not null)
            writer.Write(SourcePrefix + " " + OneLine(SourceIdentity) + "\n");
        if (DestinationIdentity is not null)
            writer.Write(DestinationPrefix + " " + OneLine(DestinationIdentity) + "\n");
        if (CurrentStatus == Finished)
            writer.Write("# Finished\n");
        writer.Write("# current_pos  current_status  current_pass\n");
        writer.Write($"{Hex(CurrentPosition)}     {CurrentStatus}               {CurrentPass.ToString(CultureInfo.InvariantCulture)}\n");
        writer.Write("#      pos        size  status\n");

        RescueMapBlock? pending = null;
        foreach (var block in _blocks)
        {
            if (pending is { } open && open.Status == block.Status)
            {
                pending = open with { Length = open.Length + block.Length };
                continue;
            }
            if (pending is { } done)
                writer.Write($"{Hex(done.Offset)}  {Hex(done.Length)}  {done.Status}\n");
            pending = block;
        }
        if (pending is { } final)
            writer.Write($"{Hex(final.Offset)}  {Hex(final.Length)}  {final.Status}\n");
    }

    /// <summary>
    /// Writes the map next to <paramref name="path"/> and then moves it into place, so a crash or a pulled
    /// cable mid-write leaves the last good map rather than half of a new one.
    /// </summary>
    public void Save(string path)
    {
        var full = Path.GetFullPath(path);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        var temp = full + ".tmp";
        using (var writer = new StreamWriter(temp, append: false, new UTF8Encoding(false)))
            Write(writer, DateTimeOffset.Now);
        File.Move(temp, full, overwrite: true);
    }

    private static string Hex(long value) => "0x" + value.ToString("X8", CultureInfo.InvariantCulture);

    private static string OneLine(string text) => text.Replace('\r', ' ').Replace('\n', ' ').Trim();
}
