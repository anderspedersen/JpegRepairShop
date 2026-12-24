namespace JpegRepair.Core.Tests;

public class ThumbnailTests
{
    // photo.JPG: 100 × 150 MCUs of 16 × 8, previews of 640 × 480 and 160 × 120; MCU 4037 is row 40, column 37.
    private const int Place = 4037;

    private static JpegDocument LoadPhoto() => JpegDocument.Decode(TestFiles.Read(TestFiles.Photo));

    /// <summary>DC steps of component 0 that make <paramref name="levels"/> levels.</summary>
    private static int Steps(JpegDocument doc, float levels)
    {
        int q = doc.File.GetQuantizationTable(doc.Frame.Components[0].QuantTableId)!.Values[0];
        return Math.Max(1, (int)Math.Ceiling(levels * 8 / q));
    }

    [Fact]
    public void The_largest_preview_registers_without_letterbox()
    {
        var preview = LoadPhoto().FindThumbnail();

        Assert.NotNull(preview);
        Assert.Equal(640, preview.Width);
        Assert.Equal(480, preview.Height);
        Assert.True(preview.Correlation > 0.95f, $"correlation {preview.Correlation}");
        Assert.InRange(preview.Scale, 0.39, 0.41);
        Assert.InRange(preview.OffsetX, -1.0, 1.0);
        Assert.InRange(preview.OffsetY, -1.0, 1.0);
    }

    [Fact]
    public void Previews_before_a_damaged_start_of_the_file_are_found()
    {
        // The SOI and the start of the EXIF block are gone, so the header is found by searching for markers and the
        // previews no longer lie inside a readable APP segment.
        var bytes = TestFiles.Read(TestFiles.Photo);
        Array.Clear(bytes, 0, 64);
        var doc = JpegDocument.Decode(bytes);

        var preview = doc.FindThumbnail();

        Assert.NotNull(preview);
        Assert.Equal(640, preview.Width);
    }

    [Fact]
    public void A_damaged_preview_is_not_used()
    {
        // Bits flipped all over the 640 × 480 preview's image data (it lies from about 2900 to 41500): the 160 × 120
        // one is used instead.
        var bytes = TestFiles.Read(TestFiles.Photo);
        for (int i = 10000; i < 30000; i += 40)
        {
            if (bytes[i] is not (0xFF or 0xEF or 0x00) && bytes[i - 1] != 0xFF)
                bytes[i] ^= 0x10;
        }

        var preview = JpegDocument.Decode(bytes).FindThumbnail();

        Assert.NotNull(preview);
        Assert.Equal(160, preview.Width);
    }

    [Fact]
    public void Intact_photo_keeps_its_colours()
    {
        var doc = LoadPhoto();

        Assert.Equal((0, 0), doc.ApplyThumbnailColours(doc.FindThumbnail()!));
        Assert.False(doc.CanUndo);
    }

    [Fact]
    public void A_shifted_run_after_blanks_gets_the_preview_colours()
    {
        var doc = LoadPhoto();
        var preview = doc.FindThumbnail()!;
        doc.Remove(Place, 3);
        doc.InsertBlank(Place, 3);
        doc.AdjustDc(Place + 3, [Steps(doc, 30), 0, 0]);

        Assert.Equal((1, 0), doc.ApplyThumbnailColours(preview));
        int tolerance = Steps(doc, 2);
        Assert.Equal(0, doc.GetDcChange(Place - 200, 0));
        Assert.InRange(doc.GetDcChange(Place + 200, 0), -tolerance, tolerance);
        Assert.InRange(doc.GetDcChange(Place + 5000, 0), -tolerance, tolerance);
    }

    [Fact]
    public void A_colour_step_inside_a_run_is_left_alone()
    {
        var doc = LoadPhoto();
        var preview = doc.FindThumbnail()!;
        int steps = Steps(doc, 30);
        doc.AdjustDc(Place, [steps, 0, 0]);

        Assert.Equal((0, 1), doc.ApplyThumbnailColours(preview));
        Assert.Equal(steps, doc.GetDcChange(Place + 200, 0));
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void Lost_mcus_get_blanks_with_and_without_the_preview(bool useThumbnail)
    {
        var doc = LoadPhoto();
        doc.Remove(Place, 3);

        var plan = doc.PlanDpFix(useThumbnail: useThumbnail);

        Assert.Equal(useThumbnail, plan.Thumbnail != null);
        Assert.Equal(new DpStep(Place, 3), Assert.Single(plan.Edits));
    }

    [Fact]
    public void An_intact_photo_with_a_preview_needs_no_edits()
    {
        var plan = LoadPhoto().PlanDpFix(useThumbnail: true);

        Assert.NotNull(plan.Thumbnail);
        Assert.Empty(plan.Edits);
    }

    /// <summary>
    /// photo.JPG with its larger preview moved behind the picture, as phones do. With the label of an HDR gain map it
    /// must be passed over for the small one.
    /// </summary>
    [Theory]
    [InlineData(false, 640)]
    [InlineData(true, 160)]
    public void Picture_labelled_as_a_gain_map_is_not_used(bool labelled, int width)
    {
        byte[] photo = TestFiles.Read(TestFiles.Photo);
        int at = (int)JpegDocument.Decode(photo).FindThumbnail()!.SourceOffset;
        int length = photo.AsSpan(at).IndexOf(new byte[] { 0xFF, 0xD9 }) + 2;
        byte[] preview = photo[at..(at + length)];
        photo[at] = photo[at + 1] = 0;
        byte[] label = "http://ns.adobe.com/xap/1.0/\0<x hdrgm:Version=\"1.0\"/>"u8.ToArray();
        byte[] segment = labelled ? [0xFF, 0xE1, 0, (byte)(label.Length + 2), .. label] : [];

        var doc = JpegDocument.Decode([.. photo, 0xFF, 0xD8, .. segment, .. preview[2..]]);

        Assert.Equal(width, doc.FindThumbnail()?.Width);
    }
}
