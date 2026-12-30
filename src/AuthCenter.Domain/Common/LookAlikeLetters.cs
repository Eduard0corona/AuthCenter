using System.Globalization;
using System.Text;

namespace AuthCenter.Domain.Common;

/// <summary>What a text looks like, whatever alphabets its letters are from.</summary>
public static class LookAlikeLetters
{
    /// <summary>
    /// What reads as each letter of "authcenter", as it is written: a capital may look like another letter
    /// than its small one, as the Greek eta does ("Η", "η").
    /// </summary>
    private static readonly Dictionary<char, char> Latin = Pairs(
        ('a', "4\u0251\u0410\u0430\u0391\u03B1\u13AA\u1D00\u15C5\u2C80\u2C81\uA4EE"),
        ('u', "\u028A\u028B\u03BC\u03C5\u054D\u057D\u1D1C\u144C\uA4F4"),
        ('t', "7\u0167\u01AD\u0422\u0442\u03A4\u03C4\u13A2\u1D1B\u2CA6\u2CA7\uA4D4"),
        ('h', "\u0127\u029C\u041D\u043D\u04BA\u04BB\u0452\u045B\u0397\u0570\u13BB\u13C2\u157C\u2C8E\u2C8F\uA4E7"),
        ('c', "\u0188\u0421\u0441\u04AA\u04AB\u03C2\u03F2\u03F9\u13DF\u1D04\u1455\u2CA4\u2CA5\uA4DA"),
        ('e', "3\u0247\u01DD\u0259\u025B\u212E\u0415\u0435\u0404\u0454\u04BD\u0395\u03B5\u13AC\u1D07\u15F4\u2C88\u2C89\uA4F0"),
        ('n', "\u014B\u0274\u043F\u039D\u03B7\u0578\u057C\u144E\u2C9A\u2C9B\uA4E0"),
        ('r', "\u024D\u027E\u0280\u0433\u0580\u13A1\u13D2\u1587\uA4E3"));

    /// <summary>
    /// Whether a word has letters of Latin and also of another alphabet. Those of Chinese, Japanese and Korean
    /// do not count: they look like no Latin letter, and it is usual to write them next to it.
    /// </summary>
    public static bool MixesAlphabets(string text)
    {
        var (latin, other) = (false, false);
        // By whole characters: those of some alphabets take two.
        foreach (var character in text.EnumerateRunes())
        {
            if (Rune.IsLetter(character))
            {
                if (IsLatin(character.Value))
                    latin = true;
                else if (!IsEastAsian(character.Value))
                    other = true;
                if (latin && other)
                    return true;
            }
            // A digit or an accent is inside a word; anything else ends it.
            else if (!Rune.IsDigit(character) && !IsMark(Rune.GetUnicodeCategory(character)))
                (latin, other) = (false, false);
        }
        return false;
    }

    /// <summary>
    /// The text in lower-case Latin as it is read: without accents, and with the look-alikes of the letters
    /// of "authcenter" (3, 4 and 7 included) as those letters.
    /// </summary>
    public static string AsRead(string text)
    {
        var read = new StringBuilder(text.Length);
        foreach (var character in text.Normalize(NormalizationForm.FormKD))
        {
            if (IsMark(CharUnicodeInfo.GetUnicodeCategory(character)))
                continue;
            // The small Cherokee letters are the capitals, smaller.
            var letter = character is >= '\uAB70' and <= '\uABBF' ? (char)(character - '\uAB70' + '\u13A0') : character;
            read.Append(Latin.TryGetValue(letter, out var latin) ? latin : char.ToLowerInvariant(letter));
        }
        return read.ToString();
    }

    private static bool IsMark(UnicodeCategory category) =>
        category is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    /// <summary>With the letters that are written as a sign, such as the one in "Hawai\u02BBi".</summary>
    private static bool IsLatin(int letter) => letter is
        >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= 0x00AA and <= 0x02FF and not 0x00B5 or >= 0x1D00 and <= 0x1D25 or
        >= 0x1D2C and <= 0x1DBF or >= 0x1E00 and <= 0x1EFF or >= 0x2C60 and <= 0x2C7F or >= 0xA722 and <= 0xA7FF or >= 0xAB30 and <= 0xAB64;

    private static bool IsEastAsian(int letter) => letter is
        >= 0x2E80 and <= 0x9FFF or >= 0xA960 and <= 0xA97F or >= 0xAC00 and <= 0xD7FF or >= 0xF900 and <= 0xFAFF or >= 0x20000;

    private static Dictionary<char, char> Pairs(params (char Letter, string LookAlikes)[] letters) =>
        letters.SelectMany(item => item.LookAlikes.Select(lookAlike => (lookAlike, item.Letter))).ToDictionary(pair => pair.lookAlike, pair => pair.Letter);
}
