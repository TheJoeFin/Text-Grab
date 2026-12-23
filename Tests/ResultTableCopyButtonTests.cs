using System.Drawing;
using System.Linq;
using System.Windows.Automation;
using System.Windows.Controls;
using Text_Grab.Models;
using Text_Grab.Utilities;

namespace Tests;

public class ResultTableCopyButtonTests
{
    [WpfFact]
    public void CopyButtons_CanBeReachedWithTheKeyboard()
    {
        ResultTable table = new()
        {
            BoundingRect = new RectangleF(10, 10, 200, 100),
            ColumnLines = [100],
            RowLines = [50],
        };

        Canvas lines = ResultTableRenderer.BuildTableLines(table, includeCopyButtons: true);
        Button[] buttons = [.. lines.Children.OfType<Button>()];

        Assert.Equal(4, buttons.Length);
        Assert.All(buttons, button =>
        {
            Assert.True(button.Focusable);
            Assert.True(button.IsTabStop);
            Assert.NotNull(button.FocusVisualStyle);
            Assert.NotEmpty(AutomationProperties.GetName(button));
        });
    }
}
