using System.Text.Json;

namespace QType.Engine;

public sealed class PersonalStore
{
    public const int WordsCap = 20000;
    public const int CtxCap = 50000;
    public const int MaxImportBytes = 5 * 1024 * 1024;
    public const int MaxCount = 100_000_000;
    public const int PinCount = 3;
    public const int PersonalMinCount = 2;
    public const int DecayLimit = 50000;
    public const double Backoff = 0.4;

    public const double MinPersonalWeight = 0.05;
    public const double MaxPersonalWeight = 0.85;

    public int Day { get; set; }
    public double? Weight { get; set; }
    public readonly List<string> UniOrder = [];
    public readonly Dictionary<string, int> Uni = new(StringComparer.Ordinal);
    public readonly Dictionary<string, int> Seen = new(StringComparer.Ordinal);
    public readonly Dictionary<string, Dictionary<string, int>> Bi = new(StringComparer.Ordinal);
    public readonly Dictionary<string, Dictionary<string, int>> Tri = new(StringComparer.Ordinal);
    public readonly HashSet<string> Blocked = new(StringComparer.Ordinal);
    public readonly List<string> PinnedOrder = [];
    public readonly HashSet<string> Pinned = new(StringComparer.Ordinal);

    public long Total { get; private set; }
    public readonly Dictionary<string, long> BiTotals = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> HeadByKey = new(StringComparer.Ordinal);
    public readonly Dictionary<string, long> TriTotals = new(StringComparer.Ordinal);
    public readonly Dictionary<string, string> CtxByKey = new(StringComparer.Ordinal);

    public static int DayNumber(long nowMs) => (int)(nowMs / 86_400_000L);

    public void AddOrSetUni(string word, int count)
    {
        if (!Uni.ContainsKey(word)) UniOrder.Add(word);
        Uni[word] = count;
    }

    public void AddPinned(string word)
    {
        if (Pinned.Add(word)) PinnedOrder.Add(word);
    }

    public void RebuildIndex()
    {
        Total = 0;
        foreach (int c in Uni.Values) Total += c;

        BiTotals.Clear();
        HeadByKey.Clear();
        foreach (var (key, succ) in Bi)
        {
            long t = 0;
            foreach (int c in succ.Values) t += c;
            BiTotals[key] = t;
            string fold = StringFolding.FoldKey(key);
            if (!HeadByKey.TryGetValue(fold, out string? cur) || t > BiTotals.GetValueOrDefault(cur, 0))
                HeadByKey[fold] = key;
        }

        TriTotals.Clear();
        CtxByKey.Clear();
        foreach (var (key, succ) in Tri)
        {
            long t = 0;
            foreach (int c in succ.Values) t += c;
            TriTotals[key] = t;
            string fold = StringFolding.FoldKey(key);
            if (!CtxByKey.TryGetValue(fold, out string? cur) || t > TriTotals.GetValueOrDefault(cur, 0))
                CtxByKey[fold] = key;
        }
    }

    public (double Prob, bool HasContext) ProbWithContext(string word, string prevKey, string prev2Key, bool atStart)
    {
        if (Total <= 0) return (0.0, false);
        double mult = 1.0;
        if (!string.IsNullOrEmpty(prevKey) && !string.IsNullOrEmpty(prev2Key))
        {
            if (CtxByKey.TryGetValue($"{prev2Key} {prevKey}", out string? c))
            {
                if (Tri.TryGetValue(c, out var triSucc) && triSucc.TryGetValue(word, out int n) && n > 0)
                {
                    return ((double)n / TriTotals[c], true);
                }
                mult = Backoff;
            }
        }

        string? head = atStart
            ? StringFolding.SentStart
            : (!string.IsNullOrEmpty(prevKey) && HeadByKey.TryGetValue(prevKey, out string? hk) ? hk : null);

        if (head is not null && Bi.TryGetValue(head, out var biSucc) && biSucc.TryGetValue(word, out int bc) && bc > 0)
        {
            return (mult * ((double)bc / BiTotals[head]), true);
        }

        if (Uni.TryGetValue(word, out int u) && u > 0)
        {
            return (mult * Backoff * ((double)u / Total), false);
        }
        return (0.0, false);
    }

    public static PersonalStore FromJsonBytes(ReadOnlySpan<byte> utf8)
    {
        using var doc = JsonDocument.Parse(utf8.ToArray());
        var root = doc.RootElement;
        var store = new PersonalStore();
        if (root.ValueKind != JsonValueKind.Object) return store;
        if (!root.TryGetProperty("v", out var vProp) || vProp.ValueKind != JsonValueKind.Number) return store;
        int v = vProp.GetInt32();
        if (v is not (1 or 2)) return store;

        store.Day = root.TryGetProperty("day", out var dProp) && dProp.ValueKind == JsonValueKind.Number
            ? dProp.GetInt32()
            : DayNumber(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());

        if (root.TryGetProperty("weight", out var wProp) && wProp.ValueKind == JsonValueKind.Number &&
            wProp.TryGetDouble(out double wVal) && double.IsFinite(wVal) &&
            wVal >= MinPersonalWeight && wVal <= MaxPersonalWeight)
        {
            store.Weight = Math.Round(wVal, 3);
        }

        if (root.TryGetProperty("uni", out var uniEl) && uniEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in uniEl.EnumerateObject())
            {
                if (store.Uni.Count >= WordsCap) break;
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int c) && c >= 1 && StringFolding.IsValidWord(p.Name))
                {
                    store.AddOrSetUni(p.Name, Math.Min(c, MaxCount));
                }
            }
        }

        if (root.TryGetProperty("seen", out var seenEl) && seenEl.ValueKind == JsonValueKind.Object)
        {
            foreach (var p in seenEl.EnumerateObject())
            {
                if (store.Seen.Count >= WordsCap) break;
                if (p.Value.ValueKind == JsonValueKind.Number && p.Value.TryGetInt32(out int c) && c >= 1 && StringFolding.IsValidWord(p.Name))
                {
                    store.Seen[p.Name] = Math.Min(c, MaxCount);
                }
            }
        }

        ReadNestedMap(root, "bi", StringFolding.IsValidBiKey, store.Bi);
        ReadNestedMap(root, "tri", StringFolding.IsValidTriKey, store.Tri);

        if (root.TryGetProperty("blocked", out var blkEl) && blkEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in blkEl.EnumerateArray())
            {
                if (store.Blocked.Count >= WordsCap) break;
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string s && StringFolding.IsValidWord(s))
                    store.Blocked.Add(s);
            }
        }

        if (root.TryGetProperty("pinned", out var pinEl) && pinEl.ValueKind == JsonValueKind.Array)
        {
            foreach (var item in pinEl.EnumerateArray())
            {
                if (store.Pinned.Count >= WordsCap) break;
                if (item.ValueKind == JsonValueKind.String && item.GetString() is string s && StringFolding.IsValidWord(s))
                    store.AddPinned(s);
            }
        }

        // Enforce constructor invariants matching PersonalModel in engine/prediction.js.
        foreach (string bw in store.Blocked)
        {
            if (store.Uni.Remove(bw)) store.UniOrder.Remove(bw);
            store.Seen.Remove(bw);
            if (store.Pinned.Remove(bw)) store.PinnedOrder.Remove(bw);
            store.Bi.Remove(bw);
            foreach (string ctx in store.Tri.Keys.ToList())
            {
                int cut = ctx.IndexOf(' ');
                if (ctx[..cut] == bw || ctx[(cut + 1)..] == bw) store.Tri.Remove(ctx);
            }
            foreach (var map in new[] { store.Bi, store.Tri })
            {
                foreach (string k in map.Keys.ToList())
                {
                    map[k].Remove(bw);
                    if (map[k].Count == 0) map.Remove(k);
                }
            }
        }

        foreach (string sk in store.Seen.Keys.ToList())
        {
            if (!store.Uni.ContainsKey(sk)) store.Seen.Remove(sk);
        }

        foreach (string pw in store.PinnedOrder.ToList())
        {
            if (store.Uni.Count >= WordsCap && !store.Uni.ContainsKey(pw))
            {
                store.Pinned.Remove(pw);
                store.PinnedOrder.Remove(pw);
                continue;
            }
            if (store.Uni.GetValueOrDefault(pw, 0) < PinCount)
                store.AddOrSetUni(pw, PinCount);
        }

        store.RebuildIndex();
        return store;
    }

    private static void ReadNestedMap(
        JsonElement root,
        string propName,
        Func<string, bool> keyOk,
        Dictionary<string, Dictionary<string, int>> dst)
    {
        if (!root.TryGetProperty(propName, out var el) || el.ValueKind != JsonValueKind.Object)
            return;

        int totalPairs = 0;
        foreach (var ctxProp in el.EnumerateObject())
        {
            if (dst.Count >= CtxCap || totalPairs >= CtxCap) break;
            if (!keyOk(ctxProp.Name) || ctxProp.Value.ValueKind != JsonValueKind.Object) continue;
            var succ = new Dictionary<string, int>(StringComparer.Ordinal);
            int capHere = Math.Min(WordsCap, CtxCap - totalPairs);
            foreach (var sProp in ctxProp.Value.EnumerateObject())
            {
                if (succ.Count >= capHere) break;
                if (sProp.Value.ValueKind == JsonValueKind.Number &&
                    sProp.Value.TryGetInt32(out int c) &&
                    c >= 1 &&
                    StringFolding.IsValidWord(sProp.Name))
                {
                    succ[sProp.Name] = Math.Min(c, MaxCount);
                }
            }
            if (succ.Count > 0)
            {
                dst[ctxProp.Name] = succ;
                totalPairs += succ.Count;
            }
        }
    }
}
