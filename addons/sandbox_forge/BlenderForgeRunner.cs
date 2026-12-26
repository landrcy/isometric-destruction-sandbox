#if TOOLS
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Threading.Tasks;
using DestructionSandbox.Data;
using Godot;

namespace DestructionSandbox.Editor;

/// <summary>
/// Non-blocking System.Diagnostics.Process wrapper that invokes headless Blender
/// to rebuild single or all architectural Voronoi fracture pieces, streams output
/// safely onto Godot's main thread, and triggers EditorFileSystem.Scan() on completion.
/// </summary>
internal sealed class BlenderForgeRunner : IDisposable
{
    public const string ForgeScriptRelPath = "tools/blender_fracture_forge.py";

    private readonly object _gate = new();
    private Process? _activeProcess;
    private volatile bool _disposed;
    private volatile bool _cancelRequested;

    public bool IsRunning
    {
        get
        {
            lock (_gate)
            {
                return _activeProcess != null;
            }
        }
    }

    /// <summary>
    /// Invoked on the Godot main thread for each streamed line: (line, isError).
    /// </summary>
    public event Action<string, bool>? LogLineReceived;

    /// <summary>
    /// Invoked on the Godot main thread when a build starts or stops.
    /// </summary>
    public event Action<bool>? RunningStateChanged;

    /// <summary>
    /// Invoked on the Godot main thread when a build exits: (succeeded, exitCode, elapsedSec, wasCanceled).
    /// </summary>
    public event Action<bool, int, double, bool>? BuildCompleted;

    public bool StartRebuildPiece(string blenderExecutable, string projectRoot, PieceSpec piece)
    {
        var scriptAbsPath = Path.Combine(projectRoot, ForgeScriptRelPath);
        var args = new List<string>
        {
            "--background",
            "--python",
            scriptAbsPath,
            "--",
            "--piece",
            piece.Id,
            "--chunks",
            Math.Clamp(piece.FractureChunkCount, 2, 64).ToString(CultureInfo.InvariantCulture),
            "--bevel",
            Math.Clamp(piece.BevelWidth, 0.0f, 0.5f).ToString("0.####", CultureInfo.InvariantCulture)
        };

        return StartBlenderJob(blenderExecutable, projectRoot, scriptAbsPath, args, $"piece '{piece.Id}'");
    }

    public bool StartRebuildAll(string blenderExecutable, string projectRoot)
    {
        var scriptAbsPath = Path.Combine(projectRoot, ForgeScriptRelPath);
        var args = new List<string>
        {
            "--background",
            "--python",
            scriptAbsPath
        };

        return StartBlenderJob(blenderExecutable, projectRoot, scriptAbsPath, args, "all pieces");
    }

    public void Cancel()
    {
        Process? proc;
        lock (_gate)
        {
            proc = _activeProcess;
            if (proc == null)
            {
                return;
            }
            _cancelRequested = true;
        }

        DispatchLog("[SandboxForge] Canceling active Blender rebuild...", isError: true);
        try
        {
            if (!proc.HasExited)
            {
                proc.Kill(entireProcessTree: true);
            }
        }
        catch (Exception ex)
        {
            DispatchLog($"[SandboxForge] Failed to terminate Blender cleanly: {ex.Message}", isError: true);
        }
    }

    public void Dispose()
    {
        _disposed = true;
        Process? proc;
        lock (_gate)
        {
            proc = _activeProcess;
            _activeProcess = null;
            _cancelRequested = true;
        }

        if (proc != null)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort cleanup during plugin shutdown.
            }
            finally
            {
                proc.Dispose();
            }
        }
    }

    private bool StartBlenderJob(
        string blenderExecutable,
        string projectRoot,
        string scriptAbsPath,
        IReadOnlyList<string> arguments,
        string jobDescription)
    {
        if (_disposed)
        {
            return false;
        }

        var exe = string.IsNullOrWhiteSpace(blenderExecutable) ? "blender" : blenderExecutable.Trim();
        if (!File.Exists(scriptAbsPath))
        {
            DispatchLog($"[ERROR] Blender forge script not found at: {scriptAbsPath}", isError: true);
            return false;
        }

        lock (_gate)
        {
            if (_activeProcess != null)
            {
                DispatchLog("[WARN] A Blender rebuild is already running. Wait or click Cancel first.", isError: true);
                return false;
            }
            _cancelRequested = false;
        }

        var psi = new ProcessStartInfo
        {
            FileName = exe,
            WorkingDirectory = projectRoot,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true
        };
        psi.Environment["PYTHONUNBUFFERED"] = "1";
        psi.Environment["PWD"] = projectRoot;

        foreach (var arg in arguments)
        {
            psi.ArgumentList.Add(arg);
        }

        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        process.OutputDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                DispatchLog(e.Data, isError: false);
            }
        };

        process.ErrorDataReceived += (_, e) =>
        {
            if (!string.IsNullOrEmpty(e.Data))
            {
                DispatchLog(e.Data, isError: true);
            }
        };

        var cmdPreview = $"{exe} {string.Join(' ', arguments)}";
        DispatchLog($"[SandboxForge] Starting Blender ({jobDescription}):", isError: false);
        DispatchLog($"> {cmdPreview}", isError: false);

        var stopwatch = Stopwatch.StartNew();
        try
        {
            if (!process.Start())
            {
                process.Dispose();
                DispatchLog("[ERROR] Process.Start returned false for Blender.", isError: true);
                return false;
            }
        }
        catch (Exception ex)
        {
            process.Dispose();
            DispatchLog($"[ERROR] Failed to launch '{exe}': {ex.Message}", isError: true);
            DispatchLog("Check that Blender is installed on PATH or update the Blender Binary field.", isError: true);
            return false;
        }

        lock (_gate)
        {
            _activeProcess = process;
        }

        DispatchRunningState(true);
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        _ = Task.Run(() => MonitorProcessExit(process, stopwatch, jobDescription));
        return true;
    }

    private void MonitorProcessExit(Process process, Stopwatch stopwatch, string jobDescription)
    {
        int exitCode = -1;
        bool canceled;
        try
        {
            process.WaitForExit();
            exitCode = process.ExitCode;
        }
        catch (Exception ex)
        {
            DispatchLog($"[ERROR] Process monitor error: {ex.Message}", isError: true);
        }
        finally
        {
            stopwatch.Stop();
            lock (_gate)
            {
                canceled = _cancelRequested;
                if (ReferenceEquals(_activeProcess, process))
                {
                    _activeProcess = null;
                }
            }
            process.Dispose();
        }

        if (_disposed)
        {
            return;
        }

        bool succeeded = !canceled && exitCode == 0;
        double elapsedSec = stopwatch.Elapsed.TotalSeconds;

        Callable.From(() =>
        {
            if (_disposed)
            {
                return;
            }

            if (canceled)
            {
                LogLineReceived?.Invoke($"[CANCELED] Blender rebuild ({jobDescription}) stopped after {elapsedSec:F2}s.", true);
            }
            else if (succeeded)
            {
                LogLineReceived?.Invoke($"[OK] Blender rebuild ({jobDescription}) finished in {elapsedSec:F2}s. Scanning EditorFileSystem...", false);
                SandboxForgeStore.TriggerEditorFilesystemScan();
            }
            else
            {
                LogLineReceived?.Invoke($"[ERROR] Blender rebuild ({jobDescription}) exited with code {exitCode} after {elapsedSec:F2}s.", true);
            }

            RunningStateChanged?.Invoke(false);
            BuildCompleted?.Invoke(succeeded, exitCode, elapsedSec, canceled);
        }).CallDeferred();
    }

    private void DispatchLog(string line, bool isError)
    {
        if (_disposed)
        {
            return;
        }

        Callable.From(() =>
        {
            if (!_disposed)
            {
                LogLineReceived?.Invoke(line, isError);
            }
        }).CallDeferred();
    }

    private void DispatchRunningState(bool running)
    {
        if (_disposed)
        {
            return;
        }

        Callable.From(() =>
        {
            if (!_disposed)
            {
                RunningStateChanged?.Invoke(running);
            }
        }).CallDeferred();
    }
}
#endif
