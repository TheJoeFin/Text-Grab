using System;
using System.Globalization;
using System.Linq;
using System.Text;

namespace Text_Grab.Utilities;

/// <summary>
/// Compares two OCR reads of what may be the same text. Two reads of an unchanged screen often differ in a
/// letter, the case, the spacing or the punctuation, so those count as the same. A number that changed is
/// always a difference, since a counter or a clock moving on is what the user is watching for.
/// </summary>
public static class OcrTextComparer
{
    /// <summary>One misread letter is allowed for every this many, so short lines have to match.</summary>
    private const int CharactersPerAllowedMisread = 15;

    public static bool AreSameLine(string first, string second) =>
        first == second || AreSameLine(new OcrLine(first), new OcrLine(second));

    /// <summary>
    /// Whether two whole reads show the same text. A line break that moved is not a change.
    /// </summary>
    public static bool AreSameText(string first, string second)
    {
        if (first == second)
            return true;

        OcrLine[] firstLines = SplitLines(first);
        OcrLine[] secondLines = SplitLines(second);

        if (firstLines.Length == secondLines.Length
            && firstLines.Zip(secondLines).All(pair => AreSameLine(pair.First, pair.Second)))
            return true;

        return string.Concat(firstLines.Select(line => line.Folded)) == string.Concat(secondLines.Select(line => line.Folded));
    }

    /// <summary>The lines of a read that have any letters or digits in them.</summary>
    internal static OcrLine[] SplitLines(string text) =>
        [.. text.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(line => new OcrLine(line))
            .Where(line => line.Folded.Length > 0)];

    internal static bool AreSameLine(OcrLine first, OcrLine second)
    {
        if (first.Folded == second.Folded)
            return true;

        int allowedMisreads = Math.Min(first.Folded.Length, second.Folded.Length) / CharactersPerAllowedMisread;
        return allowedMisreads > 0
            && first.Digits == second.Digits
            && IsWithinDistance(first.Folded, second.Folded, allowedMisreads);
    }

    /// <summary>
    /// What <paramref name="longer"/> adds after <paramref name="shorter"/>, when it is the same line with more
    /// words on the end; null otherwise.
    /// </summary>
    internal static string? GetAddedWords(OcrLine shorter, OcrLine longer)
    {
        const int minimumLength = 4;

        if (shorter.Folded.Length < minimumLength
            || longer.Folded.Length <= shorter.Folded.Length
            || !longer.Folded.StartsWith(shorter.Folded, StringComparison.Ordinal))
            return null;

        int position = 0;
        for (int folded = 0; folded < shorter.Folded.Length; position++)
        {
            if (Fold(longer.Text[position]) is not null)
                folded++;
        }

        // "12" becoming "123" is another number rather than an added word. Scripts written without spaces
        // have no word boundary to look for.
        bool isMidWord = Fold(longer.Text[position]) is not null
            && !IsWrittenWithoutSpaces(longer.Text[position])
            && !IsWrittenWithoutSpaces(longer.Text[position - 1]);

        return isMidWord
            ? null
            : longer.Text[position..].TrimStart(' ', '\t', ',', '.', ';', ':', '!', '?');
    }

    private static bool IsWrittenWithoutSpaces(char character) => character is >= '\u2E80' and < '\uAC00';

    /// <summary>The letter as compared, with ones OCR confuses made alike; null for what is ignored.</summary>
    private static char? Fold(char character)
    {
        if (char.IsWhiteSpace(character)
            || char.IsPunctuation(character)
            || char.IsSymbol(character)
            || char.IsControl(character))
            return null;

        return char.ToLowerInvariant(character) switch
        {
            '0' => 'o',
            '1' or 'i' => 'l',
            '5' => 's',
            '8' => 'b',
            char other => other,
        };
    }

    private static string FoldText(string text)
    {
        StringBuilder folded = new(text.Length);
        foreach (char character in text)
        {
            if (Fold(character) is char letter)
                folded.Append(letter);
        }

        return folded.ToString();
    }

    /// <summary>The digits of the words that are mostly digits, reading a letter O among them as a zero.</summary>
    private static string GetDigits(string text)
    {
        StringBuilder digits = new();
        foreach (string word in text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
        {
            char[] characters = [.. word.Where(char.IsLetterOrDigit)];
            int digitCount = characters.Count(char.IsDigit);
            if (digitCount == 0 || digitCount * 2 < characters.Length)
                continue;

            foreach (char character in characters)
            {
                digits.Append(char.ToLowerInvariant(character) switch
                {
                    'o' => '0',
                    'l' or 'i' => '1',
                    's' => '5',
                    'b' => '8',
                    char other when char.IsDigit(other) =>
                        CharUnicodeInfo.GetDecimalDigitValue(other) is int value and >= 0 ? (char)('0' + value) : other,
                    char other => other,
                });
            }
        }

        return digits.ToString();
    }

    /// <summary>Levenshtein distance, given up on as soon as it must exceed <paramref name="limit"/>.</summary>
    private static bool IsWithinDistance(string first, string second, int limit)
    {
        if (Math.Abs(first.Length - second.Length) > limit)
            return false;

        int[] previous = new int[second.Length + 1];
        int[] current = new int[second.Length + 1];
        for (int column = 0; column <= second.Length; column++)
            previous[column] = column;

        for (int row = 1; row <= first.Length; row++)
        {
            Array.Fill(current, limit + 1);
            if (row <= limit)
                current[0] = row;

            int lowest = current[0];
            int lastColumn = Math.Min(second.Length, row + limit);
            for (int column = Math.Max(1, row - limit); column <= lastColumn; column++)
            {
                int substitution = previous[column - 1] + (first[row - 1] == second[column - 1] ? 0 : 1);
                current[column] = Math.Min(substitution, Math.Min(previous[column], current[column - 1]) + 1);
                lowest = Math.Min(lowest, current[column]);
            }

            if (lowest > limit)
                return false;

            (previous, current) = (current, previous);
        }

        return previous[second.Length] <= limit;
    }

    /// <summary>A line with the forms it is compared by, so each is worked out once.</summary>
    internal sealed class OcrLine(string text)
    {
        public string Text { get; } = text;
        public string Folded { get; } = FoldText(text);
        public string Digits { get; } = GetDigits(text);
    }
}
