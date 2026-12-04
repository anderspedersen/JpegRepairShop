namespace JpegRepair.Core.Tests;

public class DecoderTests
{
    public static TheoryData<string> Samples => TestFiles.Samples;

    [Theory]
    [MemberData(nameof(Samples))]
    public void Intact_file_decodes_without_issues(string name)
    {
        var jpeg = DecodedJpeg.Decode(TestFiles.Read(name));

        Assert.Empty(jpeg.File.Warnings);
        Assert.Empty(jpeg.Scan.Issues);
        Assert.Equal(jpeg.File.Frame.McuCount, jpeg.Scan.CountWithStatus(McuStatus.Ok));
    }

    [Fact]
    public void Headers_are_parsed()
    {
        var file = JpegFile.Parse(TestFiles.Read(TestFiles.Photo));

        Assert.Equal(1600, file.Frame.Width);
        Assert.Equal(1200, file.Frame.Height);
        Assert.Equal(16, file.Frame.McuWidth);
        Assert.Equal(8, file.Frame.McuHeight);
        Assert.Equal(100 * 150, file.Frame.McuCount);
        Assert.Equal(4, file.Frame.BlocksPerMcu);
        Assert.Equal(Markers.EOI, file.Entropy.EndMarker);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Reencoding_reproduces_the_original_scan_bytes(string name)
    {
        var data = TestFiles.Read(name);
        var file = JpegFile.Parse(data);
        var scan = ScanDecoder.Decode(file);

        var encoded = ScanEncoder.Encode(file, scan.Layout, scan.Coefficients);

        var original = data.AsSpan(file.ScanDataOffset, file.Entropy.SourceEnd - file.ScanDataOffset).ToArray();
        Assert.Equal(original, encoded);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Saving_an_unedited_file_gives_identical_bytes(string name)
    {
        var data = TestFiles.Read(name);
        Assert.Equal(data, DecodedJpeg.Decode(data).Save());
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Render_fills_the_whole_image(string name)
    {
        var jpeg = DecodedJpeg.Decode(TestFiles.Read(name));

        var pixels = jpeg.RenderBgra();

        Assert.Equal(jpeg.Width * jpeg.Height * 4, pixels.Length);
        for (int i = 3; i < pixels.Length; i += 4)
            Assert.Equal(255, pixels[i]);
        Assert.True(pixels.Distinct().Count() > 64, "Image looks flat.");
    }

    [Fact]
    public void Truncated_file_keeps_the_decoded_part_and_marks_the_rest_missing()
    {
        var data = TestFiles.Read(TestFiles.Photo);
        var file = JpegFile.Parse(data);
        int cut = file.ScanDataOffset + (data.Length - file.ScanDataOffset) / 2;

        var jpeg = DecodedJpeg.Decode(data[..cut]);

        Assert.Null(jpeg.File.Entropy.EndMarker);
        Assert.NotEmpty(jpeg.Scan.Issues);
        Assert.Equal(McuStatus.Ok, jpeg.Scan.Mcus[0].Status);
        Assert.Equal(McuStatus.Missing, jpeg.Scan.Mcus[^1].Status);
        int ok = jpeg.Scan.CountWithStatus(McuStatus.Ok);
        Assert.InRange(ok, jpeg.File.Frame.McuCount / 4, jpeg.File.Frame.McuCount - 1);

        // Still renders and saves (missing MCUs become flat grey blocks).
        Assert.Equal(jpeg.Width * jpeg.Height * 4, jpeg.RenderBgra().Length);
        var saved = jpeg.Save();
        Assert.Equal(Markers.EOI, saved[^1]);
    }

    [Theory]
    [MemberData(nameof(Samples))]
    public void Damaged_scan_data_never_throws(string name)
    {
        var data = TestFiles.Read(name);
        int scanStart = JpegFile.Parse(data).ScanDataOffset;
        var random = new Random(1234);

        for (int round = 0; round < 40; round++)
        {
            var damaged = (byte[])data.Clone();
            switch (round % 4)
            {
                case 0: // flip random bits
                    for (int i = 0; i < 1 + round; i++)
                        damaged[random.Next(scanStart, damaged.Length - 2)] ^= (byte)(1 << random.Next(8));
                    break;
                case 1: // truncate
                    damaged = damaged[..random.Next(scanStart + 1, damaged.Length)];
                    break;
                case 2: // delete a chunk (the classic "shifted image")
                {
                    int at = random.Next(scanStart, damaged.Length - 100);
                    damaged = [.. damaged[..at], .. damaged[(at + random.Next(1, 100))..]];
                    break;
                }
                case 3: // overwrite a chunk with zeros
                {
                    int at = random.Next(scanStart, damaged.Length - 600);
                    Array.Clear(damaged, at, 512);
                    break;
                }
            }

            var jpeg = DecodedJpeg.Decode(damaged);
            jpeg.RenderBgra();
            Assert.NotEqual(0, jpeg.Scan.CountWithStatus(McuStatus.Ok) + jpeg.Scan.CountWithStatus(McuStatus.Corrupt));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Intact_file_decodes_cleanly(bool withRestartMarkers)
    {
        var data = TestFiles.Read(withRestartMarkers ? TestFiles.PhotoWithRestartMarkers : TestFiles.Photo);

        var doc = JpegDocument.Decode(data);
        Assert.True(doc.DecodedCleanly);
        Assert.Equal(0, doc.ImpossibleBlockCount);
        Assert.True(doc.LooksReEncoded);
    }

    [Fact]
    public void Clean_decode_with_a_dc_step_is_not_taken_for_re_encoded()
    {
        // A bit flip in a DC difference decodes without an error, but shifts every block after it of that component.
        // Simulated on the coefficients: take the luminance 300 levels down from MCU 100 on and write the file again.
        var data = TestFiles.Read(TestFiles.Photo);
        var file = JpegFile.Parse(data);
        var scan = ScanDecoder.Decode(file);
        float q = file.GetQuantizationTable(file.Frame.Components[0].QuantTableId)!.Values[0];
        short step = (short)Math.Ceiling(-300 * 8 / q);
        for (int m = 100; m < file.Frame.McuCount; m++)
            for (int b = 0; b < scan.Layout.BlocksPerMcu; b++)
                if (scan.Layout.Blocks[b].ComponentIndex == 0)
                    scan.GetBlock(m, b)[0] += step;

        var stepped = JpegWriter.Write(file, ScanEncoder.Encode(file, scan.Layout, scan.Coefficients));
        var doc = JpegDocument.Decode(stepped);

        Assert.True(doc.DecodedCleanly);
        Assert.True(doc.ImpossibleBlockCount > 1000);
        Assert.False(doc.LooksReEncoded);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void Truncated_file_is_recognised(bool withRestartMarkers)
    {
        var data = TestFiles.Read(withRestartMarkers ? TestFiles.PhotoWithRestartMarkers : TestFiles.Photo);
        int cut = JpegFile.Parse(data).ScanDataOffset + (data.Length - JpegFile.Parse(data).ScanDataOffset) / 2;

        var doc = JpegDocument.Decode(data[..cut]);

        Assert.False(doc.DecodedCleanly);
        Assert.False(doc.LooksReEncoded);
        Assert.True(doc.LooksTruncated);
        Assert.InRange(doc.TruncatedAfter!.Value, doc.Frame.McuCount / 4, doc.Frame.McuCount - 1);
        Assert.Equal(doc.Scan.CountWithStatus(McuStatus.Ok), doc.TruncatedAfter);
    }

    [Fact]
    public void Truncated_file_after_foreign_data_is_recognised()
    {
        // e4b5643e: 5 MB of another file's data before the picture, and the picture's end is missing.
        var data = TestFiles.Read(TestFiles.Photo);
        int cut = JpegFile.Parse(data).ScanDataOffset + (data.Length - JpegFile.Parse(data).ScanDataOffset) / 2;
        byte[] file = [.. new byte[8192], .. data[..cut]];

        var doc = JpegDocument.Decode(file);

        Assert.NotEmpty(doc.File.Warnings); // the picture starts at offset 8192
        Assert.True(doc.LooksTruncated);
    }

    [Fact]
    public void Truncated_file_followed_by_foreign_data_is_recognised()
    {
        // 51a4f487: the picture data stops at a cluster boundary and 15 clusters of another file's data follow.
        var data = TestFiles.Read(TestFiles.Photo);
        int cut = JpegFile.Parse(data).ScanDataOffset + (data.Length - JpegFile.Parse(data).ScanDataOffset) / 2;
        cut -= cut % 4096;
        var random = new Random(7);
        var foreign = new byte[4 * 4096];
        random.NextBytes(foreign);
        for (int i = 0; i + 1 < foreign.Length; i++)
            if (foreign[i] == 0xFF && foreign[i + 1] == Markers.EOI)
                foreign[i + 1] = 0x9D; // an EOI in it would end the scan early, which is another case
        byte[] file = [.. data[..cut], .. foreign];

        var doc = JpegDocument.Decode(file);

        Assert.NotEmpty(doc.File.ScanWarnings); // the foreign data is reported as lost data
        Assert.True(doc.LooksTruncated);
        Assert.NotEmpty(doc.TruncationJunk);
    }

    [Fact]
    public void Truncated_file_followed_by_zeros_is_recognised()
    {
        var data = TestFiles.Read(TestFiles.Photo);
        int cut = JpegFile.Parse(data).ScanDataOffset + (data.Length - JpegFile.Parse(data).ScanDataOffset) / 2;
        byte[] file = [.. data[..cut], .. new byte[3000]];

        var doc = JpegDocument.Decode(file);

        Assert.True(doc.LooksTruncated);
        Assert.Single(doc.TruncationJunk);
    }

    [Fact]
    public void Lost_data_in_the_middle_is_not_a_truncation()
    {
        var data = TestFiles.Read(TestFiles.Photo);
        int at = JpegFile.Parse(data).ScanDataOffset + 100_000;
        int cut = at + 100_000;
        byte[] file = [.. data[..at], .. new byte[4096], .. data[at..cut]];

        var doc = JpegDocument.Decode(file);

        Assert.Null(doc.TruncatedAfter);
        Assert.Empty(doc.TruncationJunk);
    }

    [Fact]
    public void Intact_file_is_not_truncated()
    {
        var doc = JpegDocument.Decode(TestFiles.Read(TestFiles.Photo));

        Assert.Null(doc.TruncatedAfter);
        Assert.False(doc.LooksTruncated);
    }

    [Fact]
    public void Damaged_and_truncated_file_is_not_taken_for_only_truncated()
    {
        var data = TestFiles.Read(TestFiles.Photo);
        int at = JpegFile.Parse(data).ScanDataOffset + 100_000;
        byte[] damaged = [.. data[..at], .. new byte[512].Select((_, i) => (byte)(i * 37 + 11)), .. data[at..]];
        int cut = at + (damaged.Length - at) / 2;

        var doc = JpegDocument.Decode(damaged[..cut]);

        Assert.Null(doc.TruncatedAfter);
        Assert.False(doc.LooksTruncated);
    }

    [Fact]
    public void Damaged_file_does_not_decode_cleanly()
    {
        var data = TestFiles.Read(TestFiles.Photo);
        int at = JpegFile.Parse(data).ScanDataOffset + 100_000;
        byte[] damaged = [.. data[..at], .. new byte[512].Select((_, i) => (byte)(i * 37 + 11)), .. data[at..]];

        Assert.False(JpegDocument.Decode(damaged).DecodedCleanly);
    }

    [Fact]
    public void Garbage_before_a_marker_is_skipped_with_a_warning()
    {
        var data = TestFiles.Read(TestFiles.Photo);
        // Insert three junk bytes right after SOI.
        byte[] damaged = [.. data[..2], 0x12, 0x34, 0x56, .. data[2..]];

        var jpeg = DecodedJpeg.Decode(damaged);

        Assert.Single(jpeg.File.Warnings);
        Assert.Empty(jpeg.Scan.Issues);
    }

    [Fact]
    public void Decoding_continues_through_garbage_like_the_original_tool()
    {
        // 512 bytes of foreign data in the middle of the scan. The first version of this decoder stopped at the
        // first error and left ~10,000 of 15,000 MCUs missing; it must keep going like the C++ tool did.
        var data = TestFiles.Read(TestFiles.Photo);
        int at = JpegFile.Parse(data).ScanDataOffset + 100_000;
        for (int i = 0; i < 512; i++)
            data[at + i] = (byte)((i * 37 + 11) & 0xFF);

        var jpeg = DecodedJpeg.Decode(data);

        Assert.Equal(0, jpeg.Scan.CountWithStatus(McuStatus.Missing));
    }

    [Fact]
    public void Stray_marker_inside_the_scan_does_not_cut_the_picture_off()
    {
        var data = TestFiles.Read(TestFiles.Photo);
        int at = JpegFile.Parse(data).ScanDataOffset + 100_000;
        data[at] = 0xFF;
        data[at + 1] = 0x5C; // not a marker that can appear here

        var jpeg = DecodedJpeg.Decode(data);

        Assert.Equal(Markers.EOI, jpeg.File.Entropy.EndMarker);
        Assert.Contains(jpeg.File.Warnings, w => w.Contains("Damaged data"));
        Assert.Equal(0, jpeg.Scan.CountWithStatus(McuStatus.Missing));
    }

    [Fact]
    public void Restart_markers_confine_damage_to_one_interval()
    {
        var data = TestFiles.Read(TestFiles.PhotoWithRestartMarkers);
        var file = JpegFile.Parse(data);
        Assert.Equal(100, file.RestartInterval);
        int at = file.ScanDataOffset + 150_000;
        byte[] damaged = [.. data[..at], .. data[(at + 300)..]]; // lose 300 bytes inside one interval

        var jpeg = DecodedJpeg.Decode(damaged);

        Assert.InRange(jpeg.Scan.CountWithStatus(McuStatus.Missing), 1, 100);
        Assert.Equal(McuStatus.Ok, jpeg.Scan.Mcus[^1].Status);
    }

    private static int FindMarker(byte[] data, byte marker, int from) =>
        from + data.AsSpan(from).IndexOf(new byte[] { 0xFF, marker });

    [Fact]
    public void Restart_marker_with_a_damaged_number_is_still_used()
    {
        var data = TestFiles.Read(TestFiles.PhotoWithRestartMarkers);
        int at = FindMarker(data, 0xD3, JpegFile.Parse(data).ScanDataOffset + 100_000);
        data[at + 1] = 0xD7; // RST3 -> RST7 (a single flipped bit)

        var jpeg = DecodedJpeg.Decode(data);

        // Before the fix this jumped 4 intervals at every following marker: 800 MCUs missing, 47 rows shifted.
        Assert.Equal(0, jpeg.Scan.CountWithStatus(McuStatus.Missing));
        Assert.Contains(jpeg.Scan.Issues, i => i.Message.Contains("damaged number"));
    }

    [Fact]
    public void Interval_whose_restart_marker_was_destroyed_is_still_decoded()
    {
        var data = TestFiles.Read(TestFiles.PhotoWithRestartMarkers);
        int at = FindMarker(data, 0xD5, JpegFile.Parse(data).ScanDataOffset + 100_000);
        data[at] = 0x12;
        data[at + 1] = 0x34;

        var jpeg = DecodedJpeg.Decode(data);

        Assert.Equal(0, jpeg.Scan.CountWithStatus(McuStatus.Missing));
        Assert.Contains(jpeg.Scan.Issues, i => i.Message.Contains("missing before file offset"));
    }

    [Fact]
    public void Fake_restart_marker_in_the_data_is_ignored()
    {
        var data = TestFiles.Read(TestFiles.PhotoWithRestartMarkers);
        int at = JpegFile.Parse(data).ScanDataOffset + 150_000;
        data[at] = 0xFF;
        data[at + 1] = 0xD2;

        var jpeg = DecodedJpeg.Decode(data);

        Assert.Equal(0, jpeg.Scan.CountWithStatus(McuStatus.Missing));
        Assert.Contains(jpeg.Scan.Issues, i => i.Message.StartsWith("Ignored restart marker"));
    }

    [Fact]
    public void Fake_end_of_image_in_the_data_does_not_cut_the_picture_off()
    {
        var data = TestFiles.Read(TestFiles.Photo);
        int at = JpegFile.Parse(data).ScanDataOffset + 100_000;
        data[at] = 0xFF;
        data[at + 1] = Markers.EOI;

        var jpeg = DecodedJpeg.Decode(data);

        // Before the fix two thirds of the picture (10,094 MCUs) were missing.
        Assert.Equal(0, jpeg.Scan.CountWithStatus(McuStatus.Missing));
        Assert.Contains(jpeg.File.Warnings, w => w.Contains("Damaged data"));
        Assert.Equal(data.Length - 2, jpeg.File.Entropy.SourceEnd); // ended at the real EOI
    }

    [Fact]
    public void Padding_after_the_real_end_of_image_is_left_alone()
    {
        byte[] data = [.. TestFiles.Read(TestFiles.Photo), .. new byte[4096]];

        var jpeg = DecodedJpeg.Decode(data);

        Assert.Empty(jpeg.Scan.Issues);
        Assert.Equal(data, jpeg.Save());
    }

    [Fact]
    public void Non_jpeg_input_is_rejected()
    {
        Assert.Throws<JpegFormatException>(() => JpegFile.Parse([0x89, 0x50, 0x4E, 0x47, 0, 0, 0, 0]));
    }
}
