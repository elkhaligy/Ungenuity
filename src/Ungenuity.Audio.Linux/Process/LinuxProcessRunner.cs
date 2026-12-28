using System.Diagnostics;
using System.Runtime.InteropServices;

namespace Ungenuity.Audio.Linux.Process;

public sealed class LinuxProcessRunner : ILinuxProcessRunner
{
    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan DefaultGracefulShutdownTimeout = TimeSpan.FromMilliseconds(500);

    private static readonly string[] FallbackSearchDirectories = ["/usr/bin", "/usr/local/bin", "/bin"];

    private readonly TimeSpan _defaultTimeout;
    private readonly string? _pathEnvironmentVariable;
    private readonly Func<string, bool> _fileExists;
    private readonly bool _useDefaultFileSystem;

    public LinuxProcessRunner(
        TimeSpan? defaultTimeout = null,
        string? pathEnvironmentVariable = null,
        Func<string, bool>? fileExists = null)
    {
        TimeSpan resolvedTimeout = defaultTimeout ?? DefaultTimeout;
        if (resolvedTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(defaultTimeout), "Timeout must be positive.");
        }

        _defaultTimeout = resolvedTimeout;
        _pathEnvironmentVariable = pathEnvironmentVariable;
        _useDefaultFileSystem = fileExists is null;
        _fileExists = fileExists ?? File.Exists;
    }

    public async Task<LinuxProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);
        cancellationToken.ThrowIfCancellationRequested();

        TimeSpan effectiveTimeout = timeout ?? _defaultTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), "Timeout must be positive.");
        }

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        using var process = new System.Diagnostics.Process { StartInfo = startInfo };
        if (!process.Start())
        {
            throw new InvalidOperationException($"Failed to start process '{fileName}'.");
        }

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(effectiveTimeout);
        CancellationToken linkedToken = timeoutCts.Token;

        Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync(linkedToken);
        Task<string> stderrTask = process.StandardError.ReadToEndAsync(linkedToken);

        try
        {
            await process.WaitForExitAsync(linkedToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            TryKillAndReap(process);
            throw new TimeoutException($"Process '{fileName}' timed out after {effectiveTimeout.TotalSeconds:0.#} seconds.");
        }
        catch (OperationCanceledException)
        {
            TryKillAndReap(process);
            throw;
        }

        string[] output = await Task.WhenAll(stdoutTask, stderrTask).ConfigureAwait(false);
        return new LinuxProcessResult(process.ExitCode, output[0], output[1]);
    }

    public IManagedLinuxProcess StartManaged(
        string fileName,
        IReadOnlyList<string> arguments,
        bool redirectStandardOutput = false,
        bool redirectStandardError = false,
        bool redirectStandardInput = false,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(fileName);
        ArgumentNullException.ThrowIfNull(arguments);

        var startInfo = new ProcessStartInfo
        {
            FileName = fileName,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = redirectStandardInput,
            RedirectStandardOutput = redirectStandardOutput,
            RedirectStandardError = true,
        };

        foreach (string arg in arguments)
        {
            startInfo.ArgumentList.Add(arg);
        }

        if (environmentVariables is not null)
        {
            foreach (KeyValuePair<string, string> entry in environmentVariables)
            {
                if (!string.IsNullOrWhiteSpace(entry.Key) && entry.Value is not null)
                {
                    startInfo.Environment[entry.Key] = entry.Value;
                }
            }
        }

        var process = new System.Diagnostics.Process { StartInfo = startInfo };
        if (!redirectStandardError)
        {
            process.ErrorDataReceived += static (_, _) => { };
        }

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException($"Failed to start managed process '{fileName}'.");
        }

        if (!redirectStandardError)
        {
            process.BeginErrorReadLine();
        }

        return new ManagedLinuxProcess(process, redirectStandardOutput, redirectStandardInput);
    }

    public string? FindExecutable(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return null;
        }

        string trimmed = executableName.Trim();
        if (Path.IsPathRooted(trimmed))
        {
            return IsExecutableFile(trimmed) ? trimmed : null;
        }

        string? pathEnv = _pathEnvironmentVariable ?? Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(pathEnv))
        {
            foreach (string rawSegment in pathEnv.Split(
                Path.PathSeparator,
                StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
            {
                string segment = rawSegment.Trim('"');
                if (string.IsNullOrWhiteSpace(segment))
                {
                    continue;
                }

                string candidate = Path.Combine(segment, trimmed);
                if (IsExecutableFile(candidate))
                {
                    return candidate;
                }
            }
        }

        if (_pathEnvironmentVariable is null)
        {
            foreach (string fallbackDir in FallbackSearchDirectories)
            {
                string candidate = Path.Combine(fallbackDir, trimmed);
                if (IsExecutableFile(candidate))
                {
                    return candidate;
                }
            }
        }

        return null;
    }

    private bool IsExecutableFile(string candidatePath)
    {
        if (!_fileExists(candidatePath))
        {
            return false;
        }

        if (!_useDefaultFileSystem || OperatingSystem.IsWindows())
        {
            return true;
        }

        try
        {
            UnixFileMode mode = File.GetUnixFileMode(candidatePath);
            return (mode & (UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute)) != 0;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    private static void TryKillAndReap(System.Diagnostics.Process process)
    {
        try
        {
            if (!process.HasExited)
            {
                process.Kill(entireProcessTree: true);
                process.WaitForExit(500);
            }
        }
        catch
        {
            // Ignore race if process exited concurrently.
        }
    }

    private sealed class ManagedLinuxProcess : IManagedLinuxProcess
    {
        private const int SigTerm = 15;

        private readonly Lock _gate = new();
        private readonly System.Diagnostics.Process _process;
        private readonly bool _hasRedirectedStdout;
        private readonly bool _hasRedirectedStdin;
        private bool _killedImmediately;
        private bool _disposed;

        public ManagedLinuxProcess(
            System.Diagnostics.Process process,
            bool hasRedirectedStdout,
            bool hasRedirectedStdin)
        {
            _process = process;
            _hasRedirectedStdout = hasRedirectedStdout;
            _hasRedirectedStdin = hasRedirectedStdin;
        }

        public int? ProcessId
        {
            get
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return null;
                    }

                    try
                    {
                        return _process.Id;
                    }
                    catch (InvalidOperationException)
                    {
                        return null;
                    }
                }
            }
        }

        public bool HasExited
        {
            get
            {
                lock (_gate)
                {
                    if (_disposed)
                    {
                        return true;
                    }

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
        }

        public Stream? StandardInputStream =>
            _hasRedirectedStdin && !_disposed ? _process.StandardInput.BaseStream : null;

        public Stream? StandardOutputStream =>
            _hasRedirectedStdout && !_disposed ? _process.StandardOutput.BaseStream : null;

        public StreamReader? StandardOutputReader =>
            _hasRedirectedStdout && !_disposed ? _process.StandardOutput : null;

        public Task WaitForExitAsync(CancellationToken cancellationToken = default)
        {
            System.Diagnostics.Process process;
            lock (_gate)
            {
                if (_disposed)
                {
                    return Task.CompletedTask;
                }

                process = _process;
            }

            try
            {
                return process.WaitForExitAsync(cancellationToken);
            }
            catch (ObjectDisposedException)
            {
                return Task.CompletedTask;
            }
            catch (InvalidOperationException)
            {
                return Task.CompletedTask;
            }
        }

        public void Terminate(TimeSpan? gracefulTimeout = null)
        {
            TimeSpan grace = gracefulTimeout ?? DefaultGracefulShutdownTimeout;
            if (grace < TimeSpan.Zero)
            {
                grace = TimeSpan.Zero;
            }

            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                TerminateCoreLocked(grace);
            }
        }

        public void Dispose()
        {
            lock (_gate)
            {
                if (_disposed)
                {
                    return;
                }

                try
                {
                    if (!_killedImmediately)
                    {
                        TerminateCoreLocked(DefaultGracefulShutdownTimeout);
                    }
                }
                finally
                {
                    _disposed = true;
                    _process.Dispose();
                }
            }
        }

        private void TerminateCoreLocked(TimeSpan grace)
        {
            try
            {
                if (!_process.HasExited)
                {
                    if (grace <= TimeSpan.Zero)
                    {
                        _killedImmediately = true;
                        _process.Kill(entireProcessTree: true);
                        _ = _process.WaitForExit(0);
                        return;
                    }

                    if (OperatingSystem.IsLinux() || OperatingSystem.IsFreeBSD() || OperatingSystem.IsMacOS())
                    {
                        try
                        {
                            _ = NativeKill(_process.Id, SigTerm);
                        }
                        catch
                        {
                            // Fall through to forced kill if SIGTERM fails.
                        }

                        _ = _process.WaitForExit((int)Math.Min(grace.TotalMilliseconds, int.MaxValue));
                    }

                    if (!_process.HasExited)
                    {
                        _process.Kill(entireProcessTree: true);
                        _ = _process.WaitForExit(1000);
                    }
                }
                else
                {
                    _ = _process.WaitForExit(0);
                }
            }
            catch
            {
                // Best-effort cleanup during dispose.
            }
        }

        [DllImport("libc", EntryPoint = "kill", SetLastError = true)]
        private static extern int NativeKill(int pid, int sig);
    }
}
