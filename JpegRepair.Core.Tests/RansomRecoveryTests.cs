using System.Text;

namespace JpegRepair.Core.Tests;

public class RansomRecoveryTests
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

        var result = RansomRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!);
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

        var recovered = DecodedJpeg.Decode(RansomRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!).Jpeg);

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

        var result = RansomRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!, original, "photo.JPG");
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

        Assert.ThrowsAny<JpegFormatException>(() => RansomRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!));
    }

    [Fact]
    public void Small_file_that_is_encrypted_completely_is_an_error()
    {
        byte[] data = [0xFF, Markers.SOI, .. new byte[50_000], .. Encoding.ASCII.GetBytes("{36A698B9-D67C-4E07-BE82-0EC5B14B4DF5}")];

        Assert.ThrowsAny<JpegFormatException>(() => RansomRecovery.Recover(data, RansomwareDetector.DetectStopDjvu(data)!));
    }
}
