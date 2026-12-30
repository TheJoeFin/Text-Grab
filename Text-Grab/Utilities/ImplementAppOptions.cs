using Microsoft.Extensions.DependencyInjection;
using Microsoft.Win32;
using System;
using System.Diagnostics;
using System.Threading.Tasks;
using Text_Grab.Services;
using Windows.ApplicationModel;

namespace Text_Grab.Utilities;

internal class ImplementAppOptions
{
    private const string OpenWithApplicationKeyPath = @"SOFTWARE\Classes\Applications\Text-Grab.exe";

    private static readonly string[] SupportedOpenWithExtensions =
    [
        .. IoUtilities.ImageExtensions,
        .. IoUtilities.PdfExtensions
    ];

    public static async Task ImplementStartupOption(bool startupOnLogin)
    {
        if (AutomationProfile.Current is { AllowsSystemIntegration: false })
            return;

        if (startupOnLogin)
            await SetForStartup();
        else
            RemoveFromStartup();
    }

    public static void ImplementBackgroundOption(bool runInBackground)
    {
        if (AutomationProfile.Current is { AllowsSystemIntegration: false })
            return;

        if (runInBackground)
        {
            NotifyIconUtilities.SetupNotifyIcon();
        }
        else
        {
            AppRuntimeState state = AppServices.Provider.GetRequiredService<AppRuntimeState>();
            state.TextGrabIcon?.Close();
            state.TextGrabIcon = null;
        }
    }

    public static void RegisterAsImageOpenWithApp()
    {
        if (AutomationProfile.Current is { AllowsSystemIntegration: false })
            return;

        if (AppUtilities.IsPackaged())
            return; // Packaged apps use the appxmanifest for file associations

        string executablePath = FileUtilities.GetExePath();
        if (string.IsNullOrEmpty(executablePath))
            return;

        try
        {
            // Register the application in the App Paths registry
            string appKey = @"SOFTWARE\Classes\Text-Grab.Image";
            using (RegistryKey? key = Registry.CurrentUser.CreateSubKey(appKey))
            {
                if (key is null)
                    return;

                key.SetValue("", "Text Grab - Image OCR");
                key.SetValue("FriendlyTypeName", "Text Grab Image");

                using RegistryKey? shellKey = key.CreateSubKey(@"shell\open\command");
                shellKey?.SetValue("", $"\"{executablePath}\" \"%1\"");

                using RegistryKey? iconKey = key.CreateSubKey("DefaultIcon");
                iconKey?.SetValue("", $"\"{executablePath}\",0");
            }

            // Register Text Grab in OpenWithProgids for each supported visual document extension
            foreach (string ext in SupportedOpenWithExtensions)
            {
                string extKey = $@"SOFTWARE\Classes\{ext}\OpenWithProgids";
                using RegistryKey? key = Registry.CurrentUser.CreateSubKey(extKey);
                key?.SetValue("Text-Grab.Image", Array.Empty<byte>(), RegistryValueKind.None);
            }

            // Register in the Applications key so Windows recognizes it
            using (RegistryKey? key = Registry.CurrentUser.CreateSubKey(OpenWithApplicationKeyPath))
            {
                if (key is null)
                    return;

                key.SetValue("FriendlyAppName", "Text Grab");

                using RegistryKey? supportedTypes = key.CreateSubKey("SupportedTypes");
                if (supportedTypes is not null)
                {
                    foreach (string ext in SupportedOpenWithExtensions)
                        supportedTypes.SetValue(ext, "");
                }

                using RegistryKey? shellKey = key.CreateSubKey(@"shell\open\command");
                shellKey?.SetValue("", $"\"{executablePath}\" \"%1\"");
            }

            // Notify the shell of the change
            NativeMethods.SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to register file associations: {ex.Message}");
        }
    }

    public static void UnregisterAsImageOpenWithApp()
    {
        if (AutomationProfile.Current is { AllowsSystemIntegration: false })
            return;

        if (AppUtilities.IsPackaged())
            return;

        try
        {
            // Remove the ProgId
            Registry.CurrentUser.DeleteSubKeyTree(@"SOFTWARE\Classes\Text-Grab.Image", false);

            // Remove OpenWithProgids entries for each extension
            foreach (string ext in SupportedOpenWithExtensions)
            {
                string extKey = $@"SOFTWARE\Classes\{ext}\OpenWithProgids";
                using RegistryKey? key = Registry.CurrentUser.OpenSubKey(extKey, true);
                if (key is not null)
                {
                    try { key.DeleteValue("Text-Grab.Image", false); }
                    catch (Exception) { }
                }
            }

            // Text files may still use the executable as their selected default.
            using (RegistryKey? supportedTypes = Registry.CurrentUser.OpenSubKey($@"{OpenWithApplicationKeyPath}\SupportedTypes", true))
            {
                foreach (string ext in SupportedOpenWithExtensions)
                    supportedTypes?.DeleteValue(ext, throwOnMissingValue: false);
            }

            if (!AppUtilities.TextGrabSettings.RegisterTextFileAssociations)
                Registry.CurrentUser.DeleteSubKeyTree(OpenWithApplicationKeyPath, false);

            NativeMethods.SHChangeNotify(0x08000000, 0x0000, IntPtr.Zero, IntPtr.Zero);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to unregister file associations: {ex.Message}");
        }
    }

    public static void RegisterAsTextOpenWithApp()
    {
        if (AutomationProfile.Current is { AllowsPersistentRegistration: false })
            return;

        FileAssociationUtilities.EnsureTextFileAssociations();
    }

    public static void UnregisterAsTextOpenWithApp()
    {
        if (AutomationProfile.Current is { AllowsPersistentRegistration: false })
            return;

        FileAssociationUtilities.RemoveTextFileAssociations();
    }

    private static async void RemoveFromStartup()
    {
        if (AppUtilities.IsPackaged())
        {
            StartupTask startupTask = await StartupTask.GetAsync("StartTextGrab");
            startupTask.Disable();
        }
        else
        {
            string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
            RegistryKey? key = Registry.CurrentUser.OpenSubKey(path, true);
            if (key is not null)
            {
                try { key.DeleteValue("Text-Grab"); }
                catch (Exception) { }
            }
        }
    }

    private static async Task SetForStartup()
    {
        if (AppUtilities.IsPackaged())
        {
            StartupTask startupTask = await StartupTask.GetAsync("StartTextGrab");
            StartupTaskState newState = await startupTask.RequestEnableAsync();
        }
        else
        {
            string path = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
            string executablePath = FileUtilities.GetExePath();

            RegistryKey? key = Registry.CurrentUser.OpenSubKey(path, true);
            if (key is not null && !string.IsNullOrEmpty(executablePath))
            {
                key.SetValue("Text-Grab", $"\"{executablePath}\"");
            }
        }
        await Task.CompletedTask;
    }
}
