namespace JeekMusic.Core.Analysis;

/// <summary>
/// CLAP2-XXS (laion/clap2-xxs-audioxl-s1B, Apache-2.0) 音频塔的 32kHz Log-Mel NaFlex 前处理、
/// 固定文本提示词向量（224 维）及校准后的四维分类阈值。Windows 与 Android 两端逐项一致。
/// </summary>
public static class Clap2Model
{
    public const string ModelFileName = "clap2-xxs-audio-qint8.onnx";
    public const string ModelSha256 = "b2340173775b9031c9295549ed1496b39e5b2d557f22f406e5297230c3cdc044";
    public const int SampleRate = 32_000;
    public const int MaxSamples = 320_000;
    public const int MinSamples = 1_024;
    public const int Nfft = 1_024;
    public const int Hop = 320;
    public const int NMels = 128;
    public const double FMin = 50.0;
    public const double FMax = 16_000.0;
    public const int PatchFreq = 16;
    public const int PatchTime = 16;
    public const int FreqTokens = NMels / PatchFreq; // 8
    public const int MaxTimeTokens = 63;
    public const int MaxPatches = FreqTokens * MaxTimeTokens; // 504
    public const int PatchDim = PatchFreq * PatchTime; // 256
    public const int EmbeddingDim = 224;

    // 校准后的 CLAP2-XXS QInt8 零样本标量阈值（基于 labels.tsv / genre_labels.tsv / workout-feedback.json）
    public const double VocalThreshold = -0.042;
    public const double ClassicalThreshold = 0.025;
    public const double SportThreshold = 0.025;
    public const double CalmThreshold = 0.030;
    public const double NearThresholdMargin = 0.015;

    private static readonly Fft SharedFft = new(Nfft);
    private static readonly double[] Hann = BuildHann();
    private static readonly double[,] MelFb = BuildMelFilterbank();
    private static readonly (int Start, int End)[] MelBounds = BuildMelBounds();

    private static (int Start, int End)[] BuildMelBounds()
    {
        const int nFreqs = Nfft / 2 + 1;
        var bounds = new (int, int)[NMels];
        for (int m = 0; m < NMels; m++)
        {
            int start = nFreqs, end = -1;
            for (int k = 0; k < nFreqs; k++)
            {
                if (MelFb[k, m] > 0.0)
                {
                    if (k < start) start = k;
                    end = k;
                }
            }
            bounds[m] = (start, end);
        }
        return bounds;
    }

    public sealed record PatchInput(float[] Patches, long[] PatchCoord, bool[] PatchValid, int ValidPatches);

    private static double[] BuildHann()
    {
        var w = new double[Nfft];
        for (int n = 0; n < Nfft; n++)
            w[n] = 0.5 * (1.0 - Math.Cos(2.0 * Math.PI * n / Nfft));
        return w;
    }

    private static double HzToMel(double hz) => 2595.0 * Math.Log10(1.0 + hz / 700.0);
    private static double MelToHz(double mel) => 700.0 * (Math.Pow(10.0, mel / 2595.0) - 1.0);

    private static double[,] BuildMelFilterbank()
    {
        const int nFreqs = Nfft / 2 + 1;
        var fb = new double[nFreqs, NMels];
        double melMin = HzToMel(FMin), melMax = HzToMel(FMax);
        var fPts = new double[NMels + 2];
        for (int i = 0; i < fPts.Length; i++)
            fPts[i] = MelToHz(melMin + (melMax - melMin) * i / (NMels + 1));
        for (int k = 0; k < nFreqs; k++)
        {
            double fk = (SampleRate / 2.0) * k / (nFreqs - 1);
            for (int m = 0; m < NMels; m++)
            {
                double down = (fk - fPts[m]) / (fPts[m + 1] - fPts[m]);
                double up = (fPts[m + 2] - fk) / (fPts[m + 2] - fPts[m + 1]);
                double v = Math.Min(down, up);
                if (v > 0.0) fb[k, m] = v;
            }
        }
        return fb;
    }

    private static int Reflect(int i, int n)
    {
        if (n <= 1) return 0;
        while (i < 0 || i >= n)
        {
            if (i < 0) i = -i;
            if (i >= n) i = 2 * n - 2 - i;
        }
        return i;
    }

    /// <summary>
    /// 32kHz 单声道 PCM（最多 10 秒）→ CLAP2 NaFlex 固定 504 patch 输入，与 open_clip 4.2.2 数值一致。
    /// </summary>
    public static PatchInput ExtractPatches(ReadOnlySpan<float> pcm32k)
    {
        int rawLen = Math.Min(pcm32k.Length, MaxSamples);
        int n = Math.Max(rawLen, Nfft);
        var x = new double[n];
        for (int i = 0; i < rawLen; i++)
            x[i] = float.IsFinite(pcm32k[i]) ? Math.Clamp(pcm32k[i], -1f, 1f) : 0.0;

        const int pad = Nfft / 2;
        const int bins = Nfft / 2 + 1;
        int frames = Math.Min(MaxTimeTokens * PatchTime, 1 + n / Hop);
        var mel = new float[frames * NMels];
        var re = new double[Nfft];
        var im = new double[Nfft];
        var power = new double[bins];
        float floorVal = float.PositiveInfinity;

        for (int t = 0; t < frames; t++)
        {
            int center = t * Hop;
            for (int i = 0; i < Nfft; i++)
            {
                re[i] = x[Reflect(center - pad + i, n)] * Hann[i];
                im[i] = 0.0;
            }
            SharedFft.Transform(re, im);
            for (int k = 0; k < bins; k++)
                power[k] = re[k] * re[k] + im[k] * im[k];

            int rowOffset = t * NMels;
            for (int m = 0; m < NMels; m++)
            {
                double sum = 0.0;
                var (startBin, endBin) = MelBounds[m];
                for (int k = startBin; k <= endBin; k++)
                    sum += power[k] * MelFb[k, m];
                float db = (float)(10.0 * Math.Log10(Math.Max(sum, 1e-10)));
                mel[rowOffset + m] = db;
                if (db < floorVal) floorVal = db;
            }
        }
        if (!float.IsFinite(floorVal)) floorVal = -100f;

        int tt = Math.Min(MaxTimeTokens, Math.Max(1, (frames + PatchTime - 1) / PatchTime));
        int validPatches = FreqTokens * tt;
        var patches = new float[MaxPatches * PatchDim];
        var coord = new long[MaxPatches * 2];
        var valid = new bool[MaxPatches];

        int idx = 0;
        for (int f = 0; f < FreqTokens; f++)
        {
            for (int ti = 0; ti < tt; ti++)
            {
                int pOff = idx * PatchDim;
                int k = 0;
                for (int pf = 0; pf < PatchFreq; pf++)
                {
                    int melBin = f * PatchFreq + pf;
                    for (int pt = 0; pt < PatchTime; pt++)
                    {
                        int frameIdx = ti * PatchTime + pt;
                        patches[pOff + k++] = frameIdx < frames ? mel[frameIdx * NMels + melBin] : floorVal;
                    }
                }
                coord[idx * 2] = f;
                coord[idx * 2 + 1] = ti;
                valid[idx] = true;
                idx++;
            }
        }
        return new PatchInput(patches, coord, valid, validPatches);
    }

    /// <summary>224 维单位音频嵌入 → 四维 CLAP2 零样本得分（映射到既有 ModelScores 五字段，Orchestra 固定 0）。</summary>
    public static ModelScores Score(ReadOnlySpan<float> embedding)
    {
        if (embedding.Length != EmbeddingDim)
            throw new InvalidDataException($"Expected {EmbeddingDim}-dim CLAP2 embedding, got {embedding.Length}");
        double normSq = 0.0;
        for (int i = 0; i < EmbeddingDim; i++)
        {
            float v = embedding[i];
            if (!float.IsFinite(v)) throw new InvalidDataException("Non-finite CLAP2 embedding");
            normSq += (double)v * v;
        }
        double invNorm = normSq > 1e-24 ? 1.0 / Math.Sqrt(normSq) : 0.0;
        double vocal = 0, classical = 0, sport = 0, calm = 0;
        for (int i = 0; i < EmbeddingDim; i++)
        {
            double e = embedding[i] * invNorm;
            vocal += e * VocalDiff[i];
            classical += e * ClassicalDiff[i];
            sport += e * SportDiff[i];
            calm += e * CalmDiff[i];
        }
        return new ModelScores(Vocal: vocal, Classical: classical, Calm: calm, Energy: sport, Orchestra: 0.0);
    }

    private static readonly float[] VocalDiff =
    [
        0.0040256f, -0.0020055f, -0.0418979f, 0.0429209f, 0.0091762f, -0.0072375f, 0.0189032f, 0.0120294f,
        -0.0341226f, 0.0053052f, -0.0371905f, -0.0224197f, -0.0063887f, -0.0178937f, 0.0113608f, 0.0012364f,
        -0.0029743f, -0.0169734f, -0.0211331f, 0.0064250f, 0.0747864f, -0.0271402f, -0.0318110f, -0.0149832f,
        0.0012008f, -0.0028467f, -0.0546610f, 0.0186113f, -0.0120174f, -0.0130683f, -0.0557272f, 0.0049063f,
        0.0203737f, -0.0019234f, -0.0040849f, 0.0029720f, 0.0276956f, -0.0248832f, 0.0099971f, -0.0257558f,
        -0.0335741f, 0.0014843f, 0.0131967f, -0.0002317f, 0.0182611f, -0.0014245f, -0.0023346f, 0.0123064f,
        0.0320926f, 0.0238979f, -0.0146959f, 0.0047351f, 0.0227566f, 0.0012470f, 0.0017372f, -0.0031758f,
        -0.0042229f, -0.0031523f, 0.0177328f, 0.0074739f, 0.0134862f, -0.0206863f, -0.0056609f, 0.0040301f,
        0.0022531f, 0.0100303f, -0.0069556f, -0.1284596f, -0.0181647f, -0.0206289f, -0.0237263f, -0.0174702f,
        -0.0349440f, -0.0023496f, 0.0451200f, 0.0276367f, -0.0203688f, -0.0094265f, -0.0350358f, 0.0022124f,
        -0.0364239f, 0.0052786f, 0.0264315f, 0.0371797f, 0.0296834f, -0.0072826f, -0.0294984f, 0.0207435f,
        0.0149992f, -0.0426285f, 0.0188457f, -0.0066766f, -0.0322230f, 0.0008707f, 0.0259732f, -0.0516723f,
        -0.0146438f, -0.0593766f, 0.0219536f, -0.0159094f, -0.0407835f, 0.0075133f, -0.0105787f, -0.0220060f,
        -0.0289491f, -0.0024158f, 0.0452588f, 0.1489694f, 0.0151987f, 0.0037009f, -0.0017659f, 0.0033503f,
        0.0006792f, -0.0232611f, 0.0047380f, 0.0161222f, -0.0128671f, -0.0007000f, 0.0075774f, -0.0312862f,
        0.0352181f, 0.0539120f, 0.0194885f, 0.0442710f, 0.0525913f, -0.0073211f, 0.0116269f, -0.0015357f,
        0.0483469f, 0.0111832f, -0.0216442f, 0.0297132f, -0.0023299f, -0.0037804f, -0.0002929f, 0.0108172f,
        -0.0054006f, 0.0098170f, 0.0272174f, 0.0200838f, 0.0056925f, -0.0329614f, -0.0271180f, 0.0416870f,
        -0.0495293f, -0.0290107f, 0.0211862f, -0.0137895f, -0.0342027f, 0.0077583f, -0.0233426f, -0.0021586f,
        -0.0266725f, -0.0173524f, 0.0062818f, 0.1479922f, -0.0037469f, 0.0151064f, 0.0030442f, -0.0018619f,
        -0.0343334f, -0.0074266f, -0.0276477f, -0.0150828f, 0.0023220f, 0.0002517f, 0.0082455f, 0.0374973f,
        -0.0099022f, 0.0099494f, 0.0009640f, -0.0641090f, -0.0493869f, 0.0230153f, 0.0021138f, -0.0046596f,
        -0.0530773f, -0.0143498f, 0.0184558f, -0.0161994f, 0.0242563f, 0.0093269f, -0.0237110f, 0.0017064f,
        -0.0223230f, -0.0042102f, -0.0003413f, -0.0119392f, -0.0166662f, -0.0104933f, 0.0021895f, -0.0032436f,
        0.0081579f, -0.0379991f, -0.0009915f, 0.0024954f, -0.0032188f, 0.0000973f, 0.0052969f, -0.0148221f,
        -0.0430104f, -0.0654875f, -0.0503058f, 0.0265483f, -0.0051227f, 0.0200716f, 0.0124478f, -0.0370211f,
        -0.0287464f, 0.0007063f, 0.0503795f, 0.0544896f, -0.0303105f, 0.0060846f, 0.0165404f, 0.0296030f,
        -0.0167380f, 0.0467361f, -0.0097074f, 0.0397897f, 0.0246526f, -0.0126322f, 0.0272074f, -0.0167567f,
    ];

    private static readonly float[] ClassicalDiff =
    [
        -0.0307818f, -0.0140807f, 0.0145453f, -0.0637252f, 0.0128029f, -0.0500908f, 0.0764629f, 0.0002987f,
        0.0235497f, 0.0014084f, 0.0321292f, -0.0002037f, -0.0018269f, -0.0178945f, -0.0025389f, -0.0025726f,
        -0.0010594f, 0.0638090f, -0.0058935f, -0.0159451f, -0.0205716f, 0.0222003f, 0.0010752f, -0.0302403f,
        0.0073116f, -0.0017232f, 0.0399856f, 0.0209470f, 0.0114045f, 0.0064015f, 0.0348417f, 0.0068198f,
        -0.0473399f, -0.0077188f, -0.0081777f, -0.0048736f, 0.0315867f, 0.0712913f, -0.0468869f, 0.0386782f,
        0.0060436f, 0.0033951f, 0.0130060f, -0.0044168f, 0.0055642f, -0.0058105f, 0.0024873f, 0.0171947f,
        -0.0040197f, -0.0291856f, 0.0095487f, -0.0007285f, 0.0391516f, -0.0056080f, -0.0002697f, -0.0296986f,
        -0.0057550f, -0.0179673f, -0.0123847f, -0.0189674f, -0.0099128f, 0.0429739f, 0.0005846f, 0.0079988f,
        -0.0001111f, -0.0137844f, 0.0103125f, 0.1073906f, 0.0541132f, 0.0393354f, 0.0034595f, -0.0036730f,
        0.0256970f, 0.0008786f, -0.0316930f, -0.0192082f, 0.0181583f, 0.0404379f, 0.0733105f, 0.0333995f,
        0.0440777f, 0.0035954f, -0.0216961f, -0.0134501f, -0.0053687f, -0.0018311f, 0.0541383f, -0.0647052f,
        -0.0157314f, 0.0147491f, -0.0322542f, -0.0069816f, 0.0260075f, -0.0101853f, -0.0114400f, 0.0035281f,
        0.0131157f, 0.0135831f, -0.0803444f, -0.0174160f, -0.0032479f, 0.0070414f, -0.0054813f, -0.0031181f,
        0.0182179f, -0.0011467f, -0.0630122f, -0.0975498f, 0.0004799f, 0.0229310f, 0.0004059f, 0.0151321f,
        -0.0029132f, -0.0204632f, 0.0253919f, -0.0489039f, 0.0145985f, 0.0021226f, 0.0247513f, -0.0177769f,
        0.0158612f, 0.0579779f, -0.0300291f, 0.0628057f, -0.0707288f, 0.0028354f, 0.0202899f, 0.0017981f,
        -0.0342338f, -0.0719141f, -0.0124007f, -0.0127658f, 0.0135267f, 0.0046105f, 0.0456902f, -0.0068746f,
        0.0053079f, -0.0044534f, -0.0071166f, -0.0009326f, -0.0055390f, -0.0062204f, 0.0046980f, 0.0051721f,
        0.0650081f, 0.0103046f, 0.0018351f, -0.0061472f, -0.0004305f, -0.0031142f, 0.0051374f, 0.0025261f,
        0.0128170f, 0.0342424f, -0.0086565f, -0.0663433f, 0.0048986f, -0.0288771f, -0.0065495f, -0.0027384f,
        0.0164042f, -0.0181408f, 0.0579101f, -0.0483856f, 0.0014232f, 0.0009290f, -0.0147713f, -0.0739622f,
        0.0143473f, -0.0060689f, -0.0048388f, -0.0028505f, -0.0094669f, -0.0341319f, -0.0454340f, 0.0168480f,
        0.1000433f, 0.0004851f, 0.0084075f, 0.0162046f, -0.0265932f, 0.0388971f, 0.0132686f, -0.0046422f,
        -0.0008349f, 0.0045410f, 0.0104013f, 0.0210066f, -0.0023054f, -0.0457457f, 0.0000070f, 0.0083871f,
        -0.0151252f, 0.0067024f, -0.0008558f, -0.0107187f, -0.0009390f, -0.0255310f, -0.0577905f, 0.0118346f,
        0.0224368f, 0.0689650f, 0.0418518f, -0.0147346f, 0.0348689f, -0.0081540f, -0.0166587f, -0.0130597f,
        -0.0037969f, -0.0037449f, -0.0391084f, 0.0170727f, 0.0044197f, 0.0148704f, -0.0620908f, -0.0049620f,
        0.0283216f, -0.0231896f, -0.0183075f, -0.0386817f, -0.0139546f, 0.0012041f, 0.0217889f, 0.0279956f,
    ];

    private static readonly float[] SportDiff =
    [
        -0.0130597f, -0.0037285f, -0.0008451f, 0.2002594f, -0.0130343f, 0.0185764f, -0.0476506f, -0.0385578f,
        -0.0268037f, 0.0171869f, 0.0145135f, 0.0082290f, -0.0200717f, -0.0090968f, -0.0022405f, 0.0019207f,
        0.0039618f, 0.0066952f, 0.0353288f, -0.0268647f, 0.0347439f, -0.0857448f, 0.0517163f, -0.1266358f,
        0.0092747f, -0.0007239f, -0.0130121f, -0.0074596f, -0.0250705f, -0.0039251f, -0.0056470f, 0.0071607f,
        -0.0145357f, -0.0581724f, 0.0211979f, 0.0026998f, 0.0042163f, -0.0071570f, 0.0617865f, 0.0188926f,
        -0.0728359f, -0.0051352f, -0.0163322f, 0.0003625f, 0.0090988f, 0.0081758f, -0.0000762f, 0.0114145f,
        -0.0823866f, -0.0040431f, -0.0246439f, 0.0023950f, -0.1293746f, 0.0041870f, -0.0084299f, -0.0014082f,
        0.0105789f, -0.0308926f, -0.0009118f, -0.0033871f, -0.0058371f, 0.0354184f, -0.0047158f, 0.0115612f,
        -0.0005675f, -0.0526466f, -0.0061488f, -0.0191378f, 0.0002083f, -0.0074069f, -0.0175344f, -0.0164370f,
        0.0371526f, 0.0035774f, 0.0713941f, -0.0236002f, 0.0094009f, 0.0309816f, -0.0371077f, 0.0611708f,
        -0.0016019f, -0.0054615f, 0.0053162f, 0.0084812f, -0.0265499f, -0.0143216f, -0.0140376f, -0.0259879f,
        0.0280801f, -0.0217545f, -0.0023279f, -0.0676469f, 0.0105767f, 0.0002383f, 0.0031066f, -0.0187099f,
        0.1559642f, -0.0613992f, 0.0301113f, 0.0277583f, 0.0377413f, 0.0074987f, 0.0445190f, -0.0400843f,
        0.0026326f, 0.0076827f, -0.0031112f, 0.0598668f, 0.0139417f, -0.0220099f, -0.0068243f, 0.0236434f,
        0.0052888f, -0.0466941f, 0.0074215f, -0.0507019f, 0.0107535f, 0.0023366f, 0.0589983f, 0.0669801f,
        -0.0106695f, -0.0154996f, 0.0278933f, -0.0011448f, 0.0187984f, -0.0106379f, 0.0085532f, -0.0728644f,
        0.0066328f, -0.0439158f, -0.0181514f, 0.0291274f, 0.0225597f, -0.0029465f, -0.0098703f, -0.0227451f,
        -0.0095629f, -0.0079884f, 0.0055704f, -0.0337142f, 0.0065856f, -0.0052535f, -0.0207946f, -0.0239183f,
        0.0232490f, -0.0125856f, -0.0012335f, -0.0079405f, -0.0573688f, -0.0240172f, -0.0448355f, 0.0421112f,
        -0.0134415f, -0.0286235f, 0.0086912f, 0.0392895f, -0.0045796f, -0.0212674f, -0.0006905f, 0.0028705f,
        0.0243989f, 0.0209773f, 0.0112751f, -0.0417432f, -0.0034482f, -0.0070385f, 0.0331989f, 0.0738431f,
        -0.0145364f, 0.0398066f, -0.0338101f, 0.0109494f, -0.1999919f, -0.0209198f, 0.0391620f, -0.0357369f,
        -0.0311977f, -0.0466036f, 0.0036814f, 0.0204025f, -0.0104169f, 0.0208060f, 0.0260286f, 0.0118413f,
        -0.0101395f, 0.0220008f, 0.0196383f, 0.0334501f, 0.0015691f, -0.0142439f, -0.0053517f, -0.0036374f,
        0.0034945f, -0.0122944f, 0.0010912f, 0.0212355f, 0.0027334f, 0.0456716f, -0.0207395f, -0.0109919f,
        -0.0112707f, -0.0595486f, -0.0662136f, 0.0010327f, -0.0281358f, 0.0045498f, -0.0008474f, -0.0402235f,
        0.0229601f, 0.0066023f, 0.0495740f, -0.0124385f, -0.0037933f, 0.0242246f, -0.0474054f, -0.0195474f,
        -0.0349526f, 0.0243646f, 0.0126408f, -0.0110234f, 0.0287648f, 0.0158023f, -0.0086351f, -0.0284506f,
    ];

    private static readonly float[] CalmDiff =
    [
        0.0287348f, -0.0042611f, 0.0247708f, -0.1955957f, -0.0451585f, 0.0118740f, 0.0500011f, -0.0615825f,
        -0.0159242f, -0.0247761f, 0.0158445f, -0.0247370f, -0.0050920f, -0.0236022f, -0.0104384f, 0.0017001f,
        0.0024235f, 0.0133128f, -0.0253958f, 0.0001219f, -0.0084201f, 0.0220717f, 0.0053530f, 0.1370373f,
        0.0305610f, 0.0027521f, 0.0217185f, -0.0179568f, 0.0269481f, -0.0201742f, -0.0150926f, 0.0005347f,
        -0.0227999f, 0.0028304f, -0.0057078f, 0.0031864f, -0.0333540f, -0.0295211f, 0.0161623f, 0.0134231f,
        0.0138307f, -0.0030220f, 0.0046541f, 0.0022222f, -0.0101014f, -0.0042305f, 0.0039668f, 0.0170749f,
        -0.0080908f, 0.0392760f, -0.0149340f, -0.0014171f, 0.1567731f, 0.0047905f, -0.0017616f, -0.0119534f,
        0.0157752f, 0.0082785f, -0.0147497f, -0.0079006f, 0.0047007f, -0.0148692f, -0.0042457f, -0.0135597f,
        -0.0011620f, 0.0176500f, 0.0051960f, -0.0157583f, -0.0282663f, 0.0097262f, 0.0649379f, 0.0054170f,
        -0.0312609f, -0.0014776f, -0.0458035f, 0.0360498f, -0.0042977f, -0.0286609f, 0.0054279f, -0.0376999f,
        -0.0378850f, -0.0006408f, -0.0014054f, 0.0187364f, -0.0025928f, 0.0237690f, 0.0260907f, 0.0103911f,
        -0.0217397f, 0.0133022f, -0.0207510f, 0.0482917f, 0.0239068f, -0.0044552f, 0.0062677f, 0.0631278f,
        -0.1755479f, 0.0243543f, 0.0739339f, 0.0168824f, -0.0202559f, 0.0085451f, 0.0289356f, -0.0086664f,
        0.0183305f, 0.0055489f, 0.0426027f, -0.0103455f, 0.0031959f, 0.0109808f, -0.0045114f, -0.0200674f,
        -0.0040427f, 0.0115512f, 0.0160060f, 0.0367965f, -0.0055474f, -0.0036616f, -0.0629608f, -0.0109553f,
        -0.0077761f, -0.0054553f, 0.0089195f, -0.0496996f, 0.0418339f, 0.0023066f, 0.0110756f, 0.0033235f,
        -0.0020354f, 0.1031531f, 0.0172370f, -0.0434778f, -0.0216538f, 0.0053800f, -0.0074449f, 0.0437063f,
        0.0034705f, -0.0411277f, -0.0017139f, -0.0053231f, -0.0086249f, 0.0316600f, -0.0002904f, -0.0413098f,
        0.0019971f, 0.0195842f, -0.0401672f, 0.0030909f, -0.0141218f, 0.0429353f, 0.0477642f, -0.0385972f,
        0.0188740f, 0.0009305f, -0.0068021f, 0.0422147f, 0.0093825f, -0.0272823f, -0.0300060f, 0.0006902f,
        -0.0705123f, -0.0024228f, -0.0472704f, 0.0178156f, -0.0025735f, 0.0366366f, -0.0349864f, -0.0120649f,
        -0.0209167f, -0.0086723f, 0.0054258f, -0.0367537f, 0.2471309f, 0.0507070f, -0.0404585f, 0.0031648f,
        0.0663708f, -0.0202068f, -0.0141990f, -0.0071441f, -0.0054338f, -0.0123022f, -0.0260062f, 0.0055859f,
        0.0127431f, -0.0060603f, 0.0044494f, -0.0213199f, -0.0134914f, 0.0341576f, 0.0038245f, -0.0042426f,
        -0.0181764f, 0.0160859f, -0.0011368f, 0.0222948f, 0.0008769f, 0.0233999f, 0.0248188f, 0.0090334f,
        -0.0062632f, -0.0209465f, 0.0090441f, -0.0061443f, 0.0357984f, 0.0140804f, 0.0018666f, 0.0089052f,
        -0.0187274f, 0.0013957f, 0.0104300f, 0.0206734f, -0.0162724f, -0.0276846f, 0.0187863f, 0.0048949f,
        0.0220289f, 0.0339207f, 0.0584062f, -0.0075234f, -0.0113437f, 0.0238747f, 0.0209839f, -0.0087074f,
    ];
}
