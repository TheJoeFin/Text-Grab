using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using Text_Grab.Controls;
using Text_Grab.Models;
using Text_Grab.UndoRedoOperations;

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
    public void UndoingAWordChange_BringsBackTheLinesOfAMultiLineCell()
    {
        const string cellText = "1. First step\n3. Third step";
        WordBorder wordBorder = new() { KeepSingleLineOutput = true, DisplayLineHeight = 20, DisplayText = cellText };
        UndoRedo undoRedo = new();

        wordBorder.Word = "Changed";
        undoRedo.InsertUndoRedoOperation(UndoRedoOperation.ChangeWord, new GrabFrameOperationArgs
        {
            WordBorder = wordBorder,
            OldDisplayText = cellText,
            NewDisplayText = wordBorder.DisplayText,
        });

        undoRedo.Undo();
        Assert.Equal(cellText, wordBorder.DisplayText);
        Assert.Equal("1. First step 3. Third step", wordBorder.Word);

        undoRedo.Redo();
        Assert.Equal("Changed", wordBorder.DisplayText);
    }

    [WpfFact]
    public void ScalingTheCanvas_ScalesBoxesOnlyTheHistoryHolds()
    {
        static WordBorder NewBox() => new() { Left = 10, Top = 20, Width = 30, Height = 40 };
        WordBorder live = NewBox();
        WordBorder removed = NewBox();
        WordBorder undone = NewBox();
        Canvas canvas = new();
        List<WordBorder> onCanvas = [live, removed, undone];
        foreach (WordBorder wordBorder in onCanvas)
            canvas.Children.Add(wordBorder);

        UndoRedo undoRedo = new();
        undoRedo.InsertUndoRedoOperation(UndoRedoOperation.ResizeWordBorder, new GrabFrameOperationArgs
        {
            WordBorder = live,
            OldSize = new Rect(1, 2, 3, 4),
            NewSize = new Rect(10, 20, 30, 40),
        });
        undoRedo.EndTransaction();
        canvas.Children.Remove(removed);
        onCanvas.Remove(removed);
        undoRedo.InsertUndoRedoOperation(UndoRedoOperation.RemoveWordBorder, new GrabFrameOperationArgs
        {
            RemovingWordBorders = [removed],
            WordBorders = onCanvas,
            GrabFrameCanvas = canvas,
        });
        undoRedo.EndTransaction();
        undoRedo.InsertUndoRedoOperation(UndoRedoOperation.AddWordBorder, new GrabFrameOperationArgs
        {
            WordBorder = undone,
            WordBorders = onCanvas,
            GrabFrameCanvas = canvas,
        });
        undoRedo.EndTransaction();
        undoRedo.Undo();

        // As a zoom of the frozen frame does: the boxes on the canvas, then the history.
        foreach (WordBorder wordBorder in onCanvas)
            wordBorder.ScalePosition(2, 3);
        undoRedo.ScaleHistory(2, 3, onCanvas);

        foreach (WordBorder wordBorder in new[] { live, removed, undone })
            Assert.Equal(new Rect(20, 60, 60, 120), new Rect(wordBorder.Left, wordBorder.Top, wordBorder.Width, wordBorder.Height));

        undoRedo.Undo();
        Assert.Contains(removed, onCanvas);
        undoRedo.Undo();
        Assert.Equal(new Rect(2, 6, 6, 12), new Rect(live.Left, live.Top, live.Width, live.Height));
    }

    [WpfFact]
    public void ABoxPutBackOnTheCanvas_LaysOutItsTextAgain()
    {
        WordBorder wordBorder = new() { Width = 100, Height = 40, KeepSingleLineOutput = true, DisplayLineHeight = 20, DisplayText = "a\nb" };
        TextBox textBox = Assert.IsType<TextBox>(wordBorder.FindName("EditWordTextBox"));

        wordBorder.RaiseEvent(new RoutedEventArgs(FrameworkElement.UnloadedEvent));
        wordBorder.RaiseEvent(new RoutedEventArgs(FrameworkElement.LoadedEvent));

        wordBorder.Width = 200;
        wordBorder.Measure(new Size(200, 40));
        wordBorder.Arrange(new Rect(0, 0, 200, 40));
        wordBorder.UpdateLayout();

        // The size handler it dropped when it left is back.
        Assert.Equal(198, textBox.Width, 3);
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
