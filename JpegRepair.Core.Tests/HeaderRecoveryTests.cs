using System.Text;

namespace JpegRepair.Core.Tests;

public class HeaderRecoveryTests
{
    /// <summary>photo.JPG as STOP/Djvu leaves it: the first 150 KiB scrambled (all but the first 4 bytes) and a trailer appended.</summary>
    private static byte[] EncryptedPhoto(out byte[] original)
    {
        original = TestFiles.Read(TestFiles.Photo);
        var data = original.ToArray();
        var random = new Random(1);
        for (int i = 4; i < RansomwareDetector.StopDjvuEncryptedLength; i++)
            data[i] = (byte)random.Next(256);

        var trailer = new byte[296];
        random.NextBytes(trailer);
        return [.. data, .. trailer, .. Encoding.ASCII.GetBytes("{36A698B9-D67C-4E07-BE82-0EC5B14B4DF5}")];
    }

    private static bool SameAc(ReadOnlySpan<short> a, ReadOnlySpan<short> b)
    {
        for (int i = 0; i < a.Length; i++)
        {
            if (i % 64 != 0 && a[i] != b[i])
                return false;
        }

        return true;
    }

    [Fact]
    public void Stop_djvu_trailer_is_detected()
    {
        var data = EncryptedPhoto(out var original);

        var info = RansomwareDetector.DetectStopDjvu(data);

        Assert.NotNull(info);
        Assert.Equal(0x25800, info.EncryptedLength);
        Assert.Equal(original.Length, info.OriginalEnd);
        Assert.Null(RansomwareDetector.DetectStopDjvu(original));
    }

    [Fact]
    public void Readable_part_is_recovered_with_standard_tables()
    {
        var data = EncryptedPhoto(out var original);
        var expected = DecodedJpeg.Decode(original);

        var result = HeaderRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!);
        var recovered = DecodedJpeg.Decode(result.Jpeg);

        Assert.Equal(1600, recovered.Width);   // found from the image data
        Assert.Equal(1200, recovered.Height);  // 4:3, close to the estimate from the encrypted size
        Assert.Empty(recovered.Scan.Issues);
        Assert.Contains(result.Notes, n => n.Contains("STOP/Djvu"));
        Assert.Contains(result.Notes, n => n.Contains("4:2:2"));

        // Everything after the first recovered MCU is the original picture, apart from a constant DC shift per channel.
        int count = expected.File.Frame.McuCount;
        for (int m = count - 10_000; m < count; m += 997)
            Assert.True(SameAc(expected.Scan.GetMcuCoefficients(m), recovered.Scan.GetMcuCoefficients(m)), $"MCU {m}");
    }

    [Fact]
    public void Colour_offset_is_found_from_the_valid_colour_range()
    {
        var data = EncryptedPhoto(out var original);
        var expected = DecodedJpeg.Decode(original);

        var recovered = DecodedJpeg.Decode(HeaderRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!).Jpeg);

        // The recovered coefficients equal the original ones apart from one DC offset per channel; turned into levels
        // with the recovered tables, that offset is the colour error. Centring each channel's range at 128 would be
        // off by about 25 levels in Y and Cb for this picture.
        var layout = recovered.Scan.Layout;
        int count = recovered.File.Frame.McuCount;
        for (int component = 0; component < 3; component++)
        {
            double difference = 0;
            int n = 0;
            for (int m = count - 10_000; m < count; m++)
            {
                for (int b = 0; b < layout.BlocksPerMcu; b++)
                {
                    if (layout.Blocks[b].ComponentIndex == component)
                    {
                        difference += recovered.Scan.GetBlock(m, b)[0] - expected.Scan.GetBlock(m, b)[0];
                        n++;
                    }
                }
            }

            int step = recovered.File.GetQuantizationTable(recovered.File.Frame.Components[component].QuantTableId)!.Values[0];
            Assert.InRange(difference / n * step / 8, -10, 10);
        }
    }

    [Fact]
    public void Reference_photo_gives_its_tables_and_size()
    {
        var data = EncryptedPhoto(out var original);
        var expected = DecodedJpeg.Decode(original);

        var result = HeaderRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!, original, "photo.JPG");
        var recovered = DecodedJpeg.Decode(result.Jpeg);

        Assert.Equal(1600, recovered.Width);
        Assert.Equal(1200, recovered.Height);
        Assert.Equal(expected.File.GetQuantizationTable(0)!.Values, recovered.File.GetQuantizationTable(0)!.Values);
        Assert.Contains(result.Notes, n => n.Contains("photo.JPG"));
        int last = expected.File.Frame.McuCount - 1;
        Assert.True(SameAc(expected.Scan.GetMcuCoefficients(last), recovered.Scan.GetMcuCoefficients(last)));
    }

    [Fact]
    public void Data_that_no_standard_layout_decodes_is_an_error()
    {
        var random = new Random(2);
        var data = new byte[400_000];
        random.NextBytes(data);
        data[0] = 0xFF;
        data[1] = Markers.SOI;
        data = [.. data, .. Encoding.ASCII.GetBytes("{36A698B9-D67C-4E07-BE82-0EC5B14B4DF5}")];

        Assert.ThrowsAny<JpegFormatException>(() => HeaderRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!));
    }

    [Fact]
    public void Small_file_that_is_encrypted_completely_is_an_error()
    {
        byte[] data = [0xFF, Markers.SOI, .. new byte[50_000], .. Encoding.ASCII.GetBytes("{36A698B9-D67C-4E07-BE82-0EC5B14B4DF5}")];

        Assert.ThrowsAny<JpegFormatException>(() => HeaderRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!));
    }

    // ---- Damaged headers (not ransomware) -------------------------------------------------------------------------

    /// <summary>photo.JPG with the bytes of the given header segments zeroed.</summary>
    private static byte[] WithoutSegments(string name, params byte[] markers)
    {
        var data = TestFiles.Read(name);
        foreach (var segment in JpegFile.Parse(data).Segments.Where(s => markers.Contains(s.Marker)))
            Array.Clear(data, segment.Offset, 2 + segment.Length);
        return data;
    }

    private static RecoveryResult RecoverDamaged(byte[] data, RecoveryKind expectedKind)
    {
        Assert.ThrowsAny<JpegFormatException>(() => DecodedJpeg.Decode(data)); // what loading the file does
        var plan = HeaderRecovery.Analyze(data);
        Assert.NotNull(plan);
        Assert.Equal(expectedKind, plan.Kind);
        return HeaderRecovery.Recover(data, plan);
    }

    private static void AssertSameCoefficients(DecodedJpeg expected, DecodedJpeg actual)
    {
        int count = expected.File.Frame.McuCount * expected.Scan.Layout.CoefficientsPerMcu;
        Assert.True(expected.Scan.Coefficients.AsSpan(0, count).SequenceEqual(actual.Scan.Coefficients.AsSpan(0, count)));
    }

    [Fact]
    public void Missing_huffman_tables_are_taken_to_be_the_standard_ones()
    {
        var original = TestFiles.Read(TestFiles.Photo);
        var data = WithoutSegments(TestFiles.Photo, Markers.DHT);

        var result = RecoverDamaged(data, RecoveryKind.ScanHeaderFound);
        var recovered = DecodedJpeg.Decode(result.Jpeg);

        // Everything else survived: the frame, the quantization tables and the image data are the original ones.
        var expected = DecodedJpeg.Decode(original);
        Assert.Equal(1600, recovered.Width);
        Assert.Equal(1200, recovered.Height);
        Assert.Empty(recovered.Scan.Issues);
        Assert.Equal(expected.File.GetQuantizationTable(0)!.Values, recovered.File.GetQuantizationTable(0)!.Values);
        AssertSameCoefficients(expected, recovered);
        Assert.Contains(result.Notes, n => n.Contains("surviving quantization tables"));
    }

    [Fact]
    public void Missing_frame_header_and_quantization_tables_are_found_from_the_image_data()
    {
        var original = TestFiles.Read(TestFiles.Photo);
        var data = WithoutSegments(TestFiles.Photo, Markers.SOF0, Markers.DQT);

        var result = RecoverDamaged(data, RecoveryKind.ScanHeaderFound);
        var recovered = DecodedJpeg.Decode(result.Jpeg);

        Assert.Equal(1600, recovered.Width);   // from how the MCU rows join
        Assert.Equal(1200, recovered.Height);  // from the amount of image data
        Assert.Equal(2, recovered.File.Frame.Components[0].H);
        Assert.Equal(1, recovered.File.Frame.Components[0].V); // 4:2:2, not 4:4:0
        Assert.Empty(recovered.Scan.Issues);
        AssertSameCoefficients(DecodedJpeg.Decode(original), recovered); // decoded from the true start: DC values exact
        Assert.Contains(result.Notes, n => n.Contains("guessed"));
    }

    [Fact]
    public void Lost_restart_interval_is_found_from_the_restart_markers()
    {
        var original = TestFiles.Read(TestFiles.PhotoWithRestartMarkers);
        var data = WithoutSegments(TestFiles.PhotoWithRestartMarkers, Markers.DRI, Markers.DHT);

        var recovered = DecodedJpeg.Decode(RecoverDamaged(data, RecoveryKind.ScanHeaderFound).Jpeg);

        Assert.Equal(100, recovered.File.RestartInterval);
        Assert.Empty(recovered.Scan.Issues);
        AssertSameCoefficients(DecodedJpeg.Decode(original), recovered);
    }

    [Fact]
    public void Whole_header_zeroed_the_start_of_the_image_data_is_searched_for()
    {
        var original = TestFiles.Read(TestFiles.Photo);
        var data = original.ToArray();
        int start = JpegFile.Parse(original).ScanDataOffset;
        Array.Clear(data, 0, start);

        var plan = HeaderRecovery.Analyze(data);
        Assert.NotNull(plan);
        Assert.Equal(RecoveryKind.StartSearched, plan.Kind);
        Assert.Equal(start, plan.DataStart);

        var result = HeaderRecovery.Recover(data, plan);
        var recovered = DecodedJpeg.Decode(result.Jpeg);
        var expected = DecodedJpeg.Decode(original);
        Assert.Equal(1600, recovered.Width);
        Assert.Equal(1200, recovered.Height);
        Assert.Empty(recovered.Scan.Issues);

        // The image data is the original's, apart from one DC offset per channel (the start values are unknown).
        int count = expected.File.Frame.McuCount;
        for (int m = 1; m < count; m += 499)
            Assert.True(SameAc(expected.Scan.GetMcuCoefficients(m), recovered.Scan.GetMcuCoefficients(m)), $"MCU {m}");
        int per = expected.Scan.Layout.BlocksPerMcu;
        for (int b = 0; b < per; b++)
        {
            int offset = recovered.Scan.GetBlock(1, b)[0] - expected.Scan.GetBlock(1, b)[0];
            Assert.Equal(offset, recovered.Scan.GetBlock(count - 1, b)[0] - expected.Scan.GetBlock(count - 1, b)[0]);
        }
    }

    [Fact]
    public void Header_overwritten_with_other_data_the_image_data_is_still_found()
    {
        var original = TestFiles.Read(TestFiles.Photo);
        var data = original.ToArray();
        int start = JpegFile.Parse(original).ScanDataOffset;
        var random = new Random(3);
        for (int i = 0; i < start; i++)
            data[i] = (byte)random.Next(256);

        var plan = HeaderRecovery.Analyze(data);
        Assert.NotNull(plan);
        Assert.Equal(RecoveryKind.StartSearched, plan.Kind);
        Assert.InRange(plan.DataStart, start - 1024, start);

        var recovered = DecodedJpeg.Decode(HeaderRecovery.Recover(data, plan).Jpeg);
        var expected = DecodedJpeg.Decode(original);
        Assert.Equal(1600, recovered.Width);
        Assert.Equal(1200, recovered.Height);
        int count = expected.File.Frame.McuCount;
        for (int m = 10; m < count; m += 499)
            Assert.True(SameAc(expected.Scan.GetMcuCoefficients(m), recovered.Scan.GetMcuCoefficients(m)), $"MCU {m}");
    }

    [Fact]
    public void Damaged_image_data_after_a_lost_header_is_kept_for_the_repair_tools()
    {
        var original = TestFiles.Read(TestFiles.Photo);
        var data = original.ToArray();
        int start = JpegFile.Parse(original).ScanDataOffset;
        Array.Clear(data, 0, start);
        data[200_000] = 0xFF; // a stray marker in the image data
        data[200_001] = 0x5A;

        var plan = HeaderRecovery.Analyze(data);
        Assert.NotNull(plan);
        Assert.Equal(start, plan.DataStart); // the stray marker is damage inside the data, not its start

        var result = HeaderRecovery.Recover(data, plan);
        var recovered = DecodedJpeg.Decode(result.Jpeg);
        Assert.Equal(1600, recovered.Width);
        Assert.Contains(result.Notes, n => n.Contains("damaged"));
        Assert.True(recovered.Scan.CountWithStatus(McuStatus.Ok) > 0.9 * recovered.File.Frame.McuCount);
    }

    [Fact]
    public void Stop_djvu_with_restart_markers_gives_exact_colours()
    {
        var original = TestFiles.Read(TestFiles.PhotoWithRestartMarkers);
        var data = original.ToArray();
        var random = new Random(1);
        for (int i = 4; i < RansomwareDetector.StopDjvuEncryptedLength; i++)
            data[i] = (byte)random.Next(256);
        data = [.. data, .. Encoding.ASCII.GetBytes("{36A698B9-D67C-4E07-BE82-0EC5B14B4DF5}")];

        var plan = HeaderRecovery.Analyze(data)!;
        var recovered = DecodedJpeg.Decode(HeaderRecovery.Recover(data, plan).Jpeg);
        var expected = DecodedJpeg.Decode(original);

        Assert.Equal(RecoveryKind.StopDjvu, plan.Kind);
        Assert.Equal(1200, recovered.Height);
        int count = expected.File.Frame.McuCount;
        for (int m = count - 5000; m < count; m += 97)
            Assert.True(expected.Scan.GetMcuCoefficients(m).SequenceEqual(recovered.Scan.GetMcuCoefficients(m)), $"MCU {m}");
    }

    [Fact]
    public void Reference_photo_whose_image_data_starts_at_the_same_position_gives_the_exact_picture()
    {
        var original = TestFiles.Read(TestFiles.Photo);
        var data = original.ToArray();
        int start = JpegFile.Parse(original).ScanDataOffset;
        Array.Clear(data, 0, start);
        var plan = HeaderRecovery.Analyze(data)!;
        Assert.Equal(RecoveryKind.StartSearched, plan.Kind);

        var result = HeaderRecovery.Recover(data, plan, original, "photo.JPG");
        var recovered = DecodedJpeg.Decode(result.Jpeg);

        // Taken as the true start: the DC values (colours) are exact, not estimated.
        Assert.Contains(result.Notes, n => n.Contains("same position"));
        AssertSameCoefficients(DecodedJpeg.Decode(original), recovered);
    }

    [Fact]
    public void Truncated_file_without_header_or_end_marker_is_recovered()
    {
        var original = TestFiles.Read(TestFiles.Photo);
        int start = JpegFile.Parse(original).ScanDataOffset;
        var data = original[..400_000];
        Array.Clear(data, 0, start);

        var plan = HeaderRecovery.Analyze(data);
        Assert.NotNull(plan);
        Assert.Equal(start, plan.DataStart);

        var recovered = DecodedJpeg.Decode(HeaderRecovery.Recover(data, plan).Jpeg);
        Assert.Equal(1600, recovered.Width);
    }

    [Fact]
    public void Random_data_has_nothing_to_recover()
    {
        var data = new byte[300_000];
        new Random(4).NextBytes(data);

        Assert.Null(HeaderRecovery.Analyze(data));
    }
}
