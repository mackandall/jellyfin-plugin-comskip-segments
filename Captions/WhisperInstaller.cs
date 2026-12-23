using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using Jellyfin.Plugin.ComskipSegments.Comskip;
using Jellyfin.Plugin.ComskipSegments.Configuration;
using MediaBrowser.Common.Configuration;
using Microsoft.Extensions.Logging;

namespace Jellyfin.Plugin.ComskipSegments.Captions;

/// <summary>
/// "Install Whisper" on the settings page: makes a Python virtual environment in Jellyfin's
/// data folder (&lt;data&gt;/whisper), installs faster-whisper into it, writes the caption
/// script and downloads the chosen model, then fills in the Python path. Runs in the
/// background (a few minutes: the model alone is 1.6 GB); the page polls <see cref="Status"/>.
/// Needs python3 with venv (Debian/Ubuntu: the python3-venv package).
/// </summary>
public sealed class WhisperInstaller
{
    public const string FasterWhisperVersion = "1.2.1";
    private const string ScriptResource = "Jellyfin.Plugin.ComskipSegments.Captions.caption_srt.py";

    private readonly ILogger<WhisperInstaller> _logger;
    private readonly IApplicationPaths _paths;
    private readonly object _lock = new();
    private string _step = string.Empty;
    private bool _running;
    private bool? _ok;

    public WhisperInstaller(ILogger<WhisperInstaller> logger, IApplicationPaths paths)
    {
        _logger = logger;
        _paths = paths;
    }

    public sealed record InstallStatus(bool Installed, string? PythonPath, bool Running, bool? Ok, string Step, string Folder);

    public string Folder => Path.Combine(_paths.DataPath, "whisper");

    /// <summary>Where the models are kept (HF_HOME for the script).</summary>
    public string ModelFolder => Path.Combine(Folder, "models");

    /// <summary>The caption script, rewritten from the plugin on each start so it matches this version.</summary>
    public string ScriptPath => Path.Combine(Folder, "caption_srt.py");

    public static bool IsInstalled(PluginConfiguration cfg) =>
        !string.IsNullOrWhiteSpace(cfg.AiCaptionPythonPath) && File.Exists(cfg.AiCaptionPythonPath);

    public InstallStatus Status(PluginConfiguration cfg)
    {
        lock (_lock)
        {
            return new InstallStatus(IsInstalled(cfg), cfg.AiCaptionPythonPath, _running, _ok, _step, Folder);
        }
    }

    /// <summary>Starts the install in the background; false when one is already running.</summary>
    public bool Start(PluginConfiguration cfg)
    {
        lock (_lock)
        {
            if (_running)
            {
                return false;
            }

            _running = true;
            _ok = null;
            _step = "Starting";
        }

        _ = Task.Run(() => InstallAsync(cfg));
        return true;
    }

    /// <summary>Writes the caption script out of the plugin (it may have changed with an update).</summary>
    public void WriteScript()
    {
        Directory.CreateDirectory(Folder);
        using var res = Assembly.GetExecutingAssembly().GetManifestResourceStream(ScriptResource)
            ?? throw new InvalidOperationException("caption_srt.py resource missing");
        var tmp = ScriptPath + ".tmp";
        using (var file = File.Create(tmp))
        {
            res.CopyTo(file);
        }

        File.Move(tmp, ScriptPath, overwrite: true);
    }

    /// <summary>Environment for running the script: models in our folder, no telemetry.</summary>
    public void SetEnvironment(ProcessStartInfo psi)
    {
        psi.Environment["HF_HOME"] = ModelFolder;
        psi.Environment["HF_HUB_DISABLE_TELEMETRY"] = "1";
        psi.Environment["PYTHONUNBUFFERED"] = "1";
    }

    private async Task InstallAsync(PluginConfiguration cfg)
    {
        var ok = false;
        try
        {
            var venv = Path.Combine(Folder, "venv");
            var python = Path.Combine(venv, "bin", "python");
            Directory.CreateDirectory(ModelFolder);
            _logger.LogInformation("Installing Whisper (faster-whisper {Version}) into {Folder}", FasterWhisperVersion, Folder);

            if (!File.Exists(python))
            {
                Step("Making a Python environment");
                var (code, tail) = await RunAsync("python3", new[] { "-m", "venv", venv }, TimeSpan.FromMinutes(5)).ConfigureAwait(false);
                if (code != 0 || !File.Exists(python))
                {
                    Step("Couldn't make a Python environment. The server needs python3 with venv (on Debian/Ubuntu: sudo apt install python3-venv). " + Last(tail));
                    return;
                }
            }

            Step("Installing faster-whisper (a few hundred MB)");
            var pip = await RunAsync(python, new[] { "-m", "pip", "install", "--disable-pip-version-check", "--no-input", "faster-whisper==" + FasterWhisperVersion }, TimeSpan.FromMinutes(20)).ConfigureAwait(false);
            if (pip.Code != 0)
            {
                Step("Installing faster-whisper failed: " + Last(pip.Tail));
                return;
            }

            WriteScript();
            Step($"Downloading the {cfg.AiCaptionModel} model (about 1.6 GB for large-v3-turbo)");
            var dl = await RunAsync(python, new[] { ScriptPath, "--download", cfg.AiCaptionModel }, TimeSpan.FromMinutes(60)).ConfigureAwait(false);
            if (dl.Code != 0)
            {
                Step("Downloading the model failed: " + Last(dl.Tail));
                return;
            }

            cfg.AiCaptionPythonPath = python;
            Plugin.Instance?.SaveConfiguration();
            Step($"Installed faster-whisper {FasterWhisperVersion} and the {cfg.AiCaptionModel} model. The Python path is filled in and saved.");
            _logger.LogInformation("Whisper installed: {Python}", python);
            ok = true;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Installing Whisper failed");
            Step("Installing Whisper failed: " + ex.Message);
        }
        finally
        {
            lock (_lock)
            {
                _running = false;
                _ok = ok;
            }
        }
    }

    private void Step(string text)
    {
        lock (_lock)
        {
            _step = text;
        }

        _logger.LogInformation("Install Whisper: {Step}", text);
    }

    private static string Last(string tail)
    {
        var lines = tail.Trim().Split('\n');
        return lines.Length == 0 ? string.Empty : lines[^1].Trim();
    }

    private async Task<(int Code, string Tail)> RunAsync(string file, IEnumerable<string> args, TimeSpan timeout)
    {
        var psi = new ProcessStartInfo(file) { RedirectStandardOutput = true, RedirectStandardError = true, UseShellExecute = false };
        foreach (var a in args)
        {
            psi.ArgumentList.Add(a);
        }

        SetEnvironment(psi);
        var tail = new OutputTail();
        using var p = new Process { StartInfo = psi };
        p.OutputDataReceived += (_, e) => tail.Add(e.Data);
        p.ErrorDataReceived += (_, e) => tail.Add(e.Data);
        try
        {
            p.Start();
        }
        catch (Exception ex)
        {
            return (-1, ex.Message);
        }

        p.BeginOutputReadLine();
        p.BeginErrorReadLine();
        using var cts = new CancellationTokenSource(timeout);
        try
        {
            await p.WaitForExitAsync(cts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                p.Kill(entireProcessTree: true);
            }
            catch (InvalidOperationException)
            {
            }

            return (-1, "timed out");
        }

        var text = tail.ToString();
        if (p.ExitCode != 0)
        {
            _logger.LogWarning("{File} exited {Code}: {Tail}", file, p.ExitCode, text);
        }

        return (p.ExitCode, text);
    }
}
