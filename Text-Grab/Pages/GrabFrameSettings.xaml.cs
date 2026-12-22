using System;
using System.Windows;
using System.Windows.Controls;
using Text_Grab.Properties;
using Text_Grab.Utilities;
using Text_Grab.Views;

namespace Text_Grab.Pages;
/// <summary>
/// Interaction logic for GrabFrameSettings.xaml
/// </summary>
public partial class GrabFrameSettings : Page
{
    private readonly Settings DefaultSettings = AppUtilities.TextGrabSettings;
    private bool _loaded = false;

    public GrabFrameSettings()
    {
        InitializeComponent();
    }

    private void Page_Loaded(object sender, RoutedEventArgs e)
    {
        GrabFrameAutoOcrCheckBox.IsChecked = DefaultSettings.GrabFrameAutoOcr;
        GrabFrameUpdateEtwCheckBox.IsChecked = DefaultSettings.GrabFrameUpdateEtw;
        CloseFrameOnGrabCheckBox.IsChecked = DefaultSettings.CloseFrameOnGrab;
        GrabFrameEnlargeSmallGrabsCheckBox.IsChecked = DefaultSettings.GrabFrameEnlargeSmallGrabs;
        GrabFrameReadBarcodesCheckBox.IsChecked = DefaultSettings.GrabFrameReadBarcodes;
        GrabFrameTranslationCheckBox.IsChecked = DefaultSettings.GrabFrameTranslationEnabled;
        GrabFrameTranslationLanguageText.Text = DefaultSettings.GrabFrameTranslationLanguage;
        GrabFrameTranslationLanguageText.IsEnabled = DefaultSettings.GrabFrameTranslationEnabled;

        GrabFrameUnfreezeOnMoveCheckBox.IsChecked = DefaultSettings.GrabFrameUnfreezeOnMove;
        switch (GrabFrame.ParseFreezeBehavior(DefaultSettings.GrabFrameFreezeBehavior))
        {
            case GrabFrameFreezeBehavior.Never:
                NeverFreezeRadio.IsChecked = true;
                break;
            case GrabFrameFreezeBehavior.FrameLoaded:
                FrameLoadedFreezeRadio.IsChecked = true;
                break;
            case GrabFrameFreezeBehavior.FocusLost:
            default:
                FocusLostFreezeRadio.IsChecked = true;
                break;
        }

        GrabFrameAutoGrabMode autoGrabMode = GrabFrame.ParseAutoGrabMode(DefaultSettings.GrabFrameAutoGrabMode);
        RadioButton autoGrabRadio = autoGrabMode switch
        {
            GrabFrameAutoGrabMode.Timer => TimerAutoGrabRadio,
            GrabFrameAutoGrabMode.ImageChanged => ImageChangedAutoGrabRadio,
            GrabFrameAutoGrabMode.TextChanged => TextChangedAutoGrabRadio,
            GrabFrameAutoGrabMode.NewText => NewTextAutoGrabRadio,
            _ => ButtonOnlyAutoGrabRadio,
        };
        autoGrabRadio.IsChecked = true;
        AutoGrabSecondsPanel.IsEnabled = autoGrabMode == GrabFrameAutoGrabMode.Timer;
        AutoGrabSecondsBox.Value = GrabFrame.ClampAutoGrabSeconds(DefaultSettings.GrabFrameAutoGrabSeconds);

        ScrollBehavior scrollBehavior = ScrollBehavior.Resize;
        if (!string.IsNullOrWhiteSpace(DefaultSettings.GrabFrameScrollBehavior))
            _ = Enum.TryParse(DefaultSettings.GrabFrameScrollBehavior, out scrollBehavior);

        switch (scrollBehavior)
        {
            case ScrollBehavior.None:
                NoneScrollRadio.IsChecked = true;
                break;
            case ScrollBehavior.Zoom:
                ZoomScrollRadio.IsChecked = true;
                break;
            case ScrollBehavior.ZoomWhenFrozen:
                ZoomWhenFrozenScrollRadio.IsChecked = true;
                break;
            case ScrollBehavior.Resize:
            default:
                ResizeScrollRadio.IsChecked = true;
                break;
        }

        GrabFrameBorderStyle borderStyle = GrabFrameBorderStyle.Theme;
        if (!string.IsNullOrWhiteSpace(DefaultSettings.GrabFrameBorderStyle))
            _ = Enum.TryParse(DefaultSettings.GrabFrameBorderStyle, out borderStyle);

        switch (borderStyle)
        {
            case GrabFrameBorderStyle.HighContrast:
                HighContrastBorderRadio.IsChecked = true;
                break;
            case GrabFrameBorderStyle.Color:
                ColorBorderRadio.IsChecked = true;
                break;
            case GrabFrameBorderStyle.Theme:
            default:
                ThemeBorderRadio.IsChecked = true;
                break;
        }
        BorderColorSwatchPanel.IsEnabled = borderStyle == GrabFrameBorderStyle.Color;

        _loaded = true;
    }

    private void BorderStyleRadio_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;

        GrabFrameBorderStyle borderStyle = GrabFrameBorderStyle.Theme;
        if (HighContrastBorderRadio.IsChecked == true) borderStyle = GrabFrameBorderStyle.HighContrast;
        else if (ColorBorderRadio.IsChecked == true) borderStyle = GrabFrameBorderStyle.Color;

        DefaultSettings.GrabFrameBorderStyle = borderStyle.ToString();
        DefaultSettings.Save();
        BorderColorSwatchPanel.IsEnabled = borderStyle == GrabFrameBorderStyle.Color;
    }

    private void BorderColorSwatch_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        if (sender is not Button button || button.Tag is not string hex)
            return;

        DefaultSettings.GrabFrameBorderColor = hex;
        DefaultSettings.GrabFrameBorderStyle = GrabFrameBorderStyle.Color.ToString();
        DefaultSettings.Save();

        ColorBorderRadio.IsChecked = true;
        BorderColorSwatchPanel.IsEnabled = true;
    }

    private void GrabFrameAutoOcrCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        DefaultSettings.GrabFrameAutoOcr = GrabFrameAutoOcrCheckBox.IsChecked == true;
        DefaultSettings.Save();
    }

    private void GrabFrameUpdateEtwCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        DefaultSettings.GrabFrameUpdateEtw = GrabFrameUpdateEtwCheckBox.IsChecked == true;
        DefaultSettings.Save();
    }

    private void CloseFrameOnGrabCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        DefaultSettings.CloseFrameOnGrab = CloseFrameOnGrabCheckBox.IsChecked == true;
        DefaultSettings.Save();
    }

    private void GrabFrameEnlargeSmallGrabsCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        DefaultSettings.GrabFrameEnlargeSmallGrabs = GrabFrameEnlargeSmallGrabsCheckBox.IsChecked == true;
        DefaultSettings.Save();
    }

    private void GrabFrameReadBarcodesCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        DefaultSettings.GrabFrameReadBarcodes = GrabFrameReadBarcodesCheckBox.IsChecked == true;
        DefaultSettings.Save();
    }

    private void GrabFrameTranslationCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        bool enabled = GrabFrameTranslationCheckBox.IsChecked == true;
        DefaultSettings.GrabFrameTranslationEnabled = enabled;
        DefaultSettings.Save();
        GrabFrameTranslationLanguageText.IsEnabled = enabled;
    }

    private void GrabFrameTranslationLanguageText_LostFocus(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        DefaultSettings.GrabFrameTranslationLanguage = GrabFrameTranslationLanguageText.Text;
        DefaultSettings.Save();
    }

    private void FreezeBehaviorRadio_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;

        GrabFrameFreezeBehavior behavior = GrabFrameFreezeBehavior.FocusLost;
        if (NeverFreezeRadio.IsChecked == true) behavior = GrabFrameFreezeBehavior.Never;
        else if (FrameLoadedFreezeRadio.IsChecked == true) behavior = GrabFrameFreezeBehavior.FrameLoaded;

        DefaultSettings.GrabFrameFreezeBehavior = behavior.ToString();
        DefaultSettings.Save();
    }

    private void GrabFrameUnfreezeOnMoveCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;
        DefaultSettings.GrabFrameUnfreezeOnMove = GrabFrameUnfreezeOnMoveCheckBox.IsChecked == true;
        DefaultSettings.Save();
    }

    private void AutoGrabModeRadio_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;

        GrabFrameAutoGrabMode mode = GrabFrameAutoGrabMode.GrabButton;
        if (TimerAutoGrabRadio.IsChecked == true) mode = GrabFrameAutoGrabMode.Timer;
        else if (ImageChangedAutoGrabRadio.IsChecked == true) mode = GrabFrameAutoGrabMode.ImageChanged;
        else if (TextChangedAutoGrabRadio.IsChecked == true) mode = GrabFrameAutoGrabMode.TextChanged;
        else if (NewTextAutoGrabRadio.IsChecked == true) mode = GrabFrameAutoGrabMode.NewText;

        DefaultSettings.GrabFrameAutoGrabMode = mode.ToString();
        DefaultSettings.Save();
        AutoGrabSecondsPanel.IsEnabled = mode == GrabFrameAutoGrabMode.Timer;
    }

    private void AutoGrabSecondsBox_ValueChanged(object sender, Wpf.Ui.Controls.NumberBoxValueChangedEventArgs args)
    {
        if (!_loaded || args.NewValue is not double value)
            return;

        DefaultSettings.GrabFrameAutoGrabSeconds = GrabFrame.ClampAutoGrabSeconds((int)Math.Round(value));
        DefaultSettings.Save();
    }

    private void ScrollBehaviorRadio_Click(object sender, RoutedEventArgs e)
    {
        if (!_loaded) return;

        ScrollBehavior behavior = ScrollBehavior.Resize;
        if (NoneScrollRadio.IsChecked == true) behavior = ScrollBehavior.None;
        else if (ZoomScrollRadio.IsChecked == true) behavior = ScrollBehavior.Zoom;
        else if (ZoomWhenFrozenScrollRadio.IsChecked == true) behavior = ScrollBehavior.ZoomWhenFrozen;

        DefaultSettings.GrabFrameScrollBehavior = behavior.ToString();
        DefaultSettings.Save();
    }
}
