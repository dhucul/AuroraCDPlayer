using System.IO;
using System.Text;

namespace AuroraCDPlayer.Services;

/// <summary>
/// Appends one entry per online metadata lookup to a user-writable log, so a disc that comes
/// back with the wrong titles can be diagnosed: the disc ids we computed, which provider
/// answered, and what it returned. Best-effort - a log we cannot write must never disturb
/// playback, so every failure is swallowed.
/// </summary>
public static class CdMetadataLog
{
    private static readonly object Gate = new();

    /// <summary>Full path of the log, e.g. %LOCALAPPDATA%\AuroraCDPlayer\metadata-lookups.log.</summary>
    public static string LogPath { get; } = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "AuroraCDPlayer",
        "metadata-lookups.log");

    public static void Write(string text)
    {
        try
        {
            lock (Gate)
            {
                Directory.CreateDirectory(Path.GetDirectoryName(LogPath)!);
                File.AppendAllText(LogPath, text, Encoding.UTF8);
            }
        }
        catch
        {
            // Never let a logging problem cost a title, let alone crash a background lookup.
        }
    }
}
