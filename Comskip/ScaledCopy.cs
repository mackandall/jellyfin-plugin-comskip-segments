using System;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Data.Enums;
using Jellyfin.Plugin.ComskipSegments.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using MediaBrowser.Model.Configuration;
using MediaBrowser.Model.Dlna;
using MediaBrowser.Model.Dto;
using MediaBrowser.Model.Entities;
using MediaBrowser.Model.MediaInfo;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Comskip;

/// <summary>
/// A copy of a recording, scaled down and in SDR, for Comskip to analyse (<see cref="PluginConfiguration.AnalysisHeight"/>).
/// Comskip decodes in software: a UHD recording costs it several cores and about half the
/// recording's length for a full scan, and a live scan can't keep up. It also reads an HDR
/// picture as if it were SDR, flat and dim, and on a UHD HDR game it found the channel logo in
/// too few frames to use, and no breaks.
///
/// The copy is made on the GPU Jellyfin's hardware transcoding is set up with, whichever
/// interface that is: its ffmpeg command comes from Jellyfin's own <see cref="EncodingHelper"/>,
/// on a copy of the server's encoding options, the way trickplay builds its command. Jellyfin's
/// ffmpeg decodes, scales and, for HDR, tone maps it as it would for playback. Every audio
/// track is copied (Comskip listens for silences) and the source's timestamps are kept, so
/// the copy's breaks fall where the recording's do. Without hardware acceleration set up, or
/// when a copy fails, the recording is analysed as it is.
///
/// Jellyfin's services are resolved per call: the scans that use this class run from the
/// segment provider, which must not take Jellyfin's managers in its constructor graph.
/// </summary>
public sealed class ScaledCopy
{
    /// <summary>The folder under the work directory that holds the copies.</summary>
    public const string FolderName = "scaled";

    /// <summary>How long a copy that follows a recording may take to write its first bytes before it counts as failed.</summary>
    private static readonly TimeSpan StartCheck = TimeSpan.FromSeconds(15);

    /// <summary>How far a copy may fall short of the recording and still stand in for it, in seconds.</summary>
    public const double CoverSlackSeconds = 10;

    private readonly IServiceProvider _services;
    private readonly ILogger<ScaledCopy> _logger;
    private int _toldNoHardware;

    /// <summary>Initializes a new instance of the <see cref="ScaledCopy"/> class.</summary>
    public ScaledCopy(IServiceProvider services, ILogger<ScaledCopy> logger)
    {
        _services = services;
        _logger = logger;
    }

    /// <summary>The height to analyse at, or 0 to analyse recordings as they are.</summary>
    public static int Height(PluginConfiguration config)
        => config.AnalysisHeight > 0 ? Math.Clamp(config.AnalysisHeight, 240, 1080) : 0;

    /// <summary>How long a copy may go unwritten before <see cref="Sweep"/> deletes it.</summary>
    public static readonly TimeSpan SweepAge = TimeSpan.FromDays(1);

    /// <summary>
    /// Where the copy of <paramref name="source"/> goes: the same file name, so Comskip's output is
    /// named as for the recording, in a folder of its own named as <see cref="FrameData.NameFor"/>
    /// names it, so two recordings of the same name in different folders get a copy each.
    /// </summary>
    public static string CopyPath(string workDir, string source)
        => Path.Combine(workDir, FolderName, FrameData.NameFor(source), Path.GetFileName(source));

    /// <summary>Recordings up to this tall and in SDR are analysed as they are, whatever the copy's height.</summary>
    public const int CopyAbove = 1080;

    /// <summary>
    /// Whether a recording this tall, and HDR or not, is analysed from a copy <paramref name="height"/> high:
    /// one taller than <see cref="CopyAbove"/>, or HDR. An HD copy took longer to make than Comskip took to
    /// read the HD recording, and saved a fifth of its CPU; a UHD one cut the scan to a third and the CPU
    /// to an eighth, with the same breaks.
    /// </summary>
    public static bool Wants(int height, int? videoHeight, bool hdr)
        => height > 0 && videoHeight is > 0 && (videoHeight > Math.Max(height, CopyAbove) || hdr);

    /// <summary>Whether a copy covers the whole recording: both durations known, and the copy at most <see cref="CoverSlackSeconds"/> short.</summary>
    public static bool Covers(double? recordingSeconds, double? copySeconds)
        => recordingSeconds is > 0 && copySeconds is > 0 && copySeconds >= recordingSeconds - CoverSlackSeconds;

    /// <summary>
    /// <paramref name="input"/> (an <see cref="EncodingHelper.GetInputArgument"/>) with options put
    /// in front of its <c>-i</c>, so they apply to the recording rather than to the device setup before it.
    /// </summary>
    public static string WithInputOptions(string input, string options)
    {
        // The first -i: the device setup before it has none, and the recording's name after it may.
        var at = input.IndexOf(" -i ", StringComparison.Ordinal);
        if (at < 0)
        {
            at = input.StartsWith("-i ", StringComparison.Ordinal) ? -1 : throw new ArgumentException("no -i in " + input, nameof(input));
        }

        return at < 0 ? options + " " + input : input[..at] + " " + options + input[at..];
    }

    /// <summary>
    /// A copy of a finished recording when <paramref name="config"/> asks for one and the recording
    /// is taller or HDR: one made already (a live scan's) when it covers the recording, else a new
    /// one. Null when the recording is to be analysed as it is, including when the copy fails.
    /// <paramref name="started"/> is given each ffmpeg's process id, so it can be paused, and with
    /// <paramref name="activeTime"/> the timeout counts only the time ffmpeg has run.
    /// </summary>
    public async Task<string?> PrepareAsync(
        string source,
        string workDir,
        PluginConfiguration config,
        TimeSpan timeout,
        CancellationToken cancellationToken,
        Action<int>? started = null,
        Func<TimeSpan>? activeTime = null)
    {
        var height = Height(config);
        if (height == 0)
        {
            return null;
        }

        var original = await ProbeAsync(source, cancellationToken).ConfigureAwait(false);
        var video = original?.VideoStream;
        var hdr = video?.VideoRange == VideoRange.HDR;
        if (original is null || !Wants(height, video?.Height, hdr))
        {
            return null;
        }

        var copy = CopyPath(workDir, source);
        if (File.Exists(copy) && Covers(Seconds(original), Seconds(await ProbeAsync(copy, cancellationToken).ConfigureAwait(false))))
        {
            _logger.LogInformation("Analysing the {Height}p copy of {Media} the live scan made", height, source);
            return copy;
        }

        foreach (var tonemap in hdr ? new[] { true, false } : new[] { false })
        {
            var took = Stopwatch.StartNew();
            var (made, code, tail) = await MakeAsync(source, copy, height, original, tonemap, timeout, started, activeTime, cancellationToken).ConfigureAwait(false);
            if (made)
            {
                _logger.LogInformation(
                    "Made a {Height}p copy of {Media}{Hdr} in {Elapsed:mm\\:ss}",
                    height,
                    source,
                    tonemap ? ", tone mapped from HDR," : hdr ? " without tone mapping" : string.Empty,
                    took.Elapsed);
                return copy;
            }

            if (code is null)
            {
                return null; // timed out, or ffmpeg could not be started: said so already
            }

            if (tonemap)
            {
                // Jellyfin's tone mapping on this server failed (for one, Intel's OpenCL path with no
                // OpenCL runtime): a copy only scaled down still spares Comskip most of the work.
                _logger.LogWarning("The tone mapped {Height}p copy of {Media} failed (exit code {Code}); making one without tone mapping. {Tail}", height, source, code, tail);
            }
            else
            {
                _logger.LogWarning("The {Height}p copy of {Media} failed (exit code {Code}); analysing the recording itself. {Tail}", height, source, code, tail);
            }
        }

        return null;
    }

    /// <summary>One attempt at a copy of a finished recording: whether it covers the recording, ffmpeg's exit code (null when it timed out or did not start), and its output's end.</summary>
    private async Task<(bool Made, int? Code, string Tail)> MakeAsync(
        string source,
        string copy,
        int height,
        MediaSourceInfo original,
        bool tonemap,
        TimeSpan timeout,
        Action<int>? started,
        Func<TimeSpan>? activeTime,
        CancellationToken cancellationToken)
    {
        using var process = Start(source, copy, height, original, tonemap, null, out var tail);
        if (process is null)
        {
            return (false, null, string.Empty);
        }

        started?.Invoke(process.Id);
        var clock = Stopwatch.StartNew();
        var ran = activeTime ?? (() => clock.Elapsed);
        try
        {
            // Timed on the time it actually ran, as Comskip is: a copy paused from the Queue tab isn't timed out.
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            var exited = process.WaitForExitAsync(timeoutCts.Token);
            while (!exited.IsCompleted)
            {
                await Task.WhenAny(exited, Task.Delay(TimeSpan.FromSeconds(1), cancellationToken)).ConfigureAwait(false);
                cancellationToken.ThrowIfCancellationRequested();
                if (!exited.IsCompleted && ran() > timeout)
                {
                    timeoutCts.Cancel();
                }
            }

            await exited.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            Kill(process);
            Delete(copy);
            if (cancellationToken.IsCancellationRequested)
            {
                throw;
            }

            _logger.LogWarning("The {Height}p copy of {Media} timed out after {Timeout}; analysing the recording itself", height, source, timeout);
            return (false, null, tail.ToString());
        }

        var made = process.ExitCode == 0 ? await ProbeAsync(copy, cancellationToken).ConfigureAwait(false) : null;
        if (Covers(Seconds(original), Seconds(made)))
        {
            return (true, 0, string.Empty);
        }

        Delete(copy);
        return (false, process.ExitCode, tail.ToString());
    }

    /// <summary>
    /// Starts a copy that follows a recording still being written, when <paramref name="config"/>
    /// asks for one and the recording is taller or HDR. Like the live Comskip it waits out a stalled
    /// recording for <paramref name="stall"/> before it ends. Null when the recording is to be read as it is.
    /// </summary>
    public async Task<Following?> StartFollowingAsync(string source, string workDir, PluginConfiguration config, TimeSpan stall, CancellationToken cancellationToken)
    {
        var height = Height(config);
        if (height == 0)
        {
            return null;
        }

        var original = await ProbeAsync(source, cancellationToken).ConfigureAwait(false);
        var video = original?.VideoStream;
        var hdr = video?.VideoRange == VideoRange.HDR;
        if (original is null || !Wants(height, video?.Height, hdr))
        {
            return null;
        }

        var copy = CopyPath(workDir, source);
        foreach (var tonemap in hdr ? new[] { true, false } : new[] { false })
        {
            var process = Start(source, copy, height, original, tonemap, stall, out var tail);
            if (process is null)
            {
                return null;
            }

            // A pipeline the server can't run fails within moments: wait for the first of the copy.
            var deadline = DateTime.UtcNow + StartCheck;
            try
            {
                while (DateTime.UtcNow < deadline && !process.HasExited && !HasBytes(copy))
                {
                    await Task.Delay(250, cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                Kill(process);
                process.Dispose();
                Delete(copy);
                throw;
            }

            if (!process.HasExited)
            {
                _logger.LogInformation(
                    "Making a {Height}p copy of {Media} as it records{Hdr}",
                    height,
                    source,
                    tonemap ? ", tone mapped from HDR" : hdr ? ", without tone mapping" : string.Empty);
                return new Following(process, tail, copy);
            }

            _logger.LogWarning(
                tonemap ? "The tone mapped {Height}p copy of {Media} failed (exit code {Code}); making one without tone mapping. {Tail}" : "The {Height}p copy of {Media} failed (exit code {Code}); reading the recording itself. {Tail}",
                height,
                source,
                process.ExitCode,
                tail);
            process.Dispose();
            Delete(copy);
        }

        return null;
    }

    /// <summary>Deletes a copy and its folder, when there is one.</summary>
    public static void Delete(string? copy)
    {
        try
        {
            if (copy is not null && File.Exists(copy))
            {
                File.Delete(copy);
            }

            if (Path.GetDirectoryName(copy) is { } folder
                && Path.GetFileName(Path.GetDirectoryName(folder)) == FolderName
                && Directory.Exists(folder)
                && !Directory.EnumerateFileSystemEntries(folder).Any())
            {
                Directory.Delete(folder);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            // left for the next copy of the same recording to replace, or for the sweep
        }
    }

    /// <summary>
    /// Deletes the copies in <paramref name="workDir"/> not written to for <see cref="SweepAge"/>: a
    /// live scan's whose scan after the recording never came (the recording deleted, or the setting
    /// turned off meanwhile), or one a scan stopped by a server restart left. A copy being made is
    /// written to every few seconds.
    /// </summary>
    public static void Sweep(string workDir, ILogger logger)
    {
        var root = Path.Combine(workDir, FolderName);
        if (string.IsNullOrWhiteSpace(workDir) || !Directory.Exists(root))
        {
            return;
        }

        var cutoff = DateTime.UtcNow - SweepAge;
        foreach (var entry in Directory.EnumerateFileSystemEntries(root))
        {
            try
            {
                var folder = Directory.Exists(entry);
                var written = folder
                    ? Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).Select(File.GetLastWriteTimeUtc).DefaultIfEmpty(Directory.GetLastWriteTimeUtc(entry)).Max()
                    : File.GetLastWriteTimeUtc(entry);
                if (written >= cutoff)
                {
                    continue;
                }

                if (folder)
                {
                    Directory.Delete(entry, recursive: true);
                }
                else
                {
                    File.Delete(entry);
                }

                logger.LogInformation("Deleted the scaled copy {Copy}, unused since {Written:u}", entry, written);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogDebug(ex, "Could not check or delete the scaled copy {Copy}", entry);
            }
        }
    }

    /// <summary>A file's streams, through Jellyfin's own probe; null when it has no readable video yet.</summary>
    public async Task<MediaSourceInfo?> ProbeAsync(string path, CancellationToken cancellationToken)
    {
        try
        {
            var encoder = _services.GetRequiredService<IMediaEncoder>();
            var info = await encoder.GetMediaInfo(
                new MediaInfoRequest
                {
                    MediaSource = new MediaSourceInfo { Path = path, Protocol = MediaProtocol.File, Id = Guid.NewGuid().ToString("N", CultureInfo.InvariantCulture) },
                    MediaType = DlnaProfileType.Video,
                    ExtractChapters = false,
                },
                cancellationToken).ConfigureAwait(false);
            info.Path = path;
            info.Protocol = MediaProtocol.File;
            return info.VideoStream is { Height: > 0 } ? info : null;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not probe {Path}", path);
            return null;
        }
    }

    private static bool HasBytes(string path)
    {
        try
        {
            return new FileInfo(path).Length > 0;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static double? Seconds(MediaSourceInfo? info)
        => info?.RunTimeTicks is > 0 ? TimeSpan.FromTicks(info.RunTimeTicks.Value).TotalSeconds : null;

    /// <summary>The ffmpeg arguments for a copy, from Jellyfin's encoding helper; null without hardware acceleration.</summary>
    private string? Arguments(string source, string copy, int height, MediaSourceInfo original, bool tonemap, TimeSpan? follow)
    {
        var shared = _services.GetRequiredService<IConfigurationManager>().GetEncodingOptions();
        if (shared.HardwareAccelerationType == HardwareAccelerationType.none)
        {
            if (Interlocked.Exchange(ref _toldNoHardware, 1) == 0)
            {
                _logger.LogInformation("Recordings are analysed as they are: no hardware acceleration is set up in Jellyfin's transcoding settings for the scaled copy");
            }

            return null;
        }

        // A copy: changing the server's own instance would change every transcode.
        var options = JsonSerializer.Deserialize<EncodingOptions>(JsonSerializer.Serialize(shared))!;
        // Comskip needs SDR whatever playback does; the copy without it is the fallback.
        options.EnableTonemapping = tonemap;

        var helper = _services.GetRequiredService<EncodingHelper>();
        var state = new EncodingJobInfo(TranscodingJobType.Progressive)
        {
            IsVideoRequest = true, // without it the input gets no hardware acceleration
            MediaSource = original,
            VideoStream = original.VideoStream,
            MediaPath = source,
            BaseRequest = new BaseEncodingJobOptions { MaxHeight = height, VideoCodec = "h264", VideoBitRate = 3_000_000 },
            OutputVideoCodec = "h264",
            OutputAudioCodec = "copy",
        };
        var encoder = helper.GetVideoEncoder(state, options);
        var input = helper.GetInputArgument(state, options, "ts").Trim();
        if (follow is { } wait)
        {
            // Read on at the end of the file, and end once it has not grown for that long.
            input = WithInputOptions(input, "-follow 1 -rw_timeout " + ((long)wait.TotalMicroseconds).ToString(CultureInfo.InvariantCulture));
        }

        var filter = helper.GetVideoProcessingFilterParam(state, options, encoder).Trim();
        var quality = helper.GetVideoQualityParam(state, encoder, options, EncoderPreset.veryfast).Trim();
        return string.Join(
            ' ',
            "-nostdin -hide_banner -v error -y",
            input,
            "-map 0:v:0 -map 0:a?",
            filter,
            "-c:v " + encoder,
            quality,
            "-c:a copy -copyts -f mpegts",
            "\"" + copy + "\"");
    }

    private Process? Start(string source, string copy, int height, MediaSourceInfo original, bool tonemap, TimeSpan? follow, out OutputTail tail)
    {
        tail = new OutputTail();
        string? arguments;
        try
        {
            arguments = Arguments(source, copy, height, original, tonemap, follow);
        }
        catch (Exception ex) when (ex is InvalidOperationException or ArgumentException or NullReferenceException)
        {
            _logger.LogWarning(ex, "Jellyfin could not build the command for a {Height}p copy of {Media}; analysing the recording itself", height, source);
            return null;
        }

        if (arguments is null)
        {
            return null;
        }

        Delete(copy); // a failed earlier attempt's (this deletes its folder too, so first)
        Directory.CreateDirectory(Path.GetDirectoryName(copy)!);
        var info = new ProcessStartInfo
        {
            FileName = _services.GetRequiredService<IMediaEncoder>().EncoderPath,
            Arguments = arguments,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        _logger.LogDebug("Scaled copy: {Ffmpeg} {Arguments}", info.FileName, arguments);
        var process = new Process { StartInfo = info, EnableRaisingEvents = true };
        var lines = tail;
        process.OutputDataReceived += (_, e) => lines.Add(e.Data);
        process.ErrorDataReceived += (_, e) => lines.Add(e.Data);
        try
        {
            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();
            return process;
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or InvalidOperationException)
        {
            _logger.LogWarning(ex, "ffmpeg could not be started from {Path} for a scaled copy", info.FileName);
            process.Dispose();
            return null;
        }
    }

    internal static void Kill(Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            // already gone
        }
    }

    /// <summary>A copy being made from a recording still being written.</summary>
    public sealed class Following : IDisposable
    {
        /// <summary>How long a copy may take to catch up with a recording that has ended.</summary>
        public static readonly TimeSpan FinishLimit = TimeSpan.FromMinutes(3);

        private readonly Process _process;
        private readonly OutputTail _tail;

        internal Following(Process process, OutputTail tail, string path)
        {
            _process = process;
            _tail = tail;
            Path = path;
        }

        /// <summary>Gets the copy's path.</summary>
        public string Path { get; }

        /// <summary>Gets a value indicating whether ffmpeg has exited.</summary>
        public bool HasExited
        {
            get
            {
                try
                {
                    return _process.HasExited;
                }
                catch (InvalidOperationException)
                {
                    return true;
                }
            }
        }

        /// <summary>Gets the last part of ffmpeg's output.</summary>
        public string Tail => _tail.ToString();

        /// <summary>
        /// Once the recording has ended, waits for the copy to catch up, which shows as its file
        /// no longer growing while ffmpeg waits at the recording's end, for up to
        /// <see cref="FinishLimit"/>, and then stops ffmpeg.
        /// </summary>
        public async Task FinishAsync(CancellationToken cancellationToken)
        {
            var step = TimeSpan.FromSeconds(2);
            var deadline = DateTime.UtcNow + FinishLimit;
            var still = TimeSpan.Zero;
            long last = -1;
            while (!HasExited && DateTime.UtcNow < deadline && still < TimeSpan.FromSeconds(10))
            {
                await Task.Delay(step, cancellationToken).ConfigureAwait(false);
                long size;
                try
                {
                    size = new FileInfo(Path).Length;
                }
                catch (IOException)
                {
                    size = -1;
                }

                still = size == last ? still + step : TimeSpan.Zero;
                last = size;
            }

            Kill(_process);
        }

        /// <inheritdoc />
        public void Dispose()
        {
            Kill(_process);
            _process.Dispose();
        }
    }
}
