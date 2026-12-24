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

/// <summary>How much of the header survived, which decides where decoding starts.</summary>
public enum RecoveryKind
{
    /// <summary>Encrypted by STOP/Djvu: decoding starts somewhere after the encrypted part.</summary>
    StopDjvu,

    /// <summary>The scan header (SOS) survived: decoding starts at the true start of the image data.</summary>
    ScanHeaderFound,

    /// <summary>No scan header was found, only the end of the image data: its start is searched for.</summary>
    StartSearched,
}

/// <summary>Where the readable image data is and which header parts survived; see <see cref="HeaderRecovery.Analyze"/>.</summary>
public sealed class RecoveryPlan
{
    internal RecoveryPlan(RecoveryKind kind, int dataStart, int lostBytes, StopDjvuInfo? stopDjvu, SurvivingHeader survived)
    {
        Kind = kind;
        DataStart = dataStart;
        LostBytes = lostBytes;
        StopDjvu = stopDjvu;
        Survived = survived;
    }

    public RecoveryKind Kind { get; }

    /// <summary>
    /// File offset where decoding starts: the first byte after the scan header, or (when the start is not known)
    /// where the search for the first whole MCU begins.
    /// </summary>
    public int DataStart { get; }

    /// <summary>Bytes before <see cref="DataStart"/> that may have held image data (used to guess the lost height).</summary>
    public int LostBytes { get; }

    public StopDjvuInfo? StopDjvu { get; }

    internal SurvivingHeader Survived { get; }

    /// <summary>True when decoding starts at the true start of the image data (DC values and position are exact).</summary>
    public bool StartsAtScan => Kind == RecoveryKind.ScanHeaderFound;

    /// <summary>The header parts that survived, for the user, e.g. "frame header, 2 quantization tables".</summary>
    public string SurvivedText => Survived.Describe();
}

/// <summary>Header parts that are still readable in a damaged file.</summary>
internal sealed class SurvivingHeader
{
    public readonly Dictionary<int, ushort[]> Quant = [];  // by table id, natural order
    public readonly Dictionary<(int Class, int Id), HuffmanTable> Huffman = [];
    public int? RestartInterval;
    public FrameHeader? Frame;
    public (int Id, int DcId, int AcId)[]? Scan;

    /// <summary>Reads a DQT, DHT, DRI, SOF or SOS segment; later segments replace earlier ones. Unreadable parts are skipped.</summary>
    public void Add(byte[] data, JpegSegment segment)
    {
        var p = data.AsSpan(segment.Offset + 4, segment.Length - 2);
        try
        {
            switch (segment.Marker)
            {
                case Markers.DQT:
                    for (int i = 0; i < p.Length;)
                    {
                        int pq = p[i] >> 4, tq = p[i] & 15, size = pq == 0 ? 64 : 128;
                        i++;
                        if (pq > 1 || tq > 3 || i + size > p.Length)
                            break;
                        var natural = new ushort[64];
                        for (int k = 0; k < 64; k++)
                            natural[ZigZag.ToNatural[k]] = pq == 0 ? p[i + k] : (ushort)((p[i + 2 * k] << 8) | p[i + 2 * k + 1]);
                        if (natural.All(v => v > 0))
                            Quant[tq] = natural;
                        i += size;
                    }

                    break;
                case Markers.DHT:
                    for (int i = 0; i + 17 <= p.Length;)
                    {
                        int tc = p[i] >> 4, th = p[i] & 15;
                        var counts = p.Slice(i + 1, 16).ToArray();
                        int total = counts.Sum(c => (int)c);
                        i += 17;
                        if (tc > 1 || th > 3 || i + total > p.Length)
                            break;
                        try
                        {
                            Huffman[(tc, th)] = new HuffmanTable(tc, th, counts, p.Slice(i, total).ToArray());
                        }
                        catch (JpegFormatException)
                        {
                            // An impossible table (damaged): the standard one is tried instead.
                        }

                        i += total;
                    }

                    break;
                case Markers.DRI when p.Length >= 2:
                    RestartInterval = (p[0] << 8) | p[1];
                    break;
                case Markers.SOS when p.Length >= 1 && p.Length >= 1 + 2 * p[0]:
                    var scan = new (int Id, int DcId, int AcId)[p[0]];
                    for (int i = 0; i < scan.Length; i++)
                        scan[i] = (p[1 + 2 * i], p[2 + 2 * i] >> 4, p[2 + 2 * i] & 15);
                    Scan = scan;
                    break;
                default:
                    if (Markers.IsSof(segment.Marker))
                        Frame = FrameHeader.Parse(segment.Marker, p);
                    break;
            }
        }
        catch (JpegFormatException ex) when (ex is not JpegNotSupportedException)
        {
            // Unreadable table or frame header: treated as missing.
        }
    }

    public string Describe()
    {
        var parts = new List<string>();
        if (Frame != null)
            parts.Add($"frame header ({Frame.Width}x{Frame.Height})");
        if (Scan != null)
            parts.Add("scan header");
        if (Quant.Count > 0)
            parts.Add(Quant.Count == 1 ? "1 quantization table" : $"{Quant.Count} quantization tables");
        if (Huffman.Count > 0)
            parts.Add(Huffman.Count == 1 ? "1 Huffman table" : $"{Huffman.Count} Huffman tables");
        if (RestartInterval != null)
            parts.Add("restart interval");
        return parts.Count == 0 ? "nothing" : string.Join(", ", parts);
    }
}

/// <param name="Jpeg">A complete JPEG: a rebuilt header and the readable image data; a lost top part is grey.</param>
/// <param name="Notes">What was found and guessed, for the user.</param>
public sealed record RecoveryResult(byte[] Jpeg, IReadOnlyList<string> Notes);

/// <summary>
/// Recovers a JPEG whose header is damaged or gone, using whatever survived. Where decoding starts:
/// <list type="bullet">
/// <item>STOP/Djvu ransomware: after the encrypted first 150 KiB;</item>
/// <item>a surviving scan header (SOS): right after it, the true start of the image data;</item>
/// <item>otherwise: the readable image data is found from its end (EOI) back to where the data stops looking like
/// image data (0xFF only followed by 00 or a restart marker, no long runs of zeros), and the first whole MCU is
/// searched for from there.</item>
/// </list>
/// Surviving tables and frame and scan headers are used; a missing Huffman table is taken to be the standard one,
/// and when the frame header is missing, every standard sampling layout is tried. A layout (and position, when the
/// start is searched) is right when it decodes cleanly up to the end: wrong ones fail within a few thousand MCUs.
/// Missing quantization tables are the standard ones, scaled like the surviving tables or, if none survived, so the
/// picture has a natural contrast. When decoding starts in the middle of the data, the DC predictors are unknown,
/// which shifts each colour channel by a constant: the offsets are set where the fewest pixels fall outside the
/// valid RGB range, starting from each channel's range centred at 128. The width (when the frame header is gone)
/// comes from how well each MCU's DC values continue the MCU one row above.
/// A reference photo from the same camera can supply the exact tables and picture size instead.
/// </summary>
public static class HeaderRecovery
{
    private const long SyncSearchBits = 8 * 4096;           // how far into the readable data the first whole MCU is looked for
    private const long SearchedStartSyncBits = 8 * 65536;   // the same when the start was found by looking at the data
    private const int SyncMcus = 300;                       // a start position must decode this many MCUs to be followed further
    private const int MaxSyncCandidates = 8;
    private const int MaxHuffmanCombinations = 16;          // per sampling layout
    private const int StrayMarkerGap = 4096;                // a lone bad 0xFFxx with this much clean data before it is damage inside the data
    private const int ZeroRun = 64;                         // this many 00 bytes in a row are not image data

    // ---- Where to start ----------------------------------------------------------------------------------------------

    /// <summary>
    /// Works out where the readable image data starts and which header parts survived. Null if there is nothing
    /// to recover: no image data, or a frame header for a kind of JPEG that isn't supported (progressive etc.).
    /// A STOP/Djvu-encrypted file always gets a plan (<see cref="Recover(byte[], RecoveryPlan, byte[], string, IProgress{double}, CancellationToken)"/>
    /// explains it when nothing is readable).
    /// </summary>
    public static RecoveryPlan? Analyze(byte[] data)
    {
        // STOP/Djvu: the header was in the encrypted part, so nothing survived.
        if (RansomwareDetector.DetectStopDjvu(data) is { } stop)
            return new RecoveryPlan(RecoveryKind.StopDjvu, stop.EncryptedLength, stop.EncryptedLength, stop, new SurvivingHeader());

        var scan = MarkerScan.Run(data);
        var survived = new SurvivingHeader();
        try
        {
            if (scan.Main is { } main)
            {
                var parts = main.Tables.Append(main.FirstScan).ToList();
                if (main.Frame != null)
                    parts.Add(main.Frame);
                foreach (var segment in parts.OrderBy(s => s.Offset))
                    survived.Add(data, segment);
                if (!IsUsable(survived))
                    return null;

                // Far more data than the frame's MCUs can hold: the frame header (and tables) belong to a thumbnail
                // whose own data is gone, and the main picture's header is lost.
                if (survived.Frame is { } frame && main.ScanDataLength / Math.Max(1, frame.McuCount) > 200)
                    survived.Frame = null;
                return new RecoveryPlan(RecoveryKind.ScanHeaderFound, main.ScanDataOffset, 0, null, survived);
            }

            if (FindReadableData(data, scan) is not { } start)
                return null;

            // Tables, frame header and restart interval before the data, outside the thumbnails and previews.
            var pictures = scan.Images.Select(i => (Start: i.SoiOffset ?? i.FirstScan.Offset, End: i.ScanEnd + 2)).ToList();
            foreach (var segment in scan.Segments)
            {
                if (segment.Offset >= start || pictures.Any(p => segment.Offset >= p.Start && segment.Offset < p.End))
                    continue;
                if (segment.Marker is Markers.DQT or Markers.DHT or Markers.DRI || Markers.IsSof(segment.Marker))
                    survived.Add(data, segment);
            }

            if (!IsUsable(survived))
                return null;

            // Whether the bytes before the data held image data (or just the header, or something else written over
            // the start of the file) can't be told, so no lost part is added above the picture.
            return new RecoveryPlan(RecoveryKind.StartSearched, start, 0, null, survived);
        }
        catch (JpegFormatException)
        {
            return null; // the surviving frame header is for a kind of JPEG that isn't supported
        }
    }

    private static bool IsUsable(SurvivingHeader survived) =>
        survived.Frame == null || survived.Frame.Marker is Markers.SOF0 or Markers.SOF1;

    /// <summary>
    /// The start of the longest stretch of data that ends at an EOI (or at the end of a truncated file) and looks
    /// like image data: in image data 0xFF is only followed by 00 or a restart marker, and there are no long runs of
    /// zeros. A lone bad 0xFFxx pair after a long clean stretch (and that is not a valid header segment) is damage
    /// inside the image data. Null if there is no such stretch of at least 1 KiB.
    /// </summary>
    internal static int? FindReadableData(byte[] data, MarkerScan scan)
    {
        var segmentStarts = scan.Segments.Select(s => s.Offset).ToHashSet();
        var breaks = new List<(int Resume, bool Skippable)> { (0, false) }; // where clean data could start again
        int best = -1, bestLength = 0, zeros = 0;
        for (int i = 0; i < data.Length; i++)
        {
            byte b = data[i];
            if (b == 0)
            {
                if (++zeros == ZeroRun)
                    breaks.Add((i + 1, false));
                else if (zeros > ZeroRun)
                    breaks[^1] = (i + 1, false);
                continue;
            }

            zeros = 0;
            if (b != 0xFF || i + 1 >= data.Length)
                continue;

            byte next = data[i + 1];
            if (next == 0x00 || Markers.IsRst(next))
            {
                i++;
                continue;
            }

            if (next == 0xFF)
                continue; // fill byte (before a marker)

            if (next == Markers.EOI)
            {
                // A false EOI (damage) can sit inside the image data, so it may be skipped like a stray marker.
                int start = ReadableStart(breaks, i);
                if (i - start > bestLength)
                {
                    bestLength = i - start;
                    best = start;
                }

                breaks.Add((i + 2, true));
                i++;
                continue;
            }

            breaks.Add((i + 2, !segmentStarts.Contains(i)));
            i++;
        }

        // A truncated file has no EOI: its data may run to the end of the file.
        int last = ReadableStart(breaks, data.Length);
        if (data.Length - last > bestLength)
        {
            bestLength = data.Length - last;
            best = last;
        }

        return bestLength >= 1024 ? best : null;
    }

    private static int ReadableStart(List<(int Resume, bool Skippable)> breaks, int end)
    {
        int k = breaks.Count - 1;
        while (k > 0 && breaks[k].Skippable && breaks[k].Resume - 2 - breaks[k - 1].Resume >= StrayMarkerGap
               && end - breaks[k].Resume >= StrayMarkerGap)
            k--;
        return breaks[k].Resume;
    }

    // ---- Recovery ------------------------------------------------------------------------------------------------------

    /// <summary>Recovers a STOP/Djvu-encrypted file (see <see cref="Recover(byte[], RecoveryPlan, byte[], string, IProgress{double}, CancellationToken)"/>).</summary>
    public static RecoveryResult Recover(byte[] data, StopDjvuInfo info, byte[]? reference = null, string? referenceName = null,
                                               IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        var plan = new RecoveryPlan(RecoveryKind.StopDjvu, info.EncryptedLength, info.EncryptedLength, info, new SurvivingHeader());
        return Recover(data, plan, reference, referenceName, progress, cancellationToken);
    }

    /// <param name="progress">Receives the share of the work done, 0..1.</param>
    public static RecoveryResult Recover(byte[] data, RecoveryPlan plan, byte[]? reference = null, string? referenceName = null,
                                               IProgress<double>? progress = null, CancellationToken cancellationToken = default)
    {
        // Photos from the same camera with the same settings often have a header of the same size. If the image data
        // decodes from where the reference photo's starts, that is its true start: the colours are then exact, and
        // nothing at the top is lost.
        if (reference != null && plan.Kind == RecoveryKind.StartSearched)
        {
            int at = JpegFile.Parse(reference).ScanDataOffset;
            if (at > 0 && at < data.Length - 1024)
            {
                try
                {
                    var aligned = new RecoveryPlan(RecoveryKind.ScanHeaderFound, at, 0, null, plan.Survived);
                    var result = RecoverFrom(data, aligned, reference, referenceName, progress, cancellationToken);
                    return result with
                    {
                        Notes =
                        [
                            $"The image data starts at the same position as in {referenceName ?? "the reference photo"} " +
                            $"(offset {at:N0}), so that was taken as its start.",
                            .. result.Notes,
                        ],
                    };
                }
                catch (JpegFormatException)
                {
                    // It doesn't start there: search for the start as usual.
                }
            }
        }

        return RecoverFrom(data, plan, reference, referenceName, progress, cancellationToken);
    }

    private static RecoveryResult RecoverFrom(byte[] data, RecoveryPlan plan, byte[]? reference, string? referenceName,
                                              IProgress<double>? progress, CancellationToken cancellationToken)
    {
        var notes = new List<string>();
        var survived = plan.Survived;
        switch (plan.Kind)
        {
            case RecoveryKind.StopDjvu:
                notes.Add($"This file was encrypted by the STOP/Djvu ransomware: its first {plan.DataStart:N0} bytes (150 KiB) are encrypted " +
                          "and can't be read without the attacker's key; the rest of the picture is intact. The original file is left as it is " +
                          "(save the result under another name). If the infection used an offline key, Emsisoft's free STOP Djvu decryptor may restore the whole file.");
                break;
            case RecoveryKind.ScanHeaderFound:
                notes.Add($"The header is damaged. The image data starts at offset {plan.DataStart:N0}; what survived of the header: {survived.Describe()}.");
                break;
            default:
                notes.Add("The header is gone (no scan header was found). The image data was found by looking for data that ends at an " +
                          $"end-of-image marker; it starts at about offset {plan.DataStart:N0}. What survived of the header: {survived.Describe()}.");
                break;
        }

        if (plan.Kind == RecoveryKind.StopDjvu && plan.DataStart >= data.Length)
            throw new JpegFormatException("The whole file is encrypted: there is no readable image data.");
        var entropy = EntropyData.Extract(data, plan.DataStart);
        if (entropy.Bytes.Length < 1024)
            throw new JpegFormatException("There is almost no readable image data.");

        List<Candidate> candidates;
        JpegFile? refFile = null;
        if (reference != null)
        {
            refFile = JpegFile.Parse(reference);
            candidates = [Candidate.FromReference(refFile, referenceName ?? "the reference photo")];
        }
        else
        {
            candidates = Candidate.FromSurvivors(survived);
        }

        // Most of the time goes into trying the layouts; the rest of the work is the last 15 %.
        const double searchShare = 0.85;
        var (decoded, used) = FindLayout(entropy, plan, candidates,
            (index, done) => progress?.Report(searchShare * (index + done) / candidates.Count), cancellationToken);
        if (decoded == null || used == null)
        {
            throw new JpegFormatException(reference != null
                ? $"The image data can't be decoded with the tables of {referenceName ?? "the reference photo"}. Try a photo from the same camera or app."
                : $"The image data can't be decoded with {DescribeTried(survived)}. " +
                  "The picture probably used its own optimized Huffman tables (common for pictures saved by editors and messaging apps). " +
                  "Try a reference photo from the same camera or app.");
        }

        progress?.Report(searchShare);
        var frame = survived.Frame;
        bool guessedLayout = refFile == null && frame == null;
        int n = decoded.McuCount;

        // Decoding from the true start or from a restart marker (which resets the DC predictors) gives exact DC values.
        bool exactDc = plan.StartsAtScan || entropy.RestartMarkers.Count > 0;
        if (!exactDc)
            CentreColours(decoded, used);
        double spread = LumaDcSpread(decoded, used);
        if (guessedLayout && used.Components[0].H * used.Components[0].V == 2)
        {
            var standard = StandardTables.LuminanceQuant;
            used = ChooseLumaArrangement(decoded, used, ScaleTable(standard, StandardScale(used, survived, spread)));
        }

        // MCUs after the decoded ones: none when the data decoded to its end, else counted past the damage.
        int after = decoded.Complete ? 0 : CountAfterDamage(entropy, used, decoded, cancellationToken);
        int lostBefore = plan.StartsAtScan ? 0 : plan.LostBytes;
        var (width, height, sizeNote) = ChooseSize(decoded, used, frame, refFile?.Frame, n + after,
            (double)entropy.Bytes.Length / (n + after), lostBefore);
        var (quant, quantNote) = refFile != null
            ? (used.ReferenceQuant!, $"Tables taken from {referenceName ?? "the reference photo"}.")
            : ResolveQuantization(used, survived, spread);

        cancellationToken.ThrowIfCancellationRequested();
        progress?.Report(0.95);
        byte[] result;
        int startOffset = entropy.ToSourceOffset((int)(decoded.StartBit / 8));
        if (plan.StartsAtScan)
        {
            // The true start: the image data can be kept byte for byte behind the rebuilt header, damage and all,
            // and the usual repair tools work on it.
            int interval = survived.RestartInterval ?? (entropy.RestartMarkers.Count > 0 ? decoded.FirstRestartMcus : 0);
            byte[] header = BuildHeader(used, quant, width, height, interval);
            result = [.. header, .. data.AsSpan(plan.DataStart, entropy.SourceEnd - plan.DataStart), 0xFF, Markers.EOI];
            notes.Add($"Decoded with {used.Description}." + (decoded.Complete ? "" : $" Decoding with these tables stops at about offset " +
                      $"{entropy.ToSourceOffset((int)(decoded.EndBit / 8)):N0}: the data after it is damaged."));
        }
        else
        {
            // The part before the readable data is grey; the readable data is kept bit for bit (damage and all, so
            // the usual repair tools work on it). Without restart markers, the first decoded MCU is written again
            // with the colour offsets, and the rest of the data continues from its DC values.
            if (!exactDc)
                FitColourOffsets(decoded, used, quant);
            int interval = entropy.RestartMarkers.Count > 0 ? survived.RestartInterval ?? decoded.FirstRestartMcus : 0;
            var frameMcus = new FrameHeader(Markers.SOF0, 8, width, height,
                used.Components.Select((comp, i) => new FrameComponent(comp.Id, i, comp.H, comp.V, comp.QuantId)).ToArray()).McuCount;
            int grey = Math.Max(0, frameMcus - n - after);
            int skip = 0;
            if (interval > 0)
                grey = (int)Math.Round((double)grey / interval) * interval; // the data starts a restart interval
            else
                skip = Math.Clamp(n + after - frameMcus, 0, n - 2); // more data than the picture holds: drop it from the start
            byte[] header = BuildHeader(used, quant, width, height, interval);
            byte[] scanData = SpliceScan(used, entropy, decoded, grey, skip, interval, exactDc);
            result = [.. header, .. scanData, 0xFF, Markers.EOI];
            notes.Add($"Decoded {n:N0} MCUs ({used.Description}) from file offset {startOffset:N0}" + (decoded.Complete
                ? " up to the end of the picture."
                : $" to about offset {entropy.ToSourceOffset((int)(decoded.EndBit / 8)):N0}, where the data is damaged; the rest is " +
                  "kept as it is, for the repair tools."));
            if (!exactDc)
            {
                notes.Add("The colour and brightness offsets were lost with the start of the image data; they were estimated from where the " +
                          "fewest pixels fall outside the valid colour range, starting from each channel's range centred at 128. " +
                          "Adjust them with the DC controls if needed.");
            }
        }

        notes.Add(sizeNote);
        notes.Add(quantNote);

        foreach (var image in MarkerScan.Run(data).Images)
        {
            if (plan.StopDjvu != null && image.SoiOffset > entropy.SourceEnd && image.Frame != null && image.EndMarker == Markers.EOI)
                notes.Add($"The file also holds a complete {image.Width}x{image.Height} picture at offset {image.SoiOffset:N0} " +
                          "(probably a preview or copy of the same photo); it was not encrypted.");
        }

        progress?.Report(1);
        return new RecoveryResult(result, notes);
    }

    private static string DescribeTried(SurvivingHeader survived)
    {
        string huffman = survived.Huffman.Count > 0 ? "the surviving and the standard Huffman tables" : "the standard Huffman tables";
        return survived.Frame != null || survived.Scan != null
            ? $"{huffman} and the surviving frame or scan header"
            : $"{huffman} and any of the standard layouts (4:2:0, 4:2:2, 4:4:4, 4:4:0 or greyscale)";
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

        public int MaxH => Components.Max(c => c.H);
        public int MaxV => Components.Max(c => c.V);
        public int McuWidth => 8 * MaxH;
        public int McuHeight => 8 * MaxV;

        /// <summary>Component index of each block of an MCU, in bit-stream order.</summary>
        public int[] BlockComponents => Components.SelectMany((c, i) => Enumerable.Repeat(i, c.H * c.V)).ToArray();

        /// <summary>The same layout with the luma blocks of an MCU arranged <paramref name="h"/> x <paramref name="v"/>.</summary>
        public Candidate WithLumaSampling(int h, int v, string name) => new()
        {
            Description = Description.Replace(h == 1 ? "4:2:2" : "4:4:0", name),
            Components = [Components[0] with { H = h, V = v }, .. Components[1..]],
            DcTables = DcTables,
            AcTables = AcTables,
        };

        /// <summary>
        /// Every layout the surviving header parts allow: the surviving frame header's sampling, or each standard
        /// one; for each Huffman table the scan needs, the surviving one (if any) and the standard one.
        /// </summary>
        public static List<Candidate> FromSurvivors(SurvivingHeader survived)
        {
            var layouts = new List<(string Name, ComponentSpec[] Components)>();
            var scan = survived.Scan;
            if (survived.Frame is { } frame)
            {
                // Frame and scan header: every component in one scan, as in nearly every baseline JPEG.
                var comps = frame.Components.Select(c =>
                {
                    int k = scan == null ? -1 : Array.FindIndex(scan, x => x.Id == c.Id);
                    int table = c.Index == 0 ? 0 : 1;
                    return new ComponentSpec(c.Id, c.H, c.V, c.QuantTableId, k >= 0 ? scan![k].DcId : table, k >= 0 ? scan![k].AcId : table);
                }).ToArray();
                layouts.Add(("the sampling of the surviving frame header", comps));
            }
            else
            {
                foreach (var (name, sampling) in StandardSamplings)
                {
                    if (scan != null && scan.Length != sampling.Length)
                        continue;
                    var comps = sampling.Select((hv, i) => new ComponentSpec(
                        scan?[i].Id ?? i + 1, hv.H, hv.V, i == 0 ? 0 : 1,
                        scan?[i].DcId ?? (i == 0 ? 0 : 1), scan?[i].AcId ?? (i == 0 ? 0 : 1))).ToArray();
                    layouts.Add((name, comps));
                }
            }

            var candidates = new List<Candidate>();
            foreach (var (name, comps) in layouts)
            {
                // Huffman tables the scan uses: (class, id) and whether the first (luma) component uses it.
                var slots = comps.SelectMany((c, i) => new[] { (Class: 0, Id: c.DcId, Luma: i == 0), (Class: 1, Id: c.AcId, Luma: i == 0) })
                    .GroupBy(s => (s.Class, s.Id))
                    .Select(g => (g.Key.Class, g.Key.Id, Luma: g.Any(s => s.Luma)))
                    .ToArray();
                var options = slots.Select(s =>
                {
                    var standard = Standard(s.Class, s.Id, s.Luma);
                    return survived.Huffman.TryGetValue((s.Class, s.Id), out var found)
                        ? new[] { (Table: found, Standard: false), (Table: standard, Standard: true) }
                        : new[] { (Table: standard, Standard: true) };
                }).ToArray();

                // Every combination, the ones with the most surviving tables first.
                var combinations = new List<(HuffmanTable Table, bool Standard)[]> { Array.Empty<(HuffmanTable Table, bool Standard)>() };
                foreach (var option in options)
                    combinations = combinations.SelectMany(c => option.Select(o => c.Append(o).ToArray())).ToList();
                foreach (var combination in combinations.OrderBy(c => c.Count(t => t.Standard)).Take(MaxHuffmanCombinations))
                {
                    var dc = new Dictionary<int, HuffmanTable>();
                    var ac = new Dictionary<int, HuffmanTable>();
                    for (int k = 0; k < slots.Length; k++)
                        (slots[k].Class == 0 ? dc : ac)[slots[k].Id] = combination[k].Table;

                    int standardCount = combination.Count(t => t.Standard);
                    string tables = standardCount == 0 ? "the surviving Huffman tables"
                        : standardCount == slots.Length ? "standard Huffman tables"
                        : "the surviving Huffman tables with the standard ones for " + string.Join(", ",
                            slots.Where((_, k) => combination[k].Standard).Select(s => $"{(s.Class == 0 ? "DC" : "AC")} {s.Id}"));
                    candidates.Add(new Candidate { Description = $"{tables}, {name}", Components = comps, DcTables = dc, AcTables = ac });
                }
            }

            return candidates;
        }

        private static readonly (string Name, (int H, int V)[] Sampling)[] StandardSamplings =
        [
            ("4:2:0", [(2, 2), (1, 1), (1, 1)]),
            ("4:2:2", [(2, 1), (1, 1), (1, 1)]),
            ("4:4:4", [(1, 1), (1, 1), (1, 1)]),
            ("4:4:0", [(1, 2), (1, 1), (1, 1)]),
            ("greyscale", [(1, 1)]),
        ];

        private static HuffmanTable Standard(int tableClass, int id, bool luma) => (tableClass, luma) switch
        {
            (0, true) => new(0, id, StandardTables.DcLuminanceCounts, StandardTables.DcSymbols),
            (0, false) => new(0, id, StandardTables.DcChrominanceCounts, StandardTables.DcSymbols),
            (_, true) => new(1, id, StandardTables.AcLuminanceCounts, StandardTables.AcLuminanceSymbols),
            _ => new(1, id, StandardTables.AcChrominanceCounts, StandardTables.AcChrominanceSymbols),
        };

        public static Candidate FromReference(JpegFile file, string name)
        {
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
            };
        }
    }

    // ---- Decoding --------------------------------------------------------------------------------------------------

    /// <param name="Coefficients">MCU-major, block, natural order; DC absolute (relative to the start values).</param>
    /// <param name="EndBit">Where decoding ended (at the end of the data, or at the MCU that could not be decoded).</param>
    /// <param name="Complete">True if the data decoded without an error up to its end (or up to the frame's last MCU).</param>
    /// <param name="FirstRestartMcus">MCUs decoded before the first restart marker after the start (the restart interval).</param>
    /// <param name="McuStarts">Where each decoded MCU starts (bits).</param>
    private sealed record Decoded(short[] Coefficients, int McuCount, long StartBit, long EndBit, bool Complete, int FirstRestartMcus,
                                  long[] McuStarts);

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

    /// <summary>
    /// Tries the candidates in order. With the start known, each decodes from the first bit; otherwise every start
    /// position that decodes <see cref="SyncMcus"/> MCUs is followed. The first that decodes cleanly to the end wins.
    /// If none does (damaged image data), the one that got furthest is used when that can't be chance: it decoded
    /// at least <see cref="SyncMcus"/> MCUs and half the data, or at least 2,000 MCUs and four times as far as any other.
    /// </summary>
    /// <param name="report">Receives the candidate's index and the share of its search done, 0..1.</param>
    private static (Decoded? Decoded, Candidate? Used) FindLayout(EntropyData entropy, RecoveryPlan plan, List<Candidate> candidates,
                                                                 Action<int, double> report, CancellationToken cancellationToken)
    {
        var reader = new BitReader(entropy.Bytes);
        long[] restarts = entropy.RestartMarkers.Select(m => (long)m.ByteOffset * 8).ToArray();
        int maxMcus = plan.StartsAtScan && plan.Survived.Frame is { } frame ? frame.McuCount : int.MaxValue;
        long syncBits = plan.Kind == RecoveryKind.StartSearched ? SearchedStartSyncBits : SyncSearchBits;

        Decoded? best = null;
        Candidate? bestCandidate = null;
        long secondBits = 0; // furthest decode with a different bit-stream layout (4:2:2 and 4:4:0 read the same bits)
        for (int i = 0; i < candidates.Count; i++)
        {
            var candidate = candidates[i];
            int index = i;
            var decoder = new BlockDecoder(candidate);

            // At the true start, or at a restart marker (which resets the decoder), the data can be decoded exactly.
            IEnumerable<long> starts = plan.StartsAtScan ? new long[] { 0 }
                : restarts.Length > 0 ? new[] { restarts[0] }
                : FindStartCandidates(reader, decoder, syncBits, done => report(index, 0.8 * done), cancellationToken);
            report(index, 0.8);
            foreach (long start in starts)
            {
                var decoded = DecodeToEnd(reader, decoder, start, restarts, maxMcus, cancellationToken);
                if (decoded == null)
                    continue;
                if (decoded.Complete)
                    return (decoded, candidate);

                long bits = decoded.EndBit - decoded.StartBit;
                if (best == null || bits > best.EndBit - best.StartBit)
                {
                    if (best != null && !SameStream(bestCandidate!, candidate))
                        secondBits = Math.Max(secondBits, best.EndBit - best.StartBit);
                    best = decoded;
                    bestCandidate = candidate;
                }
                else if (!SameStream(bestCandidate!, candidate))
                {
                    secondBits = Math.Max(secondBits, bits);
                }
            }
        }

        if (best != null)
        {
            // at least as many MCUs as a searched start must decode: a start at a restart marker isn't searched, and
            // random bytes that happen to hold FF D0–D7 decode a hundred MCUs or so from there
            long bits = best.EndBit - best.StartBit;
            if (best.McuCount >= SyncMcus && (bits >= reader.Length / 2 || (best.McuCount >= 2000 && bits >= 4 * secondBits)))
                return (best, bestCandidate);
        }

        return (null, null);
    }

    /// <summary>True if the two candidates read the bits the same way (same Huffman tables for each block of an MCU).</summary>
    private static bool SameStream(Candidate a, Candidate b)
    {
        var x = a.BlockComponents;
        var y = b.BlockComponents;
        if (x.Length != y.Length)
            return false;
        for (int i = 0; i < x.Length; i++)
        {
            var ca = a.Components[x[i]];
            var cb = b.Components[y[i]];
            if (!SameTable(a.DcTables[ca.DcId], b.DcTables[cb.DcId]) || !SameTable(a.AcTables[ca.AcId], b.AcTables[cb.AcId]))
                return false;
        }

        return true;
    }

    private static bool SameTable(HuffmanTable a, HuffmanTable b) =>
        ReferenceEquals(a, b) || (a.Counts.SequenceEqual(b.Counts) && a.Symbols.SequenceEqual(b.Symbols));

    /// <summary>
    /// Start positions (bits) that decode <see cref="SyncMcus"/> MCUs without an error. A start that reaches an MCU
    /// boundary another start already passed would decode the same from there, so it is skipped.
    /// </summary>
    private static List<long> FindStartCandidates(BitReader reader, BlockDecoder decoder, long searchBits, Action<double> report,
                                                  CancellationToken cancellationToken)
    {
        var found = new List<long>();
        var seen = new HashSet<long>();
        var visited = new List<long>(SyncMcus);
        var predictors = new int[4];
        long limit = Math.Min(searchBits, reader.Length);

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
            {
                found.Add(start);

                // Later starts in the window that join this path would only find it again further on.
                while (reader.Position < limit && seen.Add(reader.Position) && decoder.DecodeMcu(reader, predictors, default))
                {
                }
            }
        }

        return found;
    }

    /// <summary>
    /// Decodes from <paramref name="start"/> until the data ends, <paramref name="maxMcus"/> MCUs are decoded, or an MCU
    /// can't be decoded; null if fewer than 16 MCUs decoded.
    /// </summary>
    private static Decoded? DecodeToEnd(BitReader reader, BlockDecoder decoder, long start, long[] restarts, int maxMcus,
                                        CancellationToken cancellationToken)
    {
        int per = decoder.Blocks * 64;
        var coefficients = new short[per * 4096];
        var predictors = new int[4];
        int count = 0, next = 0, firstRestart = -1;
        bool complete = false;
        var starts = new long[4096];
        long mcuStart = start;
        reader.Position = start;
        while (next < restarts.Length && restarts[next] <= start)
            next++;

        while (true)
        {
            // Restart markers come after the last MCU of an interval, padded to a byte boundary.
            if (next < restarts.Length && reader.Position > restarts[next] - 8)
            {
                if (reader.Position > restarts[next])
                {
                    count--; // the last MCU ran into the marker: it was damaged
                    break;
                }

                if (firstRestart < 0)
                    firstRestart = count;
                reader.Position = restarts[next++];
                Array.Clear(predictors);
            }

            mcuStart = reader.Position;
            if (count >= maxMcus || reader.Length - reader.Position < 8)
            {
                complete = true;
                break;
            }

            if ((long)(count + 1) * per > coefficients.Length)
            {
                cancellationToken.ThrowIfCancellationRequested();
                Array.Resize(ref coefficients, coefficients.Length * 2);
                Array.Resize(ref starts, starts.Length * 2);
            }

            starts[count] = mcuStart;
            if (!decoder.DecodeMcu(reader, predictors, coefficients.AsSpan(count * per, per)))
                break;
            count++;
        }

        return count < 16 ? null : new Decoded(coefficients, count, start, mcuStart, complete, Math.Max(0, firstRestart), starts);
    }

    /// <summary>
    /// MCUs in the data after the damage where decoding stopped: after each damaged spot, decoding picks up again at
    /// the next restart marker or at the first position that decodes <see cref="SyncMcus"/> MCUs. MCUs inside the
    /// damage itself can't be counted; where nothing decodes any more, the rest is estimated from its size.
    /// </summary>
    private static int CountAfterDamage(EntropyData entropy, Candidate candidate, Decoded d, CancellationToken cancellationToken)
    {
        var reader = new BitReader(entropy.Bytes);
        var decoder = new BlockDecoder(candidate);
        long[] restarts = entropy.RestartMarkers.Select(m => (long)m.ByteOffset * 8).ToArray();
        var predictors = new int[4];
        double bitsPerMcu = (double)Math.Max(1, d.EndBit - d.StartBit) / d.McuCount;
        long from = d.EndBit;
        int count = 0;
        for (int stretch = 0; stretch < 1000 && reader.Length - from >= 8 * 64; stretch++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            long start = restarts.FirstOrDefault(r => r > from, -1);
            if (start < 0 || start - from > SyncSearchBits)
            {
                start = -1;
                for (long s = from + 1; s < Math.Min(from + SyncSearchBits, reader.Length) && start < 0; s++)
                {
                    reader.Position = s;
                    Array.Clear(predictors);
                    int m = 0;
                    while (m < SyncMcus && decoder.DecodeMcu(reader, predictors, default))
                        m++;
                    if (m == SyncMcus)
                        start = s;
                }
            }

            if (start < 0)
                break;

            // Count from there to the end or the next damage.
            reader.Position = start;
            Array.Clear(predictors);
            int next = Array.FindIndex(restarts, r => r > start);
            if (next < 0)
                next = restarts.Length;
            long mcuStart = start;
            while (true)
            {
                if (next < restarts.Length && reader.Position > restarts[next] - 8)
                {
                    if (reader.Position > restarts[next])
                        break;
                    reader.Position = restarts[next++];
                    Array.Clear(predictors);
                }

                mcuStart = reader.Position;
                if (reader.Length - reader.Position < 8 || !decoder.DecodeMcu(reader, predictors, default))
                    break;
                count++;
            }

            from = Math.Max(mcuStart, start + 1);
        }

        if (reader.Length - from >= 8 * 64)
            count += (int)Math.Round((reader.Length - from) / bitsPerMcu);
        return count;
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

    /// <param name="dataMcus">MCUs in the readable data (decoded, plus an estimate for damaged data after them).</param>
    /// <param name="lostBytes">Bytes before the readable data that may have held image data (0 when it starts at the scan).</param>
    private static (int Width, int Height, string Note) ChooseSize(
        Decoded d, Candidate c, FrameHeader? survivedFrame, FrameHeader? referenceFrame, int dataMcus, double bytesPerMcu, int lostBytes)
    {
        if (survivedFrame != null)
            return (survivedFrame.Width, survivedFrame.Height, $"Picture size {survivedFrame.Width}x{survivedFrame.Height} from the surviving frame header.");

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

        if (referenceFrame != null)
        {
            // Same camera: the reference's size, or rotated if the picture was taken the other way round.
            int across = (referenceFrame.Width + mcuW - 1) / mcuW;
            int rotated = (referenceFrame.Height + mcuW - 1) / mcuW;
            bool useRotated = rotated <= maxWidth && rotated != across && RowMismatch(top, bottom, rotated) < RowMismatch(top, bottom, across);
            int w = useRotated ? rotated : across;
            if (w <= maxWidth && RowMismatch(top, bottom, w) <= bestScore * 1.5)
            {
                int width = useRotated ? referenceFrame.Height : referenceFrame.Width;
                int height = useRotated ? referenceFrame.Width : referenceFrame.Height;
                height = Math.Max(height, (dataMcus + w - 1) / w * mcuH);
                return (width, height, $"Picture size {width}x{height} from the reference photo" + (useRotated ? " (rotated)." : "."));
            }
        }

        int widthPx = best * mcuW;
        int minRows = (dataMcus + best - 1) / best;
        if (lostBytes <= 0)
        {
            // A few MCUs over whole rows are usually garbage, decoded before the decoder fell into step or in damage.
            int fullRows = dataMcus % best <= Math.Max(2, best / 10) && dataMcus >= best ? dataMcus / best : minRows;
            int h = Math.Clamp(fullRows, 1, 65535 / mcuH) * mcuH;
            return (widthPx, h, $"Picture width {widthPx} px found from the image data; height {h} px from the amount of image data " +
                                "(the true height may be a few pixels less).");
        }

        // Height: the lost MCUs are estimated from the lost bytes (part of them was the header), then snapped to a
        // common aspect ratio if one is close.
        double expectedTotal = dataMcus + 0.8 * lostBytes / bytesPerMcu;
        int rows = (int)Math.Ceiling(expectedTotal / best);
        string how = "estimated from the size of the unreadable part";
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
                how = "a common aspect ratio close to the estimate from the size of the unreadable part";
            }
        }

        rows = Math.Clamp(Math.Max(rows, minRows), 1, 65535 / mcuH);
        int lostRows = rows - minRows;
        return (widthPx, rows * mcuH,
            $"Picture width {widthPx} px found from the image data; height {rows * mcuH} px is a guess ({how}). " +
            (lostRows > 0 ? $"The top {lostRows * mcuH} px or so were in the unreadable part and are shown grey." : ""));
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

    /// <summary>
    /// The factor for the standard tables: like the surviving quantization tables (mean log ratio to the standard
    /// table of the same kind), or, if none survived, from the contrast (<see cref="RangeScale"/>).
    /// </summary>
    private static double StandardScale(Candidate c, SurvivingHeader survived, double spread)
    {
        double logSum = 0;
        int count = 0;
        foreach (var (id, table) in survived.Quant)
        {
            if (!c.Components.Any(comp => comp.QuantId == id))
                continue;
            var standard = c.Components[0].QuantId == id ? StandardTables.LuminanceQuant : StandardTables.ChrominanceQuant;
            for (int k = 0; k < 64; k++)
                logSum += Math.Log((double)table[k] / standard[k]);
            count += 64;
        }

        return count > 0 ? Math.Exp(logSum / count) : RangeScale(StandardTables.LuminanceQuant, spread);
    }

    /// <summary>
    /// The quantization table of each component: the surviving one, else the standard one (luma for the first
    /// component, chroma for the others) scaled by <see cref="StandardScale"/>.
    /// </summary>
    private static (Dictionary<int, ushort[]> Tables, string Note) ResolveQuantization(Candidate c, SurvivingHeader survived, double spread)
    {
        double scale = StandardScale(c, survived, spread);
        var tables = new Dictionary<int, ushort[]>();
        int guessed = 0;
        foreach (var (comp, index) in c.Components.Select((comp, i) => (comp, i)))
        {
            if (tables.ContainsKey(comp.QuantId))
                continue;
            if (survived.Quant.TryGetValue(comp.QuantId, out var table))
            {
                tables[comp.QuantId] = table;
                continue;
            }

            tables[comp.QuantId] = ScaleTable(index == 0 ? StandardTables.LuminanceQuant : StandardTables.ChrominanceQuant, scale);
            guessed++;
        }

        string note = guessed == 0
            ? "The surviving quantization tables were used."
            : guessed < tables.Count
                ? "Some quantization tables were missing; they were guessed: the standard tables, scaled like the surviving ones. " +
                  "Colours and contrast may be a little off."
                : "The quantization tables were guessed: the standard tables, scaled to a natural contrast. " +
                  "Brightness, contrast and fine texture may be a little off. " +
                  "For exact tables and picture size, use a reference photo from the same camera, taken with the same settings.";
        return (tables, note);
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

    // ---- Rebuilt scan ------------------------------------------------------------------------------------------------

    /// <summary>
    /// The scan for data decoded from the middle: <paramref name="grey"/> empty MCUs (grey), then the readable data
    /// bit for bit, with restart markers written again where it had them. Unless the DC values are exact, the first
    /// decoded MCU kept (after <paramref name="skip"/> dropped ones) is encoded again, with the colour offsets
    /// applied, and the data is copied from the next one, so its DC differences continue from the new values.
    /// </summary>
    private static byte[] SpliceScan(Candidate c, EntropyData entropy, Decoded d, int grey, int skip, int interval, bool exactDc)
    {
        var blocks = c.BlockComponents;
        var dc = blocks.Select(i => c.DcTables[c.Components[i].DcId]).ToArray();
        var ac = blocks.Select(i => c.AcTables[c.Components[i].AcId]).ToArray();
        var writer = new BitWriter(entropy.Bytes.Length + 1024 + grey);
        var predictors = new int[c.Components.Length];
        var empty = new short[64];
        int marker = 0;

        void Restart()
        {
            writer.FlushWithOnes();
            writer.WriteMarker((byte)(Markers.RST0 + (marker++ & 7)));
            Array.Clear(predictors);
        }

        for (int m = 0; m < grey; m++)
        {
            if (interval > 0 && m > 0 && m % interval == 0)
                Restart();
            for (int b = 0; b < blocks.Length; b++)
                EncodeBlock(writer, dc[b], ac[b], empty, ref predictors[blocks[b]]);
        }

        if (interval > 0 && grey > 0)
            Restart();

        long from = d.StartBit;
        if (!exactDc)
        {
            int at = skip * blocks.Length * 64;
            for (int b = 0; b < blocks.Length; b++)
                EncodeBlock(writer, dc[b], ac[b], d.Coefficients.AsSpan(at + b * 64, 64), ref predictors[blocks[b]]);
            from = d.McuStarts[skip + 1];
        }

        var reader = new BitReader(entropy.Bytes);
        foreach (var restart in entropy.RestartMarkers)
        {
            long at = (long)restart.ByteOffset * 8;
            if (at <= from)
                continue;
            CopyBits(reader, writer, from, at);
            Restart();
            from = at;
        }

        CopyBits(reader, writer, from, reader.Length);
        writer.FlushWithOnes();
        return writer.ToArray();
    }

    private static void CopyBits(BitReader reader, BitWriter writer, long from, long to)
    {
        reader.Position = from;
        for (long left = to - from; left > 0;)
        {
            int count = (int)Math.Min(16, left);
            writer.Write(reader.ReadBits(count), count);
            left -= count;
        }
    }

    private static void EncodeBlock(BitWriter writer, HuffmanTable dc, HuffmanTable ac, ReadOnlySpan<short> block, ref int predictor)
    {
        int value = Math.Clamp((int)block[0], -2047, 2047);
        int diff = value - predictor;
        predictor = value;
        int size = BitSize(diff);
        Emit(writer, dc, size);
        writer.Write(diff < 0 ? diff - 1 : diff, size);

        var zigzag = ZigZag.ToNatural;
        int run = 0;
        for (int k = 1; k < 64; k++)
        {
            int v = block[zigzag[k]];
            if (v == 0)
            {
                run++;
                continue;
            }

            for (; run > 15; run -= 16)
                Emit(writer, ac, 0xF0);
            size = BitSize(v);
            Emit(writer, ac, (run << 4) | size);
            writer.Write(v < 0 ? v - 1 : v, size);
            run = 0;
        }

        if (run > 0)
            Emit(writer, ac, 0x00);
    }

    private static int BitSize(int value) => value == 0 ? 0 : 32 - System.Numerics.BitOperations.LeadingZeroCount((uint)Math.Abs(value));

    private static void Emit(BitWriter writer, HuffmanTable table, int symbol)
    {
        if (!table.TryGetCode(symbol, out int code, out int length))
            throw new JpegEncodeException($"Symbol 0x{symbol:X2} is not in {(table.TableClass == 0 ? "DC" : "AC")} Huffman table {table.Id}.");
        writer.Write(code, length);
    }

    // ---- Header ------------------------------------------------------------------------------------------------------

    /// <param name="restartInterval">MCUs between restart markers; 0 for none.</param>
    private static byte[] BuildHeader(Candidate c, Dictionary<int, ushort[]> quant, int width, int height, int restartInterval)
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

        if (restartInterval > 0)
            AddSegment(bytes, Markers.DRI, [(byte)(restartInterval >> 8), (byte)restartInterval]);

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
