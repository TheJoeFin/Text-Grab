using System;
using System.Collections.Generic;
using System.Linq;
using System.Text;
using System.Text.RegularExpressions;
using Text_Grab.Utilities;

namespace Text_Grab;

public static class StringBuilderExtensions
{
    public static void CharDictionaryReplace(this StringBuilder stringBuilder, Dictionary<char, char> charDictionary)
    {
        foreach (char key in charDictionary.Keys)
        {
            stringBuilder.Replace(key, charDictionary[key]);
        }
    }

    public static void RemoveTrailingNewlines(this StringBuilder text)
    {
        while (text.Length > 0 && (text[^1] == '\n' || text[^1] == '\r'))
            text.Length--;
    }

    public static void ReplaceGreekOrCyrillicWithLatin(this StringBuilder stringBuilder)
    {
        stringBuilder.CharDictionaryReplace(StringMethods.GreekCyrillicLatinMap);
    }

    public static void TryFixToLetters(this StringBuilder stringBuilder)
    {
        stringBuilder.CharDictionaryReplace(StringMethods.NumbersToLetters);
    }

    public static void TryToFixToNumbers(this StringBuilder stringBuilder)
    {
        stringBuilder.CharDictionaryReplace(StringMethods.LettersToNumbers);
    }

    public static string TryFixEveryWordLetterNumberErrors(this StringBuilder stringToFix)
    {
        string[] listOfWords = stringToFix.ToString().Split(' ');
        List<string> fixedWords = new();

        foreach (string word in listOfWords)
        {
            string newWord = word.TryFixNumberLetterErrors();
            fixedWords.Add(newWord);
        }
        string joinedString = string.Join(' ', fixedWords.ToArray());
        joinedString = joinedString.Replace("\t ", "\t");
        joinedString = joinedString.Replace("\r ", "\r");
        joinedString = joinedString.Replace("\n ", "\n");
        return joinedString.Trim();
    }

    // Hebrew, Arabic and their presentation forms (U+0590-U+08FF, U+FB1D-U+FDFF, U+FE70-U+FEFF)
    private static readonly Regex _rightToLeftScriptRegex = new(@"[\u0590-\u08FF\uFB1D-\uFDFF\uFE70-\uFEFF]");

    public static void ReverseWordsForRightToLeft(this StringBuilder text)
    {
        string[] textListLines = text.ToString().Split(new char[] { '\n', '\r' });
        Regex regexSpaceJoiningWord = new(@"(^[\p{L}-[\p{Lo}]]|\p{Nd}$)|.{2,}");

        _ = text.Clear();
        foreach (string textLine in textListLines)
        {
            // A line without Hebrew/Arabic-script characters comes from an engine that already returns its words in order (e.g. Latin text); reversing it would scramble it
            if (!_rightToLeftScriptRegex.IsMatch(textLine))
            {
                _ = text.Append(textLine);
                if (textLine.Length > 0)
                    _ = text.Append(Environment.NewLine);
                continue;
            }

            bool firstWord = true;
            bool isPrevWordSpaceJoining = false;
            List<string> wordArray = textLine.Split().ToList();
            wordArray.Reverse();

            foreach (string wordText in wordArray)
            {
                bool isThisWordSpaceJoining = regexSpaceJoiningWord.IsMatch(wordText);

                if (firstWord || !isThisWordSpaceJoining && !isPrevWordSpaceJoining)
                    _ = text.Append(wordText);
                else
                    _ = text.Append(' ').Append(wordText);

                firstWord = false;
                isPrevWordSpaceJoining = isThisWordSpaceJoining;
            }

            if (textLine.Length > 0)
                _ = text.Append(Environment.NewLine);
        }
    }
}