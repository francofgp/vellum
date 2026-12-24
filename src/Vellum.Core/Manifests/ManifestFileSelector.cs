using System.Globalization;
using Vellum.Core.Abstractions;

namespace Vellum.Core.Manifests;

public static class ManifestFileSelector
{
    public static TorrentFileSelection ParseSelectionArgument(string? rawFileArgument)
    {
        if (string.IsNullOrWhiteSpace(rawFileArgument))
        {
            return new TorrentFileSelection(null, null);
        }

        var trimmed = rawFileArgument.Trim();
        if (int.TryParse(trimmed, NumberStyles.Integer, CultureInfo.InvariantCulture, out var index))
        {
            return new TorrentFileSelection(index, null);
        }

        return new TorrentFileSelection(null, trimmed);
    }

    public static ManifestFileEntry Select(TorrentManifest manifest, TorrentFileSelection selection)
    {
        ArgumentNullException.ThrowIfNull(manifest);
        ArgumentNullException.ThrowIfNull(selection);

        if (manifest.Files.Count == 0)
        {
            throw new VellumIntegrityException($"Manifest '{manifest.Name}' contains no files.");
        }

        var hasIndex = selection.FileIndex.HasValue;
        var hasName = !string.IsNullOrWhiteSpace(selection.FileName);

        if (hasIndex && hasName)
        {
            throw new VellumUsageException("Specify either a file index or a file name, not both.");
        }

        if (hasIndex)
        {
            var index = selection.FileIndex!.Value;
            if (index < 0 || index >= manifest.Files.Count)
            {
                throw new VellumUsageException(
                    string.Format(
                        CultureInfo.InvariantCulture,
                        "File index {0} is out of range for Manifest '{1}' ({2} file(s); valid indices: 0..{3}).",
                        index,
                        manifest.Name,
                        manifest.Files.Count,
                        manifest.Files.Count - 1));
            }

            return manifest.Files[index];
        }

        if (hasName)
        {
            return SelectByName(manifest, selection.FileName!.Trim());
        }

        if (manifest.Files.Count == 1)
        {
            return manifest.Files[0];
        }

        var firstFile = manifest.Files[0];
        throw new VellumUsageException(
            string.Format(
                CultureInfo.InvariantCulture,
                "Manifest '{0}' contains {1} files. Select one Artifact with --file <index|name> (for example --file 0 or --file \"{2}\"), or inspect available files with 'vellum manifest inspect'.",
                manifest.Name,
                manifest.Files.Count,
                firstFile.RelativePath));
    }

    public static string ExtractLeafFileName(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new VellumIntegrityException("Manifest file relative path cannot be empty.");
        }

        var normalized = relativePath.Replace('\\', '/');
        var slashIndex = normalized.LastIndexOf('/');
        var leaf = slashIndex >= 0 ? normalized[(slashIndex + 1)..] : normalized;
        if (string.IsNullOrWhiteSpace(leaf))
        {
            throw new VellumIntegrityException(
                $"Manifest file path '{relativePath}' does not contain a valid file name.");
        }

        return leaf;
    }

    private static ManifestFileEntry SelectByName(TorrentManifest manifest, string rawName)
    {
        var normalizedQuery = rawName.Replace('\\', '/').Trim();
        if (normalizedQuery.StartsWith("./", StringComparison.Ordinal))
        {
            normalizedQuery = normalizedQuery[2..];
        }

        if (string.IsNullOrWhiteSpace(normalizedQuery))
        {
            throw new VellumUsageException("File name selection cannot be empty.");
        }

        // 1. Exact relative path match (case-sensitive first, then case-insensitive if unique).
        var exactOrdinal = manifest.Files
            .Where(f => string.Equals(f.RelativePath, normalizedQuery, StringComparison.Ordinal))
            .ToList();
        if (exactOrdinal.Count == 1)
        {
            return exactOrdinal[0];
        }

        var exactIgnoreCase = manifest.Files
            .Where(f => string.Equals(f.RelativePath, normalizedQuery, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (exactIgnoreCase.Count == 1)
        {
            return exactIgnoreCase[0];
        }

        if (exactIgnoreCase.Count > 1)
        {
            throw CreateAmbiguousSelectionException(manifest, rawName, exactIgnoreCase);
        }

        // 2. Unique leaf filename match when query has no directory separator.
        if (!normalizedQuery.Contains('/', StringComparison.Ordinal))
        {
            var leafOrdinal = manifest.Files
                .Where(f => string.Equals(ExtractLeafFileName(f.RelativePath), normalizedQuery, StringComparison.Ordinal))
                .ToList();
            if (leafOrdinal.Count == 1)
            {
                return leafOrdinal[0];
            }

            if (leafOrdinal.Count > 1)
            {
                throw CreateAmbiguousSelectionException(manifest, rawName, leafOrdinal);
            }

            var leafIgnoreCase = manifest.Files
                .Where(f => string.Equals(ExtractLeafFileName(f.RelativePath), normalizedQuery, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (leafIgnoreCase.Count == 1)
            {
                return leafIgnoreCase[0];
            }

            if (leafIgnoreCase.Count > 1)
            {
                throw CreateAmbiguousSelectionException(manifest, rawName, leafIgnoreCase);
            }
        }

        throw new VellumUsageException(
            $"File '{rawName}' was not found in Manifest '{manifest.Name}'. Inspect available files with 'vellum manifest inspect'.");
    }

    private static VellumUsageException CreateAmbiguousSelectionException(
        TorrentManifest manifest,
        string rawName,
        IReadOnlyList<ManifestFileEntry> matches)
    {
        var candidates = string.Join(
            ", ",
            matches.Take(5).Select(static m => string.Create(CultureInfo.InvariantCulture, $"[{m.Index}] {m.RelativePath}")));

        return new VellumUsageException(
            $"File name '{rawName}' is ambiguous in Manifest '{manifest.Name}' (matches: {candidates}). Pass an exact relative path or --file <index>.");
    }
}
