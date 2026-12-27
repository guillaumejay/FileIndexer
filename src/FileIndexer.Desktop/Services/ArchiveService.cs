using System.Formats.Tar;
using System.IO.Compression;
using Microsoft.Extensions.Logging;
using SharpCompress.Archives;
using SharpCompress.Common;
using SharpCompress.Compressors.BZip2;
using SharpCompress.Compressors.Xz;

namespace FileIndexer.Services;

public class ArchiveService
{
    // Lower-case, as stored in the index (also used as the "Archives" search filter).
    // .tar.gz and friends are covered by their last extension.
    public static readonly IReadOnlySet<string> Extensions = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
    {
        ".zip", ".rar", ".7z", ".tar", ".gz", ".bz2", ".xz", ".tgz", ".tbz2", ".txz"
    };

    private readonly ILogger<ArchiveService> _logger;

    public ArchiveService(ILogger<ArchiveService> logger)
    {
        _logger = logger;
    }

    public static bool IsArchive(string fileName) => Extensions.Contains(Path.GetExtension(fileName));

    public async Task<ArchiveExtractResult> ExtractSmartAsync(string archivePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(archivePath))
        {
            _logger.LogWarning("Extraction skipped: archive does not exist: {Path}", archivePath);
            return ArchiveExtractResult.Failure("Le fichier archive n'existe pas");
        }

        var archiveDir = Path.GetDirectoryName(archivePath)!;
        var archiveNameWithoutExt = GetArchiveNameWithoutExtension(archivePath);

        try
        {
            _logger.LogInformation("Extracting archive {Path}", archivePath);
            return await Task.Run(() =>
            {
                var keys = ReadEntries(archivePath).Select(e => (e.Key, e.IsDirectory)).ToList();

                if (keys.All(e => e.IsDirectory))
                {
                    _logger.LogWarning("Archive is empty: {Path}", archivePath);
                    return ArchiveExtractResult.Failure("L'archive est vide");
                }

                // Analyze root level structure
                var singleRootFolder = GetSingleRootFolder(keys.Select(e => e.Key));
                string extractDir;

                if (singleRootFolder != null && !Path.Exists(Path.Combine(archiveDir, singleRootFolder)))
                {
                    // Extract at the same level as the archive (the single root folder acts as container).
                    // Only when that folder does not exist yet: never overwrite an existing one.
                    extractDir = archiveDir;
                }
                else
                {
                    // Create a folder named after the archive
                    extractDir = Path.Combine(archiveDir, archiveNameWithoutExt);
                    if (Path.Exists(extractDir))
                    {
                        extractDir = Path.Combine(archiveDir, PathHelper.GenerateUniqueName(archiveDir, archiveNameWithoutExt, isDirectory: true));
                    }
                    Directory.CreateDirectory(extractDir);
                }

                var extractedFiles = new List<string>();

                foreach (var entry in ReadEntries(archivePath))
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    if (entry.IsDirectory)
                        continue;

                    // Security: prevent path traversal. Resolve the entry against the extraction
                    // dir and require it to stay strictly inside (a sibling like "extract-evil"
                    // does not count as inside "extract").
                    var fullDest = Path.GetFullPath(Path.Combine(extractDir, entry.Key));
                    if (!PathHelper.IsStrictlyUnder(fullDest, Path.GetFullPath(extractDir)))
                    {
                        _logger.LogWarning(
                            "Skipped archive entry escaping the extraction directory (path traversal): {Entry} in {Archive}",
                            entry.Key, archivePath);
                        continue;
                    }

                    var destDir = Path.GetDirectoryName(fullDest);
                    if (destDir != null && !Directory.Exists(destDir))
                        Directory.CreateDirectory(destDir);

                    // Write to the already-validated path instead of WriteToDirectory, which would
                    // re-resolve entry.Key itself and bypass the check above.
                    entry.WriteTo(fullDest);

                    extractedFiles.Add(fullDest);
                }

                _logger.LogInformation(
                    "Extracted {Count} file(s) from {Archive} into {Directory}",
                    extractedFiles.Count, archivePath, extractDir);

                return new ArchiveExtractResult
                {
                    IsSuccess = true,
                    ExtractedDirectory = extractDir,
                    ExtractedFiles = extractedFiles,
                    FileCount = extractedFiles.Count
                };
            }, cancellationToken);
        }
        catch (OperationCanceledException)
        {
            _logger.LogInformation("Extraction cancelled: {Path}", archivePath);
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to extract archive {Path}", archivePath);
            return ArchiveExtractResult.Failure($"Erreur lors de l'extraction : {ex.Message}");
        }
    }

    // WriteTo is only valid while the entry is the current one of the enumeration.
    private readonly record struct ArchiveItem(string Key, bool IsDirectory, Action<string> WriteTo);

    private IEnumerable<ArchiveItem> ReadEntries(string archivePath)
    {
        // Tars go through .NET's reader: SharpCompress does not see through the compression, and
        // extracts PAX metadata as if they were files.
        if (IsTar(archivePath)) return ReadTarEntries(archivePath);

        return IsCompressedStream(archivePath)
            ? [new ArchiveItem(GetArchiveNameWithoutExtension(archivePath), false, path => DecompressTo(archivePath, path))]
            : ReadArchiveEntries(archivePath);
    }

    private static IEnumerable<ArchiveItem> ReadArchiveEntries(string archivePath)
    {
        var options = new ExtractionOptions { Overwrite = true };
        using var archive = ArchiveFactory.Open(archivePath);
        foreach (var entry in archive.Entries)
        {
            yield return new ArchiveItem(entry.Key ?? "", entry.IsDirectory, path => entry.WriteToFile(path, options));
        }
    }

    private IEnumerable<ArchiveItem> ReadTarEntries(string archivePath)
    {
        using var file = File.OpenRead(archivePath);
        using var stream = Decompress(file, archivePath);
        using var reader = new TarReader(stream);
        while (reader.GetNextEntry() is { } entry)
        {
            switch (entry.EntryType)
            {
                case TarEntryType.Directory:
                case TarEntryType.RegularFile or TarEntryType.V7RegularFile or TarEntryType.ContiguousFile:
                    yield return new ArchiveItem(entry.Name, entry.EntryType == TarEntryType.Directory,
                        path => entry.ExtractToFile(path, overwrite: true));
                    break;
                case TarEntryType.GlobalExtendedAttributes:
                    break;
                default:
                    // Links could lead outside the extraction folder.
                    _logger.LogWarning("Skipped {Type} entry {Entry} in {Archive}", entry.EntryType, entry.Name, archivePath);
                    break;
            }
        }
    }

    private static bool IsTar(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".tar" or ".tgz" or ".tbz2" or ".txz"
        || (IsCompressedStream(path) && Path.GetExtension(Path.GetFileNameWithoutExtension(path)).Equals(".tar", StringComparison.OrdinalIgnoreCase));

    private static bool IsCompressedStream(string path) =>
        Path.GetExtension(path).ToLowerInvariant() is ".gz" or ".bz2" or ".xz";

    // The content once decompressed (as is for a plain .tar). The caller disposes file as well:
    // XZStream leaves it open.
    private static Stream Decompress(Stream file, string path) => Path.GetExtension(path).ToLowerInvariant() switch
    {
        ".gz" or ".tgz" => new GZipStream(file, CompressionMode.Decompress),
        ".bz2" or ".tbz2" => new BZip2Stream(file, SharpCompress.Compressors.CompressionMode.Decompress, true),
        ".xz" or ".txz" => new XZStream(file),
        _ => file
    };

    private static void DecompressTo(string archivePath, string destination)
    {
        using var file = File.OpenRead(archivePath);
        using var source = Decompress(file, archivePath);
        using var target = File.Create(destination);
        source.CopyTo(target);
    }

    // Name of the only top-level folder when every entry lives under it, otherwise null.
    private static string? GetSingleRootFolder(IEnumerable<string> entryKeys)
    {
        var keys = entryKeys.Select(k => k.Replace('\\', '/').TrimStart('/')).Where(k => k.Length > 0).ToList();
        var rootEntries = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (var key in keys)
        {
            var firstSegment = key.Split('/')[0];
            rootEntries.Add(firstSegment);

            if (rootEntries.Count > 1)
                return null;
        }

        // Single root and it must be a directory (has entries inside it)
        if (rootEntries.Count == 1)
        {
            var root = rootEntries.First();
            var isFolder = keys.Any(k => k.StartsWith(root + "/", StringComparison.OrdinalIgnoreCase));
            return isFolder ? root : null;
        }

        return null;
    }

    private static string GetArchiveNameWithoutExtension(string path)
    {
        var fileName = Path.GetFileName(path);

        // Handle .tar.gz, .tar.bz2, .tar.xz
        var doubleExtensions = new[] { ".tar.gz", ".tar.bz2", ".tar.xz" };
        foreach (var ext in doubleExtensions)
        {
            if (fileName.EndsWith(ext, StringComparison.OrdinalIgnoreCase))
                return fileName[..^ext.Length];
        }

        return Path.GetFileNameWithoutExtension(fileName);
    }
}

public class ArchiveExtractResult
{
    public bool IsSuccess { get; init; }
    public string? ErrorMessage { get; init; }
    public string? ExtractedDirectory { get; init; }
    public List<string> ExtractedFiles { get; init; } = new();
    public int FileCount { get; init; }

    public static ArchiveExtractResult Failure(string message) => new() { IsSuccess = false, ErrorMessage = message };
}
