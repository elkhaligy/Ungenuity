namespace Ungenuity.Audio.Linux.Process;

public sealed record LinuxProcessResult(
    int ExitCode,
    string StandardOutput,
    string StandardError);

public interface IManagedLinuxProcess : IDisposable
{
    int? ProcessId { get; }

    bool HasExited { get; }

    Stream? StandardInputStream { get; }

    Stream? StandardOutputStream { get; }

    StreamReader? StandardOutputReader { get; }

    Task WaitForExitAsync(CancellationToken cancellationToken = default);

    void Terminate(TimeSpan? gracefulTimeout = null);
}

public interface ILinuxProcessRunner
{
    Task<LinuxProcessResult> RunAsync(
        string fileName,
        IReadOnlyList<string> arguments,
        TimeSpan? timeout = null,
        CancellationToken cancellationToken = default);

    IManagedLinuxProcess StartManaged(
        string fileName,
        IReadOnlyList<string> arguments,
        bool redirectStandardOutput = false,
        bool redirectStandardError = false,
        bool redirectStandardInput = false,
        IReadOnlyDictionary<string, string>? environmentVariables = null);

    string? FindExecutable(string executableName);
}
