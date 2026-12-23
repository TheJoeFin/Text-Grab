using Microsoft.Extensions.DependencyInjection;
using Microsoft.Toolkit.Uwp.Notifications;
using Microsoft.Win32;
using RegistryUtils;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Text_Grab.Controls;
using Text_Grab.Core.Layouts;
using Text_Grab.Models;
using Text_Grab.Properties;
using Text_Grab.Services;
using Text_Grab.Utilities;
using Text_Grab.Views;
using Wpf.Ui;
using Wpf.Ui.Appearance;

namespace Text_Grab;

/// <summary>
/// Interaction logic for App.xaml
/// </summary>
public partial class App : System.Windows.Application
{
    /// <param name="LayoutId">
    /// The Edit Text Window layout <c>--layout &lt;id&gt;</c> asked for (v5 E4a), unvalidated: the layout
    /// store refuses an ID that cannot be a layout's, and the window then says why.
    /// </param>
    internal readonly record struct StartupArguments(
        bool IsQuiet,
        bool OpenInGrabFrame,
        string? PrimaryArgument,
        string? GrabFramePath,
        string? LayoutId = null);

    #region Fields

    private static readonly AutomationProfile? _automationProfile = AutomationProfile.Current;
    private static readonly Settings _defaultSettings = AppUtilities.TextGrabSettings;
    private static RegistryMonitor? _themeRegistryMonitor;
    private static RegistryKey? _themeRegistryKey;
    private HistorySyncPipeHost? _historySyncPipeHost;
    private HistoryWriterPresence? _historyWriterPresence;
    private bool _exiting;

    #endregion Fields

    #region Properties

    // These forward to AppRuntimeState in the container; new code should resolve that instead.
    public List<int> HotKeyIds
    {
        get => RuntimeState.HotKeyIds;
        set => RuntimeState.HotKeyIds = value;
    }

    public int NumberOfRunningInstances
    {
        get => RuntimeState.NumberOfRunningInstances;
        set => RuntimeState.NumberOfRunningInstances = value;
    }

    public NotifyIconWindow? TextGrabIcon
    {
        get => RuntimeState.TextGrabIcon;
        set => RuntimeState.TextGrabIcon = value;
    }

    private static AppRuntimeState RuntimeState => AppServices.Provider.GetRequiredService<AppRuntimeState>();
    #endregion Properties

    public App()
    {
        TouchUtilities.EnsureTouchDevicesEnumerated();

        // WPF reads the process render mode when it creates its first window, so this has to
        // happen here rather than in the Startup handler.
        RenderingUtilities.ApplyRenderingMode(_defaultSettings);

        SmoothScrollBehavior.RegisterGlobally();
    }

    #region Methods

    public static void DefaultLaunch()
    {
        TextGrabMode defaultLaunchSetting = Enum.Parse<TextGrabMode>(_defaultSettings.DefaultLaunch, true);

        switch (defaultLaunchSetting)
        {
            case TextGrabMode.Fullscreen:
                WindowUtilities.LaunchFullScreenGrab();
                break;
            case TextGrabMode.GrabFrame:
                GrabFrame gf = new();
                gf.Show();
                gf.Activate();
                break;
            case TextGrabMode.EditText:
                EditTextWindow manipulateTextWindow = new();
                manipulateTextWindow.Show();
                manipulateTextWindow.Activate();
                break;
            case TextGrabMode.QuickLookup:
                QuickSimpleLookup quickSimpleLookup = new();
                quickSimpleLookup.Show();
                break;
            default:
                EditTextWindow editTextWindow = new();
                editTextWindow.Show();
                break;
        }

        SetTheme();
    }

    public static async Task OpenFileWithPickerAsync(bool isQuiet = false)
    {
        OpenFileDialog openFileDialog = new()
        {
            Filter = FileUtilities.GetOpenDocumentFilter(),
            Title = "Open File",
            CheckFileExists = true,
            InitialDirectory = Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments)
        };

        if (openFileDialog.ShowDialog() == true)
            await TryToOpenFilePathAsync(openFileDialog.FileName, isQuiet);
    }

    public static DragDropEffects GetDroppedFileEffect(IDataObject? dataObject)
    {
        return GetDroppedFilePaths(dataObject).Any()
            ? DragDropEffects.Copy
            : DragDropEffects.None;
    }

    public static IReadOnlyList<string> GetDroppedFilePaths(IDataObject? dataObject)
    {
        if (dataObject is null || !dataObject.GetDataPresent(DataFormats.FileDrop, true))
            return [];


        if (dataObject.GetData(DataFormats.FileDrop, true) is not string[] paths || paths.Length == 0)
            return [];

        return (string[])[.. paths.Where(File.Exists)];
    }

    public static async Task<bool> TryToOpenDroppedFilesAsync(IDataObject? dataObject, bool isQuiet = false)
    {
        bool openedAny = false;

        foreach (string path in GetDroppedFilePaths(dataObject))
            openedAny = await TryToOpenFilePathAsync(path, isQuiet) || openedAny;

        return openedAny;
    }

    public static void SetTheme(object? sender = null, EventArgs? e = null)
    {
        bool gotTheme = Enum.TryParse(_defaultSettings.AppTheme.ToString(), true, out AppTheme currentAppTheme);

        if (!gotTheme)
            return;

        ThemeService themeService = new();
        try
        {
            switch (currentAppTheme)
            {
                case AppTheme.System:
                    if (SystemThemeUtility.IsLightTheme())
                        themeService.SetTheme(ApplicationTheme.Light);
                    else
                        themeService.SetTheme(ApplicationTheme.Dark);
                    break;
                case AppTheme.Dark:
                    themeService.SetTheme(ApplicationTheme.Dark);
                    break;
                case AppTheme.Light:
                    themeService.SetTheme(ApplicationTheme.Light);
                    break;
                default:
                    themeService.SetTheme(ApplicationTheme.Dark);
                    break;
            }
        }
        catch (Exception)
        {
#if DEBUG
            throw;
#endif
        }

        // for now this is best but... not ideal
        ApplicationAccentColorManager.ApplySystemAccent();

        NotifyIconUtilities.RefreshTrayIconStyle();

        // TODO: try to apply the teal color again, maybe something in WPFUI is broken
        // Color teal = (Color)ColorConverter.ConvertFromString("#308E98");

        // SolidColorBrush tealBrush = new(teal);
        // themeService.SetAccent(tealBrush);

        // This does not work either
        // ApplicationAccentColorManager.Apply(teal);

        //ResourceReferenceExpressionConverter converter = new();
        //Dictionary<string, SolidColorBrush> brushes = new()
        //{
        //    ["SystemAccentColor"] = tealBrush,
        //    ["SystemAccentColorPrimary"] = tealBrush,
        //    ["SystemAccentColorSecondary"] = tealBrush,
        //    ["SystemAccentColorTertiary"] = tealBrush
        //};
        //Dictionary<string, SolidColorBrush> brushes = new()
        //{
        //    ["SystemAccentColor"] = ((Color)UiApplication.Current.Resources["SystemAccentColor"]).ToBrush(),
        //    ["SystemAccentColorPrimary"] = ((Color)UiApplication.Current.Resources["SystemAccentColorPrimary"]).ToBrush(),
        //    ["SystemAccentColorSecondary"] = ((Color)UiApplication.Current.Resources["SystemAccentColorSecondary"]).ToBrush(),
        //    ["SystemAccentColorTertiary"] = ((Color)UiApplication.Current.Resources["SystemAccentColorTertiary"]).ToBrush()
        //};
        //ResourceDictionary themeDictionary = UiApplication.Current.Resources.MergedDictionaries[0];
        //try
        //{
        //    foreach (DictionaryEntry entry in themeDictionary)
        //    {
        //        if (entry.Value is SolidColorBrush brush)
        //        {
        //            object dynamicColor = brush.ReadLocalValue(SolidColorBrush.ColorProperty);
        //            if (dynamicColor is not Color &&
        //                converter.ConvertTo(dynamicColor, typeof(MarkupExtension)) is DynamicResourceExtension dynamicResource &&
        //                brushes.ContainsKey((string)dynamicResource.ResourceKey))
        //            {
        //                themeDictionary[entry.Key] = brushes[(string)dynamicResource.ResourceKey];
        //            }
        //        }
        //    }
        //}
        //catch (Exception)
        //{
        //    Debug.WriteLine($"Failed to apply accent color");
        //}
    }

    public static void WatchTheme()
    {
        StopWatchingTheme();

        if (Registry.CurrentUser.OpenSubKey(SystemThemeUtility.themeKeyPath) is not RegistryKey key)
        {
            SetTheme();
            return;
        }

        _themeRegistryKey = key;
        _themeRegistryMonitor = new RegistryMonitor(key);
        _themeRegistryMonitor.RegChanged += OnThemeRegistryChanged;
        _themeRegistryMonitor.Start();
        SetTheme();
    }

    // RegistryMonitor raises this on a background thread; theme changes must run on the UI thread.
    private static void OnThemeRegistryChanged(object? sender, EventArgs e)
    {
        Dispatcher? dispatcher = Current?.Dispatcher;
        if (dispatcher is null)
            return;

        dispatcher.BeginInvoke(() => SetTheme());
    }

    private static void StopWatchingTheme()
    {
        if (_themeRegistryMonitor is not null)
        {
            _themeRegistryMonitor.RegChanged -= OnThemeRegistryChanged;
            try { _themeRegistryMonitor.Dispose(); }
            catch (ObjectDisposedException) { }
            _themeRegistryMonitor = null;
        }

        _themeRegistryKey?.Dispose();
        _themeRegistryKey = null;
    }

    private static async Task<bool> CheckForOcringFolder(string currentArgument)
    {
        if (!Directory.Exists(currentArgument))
            return false;

        EditTextWindow manipulateTextWindow = new();
        manipulateTextWindow.Show();
        OcrDirectoryOptions options = new();
        await manipulateTextWindow.OcrAllImagesInFolder(currentArgument, options);
        return true;
    }

    internal static StartupArguments ParseStartupArguments(IEnumerable<string> args)
    {
        bool isQuiet = false;
        bool openInGrabFrame = false;
        string? primaryArgument = null;
        string? grabFramePath = null;
        string? layoutId = null;

        string[] startupArgs = [.. args];
        for (int index = 0; index < startupArgs.Length; index++)
        {
            string arg = startupArgs[index];
            if (AutomationProfile.IsAutomationArgument(arg))
            {
                if (string.Equals(arg, "--automation-profile", StringComparison.OrdinalIgnoreCase))
                    index++;

                continue;
            }

            if (string.Equals(arg, "--layout", StringComparison.OrdinalIgnoreCase))
            {
                if (index + 1 < startupArgs.Length)
                    layoutId = startupArgs[++index];

                continue;
            }

            if (string.Equals(arg, "--windowless", StringComparison.OrdinalIgnoreCase))
            {
                isQuiet = true;
                continue;
            }

            if (string.Equals(arg, "--grabframe", StringComparison.OrdinalIgnoreCase))
            {
                openInGrabFrame = true;
                continue;
            }

            primaryArgument ??= arg;

            if (grabFramePath is not null)
                continue;

            try
            {
                string absolutePath = Path.GetFullPath(arg);
                if (File.Exists(absolutePath))
                    grabFramePath = absolutePath;
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"Invalid path argument: {arg}, error: {ex.Message}");
            }
        }

        return new StartupArguments(isQuiet, openInGrabFrame, primaryArgument, grabFramePath, layoutId);
    }

    private static async Task<bool> HandleStartupArgs(string[] args)
    {
        // text-grab:// protocol activation (e.g. from the Text Grab browser
        // extension); short-circuit before any file-path probing of arguments.
        foreach (string arg in args)
            if (ProtocolUtilities.IsProtocolUri(arg))
                return HandleProtocolUri(arg);

        StartupArguments startupArguments = ParseStartupArguments(args);

        if (startupArguments.IsQuiet)
        {
            _defaultSettings.FirstRun = false;
            _defaultSettings.Save();
        }

        // Handle --grabframe flag: open the next argument (file path) in GrabFrame
        if (startupArguments.OpenInGrabFrame)
        {
            if (!string.IsNullOrEmpty(startupArguments.GrabFramePath))
            {
                GrabFrame gf = new(startupArguments.GrabFramePath);
                gf.Show();
                return true;
            }
            else
            {
                Debug.WriteLine("--grabframe flag specified but no valid image or PDF file path provided");
                // Fall through to default launch behavior
            }
        }

        if (string.IsNullOrWhiteSpace(startupArguments.PrimaryArgument))
        {
            // "--layout <id>" on its own opens an Edit Text Window in that layout.
            if (string.IsNullOrWhiteSpace(startupArguments.LayoutId))
                return false;

            WindowUtilities.OpenNewEditTextWindow(startupArguments.LayoutId);
            return true;
        }

        string currentArgument = startupArguments.PrimaryArgument;

        if (currentArgument.Contains("ToastActivated", StringComparison.Ordinal))
        {
            Debug.WriteLine("Launched from toast");
            return true;
        }
        else if (string.Equals(currentArgument, "Settings", StringComparison.OrdinalIgnoreCase))
        {
            SettingsWindow sw = new();
            sw.Show();
            return true;
        }

        bool isStandardMode = Enum.TryParse(currentArgument, true, out TextGrabMode launchMode);

        if (isStandardMode)
        {
            LaunchStandardMode(launchMode, startupArguments.LayoutId);
            return true;
        }

        bool openedFile = await TryToOpenFilePathAsync(currentArgument, startupArguments.IsQuiet, startupArguments.LayoutId);
        if (openedFile)
            return true;

        return await CheckForOcringFolder(currentArgument);
    }

    internal static bool HandleProtocolUri(string uriString)
    {
        if (!ProtocolUtilities.TryParseProtocolUri(uriString, out string command, out Dictionary<string, string> parameters))
            return false;

        switch (command)
        {
            case "paste-spreadsheet":
                {
                    EditTextWindow etw = new();
                    etw.Show();
                    etw.EnterSpreadsheetMode();
                    // Defer the paste until the window has loaded so the
                    // spreadsheet grid is ready to receive the clipboard table.
                    etw.Dispatcher.InvokeAsync(
                        etw.PasteClipboardIntoSpreadsheet,
                        DispatcherPriority.Loaded);
                    etw.Activate();
                    return true;
                }
            case "paste-markdown":
            case "paste-code":
            case "edit-text":
                {
                    // text-grab://edit-text?layout=<id> (v5 E4a). Any web page can open the link, so an ID
                    // that cannot be a layout's is dropped here rather than shown back in a notice.
                    EditTextWindow etw = ProtocolUtilities.TryGetLayoutId(parameters, out string layoutId)
                        ? new(new LayoutRequest(RequestedId: layoutId))
                        : new();

                    try
                    {
                        string clipboardText = Clipboard.GetText();
                        if (!string.IsNullOrEmpty(clipboardText))
                            etw.AddThisText(clipboardText);
                    }
                    catch (Exception ex)
                    {
                        Debug.WriteLine($"{command} protocol: clipboard read failed. {ex.Message}");
                    }

                    if (command == "paste-markdown")
                        etw.EnterMarkdownMode();
                    else if (command == "paste-code")
                        etw.EnterCodeMode();

                    etw.Show();
                    etw.Activate();
                    return true;
                }
            case "grab-frame":
                {
                    // A path is optional. When present it is untrusted (the protocol can be
                    // launched by any web page), so it must pass the safe-path gate before we
                    // open the file; an unsafe path falls back to an empty Grab Frame.
                    if (parameters.TryGetValue("path", out string? path))
                    {
                        if (ProtocolHandlerUtilities.TryGetSafeProtocolFilePath(path, out string safePath))
                        {
                            GrabFrame gfWithFile = new(safePath);
                            gfWithFile.Show();
                            gfWithFile.Activate();
                            return true;
                        }

                        Debug.WriteLine("grab-frame protocol: rejected unsafe path; opening empty frame.");
                    }

                    GrabFrame gf = new();
                    gf.Show();
                    gf.Activate();
                    return true;
                }
            case "grab-text":
                {
                    // OCR a local image/PDF straight to the clipboard, no window. The path is
                    // untrusted; only proceed for a validated, allowed local file.
                    if (parameters.TryGetValue("path", out string? path)
                        && ProtocolHandlerUtilities.TryGetSafeProtocolFilePath(path, out string safePath))
                    {
                        _ = GrabTextFromFileAsync(safePath);
                        return true;
                    }

                    Debug.WriteLine("grab-text protocol: missing or unsafe path; ignoring.");
                    return false;
                }
            case "fullscreen":
                LaunchStandardMode(TextGrabMode.Fullscreen);
                return true;
            case "quick-lookup":
                LaunchStandardMode(TextGrabMode.QuickLookup);
                return true;
            case "settings":
                {
                    SettingsWindow sw = new();
                    sw.Show();
                    return true;
                }
            default:
                Debug.WriteLine($"Unknown text-grab:// command: {command}");
                return false;
        }
    }

    /// <summary>
    /// OCRs a local image/PDF file and routes the result to the clipboard (and
    /// a toast), the same handling as a normal grab. Used by text-grab://grab-text.
    /// </summary>
    private static async Task GrabTextFromFileAsync(string path)
    {
        try
        {
            string ocrText = await OcrSourceUtilities.OcrAbsoluteFilePathAsync(
                path, LanguageUtilities.GetOCRLanguage());
            OutputUtilities.HandleTextFromOcr(ocrText, isSingleLine: false, isTable: false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"grab-text protocol: OCR failed. {ex.Message}");
        }
    }

    private static void LaunchStandardMode(TextGrabMode launchMode, string? layoutId = null)
    {
        switch (launchMode)
        {
            case TextGrabMode.EditText:
                // The layout is given to the window as it is made, so it renders that layout first.
                EditTextWindow manipulateTextWindow = new(new LayoutRequest(RequestedId: layoutId));
                manipulateTextWindow.Show();
                break;
            case TextGrabMode.GrabFrame:
                GrabFrame gf = new();
                gf.Show();
                break;
            case TextGrabMode.Fullscreen:
                WindowUtilities.LaunchFullScreenGrab();
                break;
            case TextGrabMode.QuickLookup:
                QuickSimpleLookup qsl = new();
                qsl.Show();
                break;
            default:
                break;
        }
    }

    private static void ShowAndSetFirstRun()
    {
        FirstRunWindow frw = new();
        frw.Show();

        _defaultSettings.FirstRun = false;
        _defaultSettings.Save();
    }

    /// <param name="layoutId">The Edit Text Window layout to open a text file in (<c>--layout</c>), or null.</param>
    public static async Task<bool> TryToOpenFilePathAsync(string possiblePath, bool isQuiet = false, string? layoutId = null)
    {
        if (!File.Exists(possiblePath))
            return false;

        if (GrabFrameFileUtilities.IsGrabFrameFile(possiblePath))
            return await TryOpenGrabFrameFileAsync(possiblePath, isQuiet);

        if (isQuiet)
        {
            var result = await FileOpenUtilities.GetContentFromPath(possiblePath);
            if (result is not (string pathContent, OpenContentKind kind))
                return false;
            Singleton<HistoryService>.Instance.RecordRecentFile(possiblePath, kind);
            OutputUtilities.HandleTextFromOcr(
                pathContent,
                false,
                false);
        }
        else if (IoUtilities.IsVisualDocumentFile(possiblePath))
        {
            GrabFrame gf = new(possiblePath);
            gf.Show();
            gf.Activate();
        }
        else
        {
            // The file's path goes in with the layout, so that a window for a file with a default layout
            // (.mmd) renders that layout first instead of Classic and then it.
            EditTextWindow manipulateTextWindow = new(new LayoutRequest(RequestedId: layoutId, FilePath: possiblePath));
            Task openTask = manipulateTextWindow.OpenPath(possiblePath);
            manipulateTextWindow.Show();
            manipulateTextWindow.Activate();
            await openTask;
        }
        return true;
    }

    /// <summary>
    /// Opens a Grab Frame file (.tggf). In quiet mode the saved OCR text is routed straight to
    /// the clipboard; otherwise the frame is restored in a new Grab Frame window.
    /// </summary>
    private static async Task<bool> TryOpenGrabFrameFileAsync(string path, bool isQuiet)
    {
        HistoryInfo? historyInfo = await GrabFrameFileUtilities.LoadGrabFrameFileAsync(path);

        if (historyInfo is null)
            return false;

        Singleton<HistoryService>.Instance.RecordRecentFile(path, OpenContentKind.Image);

        if (isQuiet)
        {
            historyInfo.ImageContent?.Dispose();
            historyInfo.ClearTransientImage();
            OutputUtilities.HandleTextFromOcr(historyInfo.TextContent, false, false);
            return true;
        }

        GrabFrame grabFrame = new(historyInfo);
        grabFrame.Show();
        grabFrame.Activate();
        return true;
    }

    private void appExit(object sender, ExitEventArgs e)
    {
        AutomationDiagnostics.Record("exit", new { e.ApplicationExitCode });
        TextGrabIcon?.Close();

        NotifyIconUtilities.UnregisterHotkeys();
        HotKeyIds.Clear();

        StopWatchingTheme();

        // Stop taking changes from the sync hub before the last history write. This doesn't wait
        // for a connected client.
        _exiting = true;
        _historySyncPipeHost?.Dispose();
        _historySyncPipeHost = null;

        HistoryService historyService = Singleton<HistoryService>.Instance;
        historyService.WriteHistory();
        historyService.Dispose();

        // After the last write: until then, this process still counts as using the history.
        _historyWriterPresence?.Dispose();
        _historyWriterPresence = null;
    }

    private async void appStartup(object sender, StartupEventArgs e)
    {
        if (_automationProfile is not null)
        {
            AutomationDiagnostics.Initialize(_automationProfile);
            AppDomain.CurrentDomain.UnhandledException += CurrentDomain_UnhandledException;
            TaskScheduler.UnobservedTaskException += TaskScheduler_UnobservedTaskException;
        }

        NumberOfRunningInstances = Process.GetProcessesByName("Text-Grab").Length;
        Current.DispatcherUnhandledException += CurrentDispatcherUnhandledException;
        RegisterHistoryWriter();

        // Per-user protocol and file association registration for unpackaged installs
        // (packaged installs register these via the MSIX manifest).
        if (_automationProfile is null || _automationProfile.AllowsPersistentRegistration)
        {
            ProtocolHandlerUtilities.EnsureProtocolRegistration();
            FileAssociationUtilities.EnsureGrabFrameFileAssociation();
            FileAssociationUtilities.EnsureTextFileAssociations();
        }

        // Register COM server and activator type
        bool handledArgument = false;

        ToastNotificationManagerCompat.OnActivated += toastArgs =>
        {
            LaunchFromToast(toastArgs);
        };

        // Sets up the tray icon when configured to run in the background. This must not
        // suppress handling of a file/protocol/share argument: opening a file should always
        // launch UI, even when run-in-the-background + startup-on-login are enabled. The
        // return value only decides whether to skip the DefaultLaunch window.
        bool suppressDefaultLaunch = HandleNotifyIcon();

        if (!handledArgument)
            handledArgument = await ShareTargetUtilities.HandleShareTargetActivationAsync();

        if (!handledArgument && e.Args.Length > 0)
            handledArgument = await HandleStartupArgs(e.Args);

        WatchTheme();
        StartHistorySyncPipe();

        if (handledArgument || suppressDefaultLaunch)
        {
            // arguments were passed (or we launched only to sit in the background),
            // so don't show firstRun dialog or the default launch window
            _defaultSettings.FirstRun = false;
            _defaultSettings.Save();
            AutomationDiagnostics.RecordReady(handledArgument, suppressDefaultLaunch);
            return;
        }

        if (_defaultSettings.FirstRun)
        {
            _defaultSettings.CorrectToLatin = LanguageUtilities.IsCurrentLanguageLatinBased();
            ShowAndSetFirstRun();
            AutomationDiagnostics.RecordReady(handledArgument, suppressDefaultLaunch);
            return;
        }

        DefaultLaunch();
        AutomationDiagnostics.RecordReady(handledArgument, suppressDefaultLaunch);
    }

    private void CurrentDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        // unhandled exceptions thrown from UI thread
        Debug.WriteLine($"Unhandled exception: {e.Exception}");
        AutomationDiagnostics.RecordUnhandledException("dispatcher", e.Exception);
        e.Handled = true;

        if (_automationProfile is not null)
            Current.Dispatcher.BeginInvoke(() => Shutdown(-1));
    }

    /// <summary>
    /// Lets the other Text Grab processes using this history folder know about this one, and this one
    /// about them (docs/sync/H3-Open-Editor-Sync.md). Every launch path does it, before any window opens:
    /// open windows are only kept in step with history while there is one process.
    /// </summary>
    private async void RegisterHistoryWriter()
    {
        try
        {
            string historyPath = await FileUtilities.GetPathToHistory();
            if (_exiting)
                return;

            _historyWriterPresence = HistoryWriterPresence.Register(historyPath);
            Singleton<HistoryService>.Instance.IsOnlyHistoryWriter = _historyWriterPresence.IsAlone;
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not register as a history writer. {ex.GetType().Name}");
        }
    }

    /// <summary>
    /// Lets Text Grab Sync change history over a named pipe only this user can open
    /// (docs/sync/H2-History-Sync-Pipe.md). Every launch path starts it. When another Text Grab
    /// process already hosts it, this one takes over after that process exits. It doesn't hold up
    /// startup: the history folder is looked up in the background.
    /// </summary>
    private async void StartHistorySyncPipe()
    {
        if (_automationProfile is { AllowsSystemIntegration: false })
            return;

        try
        {
            string historyPath = await FileUtilities.GetPathToHistory();
            if (_exiting)
                return;

            Dispatcher dispatcher = Dispatcher;
            _historySyncPipeHost = new HistorySyncPipeHost(
                HistorySyncPipeHost.GetPipeName(historyPath),
                Singleton<HistoryService>.Instance,
                call => dispatcher.InvokeAsync(call).Task,
                () => new HistorySyncHello(
                    historyPath,
                    HistorySyncJournalUtilities.GetJournalPath(),
                    _defaultSettings.UseHistory,
                    PackageIdentity.IsPackaged(),
                    AppUtilities.GetAppVersion()));
            _historySyncPipeHost.Start();
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Could not start the history sync pipe. {ex}");
        }
    }

    private bool HandleNotifyIcon()
    {
        if (_automationProfile is { AllowsSystemIntegration: false })
            return false;

        if (_defaultSettings.RunInTheBackground && NumberOfRunningInstances < 2)
        {
            NotifyIconUtilities.SetupNotifyIcon();

            if (_defaultSettings.StartupOnLogin)
                return true;
        }

        return false;
    }

    private void LaunchFromToast(ToastNotificationActivatedEventArgsCompat toastArgs)
    {
        string argsInvoked = toastArgs.Argument;
        if (String.IsNullOrWhiteSpace(argsInvoked))
            return;

        // Need to dispatch to UI thread if performing UI operations
        Dispatcher.BeginInvoke(() =>
        {
            if (NotificationUtilities.TryActivateTranscriptionWindow(argsInvoked))
                return;

            EditTextWindow mtw = new(argsInvoked);
            mtw.Show();
        });
    }

    private static void CurrentDomain_UnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception exception)
            AutomationDiagnostics.RecordUnhandledException("app-domain", exception);
    }

    private static void TaskScheduler_UnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        AutomationDiagnostics.RecordUnhandledException("task-scheduler", e.Exception);
    }
    #endregion Methods
}
