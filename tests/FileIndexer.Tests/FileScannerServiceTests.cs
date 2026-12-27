using FileIndexer.Data;
using FileIndexer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace FileIndexer.Tests;

// Drives FileScannerService against a real temp directory tree and an in-memory index.
// Covers full vs incremental scans, directory-name exclusions, and the guard/edge paths.
public class FileScannerServiceTests : IDisposable
{
    private readonly string _root;
    private readonly IndexDbContext _db;
    private int _collectionId;

    public FileScannerServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "fi-scanner-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _db = new IndexDbContext(":memory:");
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // --- Helpers -----------------------------------------------------------------------------

    private FileScannerService NewScanner() => new(_db, NullLogger<FileScannerService>.Instance);

    private async Task InitCollection()
    {
        var col = await _db.CreateCollectionAsync("test", null);
        _collectionId = col.Id;
    }

    // Writes a file at a path relative to the temp root, creating intermediate dirs.
    private string Write(string relativePath, string content = "x")
    {
        var full = Path.Combine(_root, relativePath);
        Directory.CreateDirectory(Path.GetDirectoryName(full)!);
        File.WriteAllText(full, content);
        return full;
    }

    // Number of indexed (non-directory) files whose name matches the FTS query.
    private async Task<int> CountFiles(string query)
    {
        var result = await _db.SearchAsync(query);
        return result.Files.Count(f => !f.IsDirectory);
    }

    // --- Full scan ---------------------------------------------------------------------------

    [Fact]
    public async Task FullScan_IndexesAllFilesIncludingSubdirectories()
    {
        await InitCollection();
        Write("alpha.txt");
        Write("bravo.txt");
        Write(Path.Combine("nested", "charlie.txt"));

        var progress = await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });

        Assert.True(progress.IsComplete);
        Assert.False(progress.IsRunning);
        Assert.Equal(1, await CountFiles("alpha"));
        Assert.Equal(1, await CountFiles("bravo"));
        Assert.Equal(1, await CountFiles("charlie"));
    }

    [Fact]
    public async Task FullScan_NonIncremental_ClearsPreviousEntries()
    {
        await InitCollection();
        Write("alpha.txt");
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });
        Assert.Equal(1, await CountFiles("alpha"));

        // Replace the content of the collection on disk and rescan from scratch.
        File.Delete(Path.Combine(_root, "alpha.txt"));
        Write("beta.txt");

        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });

        Assert.Equal(0, await CountFiles("alpha")); // cleared and gone from disk
        Assert.Equal(1, await CountFiles("beta"));
    }

    // --- Exclusions --------------------------------------------------------------------------

    [Fact]
    public async Task Scan_ExcludedDirectory_IsSkipped()
    {
        await InitCollection();
        Write("rootfile.txt");
        Write(Path.Combine("keep", "kept.txt"));
        Write(Path.Combine("node_modules", "ignored.txt"));

        await NewScanner().ScanCollectionAsync(
            _collectionId, new[] { _root }, excludedDirectories: new[] { "node_modules" });

        Assert.Equal(1, await CountFiles("rootfile"));
        Assert.Equal(1, await CountFiles("kept"));
        Assert.Equal(0, await CountFiles("ignored")); // inside the excluded directory
    }

    // --- Incremental scan --------------------------------------------------------------------

    [Fact]
    public async Task IncrementalScan_SkipsUnchangedAndAddsNewFiles()
    {
        await InitCollection();
        Write("alpha.txt");
        Write("bravo.txt");
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });

        // Add a new file, then rescan incrementally.
        Write("charlie.txt");
        var progress = await NewScanner().ScanCollectionAsync(
            _collectionId, new[] { _root }, incrementalScan: true);

        Assert.True(progress.IsComplete);
        Assert.Equal(1, await CountFiles("charlie")); // newly indexed
        // Unchanged files were skipped, not duplicated.
        Assert.Equal(1, await CountFiles("alpha"));
        Assert.Equal(1, await CountFiles("bravo"));
    }

    [Fact]
    public async Task IncrementalScan_UpdatesModifiedAndPurgesDeleted_WithoutDuplicates()
    {
        await InitCollection();
        var alpha = Write("alpha.txt", "v1");
        Write("bravo.txt");
        Write(Path.Combine("nested", "charlie.txt"));
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });
        var before = (await _db.SearchAsync("")).TotalCount;

        File.WriteAllText(alpha, "version 2");
        File.SetLastWriteTimeUtc(alpha, DateTime.UtcNow.AddMinutes(1));
        File.Delete(Path.Combine(_root, "bravo.txt"));

        var progress = await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root }, incrementalScan: true);

        // Folders and the edited file are refreshed in place, the deleted file is gone.
        Assert.Equal(before - 1, (await _db.SearchAsync("")).TotalCount);
        Assert.Equal(1, progress.FilesRemoved);
        var alphaRow = Assert.Single((await _db.SearchAsync("alpha")).Files);
        Assert.Equal("version 2".Length, alphaRow.SizeBytes);
        Assert.Equal(0, await CountFiles("bravo"));
    }

    [Fact]
    public async Task SubtreeScan_UpdatesThatFolderAndLeavesTheRestAlone()
    {
        await InitCollection();
        Write(Path.Combine("a", "alpha.txt"));
        Write(Path.Combine("b", "bravo.txt"));
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });

        Write(Path.Combine("a", "charlie.txt"));
        File.Delete(Path.Combine(_root, "a", "alpha.txt"));
        File.Delete(Path.Combine(_root, "b", "bravo.txt"));
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root }, incrementalScan: true,
            subtree: Path.Combine(_root, "a"));

        Assert.Equal(1, await CountFiles("charlie"));
        Assert.Equal(0, await CountFiles("alpha"));
        Assert.Equal(1, await CountFiles("bravo")); // outside the subtree: not checked, not purged
        Assert.Single((await _db.SearchAsync("")).Files, f => f.Path == Path.Combine(_root, "a"));
    }

    [WindowsOnlyFact]
    public async Task SubtreeScan_TypedInAnotherCase_DoesNotDuplicateRows()
    {
        await InitCollection();
        Write(Path.Combine("Folder", "alpha.txt"));
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });

        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root }, incrementalScan: false,
            subtree: Path.Combine(_root, "FOLDER"));

        Assert.Single((await _db.SearchAsync("alpha")).Files);
    }

    [Fact]
    public async Task SubtreeScan_OfDeletedFolder_RemovesItFromTheIndex()
    {
        await InitCollection();
        Write(Path.Combine("a", "sub", "alpha.txt"));
        Write("bravo.txt");
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });

        Directory.Delete(Path.Combine(_root, "a"), recursive: true);
        var progress = await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root }, incrementalScan: true,
            subtree: Path.Combine(_root, "a", "sub"));

        Assert.Equal(2, progress.FilesRemoved);
        Assert.Equal(0, await CountFiles("alpha"));
        Assert.Equal(1, await CountFiles("bravo"));
    }

    [Fact]
    public async Task SubtreeScan_WithRootOffline_KeepsItsIndexedEntries()
    {
        await InitCollection();
        var nas = Path.Combine(_root, "nas");
        Write(Path.Combine("nas", "a", "keepme.txt"));
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { nas });

        Directory.Move(nas, nas + "-unplugged");
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { nas }, subtree: Path.Combine(nas, "a"));

        Assert.Equal(1, await CountFiles("keepme"));
    }

    [Fact]
    public async Task SubtreeScan_InsideExcludedFolder_Throws()
    {
        await InitCollection();
        Write(Path.Combine("node_modules", "m", "x.js"));

        await Assert.ThrowsAsync<ArgumentException>(() => NewScanner().ScanCollectionAsync(
            _collectionId, new[] { _root }, excludedDirectories: ["node_modules"], subtree: Path.Combine(_root, "node_modules", "m")));
    }

    // Junctions: unlike symlinks, they need no privilege on Windows.
    [WindowsOnlyFact]
    public async Task Scan_FollowsLinksButNotLoops()
    {
        await InitCollection();
        var library = Path.Combine(_root, "library");
        var elsewhere = Path.Combine(_root, "elsewhere");
        Write(Path.Combine("library", "alpha.txt"));
        Write(Path.Combine("elsewhere", "bravo.txt"));
        Junction(Path.Combine(library, "loop"), library);
        Junction(Path.Combine(library, "linked"), elsewhere);
        Junction(Path.Combine(elsewhere, "back"), library);
        try
        {
            var progress = await NewScanner().ScanCollectionAsync(_collectionId, new[] { library });

            Assert.Equal(4, progress.FilesScanned); // library, alpha.txt, linked, linked/bravo.txt
            Assert.Equal(1, await CountFiles("alpha"));
            Assert.Equal(1, await CountFiles("bravo"));
        }
        finally
        {
            Directory.Delete(Path.Combine(library, "loop"));
            Directory.Delete(Path.Combine(library, "linked"));
            Directory.Delete(Path.Combine(elsewhere, "back"));
        }
    }

    private static void Junction(string link, string target)
    {
        using var process = System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(
            "cmd", $"/c mklink /J \"{link}\" \"{target}\"") { RedirectStandardOutput = true, UseShellExecute = false })!;
        process.WaitForExit();
        Assert.Equal(0, process.ExitCode);
    }

    [Fact]
    public async Task Scan_FindsAccentsTypedInDecomposedForm()
    {
        await InitCollection();
        Write("\u00e9t\u00e9.txt");
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { _root });

        Assert.Equal(1, await CountFiles("e\u0301te\u0301"));
    }

    [Fact]
    public async Task SubtreeScan_OutsideTheRoots_Throws()
    {
        await InitCollection();
        await Assert.ThrowsAsync<ArgumentException>(() => NewScanner().ScanCollectionAsync(
            _collectionId, new[] { Path.Combine(_root, "a") }, subtree: Path.Combine(_root, "b")));
    }

    [Fact]
    public async Task Scan_ExcludedDirectory_PrunesWholeSubtree()
    {
        await InitCollection();
        Write(Path.Combine("__MACOSX", "sub", "deep.txt"));

        await NewScanner().ScanCollectionAsync(
            _collectionId, new[] { _root }, excludedDirectories: new[] { "__MACOSX" });

        Assert.Equal(0, await CountFiles("deep"));
        Assert.Empty((await _db.SearchAsync("sub")).Files);
    }

    [Fact]
    public async Task Rescan_WithRootOffline_KeepsItsIndexedEntries()
    {
        await InitCollection();
        var offline = Path.Combine(_root, "nas");
        Directory.CreateDirectory(offline);
        File.WriteAllText(Path.Combine(offline, "keepme.txt"), "x");
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { offline });

        Directory.Move(offline, offline + "-unplugged");
        await NewScanner().ScanCollectionAsync(_collectionId, new[] { offline });

        Assert.Equal(1, await CountFiles("keepme"));
    }

    [Fact]
    public async Task Scan_WhenIndexWriteFails_ThrowsInsteadOfHanging()
    {
        // No collection 999: every upsert violates the foreign key, so the writer fails while
        // producers are still filling a tiny channel. Previously this deadlocked forever.
        for (var i = 0; i < 50; i++) Write($"file{i}.txt");
        var scanner = NewScanner();
        scanner.BatchSize = 1;

        var scan = scanner.ScanCollectionAsync(999, new[] { _root });

        await Assert.ThrowsAsync<Microsoft.Data.Sqlite.SqliteException>(() => scan.WaitAsync(TimeSpan.FromSeconds(30)));
        Assert.False(scanner.IsRunning);
    }

    // --- Guards / edge cases -----------------------------------------------------------------

    [Fact]
    public async Task Scan_NoPaths_Throws()
    {
        await InitCollection();
        var scanner = NewScanner();

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => scanner.ScanCollectionAsync(_collectionId, Array.Empty<string>()));
    }

    [Fact]
    public async Task Scan_NonExistentPath_CompletesWithoutIndexing()
    {
        await InitCollection();
        var missing = Path.Combine(_root, "does-not-exist");

        var progress = await NewScanner().ScanCollectionAsync(_collectionId, new[] { missing });

        Assert.True(progress.IsComplete);
        Assert.Equal(0, (await _db.SearchAsync("")).TotalCount);
    }
}
