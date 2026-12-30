using System.Globalization;
using System.Text.Json;

namespace QType.Engine;

public sealed class DecodedSuccessors
{
    public required string Head { get; init; }
    public required Dictionary<string, double> P { get; init; }
    public required double Gamma { get; init; }
    public required double QMin { get; init; }
}

public sealed class VocabEntry
{
    public required string Word { get; init; }
    public required string Key { get; init; }
    public ulong CharMask { get; init; }
    public double PEn;
    public double PCs;
    public bool HasEn;
    public bool HasCs;
    public int RankEn = -1;
    public int RankCs = -1;
    public bool IsExt;

    public double GetP(int langIdx) => langIdx == 0 ? PEn : PCs;
    public int GetRank(int langIdx) => langIdx == 0 ? RankEn : RankCs;
}

public readonly record struct SplitCandidate(string Word, string WordLow, double P);

public sealed class LangTables
{
    public required string Id { get; init; }
    public required int LangIdx { get; init; } // 0 = en, 1 = cs
    public required double Sum { get; init; }
    public readonly Dictionary<string, double> UniByKey = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> UniByWord = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<SplitCandidate>> SplitByKey = new(StringComparer.Ordinal);
    public readonly List<string> VocabByRank = [];
    public readonly List<double> ProbsByRank = [];
    public readonly Dictionary<string, int> RankByWord = new(StringComparer.Ordinal);
    public int NextRank;

    public readonly Dictionary<string, DecodedSuccessors> HeadsExact = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<DecodedSuccessors>> HeadsFolded = new(StringComparer.Ordinal);
    public readonly Dictionary<string, DecodedSuccessors> Heads2Exact = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<DecodedSuccessors>> Heads2Folded = new(StringComparer.Ordinal);

    public readonly Dictionary<string, List<int>> ExtSymDel = new(StringComparer.Ordinal);
    public readonly List<string> ExtWords = [];
    public readonly List<string> ExtKeys = [];
    public readonly List<ulong> ExtCharMasks = [];
    public readonly List<int>[] ExtByLen = CreateLenBuckets();
    public readonly List<double> ExtProbs = [];

    private static List<int>[] CreateLenBuckets()
    {
        var arr = new List<int>[StringFolding.MaxWordLen + 2];
        for (int i = 0; i < arr.Length; i++) arr[i] = [];
        return arr;
    }
    public readonly Dictionary<string, int> ExtIdxByWord = new(StringComparer.Ordinal);
    public readonly List<int> ExtRanks = [];
    public double ExtLastP = double.PositiveInfinity;
    public bool ExtSorted = true;

    public readonly Dictionary<char, List<int>> ExtFirst = [];
    public readonly Dictionary<char, double> SumFirst = [];
    public readonly Dictionary<string, List<int>> ExtTwo = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> SumTwo = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<int>> ExtThree = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> SumThree = new(StringComparer.Ordinal);
    public readonly Dictionary<string, List<int>> ExtFour = new(StringComparer.Ordinal);
    public readonly Dictionary<string, double> SumFour = new(StringComparer.Ordinal);
}

public static class JsTableReader
{
    public static ReadOnlySpan<byte> ExtractJsonSpan(byte[] fileBytes)
    {
        int tick0 = Array.IndexOf(fileBytes, (byte)'`');
        int tick1 = Array.LastIndexOf(fileBytes, (byte)'`');
        if (tick0 >= 0 && tick1 > tick0)
            return fileBytes.AsSpan(tick0 + 1, tick1 - tick0 - 1);
        return fileBytes;
    }

    public static List<(string Word, double Count)> ReadWordPairs(byte[] raw, string sourceName)
    {
        ReadOnlySpan<byte> json = ExtractJsonSpan(raw);
        var reader = new Utf8JsonReader(json);
        var list = new List<(string, double)>(4096);

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartArray)
            throw new InvalidDataException($"Expected JSON array in '{sourceName}'.");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndArray) break;
            if (reader.TokenType != JsonTokenType.StartArray) { reader.Skip(); continue; }
            reader.Read();
            string w = reader.GetString() ?? "";
            reader.Read();
            double c = reader.GetDouble();
            while (reader.Read() && reader.TokenType != JsonTokenType.EndArray) { }
            if (w.Length > 0) list.Add((w, c));
        }
        return list;
    }

    public static List<(string Key, string Packed)> ReadPackedMap(byte[] raw, string sourceName)
    {
        ReadOnlySpan<byte> json = ExtractJsonSpan(raw);
        var reader = new Utf8JsonReader(json);
        var list = new List<(string, string)>(16384);

        if (!reader.Read() || reader.TokenType != JsonTokenType.StartObject)
            throw new InvalidDataException($"Expected JSON object in '{sourceName}'.");

        while (reader.Read())
        {
            if (reader.TokenType == JsonTokenType.EndObject) break;
            if (reader.TokenType != JsonTokenType.PropertyName) continue;
            string key = reader.GetString() ?? "";
            reader.Read();
            string val = reader.TokenType == JsonTokenType.String ? (reader.GetString() ?? "") : "";
            if (key.Length > 0 && val.Length > 0) list.Add((key, val));
        }
        return list;
    }
}

public sealed class StaticAssets
{
    public const double CtxMiss = 0.15;
    public const double GammaScale = 0.5;
    public const double QuantK = 8.0;
    public const int NeuralRankCap = 65536;
    public const int ExtBucketCap = 64;
    public const int ExtTypoCap = 60000;
    public const int ExtSymBucketCap = 20;
    public const double SplitMinPEn = 2e-6;
    public const double SplitMinPCs = 8e-7;

    public readonly LangTables[] Langs = new LangTables[2]; // [0] = en, [1] = cs
    public readonly Dictionary<string, double> AccentedCs = new(StringComparer.Ordinal);
    public readonly Dictionary<string, VocabEntry> CoreByWord = new(StringComparer.Ordinal);
    public readonly List<VocabEntry> CoreEntries = [];
    public readonly Dictionary<char, List<VocabEntry>> CoreByFirst = [];
    public readonly Dictionary<string, VocabEntry> SharedExtByWord = new(StringComparer.Ordinal);
    public readonly Dictionary<char, List<VocabEntry>> SharedExtByFirst = [];

    public bool HasExtended { get; private set; }
    public bool HasTrigrams { get; private set; }

    public IReadOnlyList<string> EnVocabByRank => Langs[0].VocabByRank;
    public IReadOnlyList<double> EnProbsByRank => Langs[0].ProbsByRank;
    public IReadOnlyList<string> CsVocabByRank => Langs[1].VocabByRank;
    public IReadOnlyList<double> CsProbsByRank => Langs[1].ProbsByRank;

    public static StaticAssets LoadCore(Func<string, byte[]> readAsset)
    {
        var assets = new StaticAssets();
        var wordsEn = JsTableReader.ReadWordPairs(readAsset("words-en.js"), "words-en.js");
        var wordsCs = JsTableReader.ReadWordPairs(readAsset("words-cs.js"), "words-cs.js");
        var bigramsEn = JsTableReader.ReadPackedMap(readAsset("bigrams-en.js"), "bigrams-en.js");
        var bigramsCs = JsTableReader.ReadPackedMap(readAsset("bigrams-cs.js"), "bigrams-cs.js");

        assets.InitCoreLang(0, "en", wordsEn, bigramsEn);
        assets.InitCoreLang(1, "cs", wordsCs, bigramsCs);

        foreach (var e in assets.CoreEntries)
        {
            char c = e.Key.Length > 0 ? e.Key[0] : '\0';
            if (!assets.CoreByFirst.TryGetValue(c, out var b))
            {
                b = [];
                assets.CoreByFirst[c] = b;
            }
            b.Add(e);
        }

        return assets;
    }

    public static StaticAssets LoadFull(Func<string, byte[]> readAsset)
    {
        var assets = LoadCore(readAsset);
        var trigramsEn = JsTableReader.ReadPackedMap(readAsset("trigrams-en.js"), "trigrams-en.js");
        var trigramsCs = JsTableReader.ReadPackedMap(readAsset("trigrams-cs.js"), "trigrams-cs.js");
        var wordsExtEn = JsTableReader.ReadWordPairs(readAsset("words-ext-en.js"), "words-ext-en.js");
        var wordsExtCs = JsTableReader.ReadWordPairs(readAsset("words-ext-cs.js"), "words-ext-cs.js");

        assets.SetTrigrams(0, trigramsEn);
        assets.SetTrigrams(1, trigramsCs);
        assets.HasTrigrams = true;
        assets.AddExtWords(0, wordsExtEn);
        assets.AddExtWords(1, wordsExtCs);
        assets.HasExtended = true;

        return assets;
    }

    public static StaticAssets LoadFromDirectory(string dataDir, bool full = true)
    {
        byte[] Read(string name) => File.ReadAllBytes(Path.Combine(dataDir, name));
        return full ? LoadFull(Read) : LoadCore(Read);
    }

    public PredictorEngine CreatePredictor(
        bool includeNeural,
        MiniLmTemplate? enLm = null,
        MiniLmTemplate? csLm = null,
        PersonalStore? personal = null,
        double? personalWeight = null)
    {
        var engine = new PredictorEngine(this, personalWeight ?? 0.30);
        if (includeNeural)
        {
            if (enLm is not null) engine.SetNeuralModel(0, new MiniLmInstance(enLm));
            if (csLm is not null) engine.SetNeuralModel(1, new MiniLmInstance(csLm));
        }
        if (personal is not null)
        {
            engine.SetPersonal(personal, personalWeight);
        }
        return engine;
    }

    public bool IsKnownWordInLang(int langIdx, string lowWord)
    {
        var lang = Langs[langIdx];
        if (lang.UniByWord.ContainsKey(lowWord)) return true;
        if (CoreByWord.TryGetValue(lowWord, out var ce) && (langIdx == 0 ? ce.HasEn : ce.HasCs)) return true;
        if (SharedExtByWord.TryGetValue(lowWord, out var se) && (langIdx == 0 ? se.HasEn : se.HasCs)) return true;
        return FindLangExtIdx(lang, lowWord) >= 0;
    }

    public bool IsKnownStaticWord(string lowWord) =>
        IsKnownWordInLang(0, lowWord) || IsKnownWordInLang(1, lowWord);

    public int FindLangExtIdx(LangTables lang, string word)
    {
        return lang.ExtIdxByWord.TryGetValue(word, out int idx) && lang.ExtProbs[idx] >= 0 ? idx : -1;
    }

    public double WordProbInLang(int langIdx, string word)
    {
        var lang = Langs[langIdx];
        if (lang.UniByWord.TryGetValue(word, out double u)) return u;
        if (SharedExtByWord.TryGetValue(word, out var sh))
        {
            bool has = langIdx == 0 ? sh.HasEn : sh.HasCs;
            if (has) return sh.GetP(langIdx);
        }
        int idx = FindLangExtIdx(lang, word);
        return idx >= 0 ? lang.ExtProbs[idx] : 0.0;
    }

    private void InitCoreLang(
        int langIdx,
        string id,
        List<(string Word, double Count)> words,
        List<(string Key, string Packed)> bigrams)
    {
        double splitMinP = id == "cs" ? SplitMinPCs : SplitMinPEn;
        double sum = 0.0;
        foreach (var (_, c) in words) sum += c;

        var lang = new LangTables { Id = id, LangIdx = langIdx, Sum = sum };
        foreach (var (word, count) in words)
        {
            double p = count / sum;
            string wordLow = word.ToLowerInvariant();
            string stripped = StringFolding.StripDiacritics(word);
            string key = StringFolding.MatchKey(word);

            if (!lang.RankByWord.TryGetValue(wordLow, out int rank))
            {
                rank = lang.NextRank++;
                if (rank < NeuralRankCap)
                {
                    lang.VocabByRank.Add(wordLow);
                    lang.ProbsByRank.Add(p);
                    lang.RankByWord[wordLow] = rank;
                }
            }

            if (!lang.UniByKey.ContainsKey(key)) lang.UniByKey[key] = p;
            lang.UniByWord[wordLow] = p;

            if (key.Length is >= 2 and <= 16 && p >= splitMinP)
            {
                if (!lang.SplitByKey.TryGetValue(key, out var sk))
                {
                    sk = new List<SplitCandidate>(2);
                    lang.SplitByKey[key] = sk;
                }
                if (sk.Count < 2) sk.Add(new SplitCandidate(word, wordLow, p));
            }

            if (id == "cs" && stripped != word)
            {
                double prev = AccentedCs.GetValueOrDefault(key, 0.0);
                if (p > prev) AccentedCs[key] = p;
            }

            if (!CoreByWord.TryGetValue(word, out var entry))
            {
                entry = new VocabEntry { Word = word, Key = key, CharMask = StringFolding.ComputeCharMask(key) };
                CoreByWord[word] = entry;
                CoreEntries.Add(entry);
            }
            if (langIdx == 0) { entry.PEn = p; entry.HasEn = true; entry.RankEn = rank; }
            else { entry.PCs = p; entry.HasCs = true; entry.RankCs = rank; }
        }

        foreach (var (head, packed) in bigrams)
        {
            var entry = DecodeSuccessors(packed, head, lang.UniByWord);
            lang.HeadsExact[head] = entry;
            string k = StringFolding.MatchKey(head);
            if (!lang.HeadsFolded.TryGetValue(k, out var list))
            {
                list = [entry];
                lang.HeadsFolded[k] = list;
            }
            else
            {
                list.Add(entry);
            }
        }

        Langs[langIdx] = lang;
    }

    private void SetTrigrams(int langIdx, List<(string Key, string Packed)> trigrams)
    {
        var lang = Langs[langIdx];
        foreach (var (ctx, packed) in trigrams)
        {
            var entry = DecodeSuccessors(packed, ctx, uniByWord: null);
            lang.Heads2Exact[ctx] = entry;
            int cut = ctx.IndexOf(' ');
            string k = $"{StringFolding.MatchKey(ctx[..cut])} {StringFolding.MatchKey(ctx[(cut + 1)..])}";
            if (!lang.Heads2Folded.TryGetValue(k, out var list))
            {
                list = [entry];
                lang.Heads2Folded[k] = list;
            }
            else
            {
                list.Add(entry);
            }
        }
    }

    private void AddExtWords(int langIdx, List<(string Word, double Count)> words)
    {
        var lang = Langs[langIdx];
        double splitMinP = lang.Id == "cs" ? SplitMinPCs : SplitMinPEn;
        var otherLang = Langs[1 - langIdx];

        for (int wIdx = 0; wIdx < words.Count; wIdx++)
        {
            var (word, count) = words[wIdx];
            double p = count / lang.Sum;
            string wordLow = word.ToLowerInvariant();
            string stripped = StringFolding.StripDiacritics(word);
            string key = StringFolding.MatchKey(word);

            if (!lang.RankByWord.TryGetValue(wordLow, out int rank))
            {
                rank = lang.NextRank++;
                if (rank < NeuralRankCap)
                {
                    lang.VocabByRank.Add(wordLow);
                    lang.ProbsByRank.Add(p);
                    lang.RankByWord[wordLow] = rank;
                }
            }

            if (!lang.UniByKey.ContainsKey(key)) lang.UniByKey[key] = p;
            if (lang.HeadsExact.ContainsKey(wordLow)) lang.UniByWord[wordLow] = p;

            if (key.Length is >= 2 and <= 16 && p >= splitMinP)
            {
                if (!lang.SplitByKey.TryGetValue(key, out var sk))
                {
                    sk = new List<SplitCandidate>(2);
                    lang.SplitByKey[key] = sk;
                }
                if (sk.Count < 2) sk.Add(new SplitCandidate(word, wordLow, p));
            }

            if (lang.Id == "cs" && stripped != word)
            {
                double prev = AccentedCs.GetValueOrDefault(key, 0.0);
                if (p > prev) AccentedCs[key] = p;
            }

            if (CoreByWord.TryGetValue(word, out var core))
            {
                if (langIdx == 0 && !core.HasEn) { core.PEn = p; core.HasEn = true; core.RankEn = rank; }
                else if (langIdx == 1 && !core.HasCs) { core.PCs = p; core.HasCs = true; core.RankCs = rank; }
                continue;
            }

            if (SharedExtByWord.TryGetValue(word, out var shared))
            {
                if (langIdx == 0 && !shared.HasEn) { shared.PEn = p; shared.HasEn = true; shared.RankEn = rank; }
                else if (langIdx == 1 && !shared.HasCs) { shared.PCs = p; shared.HasCs = true; shared.RankCs = rank; }
                continue;
            }

            if (FindLangExtIdx(lang, word) >= 0) continue;

            int oIdx = FindLangExtIdx(otherLang, word);
            if (oIdx >= 0)
            {
                double otherP = TombstoneLangExt(otherLang, oIdx);
                var promoted = new VocabEntry { Word = word, Key = key, CharMask = StringFolding.ComputeCharMask(key), IsExt = true };
                if (otherLang.LangIdx == 0)
                {
                    promoted.PEn = otherP; promoted.HasEn = true; promoted.RankEn = otherLang.ExtRanks[oIdx];
                    promoted.PCs = p; promoted.HasCs = true; promoted.RankCs = rank;
                }
                else
                {
                    promoted.PCs = otherP; promoted.HasCs = true; promoted.RankCs = otherLang.ExtRanks[oIdx];
                    promoted.PEn = p; promoted.HasEn = true; promoted.RankEn = rank;
                }
                SharedExtByWord[word] = promoted;
                char c0 = key.Length > 0 ? key[0] : '\0';
                if (!SharedExtByFirst.TryGetValue(c0, out var sb))
                {
                    sb = [];
                    SharedExtByFirst[c0] = sb;
                }
                sb.Add(promoted);
                continue;
            }

            int idx = lang.ExtWords.Count;
            if (p > lang.ExtLastP) lang.ExtSorted = false;
            lang.ExtLastP = p;
            lang.ExtWords.Add(word);
            lang.ExtKeys.Add(key);
            lang.ExtCharMasks.Add(StringFolding.ComputeCharMask(key));
            if (key.Length < lang.ExtByLen.Length)
                lang.ExtByLen[key.Length].Add(idx);
            lang.ExtProbs.Add(p);
            lang.ExtIdxByWord[word] = idx;
            lang.ExtRanks.Add(rank);

            if (key.Length >= 1)
            {
                if (key.Length == 1) PushBucketChar(lang.ExtFirst, lang.SumFirst, key[0], idx, p);
                else PushCappedBucketChar(lang.ExtFirst, lang.SumFirst, key[0], idx, p, lang.ExtSorted);
            }
            if (key.Length >= 2)
            {
                string k2 = key[..2];
                if (key.Length == 2) PushBucketStr(lang.ExtTwo, lang.SumTwo, k2, idx, p);
                else PushCappedBucketStr(lang.ExtTwo, lang.SumTwo, k2, idx, p, lang.ExtSorted);
            }
            if (key.Length >= 3)
            {
                string k3 = key[..3];
                if (key.Length == 3) PushBucketStr(lang.ExtThree, lang.SumThree, k3, idx, p);
                else PushCappedBucketStr(lang.ExtThree, lang.SumThree, k3, idx, p, lang.ExtSorted);
            }
            if (key.Length >= 4)
            {
                string k4 = key[..4];
                PushBucketStr(lang.ExtFour, lang.SumFour, k4, idx, p);
                if (idx < ExtTypoCap)
                {
                    Span<string> dels =
                    [
                        key.Substring(1, 3),
                        $"{key[0]}{key.Substring(2, 2)}",
                        $"{key.Substring(0, 2)}{key[3]}",
                        k4[..3],
                    ];
                    foreach (string dk in dels)
                    {
                        if (!lang.ExtSymDel.TryGetValue(dk, out var symList))
                        {
                            symList = [];
                            lang.ExtSymDel[dk] = symList;
                        }
                        if (symList.Count < ExtSymBucketCap && (symList.Count == 0 || symList[^1] != idx))
                            symList.Add(idx);
                    }
                }
            }
        }
    }

    private static double TombstoneLangExt(LangTables lang, int idx)
    {
        double oldP = lang.ExtProbs[idx];
        if (oldP < 0) return 0.0;
        lang.ExtProbs[idx] = -1.0;
        lang.ExtIdxByWord.Remove(lang.ExtWords[idx]);
        string key = lang.ExtKeys[idx];
        if (key.Length >= 1)
            lang.SumFirst[key[0]] = Math.Max(0.0, lang.SumFirst.GetValueOrDefault(key[0], 0.0) - oldP);
        if (key.Length >= 2)
        {
            string k2 = key[..2];
            lang.SumTwo[k2] = Math.Max(0.0, lang.SumTwo.GetValueOrDefault(k2, 0.0) - oldP);
        }
        if (key.Length >= 3)
        {
            string k3 = key[..3];
            lang.SumThree[k3] = Math.Max(0.0, lang.SumThree.GetValueOrDefault(k3, 0.0) - oldP);
        }
        if (key.Length >= 4)
        {
            string k4 = key[..4];
            lang.SumFour[k4] = Math.Max(0.0, lang.SumFour.GetValueOrDefault(k4, 0.0) - oldP);
        }
        return oldP;
    }

    private static void PushCappedBucketChar(Dictionary<char, List<int>> map, Dictionary<char, double> sums, char key, int idx, double p, bool sorted)
    {
        sums[key] = sums.GetValueOrDefault(key, 0.0) + p;
        if (!map.TryGetValue(key, out var b)) { b = []; map[key] = b; }
        if (!sorted || b.Count < ExtBucketCap) b.Add(idx);
    }

    private static void PushBucketChar(Dictionary<char, List<int>> map, Dictionary<char, double> sums, char key, int idx, double p)
    {
        if (!map.TryGetValue(key, out var b)) { b = []; map[key] = b; }
        b.Add(idx);
        sums[key] = sums.GetValueOrDefault(key, 0.0) + p;
    }

    private static void PushCappedBucketStr(Dictionary<string, List<int>> map, Dictionary<string, double> sums, string key, int idx, double p, bool sorted)
    {
        sums[key] = sums.GetValueOrDefault(key, 0.0) + p;
        if (!map.TryGetValue(key, out var b)) { b = []; map[key] = b; }
        if (!sorted || b.Count < ExtBucketCap) b.Add(idx);
    }

    private static void PushBucketStr(Dictionary<string, List<int>> map, Dictionary<string, double> sums, string key, int idx, double p)
    {
        if (!map.TryGetValue(key, out var b)) { b = []; map[key] = b; }
        b.Add(idx);
        sums[key] = sums.GetValueOrDefault(key, 0.0) + p;
    }

    public static DecodedSuccessors DecodeSuccessors(string packed, string head, Dictionary<string, double>? uniByWord)
    {
        string[] parts = packed.Split(' ');
        string p0 = parts[0];
        int cut0 = p0.IndexOf('|');
        int cut1 = cut0 < 0 ? -1 : p0.IndexOf('|', cut0 + 1);
        string headCode = cut0 < 0 ? p0 : p0[..cut0];
        double total = Math.Exp(double.Parse(headCode, CultureInfo.InvariantCulture) / QuantK);

        var p = new Dictionary<string, double>(parts.Length, StringComparer.Ordinal);
        double seenLower = 0.0;
        double lastP = 1.0;
        for (int i = 1; i < parts.Length; i++)
        {
            string tok = parts[i];
            int cut = tok.LastIndexOf('|');
            string w = tok[..cut];
            double c = Math.Exp(double.Parse(tok[(cut + 1)..], CultureInfo.InvariantCulture) / QuantK);
            lastP = Math.Min(1.0, c / total);
            p[w] = lastP;
            if (uniByWord is not null)
                seenLower += uniByWord.GetValueOrDefault(w, 0.0);
        }

        double gamma = CtxMiss;
        if (cut0 >= 0)
        {
            string gStr = cut1 < 0 ? p0[(cut0 + 1)..] : p0.Substring(cut0 + 1, cut1 - cut0 - 1);
            double rawGamma = Math.Min(1.0, Math.Exp(double.Parse(gStr, CultureInfo.InvariantCulture) / QuantK));
            double unseenMass = uniByWord is not null ? Math.Max(0.05, 1.0 - seenLower) : 1.0;
            gamma = GammaScale * (rawGamma / unseenMass);
        }

        double qMin = cut1 >= 0
            ? Math.Min(1.0, Math.Exp(double.Parse(p0[(cut1 + 1)..], CultureInfo.InvariantCulture) / QuantK) / total)
            : lastP;

        return new DecodedSuccessors { Head = head, P = p, Gamma = gamma, QMin = qMin };
    }
}
