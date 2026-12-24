using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Retrieval;

public sealed class ArtifactPublisher
{
    public const string StagingFilePrefix = ".vellum-stage-";
    private const int PdfTrailerWindowBytes = 1024;
    private const int MaxFileNameStemLength = 180;

    private static readonly char[] s_invalidFileNameChars = Path.GetInvalidFileNameChars();

    public static string CreateStagingPath(string outputDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);

        var fullOutputDir = Path.GetFullPath(outputDirectory);
        Directory.CreateDirectory(fullOutputDir);
        return Path.Combine(fullOutputDir, $"{StagingFilePrefix}{Guid.NewGuid():N}.tmp");
    }

    public static void ValidateFileName(string fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            throw new VellumIntegrityException("Artifact file name cannot be empty.");
        }

        if (!string.Equals(fileName, fileName.Trim(), StringComparison.Ordinal))
        {
            throw new VellumIntegrityException($"Artifact file name '{fileName}' must not have leading or trailing whitespace.");
        }

        if (fileName.Contains('\0', StringComparison.Ordinal))
        {
            throw new VellumIntegrityException("Artifact file name must not contain NUL bytes.");
        }

        if (fileName.Contains('/', StringComparison.Ordinal) ||
            fileName.Contains('\\', StringComparison.Ordinal))
        {
            throw new VellumIntegrityException(
                $"Artifact file name '{fileName}' must not contain directory separators.");
        }

        if (fileName is "." or ".." || fileName.Contains("..", StringComparison.Ordinal))
        {
            throw new VellumIntegrityException(
                $"Artifact file name '{fileName}' must not contain path traversal segments ('..').");
        }

        if (Path.IsPathRooted(fileName) ||
            !string.Equals(Path.GetFileName(fileName), fileName, StringComparison.Ordinal))
        {
            throw new VellumIntegrityException(
                $"Artifact file name '{fileName}' must be a bare file name without path components.");
        }

        if (fileName.IndexOfAny(s_invalidFileNameChars) >= 0)
        {
            throw new VellumIntegrityException(
                $"Artifact file name '{fileName}' contains invalid path characters.");
        }

        foreach (var ch in fileName)
        {
            if (char.IsControl(ch))
            {
                throw new VellumIntegrityException(
                    $"Artifact file name '{fileName}' contains control characters.");
            }
        }
    }

    public static string BuildSafeDoiFileName(string normalizedDoi)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(normalizedDoi);

        var sb = new StringBuilder(normalizedDoi.Length);
        foreach (var ch in normalizedDoi)
        {
            if (ch is (>= 'a' and <= 'z') or (>= 'A' and <= 'Z') or (>= '0' and <= '9') or '.' or '-' or '_')
            {
                sb.Append(ch);
            }
            else
            {
                sb.Append('_');
            }
        }

        var stem = sb.ToString();
        while (stem.Contains("..", StringComparison.Ordinal))
        {
            stem = stem.Replace("..", "_", StringComparison.Ordinal);
        }

        stem = stem.Trim('.', '_');
        if (string.IsNullOrEmpty(stem))
        {
            stem = "artifact";
        }

        if (stem.Length > MaxFileNameStemLength)
        {
            var hashBytes = SHA256.HashData(Encoding.UTF8.GetBytes(normalizedDoi));
            var shortHash = Convert.ToHexStringLower(hashBytes.AsSpan(0, 8));
            stem = $"{stem[..(MaxFileNameStemLength - 17)].TrimEnd('.', '_')}_{shortHash}";
        }

        var fileName = $"{stem}.pdf";
        ValidateFileName(fileName);
        return fileName;
    }

    public static string ResolveSafeDestinationPath(string outputDirectory, string fileName)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(outputDirectory);
        ValidateFileName(fileName);

        var fullOutputDir = Path.GetFullPath(outputDirectory);
        var destinationPath = Path.GetFullPath(Path.Combine(fullOutputDir, fileName));
        var normalizedDirPrefix = fullOutputDir.EndsWith(Path.DirectorySeparatorChar)
            ? fullOutputDir
            : fullOutputDir + Path.DirectorySeparatorChar;

        var pathComparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (!destinationPath.StartsWith(normalizedDirPrefix, pathComparison))
        {
            throw new VellumIntegrityException(
                $"Resolved destination path '{destinationPath}' escapes output directory '{fullOutputDir}'.");
        }

        return destinationPath;
    }

    public static void EnsureDestinationWritable(string outputDirectory, string fileName, bool force)
    {
        var destinationPath = ResolveSafeDestinationPath(outputDirectory, fileName);

        var destInfo = new FileInfo(destinationPath);
        if (destInfo.LinkTarget is not null)
        {
            throw new VellumIntegrityException(
                $"Refusing to publish Artifact over symbolic link '{destinationPath}'.");
        }

        if (Directory.Exists(destinationPath))
        {
            throw new VellumOperationalException(
                $"Cannot publish Artifact because destination path '{destinationPath}' is a directory.");
        }

        if (!force && File.Exists(destinationPath))
        {
            throw new VellumOperationalException(
                $"Artifact already exists at '{destinationPath}'. Re-run with --force to overwrite.");
        }
    }

    public void ValidatePdfFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            throw new VellumIntegrityException("Artifact file path cannot be empty.");
        }

        var fullPath = Path.GetFullPath(filePath);
        var fileInfo = new FileInfo(fullPath);

        if (fileInfo.LinkTarget is not null)
        {
            throw new VellumIntegrityException(
                $"Staged Artifact '{fullPath}' is a symbolic link; only regular files are accepted.");
        }

        if (Directory.Exists(fullPath) || !fileInfo.Exists)
        {
            throw new VellumIntegrityException(
                $"Staged Artifact '{fullPath}' does not exist or is not a regular file.");
        }

        var length = fileInfo.Length;
        if (length == 0)
        {
            throw new VellumIntegrityException(
                $"Staged Artifact '{fullPath}' is empty and cannot be a valid PDF.");
        }

        var headerMagic = "%PDF-"u8;
        var trailerMagic = "%%EOF"u8;

        if (length < headerMagic.Length + trailerMagic.Length)
        {
            throw new VellumIntegrityException(
                string.Format(
                    CultureInfo.InvariantCulture,
                    "Staged Artifact '{0}' is too small ({1} bytes) to be a valid PDF.",
                    fullPath,
                    length));
        }

        try
        {
            using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read);

            Span<byte> headerBuffer = stackalloc byte[8];
            var headerBytesRead = ReadAtLeastUpTo(stream, headerBuffer);

            var headerOffset = 0;
            if (headerBytesRead >= 3 &&
                headerBuffer[0] == 0xEF &&
                headerBuffer[1] == 0xBB &&
                headerBuffer[2] == 0xBF)
            {
                headerOffset = 3;
            }

            if (headerBytesRead < headerOffset + headerMagic.Length ||
                !headerBuffer.Slice(headerOffset, headerMagic.Length).SequenceEqual(headerMagic))
            {
                throw new VellumIntegrityException(
                    $"Staged Artifact '{fullPath}' failed PDF validation: missing '%PDF-' header.");
            }

            var remainingAfterHeader = length - (headerOffset + headerMagic.Length);
            if (remainingAfterHeader < trailerMagic.Length)
            {
                throw new VellumIntegrityException(
                    $"Staged Artifact '{fullPath}' failed PDF validation: truncated file after '%PDF-' header.");
            }

            var trailerWindowLength = (int)Math.Min(PdfTrailerWindowBytes, remainingAfterHeader);
            stream.Seek(length - trailerWindowLength, SeekOrigin.Begin);

            Span<byte> trailerBuffer = stackalloc byte[PdfTrailerWindowBytes];
            var trailerSlice = trailerBuffer[..trailerWindowLength];
            var trailerBytesRead = ReadAtLeastUpTo(stream, trailerSlice);

            if (trailerSlice[..trailerBytesRead].IndexOf(trailerMagic) < 0)
            {
                throw new VellumIntegrityException(
                    $"Staged Artifact '{fullPath}' failed PDF validation: missing '%%EOF' trailer in final {PdfTrailerWindowBytes} bytes.");
            }
        }
        catch (VellumException)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw new VellumOperationalException(
                $"Failed to inspect staged Artifact '{fullPath}': {ex.Message}",
                ex);
        }
    }

    public async Task<string> ComputeSha256Async(string filePath, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);

        var fullPath = Path.GetFullPath(filePath);
        var fileInfo = new FileInfo(fullPath);
        if (fileInfo.LinkTarget is not null)
        {
            throw new VellumIntegrityException(
                $"Refusing to hash symbolic link '{fullPath}'.");
        }

        if (Directory.Exists(fullPath) || !fileInfo.Exists)
        {
            throw new VellumIntegrityException(
                $"Staged Artifact '{fullPath}' does not exist or is not a regular file.");
        }

        await using var stream = new FileStream(
            fullPath,
            FileMode.Open,
            FileAccess.Read,
            FileShare.Read,
            bufferSize: 81_920,
            useAsync: true);

        var hash = await SHA256.HashDataAsync(stream, cancellationToken);
        return Convert.ToHexStringLower(hash);
    }

    public string PublishAtomically(
        string stagedFilePath,
        string outputDirectory,
        string fileName,
        bool force)
    {
        var moved = false;
        var stagedIsSymlink = false;

        try
        {
            ValidateFileName(fileName);

            if (string.IsNullOrWhiteSpace(stagedFilePath))
            {
                throw new VellumIntegrityException("Staged Artifact path cannot be empty.");
            }

            var fullStagedPath = Path.GetFullPath(stagedFilePath);
            var stagedInfo = new FileInfo(fullStagedPath);
            if (stagedInfo.LinkTarget is not null)
            {
                stagedIsSymlink = true;
                throw new VellumIntegrityException(
                    $"Refusing to publish symbolic link '{fullStagedPath}'.");
            }

            if (Directory.Exists(fullStagedPath) || !stagedInfo.Exists)
            {
                throw new VellumIntegrityException(
                    $"Staged Artifact '{fullStagedPath}' does not exist or is not a regular file.");
            }

            if (string.IsNullOrWhiteSpace(outputDirectory))
            {
                throw new VellumUsageException("Output directory cannot be empty.");
            }

            var fullOutputDir = Path.GetFullPath(outputDirectory);
            Directory.CreateDirectory(fullOutputDir);

            var destinationPath = ResolveSafeDestinationPath(fullOutputDir, fileName);
            EnsureDestinationWritable(fullOutputDir, fileName, force);

            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(fullStagedPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            try
            {
                File.Move(fullStagedPath, destinationPath, overwrite: force);
                moved = true;
            }
            catch (IOException ex) when (!force && File.Exists(destinationPath))
            {
                throw new VellumOperationalException(
                    $"Artifact already exists at '{destinationPath}'. Re-run with --force to overwrite.",
                    ex);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                throw new VellumOperationalException(
                    $"Failed to publish Artifact to '{destinationPath}': {ex.Message}",
                    ex);
            }

            return destinationPath;
        }
        finally
        {
            if (!moved && !stagedIsSymlink && !string.IsNullOrWhiteSpace(stagedFilePath))
            {
                TryDeleteStagedFile(stagedFilePath);
            }
        }
    }

    public static void TryDeleteStagedFile(string filePath)
    {
        if (string.IsNullOrWhiteSpace(filePath))
        {
            return;
        }

        try
        {
            if (File.Exists(filePath))
            {
                File.Delete(filePath);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static int ReadAtLeastUpTo(Stream stream, Span<byte> destination)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var read = stream.Read(destination[totalRead..]);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }
}
