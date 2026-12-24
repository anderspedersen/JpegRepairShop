namespace JpegRepair.Core.Tests;

public class GarbageModelTests
{
    [Fact]
    public void The_model_is_embedded()
    {
        Assert.NotNull(GarbageModel.Default);
    }

    [Fact]
    public void An_intact_photo_has_almost_no_garbage()
    {
        var doc = JpegDocument.Decode(TestFiles.Read(TestFiles.Photo));

        var p = GarbageModel.Default!.Predict(doc);

        Assert.Equal(doc.Count, p.Length);
        // photo.JPG: 150 of 15016 (1 %), mostly in its first rows
        Assert.True(p.Count(v => v >= 0.5f) < doc.Count / 50, $"{p.Count(v => v >= 0.5f)} of {doc.Count} flagged");
    }

    [Fact]
    public void Mcus_decoded_out_of_step_after_bit_flips_are_garbage()
    {
        // Bit flips over 40 KB of the scan: the decoder goes out of step and back several times. An MCU whose AC
        // coefficients occur nowhere in the intact picture is garbage; the rest is real (shifted, or with its
        // colour off: the DC is coded as a difference, so it is left out).
        var original = JpegDocument.Decode(TestFiles.Read(TestFiles.Photo));
        var real = new HashSet<string>();
        for (int i = 0; i < original.Count; i++)
            real.Add(Ac(original.GetCoefficients(i)));
        var bytes = TestFiles.Read(TestFiles.Photo);
        var random = new Random(5);
        for (int k = 0; k < 64; k++)
        {
            int i = 200704 + random.Next(40960);
            if (bytes[i] == 0xFF || bytes[i - 1] == 0xFF || bytes[i] == 0x7F || bytes[i] == 0xFE)
                continue;   // no new markers
            bytes[i] ^= (byte)(1 << random.Next(8));
        }
        var doc = JpegDocument.Decode(bytes);

        var p = GarbageModel.Default!.Predict(doc);

        double garbageSum = 0, realSum = 0;
        int garbage = 0, kept = 0;
        for (int i = 0; i < doc.Count; i++)
        {
            bool isReal = real.Contains(Ac(doc.GetCoefficients(i)));
            if (isReal) { realSum += p[i]; kept++; }
            else { garbageSum += p[i]; garbage++; }
        }
        // seed 5: 87 garbage MCUs, mean p 0.335; real 0.039
        Assert.True(garbage > 50, $"{garbage} garbage MCUs");
        Assert.True(garbageSum / garbage > 0.25, $"mean p of garbage {garbageSum / garbage:F3}");
        Assert.True(realSum / kept < 0.06, $"mean p of real MCUs {realSum / kept:F4}");
    }

    private static string Ac(ReadOnlySpan<short> coefficients)
    {
        var a = coefficients.ToArray();
        for (int b = 0; b < a.Length; b += 64)
            a[b] = 0;
        return Convert.ToBase64String(System.Runtime.InteropServices.MemoryMarshal.AsBytes(a.AsSpan()));
    }
}
