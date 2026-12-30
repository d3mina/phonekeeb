using System.Buffers;
using System.IO.Compression;
using System.Numerics;
using System.Text;
using System.Text.RegularExpressions;

namespace QType.Engine;

public static class MiniLmBinary
{
    public const int HeaderBytes = 64;
    public const int NSpecial = 6; // <bos>=+0, <num>=+1, '.'=+2, ','=+3, '?'=+4, '!'=+5

    public static int Align4(int n) => (n + 3) & ~3;

    public static uint VocabChecksum(IReadOnlyList<string> words, int count)
    {
        uint h = 0x811c9dc5u;
        for (int i = 0; i < count; i++)
        {
            byte[] bytes = Encoding.UTF8.GetBytes(words[i]);
            for (int j = 0; j < bytes.Length; j++)
            {
                h = unchecked((h ^ bytes[j]) * 0x01000193u);
            }
            h = unchecked((h ^ 0xffu) * 0x01000193u);
        }
        return h;
    }

    public static byte[] DecompressIfGzip(byte[] input)
    {
        if (input.Length >= 2 && input[0] == 0x1F && input[1] == 0x8B)
        {
            using var msIn = new MemoryStream(input);
            using var gz = new GZipStream(msIn, CompressionMode.Decompress);
            using var msOut = new MemoryStream(input.Length * 2);
            gz.CopyTo(msOut);
            return msOut.ToArray();
        }
        return input;
    }

    public static float[] DecodeF16Array(ReadOnlySpan<byte> bytes, int offset, int count)
    {
        var outArr = new float[count];
        for (int i = 0; i < count; i++)
        {
            ushort bits = BitConverter.ToUInt16(bytes.Slice(offset + i * 2, 2));
            outArr[i] = (float)BitConverter.UInt16BitsToHalf(bits);
        }
        return outArr;
    }

    public static float[] ReadF32Array(ReadOnlySpan<byte> bytes, int offset, int count)
    {
        var outArr = new float[count];
        for (int i = 0; i < count; i++)
        {
            outArr[i] = BitConverter.ToSingle(bytes.Slice(offset + i * 4, 4));
        }
        return outArr;
    }
}

public sealed class Int8Mat
{
    public required sbyte[] Q { get; init; }
    public required float[] S { get; init; }
    public required int Rows { get; init; }
    public required int Cols { get; init; }
}

public sealed class StripedLayer
{
    public required float[] Rms1 { get; init; }
    public required float[]? ConvW { get; init; }
    public required float[] Rms2 { get; init; }
    public required Int8Mat Wq { get; init; }
    public required Int8Mat Wk { get; init; }
    public required Int8Mat Wv { get; init; }
    public required Int8Mat Wo { get; init; }
    public required Int8Mat WGateUp { get; init; }
    public required Int8Mat WDown { get; init; }
}

// Immutable StripedLM weight template shared across instances.
public sealed class MiniLmTemplate
{
    public readonly string Lang;
    public readonly int QuantBits;
    public readonly int NWords;
    public readonly int VOut;
    public readonly int VIn;
    public readonly int BosId;
    public readonly int NumId;
    public readonly int DotId;
    public readonly int CommaId;
    public readonly int QmarkId;
    public readonly int EmarkId;
    public readonly int Dim;
    public readonly int NLayers;
    public readonly int NHeads;
    public readonly int NKvHeads;
    public readonly int HeadDim;
    public readonly int KvDim;
    public readonly int HeadRep;
    public readonly int FfnDim;
    public readonly int Block;
    public readonly int ConvK;
    public readonly uint VocabFnv;
    public readonly float UnkTailMass;
    public readonly float RopeTheta;
    public readonly float ExtInUnkShare;

    public readonly float[] HeadBias;
    public readonly float[] LnF;
    public readonly float[]? EmbRowScales;
    public readonly float[]? EmbGroupScales;
    public readonly sbyte[] EmbQ;
    public readonly float[] DequantOutEmb;
    public readonly StripedLayer[] Layers;
    public readonly float[] RopeCos;
    public readonly float[] RopeSin;

    public readonly Dictionary<string, int> W2Id = new(StringComparer.Ordinal);
    public readonly Dictionary<string, (int Id, float Prob)> Folded2Id = new(StringComparer.Ordinal);
    public readonly float[] WordProbs;

    public MiniLmTemplate(
        byte[] rawBytes,
        string lang,
        IReadOnlyList<string> vocabByRank,
        IReadOnlyList<double> probsByRank)
    {
        if (rawBytes.Length < MiniLmBinary.HeaderBytes)
            throw new InvalidDataException("Truncated MLM1 header.");

        if (rawBytes[0] != (byte)'M' || rawBytes[1] != (byte)'L' || rawBytes[2] != (byte)'M' || rawBytes[3] != (byte)'1')
            throw new InvalidDataException("Invalid MLM1 magic.");

        uint version = BitConverter.ToUInt32(rawBytes, 4);
        uint arch = BitConverter.ToUInt32(rawBytes, 8);
        QuantBits = (int)BitConverter.ToUInt32(rawBytes, 12);
        NWords = (int)BitConverter.ToUInt32(rawBytes, 16);
        Dim = (int)BitConverter.ToUInt32(rawBytes, 20);
        NLayers = (int)BitConverter.ToUInt32(rawBytes, 24);
        NHeads = (int)BitConverter.ToUInt32(rawBytes, 28);
        NKvHeads = (int)BitConverter.ToUInt32(rawBytes, 32);
        FfnDim = (int)BitConverter.ToUInt32(rawBytes, 36);
        Block = (int)BitConverter.ToUInt32(rawBytes, 40);
        ConvK = (int)BitConverter.ToUInt32(rawBytes, 44);
        VocabFnv = BitConverter.ToUInt32(rawBytes, 48);
        float rawUnkTail = BitConverter.ToSingle(rawBytes, 52);
        float rawTheta = BitConverter.ToSingle(rawBytes, 56);
        float rawExtShare = BitConverter.ToSingle(rawBytes, 60);

        if (version != 1 || arch != 1)
            throw new InvalidDataException($"Unsupported MLM1 v{version} arch={arch}.");
        if (QuantBits is not (8 or 4))
            throw new InvalidDataException($"Unsupported quantBits={QuantBits}.");

        Lang = lang;
        VOut = NWords + 1;
        VIn = VOut + MiniLmBinary.NSpecial;
        BosId = VOut;
        NumId = VOut + 1;
        DotId = VOut + 2;
        CommaId = VOut + 3;
        QmarkId = VOut + 4;
        EmarkId = VOut + 5;
        HeadDim = Dim / NHeads;
        KvDim = NKvHeads * HeadDim;
        HeadRep = NHeads / NKvHeads;
        UnkTailMass = float.IsFinite(rawUnkTail) && rawUnkTail > 0 ? Math.Max(1e-5f, rawUnkTail) : 1e-5f;
        RopeTheta = float.IsFinite(rawTheta) && rawTheta > 0 ? rawTheta : 10000f;
        ExtInUnkShare = float.IsFinite(rawExtShare) && rawExtShare > 0 ? rawExtShare : 1f;

        int pos = MiniLmBinary.HeaderBytes;

        void Need(int n)
        {
            if (pos + n > rawBytes.Length)
                throw new InvalidDataException("Truncated MLM1 payload.");
        }

        int hbBytes = VOut * 2;
        Need(MiniLmBinary.Align4(hbBytes));
        HeadBias = MiniLmBinary.DecodeF16Array(rawBytes, pos, VOut);
        pos += MiniLmBinary.Align4(hbBytes);

        Need(MiniLmBinary.Align4(Dim * 4));
        LnF = MiniLmBinary.ReadF32Array(rawBytes, pos, Dim);
        pos += MiniLmBinary.Align4(Dim * 4);

        if (QuantBits == 4)
        {
            int nGroups = Dim >> 5;
            int scBytes = VIn * nGroups * 2;
            Need(MiniLmBinary.Align4(scBytes));
            EmbGroupScales = MiniLmBinary.DecodeF16Array(rawBytes, pos, VIn * nGroups);
            pos += MiniLmBinary.Align4(scBytes);

            int pkBytes = VIn * (Dim >> 1);
            Need(MiniLmBinary.Align4(pkBytes));
            EmbQ = new sbyte[VIn * Dim];
            for (int i = 0; i < pkBytes; i++)
            {
                byte b = rawBytes[pos + i];
                EmbQ[i * 2] = (sbyte)((b & 0x0F) - 8);
                EmbQ[i * 2 + 1] = (sbyte)(((b >> 4) & 0x0F) - 8);
            }
            pos += MiniLmBinary.Align4(pkBytes);
        }
        else
        {
            int scBytes = VIn * 2;
            Need(MiniLmBinary.Align4(scBytes));
            EmbRowScales = MiniLmBinary.DecodeF16Array(rawBytes, pos, VIn);
            pos += MiniLmBinary.Align4(scBytes);

            int qBytes = VIn * Dim;
            Need(MiniLmBinary.Align4(qBytes));
            EmbQ = new sbyte[qBytes];
            Buffer.BlockCopy(rawBytes, pos, EmbQ, 0, qBytes);
            pos += MiniLmBinary.Align4(qBytes);
        }

        DequantOutEmb = new float[VOut * Dim];
        if (QuantBits == 4)
        {
            int nGroups = Dim >> 5;
            for (int r = 0; r < VOut; r++)
            {
                int rowOff = r * Dim;
                int gBase = r * nGroups;
                for (int g = 0; g < nGroups; g++)
                {
                    float sc = EmbGroupScales![gBase + g];
                    int off = rowOff + (g << 5);
                    for (int c = 0; c < 32; c++)
                        DequantOutEmb[off + c] = EmbQ[off + c] * sc;
                }
            }
        }
        else
        {
            for (int r = 0; r < VOut; r++)
            {
                int rowOff = r * Dim;
                float sc = EmbRowScales![r];
                for (int c = 0; c < Dim; c++)
                    DequantOutEmb[rowOff + c] = EmbQ[rowOff + c] * sc;
            }
        }

        Int8Mat ReadMat(int rows, int cols)
        {
            int sB = rows * 2;
            Need(MiniLmBinary.Align4(sB));
            float[] s = MiniLmBinary.DecodeF16Array(rawBytes, pos, rows);
            pos += MiniLmBinary.Align4(sB);

            int qB = rows * cols;
            Need(MiniLmBinary.Align4(qB));
            var q = new sbyte[qB];
            Buffer.BlockCopy(rawBytes, pos, q, 0, qB);
            pos += MiniLmBinary.Align4(qB);
            return new Int8Mat { Q = q, S = s, Rows = rows, Cols = cols };
        }

        Layers = new StripedLayer[NLayers];
        for (int l = 0; l < NLayers; l++)
        {
            Need(MiniLmBinary.Align4(Dim * 4));
            float[] rms1 = MiniLmBinary.ReadF32Array(rawBytes, pos, Dim);
            pos += MiniLmBinary.Align4(Dim * 4);

            float[]? convW = null;
            if (ConvK > 0)
            {
                Need(MiniLmBinary.Align4(ConvK * Dim * 4));
                convW = MiniLmBinary.ReadF32Array(rawBytes, pos, ConvK * Dim);
                pos += MiniLmBinary.Align4(ConvK * Dim * 4);
            }

            Need(MiniLmBinary.Align4(Dim * 4));
            float[] rms2 = MiniLmBinary.ReadF32Array(rawBytes, pos, Dim);
            pos += MiniLmBinary.Align4(Dim * 4);

            var wq = ReadMat(Dim, Dim);
            var wk = ReadMat(KvDim, Dim);
            var wv = ReadMat(KvDim, Dim);
            var wo = ReadMat(Dim, Dim);
            var wGateUp = ReadMat(2 * FfnDim, Dim);
            var wDown = ReadMat(Dim, FfnDim);

            Layers[l] = new StripedLayer
            {
                Rms1 = rms1,
                ConvW = convW,
                Rms2 = rms2,
                Wq = wq,
                Wk = wk,
                Wv = wv,
                Wo = wo,
                WGateUp = wGateUp,
                WDown = wDown,
            };
        }

        int halfDh = HeadDim >> 1;
        RopeCos = new float[Block * halfDh];
        RopeSin = new float[Block * halfDh];
        for (int p = 0; p < Block; p++)
        {
            for (int j = 0; j < halfDh; j++)
            {
                double freq = 1.0 / Math.Pow(RopeTheta, (2.0 * j) / HeadDim);
                double ang = p * freq;
                RopeCos[p * halfDh + j] = (float)Math.Cos(ang);
                RopeSin[p * halfDh + j] = (float)Math.Sin(ang);
            }
        }

        int cap = Math.Min(vocabByRank.Count, NWords);
        if (VocabFnv != 0 && cap == NWords)
        {
            uint actualFnv = MiniLmBinary.VocabChecksum(vocabByRank, cap);
            if (actualFnv != VocabFnv)
            {
                throw new InvalidDataException(
                    $"MiniLM vocabFnv mismatch ({lang}): expected {VocabFnv}, got {actualFnv}.");
            }
        }

        WordProbs = new float[NWords];
        for (int r = 0; r < cap; r++)
        {
            string w = vocabByRank[r].ToLowerInvariant();
            float p = (float)probsByRank[r];
            WordProbs[r] = p;
            int id = r + 1;
            W2Id[w] = id;
            string k = StringFolding.MatchKey(w);
            if (!Folded2Id.ContainsKey(k))
                Folded2Id[k] = (id, p);
        }
    }

    public int ResolveWordId(string tok)
    {
        bool hasExact = W2Id.TryGetValue(tok, out int exact);
        bool isPlainAscii = !StringFolding.HasNonAscii(tok) && !tok.Contains('\'');
        if (!isPlainAscii) return hasExact ? exact : 0;

        bool hasFolded = Folded2Id.TryGetValue(StringFolding.MatchKey(tok), out var folded);
        if (!hasExact) return hasFolded ? folded.Id : 0;

        if (Lang == "cs" && hasFolded && folded.Id != exact)
        {
            float exactP = WordProbs[exact - 1];
            if (folded.Prob >= 20f * exactP) return folded.Id;
        }
        return exact;
    }
}

public sealed class MiniLmInstance
{
    private const float HotExtMinProb = 5e-4f;
    private const int HotExtCap = 96;

    private static readonly SearchValues<char> MarkupJunk = SearchValues.Create("{}[]\\/_=+<>|#@&*^~%");
    private static readonly SearchValues<char> PunctChars = SearchValues.Create(".,!?;:\"()«»„“”…‘’'\u2013\u2014-");
    private static readonly Regex AssTagsRe = new(@"\{\\[^}]*\}", RegexOptions.Compiled);
    private static readonly Regex TailJoinRe = new(@"\s+'(re|ll|ve|s|t|m|d|em)\b", RegexOptions.Compiled);
    private static readonly Regex NumTokenRe = new(@"^[\d.,:%a-záčďéěíňóřšťúůýž'-]+$", RegexOptions.Compiled);
    private static readonly Regex ValidWordEnRe = new(@"^[a-z]+(?:'[a-z]+)*$", RegexOptions.Compiled);
    private static readonly Regex ValidWordCsRe = new(@"^[a-záčďéěíňóřšťúůýž]+(?:-[a-záčďéěíňóřšťúůýž]+)*$", RegexOptions.Compiled);
    private static readonly HashSet<string> OneLetterEn = new(StringComparer.Ordinal) { "i", "a" };
    private static readonly HashSet<string> OneLetterCs = new(StringComparer.Ordinal) { "a", "i", "o", "u", "s", "z", "v", "k" };

    public readonly MiniLmTemplate T;

    private readonly int[] _cachedTokens;
    private int _cachedLen;
    private readonly float[][] _uHistory;
    private readonly float[][] _kCache;
    private readonly float[][] _vCache;

    private readonly float[] _xBuf;
    private readonly float[] _uConvBuf;
    private readonly float[] _qBuf;
    private readonly float[] _attnOutBuf;
    private readonly float[] _projBuf;
    private readonly float[] _norm2Buf;
    private readonly float[] _gateUpBuf;
    private readonly float[] _ffnActBuf;
    private readonly float[] _scoresBuf;

    private bool _activeValid;
    private string? _lastTextBefore;
    public readonly float[] XHatLast;
    public readonly float[] HLast;
    public readonly float[] Logits;
    public readonly float[] Probs;
    public readonly int[] HotExtIds = new int[HotExtCap];
    private readonly float[] _hotExtExps = new float[HotExtCap];
    public int HotExtCount { get; private set; }

    public MiniLmInstance(MiniLmTemplate template)
    {
        T = template;
        int D = T.Dim;
        int B = T.Block;
        _cachedTokens = new int[B];
        _uHistory = new float[T.NLayers][];
        _kCache = new float[T.NLayers][];
        _vCache = new float[T.NLayers][];
        for (int l = 0; l < T.NLayers; l++)
        {
            _uHistory[l] = new float[B * D];
            _kCache[l] = new float[B * T.KvDim];
            _vCache[l] = new float[B * T.KvDim];
        }

        _xBuf = new float[D];
        _uConvBuf = new float[D];
        _qBuf = new float[D];
        _attnOutBuf = new float[D];
        _projBuf = new float[D];
        _norm2Buf = new float[D];
        _gateUpBuf = new float[2 * T.FfnDim];
        _ffnActBuf = new float[T.FfnDim];
        _scoresBuf = new float[B];

        XHatLast = new float[D];
        HLast = new float[D];
        Logits = new float[T.VOut];
        Probs = new float[T.VOut];
    }

    public void ResetCache()
    {
        _cachedLen = 0;
        _activeValid = false;
        _lastTextBefore = null;
    }

    public static int[] SliceTailChunked(IReadOnlyList<int> arr, int maxLen)
    {
        if (arr.Count <= maxLen) return arr.ToArray();
        int stride = Math.Max(1, (maxLen + 1) >> 2);
        int keepMin = maxLen - stride + 1;
        int startIdx = ((arr.Count - keepMin) / stride) * stride;
        int len = arr.Count - startIdx;
        var res = new int[len];
        for (int i = 0; i < len; i++) res[i] = arr[startIdx + i];
        return res;
    }

    private void WriteEmbedding(int tokenId, Span<float> dst)
    {
        int id = (tokenId >= 0 && tokenId < T.VIn) ? tokenId : 0;
        int D = T.Dim;
        int baseOff = id * D;
        sbyte[] q = T.EmbQ;
        if (T.QuantBits == 4)
        {
            float[] gs = T.EmbGroupScales!;
            int gBase = id * (D >> 5);
            for (int g = 0; g < (D >> 5); g++)
            {
                float sc = gs[gBase + g];
                int off = baseOff + (g << 5);
                int dstOff = g << 5;
                for (int j = 0; j < 32; j++) dst[dstOff + j] = q[off + j] * sc;
            }
        }
        else
        {
            float sc = T.EmbRowScales![id];
            for (int j = 0; j < D; j++) dst[j] = q[baseOff + j] * sc;
        }
    }

    private static void RmsNorm(ReadOnlySpan<float> x, ReadOnlySpan<float> weight, Span<float> outSpan)
    {
        int D = x.Length;
        double ss = 0.0;
        for (int i = 0; i < D; i++) ss += (double)x[i] * x[i];
        double inv = 1.0 / Math.Sqrt(ss / D + 1e-6);
        for (int i = 0; i < D; i++) outSpan[i] = (float)(x[i] * inv * weight[i]);
    }

    private static void RmsNormUnit(ReadOnlySpan<float> x, Span<float> outUnit)
    {
        int D = x.Length;
        double ss = 0.0;
        for (int i = 0; i < D; i++) ss += (double)x[i] * x[i];
        double inv = 1.0 / Math.Sqrt(ss / D + 1e-6);
        for (int i = 0; i < D; i++) outUnit[i] = (float)(x[i] * inv);
    }

    private static void MatVecInt8(Int8Mat W, ReadOnlySpan<float> x, Span<float> outSpan)
    {
        sbyte[] q = W.Q;
        float[] s = W.S;
        int rows = W.Rows;
        int cols = W.Cols;
        int off = 0;
        int end8 = cols - 7;
        for (int r = 0; r < rows; r++)
        {
            double acc0 = 0.0;
            double acc1 = 0.0;
            int c = 0;
            for (; c < end8; c += 8)
            {
                int idx = off + c;
                acc0 += (double)q[idx] * x[c] + (double)q[idx + 1] * x[c + 1]
                      + (double)q[idx + 2] * x[c + 2] + (double)q[idx + 3] * x[c + 3];
                acc1 += (double)q[idx + 4] * x[c + 4] + (double)q[idx + 5] * x[c + 5]
                      + (double)q[idx + 6] * x[c + 6] + (double)q[idx + 7] * x[c + 7];
            }
            for (; c < cols; c++) acc0 += (double)q[off + c] * x[c];
            outSpan[r] = (float)((acc0 + acc1) * s[r]);
            off += cols;
        }
    }

    public void StepAt(int pos, int tokenId)
    {
        int D = T.Dim;
        WriteEmbedding(tokenId, _xBuf);

        int halfDh = T.HeadDim >> 1;
        int ropeBase = pos * halfDh;
        double invSqrtDh = 1.0 / Math.Sqrt(T.HeadDim);

        for (int l = 0; l < T.NLayers; l++)
        {
            var layer = T.Layers[l];
            float[] uHist = _uHistory[l];
            Span<float> uSlice = uHist.AsSpan(pos * D, D);
            RmsNorm(_xBuf, layer.Rms1, uSlice);

            if (T.ConvK > 0)
            {
                float[] cw = layer.ConvW!;
                for (int d = 0; d < D; d++)
                    _uConvBuf[d] = (float)((double)uSlice[d] * (1.0 + cw[d]));
                int maxLag = Math.Min(T.ConvK - 1, pos);
                for (int lag = 1; lag <= maxLag; lag++)
                {
                    int prevOff = (pos - lag) * D;
                    int cwOff = lag * D;
                    for (int d = 0; d < D; d++)
                        _uConvBuf[d] = (float)(_uConvBuf[d] + (double)uHist[prevOff + d] * cw[cwOff + d]);
                }
            }
            else
            {
                uSlice.CopyTo(_uConvBuf);
            }

            Span<float> kDst = _kCache[l].AsSpan(pos * T.KvDim, T.KvDim);
            Span<float> vDst = _vCache[l].AsSpan(pos * T.KvDim, T.KvDim);
            MatVecInt8(layer.Wq, _uConvBuf, _qBuf);
            MatVecInt8(layer.Wk, _uConvBuf, kDst);
            MatVecInt8(layer.Wv, _uConvBuf, vDst);

            for (int h = 0; h < T.NHeads; h++)
            {
                int hOff = h * T.HeadDim;
                for (int j = 0; j < halfDh; j++)
                {
                    double c = T.RopeCos[ropeBase + j];
                    double s = T.RopeSin[ropeBase + j];
                    double q0 = _qBuf[hOff + 2 * j];
                    double q1 = _qBuf[hOff + 2 * j + 1];
                    _qBuf[hOff + 2 * j] = (float)(q0 * c - q1 * s);
                    _qBuf[hOff + 2 * j + 1] = (float)(q0 * s + q1 * c);
                }
            }

            for (int kh = 0; kh < T.NKvHeads; kh++)
            {
                int kOff = kh * T.HeadDim;
                for (int j = 0; j < halfDh; j++)
                {
                    double c = T.RopeCos[ropeBase + j];
                    double s = T.RopeSin[ropeBase + j];
                    double k0 = kDst[kOff + 2 * j];
                    double k1 = kDst[kOff + 2 * j + 1];
                    kDst[kOff + 2 * j] = (float)(k0 * c - k1 * s);
                    kDst[kOff + 2 * j + 1] = (float)(k0 * s + k1 * c);
                }
            }

            float[] kAll = _kCache[l];
            float[] vAll = _vCache[l];
            int Dh = T.HeadDim;
            for (int h = 0; h < T.NHeads; h++)
            {
                int qOff = h * Dh;
                int kvHead = h / T.HeadRep;
                int kvHeadOff = kvHead * Dh;
                double maxS = double.NegativeInfinity;
                for (int t = 0; t <= pos; t++)
                {
                    int kOff = t * T.KvDim + kvHeadOff;
                    double dot = 0.0;
                    for (int d = 0; d < Dh; d++) dot += (double)_qBuf[qOff + d] * kAll[kOff + d];
                    float sc = (float)(dot * invSqrtDh);
                    _scoresBuf[t] = sc;
                    if (sc > maxS) maxS = sc;
                }

                double sumExp = 0.0;
                for (int t = 0; t <= pos; t++)
                {
                    float e = (float)Math.Exp(_scoresBuf[t] - maxS);
                    _scoresBuf[t] = e;
                    sumExp += e;
                }

                double invSum = 1.0 / sumExp;
                for (int d = 0; d < Dh; d++) _attnOutBuf[qOff + d] = 0f;
                for (int t = 0; t <= pos; t++)
                {
                    double w = _scoresBuf[t] * invSum;
                    int vOff = t * T.KvDim + kvHeadOff;
                    for (int d = 0; d < Dh; d++)
                        _attnOutBuf[qOff + d] = (float)(_attnOutBuf[qOff + d] + w * vAll[vOff + d]);
                }
            }

            MatVecInt8(layer.Wo, _attnOutBuf, _projBuf);
            for (int d = 0; d < D; d++) _xBuf[d] += _projBuf[d];

            RmsNorm(_xBuf, layer.Rms2, _norm2Buf);
            MatVecInt8(layer.WGateUp, _norm2Buf, _gateUpBuf);
            int F = T.FfnDim;
            for (int i = 0; i < F; i++)
            {
                double g = _gateUpBuf[i];
                double silu = g / (1.0 + Math.Exp(-g));
                _ffnActBuf[i] = (float)(silu * _gateUpBuf[F + i]);
            }
            MatVecInt8(layer.WDown, _ffnActBuf, _projBuf);
            for (int d = 0; d < D; d++) _xBuf[d] += _projBuf[d];
        }

        RmsNormUnit(_xBuf, XHatLast);
        float[] lnF = T.LnF;
        for (int d = 0; d < D; d++) HLast[d] = XHatLast[d] * lnF[d];
    }

    private void ComputeVocabProbs()
    {
        int D = T.Dim;
        int vOut = T.VOut;
        float[] h = HLast;
        float[] bias = T.HeadBias;
        float[] deq = T.DequantOutEmb;

        float maxLogit = float.NegativeInfinity;
        int vecWidth = Vector<float>.Count;

        for (int r = 0; r < vOut; r++)
        {
            int rowOff = r * D;
            float dot = 0f;
            int c = 0;
            if (Vector.IsHardwareAccelerated && D >= vecWidth)
            {
                Vector<float> accV = Vector<float>.Zero;
                for (; c <= D - vecWidth; c += vecWidth)
                {
                    var vE = new Vector<float>(deq, rowOff + c);
                    var vH = new Vector<float>(h, c);
                    accV += vE * vH;
                }
                dot = Vector.Sum(accV);
            }
            for (; c < D; c++) dot += deq[rowOff + c] * h[c];

            float tot = bias[r] + dot;
            Logits[r] = tot;
            if (tot > maxLogit) maxLogit = tot;
        }

        double sumExp = 0.0;
        for (int r = 0; r < vOut; r++)
        {
            float e = (float)Math.Exp(Logits[r] - maxLogit);
            Probs[r] = e;
            sumExp += e;
        }

        double invSum = 1.0 / sumExp;
        int hotCount = 0;
        int minHotIdx = 0;
        float minHotExp = float.PositiveInfinity;
        double minExpForHot = HotExtMinProb * sumExp;

        int coreEnd = Math.Min(3001, vOut);
        for (int r = 0; r < coreEnd; r++)
            Probs[r] = (float)(Probs[r] * invSum);

        for (int r = 3001; r < vOut; r++)
        {
            float rawE = Probs[r];
            Probs[r] = (float)(rawE * invSum);
            if (rawE >= minExpForHot)
            {
                if (hotCount < HotExtCap)
                {
                    HotExtIds[hotCount] = r;
                    _hotExtExps[hotCount] = rawE;
                    if (rawE < minHotExp)
                    {
                        minHotExp = rawE;
                        minHotIdx = hotCount;
                    }
                    hotCount++;
                }
                else if (rawE > minHotExp)
                {
                    HotExtIds[minHotIdx] = r;
                    _hotExtExps[minHotIdx] = rawE;
                    minHotExp = _hotExtExps[0];
                    minHotIdx = 0;
                    for (int k = 1; k < HotExtCap; k++)
                    {
                        if (_hotExtExps[k] < minHotExp)
                        {
                            minHotExp = _hotExtExps[k];
                            minHotIdx = k;
                        }
                    }
                }
            }
        }
        HotExtCount = hotCount;
    }

    public float[] EvalTokens(IReadOnlyList<int> tokenIds)
    {
        int[] seq;
        int maxTail = T.Block - 1;
        if (tokenIds.Count == 0 || tokenIds[0] != T.BosId)
        {
            int[] tail = SliceTailChunked(tokenIds, maxTail);
            seq = new int[tail.Length + 1];
            seq[0] = T.BosId;
            Array.Copy(tail, 0, seq, 1, tail.Length);
        }
        else if (tokenIds.Count > T.Block)
        {
            var body = new int[tokenIds.Count - 1];
            for (int i = 1; i < tokenIds.Count; i++) body[i - 1] = tokenIds[i];
            int[] tail = SliceTailChunked(body, maxTail);
            seq = new int[tail.Length + 1];
            seq[0] = T.BosId;
            Array.Copy(tail, 0, seq, 1, tail.Length);
        }
        else
        {
            seq = tokenIds is int[] arr ? arr : tokenIds.ToArray();
        }

        if (_activeValid && seq.Length == _cachedLen)
        {
            bool same = true;
            for (int i = 0; i < seq.Length; i++)
            {
                if (_cachedTokens[i] != seq[i]) { same = false; break; }
            }
            if (same) return Probs;
        }

        int common = 0;
        int maxCommon = Math.Min(_cachedLen, seq.Length);
        while (common < maxCommon && _cachedTokens[common] == seq[common])
            common++;

        int startPos = common == seq.Length ? Math.Max(0, seq.Length - 1) : common;
        for (int p = startPos; p < seq.Length; p++)
        {
            StepAt(p, seq[p]);
            _cachedTokens[p] = seq[p];
        }
        _cachedLen = seq.Length;
        ComputeVocabProbs();
        _activeValid = true;
        _lastTextBefore = null;
        return Probs;
    }

    private static int TrailPunctCode(ReadOnlySpan<char> trail)
    {
        if (trail.IsEmpty) return 0;
        if (trail.Contains('?')) return 4;
        if (trail.Contains('!')) return 5;
        if (trail.Contains('.') || trail.Contains('…')) return 2;
        if (trail.Contains(',') || trail.Contains(';') || trail.Contains(':')) return 3;
        return 0;
    }

    private static bool HasDigit(ReadOnlySpan<char> s)
    {
        foreach (char c in s)
        {
            if (char.IsAsciiDigit(c)) return true;
        }
        return false;
    }

    public int[] TokenizeContext(PredictionContext ctx)
    {
        if (ctx.NeuralTokens is not null) return ctx.NeuralTokens;
        int maxWordsAndPunct = T.Block - 1;

        if (ctx.TextBefore is string tb)
        {
            int nl = tb.LastIndexOf('\n');
            string segText = nl >= 0 ? tb[(nl + 1)..] : tb;
            if (segText.Length > 600)
            {
                int cut = segText.Length - 600;
                string sub = segText[cut..];
                if (cut > 0 && !char.IsWhiteSpace(segText[cut - 1]))
                {
                    int ws = -1;
                    for (int k = 0; k < sub.Length; k++)
                    {
                        if (char.IsWhiteSpace(sub[k])) { ws = k; break; }
                    }
                    sub = ws >= 0 ? sub[(ws + 1)..] : "";
                }
                segText = sub;
            }

            string line = segText.ToLowerInvariant();
            if (line.Contains('\u2019')) line = line.Replace('\u2019', '\'');
            if (line.Contains('{')) line = AssTagsRe.Replace(line, " ");
            if (line.Contains('\'')) line = TailJoinRe.Replace(line, "'$1");

            Regex validRe = T.Lang == "cs" ? ValidWordCsRe : ValidWordEnRe;
            HashSet<string> oneLet = T.Lang == "cs" ? OneLetterCs : OneLetterEn;
            var toks = new List<int>(32);

            int idx = 0;
            while (idx < line.Length)
            {
                while (idx < line.Length && char.IsWhiteSpace(line[idx])) idx++;
                if (idx >= line.Length) break;
                int start = idx;
                while (idx < line.Length && !char.IsWhiteSpace(line[idx])) idx++;
                ReadOnlySpan<char> wt = line.AsSpan(start, idx - start);

                if (wt.IsEmpty || wt.IndexOfAny(MarkupJunk) >= 0) continue;

                int a = 0;
                while (a < wt.Length && PunctChars.Contains(wt[a])) a++;
                if (a >= wt.Length)
                {
                    int pCode = TrailPunctCode(wt);
                    if (pCode != 0 && toks.Count > 0)
                    {
                        int pid = T.VOut + pCode;
                        if (toks[^1] != pid) toks.Add(pid);
                    }
                    continue;
                }

                int b = wt.Length;
                while (b > a && PunctChars.Contains(wt[b - 1])) b--;
                string core = wt[a..b].ToString();
                ReadOnlySpan<char> trail = wt[b..];
                int trailCode = TrailPunctCode(trail);

                if (core.Length > 0)
                {
                    if (HasDigit(core))
                    {
                        if (NumTokenRe.IsMatch(core) && (toks.Count == 0 || toks[^1] != T.NumId))
                            toks.Add(T.NumId);
                    }
                    else if ((core.Length > 1 || oneLet.Contains(core)) && validRe.IsMatch(core))
                    {
                        toks.Add(T.ResolveWordId(core));
                    }
                }

                if (trailCode != 0 && toks.Count > 0)
                {
                    int pid = T.VOut + trailCode;
                    int last = toks[^1];
                    if (last < T.DotId || last > T.EmarkId)
                        toks.Add(pid);
                }
            }

            int[] tail = SliceTailChunked(toks, maxWordsAndPunct);
            var outSeq = new int[tail.Length + 1];
            outSeq[0] = T.BosId;
            Array.Copy(tail, 0, outSeq, 1, tail.Length);
            return outSeq;
        }

        IReadOnlyList<string> recent = ctx.Recent ?? (!string.IsNullOrEmpty(ctx.Prev) ? [ctx.Prev] : []);
        if (recent.Count == 0)
            return [T.BosId];

        var rToks = new List<int>(recent.Count + 1);
        for (int i = 0; i < recent.Count; i++)
        {
            string w = recent[i].ToLowerInvariant();
            if (w.Length == 0) continue;
            rToks.Add(T.ResolveWordId(w));
        }

        if (rToks.Count > 0 && string.IsNullOrEmpty(ctx.Prev) && !ctx.Start)
            rToks.Add(T.DotId);

        int[] rTail = SliceTailChunked(rToks, maxWordsAndPunct);
        var res = new int[rTail.Length + 1];
        res[0] = T.BosId;
        Array.Copy(rTail, 0, res, 1, rTail.Length);
        return res;
    }

    public bool IsContextCached(PredictionContext ctx)
    {
        if (!_activeValid) return false;
        if (ctx.TextBefore is not null && ctx.NeuralTokens is null)
        {
            if (ctx.TextBefore == _lastTextBefore) return true;
        }
        int[] seq = TokenizeContext(ctx);
        if (seq.Length != _cachedLen) return false;
        for (int i = 0; i < seq.Length; i++)
        {
            if (_cachedTokens[i] != seq[i]) return false;
        }
        return true;
    }

    public float[] PredictProbs(PredictionContext ctx)
    {
        bool hasTextBefore = ctx.TextBefore is not null && ctx.NeuralTokens is null;
        if (hasTextBefore && _activeValid && ctx.TextBefore == _lastTextBefore)
            return Probs;

        float[] outP = EvalTokens(TokenizeContext(ctx));
        if (hasTextBefore) _lastTextBefore = ctx.TextBefore;
        return outP;
    }
}
