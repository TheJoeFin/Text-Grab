using System;

namespace Text_Grab.Models;

/// <summary>When a history file was last written, and its size. The default value stands for no file.</summary>
internal readonly record struct HistoryFileStamp(DateTime LastWriteTimeUtc, long Length);
