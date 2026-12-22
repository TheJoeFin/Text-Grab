namespace Text_Grab;

public enum CurrentCase
{
    Lower = 0,
    Camel = 1,
    Upper = 2,
    Unknown = 3
}

public enum SpotInLine
{
    Beginning = 0,
    End = 1,
}

public enum AddRemove
{
    Add = 0,
    Remove = 1,
}

public enum AppTheme
{
    System = 0,
    Dark = 1,
    Light = 2
}

public enum TrayIconStyle
{
    Color = 0,
    Monochrome = 1,
}

public enum TrayLeftClickAction
{
    // Run the configured default launch mode (the historical behavior).
    DefaultLaunch = 0,
    // Show the tray flyout with launch buttons and recent items.
    Flyout = 1,
}

[Flags]
public enum TrayFlyoutSources
{
    None = 0,
    EditText = 1,
    GrabFrames = 2,
    Files = 4,
    All = EditText | GrabFrames | Files,
}

public enum RenderingMode
{
    // Software rendering on Arm64 devices, hardware (GPU) rendering everywhere else.
    Auto = 0,
    // Always let WPF render through the GPU.
    Hardware = 1,
    // Always render on the CPU (WPF RenderMode.SoftwareOnly).
    Software = 2,
}

public enum FileStorageKind
{
    Absolute = 0,
    WithExe = 1,
    WithHistory = 2,
}

public enum OpenContentKind
{
    Image = 0,
    TextFile = 1,
    Directory = 2,
    PdfDocument = 3,
}

public enum OcrEngineKind
{
    Windows = 0,
    Tesseract = 1,
}

public enum OcrOutputKind
{
    None = 0,
    Line = 1,
    Paragraph = 2,
    Barcode = 3,
}

public enum Side
{
    None = 0,
    Left = 1,
    Right = 2,
    Top = 3,
    Bottom = 4
}

public enum TextGrabMode
{
    Fullscreen = 0,
    GrabFrame = 1,
    EditText = 2,
    QuickLookup = 3
}
public enum VirtualKeyCodes : short
{
    LeftButton = 0x01,
    RightButton = 0x02,
    MiddleButton = 0x04
}

public enum ScrollBehavior
{
    None = 0,
    Resize = 1,
    Zoom = 2,
    ZoomWhenFrozen = 3,
}

/// <summary>When a Grab Frame showing the live screen freezes by itself.</summary>
public enum GrabFrameFreezeBehavior
{
    // Stays live until the user freezes it.
    Never = 0,
    // Freezes when another window is activated (default).
    FocusLost = 1,
    // Freezes once, on its first capture after opening.
    FrameLoaded = 2,
}

/// <summary>When a Grab Frame with auto-grab running sends its text to the Edit Text Window by itself.</summary>
public enum GrabFrameAutoGrabMode
{
    // Only the Grab button grabs (default).
    GrabButton = 0,
    // Everything, at a set interval.
    Timer = 1,
    // Everything, each time the image behind the frame changes.
    ImageChanged = 2,
    // Everything, when the text differs from what was last grabbed.
    TextChanged = 3,
    // Only lines that have not been grabbed yet.
    NewText = 4,
}

public enum GrabFrameBorderStyle
{
    // Follow the app light/dark theme (current behavior).
    Theme = 0,
    // Two-tone white+black border; one tone always contrasts with any background.
    HighContrast = 1,
    // A fixed user-picked color.
    Color = 2,
}

public enum SpellCheckMode
{
    // Enable spell check unless the text looks like it would choke the checker
    // (very long documents or several long unspaced tokens).
    Auto = 0,
    // Always show spell check, regardless of content.
    AlwaysOn = 1,
    // Never show spell check.
    Off = 2,
}

public enum LanguageKind
{
    Global = 0,
    Tesseract = 1,
    WindowsAi = 2,
    UiAutomation = 3,
    WindowsAiDescription = 4,
}

public enum UiAutomationTraversalMode
{
    Fast = 0,
    Balanced = 1,
    Thorough = 2,
}

public enum FsgDefaultMode
{
    Default = 0,
    SingleLine = 1,
    Table = 2,
}

public enum FsgSelectionStyle
{
    Region = 0,
    Window = 1,
    Freeform = 2,
    AdjustAfter = 3,
}
