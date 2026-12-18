using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Comskip;

/// <summary>
/// Comskip's per-frame data, kept per recording when <c>KeepFrameData</c> is on: the
/// <c>.csv</c> that <c>output_framearray</c> writes, the logo file, the ini the scan ran with
/// and Comskip's own <c>.edl</c>, in <c>&lt;data&gt;/comskip-segments/frames/&lt;recording&gt;</c>.
/// Given the <c>.csv</c> instead of the video, Comskip analyses the recording again without
/// decoding it, in seconds, so an ini change can be tried on past recordings cheaply. A
/// re-scan replaces a recording's folder, and a folder whose recording is gone is deleted: not one
/// whose recording is only out of reach, on a share that didn't mount (<see cref="GoneRecordings"/>).
/// </summary>
public static class FrameData
{
    /// <summary>The folder under the plugin's data folder that holds one folder per recording.</summary>
    public const string FolderName = "frames";

    /// <summary>The file in each folder that names its recording.</summary>
    private const string RecordingFile = "recording.txt";

    /// <summary>The folder for <paramref name="mediaPath"/> (<see cref="NameFor"/>).</summary>
    public static string FolderFor(string dataFolder, string mediaPath)
        => Path.Combine(dataFolder, FolderName, NameFor(mediaPath));

    /// <summary>A folder name for <paramref name="mediaPath"/>: its file name, and a hash of its path to keep two recordings of the same name apart.</summary>
    public static string NameFor(string mediaPath)
    {
        var name = Path.GetFileNameWithoutExtension(mediaPath);
        var safe = new string(name.Select(c => Path.GetInvalidFileNameChars().Contains(c) ? '_' : c).ToArray());
        var hash = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(mediaPath)))[..8].ToLowerInvariant();
        return safe + "-" + hash;
    }

    /// <summary>
    /// Keeps what Comskip wrote for <paramref name="mediaPath"/> beside <paramref name="edlPath"/>:
    /// the <c>.csv</c> and logo file are moved, the <c>.edl</c> and the ini copied. Returns the folder,
    /// or null when there was no <c>.csv</c> to keep.
    /// </summary>
    public static string? Keep(string dataFolder, string mediaPath, string edlPath, string iniPath, ILogger logger)
    {
        var workDir = Path.GetDirectoryName(edlPath) ?? string.Empty;
        var baseName = Path.GetFileNameWithoutExtension(edlPath);
        var csv = Path.Combine(workDir, baseName + ".csv");
        if (!File.Exists(csv))
        {
            logger.LogWarning("Comskip wrote no frame data for {Path}: is output_framearray turned off further down the ini?", mediaPath);
            return null;
        }

        var folder = FolderFor(dataFolder, mediaPath);
        try
        {
            if (Directory.Exists(folder))
            {
                Directory.Delete(folder, recursive: true); // a re-scan replaces the last one's
            }

            Directory.CreateDirectory(folder);
            File.Move(csv, Path.Combine(folder, baseName + ".csv"));
            var logo = Path.Combine(workDir, baseName + ".logo.txt");
            if (File.Exists(logo))
            {
                File.Move(logo, Path.Combine(folder, baseName + ".logo.txt"));
            }

            File.Copy(edlPath, Path.Combine(folder, baseName + ".edl"));
            File.Copy(iniPath, Path.Combine(folder, "comskip.ini"));
            File.WriteAllText(Path.Combine(folder, RecordingFile), mediaPath + "\n");
            logger.LogInformation("Kept Comskip's frame data for {Path} in {Folder}", mediaPath, folder);
            return folder;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "Could not keep Comskip's frame data for {Path} in {Folder}", mediaPath, folder);
            return null;
        }
    }

    /// <summary>Deletes the folders whose recording is gone (<see cref="GoneRecordings"/>).</summary>
    public static void Sweep(string dataFolder, ILogger logger)
    {
        var root = Path.Combine(dataFolder, FolderName);
        if (!Directory.Exists(root))
        {
            return;
        }

        foreach (var folder in Directory.EnumerateDirectories(root))
        {
            try
            {
                var named = Path.Combine(folder, RecordingFile);
                var recording = File.Exists(named) ? File.ReadAllText(named).Trim() : null;
                if (recording is null || GoneRecordings.IsGone(recording))
                {
                    Directory.Delete(folder, recursive: true);
                    logger.LogInformation("Deleted the frame data of {Recording}, which is gone", recording ?? folder);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not check or delete the frame data in {Folder}", folder);
            }
        }
    }
}
