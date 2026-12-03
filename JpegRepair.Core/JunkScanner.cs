namespace JpegRepair.Core;

/// <summary>
/// Finds stretches of a file, from the start of its scan data on, that can't be picture data: one byte value repeated
/// for at least a sector (zeroed or wiped sectors; long runs of 0xFF are found by <see cref="EntropyData"/> itself), and
/// 4 KiB clusters of foreign data (random-looking data from another file, or NTFS file records).
/// </summary>
/// <remarks>
/// <para>
/// In valid scan data every 0xFF is followed by 0x00 (byte stuffing), a restart marker or the end of the scan. Foreign
/// data has 0xFF followed by anything. An 0xFF followed by a byte with a single bit set doesn't count against the data:
/// that is what a flipped bit in a stuffing byte looks like, and bursts of flipped bits damage the picture's own data,
/// which is still there.
/// </para>
/// <para>
/// A 4 KiB cluster is suspect when it holds at least <see cref="MinImpossible"/> 0xFF pairs that can't occur. A run of
/// suspect clusters (after dropping clusters at its ends whose own pairs are at most half impossible) is foreign when
/// more than half of its 0xFF pairs can't occur: random data has over 90 %, while the picture's own data hit by a burst
/// of flipped bits, which has many stuffing bytes left, stays well under half. A cluster with a sector that starts
/// with an NTFS file record ("FILE") is foreign too. Clusters and sectors are counted from the start of the file, which
/// is where a file system puts their boundaries.
/// </para>
/// <para>
/// A repeated byte can't be valid data for long either: every MCU needs codes that are not all the same bits, and a
/// sector's worth of the same byte would be thousands of identical codes.
/// </para>
/// </remarks>
internal static class JunkScanner
{
    public const int SectorSize = 512;
    public const int ClusterSize = 4096;

    /// <summary>Fewest 0xFF pairs that can't occur for a cluster to be suspect.</summary>
    private const int MinImpossible = 2;

    /// <summary>Fewest 0xFF pairs in a run of clusters for the share that can't occur to say anything.</summary>
    private const int MinPairsToJudge = 6;

    /// <param name="Start">File offset of the first byte.</param>
    /// <param name="End">File offset after the last byte.</param>
    public readonly record struct Region(int Start, int End, LostDataKind Kind);

    /// <summary>The regions from <paramref name="start"/> on, sorted, not overlapping.</summary>
    /// <param name="minRepeat">Shortest run of one repeated byte that counts.</param>
    public static List<Region> Find(byte[] file, int start, int minRepeat)
    {
        var regions = new List<Region>();
        FindRepeated(file, start, minRepeat, regions);
        FindForeign(file, start, regions);
        regions.Sort((a, b) => a.Start.CompareTo(b.Start));
        return Merge(regions);
    }

    private static void FindRepeated(byte[] file, int start, int minRepeat, List<Region> regions)
    {
        int i = Math.Max(0, start);
        while (i < file.Length)
        {
            byte b = file[i];
            int j = i + 1;
            while (j < file.Length && file[j] == b)
                j++;

            if (b != 0xFF && j - i >= minRepeat)
            {
                // A 0x00 right after an 0xFF is a stuffing byte: it belongs to the data before.
                int first = b == 0x00 && i > 0 && file[i - 1] == 0xFF ? i + 1 : i;
                if (j - first >= minRepeat)
                    regions.Add(new Region(first, j, LostDataKind.Repeated));
            }

            i = j;
        }
    }

    private static void FindForeign(byte[] file, int start, List<Region> regions)
    {
        int length = file.Length;
        start = Math.Max(0, start);
        if (start >= length)
            return;

        int first = start / ClusterSize, count = (length - 1) / ClusterSize - first + 1;
        var pairs = new int[count];
        var impossible = new int[count];
        var fileRecord = new bool[count];
        for (int k = start; k < length; k++)
        {
            int c = k / ClusterSize - first;
            if (k % SectorSize == 0 && k + 4 <= length &&
                file[k] == (byte)'F' && file[k + 1] == (byte)'I' && file[k + 2] == (byte)'L' && file[k + 3] == (byte)'E')
                fileRecord[c] = true;

            if (file[k] != 0xFF || k + 1 >= length)
                continue;
            byte next = file[k + 1];
            if (next == 0xFF)
                continue;
            pairs[c]++;
            if (next != 0x00 && !Markers.IsRst(next) && next != Markers.EOI && (next & (next - 1)) != 0)
                impossible[c]++;
        }

        bool Suspect(int c) => impossible[c] >= MinImpossible || fileRecord[c];
        bool MostlyImpossible(int c) => fileRecord[c] || impossible[c] * 2 > pairs[c];

        for (int c = 0; c < count;)
        {
            if (!Suspect(c))
            {
                c++;
                continue;
            }

            int end = c;
            while (end < count && Suspect(end))
                end++;
            int lo = c, hi = end;
            while (lo < hi && !MostlyImpossible(lo))
                lo++;
            while (hi > lo && !MostlyImpossible(hi - 1))
                hi--;

            int runPairs = 0, runImpossible = 0;
            bool anyRecord = false;
            for (int k = lo; k < hi; k++)
            {
                runPairs += pairs[k];
                runImpossible += impossible[k];
                anyRecord |= fileRecord[k];
            }

            if (hi > lo && (anyRecord || runPairs >= MinPairsToJudge && runImpossible * 2 > runPairs))
            {
                int from = Math.Max(start, (first + lo) * ClusterSize);
                int to = Math.Min(length, (first + hi) * ClusterSize);
                regions.Add(new Region(from, to, LostDataKind.Foreign));
            }

            c = end;
        }
    }

    /// <summary>Joins regions that overlap or touch; a join with foreign data is foreign.</summary>
    private static List<Region> Merge(List<Region> sorted)
    {
        var merged = new List<Region>(sorted.Count);
        foreach (var region in sorted)
        {
            if (merged.Count > 0 && region.Start <= merged[^1].End)
            {
                var last = merged[^1];
                var kind = last.Kind == LostDataKind.Foreign || region.Kind == LostDataKind.Foreign
                    ? LostDataKind.Foreign
                    : last.Kind;
                merged[^1] = new Region(last.Start, Math.Max(last.End, region.End), kind);
            }
            else
            {
                merged.Add(region);
            }
        }

        return merged;
    }
}
