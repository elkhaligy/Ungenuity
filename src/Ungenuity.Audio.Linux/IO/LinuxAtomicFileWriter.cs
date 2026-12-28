using System.Text;

namespace Ungenuity.Audio.Linux.IO;

internal static class LinuxAtomicFileWriter
{
    private static readonly UTF8Encoding Utf8WithoutBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void WriteAllText(string targetPath, string content)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(content);

        var (fullTargetPath, directory, tempPath) = PreparePaths(targetPath);
        byte[] payload = Utf8WithoutBom.GetBytes(content);

        try
        {
            Directory.CreateDirectory(directory);

            using (var stream = new FileStream(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                stream.Write(payload, 0, payload.Length);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullTargetPath, overwrite: true);
        }
        catch (UnauthorizedAccessException ex) when (!ContainsExactTargetPath(ex.Message, fullTargetPath, tempPath))
        {
            throw new UnauthorizedAccessException($"Failed to write '{fullTargetPath}': {ex.Message}", ex);
        }
        catch (IOException ex) when (!ContainsExactTargetPath(ex.Message, fullTargetPath, tempPath))
        {
            throw new IOException($"Failed to write '{fullTargetPath}': {ex.Message}", ex);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    public static async Task WriteAllTextAsync(
        string targetPath,
        string content,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(targetPath);
        ArgumentNullException.ThrowIfNull(content);
        cancellationToken.ThrowIfCancellationRequested();

        var (fullTargetPath, directory, tempPath) = PreparePaths(targetPath);
        byte[] payload = Utf8WithoutBom.GetBytes(content);

        try
        {
            Directory.CreateDirectory(directory);

            await using (var stream = new FileStream(
                tempPath,
                FileMode.Create,
                FileAccess.Write,
                FileShare.None,
                bufferSize: 4096,
                useAsync: true))
            {
                await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
                await stream.FlushAsync(cancellationToken).ConfigureAwait(false);
                stream.Flush(flushToDisk: true);
            }

            File.Move(tempPath, fullTargetPath, overwrite: true);
        }
        catch (UnauthorizedAccessException ex) when (!ContainsExactTargetPath(ex.Message, fullTargetPath, tempPath))
        {
            throw new UnauthorizedAccessException($"Failed to write '{fullTargetPath}': {ex.Message}", ex);
        }
        catch (IOException ex) when (!ContainsExactTargetPath(ex.Message, fullTargetPath, tempPath))
        {
            throw new IOException($"Failed to write '{fullTargetPath}': {ex.Message}", ex);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static bool ContainsExactTargetPath(string message, string fullTargetPath, string tempPath) =>
        message.Contains(fullTargetPath, StringComparison.OrdinalIgnoreCase) &&
        !message.Contains(tempPath, StringComparison.OrdinalIgnoreCase);

    private static (string FullTargetPath, string Directory, string TempPath) PreparePaths(string targetPath)
    {
        string fullTargetPath = Path.GetFullPath(targetPath);
        string? directory = Path.GetDirectoryName(fullTargetPath);
        if (string.IsNullOrWhiteSpace(directory))
        {
            throw new ArgumentException($"Target path '{targetPath}' must include a directory.", nameof(targetPath));
        }

        string fileName = Path.GetFileName(fullTargetPath);
        string tempPath = Path.Combine(directory, $"{fileName}.{Guid.NewGuid():N}.tmp");
        return (fullTargetPath, directory, tempPath);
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
            // Best-effort cleanup of failed temp write.
        }
    }
}
