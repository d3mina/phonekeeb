using System.Globalization;
using System.Text;

namespace QType.Engine;

public static class StringFolding
{
    public const int MaxWordLen = 24;
    public const string SentStart = "\u0001";

    public static bool HasNonAscii(string s)
    {
        foreach (char c in s)
        {
            if (c > 0x7F) return true;
        }
        return false;
    }

    public static bool HasInWordPunct(string s)
    {
        foreach (char c in s)
        {
            if (c is '\'' or '\u2019' or '-') return true;
        }
        return false;
    }

    public static bool ContainsCzechDiacritics(string s)
    {
        foreach (char c in s)
        {
            if ("áčďéěíňóřšťúůýžÁČĎÉĚÍŇÓŘŠŤÚŮÝŽ".Contains(c)) return true;
        }
        return false;
    }

    public static bool ContainsEnglishApostrophe(string s)
    {
        foreach (char c in s)
        {
            if (c is '\'' or '\u2019') return true;
        }
        return false;
    }

    public static string StripDiacritics(string word)
    {
        if (!HasNonAscii(word)) return word;
        string nfd = word.Normalize(NormalizationForm.FormD);
        var sb = new StringBuilder(nfd.Length);
        foreach (char c in nfd)
        {
            if (c is < '\u0300' or > '\u036F')
                sb.Append(c);
        }
        return sb.ToString();
    }

    public static string MatchKey(string word)
    {
        string s = HasNonAscii(word)
            ? StripDiacritics(word).ToLowerInvariant()
            : word.ToLowerInvariant();
        if (!HasInWordPunct(s)) return s;
        var sb = new StringBuilder(s.Length);
        foreach (char c in s)
        {
            if (c is not ('\'' or '\u2019' or '-'))
                sb.Append(c);
        }
        return sb.ToString();
    }

    public static bool HasSurfaceMark(string word) =>
        StripDiacritics(word) != word || HasInWordPunct(word);

    public static string ApplyPrefixCase(string word, string prefix)
    {
        if (string.IsNullOrEmpty(prefix) || string.IsNullOrEmpty(word)) return word;

        var letters = new List<Rune>(prefix.Length);
        foreach (Rune r in prefix.EnumerateRunes())
        {
            if (IsUnicodeLetter(r)) letters.Add(r);
        }
        if (letters.Count == 0) return word;

        static bool IsUpperRune(Rune r)
        {
            string s = r.ToString();
            return s == s.ToUpperInvariant() && s != s.ToLowerInvariant();
        }

        if (letters.Count >= 2 && letters.All(IsUpperRune))
            return word.ToUpperInvariant();

        if (IsUpperRune(letters[0]))
        {
            if (word != word.ToLowerInvariant()) return word;
            var sb = new StringBuilder(word.Length);
            bool replaced = false;
            foreach (Rune r in word.EnumerateRunes())
            {
                if (!replaced && IsUnicodeLetter(r))
                {
                    sb.Append(r.ToString().ToUpperInvariant());
                    replaced = true;
                }
                else
                {
                    sb.Append(r.ToString());
                }
            }
            return sb.ToString();
        }

        return word;
    }

    public static bool IsValidWord(string? w)
    {
        if (string.IsNullOrEmpty(w) || w.Length < 1 || w.Length > MaxWordLen)
            return false;

        bool hasLetter = false;
        foreach (Rune r in w.EnumerateRunes())
        {
            if (IsUnicodeLetter(r))
            {
                hasLetter = true;
            }
            else if (!IsUnicodeNumber(r) && r.Value is not ('\'' or '\u2019' or '-'))
            {
                return false;
            }
        }
        return hasLetter;
    }

    public static bool IsValidBiKey(string k) =>
        k == SentStart || IsValidWord(k);

    public static bool IsValidTriKey(string k)
    {
        if (string.IsNullOrEmpty(k)) return false;
        int cut = k.IndexOf(' ');
        if (cut <= 0 || k.IndexOf(' ', cut + 1) != -1) return false;
        return IsValidWord(k[..cut]) && IsValidWord(k[(cut + 1)..]);
    }

    public static string FoldKey(string key)
    {
        if (key == SentStart) return key;
        int cut = key.IndexOf(' ');
        if (cut < 0) return MatchKey(key);
        return $"{MatchKey(key[..cut])} {MatchKey(key[(cut + 1)..])}";
    }

    public static bool WithinOneEditPrefix(string key, string p, bool allowSwap = true, int minExtraDelLen = 2)
    {
        int n = p.Length;
        if (key.Length >= n)
        {
            int i = 0;
            while (i < n && key[i] == p[i]) i++;
            if (i < n)
            {
                bool subOk = true;
                for (int j = i + 1; j < n; j++)
                {
                    if (key[j] != p[j]) { subOk = false; break; }
                }
                if (subOk) return true;

                if (allowSwap && i + 1 < n && key[i] == p[i + 1] && key[i + 1] == p[i])
                {
                    bool swapOk = true;
                    for (int j = i + 2; j < n; j++)
                    {
                        if (key[j] != p[j]) { swapOk = false; break; }
                    }
                    if (swapOk) return true;
                }
            }
        }

        if (key.Length >= n + 1)
        {
            int i = 0;
            while (i < n && key[i] == p[i]) i++;
            bool ok = true;
            for (int j = i; j < n; j++)
            {
                if (key[j + 1] != p[j]) { ok = false; break; }
            }
            if (ok) return true;
        }

        if (n >= minExtraDelLen && key.Length >= n - 1)
        {
            int i = 0;
            while (i < n - 1 && key[i] == p[i]) i++;
            bool ok = true;
            for (int j = i; j < n - 1; j++)
            {
                if (key[j] != p[j + 1]) { ok = false; break; }
            }
            if (ok) return true;
        }

        return false;
    }

    public static ulong ComputeCharMask(string key)
    {
        ulong mask = 0;
        for (int i = 0; i < key.Length; i++)
        {
            char c = key[i];
            int bit = c is >= 'a' and <= 'z' ? (c - 'a')
                : c is >= '0' and <= '9' ? (26 + (c - '0'))
                : (36 + (c & 15));
            mask |= 1UL << bit;
        }
        return mask;
    }

    public static int CountBackspaceUnits(ReadOnlySpan<char> text)
    {
        int count = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char c = text[i];
            if (c == '\r' && i + 1 < text.Length && text[i + 1] == '\n')
            {
                count++;
                i++;
                continue;
            }
            if (char.IsHighSurrogate(c) && i + 1 < text.Length && char.IsLowSurrogate(text[i + 1]))
            {
                count++;
                i++;
                continue;
            }
            count++;
        }
        return count;
    }

    public static bool IsUnicodeLetter(Rune r) =>
        Rune.GetUnicodeCategory(r) is
            UnicodeCategory.UppercaseLetter or
            UnicodeCategory.LowercaseLetter or
            UnicodeCategory.TitlecaseLetter or
            UnicodeCategory.ModifierLetter or
            UnicodeCategory.OtherLetter;

    public static bool IsUnicodeNumber(Rune r) =>
        Rune.GetUnicodeCategory(r) is
            UnicodeCategory.DecimalDigitNumber or
            UnicodeCategory.LetterNumber or
            UnicodeCategory.OtherNumber;
}
