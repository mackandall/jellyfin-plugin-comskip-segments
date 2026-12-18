using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
using System.Text.Json;
using System.Threading.Tasks;
using Jellyfin.Plugin.ComskipSegments.Comskip;
using Jellyfin.Plugin.ComskipSegments.Configuration;
using MediaBrowser.Common.Configuration;
using MediaBrowser.Controller.MediaEncoding;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Detection;

/// <summary>
/// Tracks the live, still-running Comskip processes started by
/// <see cref="LiveScanStarter"/> against recordings that are still being written, keyed
/// by recording path, and owns what each of them has found so far
/// (<see cref="GetLiveBreaks"/>): the one answer the segment provider, the guide badges
/// and <c>/ComskipSegments/Live</c> all give. <see cref="TryHarvest"/> is how
/// <see cref="DetectionManager"/> collects the result once a recording settles, instead
/// of running a fresh full-file scan.
///
/// A live job is launched exactly like <see cref="Comskip.ComskipRunner"/> launches a
/// normal one (same args, same work dir, same output-file naming), except it is never
/// awaited to completion — the intent is that Comskip's own <c>live_tv=1</c> mode tails a
/// growing file and only exits when the process is killed, flushing a valid,
/// continuously-updated partial .edl to disk the whole time (confirmed in testing:
/// readable even after a hard kill). Comskip rewrites that file from scratch
/// (<c>"wb"</c>) every so many seconds of media, so a read can catch it empty or cut
/// short; a read counts only when the file was unchanged across it, and an empty one
/// never replaces a list that had breaks.
///
/// In practice, confirmed live against a real recording, Comskip can also exit ON ITS OWN
/// well before the recording finishes — observed exiting after ~2 minutes of a 21-minute
/// recording, hitting comskip.ini's <c>live_tv_retries</c> limit on a pause in the writer's
/// pacing (16 in the ini Install Comskip writes: 64 s). The live ini now sets it from the
/// stalled recording timeout (<see cref="ComskipIni.LiveKeys"/>). A self-exited process's .edl only covers whatever it saw before
/// it gave up (but see <see cref="FinishedWithFile"/>: exiting after the recording stopped
/// growing is the normal end, with the whole file read) — silently trusting it as "the" result for the whole recording would be
/// **worse** than not having this feature at all. So every path that would hand a job's
/// .edl to a caller first checks whether the process is still alive: still running means
/// we killed it ourselves because the recording actually settled (the intended path,
/// trustworthy); already exited on its own means the partial is unreliable and is
/// discarded, falling back to a full-file scan instead. While the recording is still in
/// progress a self-exited job is dropped and the starter brings it back on its next
/// pass, up to <see cref="MaxRestarts"/> times per recording; the restarted process
/// re-reads the file from the start, so until it has caught up its list is a prefix,
/// and breaks already known beyond that prefix are kept rather than withdrawn.
///
/// That live list is Comskip's own, which clusters black frames only: on a broadcast
/// whose breaks have no black frames (UK sports feeds, for one) it reports almost
/// nothing until the final pass. A Comskip built with the <c>live_master_interval</c>
/// change (github.com/kontell/Comskip, branch comseg) also runs its full analysis every
/// N seconds of content, one at a time, in a forked child that writes
/// <c>&lt;base&gt;.master.edl</c> beside the live list. The live job alone is given that
/// key, through a copy of the ini written for it, so the finished-file scans never fork.
/// When a pass written by this job exists it is the answer, after
/// <see cref="LiveBreakTracker"/>: a break counts once two consecutive passes report it,
/// its end follows the latest pass while the break is on air, it is withdrawn only after
/// two passes without it, and breaks under <see cref="MinPeriodicBreakSeconds"/> are left
/// to the final pass. Until two passes are in, the answer is what was known before
/// (nothing, for a new recording), which is what tells "not confirmed yet" from
/// "confirmed none". A process started again after a restart carries on from the breaks
/// the analyses had confirmed. A job that wrote passes is not harvested as the final
/// result, because its last pass is up to N seconds stale and ends inside a break on air
/// are provisional; the full scan after the recording settles is the final word, unless
/// the job finished with the whole file and ran Comskip's own final pass. Stock Comskip
/// ignores the key and never writes the file.
/// </summary>
public sealed class LiveScanCoordinator : IDisposable
{
    /// <summary>
    /// Safety net for a job nothing ever harvests (feature toggled off mid-recording,
    /// the recording watcher's settle check never fires, a plugin bug). Without this, an
    /// abandoned live Comskip process would run forever.
    /// </summary>
    private static readonly TimeSpan MaxJobAge = TimeSpan.FromHours(12);

    /// <summary>
    /// How many times a live job that exited on its own is started again for the same
    /// recording. Counted on the path, not the job: <see cref="LiveScanStarter"/> starts
    /// a job for any in-progress recording that is not tracked, which is how a
    /// self-exited one comes back, so a count on the job would reset with it.
    /// </summary>
    private const int MaxRestarts = 2;

    /// <summary>How much of a scaled copy must be written before a live Comskip opens it.</summary>
    private const long MinCopyBytes = 1_000_000;

    /// <summary>How long a new scaled copy may take to write its start.</summary>
    private static readonly TimeSpan CopyStartLimit = TimeSpan.FromSeconds(30);

    // The scaled copies being made, by recording, which outlive a live job that is started
    // again; null for a recording read as it is (no copy wanted, or it failed to start).
    private readonly ConcurrentDictionary<string, ScaledCopy.Following?> _copies = new(StringComparer.OrdinalIgnoreCase);

    // The copies being started in the background, by recording, each with the object only its
    // start holds: one whose entry has gone or changed by the time it has started is dropped.
    private readonly Dictionary<string, object> _copyStarts = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _copyGate = new();
    private readonly CancellationTokenSource _stopping = new();

    // A live scan must have read at least this much of the recording for its list to be
    // the whole picture: at harvest to be trusted, and while recording to be allowed to
    // withdraw breaks already known (a restarted process starts from the beginning).
    private const double MinHarvestProgress = 0.97;

    /// <summary>Consecutive periodic passes a break must appear in before it is answered.</summary>
    private const int ConfirmPasses = 2;

    /// <summary>
    /// How many of the latest passes' ends a break's end is the least of (see
    /// <see cref="LiveBreakTracker"/>): a viewer close to live gets fewer skips of a break still
    /// on air, and none loses the programme after one.
    /// </summary>
    private const int ConfirmEndPasses = 3;

    /// <summary>
    /// Shortest break answered from the periodic analysis. The final pass applies the
    /// ini's min_commercialbreak; a pass over a growing file can report shorter ones (a
    /// 7.8 s "break" at the very start of a recording, seen live, that the final pass
    /// dropped). The tracker keeps a shorter one as a candidate, so one that grows is
    /// answered as soon as it is long enough.
    /// </summary>
    private const double MinPeriodicBreakSeconds = 20;

    private const string LiveIniSuffix = ".live.ini";
    private const string MasterEdlSuffix = ".master.edl";
    private const string MasterTmpEdlSuffix = ".master.tmp.edl";

    private readonly ILogger<LiveScanCoordinator> _logger;
    private readonly IServiceProvider _serviceProvider;
    private readonly ConcurrentDictionary<string, LiveJob> _jobs = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Restarts> _restarts = new(StringComparer.OrdinalIgnoreCase);

    // Per recording path: the last answer GetLiveBreaksAsync gave, on Comskip's clock. Kept
    // apart from the job, and on disk (_answersFile), so that a Comskip process started again
    // after it gave up, or after a server restart, cannot withdraw breaks it has not reached
    // yet, and so that the provider keeps serving the breaks between the live job's end and
    // the final result (ForgetLiveBreaks).
    private readonly ConcurrentDictionary<string, LiveAnswer> _answers = new(StringComparer.OrdinalIgnoreCase);
    private readonly string? _answersFile;
    private readonly object _answersSaveGate = new();

    // Orders the live publishes and the harvest: a publish in flight finishes before
    // the harvest drops the job, and none starts after (the publisher re-checks
    // IsTracking under it), so a live list can never land on top of the final result.
    private readonly SemaphoreSlim _publishGate = new(1, 1);
    private bool _disposed;

    public LiveScanCoordinator(ILogger<LiveScanCoordinator> logger, IApplicationPaths applicationPaths, IServiceProvider serviceProvider)
    {
        _logger = logger;
        _serviceProvider = serviceProvider;
        try
        {
            _answersFile = Path.Combine(PluginDataFolder.Get(applicationPaths, logger), "live-breaks.json");
            LoadAnswers();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            _logger.LogWarning(ex, "Could not read the live breaks kept from before the restart");
        }
    }

    /// <summary>True if a live job is already tracked for this path.</summary>
    public bool IsTracking(string path) => _jobs.ContainsKey(Normalize(path));

    /// <summary>The recording paths with a live job tracked right now.</summary>
    public IReadOnlyList<string> TrackedPaths() => _jobs.Keys.ToList();

    /// <summary>
    /// Launch a live-tuned Comskip process against <paramref name="mediaPath"/> and
    /// start tracking it. No-op if one is already tracked for this path, or if the
    /// recording has used up its restarts (see class remarks).
    /// </summary>
    public void Start(string comskipPath, string iniPath, string workDir, string mediaPath)
    {
        if (_disposed)
        {
            return;
        }

        var key = Normalize(mediaPath);
        if (_jobs.ContainsKey(key))
        {
            return;
        }

        var restarts = _restarts.TryGetValue(key, out var r) ? r.Count : 0;
        if (restarts > MaxRestarts)
        {
            return; // gave up on this recording; said so when the count ran out
        }

        comskipPath = comskipPath.Trim();
        iniPath = iniPath.Trim();
        workDir = workDir.Trim();

        try
        {
            // A copy scaled down on the GPU, when one is asked for: Comskip reads it as it grows.
            // It is started in the background, so it holds up no other recording's live scan:
            // the starter's next poll comes back here and starts Comskip on it.
            if (!CopyFor(key, mediaPath, workDir, out var copy))
            {
                return;
            }

            var readPath = copy?.Path ?? mediaPath;

            Directory.CreateDirectory(workDir);
            ComskipRunner.ClearOldOutput(workDir, mediaPath, _logger);
            var baseName = Path.GetFileNameWithoutExtension(mediaPath);

            // A previous recording with the same base name may have left its passes here,
            // and they would read as this job's. The work directory is shared and the
            // normal cleanup never removed them.
            foreach (var leftover in new[] { Path.Combine(workDir, baseName + MasterEdlSuffix), Path.Combine(workDir, baseName + MasterTmpEdlSuffix) })
            {
                File.Delete(leftover);
            }

            iniPath = LiveIni(iniPath, Path.Combine(workDir, baseName + LiveIniSuffix));

            var psi = new ProcessStartInfo
            {
                FileName = comskipPath,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
                WorkingDirectory = workDir
            };
            psi.ArgumentList.Add($"--ini={iniPath}");
            psi.ArgumentList.Add($"--output={workDir}");
            psi.ArgumentList.Add(readPath);

            var process = new Process { StartInfo = psi, EnableRaisingEvents = false };
            var log = new OutputTail();

            // Must drain these even though we normally don't care about the content — an
            // unread, full redirected-output pipe would eventually block Comskip's own
            // writes for a job that can run for hours. Kept (bounded) so a self-exit can
            // be diagnosed instead of just logged as an unexplained surprise.
            process.OutputDataReceived += (_, e) => log.Add(e.Data);
            process.ErrorDataReceived += (_, e) => log.Add(e.Data);

            process.Start();
            process.BeginOutputReadLine();
            process.BeginErrorReadLine();

            var edlPath = Path.Combine(workDir, baseName + ".edl");
            var job = new LiveJob(process, edlPath, Path.Combine(workDir, baseName + MasterEdlSuffix), DateTime.UtcNow, log, readPath);

            if (!_jobs.TryAdd(key, job))
            {
                // Lost a race with another Start() call for the same path; keep the
                // other one, discard ours.
                TryKill(process);
                return;
            }

            if (restarts == 0)
            {
                _logger.LogInformation("Started live Comskip scan for in-progress recording {Path}", mediaPath);
            }
            else
            {
                _logger.LogInformation("Restarted live Comskip scan for in-progress recording {Path} ({Restart} of {Max})", mediaPath, restarts, MaxRestarts);
            }
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "Could not start live Comskip scan for {Path}", mediaPath);
        }
    }

    /// <summary>
    /// The commercial breaks found so far in the recording at <paramref name="mediaPath"/>,
    /// in order, padded and on the file's clock (<see cref="ComskipClock"/>), as the final
    /// result will be. A tracked job answers from its live list. A read that caught Comskip
    /// mid-rewrite, or an empty one after a list that had breaks, gives the previous answer;
    /// while a restarted process is still catching up, breaks it has not reached yet are kept
    /// from the previous answer, also across a server restart. A job that has finished with
    /// the whole file answers from its complete list until it is harvested. With no job
    /// tracked (between a self-exit and the restart, before the starter's first pass after a
    /// server restart, or between the harvest and the final result) the previous answer
    /// stands until <see cref="ForgetLiveBreaks"/>. With a Comskip that writes the periodic
    /// full analysis, a tracked job answers from that instead, confirmed across passes (see
    /// class remarks). Null when nothing is known.
    /// </summary>
    public async Task<IReadOnlyList<CommercialBreak>?> GetLiveBreaksAsync(string mediaPath, CancellationToken cancellationToken)
    {
        var raw = Answer(mediaPath);
        return raw is null ? null : await OnFileClockAsync(raw, mediaPath, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// Drop what is remembered of a recording's live breaks: its final result is stored, or
    /// it is gone.
    /// </summary>
    public void ForgetLiveBreaks(string mediaPath)
    {
        var key = Normalize(mediaPath);
        _restarts.TryRemove(key, out _);
        if (_answers.TryRemove(key, out _))
        {
            SaveAnswers();
        }
    }

    /// <summary>The current answer on Comskip's clock (see <see cref="GetLiveBreaksAsync"/>).</summary>
    private IReadOnlyList<CommercialBreak>? Answer(string mediaPath)
    {
        var key = Normalize(mediaPath);
        var last = _answers.TryGetValue(key, out var known) ? known.Breaks : null;
        if (!_jobs.TryGetValue(key, out var job))
        {
            return last;
        }

        bool finished;
        try
        {
            finished = job.Process.HasExited;
        }
        catch (InvalidOperationException)
        {
            return last; // harvested or disposed meanwhile
        }

        if (finished && !FinishedWithFile(job, job.ReadPath))
        {
            return last; // gave up part-way: PruneStale drops it and the starter brings it back
        }

        var padding = Plugin.Instance?.Configuration.PaddingSeconds ?? 0;
        if (!finished && PeriodicPassWritten(job) is { } written)
        {
            IReadOnlyList<CommercialBreak> confirmed;
            lock (job.Gate) // the provider, the publisher and the badges ask at once: each pass counts once
            {
                if (job.Tracker is null)
                {
                    job.Tracker = new LiveBreakTracker(ConfirmPasses, MinPeriodicBreakSeconds, ConfirmEndPasses);
                    if (known is { Periodic: true })
                    {
                        // Started again after a restart: carry on from what the analyses had
                        // confirmed. Until the new process has caught up, its analyses cover
                        // only part of what the previous one had read and replay the provisional
                        // ends it went through on the way (cut short at its edge, then past the
                        // real end), so they are passed over and the previous answer stands.
                        job.Tracker.Seed(known.Breaks);
                        job.CatchingUpFromSeed = true;
                    }
                }

                if (written > job.LastPassUtc && TryReadStable(job.MasterEdlPath, out var passText))
                {
                    var catchingUp = ReadProgress(job.Process.Id, job.ReadPath) is < MinHarvestProgress;
                    if (job.CatchingUpFromSeed && catchingUp)
                    {
                        // replaying what the previous process already judged: passed over
                    }
                    else
                    {
                        job.CatchingUpFromSeed = false;
                        job.Tracker.Observe(EdlParser.ParseLines(passText.Split('\n'), padding), catchingUp);
                    }

                    job.LastPassUtc = written;
                }

                if (job.Tracker.Passes < ConfirmPasses)
                {
                    return last; // not confirmed yet: what was known stands
                }

                confirmed = job.Tracker.Confirmed;
            }

            Remember(key, last, confirmed, periodic: true);
            return confirmed;
        }

        if (!finished && known is { Periodic: true })
        {
            return last; // a process started again: its live list does not replace the analyses' answer before its first pass
        }

        if (!TryReadStable(job.EdlPath, out var text))
        {
            return last;
        }

        var pass = EdlParser.ParseLines(text.Split('\n'), padding);
        if (pass.Count == 0 && last is { Count: > 0 })
        {
            return last; // Comskip's live list only ever grows: an empty read is a truncated one
        }

        IReadOnlyList<CommercialBreak> result = pass;
        if (!finished && last is { Count: > 0 } && ReadProgress(job.Process.Id, job.ReadPath) is < MinHarvestProgress)
        {
            // Catching up after a restart: this list is a prefix of what the previous
            // process had seen. Keep the breaks beyond where it has reached.
            var reach = pass.Count > 0 ? pass[^1].StartTicks : -1;
            result = pass.Concat(last.Where(b => b.StartTicks > reach)).OrderBy(b => b.StartTicks).ToList();
        }

        // A job that finished with the file read its whole length, so its own .edl stands where its
        // analyses' answer stood: kept as theirs, a process started again when the file grows
        // carries on from it instead of answering afresh from its first analyses.
        Remember(key, last, result, periodic: finished && known is { Periodic: true });
        return result;
    }

    private void Remember(string key, IReadOnlyList<CommercialBreak>? last, IReadOnlyList<CommercialBreak> result, bool periodic)
    {
        if (last is null || !last.SequenceEqual(result) || _answers.TryGetValue(key, out var known) && known.Periodic != periodic)
        {
            _answers[key] = new LiveAnswer(result, DateTime.UtcNow, periodic);
            SaveAnswers();
        }
    }

    /// <summary>Comskip's times moved onto the file's clock, as the final scan's are.</summary>
    private async Task<IReadOnlyList<CommercialBreak>> OnFileClockAsync(IReadOnlyList<CommercialBreak> breaks, string mediaPath, CancellationToken cancellationToken)
    {
        if (breaks.Count == 0
            || Plugin.Instance?.Configuration.AlignComskipClock == false
            || _serviceProvider.GetService<IMediaEncoder>()?.ProbePath is not { Length: > 0 } ffprobe)
        {
            return breaks;
        }

        try
        {
            return ComskipClock.Shift(breaks, await ComskipClock.LiveOffsetAsync(ffprobe, mediaPath, cancellationToken).ConfigureAwait(false));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogDebug(ex, "Could not read where the first picture of {Path} is; its live breaks are on Comskip's clock for now", mediaPath);
            return breaks;
        }
    }

    private void LoadAnswers()
    {
        if (_answersFile is null || !File.Exists(_answersFile))
        {
            return;
        }

        var saved = JsonSerializer.Deserialize<Dictionary<string, LiveAnswer>>(File.ReadAllText(_answersFile));
        var cutoff = DateTime.UtcNow - MaxJobAge;
        foreach (var (path, answer) in saved ?? new Dictionary<string, LiveAnswer>())
        {
            if (answer.Breaks is not null && answer.UpdatedUtc >= cutoff && File.Exists(path))
            {
                _answers[path] = answer;
            }
        }
    }

    private void SaveAnswers()
    {
        if (_answersFile is null)
        {
            return;
        }

        lock (_answersSaveGate)
        {
            try
            {
                var tmp = _answersFile + ".tmp";
                File.WriteAllText(tmp, JsonSerializer.Serialize(_answers.ToDictionary(kv => kv.Key, kv => kv.Value)));
                File.Move(tmp, _answersFile, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                _logger.LogWarning(ex, "Could not keep the live breaks in {File}", _answersFile);
            }
        }
    }

    /// <summary>When this job's Comskip has written a periodic pass: its write time; else null. A file older than the job is a leftover.</summary>
    private static DateTime? PeriodicPassWritten(LiveJob job)
    {
        try
        {
            var info = new FileInfo(job.MasterEdlPath);
            return info.Exists && info.LastWriteTimeUtc >= job.StartedUtc ? info.LastWriteTimeUtc : null;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return null;
        }
    }

    /// <summary>
    /// The ini the live process runs with, written beside the job's outputs: the configured one
    /// with the live keys set (<see cref="ComskipIni.LiveKeys"/>): <c>live_tv=1</c> and
    /// <c>output_edl=1</c>, which a live scan cannot do without; <c>live_tv_retries</c> from the
    /// stalled recording timeout; <c>live_tv_follow=1</c>, which makes Comskip wait at the end of
    /// the growing file instead of closing it, reopening it and seeking back, a seek that can
    /// land past frames it never decodes (8% of a rugby broadcast's frames, in 114 gaps); and
    /// <c>live_master_interval</c> when the periodic analysis is wanted. Stock Comskip ignores
    /// the last two. Only the live process gets them; the finished-file scans have their own
    /// copy, so a Comskip that honours live_master_interval does not fork passes nobody reads
    /// during a full scan.
    /// </summary>
    private string LiveIni(string iniPath, string liveIniPath)
    {
        try
        {
            var cfg = Plugin.Instance?.Configuration ?? new Configuration.PluginConfiguration();
            File.WriteAllText(liveIniPath, ComskipIni.With(File.ReadAllText(iniPath), ComskipIni.LiveKeys(cfg)));
            return liveIniPath;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogWarning(ex, "Could not write the live ini beside {Ini}; the live scan runs with the configured ini", iniPath);
            return iniPath;
        }
    }

    /// <summary>
    /// Hold this around a live publish, and around <see cref="TryHarvest"/>, so neither
    /// overlaps the other; re-check <see cref="IsTracking"/> inside it before publishing.
    /// </summary>
    public async Task<IDisposable> LockPublishAsync()
    {
        await _publishGate.WaitAsync().ConfigureAwait(false);
        return new Releaser(_publishGate);
    }

    /// <summary>
    /// How far (0-1) the live Comskip process has read into the recording, from the kernel's
    /// file offset for its open handle (/proc/pid/fdinfo) and the bytes it has read
    /// (/proc/pid/io), whichever is less; null when it can't be told
    /// (not Linux, file not open, no access), in which case the result is used as before.
    /// </summary>
    private double? ReadProgress(int pid, string mediaPath)
    {
        try
        {
            var size = new FileInfo(mediaPath).Length;
            if (size <= 0 || !Directory.Exists($"/proc/{pid}/fd"))
            {
                return null;
            }

            long? position = null;
            foreach (var fd in Directory.GetFiles($"/proc/{pid}/fd"))
            {
                if (!string.Equals(new FileInfo(fd).LinkTarget, mediaPath, StringComparison.Ordinal))
                {
                    continue;
                }

                var posLine = File.ReadLines($"/proc/{pid}/fdinfo/{Path.GetFileName(fd)}")
                    .FirstOrDefault(l => l.StartsWith("pos:", StringComparison.Ordinal));
                if (posLine is not null && long.TryParse(posLine.AsSpan(4).Trim(), out var pos))
                {
                    position = Math.Max(position ?? 0, pos);
                }
            }

            if (position is null)
            {
                return null;
            }

            // Reading with live_tv_follow, the descriptor's position shows the end of the file
            // however far Comskip has got. The bytes the process has read bound it too (they
            // only run ahead of the position otherwise: the probe at the start, re-reads after
            // a reopen), so the smaller of the two is the progress.
            var read = File.ReadLines($"/proc/{pid}/io")
                .FirstOrDefault(l => l.StartsWith("rchar:", StringComparison.Ordinal));
            if (read is not null && long.TryParse(read.AsSpan(6).Trim(), out var bytesRead))
            {
                position = Math.Min(position.Value, bytesRead);
            }

            return Math.Min(1.0, (double)position.Value / size);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            _logger.LogDebug(ex, "Could not read live Comskip progress for {Path}", mediaPath);
            return null;
        }
    }

    /// <summary>
    /// Whether an exited live scan had the whole file: the recording last grew before Comskip
    /// exited (it reads to the end, then waits for more before giving up).
    /// </summary>
    private static bool FinishedWithFile(LiveJob job, string mediaPath)
    {
        try
        {
            var exited = job.Process.ExitTime.ToUniversalTime();
            var file = new FileInfo(mediaPath);
            return file.Exists && file.LastWriteTimeUtc <= exited.AddSeconds(1);
        }
        catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>
    /// Reads a file Comskip may be rewriting at this instant: the read counts only when
    /// the file's size and write time were the same before and after it.
    /// </summary>
    private static bool TryReadStable(string path, out string text)
    {
        text = string.Empty;
        try
        {
            var before = new FileInfo(path);
            if (!before.Exists)
            {
                return false;
            }

            var (length, written) = (before.Length, before.LastWriteTimeUtc);
            text = File.ReadAllText(path);
            var after = new FileInfo(path);
            return after.Exists && after.Length == length && after.LastWriteTimeUtc == written;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    /// <summary>A live scan, for the Queue tab.</summary>
    /// <param name="Progress">How far it has read into the recording so far, 0-1 (null: not known).</param>
    /// <param name="Finished">Done with the whole file; its result is collected when the queue gets to the recording.</param>
    public sealed record LiveScanInfo(string Path, DateTime StartedUtc, double? Progress, bool Finished);

    public IReadOnlyList<LiveScanInfo> Running()
    {
        var result = new List<LiveScanInfo>();
        foreach (var (path, job) in _jobs)
        {
            try
            {
                var exited = job.Process.HasExited;
                result.Add(new LiveScanInfo(path, job.StartedUtc, exited ? null : ReadProgress(job.Process.Id, job.ReadPath), exited));
            }
            catch (InvalidOperationException)
            {
                // harvested or disposed meanwhile
            }
        }

        return result.OrderBy(j => j.StartedUtc).ToList();
    }

    private static bool HasAnyBreak(string edlPath)
    {
        try
        {
            return File.ReadLines(edlPath).Any(l => !string.IsNullOrWhiteSpace(l));
        }
        catch (IOException)
        {
            return true; // unreadable right now: don't second-guess it here
        }
    }

    /// <summary>
    /// Stop tracking the live job for <paramref name="mediaPath"/> (if any) and return the
    /// .edl it already produced. Returns null — caller falls back to a normal full-file
    /// Comskip run — if no live job was tracked for this path, it never produced an .edl,
    /// or (see class remarks) it had already exited on its own, which makes its partial
    /// .edl unreliable rather than a trustworthy stand-in for the whole recording. Hold
    /// <see cref="LockPublishAsync"/> around the call. <paramref name="copy"/> is the scaled
    /// copy made for the live job, still being made, or null: the caller finishes it
    /// (<see cref="ScaledCopy.Following.FinishAsync"/>) once it has released the lock, and the
    /// scan after the recording reads it, and the caller disposes it.
    /// </summary>
    public string? TryHarvest(string mediaPath, out ScaledCopy.Following? copy)
    {
        var key = Normalize(mediaPath);
        _restarts.TryRemove(key, out _);
        copy = TakeCopy(key);
        if (!_jobs.TryRemove(key, out var job))
        {
            return null;
        }

        if (copy is not null)
        {
            // It read the copy, which may lag the recording: the scan after the recording reads
            // the copy instead (Comskip reads a scaled copy in a fraction of the time), once
            // ffmpeg has caught up with the end of the recording.
            TryKill(job.Process);
            job.Process.Dispose();
            _logger.LogInformation("Live Comskip scan for {Path} read a scaled copy; the scan after the recording reads the copy", mediaPath);
            return null;
        }

        // Still running means we're the ones ending it, because the recording actually
        // settled — the intended, trustworthy path. Already exited means it gave up on
        // its own at some earlier, unknown point; do not use its .edl.
        var selfExited = job.Process.HasExited;

        // Exiting on its own is also how a live scan ends normally: when the recording stops
        // growing, Comskip waits live_tv_retries x 4 s at the end of the file and exits, having
        // read all of it (seen 2026-11-01: Tracker's scan exited 90 s after the recording ended,
        // and was thrown away). Only an exit while the file was still growing is a give-up.
        var finishedFile = selfExited && FinishedWithFile(job, job.ReadPath);

        // Alive isn't enough: a live scan can fall behind the recording (seen live: a busy
        // server, two back-to-back recordings plus Intro Skipper, left one still reading the
        // early part of the file when the recording ended; its result said "no commercials",
        // a full scan found 3). Read how far into the file it got before stopping it.
        var progress = selfExited ? null : ReadProgress(job.Process.Id, job.ReadPath);

        TryKill(job.Process);
        job.Process.Dispose();

        if (selfExited && !finishedFile)
        {
            LogSelfExit(mediaPath, job, restarting: false);
            return null;
        }

        if (finishedFile)
        {
            _logger.LogInformation("Live Comskip scan for {Path} read the whole recording and finished on its own", mediaPath);
        }

        if (job.Tracker is not null && !finishedFile)
        {
            // The periodic analysis served the recording while it was in progress; its
            // last pass is not the final word (see class remarks), the full scan is. A job
            // that finished with the whole file ran Comskip's own final pass, which is.
            _logger.LogInformation(
                "Live Comskip scan for {Path} ran the periodic full analysis while recording; running a full scan for the final result",
                mediaPath);
            return null;
        }

        if (progress is < MinHarvestProgress)
        {
            _logger.LogInformation(
                "Live Comskip scan for {Path} had only read {Percent:P0} of the recording; discarding it for a full scan",
                mediaPath, progress);
            return null;
        }

        if (File.Exists(job.EdlPath) && !HasAnyBreak(job.EdlPath))
        {
            // Ad-free channels are normally skipped by the channel lists before a live scan
            // starts, so "none at all" is more likely a scan that missed them: confirm it.
            _logger.LogInformation("Live Comskip scan for {Path} found no breaks; confirming with a full scan", mediaPath);
            return null;
        }

        if (File.Exists(job.EdlPath))
        {
            _logger.LogInformation("Harvested live Comskip result for {Path}", mediaPath);
            return job.EdlPath;
        }

        _logger.LogInformation(
            "Live Comskip scan for {Path} produced no .edl (recording may have been too short); falling back to a full scan",
            mediaPath);
        return null;
    }

    /// <summary>
    /// Drop any tracked job whose process has already exited on its own (see class
    /// remarks; the starter brings it back while the recording is in progress, up to
    /// <see cref="MaxRestarts"/> times), and kill and drop one whose source file is
    /// gone or that's run past a sanity ceiling.
    /// </summary>
    public void PruneStale()
    {
        var cutoff = DateTime.UtcNow - MaxJobAge;
        foreach (var kv in _jobs)
        {
            var path = kv.Key;
            var job = kv.Value;

            bool hasExited;
            try
            {
                hasExited = job.Process.HasExited;
            }
            catch (InvalidOperationException)
            {
                // Lost a race with a concurrent TryHarvest()/Dispose() for this same job
                // (it already removed and disposed the Process); nothing left to prune.
                continue;
            }

            if (hasExited && FinishedWithFile(job, job.ReadPath) && job.StartedUtc >= cutoff)
            {
                continue; // finished with the whole file: kept for TryHarvest (dropped if the file grows again)
            }

            if (hasExited)
            {
                if (_jobs.TryRemove(path, out _))
                {
                    var restarts = _restarts.AddOrUpdate(path, new Restarts(1, DateTime.UtcNow), (_, r) => new Restarts(r.Count + 1, DateTime.UtcNow)).Count;
                    LogSelfExit(path, job, restarting: restarts <= MaxRestarts);
                    job.Process.Dispose();
                }

                continue;
            }

            var stale = !File.Exists(path) || job.StartedUtc < cutoff;
            if (!stale)
            {
                continue;
            }

            if (_jobs.TryRemove(path, out _))
            {
                _restarts.TryRemove(path, out _);
                _logger.LogWarning("Abandoning stale live Comskip scan for {Path}", path);
                TryKill(job.Process);
                job.Process.Dispose();
                DropCopy(path);
            }
        }

        // What is remembered for recordings no job tracks any more: dropped once the
        // recording is gone, or MaxJobAge after it last changed (the final result normally
        // drops it long before, through ForgetLiveBreaks).
        foreach (var (path, answer) in _answers)
        {
            if (!_jobs.ContainsKey(path) && (answer.UpdatedUtc < cutoff || !File.Exists(path)))
            {
                ForgetLiveBreaks(path);
            }
        }

        foreach (var (path, restarts) in _restarts)
        {
            if (!_jobs.ContainsKey(path) && (restarts.LastUtc < cutoff || !File.Exists(path)))
            {
                _restarts.TryRemove(path, out _);
            }
        }
    }

    private void LogSelfExit(string mediaPath, LiveJob job, bool restarting)
    {
        int? exitCode = null;
        try
        {
            exitCode = job.Process.ExitCode;
        }
        catch (InvalidOperationException)
        {
        }

        _logger.LogWarning(
            "Live Comskip scan for {Path} exited on its own (exit code {ExitCode}) before the recording "
            + "finished, well short of a full pass — likely the recording stalled for longer than the stalled "
            + "recording timeout (Settings). Its partial result is discarded; {Next} The full scan once "
            + "the recording settles is the final word either way; consider raising that timeout if this recurs.\n"
            + "--- Comskip output (tail) ---\n{Output}",
            mediaPath,
            exitCode,
            restarting
                ? "it is started again while the recording is still in progress."
                : $"it has been restarted {MaxRestarts} times already, so live detection stops for this recording.",
            Tail(job.Log.ToString(), 20));
    }

    private static string Tail(string text, int lines)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return "(no output captured)";
        }

        var all = text.Replace("\r\n", "\n", StringComparison.Ordinal).TrimEnd('\n').Split('\n');
        var start = Math.Max(0, all.Length - lines);
        return string.Join('\n', all[start..]);
    }

    private static string Normalize(string path) => path.Trim();

    private void TryKill(Process p)
    {
        try
        {
            if (!p.HasExited)
            {
                p.Kill(entireProcessTree: true);
                p.WaitForExit(5000);
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not kill live Comskip process");
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;

        foreach (var job in _jobs.Values.ToList())
        {
            TryKill(job.Process);
            job.Process.Dispose();
        }

        _jobs.Clear();
        _restarts.Clear();
        lock (_copyGate)
        {
            _copyStarts.Clear();
            _stopping.Cancel();
            foreach (var path in _copies.Keys.ToList())
            {
                DropCopy(path);
            }
        }
    }

    /// <summary>
    /// The scaled copy a live job for <paramref name="mediaPath"/> reads, when one is asked for:
    /// the one already being made (a job started again keeps reading it), or null to read the
    /// recording. False while the copy is being started in the background: called again, this
    /// answers once ffmpeg has written the copy's start.
    /// </summary>
    private bool CopyFor(string key, string mediaPath, string workDir, out ScaledCopy.Following? copy)
    {
        copy = null;
        var cfg = Plugin.Instance?.Configuration;
        var copies = _serviceProvider.GetService<ScaledCopy>();
        if (cfg is null || copies is null || ScaledCopy.Height(cfg) == 0)
        {
            return true;
        }

        lock (_copyGate)
        {
            if (_disposed || _copyStarts.ContainsKey(key))
            {
                return false;
            }

            if (_copies.TryGetValue(key, out var known))
            {
                if (known is not { HasExited: true })
                {
                    copy = known;
                    return true;
                }

                _logger.LogInformation("The scaled copy of {Path} stopped; starting it again. {Tail}", mediaPath, known.Tail);
                DropCopy(key);
            }

            var mine = new object();
            _copyStarts[key] = mine;
            var stopping = _stopping.Token;
            _ = Task.Run(() => StartCopyAsync(key, mine, mediaPath, workDir, cfg, copies, stopping), CancellationToken.None);
            return false;
        }
    }

    /// <summary>
    /// Starts the copy for <see cref="CopyFor"/> and keeps it for the live job, or null when the
    /// recording is to be read as it is; dropped when the recording was harvested meanwhile.
    /// </summary>
    private async Task StartCopyAsync(string key, object mine, string mediaPath, string workDir, PluginConfiguration cfg, ScaledCopy copies, CancellationToken stopping)
    {
        ScaledCopy.Following? started = null;
        try
        {
            var stall = TimeSpan.FromMinutes(Math.Max(1, cfg.StalledRecordingTimeoutMinutes));
            started = await copies.StartFollowingAsync(mediaPath, workDir, cfg, stall, stopping).ConfigureAwait(false);

            // Comskip probes what is there when it opens the file.
            var deadline = DateTime.UtcNow + CopyStartLimit;
            while (started is { HasExited: false } && DateTime.UtcNow < deadline && SafeLength(started.Path) < MinCopyBytes)
            {
                await Task.Delay(500, stopping).ConfigureAwait(false);
            }

            if (started is not null && (started.HasExited || SafeLength(started.Path) < MinCopyBytes))
            {
                _logger.LogWarning("The scaled copy of {Path} did not start; the live scan reads the recording. {Tail}", mediaPath, started.Tail);
                Drop(started);
                started = null;
            }
        }
        catch (Exception ex)
        {
            if (ex is not OperationCanceledException)
            {
                _logger.LogWarning(ex, "Could not start the scaled copy of {Path}; the live scan reads the recording", mediaPath);
            }

            if (started is not null)
            {
                Drop(started);
                started = null;
            }
        }

        lock (_copyGate)
        {
            if (_copyStarts.TryGetValue(key, out var current) && ReferenceEquals(current, mine))
            {
                _copyStarts.Remove(key);
                _copies[key] = started;
                return;
            }
        }

        if (started is not null)
        {
            Drop(started); // harvested or disposed meanwhile
        }
    }

    /// <summary>Takes the copy made for <paramref name="key"/> out of this coordinator's hands; one still starting is dropped once it has.</summary>
    private ScaledCopy.Following? TakeCopy(string key)
    {
        lock (_copyGate)
        {
            _copyStarts.Remove(key);
            return _copies.TryRemove(key, out var copy) ? copy : null;
        }
    }

    private void DropCopy(string key)
    {
        if (_copies.TryRemove(key, out var copy) && copy is not null)
        {
            Drop(copy);
        }
    }

    private static void Drop(ScaledCopy.Following copy)
    {
        copy.Dispose();
        ScaledCopy.Delete(copy.Path);
    }

    private static long SafeLength(string path)
    {
        try
        {
            return new FileInfo(path).Length;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return 0;
        }
    }

    private sealed class Releaser : IDisposable
    {
        private readonly SemaphoreSlim _gate;

        public Releaser(SemaphoreSlim gate) => _gate = gate;

        public void Dispose() => _gate.Release();
    }

    /// <param name="ReadPath">The file Comskip reads: the recording, or its scaled copy (<see cref="ScaledCopy"/>).</param>
    private sealed record LiveJob(Process Process, string EdlPath, string MasterEdlPath, DateTime StartedUtc, OutputTail Log, string ReadPath)
    {
        /// <summary>Held while the tracker is fed.</summary>
        public object Gate { get; } = new();

        /// <summary>The periodic passes seen so far, once this job's Comskip has written one.</summary>
        public LiveBreakTracker? Tracker { get; set; }

        /// <summary>Write time of the last pass fed to the tracker.</summary>
        public DateTime LastPassUtc { get; set; }

        /// <summary>The tracker started from the previous process's answer, and this process has not caught up yet.</summary>
        public bool CatchingUpFromSeed { get; set; }
    }

    /// <summary>
    /// The last answer for a recording, on Comskip's clock, and when it changed;
    /// <paramref name="Periodic"/> when it came from the periodic analysis, so a tracker
    /// started again after a restart can carry on from it.
    /// </summary>
    private sealed record LiveAnswer(IReadOnlyList<CommercialBreak> Breaks, DateTime UpdatedUtc, bool Periodic = false);

    /// <summary>How often a recording's live job has been started again, and when last.</summary>
    private readonly record struct Restarts(int Count, DateTime LastUtc);
}
