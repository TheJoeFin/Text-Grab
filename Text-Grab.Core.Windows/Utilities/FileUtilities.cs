using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading.Tasks;
using Windows.Storage;
using Windows.Storage.Streams;

namespace Text_Grab.Utilities;

public class FileUtilities
{
    private const string HistoryFolderName = "history";

    public static Task<Bitmap?> GetImageFileAsync(string fileName, FileStorageKind storageKind)
    {
        if (AutomationProfile.Current is not null)
            return GetImageFileUnpackaged(fileName, storageKind);

        if (PackageIdentity.IsPackaged() && AutomationProfile.Current is null)
            return GetImageFilePackaged(fileName, storageKind);

        return GetImageFileUnpackaged(fileName, storageKind);
    }

    /// <summary>
    /// Get the Filter string for all supported image types.
    /// To be used in the FileDialog class Filter Property.
    /// </summary>
    /// <returns></returns>
    /// From StackOverFlow https://stackoverflow.com/a/69318375/7438031
    /// Author https://stackoverflow.com/users/9610801/paul-nakitare
    /// Accessed on 1/6/2023
    /// Modified by Joseph Finney
    public static string GetImageFilter()
    {
        string imageExtensions = GetImageExtensionsFilterPattern();
        return string.IsNullOrEmpty(imageExtensions) ? string.Empty : $"Image files|{imageExtensions}";
    }

    public static string GetVisualDocumentFilter()
    {
        string pdfExtensions = GetExtensionsFilterPattern(IoUtilities.PdfExtensions);
        string combinedExtensions = GetVisualDocumentFilterPattern();
        string imageFilter = GetImageFilter();

        return string.Join("|", new[]
        {
            $"Image and PDF files|{combinedExtensions}",
            $"PDF files|{pdfExtensions}",
            imageFilter
        });
    }

    /// <summary>
    /// The FileDialog filter string for the app's general "Open" dialog: images, PDFs, Grab
    /// Frame files, spreadsheets, markdown and plain text. Folded back in here once
    /// <see cref="GrabFrameFileUtilities"/> followed <see cref="Models.HistoryInfo"/> to
    /// Core.Windows - before that, this lived app-side as
    /// <c>OpenDocumentFilterUtilities.GetOpenDocumentFilter()</c> for exactly that reason.
    /// </summary>
    public static string GetOpenDocumentFilter()
    {
        string spreadsheetExtensions = GetExtensionsFilterPattern(IoUtilities.SpreadsheetExtensions);
        string markdownExtensions = GetExtensionsFilterPattern(IoUtilities.MarkdownExtensions);
        string grabFrameExtension = $"*{GrabFrameFileUtilities.GrabFrameFileExtension}";
        string supportedExtensions = string.Join(";", new[]
        {
            GetVisualDocumentFilterPattern(),
            grabFrameExtension,
            spreadsheetExtensions,
            markdownExtensions,
            "*.txt"
        }.Where(pattern => !string.IsNullOrWhiteSpace(pattern)));

        return string.Join("|", new[]
        {
            $"Supported documents|{supportedExtensions}",
            GetVisualDocumentFilter(),
            GrabFrameFileUtilities.GetGrabFrameFileFilter(),
            $"Spreadsheet documents|{spreadsheetExtensions}",
            $"Markdown documents|{markdownExtensions}",
            "Text documents (*.txt)|*.txt",
            "All files (*.*)|*.*"
        });
    }

    public static string GetPathToLocalFile(string imageRelativePath)
    {
        string? executableDirectory = Path.GetDirectoryName(GetExePath());

        if (executableDirectory is null)
            throw new NullReferenceException($"{nameof(executableDirectory)} cannot be null");

        return Path.Combine(executableDirectory, imageRelativePath);
    }

    public static async Task<string> GetPathToHistory()
    {
        if (AutomationProfile.Current is AutomationProfile profile)
            return profile.HistoryDirectory;

        if (PackageIdentity.IsPackaged())
        {
            StorageFolder historyFolder = await GetStorageFolderPackaged("", FileStorageKind.WithHistory);
            return historyFolder.Path;
        }

        return GetFolderPathUnpackaged("", FileStorageKind.WithHistory);
    }

    /// <summary>
    /// The folder <see cref="FileStorageKind.WithExe"/> files are saved in: LocalState when
    /// packaged, the exe's folder when unpackaged, and the profile's data folder under an
    /// automation profile. In the first two it is the history folder's parent.
    /// </summary>
    internal static string GetPathToLocalDataFolder()
    {
        if (AutomationProfile.Current is AutomationProfile profile)
            return profile.DataDirectory;

        if (PackageIdentity.IsPackaged())
            return ApplicationData.Current.LocalFolder.Path;

        return GetFolderPathUnpackaged("", FileStorageKind.WithExe);
    }

    public static Task<string> GetTextFileAsync(string fileName, FileStorageKind storageKind)
    {
        if (AutomationProfile.Current is not null)
            return GetTextFileUnpackaged(fileName, storageKind);

        if (PackageIdentity.IsPackaged())
            return GetTextFilePackaged(fileName, storageKind);

        return GetTextFileUnpackaged(fileName, storageKind);
    }

    /// <summary>
    /// Saves an image. For <see cref="FileStorageKind.WithHistory"/>, the caller can dispose
    /// the bitmap as soon as this method returns, even if publication is still pending.
    /// </summary>
    public static Task<bool> SaveImageFile(Bitmap image, string filename, FileStorageKind storageKind)
    {
        if (storageKind == FileStorageKind.WithHistory)
            return SaveHistoryImageFile(image, filename);

        if (AutomationProfile.Current is not null)
            return SaveImageFileUnpackaged(image, filename, storageKind);

        if (PackageIdentity.IsPackaged())
            return SaveImagePackaged(image, filename, storageKind);

        return SaveImageFileUnpackaged(image, filename, storageKind);
    }

    public static Task<bool> SaveTextFile(string textContent, string filename, FileStorageKind storageKind)
    {
        // UTF-8 with no BOM, as both the packaged and unpackaged saves already wrote it. Both
        // readers also accept a BOM.
        if (storageKind == FileStorageKind.WithHistory)
            return SaveHistoryFile(Encoding.UTF8.GetBytes(textContent), filename);

        if (AutomationProfile.Current is not null)
            return SaveTextFileUnpackaged(textContent, filename, storageKind);

        if (PackageIdentity.IsPackaged())
            return SaveTextFilePackaged(textContent, filename, storageKind);

        return SaveTextFileUnpackaged(textContent, filename, storageKind);
    }

    /// <summary>
    /// The encoder a history image is saved with. Unchanged by sync H1, only written out: a
    /// packaged build saved with <see cref="ImageFormat.Bmp"/>; an unpackaged build, or an
    /// automation profile, called <c>image.Save(path)</c>, which uses the image's raw format, or
    /// PNG when that format has no encoder (a screen capture's <see cref="ImageFormat.MemoryBmp"/>).
    /// </summary>
    private static ImageCodecInfo GetHistoryImageEncoder(Bitmap image, bool packaged)
    {
        ImageCodecInfo[] encoders = ImageCodecInfo.GetImageEncoders();
        ImageCodecInfo? FindEncoder(Guid formatId) => encoders.FirstOrDefault(encoder => encoder.FormatID == formatId);

        if (packaged)
            return FindEncoder(ImageFormat.Bmp.Guid)!;

        return FindEncoder(image.RawFormat.Guid) ?? FindEncoder(ImageFormat.Png.Guid)!;
    }

    private static Task<bool> SaveHistoryImageFile(Bitmap image, string filename)
    {
        try
        {
            // The writer creates the directory. Do not await a StorageFolder lookup with a borrowed bitmap.
            bool packaged = AutomationProfile.Current is null && PackageIdentity.IsPackaged();
            string historyFolder = packaged
                ? Path.Combine(ApplicationData.Current.LocalFolder.Path, HistoryFolderName)
                : GetFolderPathUnpackaged("", FileStorageKind.WithHistory);
            return SaveHistoryImageFile(image, filename, historyFolder, packaged);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or InvalidOperationException or ExternalException)
        {
            Debug.WriteLine($"Failed to locate the folder for history image '{filename}'. {ex}");
            return Task.FromResult(false);
        }
    }

    internal static async Task<bool> SaveHistoryImageFile(Bitmap image, string filename, string historyFolder, bool packaged)
    {
        Bitmap? deferredImage = null;
        try
        {
            ImageCodecInfo encoder = GetHistoryImageEncoder(image, packaged);
            return await SafeFileWriter.WriteAsync(historyFolder, filename, path =>
            {
                using Bitmap? ownedImage = deferredImage;
                deferredImage = null;
                using FileStream stream = new(path, FileMode.CreateNew, FileAccess.ReadWrite, FileShare.None);
                (ownedImage ?? image).Save(stream, encoder, null);
                stream.Flush(flushToDisk: true);
                return Task.CompletedTask;
            },
            // Only a lease wait can defer encoding past the call. The caller may dispose its bitmap then.
            beforeLeaseWait: () => deferredImage = (Bitmap)image.Clone()).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or ExternalException)
        {
            Debug.WriteLine($"Failed to save history image '{filename}'. {ex}");
            return false;
        }
        finally
        {
            deferredImage?.Dispose();
        }
    }

    private static async Task<bool> SaveHistoryFile(byte[] contents, string filename)
    {
        try
        {
            string historyFolder = await GetPathToHistory().ConfigureAwait(false);
            return await SafeFileWriter.WriteBytesAsync(historyFolder, filename, contents).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"Failed to save history file '{filename}'. {ex}");
            return false;
        }
    }

    private static string GetImageExtensionsFilterPattern()
    {
        string imageExtensions = string.Empty;
        string separator = string.Empty;
        ImageCodecInfo[] codecs = ImageCodecInfo.GetImageEncoders();
        Dictionary<string, string> imageFilters = [];

        foreach (ImageCodecInfo codec in codecs)
        {
            if (codec.FilenameExtension is not string extension)
                continue;

            imageExtensions = $"{imageExtensions}{separator}{extension.ToLower()}";
            separator = ";";
            imageFilters.Add($"{codec.FormatDescription} files ({extension.ToLower()})", extension.ToLower());
        }

        return imageExtensions;
    }

    private static string GetExtensionsFilterPattern(IEnumerable<string> extensions)
    {
        return string.Join(";", extensions.Select(extension => $"*{extension}"));
    }

    private static string GetVisualDocumentFilterPattern()
    {
        return string.Join(";", new[]
        {
            GetImageExtensionsFilterPattern(),
            GetExtensionsFilterPattern(IoUtilities.PdfExtensions)
        }.Where(pattern => !string.IsNullOrWhiteSpace(pattern)));
    }

    private static async Task<Bitmap?> GetImageFilePackaged(string fileName, FileStorageKind storageKind)
    {
        StorageFolder folder = await GetStorageFolderPackaged(fileName, storageKind);

        try
        {
            StorageFile file = await folder.GetFileAsync(fileName);
            return new Bitmap(file.Path);
        }
        catch
        {
            return null;
        }
    }

#pragma warning disable CS1998
    private static async Task<Bitmap?> GetImageFileUnpackaged(string fileName, FileStorageKind storageKind)
    {
        string folderPath = GetFolderPathUnpackaged(fileName, storageKind);
        string filePath = Path.Combine(folderPath, fileName);

        if (!File.Exists(filePath))
            return null;

        return new Bitmap(filePath);
    }
    private static async Task<string> GetTextFilePackaged(string fileName, FileStorageKind storageKind)
    {
        try
        {
            StorageFolder folder = await GetStorageFolderPackaged(fileName, storageKind);

            if (storageKind == FileStorageKind.Absolute)
                fileName = Path.GetFileName(fileName);

            StorageFile file = await folder.GetFileAsync(fileName);
            using Stream stream = await file.OpenStreamForReadAsync();
            StreamReader streamReader = new(stream);
            return await streamReader.ReadToEndAsync();
        }
        catch
        {
            return string.Empty;
        }
    }

    private static async Task<string> GetTextFileUnpackaged(string fileName, FileStorageKind storageKind)
    {
        string folderPath = GetFolderPathUnpackaged(fileName, storageKind);
        string filePath = Path.Combine(folderPath, fileName);

        if (!File.Exists(filePath))
            return string.Empty;

        return await File.ReadAllTextAsync(filePath);
    }

    private static void AddText(FileStream fs, string value)
    {
        byte[] info = new UTF8Encoding(true).GetBytes(value);
        fs.Write(info, 0, info.Length);
    }

    private static string GetFolderPathUnpackaged(string filename, FileStorageKind storageKind)
    {
        if (AutomationProfile.Current is AutomationProfile profile)
        {
            return storageKind switch
            {
                FileStorageKind.WithExe => profile.DataDirectory,
                FileStorageKind.WithHistory => profile.HistoryDirectory,
                _ => filename
            };
        }

        string defaultFallback = "c:\\Text-Grab";

        string? executableDirectory = Path.GetDirectoryName(GetExePath());

        if (string.IsNullOrEmpty(executableDirectory))
            return defaultFallback;

        string historyDirectory = Path.Combine(executableDirectory, HistoryFolderName);

        switch (storageKind)
        {
            case FileStorageKind.Absolute:
                return filename;
            case FileStorageKind.WithExe:
                return executableDirectory;
            case FileStorageKind.WithHistory:
                return historyDirectory;
            default:
                break;
        }

        return defaultFallback;
    }

    private static async Task<StorageFolder> GetStorageFolderPackaged(string fileName, FileStorageKind storageKind)
    {
        switch (storageKind)
        {
            case FileStorageKind.Absolute:
                string? dirPath = Path.GetDirectoryName(fileName);
                StorageFolder absoluteFolder = await StorageFolder.GetFolderFromPathAsync(dirPath);
                return absoluteFolder;
            case FileStorageKind.WithExe:
                return ApplicationData.Current.LocalFolder;
            case FileStorageKind.WithHistory:
                ApplicationData currentAppData = ApplicationData.Current;
                StorageFolder storageFolder = await currentAppData.LocalFolder.CreateFolderAsync(HistoryFolderName, CreationCollisionOption.OpenIfExists);
                return storageFolder;
            default:
                break;
        }

        return ApplicationData.Current.LocalCacheFolder;
    }

    private static async Task<bool> SaveImageFileUnpackaged(Bitmap image, string filename, FileStorageKind storageKind)
    {
        string folderPath = GetFolderPathUnpackaged(filename, storageKind);
        string filePath = Path.Combine(folderPath, filename);

        if (string.IsNullOrEmpty(folderPath))
            return false;

        if (!Directory.Exists(folderPath))
            Directory.CreateDirectory(folderPath);

        if (File.Exists(filePath))
            File.Delete(filePath);

        image.Save(filePath);
        return true;
    }

    private static async Task<bool> SaveImagePackaged(Bitmap image, string filename, FileStorageKind storageKind)
    {
        try
        {
            StorageFolder historyFolder = await GetStorageFolderPackaged(filename, storageKind);
            StorageFile imageFile = await historyFolder.CreateFileAsync(filename, CreationCollisionOption.ReplaceExisting);
            image.Save(imageFile.Path, ImageFormat.Bmp);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> SaveTextFilePackaged(string textContent, string filename, FileStorageKind storageKind)
    {
        try
        {
            StorageFolder storageFolder = await GetStorageFolderPackaged(filename, storageKind);

            if (storageKind == FileStorageKind.Absolute)
                filename = Path.GetFileName(filename);

            StorageFile textFile = await storageFolder.CreateFileAsync(filename, CreationCollisionOption.ReplaceExisting);
            using IRandomAccessStream randomAccessStream = await textFile.OpenAsync(FileAccessMode.ReadWrite);
            DataWriter dataWriter = new(randomAccessStream);
            dataWriter.WriteString(textContent);
            await dataWriter.StoreAsync();

            return true;
        }
        catch
        {
            return false;
        }
    }

    private static async Task<bool> SaveTextFileUnpackaged(string textContent, string filename, FileStorageKind storageKind)
    {
        string folderPath = GetFolderPathUnpackaged(filename, storageKind);
        string filePath = Path.Combine(folderPath, filename);

        if (string.IsNullOrEmpty(folderPath))
            return false;

        if (!Directory.Exists(folderPath) && storageKind != FileStorageKind.Absolute)
            Directory.CreateDirectory(folderPath);

        if (File.Exists(filePath))
            File.Delete(filePath);

        using FileStream fs = File.Create(filePath);
        AddText(fs, textContent);
        return true;
    }
#pragma warning restore CS1998

    public static async void TryDeleteHistoryDirectory()
    {
        FileStorageKind historyFolderKind = FileStorageKind.WithHistory;
        if (PackageIdentity.IsPackaged() && AutomationProfile.Current is null)
        {
            StorageFolder historyFolder = await GetStorageFolderPackaged("", historyFolderKind);

            try
            {
                await historyFolder.DeleteAsync();
            }
            catch { }
            return;
        }

        string historyDirectory = GetFolderPathUnpackaged("", historyFolderKind);

        try
        {
            Directory.Delete(historyDirectory, true);
        }
        catch { }
    }

    public static string GetExePath()
    {
        if (!string.IsNullOrEmpty(Environment.ProcessPath))
            return Environment.ProcessPath;
        
        return "";
    }
}
