using Avalonia.Controls;
using Avalonia.Platform.Storage;
using Avalonia.Threading;
using Ungenuity.Presentation.Services;

namespace Ungenuity.App.Avalonia.Services;

public sealed class AvaloniaFileDialogService : IFileDialogService
{
    private readonly Func<TopLevel?> _topLevelProvider;

    public AvaloniaFileDialogService(Func<TopLevel?> topLevelProvider)
    {
        _topLevelProvider = topLevelProvider ?? throw new ArgumentNullException(nameof(topLevelProvider));
    }

    public Task<string?> PickWavFileAsync(string? initialDirectory = null, CancellationToken cancellationToken = default)
    {
        string? defaultDir = ResolveDefaultWavDirectory(
            initialDirectory,
            isWindows: OperatingSystem.IsWindows());

        return PickSingleFileAsync(
            title: "Select HeSuVi HRTF Convolution WAV File",
            initialDirectory: defaultDir,
            fileTypes:
            [
                new FilePickerFileType("HRTF Convolution WAV") { Patterns = ["*.wav"] },
                FilePickerFileTypes.All,
            ],
            cancellationToken);
    }

    public Task<string?> PickExecutableFileAsync(
        string executableFileName,
        string? initialDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(executableFileName);

        return PickSingleFileAsync(
            title: $"Locate {executableFileName}",
            initialDirectory: !string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory)
                ? initialDirectory
                : null,
            fileTypes: BuildExecutableFileTypes(executableFileName, isWindows: OperatingSystem.IsWindows()),
            cancellationToken);
    }

    internal static string? ResolveDefaultWavDirectory(
        string? initialDirectory,
        bool isWindows,
        Func<string, bool>? directoryExists = null,
        string? programFilesPath = null,
        string? xdgConfigHome = null,
        string? myMusicPath = null,
        string? userProfilePath = null)
    {
        Func<string, bool> exists = directoryExists ?? Directory.Exists;

        if (!string.IsNullOrWhiteSpace(initialDirectory) && exists(initialDirectory))
        {
            return initialDirectory;
        }

        if (isWindows)
        {
            string programFiles = programFilesPath ?? Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
            if (!string.IsNullOrWhiteSpace(programFiles))
            {
                string hesuviDir = Path.Combine(programFiles, "EqualizerAPO", "config", "HeSuVi");
                if (exists(hesuviDir))
                {
                    return hesuviDir;
                }
            }

            return null;
        }

        string userProfile = userProfilePath ?? Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        string configRoot = xdgConfigHome ?? Environment.GetEnvironmentVariable("XDG_CONFIG_HOME") ?? string.Empty;
        string configBase = !string.IsNullOrWhiteSpace(configRoot)
            ? configRoot.Trim()
            : !string.IsNullOrWhiteSpace(userProfile)
                ? Path.Combine(userProfile, ".config")
                : string.Empty;

        if (!string.IsNullOrWhiteSpace(configBase))
        {
            string linuxHesuviDir = Path.Combine(configBase, "ungenuity", "hesuvi");
            if (exists(linuxHesuviDir))
            {
                return linuxHesuviDir;
            }
        }

        string musicDir = myMusicPath ?? Environment.GetFolderPath(Environment.SpecialFolder.MyMusic);
        if (!string.IsNullOrWhiteSpace(musicDir) && exists(musicDir))
        {
            return musicDir;
        }

        return !string.IsNullOrWhiteSpace(userProfile) && exists(userProfile)
            ? userProfile
            : null;
    }

    internal static IReadOnlyList<FilePickerFileType> BuildExecutableFileTypes(
        string executableFileName,
        bool isWindows)
    {
        string[] patterns = isWindows
            ? [executableFileName, "*.exe"]
            : [executableFileName, "*"];

        return
        [
            new FilePickerFileType(executableFileName) { Patterns = patterns },
            FilePickerFileTypes.All,
        ];
    }

    private async Task<string?> PickSingleFileAsync(
        string title,
        string? initialDirectory,
        IReadOnlyList<FilePickerFileType> fileTypes,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested || global::Avalonia.Application.Current is null)
        {
            return null;
        }

        return await Dispatcher.UIThread.InvokeAsync(async () =>
        {
            TopLevel? topLevel = _topLevelProvider();
            IStorageProvider? storage = topLevel?.StorageProvider;
            if (storage is null || !storage.CanOpen)
            {
                return null;
            }

            IStorageFolder? startFolder = null;
            if (!string.IsNullOrWhiteSpace(initialDirectory) && Directory.Exists(initialDirectory))
            {
                startFolder = await storage.TryGetFolderFromPathAsync(new Uri(Path.GetFullPath(initialDirectory)));
            }

            IReadOnlyList<IStorageFile> picked = await storage.OpenFilePickerAsync(new FilePickerOpenOptions
            {
                Title = title,
                AllowMultiple = false,
                SuggestedStartLocation = startFolder,
                FileTypeFilter = fileTypes,
            });

            return picked.Count > 0 ? picked[0].TryGetLocalPath() : null;
        });
    }
}
