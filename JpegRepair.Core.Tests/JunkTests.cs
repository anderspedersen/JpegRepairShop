namespace JpegRepair.Core.Tests;

public class JunkTests
{
    // An offset well inside photo.JPG's scan, on a 4 KiB cluster boundary (49 × 4096).
    private const int At = 200704;

    /// <summary>Random bytes with every 0xFF pair that could be read as a marker ending the scan made harmless.</summary>
    private static byte[] RandomData(int length, int seed)
    {
        var data = new byte[length];
        new Random(seed).NextBytes(data);
        for (int i = 0; i + 1 < length; i++)
        {
            if (data[i] == 0xFF && data[i + 1] is 0xD9 or >= 0xC0 and <= 0xCF or >= 0xDA and <= 0xEF or 0xFE)
                data[i + 1] = 0x12;
        }

        return data;
    }

    /// <summary>Varied bytes without 0xFF that no check takes for lost data.</summary>
    private static byte[] Filler(int length) => Enumerable.Range(0, length).Select(i => (byte)(1 + i % 250)).ToArray();

    private static bool SameAc(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        for (int k = 0; k < a.Length; k++)
        {
            if (k % 64 != 0 && a[k] != b[k])
                return false;
        }

        return true;
    }

    private static double SameAcShare(JpegDocument doc, JpegDocument original, int from, int to)
    {
        int same = 0;
        for (int i = from; i < to; i++)
        {
            if (SameAc(doc.GetCoefficients(i), original.GetCoefficients(i)))
                same++;
        }

        return (double)same / (to - from);
    }

    [Fact]
    public void Zeroed_sectors_are_skipped_as_lost_data()
    {
        byte[] file = [0x12, 0x34, .. new byte[600], 0x56, 0xFF, 0x00, .. new byte[10], 0x78, 0xFF, 0xD9];

        var entropy = EntropyData.Extract(file, 0);

        Assert.Equal(new FillRun(2, 2, 600, LostDataKind.Repeated), Assert.Single(entropy.FillRuns));
        // The short run of zeros is read as data.
        Assert.Equal([0x12, 0x34, 0x56, 0xFF, .. new byte[10], 0x78], entropy.Bytes);
    }

    [Fact]
    public void A_stuffing_byte_before_zeros_stays_with_the_data()
    {
        byte[] file = [0x12, 0xFF, .. new byte[600], 0x56, 0xFF, 0xD9];

        var entropy = EntropyData.Extract(file, 0);

        Assert.Equal(new FillRun(2, 3, 599, LostDataKind.Repeated), Assert.Single(entropy.FillRuns));
        Assert.Equal([0x12, 0xFF, 0x56], entropy.Bytes);
    }

    [Fact]
    public void A_cluster_of_random_data_is_skipped_as_foreign()
    {
        byte[] file = [.. Filler(4096), .. RandomData(4096, 1), .. Filler(100), 0xFF, 0xD9];

        var entropy = EntropyData.Extract(file, 0);

        Assert.Equal(new FillRun(4096, 4096, 4096, LostDataKind.Foreign), Assert.Single(entropy.FillRuns));
        Assert.Equal(4196, entropy.Bytes.Length);
    }

    [Fact]
    public void A_cluster_of_file_system_records_is_skipped_as_foreign()
    {
        var cluster = Filler(4096);
        "FILE0"u8.CopyTo(cluster.AsSpan(1024));
        byte[] file = [.. Filler(4096), .. cluster, 0x56, 0xFF, 0xD9];

        var entropy = EntropyData.Extract(file, 0);

        Assert.Equal(LostDataKind.Foreign, Assert.Single(entropy.FillRuns).Kind);
    }

    [Fact]
    public void A_cluster_holding_the_end_of_the_scan_is_not_skipped()
    {
        var junk = RandomData(4096, 2);
        junk[2000] = 0xFF;
        junk[2001] = Markers.EOI;
        byte[] file = [.. Filler(4096), .. junk, .. Filler(100)];

        var entropy = EntropyData.Extract(file, 0);

        Assert.Empty(entropy.FillRuns);
        Assert.Equal(Markers.EOI, entropy.EndMarker);
        Assert.Equal(4096 + 2000, entropy.SourceEnd);
    }

    [Fact]
    public void Bit_flips_in_the_picture_data_are_not_taken_for_foreign_data()
    {
        var bytes = TestFiles.Read(TestFiles.Photo);
        var random = new Random(3);
        for (int i = At; i < At + 8192; i += 32)
            bytes[i] ^= (byte)(1 << random.Next(8));

        var file = JpegFile.Parse(bytes);

        Assert.Empty(file.Entropy.FillRuns);
    }

    public static TheoryData<string> Kinds => new() { "zeros", "random" };

    [Theory]
    [MemberData(nameof(Kinds))]
    public void Lost_cluster_gets_its_blanks_where_the_data_was(string kind)
    {
        // 8 KiB of junk written over the scan (178 MCUs): the reader skips it, so that data is missing and
        // everything after it is almost 2 rows too early until Fix all inserts blanks there.
        var original = JpegDocument.Decode(TestFiles.Read(TestFiles.Photo));
        var bytes = TestFiles.Read(TestFiles.Photo);
        const int length = 8192;
        if (kind == "zeros")
            Array.Clear(bytes, At, length);
        else
            RandomData(length, 4).CopyTo(bytes, At);

        var doc = JpegDocument.Decode(bytes);
        var run = Assert.Single(doc.File.Entropy.FillRuns);
        Assert.Equal(kind == "zeros" ? LostDataKind.Repeated : LostDataKind.Foreign, run.Kind);
        // A zero byte of the picture data next to the zeros can join the run.
        Assert.InRange(run.SourceOffset, At - 4, At + 1);
        Assert.InRange(run.Length, length - 1, length + 8);
        Assert.Contains(doc.File.Warnings, w => w.StartsWith("Lost data at offset 0x"));

        var plan = doc.PlanDpFix();

        // 178 MCUs were stored there (5776–5953); the estimate from the bytes is 172. The blanks go at the gap, and
        // no intact MCUs are removed to make room for more of them.
        Assert.InRange(plan.Inserted, 160, 200);
        Assert.Equal(0, plan.Removed);
        foreach (var step in plan.Steps)
            doc.ApplyDpStep(step);
        // Rows well below the gap are back in place: same AC coefficients as the intact picture.
        Assert.True(SameAcShare(doc, original, 9000, 9300) > 0.95);
        Assert.True(SameAcShare(doc, original, 14000, 14300) > 0.95);
    }

    [Fact]
    public void Scan_short_after_lost_data_does_not_read_into_a_picture_after_padding()
    {
        // The zeros are skipped, so the scan runs out before the picture is full; what follows the end marker is padding
        // and then another picture (as an MPF preview), which must not be read as more scan data.
        var photo = TestFiles.Read(TestFiles.Photo);
        var bytes = photo.ToArray();
        Array.Clear(bytes, At, 8192);
        int end = photo.Length - 2;
        Assert.Equal(Markers.EOI, photo[end + 1]);
        bytes = [.. bytes, .. Enumerable.Repeat((byte)0xFF, 25), .. photo];

        var file = JpegFile.Parse(bytes);
        ScanDecoder.Decode(file);

        Assert.Equal(Markers.EOI, file.Entropy.EndMarker);
        Assert.Equal(end, file.Entropy.SourceEnd);
    }

    [Fact]
    public void With_restart_markers_the_data_after_lost_data_is_put_before_the_next_marker()
    {
        var bytes = TestFiles.Read(TestFiles.PhotoWithRestartMarkers);
        var intact = JpegFile.Parse(bytes);
        var original = JpegDocument.Decode(bytes);
        int interval = intact.RestartInterval;

        // The longest interval in the middle of the picture; zeros over a quarter of its bytes, from a quarter in.
        var markers = intact.Entropy.RestartMarkers;
        int best = 40;
        for (int i = 40; i < 120; i++)
        {
            if (markers[i + 1].SourceOffset - markers[i].SourceOffset > markers[best + 1].SourceOffset - markers[best].SourceOffset)
                best = i;
        }

        int start = markers[best].SourceOffset + 2, size = markers[best + 1].SourceOffset - start;
        int length = Math.Max(512, size / 4 / 512 * 512);
        Assert.True(size > 2 * length + 512, $"interval of {size} bytes is too short for the test");
        Array.Clear(bytes, start + size / 4, length);

        var doc = JpegDocument.Decode(bytes);
        Assert.Single(doc.File.Entropy.FillRuns);

        // MCUs of the damaged interval: the data before the zeros at the start, Missing where they were, and the data
        // after them at the end, in place (AC as in the intact picture; DC is unknown after a gap).
        int first = (best + 1) * interval, end = first + interval;
        Assert.True(SameAc(doc.GetCoefficients(first), original.GetCoefficients(first)));
        Assert.Contains(Enumerable.Range(first, interval), i => doc[i].Status == McuStatus.Missing);
        for (int i = end - 10; i < end; i++)
            Assert.True(SameAc(doc.GetCoefficients(i), original.GetCoefficients(i)), $"MCU {i} is not in place");
        // The intervals around it are untouched.
        Assert.Equal(1.0, SameAcShare(doc, original, first - interval, first));
        Assert.Equal(1.0, SameAcShare(doc, original, end, end + interval));
    }
}
