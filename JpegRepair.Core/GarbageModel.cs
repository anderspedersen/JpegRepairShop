using System.Text;

namespace JpegRepair.Core;

/// <summary>
/// Estimates, for every MCU of the scan as decoded, the probability that it is garbage: data decoded
/// while the decoder was out of step (after bit flips or lost bytes), which belongs nowhere in the picture.
/// Fix all uses it to price edits: removing real MCUs, or cutting between two real stream neighbours, is
/// expensive; next to garbage it is not.
/// </summary>
/// <remarks>
/// <para>The model is a gradient-boosted tree ensemble (scikit-learn <c>HistGradientBoostingClassifier</c>),
/// trained on simulated bit-flip and lost-data damage of ~70 camera pictures, with the labels taken from the
/// true layouts; it is stored as data (<c>GarbageModel.bin</c>, an embedded resource) and evaluated here.</para>
/// <para>The features per stream MCU (the order is the model's, read from the file):</para>
/// <list type="bullet">
/// <item>per component (Y, Cb, Cr; mean over the component's blocks): DC, number of non-zero AC, Σ|AC|,
/// max |AC| (over blocks), high-frequency (row + column ≥ 7) and low-frequency (≤ 2) sums, highest row +
/// column of a non-zero AC, first row/column energy, |DC|. Missing components (grey pictures) are NaN.</item>
/// <item>bit length, decode status, spread of the Y blocks' DC, |ΔDC| (Y) to the previous and next MCU of
/// the stream;</item>
/// <item>pixel edges of the MCU as decoded in place (stream MCU i at position i): mean grey step across
/// its left, top, right and bottom edge, mean horizontal step inside, standard deviation, share of clipped
/// pixels, mean; ruggedness (mean edge step / (inside + 2)) and window means over ±3 stream MCUs of
/// ruggedness, AC count and bits;</item>
/// <item>derived: bits relative to the picture's median, edges relative to the inside, most values divided by
/// (the picture's median + 1), and the number of edges more than 3× the inside.</item>
/// </list>
/// <para>Raw features are rounded to 3 decimals, as in training.</para>
/// </remarks>
internal sealed class GarbageModel
{
    private readonly string[] _features;
    private readonly double _baseline;
    private readonly Node[][] _trees;

    private readonly record struct Node(short Feature, double Threshold, short Left, short Right, bool MissingLeft, double Value);

    private GarbageModel(string[] features, double baseline, Node[][] trees)
    {
        _features = features;
        _baseline = baseline;
        _trees = trees;
    }

    private static GarbageModel? _default;

    /// <summary>The model shipped with the library (embedded resource), or null if it is missing.</summary>
    public static GarbageModel? Default
    {
        get
        {
            if (_default != null) return _default;
            var asm = typeof(GarbageModel).Assembly;
            var name = asm.GetManifestResourceNames().FirstOrDefault(n => n.EndsWith("GarbageModel.bin", StringComparison.Ordinal));
            if (name == null) return null;
            using var s = asm.GetManifestResourceStream(name)!;
            return _default = Load(s);
        }
    }

    public static GarbageModel Load(Stream stream)
    {
        using var r = new BinaryReader(stream, Encoding.UTF8, leaveOpen: true);
        if (new string(r.ReadChars(4)) != "GMB1") throw new InvalidDataException("Not a garbage model.");
        int nf = r.ReadInt32(), nt = r.ReadInt32();
        double baseline = r.ReadDouble();
        var features = new string[nf];
        for (int i = 0; i < nf; i++) features[i] = Encoding.UTF8.GetString(r.ReadBytes(r.ReadByte()));
        var trees = new Node[nt][];
        for (int t = 0; t < nt; t++)
        {
            var nodes = new Node[r.ReadInt32()];
            for (int n = 0; n < nodes.Length; n++)
                nodes[n] = new Node(r.ReadInt16(), r.ReadDouble(), r.ReadInt16(), r.ReadInt16(), r.ReadByte() != 0, r.ReadDouble());
            trees[t] = nodes;
        }
        return new GarbageModel(features, baseline, trees);
    }

    /// <summary>Garbage probability per stream MCU of <paramref name="doc"/> as decoded (before any edit).</summary>
    public float[] Predict(JpegDocument doc)
    {
        var columns = Features(doc);
        int n = doc.Count;
        var map = new float[_features.Length][];
        for (int f = 0; f < _features.Length; f++)
            map[f] = columns.TryGetValue(_features[f], out var col) ? col : Nan(n);
        var p = new float[n];
        var x = new float[_features.Length];
        for (int i = 0; i < n; i++)
        {
            for (int f = 0; f < x.Length; f++) x[f] = map[f][i];
            double raw = _baseline;
            foreach (var tree in _trees)
            {
                int k = 0;
                while (tree[k].Feature >= 0)
                {
                    float v = x[tree[k].Feature];
                    k = float.IsNaN(v) ? (tree[k].MissingLeft ? tree[k].Left : tree[k].Right)
                        : v <= tree[k].Threshold ? tree[k].Left : tree[k].Right;
                }
                raw += tree[k].Value;
            }
            p[i] = (float)(1 / (1 + Math.Exp(-raw)));
        }
        return p;
    }

    private static float[] Nan(int n)
    {
        var a = new float[n];
        Array.Fill(a, float.NaN);
        return a;
    }

    private static float R3(double v) => (float)Math.Round(v, 3, MidpointRounding.ToEven);

    /// <summary>The model's input columns by name (raw columns rounded as in training, derived ones as in training).</summary>
    internal static Dictionary<string, float[]> Features(JpegDocument doc)
    {
        int dn = doc.Count;
        var blocks = doc.Layout.Blocks;
        int nb = blocks.Count;
        int nc = nb == 0 ? 1 : blocks.Max(b => b.ComponentIndex) + 1;
        nc = Math.Min(nc, 3);
        string[] names = { "dc", "nz", "sabs", "max", "hi", "lo", "last", "axis", "adc" };
        const int F = 9;
        var comp = new double[nc * F][];
        for (int k = 0; k < comp.Length; k++) comp[k] = new double[dn];
        var bits = new double[dn]; var status = new double[dn]; var yspread = new double[dn];
        var per = new double[nc, F]; var cnt = new int[nc];

        for (int i = 0; i < dn; i++)
        {
            var co = doc.GetCoefficients(i);
            Array.Clear(per); Array.Clear(cnt);
            double ymin = double.MaxValue, ymax = double.MinValue;
            for (int b = 0; b < nb; b++)
            {
                int c = blocks[b].ComponentIndex;
                if (c >= nc) continue;
                cnt[c]++;
                int o = b * 64;
                double dc = co.Length > o ? co[o] : 0;
                int nz = 0, last = 0; double sabs = 0, mx = 0, hi = 0, lo = 0, axis = 0;
                if (co.Length >= o + 64)
                    for (int k = 1; k < 64; k++)
                    {
                        int v = Math.Abs((int)co[o + k]);
                        if (v == 0) continue;
                        int r = k / 8, cc = k % 8;
                        nz++; sabs += v; mx = Math.Max(mx, v); last = Math.Max(last, r + cc);
                        if (r + cc >= 7) hi += v; else if (r + cc <= 2) lo += v;
                        if (r == 0) axis += v;
                        if (cc == 0) axis += v;
                    }
                per[c, 0] += dc; per[c, 1] += nz; per[c, 2] += sabs; per[c, 3] = Math.Max(per[c, 3], mx);
                per[c, 4] += hi; per[c, 5] += lo; per[c, 6] += last; per[c, 7] += axis; per[c, 8] += Math.Abs(dc);
                if (c == 0) { ymin = Math.Min(ymin, dc); ymax = Math.Max(ymax, dc); }
            }
            for (int c = 0; c < nc; c++)
                for (int f = 0; f < F; f++)
                    comp[c * F + f][i] = (float)(f == 3 ? per[c, f] : per[c, f] / Math.Max(1, cnt[c]));
            var e = doc[i];
            bits[i] = e.BitLength; status[i] = (int)e.Status;
            yspread[i] = (float)(nb > 0 && ymax > ymin ? ymax - ymin : 0);
        }

        // pixel edges, stream MCU i at position i
        var fr = doc.Frame;
        int W = fr.McusPerRow, mw = fr.McuWidth, mh = fr.McuHeight, pw = fr.Width, ph = fr.Height;
        var px = doc.Pixels;
        int stride = pw * 4;
        float G(int x, int y)
        {
            x = Math.Clamp(x, 0, pw - 1); y = Math.Clamp(y, 0, ph - 1);
            int o = y * stride + x * 4;
            return (px[o] + px[o + 1] + px[o + 2]) / 3f;
        }
        const int PF = 8;
        var pf = new float[PF][];
        for (int k = 0; k < PF; k++) pf[k] = new float[dn];
        for (int i = 0; i < Math.Min(dn, fr.McuCount); i++)
        {
            int x0 = (i % W) * mw, y0 = (i / W) * mh;
            if (x0 >= pw || y0 >= ph) continue;
            float sL = 0, sT = 0, sR = 0, sB = 0, inn = 0, sum = 0, sq = 0, clip = 0;
            int nI = 0;
            for (int k = 0; k < mh; k++)
            {
                int yy = y0 + k;
                if (x0 > 0) sL += Math.Abs(G(x0, yy) - G(x0 - 1, yy));
                if (x0 + mw < pw) sR += Math.Abs(G(x0 + mw - 1, yy) - G(x0 + mw, yy));
            }
            for (int k = 0; k < mw; k++)
            {
                int xx = x0 + k;
                if (y0 > 0) sT += Math.Abs(G(xx, y0) - G(xx, y0 - 1));
                if (y0 + mh < ph) sB += Math.Abs(G(xx, y0 + mh - 1) - G(xx, y0 + mh));
            }
            for (int yy = y0; yy < y0 + mh; yy++)
                for (int xx = x0; xx < x0 + mw; xx++)
                {
                    float g = G(xx, yy);
                    sum += g; sq += g * g;
                    if (g < 2 || g > 253) clip++;
                    if (xx + 1 < x0 + mw) { inn += Math.Abs(g - G(xx + 1, yy)); nI++; }
                }
            int n = mw * mh;
            float mean = sum / n;
            inn /= Math.Max(1, nI);
            pf[0][i] = sL / mh; pf[1][i] = sT / mw; pf[2][i] = sR / mh; pf[3][i] = sB / mw; pf[4][i] = inn;
            pf[5][i] = MathF.Sqrt(Math.Max(0, sq / n - mean * mean)); pf[6][i] = clip / n; pf[7][i] = mean;
        }
        var rug = new float[dn];
        for (int i = 0; i < dn; i++) rug[i] = (pf[0][i] + pf[1][i] + pf[2][i] + pf[3][i]) / 4 / (pf[4][i] + 2);

        var cols = new Dictionary<string, float[]>();
        float[] Col(string name) { var a = new float[dn]; cols[name] = a; return a; }
        for (int c = 0; c < nc; c++)
            for (int f = 0; f < F; f++)
            {
                var a = Col($"c{c}_{names[f]}");
                for (int i = 0; i < dn; i++) a[i] = R3(comp[c * F + f][i]);
            }
        var aBits = Col("bits"); var aStatus = Col("status"); var aSpread = Col("yspread");
        var aPrev = Col("ddc_prev"); var aNext = Col("ddc_next");
        for (int i = 0; i < dn; i++)
        {
            aBits[i] = R3(bits[i]); aStatus[i] = R3(status[i]); aSpread[i] = R3(yspread[i]);
            double dcY = (float)comp[0][i];
            aPrev[i] = R3(i > 0 ? Math.Abs((float)dcY - (float)comp[0][i - 1]) : 0);
            aNext[i] = R3(i + 1 < dn ? Math.Abs((float)dcY - (float)comp[0][i + 1]) : 0);
        }
        string[] pnames = { "eL", "eT", "eR", "eB", "inside", "std", "clip", "mean" };
        for (int k = 0; k < PF; k++)
        {
            var a = Col(pnames[k]);
            for (int i = 0; i < dn; i++) a[i] = R3(pf[k][i]);
        }
        var aRug = Col("rug"); var aRugW = Col("rug_w3"); var aNzW = Col("nz_w3"); var aBitsW = Col("bits_w3");
        for (int i = 0; i < dn; i++)
        {
            float rw = 0, nzw = 0, bw = 0; int cw = 0;
            for (int j = Math.Max(0, i - 3); j <= Math.Min(dn - 1, i + 3); j++)
            {
                if (j == i) continue;
                rw += rug[j]; nzw += (float)comp[1][j]; bw += (float)bits[j]; cw++;
            }
            aRug[i] = R3(rug[i]);
            aRugW[i] = R3(cw > 0 ? rw / cw : 0); aNzW[i] = R3(cw > 0 ? nzw / cw : 0); aBitsW[i] = R3(cw > 0 ? bw / cw : 0);
        }

        // derived (as feat.py: computed in double from the rounded columns, then float)
        double medBits = Median(cols["bits"]);
        var bitsRel = Col("bits_rel"); var bitswRel = Col("bitsw_rel");
        for (int i = 0; i < dn; i++) { bitsRel[i] = (float)(aBits[i] / medBits); bitswRel[i] = (float)(aBitsW[i] / medBits); }
        foreach (var e in new[] { "eL", "eT", "eR", "eB" })
        {
            var src = cols[e]; var ins = cols["inside"]; var a = Col(e + "_r");
            for (int i = 0; i < dn; i++) a[i] = (float)(src[i] / ((double)ins[i] + 2));
        }
        var norm = new List<string>();
        for (int c = 0; c < nc; c++)
            foreach (var f in names) if (f != "dc") norm.Add($"c{c}_{f}");
        norm.AddRange(new[] { "nz_w3", "rug", "rug_w3", "inside", "std", "ddc_prev", "ddc_next", "yspread" });
        foreach (var name in norm)
        {
            var src = cols[name]; double med = Median(src) + 1; var a = Col(name + "_n");
            for (int i = 0; i < dn; i++) a[i] = (float)(src[i] / med);
        }
        var nrug = Col("nrug");
        for (int i = 0; i < dn; i++)
            nrug[i] = (cols["eL_r"][i] > 3 ? 1 : 0) + (cols["eT_r"][i] > 3 ? 1 : 0) + (cols["eR_r"][i] > 3 ? 1 : 0) + (cols["eB_r"][i] > 3 ? 1 : 0);
        return cols;
    }

    private static double Median(float[] a)
    {
        if (a.Length == 0) return 0;
        var s = a.Select(v => (double)v).ToArray();
        Array.Sort(s);
        int m = s.Length / 2;
        return s.Length % 2 == 1 ? s[m] : (s[m - 1] + s[m]) / 2;
    }
}
