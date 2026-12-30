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
        ('a', "4\u0251\u0410\u0430\u0391\u03B1\u13AA\u1D00"),
        ('u', "\u028A\u028B\u03BC\u03C5\u054D\u057D\u1D1C"),
        ('t', "7\u0167\u01AD\u0422\u0442\u03A4\u03C4\u13A2\u1D1B"),
        ('h', "\u0127\u029C\u041D\u043D\u04BA\u04BB\u0452\u045B\u0397\u0570\u13BB\u13C2"),
        ('c', "\u0188\u0421\u0441\u04AA\u04AB\u03C2\u03F2\u03F9\u13DF\u1D04"),
        ('e', "3\u0247\u01DD\u0259\u025B\u212E\u0415\u0435\u0404\u0454\u04BD\u0395\u03B5\u13AC\u1D07"),
        ('n', "\u014B\u0274\u043F\u039D\u03B7\u0578\u057C"),
        ('r', "\u024D\u027E\u0280\u0433\u0580\u13A1\u13D2"));

    /// <summary>Whether a word has letters of Latin and also of Greek, Cyrillic, Armenian or Cherokee.</summary>
    public static bool MixesAlphabets(string text)
    {
        var (latin, other) = (false, false);
        foreach (var character in text)
        {
            if (char.IsLetter(character))
            {
                latin |= IsLatin(character);
                other |= IsGreekCyrillicArmenianOrCherokee(character);
                if (latin && other)
                    return true;
            }
            // A digit or an accent is inside a word; anything else ends it.
            else if (!char.IsDigit(character) && !IsMark(character))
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
            if (IsMark(character))
                continue;
            // The small Cherokee letters are the capitals, smaller.
            var letter = character is >= '\uAB70' and <= '\uABBF' ? (char)(character - '\uAB70' + '\u13A0') : character;
            read.Append(Latin.TryGetValue(letter, out var latin) ? latin : char.ToLowerInvariant(letter));
        }
        return read.ToString();
    }

    private static bool IsMark(char character) =>
        CharUnicodeInfo.GetUnicodeCategory(character) is UnicodeCategory.NonSpacingMark or UnicodeCategory.SpacingCombiningMark or UnicodeCategory.EnclosingMark;

    private static bool IsLatin(char letter) => letter is
        >= 'A' and <= 'Z' or >= 'a' and <= 'z' or >= '\u00AA' and <= '\u02AF' and not '\u00B5' or >= '\u1D00' and <= '\u1D25' or
        >= '\u1E00' and <= '\u1EFF' or >= '\u2C60' and <= '\u2C7F' or >= '\uA722' and <= '\uA7FF' or >= '\uAB30' and <= '\uAB64';

    private static bool IsGreekCyrillicArmenianOrCherokee(char letter) => letter is
        '\u00B5' or >= '\u0370' and <= '\u052F' or >= '\u0531' and <= '\u0588' or >= '\u13A0' and <= '\u13FF' or
        >= '\u1C80' and <= '\u1C8F' or >= '\u1F00' and <= '\u1FFF' or >= '\uA640' and <= '\uA69F' or >= '\uAB70' and <= '\uABBF';

    private static Dictionary<char, char> Pairs(params (char Letter, string LookAlikes)[] letters) =>
        letters.SelectMany(item => item.LookAlikes.Select(lookAlike => (lookAlike, item.Letter))).ToDictionary(pair => pair.lookAlike, pair => pair.Letter);
}
