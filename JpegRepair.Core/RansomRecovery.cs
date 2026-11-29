namespace JpegRepair.Core;

/// <summary>A file encrypted by the STOP/Djvu ransomware.</summary>
/// <param name="EncryptedLength">Bytes at the start of the file that are encrypted (the rest is untouched).</param>
/// <param name="OriginalEnd">Where the original file ended, before the trailer the ransomware appended.</param>
public sealed record StopDjvuInfo(int EncryptedLength, int OriginalEnd);

public static class RansomwareDetector
{
    /// <summary>STOP/Djvu encrypts the first 150 KiB of a file and leaves the rest as it was.</summary>
    public const int StopDjvuEncryptedLength = 0x25800;

    // STOP/Djvu appends a trailer (encrypted key, victim id) that ends with this marker.
    private static readonly byte[] StopDjvuMarker = "{36A698B9-D67C-4E07-BE82-0EC5B14B4DF5}"u8.ToArray();

    public static StopDjvuInfo? DetectStopDjvu(byte[] data)
    {
        int from = Math.Max(0, data.Length - 4096);
        int at = data.AsSpan(from).LastIndexOf(StopDjvuMarker);
        if (at < 0)
            return null;

        int marker = from + at;
        int search = Math.Max(0, marker - 1024);
        int eoi = data.AsSpan(search, marker - search).LastIndexOf([(byte)0xFF, Markers.EOI]);
        int end = eoi >= 0 ? search + eoi + 2 : marker;
        return new StopDjvuInfo(Math.Min(StopDjvuEncryptedLength, data.Length), end);
    }
}

/// <param name="Jpeg">A complete JPEG: a rebuilt header and the readable image data; the lost top part is grey.</param>
/// <param name="Notes">What was found and guessed, for the user.</param>
public sealed record RansomRecoveryResult(byte[] Jpeg, IReadOnlyList<string> Notes);

/// <summary>
/// Recovers the readable part of a ransomware-encrypted JPEG. Only the start of the file is encrypted, so the
/// header is gone but most of the scan data is intact. The decoding layout (Huffman tables and sampling) is found
/// by decoding from every bit position after the encrypted part with each standard layout: only the right layout
/// at the right position decodes cleanly up to the EOI. The width comes from how well each MCU's DC values continue
/// the MCU one row above. The quantization tables are the standard ones, scaled so the picture has a natural contrast
/// (the scale of a picture's own tables can only be seen in its contrast). The DC predictors at the start are unknown,
/// which shifts each colour channel by a constant: the offsets are set where the fewest pixels fall outside the valid
/// RGB range, starting from each channel's range centred at 128.
/// A reference photo from the same camera can supply the exact tables and picture size instead.
/// </summary>
public static class RansomRecovery
{
    private const long SyncSearchBits = 8 * 4096;  // how far into the readable data the first whole MCU is looked for
    private const int SyncMcus = 300;              // a start position must decode this many MCUs to be followed further
    private const int MaxSyncCandidates = 8;

    /// <param name="progress">Receives the share of the work done, 0..1.</param>
    public static RansomRecoveryResult Recover(byte[] data, StopDjvuInfo info, byte[]? reference = null, string? referenceName = null,
                                               IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var notes = new List<string>
        {
            $"This file was encrypted by the STOP/Djvu ransomware: its first {info.EncryptedLength:N0} bytes (150 KiB) are encrypted " +
            "and can't be read without the attacker's key; the rest of the picture is intact. The original file is left as it is " +
            "(save the result under another name). If the infection used an offline key, Emsisoft's free STOP Djvu decryptor may restore the whole file.",
        };

        if (info.EncryptedLength >= data.Length)
            throw new JpegFormatException("The whole file is encrypted: there is no readable image data.");

        var entropy = EntropyData.Extract(data, info.EncryptedLength);
        if (entropy.Bytes.Length < 1024)
            throw new JpegFormatException("There is almost no image data after the encrypted part.");

        List<Candidate> candidates;
        JpegFile? refFile = null;
        if (reference != null)
        {
            refFile = JpegFile.Parse(reference);
            candidates = [Candidate.FromReference(refFile, referenceName ?? "the reference photo")];
        }
        else
        {
            candidates = Candidate.Standard();
        }

        // Most of the time goes into trying the layouts; the rest of the work is the last 15 %.
        const double searchShare = 0.85;
        Decoded? decoded = null;
        Candidate? used = null;
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            int index = i;
            decoded = TryDecode(entropy, candidate, done => progress?.Report(searchShare * (index + done) / candidates.Count), cancellationToken);
            if (decoded != null)
            {
                used = candidate;
                break;
            }
        }

        if (decoded == null || used == null)
        {
            throw new JpegFormatException(reference != null
                ? $"The image data can't be decoded with the tables of {referenceName ?? "the reference photo"}. Try a photo from the same camera or app."
                : "The image data can't be decoded with any of the standard layouts (standard Huffman tables with 4:2:0, 4:2:2, 4:4:4, 4:4:0 or greyscale). " +
                  "The picture probably used its own optimized tables (common for pictures saved by editors and messaging apps). " +
                  "Try a reference photo from the same camera or app.");
        }

        progress?.Report(searchShare);
        int n = decoded.McuCount;
        CentreColours(decoded, used);
        double spread = refFile != null ? 0 : LumaDcSpread(decoded, used);
        if (refFile == null && used.Components[0].H * used.Components[0].V == 2)
        {
            var standard = StandardTables.LuminanceQuant;
            used = ChooseLumaArrangement(decoded, used, ScaleTable(standard, RangeScale(standard, spread)));
        }

        var (width, height, _, sizeNote) = ChooseSize(decoded, used, refFile, entropy.Bytes.Length, info);
        var quant = used.ReferenceQuant ?? StandardQuantization(used, spread);
        FitColourOffsets(decoded, used, quant);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(0.95);
        byte[] header = BuildHeader(used, quant, width, height);
        var file = JpegFile.Parse([.. header, 0xFF, Markers.EOI]);
        var layout = new McuLayout(file.Frame, file.Scan);
        int total = file.Frame.McuCount;
        int per = layout.CoefficientsPerMcu;
        var coefficients = new short[(long)total * per];
        int kept = Math.Min(n, total);
        Array.Copy(decoded.Coefficients, (long)(n - kept) * per, coefficients, (long)(total - kept) * per, (long)kept * per);
        byte[] scan = ScanEncoder.Encode(file, layout, coefficients);

        notes.Add($"Decoded {n:N0} MCUs ({used.Description}) from file offset {entropy.ToSourceOffset((int)(decoded.StartBit / 8)):N0} up to the end of the picture.");
        notes.Add(sizeNote);
        if (refFile == null)
        {
            notes.Add("The quantization tables were guessed: the standard tables, scaled to a natural contrast. " +
                      "Brightness, contrast and fine texture may be a little off. " +
                      "For exact tables and picture size, use a reference photo from the same camera, taken with the same settings.");
        }
        else
        {
            notes.Add($"Tables and picture size taken from {referenceName ?? "the reference photo"}.");
        }

        notes.Add("The colour and brightness offsets were in the encrypted part; they were estimated from where the fewest pixels fall " +
                  "outside the valid colour range, starting from each channel's range centred at 128. " +
                  "Adjust them with the DC controls if needed.");

        foreach (var image in MarkerScan.Run(data).Images)
        {
            if (image.SoiOffset > entropy.SourceEnd && image.Frame != null && image.EndMarker == Markers.EOI)
                notes.Add($"The file also holds a complete {image.Width}x{image.Height} picture at offset {image.SoiOffset:N0} " +
                          "(probably a preview or copy of the same photo); it was not encrypted.");
        }

        progress?.Report(1);
        return new RansomRecoveryResult([.. header, .. scan, 0xFF, Markers.EOI], notes);
    }

    // ---- Decoding layouts ----------------------------------------------------------------------------------------

    private sealed record ComponentSpec(int Id, int H, int V, int QuantId, int DcId, int AcId);

    private sealed class Candidate
    {
        public required string Description { get; init; }
        public required ComponentSpec[] Components { get; init; }
        public required Dictionary<int, HuffmanTable> DcTables { get; init; }
        public required Dictionary<int, HuffmanTable> AcTables { get; init; }
        public Dictionary<int, ushort[]>? ReferenceQuant { get; init; }
        public int ReferenceWidth { get; init; }
        public int ReferenceHeight { get; init; }

        public int MaxH => Components.Max(c => c.H);
        public int MaxV => Components.Max(c => c.V);
        public int McuWidth => 8 * MaxH;
        public int McuHeight => 8 * MaxV;

        /// <summary>Component index of each block of an MCU, in bit-stream order.</summary>
        public int[] BlockComponents => Components.SelectMany((c, i) => Enumerable.Repeat(i, c.H * c.V)).ToArray();

        /// <summary>The same layout with the luma blocks of an MCU arranged <paramref name="h"/> x <paramref name="v"/>.</summary>
        public Candidate WithLumaSampling(int h, int v, string name) => new()
        {
            Description = $"standard Huffman tables, {name}",
            Components = [Components[0] with { H = h, V = v }, .. Components[1..]],
            DcTables = DcTables,
            AcTables = AcTables,
        };

        public static List<Candidate> Standard()
        {
            var dc = new Dictionary<int, HuffmanTable>
            {
                [0] = new(0, 0, StandardTables.DcLuminanceCounts, StandardTables.DcSymbols),
                [1] = new(0, 1, StandardTables.DcChrominanceCounts, StandardTables.DcSymbols),
            };
            var ac = new Dictionary<int, HuffmanTable>
            {
                [0] = new(1, 0, StandardTables.AcLuminanceCounts, StandardTables.AcLuminanceSymbols),
                [1] = new(1, 1, StandardTables.AcChrominanceCounts, StandardTables.AcChrominanceSymbols),
            };

            Candidate Colour(string name, int h, int v) => new()
            {
                Description = $"standard Huffman tables, {name}",
                Components = [new(1, h, v, 0, 0, 0), new(2, 1, 1, 1, 1, 1), new(3, 1, 1, 1, 1, 1)],
                DcTables = dc,
                AcTables = ac,
            };

            return
            [
                Colour("4:2:0", 2, 2),
                Colour("4:2:2", 2, 1),
                Colour("4:4:4", 1, 1),
                Colour("4:4:0", 1, 2),
                new()
                {
                    Description = "standard Huffman tables, greyscale",
                    Components = [new(1, 1, 1, 0, 0, 0)],
                    DcTables = dc,
                    AcTables = ac,
                },
            ];
        }

        public static Candidate FromReference(JpegFile file, string name)
        {
            var frame = file.Frame;
            var components = file.Scan.Components
                .Select(sc => new ComponentSpec(sc.Component.Id, sc.Component.H, sc.Component.V, sc.Component.QuantTableId, sc.DcTableId, sc.AcTableId))
                .ToArray();
            var dc = new Dictionary<int, HuffmanTable>();
            var ac = new Dictionary<int, HuffmanTable>();
            var quant = new Dictionary<int, ushort[]>();
            foreach (var c in components)
            {
                dc[c.DcId] = file.GetDcTable(c.DcId) ?? throw new JpegFormatException($"{name} has no DC Huffman table {c.DcId}.");
                ac[c.AcId] = file.GetAcTable(c.AcId) ?? throw new JpegFormatException($"{name} has no AC Huffman table {c.AcId}.");
                var q = file.GetQuantizationTable(c.QuantId) ?? throw new JpegFormatException($"{name} has no quantization table {c.QuantId}.");
                quant[c.QuantId] = q.Values.ToArray();
            }

            return new Candidate
            {
                Description = $"tables of {name}",
                Components = components,
                DcTables = dc,
                AcTables = ac,
                ReferenceQuant = quant,
                ReferenceWidth = frame.Width,
                ReferenceHeight = frame.Height,
            };
        }
    }

    // ---- Decoding --------------------------------------------------------------------------------------------------

    /// <param name="Coefficients">MCU-major, block, natural order; DC absolute (relative to the unknown start values).</param>
    private sealed record Decoded(short[] Coefficients, int McuCount, long StartBit);

    private sealed class BlockDecoder
    {
        private readonly HuffmanTable[] _dc;
        private readonly HuffmanTable[] _ac;
        private readonly int[] _component;

        public BlockDecoder(Candidate c)
        {
            _component = c.BlockComponents;
            _dc = _component.Select(i => c.DcTables[c.Components[i].DcId]).ToArray();
            _ac = _component.Select(i => c.AcTables[c.Components[i].AcId]).ToArray();
        }

        public int Blocks => _component.Length;

        /// <summary>Decodes one MCU; <paramref name="dest"/> may be empty when only the structure is checked.</summary>
        public bool DecodeMcu(BitReader reader, int[] predictors, Span<short> dest)
        {
            var natural = ZigZag.ToNatural;
            for (int b = 0; b < _component.Length; b++)
            {
                var block = dest.IsEmpty ? default : dest.Slice(b * 64, 64);
                int size = _dc[b].Decode(reader);
                if (size is < 0 or > 11)
                    return false;
                ref int predictor = ref predictors[_component[b]];
                predictor += Receive(reader, size);
                if (!dest.IsEmpty)
                {
                    block.Clear();
                    block[0] = (short)Math.Clamp(predictor, short.MinValue, short.MaxValue);
                }

                for (int k = 1; k < 64;)
                {
                    int rs = _ac[b].Decode(reader);
                    if (rs < 0)
                        return false;
                    int run = rs >> 4;
                    size = rs & 15;
                    if (size == 0)
                    {
                        if (run != 15)
                            break;
                        k += 16;
                        continue;
                    }

                    k += run;
                    if (k > 63 || size > 10)
                        return false;
                    int value = Receive(reader, size);
                    if (!dest.IsEmpty)
                        block[natural[k]] = (short)value;
                    k++;
                }

                if (reader.IsPastEnd)
                    return false;
            }

            return true;
        }

        private static int Receive(BitReader reader, int size)
        {
            if (size == 0)
                return 0;
            int value = reader.ReadBits(size);
            return value < 1 << (size - 1) ? value - (1 << size) + 1 : value;
        }
    }

    /// <param name="report">Receives the share of this candidate's search done, 0..1.</param>
    private static Decoded? TryDecode(EntropyData entropy, Candidate candidate, Action<double> report, CancellationToken cancellationToken)
    {
        var decoder = new BlockDecoder(candidate);
        var reader = new BitReader(entropy.Bytes);
        long[] restarts = entropy.RestartMarkers.Select(m => (long)m.ByteOffset * 8).ToArray();

        // A restart marker resets the decoder, so the data after the first one can be decoded exactly.
        IEnumerable<long> starts = restarts.Length > 0
            ? [restarts[0]]
            : FindStartCandidates(reader, decoder, done => report(0.8 * done), cancellationToken);
        report(0.8);
        foreach (long start in starts)
        {
            var result = DecodeToEnd(reader, decoder, start, restarts, cancellationToken);
            if (result != null)
                return result;
        }

        return null;
    }

    /// <summary>
    /// Start positions (bits) that decode <see cref="SyncMcus"/> MCUs without an error. A start that reaches an MCU
    /// boundary another start already passed would decode the same from there, so it is skipped.
    /// </summary>
    private static List<long> FindStartCandidates(BitReader reader, BlockDecoder decoder, Action<double> report, CancellationToken cancellationToken)
    {
        var found = new List<long>();
        var seen = new HashSet<long>();
        var visited = new List<long>(SyncMcus);
        var predictors = new int[4];
        long limit = Math.Min(SyncSearchBits, reader.Length);

        for (long start = 0; start < limit && found.Count < MaxSyncCandidates; start++)
        {
            if ((start & 1023) == 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                report((double)start / limit);
            }

            reader.Position = start;
            Array.Clear(predictors);
            visited.Clear();
            bool duplicate = false;
            int m = 0;
            for (; m < SyncMcus; m++)
            {
                long position = reader.Position;
                if (seen.Contains(position))
                {
                    duplicate = true;
                    break;
                }

                visited.Add(position);
                if (!decoder.DecodeMcu(reader, predictors, default))
                    break;
            }

            foreach (long position in visited)
                seen.Add(position);
            if (!duplicate && m == SyncMcus)
                found.Add(start);
        }

        return found;
    }

    /// <summary>Decodes from <paramref name="start"/> to the end of the data; null unless it ends cleanly at the end.</summary>
    private static Decoded? DecodeToEnd(BitReader reader, BlockDecoder decoder, long start, long[] restarts, CancellationToken cancellationToken)
    {
        int per = decoder.Blocks * 64;
        var coefficients = new short[per * 4096];
        var predictors = new int[4];
        int count = 0, next = 0;
        reader.Position = start;
        while (next < restarts.Length && restarts[next] <= start)
            next++;

        while (true)
        {
            // Restart markers come after the last MCU of an interval, padded to a byte boundary.
            if (next < restarts.Length && reader.Position > restarts[next] - 8)
            {
                if (reader.Position > restarts[next])
                    return null;
                reader.Position = restarts[next++];
                Array.Clear(predictors);
            }

            if (reader.Length - reader.Position < 8)
                break;

            if ((long)(count + 1) * per > coefficients.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Array.Resize(ref coefficients, coefficients.Length * 2);
            }
            if (!decoder.DecodeMcu(reader, predictors, coefficients.AsSpan(count * per, per)))
                return null;
            count++;
        }

        return count < 16 ? null : new Decoded(coefficients, count, start);
    }

    // ---- Picture size ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Mean difference between the DC of each MCU's top luma blocks and the bottom luma blocks of the MCU one row
    /// (<paramref name="mcusPerRow"/> MCUs) earlier. Smallest at the true width.
    /// </summary>
    private static double RowMismatch(double[] top, double[] bottom, int mcusPerRow)
    {
        double sum = 0;
        for (int i = mcusPerRow; i < top.Length; i++)
            sum += Math.Abs(top[i] - bottom[i - mcusPerRow]);
        return sum / (top.Length - mcusPerRow);
    }

    private static (double[] Top, double[] Bottom) LumaDcEdges(Decoded d, Candidate c)
    {
        var luma = c.Components[0];
        int per = c.BlockComponents.Length * 64;
        var top = new double[d.McuCount];
        var bottom = new double[d.McuCount];
        for (int m = 0; m < d.McuCount; m++)
        {
            long at = (long)m * per;
            double t = 0, b = 0;
            for (int x = 0; x < luma.H; x++)
            {
                t += d.Coefficients[at + x * 64];
                b += d.Coefficients[at + ((luma.V - 1) * luma.H + x) * 64];
            }

            top[m] = t / luma.H;
            bottom[m] = b / luma.H;
        }

        return (top, bottom);
    }

    private static (int Width, int Height, int McusPerRow, string Note) ChooseSize(
        Decoded d, Candidate c, JpegFile? reference, int dataBytes, StopDjvuInfo info)
    {
        var (top, bottom) = LumaDcEdges(d, c);
        int mcuW = c.McuWidth, mcuH = c.McuHeight;
        int maxWidth = Math.Min(Math.Min(65535 / mcuW, 2048), d.McuCount / 3);
        if (maxWidth < 4)
            throw new JpegFormatException("Too little image data to work out the picture width.");

        int best = 4;
        double bestScore = double.MaxValue;
        for (int w = 4; w <= maxWidth; w++)
        {
            double score = RowMismatch(top, bottom, w);
            if (score < bestScore)
            {
                bestScore = score;
                best = w;
            }
        }

        if (reference != null)
        {
            // Same camera: the reference's size, or rotated if the picture was taken the other way round.
            int across = (c.ReferenceWidth + mcuW - 1) / mcuW;
            int rotated = (c.ReferenceHeight + mcuW - 1) / mcuW;
            bool useRotated = rotated <= maxWidth && rotated != across && RowMismatch(top, bottom, rotated) < RowMismatch(top, bottom, across);
            int w = useRotated ? rotated : across;
            if (w <= maxWidth && RowMismatch(top, bottom, w) <= bestScore * 1.5)
            {
                int width = useRotated ? c.ReferenceHeight : c.ReferenceWidth;
                int height = useRotated ? c.ReferenceWidth : c.ReferenceHeight;
                height = Math.Max(height, (d.McuCount + w - 1) / w * mcuH);
                return (width, height, w, $"Picture size {width}x{height} from the reference photo" + (useRotated ? " (rotated)." : "."));
            }
        }

        // Height: the lost MCUs are estimated from the encrypted bytes (part of them was the header), then
        // snapped to a common aspect ratio if one is close.
        int widthPx = best * mcuW;
        double bytesPerMcu = (double)dataBytes / d.McuCount;
        double expectedTotal = d.McuCount + 0.8 * info.EncryptedLength / bytesPerMcu;
        int minRows = (d.McuCount + best - 1) / best;
        int rows = (int)Math.Ceiling(expectedTotal / best);
        string how = "estimated from the size of the encrypted part";
        double[] ratios = [4.0 / 3, 3.0 / 2, 16.0 / 9, 1, 3.0 / 4, 2.0 / 3, 9.0 / 16, 5.0 / 4, 4.0 / 5];
        double bestDiff = double.MaxValue;
        foreach (double ratio in ratios)
        {
            int r = (int)Math.Round(widthPx / ratio / mcuH);
            double diff = Math.Abs((double)r * best - expectedTotal);
            if (r >= minRows && diff < bestDiff && diff < 0.15 * expectedTotal)
            {
                bestDiff = diff;
                rows = r;
                how = $"a common aspect ratio close to the estimate from the size of the encrypted part";
            }
        }

        rows = Math.Clamp(Math.Max(rows, minRows), 1, 65535 / mcuH);
        int lostRows = rows - minRows;
        return (widthPx, rows * mcuH, best,
            $"Picture width {widthPx} px found from the image data; height {rows * mcuH} px is a guess ({how}). " +
            $"The top {lostRows * mcuH} px or so were in the encrypted part and are shown grey.");
    }

    // ---- Colours and quantization -----------------------------------------------------------------------------------

    /// <summary>
    /// Provisional centring before the tables are known: shifts each component's DC so the middle of its block DC
    /// range (0.1 % to 99.9 % points) is 0, i.e. level 128. Keeps the samples inside 0..255 for the checks that
    /// render blocks; <see cref="FitColourOffsets"/> sets the final offset.
    /// </summary>
    private static void CentreColours(Decoded d, Candidate c)
    {
        var components = c.BlockComponents;
        int blocks = components.Length;
        var values = new List<short>[c.Components.Length];
        for (int i = 0; i < values.Length; i++)
            values[i] = [];
        for (int m = 0; m < d.McuCount; m++)
        {
            for (int b = 0; b < blocks; b++)
                values[components[b]].Add(d.Coefficients[((long)m * blocks + b) * 64]);
        }

        var shift = new short[c.Components.Length];
        for (int i = 0; i < shift.Length; i++)
            shift[i] = (short)Math.Round(MidRange(values[i]));

        for (int m = 0; m < d.McuCount; m++)
        {
            for (int b = 0; b < blocks; b++)
            {
                long at = ((long)m * blocks + b) * 64;
                d.Coefficients[at] = (short)Math.Clamp(d.Coefficients[at] - shift[components[b]], -2047, 2047);
            }
        }
    }

    /// <summary>
    /// Sets each component's DC offset, which the encrypted start of the data took with it. Starts with the middle
    /// of each channel's pixel range (5 % and 95 % points) at level 128, then moves the three offsets to where the
    /// fewest pixels fall outside the valid RGB range: with a wrong offset, saturated or very dark and bright areas
    /// convert to impossible colours. Where nothing comes near the edges of the range (dull, low-contrast scenes),
    /// the offsets stay at the centred start. Pixel values depend on the tables, so this runs after they are chosen.
    /// </summary>
    private static void FitColourOffsets(Decoded d, Candidate c, Dictionary<int, ushort[]> quant)
    {
        var components = c.BlockComponents;
        var tables = c.Components.Select(comp => quant[comp.QuantId]).ToArray();
        var offsets = PixelRangeMiddles(d.Coefficients, d.McuCount, components, tables).Select(m => -m).ToArray();
        if (tables.Length is 1 or 3)
            offsets = FitToColourRange(SamplePixels(d, c, tables), offsets);

        var shift = new short[tables.Length];
        for (int i = 0; i < shift.Length; i++)
            shift[i] = (short)Math.Round(offsets[i] * 8 / tables[i][0]); // a DC of 1 is step / 8 levels

        int blocks = components.Length;
        for (int m = 0; m < d.McuCount; m++)
        {
            for (int b = 0; b < blocks; b++)
            {
                long at = ((long)m * blocks + b) * 64;
                d.Coefficients[at] = (short)Math.Clamp(d.Coefficients[at] + shift[components[b]], -2047, 2047);
            }
        }
    }

    /// <summary>
    /// Pixel values (unclamped, without the +128 level shift) of every third pixel of up to 2,500 MCUs spread over
    /// the data: one array per component, all on the luma grid (subsampled components repeated).
    /// </summary>
    private static float[][] SamplePixels(Decoded d, Candidate c, ushort[][] tables)
    {
        var components = c.BlockComponents;
        int blocks = components.Length;
        int maxH = c.MaxH, maxV = c.MaxV, width = 8 * maxH, height = 8 * maxV;
        var firstBlock = new int[c.Components.Length];
        for (int i = 1; i < firstBlock.Length; i++)
            firstBlock[i] = firstBlock[i - 1] + c.Components[i - 1].H * c.Components[i - 1].V;

        var pixels = new List<float>[c.Components.Length];
        for (int i = 0; i < pixels.Length; i++)
            pixels[i] = [];
        var blockPixels = new float[blocks][];
        for (int b = 0; b < blocks; b++)
            blockPixels[b] = new float[64];

        int count = Math.Min(d.McuCount, 2500);
        for (int s = 0; s < count; s++)
        {
            int m = (int)((long)s * (d.McuCount - 1) / Math.Max(1, count - 1));
            for (int b = 0; b < blocks; b++)
                FloatIdct(d.Coefficients.AsSpan((m * blocks + b) * 64, 64), tables[components[b]], blockPixels[b]);

            for (int y = 0; y < height; y++)
            {
                for (int x = y % 3; x < width; x += 3)
                {
                    for (int i = 0; i < pixels.Length; i++)
                    {
                        var comp = c.Components[i];
                        int sx = x * comp.H / maxH, sy = y * comp.V / maxV;
                        int b = firstBlock[i] + sy / 8 * comp.H + sx / 8;
                        pixels[i].Add(blockPixels[b][sy % 8 * 8 + sx % 8]);
                    }
                }
            }
        }

        return pixels.Select(p => p.ToArray()).ToArray();
    }

    /// <summary>
    /// Moves the level offsets (one per component) from <paramref name="start"/> to where the least pixel value falls
    /// outside 0..255 in RGB (or in grey for a single component), by coordinate descent with shrinking steps.
    /// </summary>
    private static double[] FitToColourRange(float[][] pixels, double[] start)
    {
        var offsets = (double[])start.Clone();
        double best = OutOfRange(pixels, offsets);
        foreach (double step in new double[] { 16, 8, 4, 2, 1, 0.5 })
        {
            bool improved = true;
            while (improved)
            {
                improved = false;
                for (int i = 0; i < offsets.Length; i++)
                {
                    foreach (double move in new[] { step, -step })
                    {
                        offsets[i] += move;
                        double value = OutOfRange(pixels, offsets);
                        if (value < best)
                        {
                            best = value;
                            improved = true;
                        }
                        else
                        {
                            offsets[i] -= move;
                        }
                    }
                }
            }
        }

        return offsets;
    }

    /// <summary>Mean amount by which the pixels, with the given level offsets, fall outside 0..255 (RGB, or grey).</summary>
    private static double OutOfRange(float[][] pixels, double[] offsets)
    {
        static double Outside(double v) => v < 0 ? -v : v > 255 ? v - 255 : 0;

        var lum = pixels[0];
        double sum = 0;
        if (pixels.Length == 1)
        {
            for (int i = 0; i < lum.Length; i++)
                sum += Outside(lum[i] + 128 + offsets[0]);
            return sum / Math.Max(1, lum.Length);
        }

        var cbs = pixels[1];
        var crs = pixels[2];
        for (int i = 0; i < lum.Length; i++)
        {
            double y = lum[i] + 128 + offsets[0], cb = cbs[i] + offsets[1], cr = crs[i] + offsets[2];
            sum += Outside(y + 1.402 * cr) + Outside(y - 0.344136 * cb - 0.714136 * cr) + Outside(y + 1.772 * cb);
        }

        return sum / Math.Max(1, lum.Length);
    }

    /// <summary>
    /// For each component: the middle between the 5 % and 95 % points of its pixel values (unclamped, without the
    /// +128 level shift), from up to 50,000 MCUs spread over the data.
    /// </summary>
    /// <param name="blockComponents">Component index of each block of an MCU.</param>
    /// <param name="quant">Quantization table (natural order) of each component.</param>
    internal static double[] PixelRangeMiddles(short[] coefficients, int mcuCount, int[] blockComponents, ushort[][] quant)
    {
        const int offset = 4096; // histogram of rounded values -4096..4095
        int blocks = blockComponents.Length;
        var histograms = new long[quant.Length][];
        for (int i = 0; i < histograms.Length; i++)
            histograms[i] = new long[2 * offset];

        var samples = new float[64];
        int step = Math.Max(1, mcuCount / 50_000);
        for (int m = 0; m < mcuCount; m += step)
        {
            for (int b = 0; b < blocks; b++)
            {
                int component = blockComponents[b];
                FloatIdct(coefficients.AsSpan((m * blocks + b) * 64, 64), quant[component], samples);
                var histogram = histograms[component];
                foreach (float v in samples)
                    histogram[Math.Clamp((int)MathF.Round(v) + offset, 0, 2 * offset - 1)]++;
            }
        }

        var middles = new double[quant.Length];
        for (int i = 0; i < middles.Length; i++)
        {
            long total = histograms[i].Sum();
            if (total == 0)
                continue;
            middles[i] = (Percentile(histograms[i], total, 0.05) + Percentile(histograms[i], total, 0.95)) / 2.0 - offset;
        }

        return middles;
    }

    private static int Percentile(long[] histogram, long total, double fraction)
    {
        long target = (long)(fraction * (total - 1));
        long seen = 0;
        for (int i = 0; i < histogram.Length; i++)
        {
            seen += histogram[i];
            if (seen > target)
                return i;
        }

        return histogram.Length - 1;
    }

    // IdctBasis[x * 8 + u] = C(u) / 2 * cos((2x + 1) u π / 16), with C(0) = 1/√2 and C(u > 0) = 1.
    private static readonly float[] IdctBasis = Enumerable.Range(0, 64)
        .Select(i => (float)((i % 8 == 0 ? Math.Sqrt(0.5) : 1) * Math.Cos((2 * (i / 8) + 1) * (i % 8) * Math.PI / 16) / 2))
        .ToArray();

    /// <summary>Unclamped samples (without the +128 level shift) of a block in natural order, row by row.</summary>
    private static void FloatIdct(ReadOnlySpan<short> coefficients, ushort[] quant, float[] dest)
    {
        Span<float> tmp = stackalloc float[64]; // tmp[x * 8 + v] = sum over u of basis(x, u) * F(u, v)
        for (int x = 0; x < 8; x++)
        {
            for (int v = 0; v < 8; v++)
            {
                float sum = 0;
                for (int u = 0; u < 8; u++)
                    sum += IdctBasis[x * 8 + u] * coefficients[u * 8 + v] * quant[u * 8 + v];
                tmp[x * 8 + v] = sum;
            }
        }

        for (int x = 0; x < 8; x++)
        {
            for (int y = 0; y < 8; y++)
            {
                float sum = 0;
                for (int v = 0; v < 8; v++)
                    sum += tmp[x * 8 + v] * IdctBasis[y * 8 + v];
                dest[x * 8 + y] = sum;
            }
        }
    }

    /// <summary>Middle of the range of <paramref name="values"/> between its 0.1 % and 99.9 % points.</summary>
    private static double MidRange(List<short> values)
    {
        if (values.Count == 0)
            return 0;
        values.Sort();
        int last = values.Count - 1;
        return (values[(int)(last * 0.001)] + values[(int)Math.Ceiling(last * 0.999)]) / 2.0;
    }

    /// <summary>Range of the luma block brightness (1st..99th percentile of the DC values), in DC units.</summary>
    private static double LumaDcSpread(Decoded d, Candidate c)
    {
        int lumaBlocks = c.Components[0].H * c.Components[0].V;
        int blocks = c.BlockComponents.Length;
        var dc = new short[(long)d.McuCount * lumaBlocks];
        for (int m = 0; m < d.McuCount; m++)
        {
            for (int b = 0; b < lumaBlocks; b++)
                dc[(long)m * lumaBlocks + b] = d.Coefficients[((long)m * blocks + b) * 64];
        }

        Array.Sort(dc);
        return dc[(int)(dc.Length * 0.99)] - dc[(int)(dc.Length * 0.01)];
    }

    /// <summary>
    /// The factor that makes a table's DC step turn the DC spread into about 200 levels (a DC value of 1 changes a
    /// block's level by step / 8): the overall scale of the tables can only be seen in the picture's contrast.
    /// </summary>
    private static double RangeScale(ushort[] luma, double spread) => spread < 1 ? 1 : 200.0 * 8 / (spread * luma[0]);

    private static ushort[] ScaleTable(ushort[] table, double scale)
    {
        var scaled = new ushort[64];
        for (int i = 0; i < 64; i++)
            scaled[i] = (ushort)Math.Clamp((int)Math.Round(table[i] * scale), 1, 255);
        return scaled;
    }

    /// <summary>The standard tables, scaled to a natural contrast (the chroma table by the same factor).</summary>
    private static Dictionary<int, ushort[]> StandardQuantization(Candidate c, double spread)
    {
        double scale = RangeScale(StandardTables.LuminanceQuant, spread);
        var tables = new Dictionary<int, ushort[]> { [0] = ScaleTable(StandardTables.LuminanceQuant, scale) };
        if (c.Components.Length > 1)
            tables[1] = ScaleTable(StandardTables.ChrominanceQuant, scale);
        return tables;
    }

    /// <summary>
    /// 4:2:2 (two luma blocks side by side) and 4:4:0 (stacked) decode the same; the arrangement whose two luma
    /// blocks join more smoothly is the right one.
    /// </summary>
    private static Candidate ChooseLumaArrangement(Decoded d, Candidate c, ushort[] q)
    {
        var quantF = new float[64];
        for (int k = 0; k < 64; k++)
            quantF[k] = q[k];

        int blocks = c.BlockComponents.Length;
        var first = new byte[64];
        var second = new byte[64];
        double sideBySide = 0, stacked = 0;
        int step = Math.Max(1, d.McuCount / 2000);
        for (int m = 0; m < d.McuCount; m += step)
        {
            int at = m * blocks * 64;
            Idct.Transform(d.Coefficients.AsSpan(at, 64), quantF, first, 8);
            Idct.Transform(d.Coefficients.AsSpan(at + 64, 64), quantF, second, 8);
            for (int i = 0; i < 8; i++)
            {
                sideBySide += Math.Abs(first[i * 8 + 7] - second[i * 8]);
                stacked += Math.Abs(first[56 + i] - second[i]);
            }
        }

        bool wasStacked = c.Components[0].V == 2;
        bool isStacked = stacked < sideBySide;
        if (isStacked == wasStacked)
            return c;
        return isStacked ? c.WithLumaSampling(1, 2, "4:4:0") : c.WithLumaSampling(2, 1, "4:2:2");
    }

    // ---- Header ------------------------------------------------------------------------------------------------------

    private static byte[] BuildHeader(Candidate c, Dictionary<int, ushort[]> quant, int width, int height)
    {
        var bytes = new List<byte> { 0xFF, Markers.SOI };

        foreach (var (id, table) in quant.OrderBy(t => t.Key))
        {
            bool wide = table.Any(v => v > 255);
            var payload = new List<byte> { (byte)((wide ? 0x10 : 0) | id) };
            var natural = ZigZag.ToNatural;
            for (int k = 0; k < 64; k++)
            {
                ushort v = table[natural[k]];
                if (wide)
                    payload.Add((byte)(v >> 8));
                payload.Add((byte)v);
            }

            AddSegment(bytes, Markers.DQT, payload);
        }

        var sof = new List<byte> { 8, (byte)(height >> 8), (byte)height, (byte)(width >> 8), (byte)width, (byte)c.Components.Length };
        foreach (var comp in c.Components)
            sof.AddRange([(byte)comp.Id, (byte)((comp.H << 4) | comp.V), (byte)comp.QuantId]);
        AddSegment(bytes, Markers.SOF0, sof);

        foreach (var (cls, tables) in new[] { (0, c.DcTables), (1, c.AcTables) })
        {
            foreach (var (id, table) in tables.OrderBy(t => t.Key))
            {
                var payload = new List<byte> { (byte)((cls << 4) | id) };
                payload.AddRange(table.Counts);
                payload.AddRange(table.Symbols);
                AddSegment(bytes, Markers.DHT, payload);
            }
        }

        var sos = new List<byte> { (byte)c.Components.Length };
        foreach (var comp in c.Components)
            sos.AddRange([(byte)comp.Id, (byte)((comp.DcId << 4) | comp.AcId)]);
        sos.AddRange([0, 63, 0]);
        AddSegment(bytes, Markers.SOS, sos);
        return bytes.ToArray();
    }

    private static void AddSegment(List<byte> bytes, byte marker, List<byte> payload)
    {
        int length = payload.Count + 2;
        bytes.AddRange([0xFF, marker, (byte)(length >> 8), (byte)length]);
        bytes.AddRange(payload);
    }
}

/// <summary>The example tables from Annex K of the JPEG standard; almost every camera and phone uses these Huffman tables.</summary>
internal static class StandardTables
{
    public static readonly byte[] DcLuminanceCounts = [0, 1, 5, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0, 0, 0];
    public static readonly byte[] DcChrominanceCounts = [0, 3, 1, 1, 1, 1, 1, 1, 1, 1, 1, 0, 0, 0, 0, 0];
    public static readonly byte[] DcSymbols = [0x00, 0x01, 0x02, 0x03, 0x04, 0x05, 0x06, 0x07, 0x08, 0x09, 0x0A, 0x0B];

    public static readonly byte[] AcLuminanceCounts = [0, 2, 1, 3, 3, 2, 4, 3, 5, 5, 4, 4, 0, 0, 1, 125];
    public static readonly byte[] AcLuminanceSymbols =
    [
        0x01, 0x02, 0x03, 0x00, 0x04, 0x11, 0x05, 0x12, 0x21, 0x31, 0x41, 0x06, 0x13, 0x51, 0x61, 0x07, 0x22, 0x71, 0x14, 0x32, 0x81, 0x91, 0xA1, 0x08,
        0x23, 0x42, 0xB1, 0xC1, 0x15, 0x52, 0xD1, 0xF0, 0x24, 0x33, 0x62, 0x72, 0x82, 0x09, 0x0A, 0x16, 0x17, 0x18, 0x19, 0x1A, 0x25, 0x26, 0x27, 0x28,
        0x29, 0x2A, 0x34, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58, 0x59,
        0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x83, 0x84, 0x85, 0x86, 0x87, 0x88, 0x89,
        0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4, 0xB5, 0xB6,
        0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA, 0xE1, 0xE2,
        0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF1, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8, 0xF9, 0xFA,
    ];

    public static readonly byte[] AcChrominanceCounts = [0, 2, 1, 2, 4, 4, 3, 4, 7, 5, 4, 4, 0, 1, 2, 119];
    public static readonly byte[] AcChrominanceSymbols =
    [
        0x00, 0x01, 0x02, 0x03, 0x11, 0x04, 0x05, 0x21, 0x31, 0x06, 0x12, 0x41, 0x51, 0x07, 0x61, 0x71, 0x13, 0x22, 0x32, 0x81, 0x08, 0x14, 0x42, 0x91,
        0xA1, 0xB1, 0xC1, 0x09, 0x23, 0x33, 0x52, 0xF0, 0x15, 0x62, 0x72, 0xD1, 0x0A, 0x16, 0x24, 0x34, 0xE1, 0x25, 0xF1, 0x17, 0x18, 0x19, 0x1A, 0x26,
        0x27, 0x28, 0x29, 0x2A, 0x35, 0x36, 0x37, 0x38, 0x39, 0x3A, 0x43, 0x44, 0x45, 0x46, 0x47, 0x48, 0x49, 0x4A, 0x53, 0x54, 0x55, 0x56, 0x57, 0x58,
        0x59, 0x5A, 0x63, 0x64, 0x65, 0x66, 0x67, 0x68, 0x69, 0x6A, 0x73, 0x74, 0x75, 0x76, 0x77, 0x78, 0x79, 0x7A, 0x82, 0x83, 0x84, 0x85, 0x86, 0x87,
        0x88, 0x89, 0x8A, 0x92, 0x93, 0x94, 0x95, 0x96, 0x97, 0x98, 0x99, 0x9A, 0xA2, 0xA3, 0xA4, 0xA5, 0xA6, 0xA7, 0xA8, 0xA9, 0xAA, 0xB2, 0xB3, 0xB4,
        0xB5, 0xB6, 0xB7, 0xB8, 0xB9, 0xBA, 0xC2, 0xC3, 0xC4, 0xC5, 0xC6, 0xC7, 0xC8, 0xC9, 0xCA, 0xD2, 0xD3, 0xD4, 0xD5, 0xD6, 0xD7, 0xD8, 0xD9, 0xDA,
        0xE2, 0xE3, 0xE4, 0xE5, 0xE6, 0xE7, 0xE8, 0xE9, 0xEA, 0xF2, 0xF3, 0xF4, 0xF5, 0xF6, 0xF7, 0xF8, 0xF9, 0xFA,
    ];

    /// <summary>Annex K luminance quantization table, natural order.</summary>
    public static readonly ushort[] LuminanceQuant =
    [
        16, 11, 10, 16, 24, 40, 51, 61, 12, 12, 14, 19, 26, 58, 60, 55, 14, 13, 16, 24, 40, 57, 69, 56, 14, 17, 22, 29, 51, 87, 80, 62,
        18, 22, 37, 56, 68, 109, 103, 77, 24, 35, 55, 64, 81, 104, 113, 92, 49, 64, 78, 87, 103, 121, 120, 101, 72, 92, 95, 98, 112, 100, 103, 99,
    ];

    /// <summary>Annex K chrominance quantization table, natural order.</summary>
    public static readonly ushort[] ChrominanceQuant =
    [
        17, 18, 24, 47, 99, 99, 99, 99, 18, 21, 26, 66, 99, 99, 99, 99, 24, 26, 56, 99, 99, 99, 99, 99, 47, 66, 99, 99, 99, 99, 99, 99,
        99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99, 99,
    ];
}
