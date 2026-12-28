using Ungenuity.Audio.Linux.Process;

namespace Ungenuity.Tests.LinuxAudio;

internal sealed class FakeManagedLinuxProcess : IManagedLinuxProcess
{
    private readonly MemoryStream? _stdinStream;
    private readonly MemoryStream? _stdoutStream;
    private readonly StreamReader? _stdoutReader;
    private readonly TaskCompletionSource _exitTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public FakeManagedLinuxProcess(
        string fileName,
        IReadOnlyList<string> arguments,
        Stream? customStdoutStream = null,
        bool redirectStandardInput = false)
    {
        FileName = fileName;
        Arguments = [.. arguments];

        if (redirectStandardInput)
        {
            _stdinStream = new MemoryStream();
            StandardInputStream = _stdinStream;
        }

        if (customStdoutStream is not null)
        {
            StandardOutputStream = customStdoutStream;
            StandardOutputReader = new StreamReader(customStdoutStream, leaveOpen: true);
        }
        else
        {
            _stdoutStream = new MemoryStream();
            _stdoutReader = new StreamReader(_stdoutStream, leaveOpen: true);
            StandardOutputStream = _stdoutStream;
            StandardOutputReader = _stdoutReader;
        }
    }

    public string FileName { get; }

    public IReadOnlyList<string> Arguments { get; }

    public IReadOnlyDictionary<string, string>? EnvironmentVariables { get; set; }

    public int? ProcessId { get; set; } = 12345;

    public bool HasExited { get; set; }

    public int TerminateCallCount { get; private set; }

    public int DisposeCallCount { get; private set; }

    public Action<FakeManagedLinuxProcess>? OnTerminate { get; set; }

    public Stream? StandardInputStream { get; }

    public byte[] WrittenStandardInputBytes => _stdinStream?.ToArray() ?? [];

    public Stream? StandardOutputStream { get; }

    public StreamReader? StandardOutputReader { get; }

    public Task WaitForExitAsync(CancellationToken cancellationToken = default) =>
        HasExited ? Task.CompletedTask : _exitTcs.Task.WaitAsync(cancellationToken);

    public void Terminate(TimeSpan? gracefulTimeout = null)
    {
        TerminateCallCount++;
        OnTerminate?.Invoke(this);
        HasExited = true;
        _exitTcs.TrySetResult();
    }

    public void Dispose()
    {
        DisposeCallCount++;
        if (!HasExited)
        {
            Terminate();
        }

        _stdinStream?.Dispose();
        _stdoutReader?.Dispose();
        _stdoutStream?.Dispose();
    }
}

internal sealed record RecordedCommand(string FileName, IReadOnlyList<string> Arguments);

internal sealed class FakeLinuxProcessRunner : ILinuxProcessRunner
{
    public List<RecordedCommand> ExecutedCommands { get; } = [];

    public List<FakeManagedLinuxProcess> StartedProcesses { get; } = [];

    public Func<string, IReadOnlyList<string>, LinuxProcessResult>? CommandHandler { get; set; }

    public Func<string, IReadOnlyList<string>, Task<LinuxProcessResult>>? AsyncCommandHandler { get; set; }

    public Func<string, IReadOnlyList<string>, FakeManagedLinuxProcess>? ManagedProcessFactory { get; set; }

    public Func<string, string?>? ExecutableResolver { get; set; }

    public async Task<LinuxProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        lock (ExecutedCommands)
        {
            ExecutedCommands.Add(new RecordedCommand(fileName, [.. arguments]));
        }

        if (AsyncCommandHandler is not null)
        {
            return await AsyncCommandHandler(fileName, arguments).WaitAsync(cancellationToken).ConfigureAwait(false);
        }

        if (CommandHandler is null)
        {
            return new LinuxProcessResult(0, string.Empty, string.Empty);
        }

        return CommandHandler(fileName, arguments);
    }

    public IManagedLinuxProcess StartManaged(
        string fileName,
        IReadOnlyList<string> arguments,
        bool redirectStandardOutput = false,
        bool redirectStandardError = false,
        bool redirectStandardInput = false,
        IReadOnlyDictionary<string, string>? environmentVariables = null)
    {
        FakeManagedLinuxProcess process = ManagedProcessFactory is not null
            ? ManagedProcessFactory(fileName, arguments)
            : new FakeManagedLinuxProcess(fileName, arguments, redirectStandardInput: redirectStandardInput);

        if (environmentVariables is not null)
        {
            process.EnvironmentVariables = new Dictionary<string, string>(environmentVariables, StringComparer.Ordinal);
        }

        lock (StartedProcesses)
        {
            StartedProcesses.Add(process);
        }

        return process;
    }

    public string? FindExecutable(string executableName) =>
        ExecutableResolver is not null
            ? ExecutableResolver(executableName)
            : $"/usr/bin/{executableName}";
}
