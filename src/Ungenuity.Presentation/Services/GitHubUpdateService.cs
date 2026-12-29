using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net.Http.Headers;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
using Ungenuity.Core.Interfaces;
using Ungenuity.Core.Models;

namespace Ungenuity.Presentation.Services;

/// <summary>
/// Queries GitHub Releases for newer Ungenuity versions and downloads/verifies Windows installers
/// and Linux packages (.deb, .rpm, .pkg.tar.zst) via SHA-256.
/// </summary>
public sealed class GitHubUpdateService : IUpdateService, IDisposable
{
    public const string DefaultLatestReleaseUrl = "https://api.github.com/repos/omarafifi-1/Ungenuity/releases/latest";
    public const string UninstallerFileName = "unins000.exe";
    public const string ChecksumsFileName = "SHA256SUMS.txt";
    public const string InstallerSilentArguments = "/SILENT /CLOSEAPPLICATIONS /FORCECLOSEAPPLICATIONS /NORESTART";

    private static readonly TimeSpan DefaultCheckTimeout = TimeSpan.FromSeconds(8);
    private static readonly TimeSpan DefaultDownloadTimeout = TimeSpan.FromMinutes(3);
    private static readonly TimeSpan ProgressReportInterval = TimeSpan.FromMilliseconds(100);
    private static readonly TimeSpan PackageQueryTimeout = TimeSpan.FromSeconds(2);

    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly string _latestReleaseUrl;
    private readonly string _tempDownloadDirectory;
    private readonly TimeSpan _checkTimeout;
    private readonly bool _isWindows;
    private bool _disposed;

    public GitHubUpdateService(
        SemVerVersion? currentVersionOverride = null,
        string? appDirectoryOverride = null)
        : this(
            httpClient: new HttpClient { Timeout = Timeout.InfiniteTimeSpan },
            ownsHttpClient: true,
            currentVersion: currentVersionOverride ?? ResolveCurrentVersion(),
            appDirectory: appDirectoryOverride ?? AppContext.BaseDirectory,
            isWindows: OperatingSystem.IsWindows(),
            linuxPackageFormatOverride: null,
            tempDownloadDirectory: null,
            latestReleaseUrl: null,
            checkTimeout: null)
    {
    }

    internal GitHubUpdateService(
        HttpMessageHandler httpHandler,
        SemVerVersion currentVersion,
        string appDirectory,
        bool isWindows,
        string? tempDownloadDirectory = null,
        string? latestReleaseUrl = null,
        TimeSpan? checkTimeout = null,
        LinuxPackageFormat? linuxPackageFormatOverride = null)
        : this(
            httpClient: new HttpClient(httpHandler, disposeHandler: false) { Timeout = Timeout.InfiniteTimeSpan },
            ownsHttpClient: true,
            currentVersion: currentVersion,
            appDirectory: appDirectory,
            isWindows: isWindows,
            linuxPackageFormatOverride: linuxPackageFormatOverride,
            tempDownloadDirectory: tempDownloadDirectory,
            latestReleaseUrl: latestReleaseUrl,
            checkTimeout: checkTimeout)
    {
    }

    private GitHubUpdateService(
        HttpClient httpClient,
        bool ownsHttpClient,
        SemVerVersion currentVersion,
        string appDirectory,
        bool isWindows,
        LinuxPackageFormat? linuxPackageFormatOverride,
        string? tempDownloadDirectory,
        string? latestReleaseUrl,
        TimeSpan? checkTimeout)
    {
        _httpClient = httpClient ?? throw new ArgumentNullException(nameof(httpClient));
        _ownsHttpClient = ownsHttpClient;
        _isWindows = isWindows;
        CurrentVersion = currentVersion ?? throw new ArgumentNullException(nameof(currentVersion));
        LinuxPackageFormat = isWindows
            ? LinuxPackageFormat.None
            : linuxPackageFormatOverride ?? DetectLinuxPackageFormat(appDirectory, isLinux: OperatingSystem.IsLinux(), RuntimeInformation.OSArchitecture);
        InstallKind = isWindows
            ? DetectInstallKind(appDirectory, isWindows: true)
            : (LinuxPackageFormat != LinuxPackageFormat.None ? AppInstallKind.Installed : AppInstallKind.Portable);
        _latestReleaseUrl = string.IsNullOrWhiteSpace(latestReleaseUrl)
            ? DefaultLatestReleaseUrl
            : latestReleaseUrl.Trim();
        _tempDownloadDirectory = string.IsNullOrWhiteSpace(tempDownloadDirectory)
            ? Path.Combine(Path.GetTempPath(), "UngenuityUpdate")
            : Path.GetFullPath(tempDownloadDirectory.Trim());
        _checkTimeout = checkTimeout ?? DefaultCheckTimeout;
    }

    public SemVerVersion CurrentVersion { get; }

    public AppInstallKind InstallKind { get; }

    public LinuxPackageFormat LinuxPackageFormat { get; }

    public static AppInstallKind DetectInstallKind(string? appDirectory, bool isWindows)
    {
        if (string.IsNullOrWhiteSpace(appDirectory))
        {
            return AppInstallKind.Portable;
        }

        if (!isWindows)
        {
            LinuxPackageFormat format = DetectLinuxPackageFormat(
                appDirectory,
                isLinux: OperatingSystem.IsLinux(),
                RuntimeInformation.OSArchitecture);
            return format != LinuxPackageFormat.None
                ? AppInstallKind.Installed
                : AppInstallKind.Portable;
        }

        try
        {
            return File.Exists(Path.Combine(appDirectory, UninstallerFileName))
                ? AppInstallKind.Installed
                : AppInstallKind.Portable;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return AppInstallKind.Portable;
        }
    }

    public static LinuxPackageFormat DetectLinuxPackageFormat(
        string? appDirectory,
        bool isLinux,
        Architecture architecture,
        Func<string, bool>? executableExists = null,
        Func<string, IReadOnlyList<string>, (int ExitCode, string Output)>? processProbe = null)
    {
        if (!isLinux || architecture != Architecture.X64 || string.IsNullOrWhiteSpace(appDirectory))
        {
            return LinuxPackageFormat.None;
        }

        Func<string, bool> hasExecutable = executableExists ?? IsExecutableAvailableOnPath;
        if (!hasExecutable("pkexec"))
        {
            return LinuxPackageFormat.None;
        }

        string probeTarget = ResolveLinuxProbeTarget(appDirectory);
        Func<string, IReadOnlyList<string>, (int ExitCode, string Output)> runProbe = processProbe ?? RunQuickProbe;

        if (hasExecutable("dpkg-query") &&
            (hasExecutable("apt-get") || hasExecutable("dpkg")) &&
            IsOwnedByUngenuityPackage(runProbe("dpkg-query", ["-S", probeTarget])))
        {
            return LinuxPackageFormat.Deb;
        }

        if (hasExecutable("rpm") &&
            IsOwnedByUngenuityPackage(runProbe("rpm", ["-qf", probeTarget])))
        {
            return LinuxPackageFormat.Rpm;
        }

        if (hasExecutable("pacman") &&
            IsOwnedByUngenuityPackage(runProbe("pacman", ["-Qo", probeTarget])))
        {
            return LinuxPackageFormat.ArchPkg;
        }

        return LinuxPackageFormat.None;
    }

    public static bool TryBuildLinuxInstallCommand(
        string packagePath,
        LinuxPackageFormat packageFormat,
        [NotNullWhen(true)] out string? fileName,
        [NotNullWhen(true)] out IReadOnlyList<string>? arguments,
        Func<string, bool>? executableExists = null)
    {
        fileName = null;
        arguments = null;

        if (string.IsNullOrWhiteSpace(packagePath) || packageFormat == LinuxPackageFormat.None)
        {
            return false;
        }

        Func<string, bool> hasExecutable = executableExists ?? IsExecutableAvailableOnPath;
        if (!hasExecutable("pkexec"))
        {
            return false;
        }

        string fullPath = Path.GetFullPath(packagePath.Trim());
        switch (packageFormat)
        {
            case LinuxPackageFormat.Deb:
                if (hasExecutable("apt-get"))
                {
                    fileName = "pkexec";
                    arguments =
                    [
                        "apt-get",
                        "install",
                        "-y",
                        "-o",
                        "Dpkg::Options::=--force-confdef",
                        "-o",
                        "Dpkg::Options::=--force-confold",
                        fullPath,
                    ];
                    return true;
                }

                if (hasExecutable("dpkg"))
                {
                    fileName = "pkexec";
                    arguments = ["dpkg", "-i", fullPath];
                    return true;
                }

                return false;

            case LinuxPackageFormat.Rpm:
                if (hasExecutable("dnf"))
                {
                    fileName = "pkexec";
                    arguments = ["dnf", "install", "-y", fullPath];
                    return true;
                }

                if (hasExecutable("zypper"))
                {
                    fileName = "pkexec";
                    arguments = ["zypper", "--non-interactive", "install", "--allow-unsigned-rpm", fullPath];
                    return true;
                }

                if (hasExecutable("rpm"))
                {
                    fileName = "pkexec";
                    arguments = ["rpm", "-Uvh", fullPath];
                    return true;
                }

                return false;

            case LinuxPackageFormat.ArchPkg:
                if (hasExecutable("pacman"))
                {
                    fileName = "pkexec";
                    arguments = ["pacman", "-U", "--noconfirm", fullPath];
                    return true;
                }

                return false;

            default:
                return false;
        }
    }

    public static SemVerVersion ResolveCurrentVersion(Assembly? entryAssembly = null)
    {
        Assembly? asm = entryAssembly ?? Assembly.GetEntryAssembly();
        if (asm is not null)
        {
            string? informational = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (SemVerVersion.TryParse(informational, out SemVerVersion? parsedInfo))
            {
                return parsedInfo;
            }

            Version? asmVersion = asm.GetName().Version;
            if (asmVersion is not null)
            {
                return new SemVerVersion(
                    Math.Max(0, asmVersion.Major),
                    Math.Max(0, asmVersion.Minor),
                    Math.Max(0, asmVersion.Build < 0 ? 0 : asmVersion.Build));
            }
        }

        return new SemVerVersion(2, 1, 0);
    }

    public static bool TryParseSha256ForFile(
        string? sha256SumsContent,
        string targetFileName,
        [NotNullWhen(true)] out string? expectedHexHash)
    {
        expectedHexHash = null;
        if (string.IsNullOrWhiteSpace(sha256SumsContent) || string.IsNullOrWhiteSpace(targetFileName))
        {
            return false;
        }

        string normalizedTarget = Path.GetFileName(targetFileName.Trim());
        using var reader = new StringReader(sha256SumsContent);
        string? line;
        while ((line = reader.ReadLine()) is not null)
        {
            string trimmed = line.Trim();
            if (string.IsNullOrEmpty(trimmed) || trimmed.StartsWith('#'))
            {
                continue;
            }

            int splitIndex = -1;
            for (int i = 0; i < trimmed.Length; i++)
            {
                if (char.IsWhiteSpace(trimmed[i]))
                {
                    splitIndex = i;
                    break;
                }
            }

            if (splitIndex != 64)
            {
                continue;
            }

            string candidateHash = trimmed[..64];
            if (!IsHexString64(candidateHash))
            {
                continue;
            }

            string remainder = trimmed[splitIndex..].Trim();
            if (remainder.StartsWith('*'))
            {
                remainder = remainder[1..].Trim();
            }

            if (remainder.StartsWith("./", StringComparison.Ordinal) ||
                remainder.StartsWith(".\\", StringComparison.Ordinal))
            {
                remainder = remainder[2..];
            }

            string fileName = Path.GetFileName(remainder);
            if (string.Equals(fileName, normalizedTarget, StringComparison.OrdinalIgnoreCase))
            {
                expectedHexHash = candidateHash.ToLowerInvariant();
                return true;
            }
        }

        return false;
    }

    public static async Task<bool> VerifyFileSha256Async(
        string filePath,
        string expectedHexHash,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(filePath) ||
            !File.Exists(filePath) ||
            !IsHexString64(expectedHexHash))
        {
            return false;
        }

        byte[] expectedBytes = Convert.FromHexString(expectedHexHash);
        await using var stream = new FileStream(
            filePath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81920,
            useAsync: true);
        byte[] actualBytes = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return CryptographicOperations.FixedTimeEquals(actualBytes, expectedBytes);
    }

    public async Task<UpdateCheckResult> CheckForUpdatesAsync(CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);

        try
        {
            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(_checkTimeout);

            using var request = new HttpRequestMessage(HttpMethod.Get, _latestReleaseUrl);
            request.Headers.UserAgent.ParseAdd($"Ungenuity/{CurrentVersion.ToNormalizedString()}");
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/vnd.github+json"));

            using HttpResponseMessage response = await _httpClient
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, timeoutCts.Token)
                .ConfigureAwait(false);

            if (!response.IsSuccessStatusCode)
            {
                return new UpdateCheckResult(
                    UpdateCheckStatus.OfflineOrUnavailable,
                    ErrorMessage: "Unable to check for updates (offline or GitHub unavailable).");
            }

            await using Stream stream = await response.Content
                .ReadAsStreamAsync(timeoutCts.Token)
                .ConfigureAwait(false);
            using JsonDocument document = await JsonDocument
                .ParseAsync(stream, cancellationToken: timeoutCts.Token)
                .ConfigureAwait(false);

            return ParseLatestReleaseJson(document.RootElement);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or JsonException)
        {
            return new UpdateCheckResult(
                UpdateCheckStatus.OfflineOrUnavailable,
                ErrorMessage: "Unable to check for updates (offline or GitHub unavailable).");
        }
    }

    public async Task<UpdateDownloadResult> DownloadAndVerifyInstallerAsync(
        UpdateReleaseInfo release,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(release);

        if (!IsHttpsUrl(release.InstallerDownloadUrl) || string.IsNullOrWhiteSpace(release.InstallerFileName))
        {
            return new UpdateDownloadResult(
                Succeeded: false,
                ErrorMessage: "Release does not include a valid HTTPS installer or package asset.");
        }

        if (!IsHttpsUrl(release.ChecksumsDownloadUrl))
        {
            return new UpdateDownloadResult(
                Succeeded: false,
                ErrorMessage: "Release does not include SHA256SUMS.txt; automatic installation aborted for safety.");
        }

        string safeFileName = Path.GetFileName(release.InstallerFileName.Trim());
        if (string.IsNullOrWhiteSpace(safeFileName))
        {
            return new UpdateDownloadResult(
                Succeeded: false,
                ErrorMessage: "Invalid installer filename in release metadata.");
        }

        Directory.CreateDirectory(_tempDownloadDirectory);
        TryEnsureWorldReadableDirectoryOnUnix(_tempDownloadDirectory);
        string checksumsPath = Path.Combine(_tempDownloadDirectory, ChecksumsFileName);
        string installerPath = Path.Combine(_tempDownloadDirectory, safeFileName);

        try
        {
            using var downloadCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            downloadCts.CancelAfter(DefaultDownloadTimeout);

            string checksumsText;
            using (var checksumRequest = CreateGetRequest(release.ChecksumsDownloadUrl!))
            using (HttpResponseMessage checksumResponse = await _httpClient
                .SendAsync(checksumRequest, HttpCompletionOption.ResponseContentRead, downloadCts.Token)
                .ConfigureAwait(false))
            {
                if (!checksumResponse.IsSuccessStatusCode)
                {
                    return new UpdateDownloadResult(
                        Succeeded: false,
                        ErrorMessage: "Failed to download SHA256SUMS.txt from GitHub.");
                }

                checksumsText = await checksumResponse.Content
                    .ReadAsStringAsync(downloadCts.Token)
                    .ConfigureAwait(false);
            }

            await File.WriteAllTextAsync(checksumsPath, checksumsText, downloadCts.Token).ConfigureAwait(false);

            if (!TryParseSha256ForFile(checksumsText, safeFileName, out string? expectedHash))
            {
                return new UpdateDownloadResult(
                    Succeeded: false,
                    ErrorMessage: $"SHA256SUMS.txt does not contain a valid SHA-256 entry for '{safeFileName}'.");
            }

            long? totalBytes = null;
            long totalRead = 0;
            using (var installerRequest = CreateGetRequest(release.InstallerDownloadUrl!))
            using (HttpResponseMessage installerResponse = await _httpClient
                .SendAsync(installerRequest, HttpCompletionOption.ResponseHeadersRead, downloadCts.Token)
                .ConfigureAwait(false))
            {
                if (!installerResponse.IsSuccessStatusCode)
                {
                    return new UpdateDownloadResult(
                        Succeeded: false,
                        ErrorMessage: "Failed to download installer executable from GitHub.");
                }

                totalBytes = installerResponse.Content.Headers.ContentLength;
                progress?.Report(new UpdateDownloadProgress(0, totalBytes, UpdateDownloadPhase.Downloading));

                await using Stream source = await installerResponse.Content
                    .ReadAsStreamAsync(downloadCts.Token)
                    .ConfigureAwait(false);
                await using var destination = new FileStream(
                    installerPath,
                    FileMode.Create,
                    FileAccess.Write,
                    FileShare.None,
                    bufferSize: 81920,
                    useAsync: true);

                byte[] buffer = new byte[81920];
                long lastReportTimestamp = Stopwatch.GetTimestamp();
                int bytesRead;
                while ((bytesRead = await source.ReadAsync(buffer, downloadCts.Token).ConfigureAwait(false)) > 0)
                {
                    await destination.WriteAsync(buffer.AsMemory(0, bytesRead), downloadCts.Token).ConfigureAwait(false);
                    totalRead += bytesRead;

                    if (progress is not null && Stopwatch.GetElapsedTime(lastReportTimestamp) >= ProgressReportInterval)
                    {
                        lastReportTimestamp = Stopwatch.GetTimestamp();
                        progress.Report(new UpdateDownloadProgress(totalRead, totalBytes, UpdateDownloadPhase.Downloading));
                    }
                }

                await destination.FlushAsync(downloadCts.Token).ConfigureAwait(false);
            }

            progress?.Report(new UpdateDownloadProgress(totalRead, totalBytes, UpdateDownloadPhase.Downloading));
            progress?.Report(new UpdateDownloadProgress(totalRead, totalBytes, UpdateDownloadPhase.VerifyingChecksum));

            bool hashValid = await VerifyFileSha256Async(installerPath, expectedHash, downloadCts.Token)
                .ConfigureAwait(false);
            if (!hashValid)
            {
                TryDeleteFile(installerPath);
                return new UpdateDownloadResult(
                    Succeeded: false,
                    ErrorMessage: "SHA-256 checksum verification failed. The downloaded installer was removed for safety.");
            }

            TryEnsureWorldReadableFileOnUnix(installerPath);
            return new UpdateDownloadResult(Succeeded: true, InstallerPath: installerPath);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            TryDeleteFile(installerPath);
            throw;
        }
        catch (Exception ex) when (ex is HttpRequestException or TaskCanceledException or OperationCanceledException or IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(installerPath);
            return new UpdateDownloadResult(
                Succeeded: false,
                ErrorMessage: $"Update download failed: {ex.Message}");
        }
    }

    private UpdateCheckResult ParseLatestReleaseJson(JsonElement root)
    {
        if (root.TryGetProperty("draft", out JsonElement draftProp) && draftProp.ValueKind == JsonValueKind.True)
        {
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
        }

        string tagName = root.TryGetProperty("tag_name", out JsonElement tagProp) ? tagProp.GetString() ?? string.Empty : string.Empty;
        if (!SemVerVersion.TryParse(tagName, out SemVerVersion? releaseVersion))
        {
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
        }

        if (releaseVersion.CompareTo(CurrentVersion) <= 0)
        {
            return new UpdateCheckResult(UpdateCheckStatus.UpToDate);
        }

        string releaseName = root.TryGetProperty("name", out JsonElement nameProp) && !string.IsNullOrWhiteSpace(nameProp.GetString())
            ? nameProp.GetString()!
            : releaseVersion.ToDisplayTag();
        string releaseNotes = root.TryGetProperty("body", out JsonElement bodyProp) ? bodyProp.GetString() ?? string.Empty : string.Empty;
        string htmlUrl = root.TryGetProperty("html_url", out JsonElement urlProp)
            ? urlProp.GetString() ?? "https://github.com/omarafifi-1/Ungenuity/releases/latest"
            : "https://github.com/omarafifi-1/Ungenuity/releases/latest";

        string? installerUrl = null;
        string? installerFileName = null;
        string? checksumsUrl = null;
        bool matchedExactAsset = false;

        if (root.TryGetProperty("assets", out JsonElement assetsProp) && assetsProp.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement asset in assetsProp.EnumerateArray())
            {
                string? name = asset.TryGetProperty("name", out JsonElement assetNameProp) ? assetNameProp.GetString() : null;
                string? downloadUrl = asset.TryGetProperty("browser_download_url", out JsonElement dlProp) ? dlProp.GetString() : null;
                if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(downloadUrl))
                {
                    continue;
                }

                if (string.Equals(name, ChecksumsFileName, StringComparison.OrdinalIgnoreCase))
                {
                    checksumsUrl = downloadUrl;
                    continue;
                }

                if (IsExactPlatformAsset(name, releaseVersion, _isWindows, LinuxPackageFormat))
                {
                    installerUrl = downloadUrl;
                    installerFileName = name;
                    matchedExactAsset = true;
                }
                else if (!matchedExactAsset &&
                         installerUrl is null &&
                         IsFallbackPlatformAsset(name, _isWindows, LinuxPackageFormat))
                {
                    installerUrl = downloadUrl;
                    installerFileName = name;
                }
            }
        }

        var releaseInfo = new UpdateReleaseInfo(
            TagName: tagName.StartsWith('v') || tagName.StartsWith('V') ? tagName : releaseVersion.ToDisplayTag(),
            Version: releaseVersion,
            ReleaseName: releaseName,
            ReleaseNotes: releaseNotes,
            HtmlUrl: htmlUrl,
            InstallerDownloadUrl: installerUrl,
            InstallerFileName: installerFileName,
            ChecksumsDownloadUrl: checksumsUrl);

        return new UpdateCheckResult(UpdateCheckStatus.UpdateAvailable, Release: releaseInfo);
    }

    private HttpRequestMessage CreateGetRequest(string url)
    {
        var request = new HttpRequestMessage(HttpMethod.Get, url);
        request.Headers.UserAgent.ParseAdd($"Ungenuity/{CurrentVersion.ToNormalizedString()}");
        return request;
    }

    private static bool IsHttpsUrl([NotNullWhen(true)] string? url) =>
        Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
        string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase);

    private static bool IsHexString64(string? value)
    {
        if (value is null || value.Length != 64)
        {
            return false;
        }

        foreach (char c in value)
        {
            if (!Uri.IsHexDigit(c))
            {
                return false;
            }
        }

        return true;
    }

    private static bool IsExactPlatformAsset(
        string assetName,
        SemVerVersion releaseVersion,
        bool isWindows,
        LinuxPackageFormat linuxPackageFormat)
    {
        string ver = releaseVersion.ToNormalizedString();
        if (isWindows)
        {
            return string.Equals(assetName, $"Ungenuity-Setup-v{ver}-win-x64.exe", StringComparison.OrdinalIgnoreCase);
        }

        return linuxPackageFormat switch
        {
            LinuxPackageFormat.Deb => string.Equals(assetName, $"ungenuity_{ver}_amd64.deb", StringComparison.OrdinalIgnoreCase),
            LinuxPackageFormat.Rpm => string.Equals(assetName, $"ungenuity-{ver}-1.x86_64.rpm", StringComparison.OrdinalIgnoreCase),
            LinuxPackageFormat.ArchPkg => string.Equals(assetName, $"ungenuity-{ver}-1-x86_64.pkg.tar.zst", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static bool IsFallbackPlatformAsset(
        string assetName,
        bool isWindows,
        LinuxPackageFormat linuxPackageFormat)
    {
        if (isWindows)
        {
            return assetName.StartsWith("Ungenuity-Setup-", StringComparison.OrdinalIgnoreCase) &&
                   assetName.EndsWith("-win-x64.exe", StringComparison.OrdinalIgnoreCase);
        }

        return linuxPackageFormat switch
        {
            LinuxPackageFormat.Deb =>
                assetName.StartsWith("ungenuity", StringComparison.OrdinalIgnoreCase) &&
                assetName.EndsWith("_amd64.deb", StringComparison.OrdinalIgnoreCase),
            LinuxPackageFormat.Rpm =>
                assetName.StartsWith("ungenuity", StringComparison.OrdinalIgnoreCase) &&
                assetName.EndsWith(".x86_64.rpm", StringComparison.OrdinalIgnoreCase),
            LinuxPackageFormat.ArchPkg =>
                assetName.StartsWith("ungenuity", StringComparison.OrdinalIgnoreCase) &&
                assetName.EndsWith("-x86_64.pkg.tar.zst", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    private static string ResolveLinuxProbeTarget(string appDirectory)
    {
        string trimmed = appDirectory.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        if (string.IsNullOrEmpty(trimmed))
        {
            return appDirectory;
        }

        string binaryCandidate = Path.Combine(trimmed, "Ungenuity");
        return File.Exists(binaryCandidate) ? binaryCandidate : trimmed;
    }

    private static bool IsOwnedByUngenuityPackage((int ExitCode, string Output) probeResult) =>
        probeResult.ExitCode == 0 &&
        !string.IsNullOrWhiteSpace(probeResult.Output) &&
        probeResult.Output.Contains("ungenuity", StringComparison.OrdinalIgnoreCase);

    private static bool IsExecutableAvailableOnPath(string executableName)
    {
        if (string.IsNullOrWhiteSpace(executableName))
        {
            return false;
        }

        string? pathEnv = Environment.GetEnvironmentVariable("PATH");
        if (string.IsNullOrWhiteSpace(pathEnv))
        {
            return false;
        }

        foreach (string dir in pathEnv.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            try
            {
                string candidate = Path.Combine(dir, executableName);
                if (File.Exists(candidate))
                {
                    return true;
                }
            }
            catch
            {
                // Ignore malformed PATH entries.
            }
        }

        return false;
    }

    private static (int ExitCode, string Output) RunQuickProbe(string fileName, IReadOnlyList<string> arguments)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = fileName,
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };

            foreach (string arg in arguments)
            {
                startInfo.ArgumentList.Add(arg);
            }

            using Process? process = Process.Start(startInfo);
            if (process is null)
            {
                return (-1, string.Empty);
            }

            Task<string> stdoutTask = process.StandardOutput.ReadToEndAsync();
            if (!process.WaitForExit((int)PackageQueryTimeout.TotalMilliseconds))
            {
                try
                {
                    process.Kill(entireProcessTree: true);
                }
                catch
                {
                    // Ignore kill race.
                }

                return (-1, string.Empty);
            }

            string output = stdoutTask.Wait(TimeSpan.FromMilliseconds(250)) ? stdoutTask.Result : string.Empty;
            return (process.ExitCode, output);
        }
        catch
        {
            return (-1, string.Empty);
        }
    }

    private static void TryEnsureWorldReadableDirectoryOnUnix(string directoryPath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                directoryPath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch
        {
            // Best-effort permissions adjustment so package managers like _apt can read local packages.
        }
    }

    private static void TryEnsureWorldReadableFileOnUnix(string filePath)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(
                filePath,
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead |
                UnixFileMode.OtherRead);
        }
        catch
        {
            // Best-effort permissions adjustment so package managers like _apt can read local packages.
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort cleanup of unverified or partial downloads.
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }
}
