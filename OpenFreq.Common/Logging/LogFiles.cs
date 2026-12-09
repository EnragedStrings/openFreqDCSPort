using System.Text.RegularExpressions;

namespace OpenFreq.Common.Logging;

/// <summary>
/// Log file limits shared by the server and the client, and cleanup of log files named the old way.
/// </summary>
/// <remarks>
/// Serilog's rolling file sink adds the date to the path it is given and applies retention to the files that share
/// that path. Both apps used to put today's date in the path as well (<c>openfreq-2026-11-13.log</c> became
/// <c>openfreq-2026-11-1320261113.log</c>), so every day was its own series and retention never deleted anything.
/// They now pass an undated path (<see cref="RollingPath"/>), and <see cref="DeleteLegacyLogs"/> ages out the old files.
/// </remarks>
public static class LogFiles
{
    /// <summary>Largest a single log file gets before the sink starts the next one (<c>_001</c>, <c>_002</c>...).</summary>
    public const long FileSizeLimitBytes = 25L * 1024 * 1024;

    /// <summary>Most log files kept: with <see cref="FileSizeLimitBytes"/>, at most 500 MB on disk.</summary>
    public const int RetainedFileCountLimit = 20;

    /// <summary>Log files older than this are deleted, whatever their count.</summary>
    public static readonly TimeSpan RetainedFileTimeLimit = TimeSpan.FromDays(30);

    /// <summary>The path to give the rolling file sink: <paramref name="prefix"/> without a date (the sink adds it).</summary>
    public static string RollingPath(string directory, string prefix) => Path.Combine(directory, prefix + ".log");

    /// <summary>
    /// Deletes files in <paramref name="directory"/> named the old way (<c>{prefix}yyyy-MM-ddyyyyMMdd[_NNN].log</c>)
    /// and last written more than <see cref="RetainedFileTimeLimit"/> before <paramref name="nowUtc"/>. Never throws:
    /// a file in use or a missing directory is skipped. Returns how many were deleted.
    /// </summary>
    public static int DeleteLegacyLogs(string directory, string prefix, DateTime nowUtc)
    {
        var pattern = new Regex("^" + Regex.Escape(prefix) + @"\d{4}-\d{2}-\d{2}\d{8}(_\d{3,})?\.log$",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        var deleted = 0;
        try
        {
            foreach (var file in new DirectoryInfo(directory).EnumerateFiles(prefix + "*.log"))
            {
                if (!pattern.IsMatch(file.Name)) continue;
                if (nowUtc - file.LastWriteTimeUtc <= RetainedFileTimeLimit) continue;
                try
                {
                    file.Delete();
                    deleted++;
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }

        return deleted;
    }
}
