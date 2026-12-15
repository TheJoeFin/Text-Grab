using System.Windows.Controls;
using System.Windows.Media;
using Text_Grab.Controls;
using Text_Grab.Models;

namespace Tests;

public class WordBorderTests
{
    [WpfFact]
    public void ParagraphDisplayText_KeepsLogicalWordSingleLine()
    {
        WordBorder wordBorder = new()
        {
            KeepSingleLineOutput = true,
            DisplayLineHeight = 18,
            DisplayText = $"Static cling{Environment.NewLine}is useful"
        };

        Assert.Equal("Static cling is useful", wordBorder.Word);
        Assert.Equal($"Static cling{Environment.NewLine}is useful", wordBorder.DisplayText);
        Assert.True(wordBorder.KeepSingleLineOutput);
    }

    [WpfFact]
    public void DisplayFontSize_SizesMultiLineTextAndSurvivesInfoRoundTrip()
    {
        WordBorder wordBorder = new()
        {
            Width = 300,
            Height = 40,
            KeepSingleLineOutput = true,
            DisplayLineHeight = 20,
            DisplayText = "1. First step\n3. Third step",
        };

        TextBox textBox = Assert.IsType<TextBox>(wordBorder.FindName("EditWordTextBox"));
        Assert.Equal(15, textBox.FontSize, 3);
        Assert.Equal(20, (double)textBox.GetValue(TextBlock.LineHeightProperty), 3);

        // Table cells space their lines wider than the text is tall: the font keeps its own size.
        wordBorder.DisplayFontSize = 11;
        Assert.Equal(11, textBox.FontSize, 3);
        Assert.Equal(20, (double)textBox.GetValue(TextBlock.LineHeightProperty), 3);

        WordBorderInfo info = WordBorderInfoFactory.Create(wordBorder);
        Assert.Equal(11, info.DisplayFontSize, 3);

        WordBorder restored = new(info);
        TextBox restoredTextBox = Assert.IsType<TextBox>(restored.FindName("EditWordTextBox"));
        Assert.Equal(11, restored.DisplayFontSize, 3);
        Assert.Equal(11, restoredTextBox.FontSize, 3);
        Assert.Equal("1. First step 3. Third step", restored.Word);
    }

    [WpfFact]
    public void TextSetInCode_IsNotReportedAsAnEdit()
    {
        WordBorder wordBorder = new() { Word = "Level 1" };
        wordBorder.DisplayText = "1. First step\n3. Third step";
        wordBorder.Word = "Level 2";

        // The debounce that reports typing to the Grab Frame (marking unsaved edits) never starts.
        System.Windows.Threading.DispatcherTimer debounceTimer = Assert.IsType<System.Windows.Threading.DispatcherTimer>(
            typeof(WordBorder)
                .GetField("debounceTimer", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(wordBorder));
        Assert.False(debounceTimer.IsEnabled);
    }

    [WpfFact]
    public void SetAsBarcode_MarksOnlySupportedLinks()
    {
        foreach (string target in new[] { @"\\192.0.2.5\share\evil.jpg", "file://example.invalid/share/evil.jpg", "ms-settings:display" })
        {
            WordBorder wordBorder = new() { Word = target };
            wordBorder.SetAsBarcode();

            TextBox textBox = Assert.IsType<TextBox>(wordBorder.FindName("EditWordTextBox"));
            Assert.NotEqual(Colors.Blue, (textBox.Background as SolidColorBrush)?.Color);
        }

        foreach (string target in new[] { "https://example.invalid/", "mailto:user@example.invalid", "tel:+15551234567" })
        {
            WordBorder supportedWordBorder = new() { Word = target };
            supportedWordBorder.SetAsBarcode();

            TextBox supportedTextBox = Assert.IsType<TextBox>(supportedWordBorder.FindName("EditWordTextBox"));
            Assert.Equal(Colors.Blue, Assert.IsType<SolidColorBrush>(supportedTextBox.Background).Color);
        }
    }
}
