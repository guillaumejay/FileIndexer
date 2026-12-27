using FileIndexer.Data;
using FileIndexer.Models;
using FileIndexer.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace FileIndexer.Tests;

// Exercises FileOperationsService against a real temp filesystem and an in-memory index, with a
// fake trash service. Focus: batch operations must continue past per-file failures and aggregate
// them (issue #7) instead of aborting the whole lot on the first error.
public class FileOperationsServiceTests : IDisposable
{
    private readonly string _root;
    private readonly IndexDbContext _db;
    private readonly FakeTrashService _trash;
    private int _collectionId;

    public FileOperationsServiceTests()
    {
        _root = Path.Combine(Path.GetTempPath(), "fileindexer-tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _db = new IndexDbContext(":memory:");
        _trash = new FakeTrashService();
    }

    public void Dispose()
    {
        _db.Dispose();
        try { Directory.Delete(_root, recursive: true); } catch { /* best effort */ }
    }

    // --- Conflict callbacks ------------------------------------------------------------------

    private static readonly Func<string, string, Task<ConflictResolution>> NeverConflict =
        (_, _) => Task.FromResult(ConflictResolution.KeepBoth);

    private static Func<string, string, Task<ConflictResolution>> Always(ConflictResolution r) =>
        (_, _) => Task.FromResult(r);

    // --- Helpers -----------------------------------------------------------------------------

    private FileOperationsService NewService() => new(_db, _trash, NullLogger<FileOperationsService>.Instance);

    private string Dir(string name)
    {
        var path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    private static string WriteFile(string directory, string name, string content = "x")
    {
        var path = Path.Combine(directory, name);
        File.WriteAllText(path, content);
        return path;
    }

    private async Task InitCollection()
    {
        var col = await _db.CreateCollectionAsync("test", null);
        _collectionId = col.Id;
    }

    // Index the given on-disk paths and return their ids (preserving the input order).
    private async Task<List<long>> Index(params string[] paths)
    {
        var records = paths.Select(p =>
        {
            var fi = new FileInfo(p);
            return new IndexedFile
            {
                CollectionId = _collectionId,
                Name = Path.GetFileName(p),
                Path = p,
                Directory = Path.GetDirectoryName(p)!,
                Extension = Path.GetExtension(p),
                SizeBytes = fi.Exists ? fi.Length : 0,
                CreatedAtUtc = DateTime.UtcNow,
                ModifiedAtUtc = DateTime.UtcNow,
                IndexedAtUtc = DateTime.UtcNow
            };
        }).ToList();

        await _db.UpsertFilesAsync(records);

        var all = await _db.SearchAsync("");
        return paths.Select(p => all.Files.First(f => f.Path == p).Id).ToList();
    }

    private async Task<List<IndexedFile>> AllIndexed()
    {
        var result = await _db.SearchAsync("");
        return result.Files.ToList();
    }

    // --- Copy --------------------------------------------------------------------------------

    [Fact]
    public async Task Copy_CopiesFilesToDestinationAndIndexesThem()
    {
        await InitCollection();
        var src = Dir("src");
        var dest = Dir("dest");
        var ids = await Index(WriteFile(src, "a.txt"), WriteFile(src, "b.txt"));

        var result = await NewService().CopyFilesAsync(ids, dest, NeverConflict);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.SuccessCount);
        Assert.Equal(0, result.SkippedCount);
        Assert.Empty(result.Errors);
        Assert.True(File.Exists(Path.Combine(dest, "a.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "b.txt")));
        // Originals plus the two copies are indexed.
        Assert.Equal(4, (await AllIndexed()).Count);
    }

    [Fact]
    public async Task Copy_MissingSource_IsSkippedNotFailed()
    {
        await InitCollection();
        var src = Dir("src");
        var dest = Dir("dest");
        var present = WriteFile(src, "present.txt");
        var ghost = Path.Combine(src, "ghost.txt"); // indexed but never written to disk
        var ids = await Index(present, ghost);

        var result = await NewService().CopyFilesAsync(ids, dest, NeverConflict);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.True(File.Exists(Path.Combine(dest, "present.txt")));
        Assert.False(File.Exists(Path.Combine(dest, "ghost.txt")));
    }

    [Fact]
    public async Task Copy_DestinationMissing_Fails()
    {
        await InitCollection();
        var src = Dir("src");
        var ids = await Index(WriteFile(src, "a.txt"));

        var result = await NewService().CopyFilesAsync(ids, Path.Combine(_root, "nope"), NeverConflict);

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.ErrorMessage);
    }

    [Fact]
    public async Task Copy_CancelledOnConflict_PersistsFilesCopiedBeforeCancel()
    {
        // Regression: cancelling mid-batch must still index whatever was physically copied,
        // otherwise on-disk copies become orphans unknown to the index.
        await InitCollection();
        var src = Dir("src");
        var dest = Dir("dest");
        WriteFile(dest, "clash.txt"); // pre-existing -> triggers the conflict prompt
        var ids = await Index(WriteFile(src, "keep.txt"), WriteFile(src, "clash.txt"));

        var result = await NewService().CopyFilesAsync(ids, dest, Always(ConflictResolution.Cancel));

        Assert.True(result.IsCancelled);

        // Invariant (order-independent): every NEW file in dest must have a matching index entry.
        var newDestFiles = Directory.GetFiles(dest)
            .Select(Path.GetFileName)
            .Where(n => n != "clash.txt") // the seeded conflict file was never copied
            .ToList();
        var indexedInDest = (await AllIndexed()).Count(f => f.Directory == dest);
        Assert.Equal(newDestFiles.Count, indexedInDest);
    }

    // --- Move --------------------------------------------------------------------------------

    [Fact]
    public async Task Move_MovesFilesAndUpdatesIndexPath()
    {
        await InitCollection();
        var src = Dir("src");
        var dest = Dir("dest");
        var ids = await Index(WriteFile(src, "a.txt"));

        var result = await NewService().MoveFilesAsync(ids, dest, NeverConflict);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.SuccessCount);
        Assert.False(File.Exists(Path.Combine(src, "a.txt")));
        Assert.True(File.Exists(Path.Combine(dest, "a.txt")));
        var moved = Assert.Single(await AllIndexed());
        Assert.Equal(Path.Combine(dest, "a.txt"), moved.Path);
        Assert.Equal(dest, moved.Directory);
    }

    [Fact]
    public async Task Move_MissingSource_IsSkipped()
    {
        await InitCollection();
        var src = Dir("src");
        var dest = Dir("dest");
        var ghost = Path.Combine(src, "ghost.txt");
        var ids = await Index(ghost);

        var result = await NewService().MoveFilesAsync(ids, dest, NeverConflict);

        Assert.True(result.IsSuccess);
        Assert.Equal(0, result.SuccessCount);
        Assert.Equal(1, result.SkippedCount);
    }

    // --- Delete ------------------------------------------------------------------------------

    [Fact]
    public async Task Delete_MovesToTrashAndRemovesFromIndex()
    {
        await InitCollection();
        var src = Dir("src");
        var ids = await Index(WriteFile(src, "a.txt"), WriteFile(src, "b.txt"));

        var result = await NewService().DeleteFilesAsync(ids);

        Assert.True(result.IsSuccess);
        Assert.Equal(2, result.SuccessCount);
        Assert.Equal(2, _trash.Trashed.Count);
        Assert.Empty(await AllIndexed());
    }

    [Fact]
    public async Task Delete_TrashFailureOnOneFile_ContinuesAndAggregates()
    {
        await InitCollection();
        var src = Dir("src");
        var good = WriteFile(src, "good.txt");
        var bad = WriteFile(src, "bad.txt");
        var ids = await Index(good, bad);

        // Trash rejects exactly one file; the batch must still process the other.
        _trash.FailFor = path => path == bad;

        var result = await NewService().DeleteFilesAsync(ids);

        Assert.False(result.IsSuccess);
        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(1, result.FailureCount);
        Assert.Equal(bad, result.Errors.Single().Path);
        // The good file was trashed and dropped from the index; the failed one remains.
        var remaining = Assert.Single(await AllIndexed());
        Assert.Equal(bad, remaining.Path);
    }

    [Fact]
    public async Task Delete_FileAlreadyGoneFromDisk_RemovedFromIndexAsSkipped()
    {
        await InitCollection();
        var src = Dir("src");
        var ghost = Path.Combine(src, "ghost.txt"); // indexed but absent on disk
        var ids = await Index(ghost);

        var result = await NewService().DeleteFilesAsync(ids);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal(0, result.SuccessCount);
        Assert.Empty(_trash.Trashed);
        Assert.Empty(await AllIndexed());
    }

    [Fact]
    public async Task Delete_NoMatchingFiles_Fails()
    {
        await InitCollection();

        var result = await NewService().DeleteFilesAsync(new long[] { 999 });

        Assert.False(result.IsSuccess);
        Assert.NotNull(result.ErrorMessage);
    }

    // --- Same-folder targets (data-loss regressions) -----------------------------------------

    [Fact]
    public async Task Copy_IntoOwnFolder_MakesSiblingCopyAndKeepsSource()
    {
        await InitCollection();
        var src = Dir("src");
        var file = WriteFile(src, "a.txt", "original");
        var ids = await Index(file);

        // Replace would previously delete the source itself before copying it.
        var result = await NewService().CopyFilesAsync(ids, src, Always(ConflictResolution.Replace));

        Assert.True(result.IsSuccess);
        Assert.Equal("original", File.ReadAllText(file));
        Assert.Equal("original", File.ReadAllText(Path.Combine(src, "a (1).txt")));
        Assert.Equal(2, (await AllIndexed()).Count);
    }

    [Fact]
    public async Task Move_IntoOwnFolder_IsNoOpAndKeepsSource()
    {
        await InitCollection();
        var src = Dir("src");
        var file = WriteFile(src, "a.txt", "original");
        var ids = await Index(file);

        var result = await NewService().MoveFilesAsync(ids, src, Always(ConflictResolution.Replace));

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.SkippedCount);
        Assert.Equal("original", File.ReadAllText(file));
        Assert.Equal(file, Assert.Single(await AllIndexed()).Path);
    }

    [Fact]
    public async Task Move_Replace_OverwritesTargetAndLeavesSingleIndexRow()
    {
        await InitCollection();
        var src = Dir("src");
        var dest = Dir("dest");
        var ids = await Index(WriteFile(src, "a.txt", "new"));
        var target = WriteFile(dest, "a.txt", "old");
        await Index(target);

        var result = await NewService().MoveFilesAsync(ids, dest, Always(ConflictResolution.Replace));

        Assert.True(result.IsSuccess);
        Assert.Equal("new", File.ReadAllText(target));
        Assert.Equal(target, Assert.Single(await AllIndexed()).Path);
    }

    // --- Folders -----------------------------------------------------------------------------

    // Indexes a folder and everything below it, like the scanner does.
    private async Task<long> IndexTree(string folder)
    {
        var dir = new DirectoryInfo(folder);
        var entries = new FileSystemInfo[] { dir }.Concat(dir.EnumerateFileSystemInfos("*", SearchOption.AllDirectories));
        await _db.UpsertFilesAsync(entries.Select(e => IndexedFile.FromFileSystemInfo(e, _collectionId)));
        return (await AllIndexed()).Single(f => f.Path == folder).Id;
    }

    [Fact]
    public async Task Delete_Folder_TrashesItAndDropsItsContentFromIndex()
    {
        await InitCollection();
        var folder = Dir("folder");
        WriteFile(folder, "inner.txt");
        var id = await IndexTree(folder);

        var result = await NewService().DeleteFilesAsync([id]);

        Assert.True(result.IsSuccess);
        Assert.Equal(1, result.SuccessCount);
        Assert.Equal(folder, Assert.Single(_trash.Trashed));
        Assert.Empty(await AllIndexed());
    }

    [Fact]
    public async Task Rename_Folder_RewritesDescendantPaths()
    {
        await InitCollection();
        var folder = Dir("old");
        Directory.CreateDirectory(Path.Combine(folder, "sub"));
        WriteFile(Path.Combine(folder, "sub"), "deep.txt");
        var id = await IndexTree(folder);

        var result = await NewService().RenameFileAsync(id, "new", NeverConflict);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        var renamed = Path.Combine(_root, "new");
        var deep = Path.Combine(renamed, "sub", "deep.txt");
        Assert.True(File.Exists(deep));
        var indexed = await AllIndexed();
        Assert.Equal(3, indexed.Count);
        var deepRow = indexed.Single(f => f.Name == "deep.txt");
        Assert.Equal(deep, deepRow.Path);
        Assert.Equal(Path.Combine(renamed, "sub"), deepRow.Directory);
        Assert.All(indexed, f => Assert.StartsWith(renamed, f.Path));
    }

    [Fact]
    public async Task Move_FolderIntoItself_FailsWithoutTouchingDisk()
    {
        await InitCollection();
        var folder = Dir("folder");
        var sub = Directory.CreateDirectory(Path.Combine(folder, "sub")).FullName;
        var id = await IndexTree(folder);

        var result = await NewService().MoveFilesAsync([id], sub, NeverConflict);

        Assert.False(result.IsSuccess);
        Assert.Equal(1, result.FailureCount);
        Assert.True(Directory.Exists(sub));
    }

    [Fact]
    public async Task Copy_Folder_CopiesAndIndexesContent()
    {
        await InitCollection();
        var folder = Dir("folder");
        WriteFile(folder, "inner.txt", "data");
        var dest = Dir("dest");
        var id = await IndexTree(folder);

        var result = await NewService().CopyFilesAsync([id], dest, NeverConflict);

        Assert.True(result.IsSuccess, result.ErrorMessage);
        var copied = Path.Combine(dest, "folder", "inner.txt");
        Assert.Equal("data", File.ReadAllText(copied));
        Assert.Contains(await AllIndexed(), f => f.Path == copied);
    }

    // --- Fake trash service ------------------------------------------------------------------

    // --- Collections and journal ---------------------------------------------------------------

    [Fact]
    public async Task Move_IntoAnotherCollection_MovesTheRowsThere()
    {
        var src = Dir("to-sort");
        var dest = Dir("library");
        var toSort = await _db.CreateCollectionAsync("to sort", null, paths: [src]);
        var library = await _db.CreateCollectionAsync("library", null, paths: [dest]);
        _collectionId = toSort.Id;
        var ids = await Index(WriteFile(src, "book.pdf"));

        await NewService().MoveFilesAsync(ids, dest, NeverConflict);

        var row = Assert.Single(await AllIndexed());
        Assert.Equal(Path.Combine(dest, "book.pdf"), row.Path);
        Assert.Equal(library.Id, row.CollectionId);
    }

    [Fact]
    public async Task Move_OutOfEveryCollection_DropsTheRows()
    {
        var src = Dir("to-sort");
        var outside = Dir("elsewhere");
        _collectionId = (await _db.CreateCollectionAsync("to sort", null, paths: [src])).Id;
        var ids = await Index(WriteFile(src, "book.pdf"));

        await NewService().MoveFilesAsync(ids, outside, NeverConflict);

        Assert.True(File.Exists(Path.Combine(outside, "book.pdf")));
        Assert.Empty(await AllIndexed());
    }

    [Fact]
    public async Task Journal_RecordsEveryMoveRenameAndDelete()
    {
        await InitCollection();
        var src = Dir("src");
        var dest = Dir("dest");
        var journal = new IndexOperationJournal(_db, NullLogger<IndexOperationJournal>.Instance);
        var service = new FileOperationsService(_db, _trash, NullLogger<FileOperationsService>.Instance, journal);
        var ids = await Index(WriteFile(src, "a.txt"), WriteFile(src, "b.txt"), WriteFile(src, "locked.txt"));
        _trash.FailFor = p => p.EndsWith("locked.txt");

        await service.MoveFilesAsync([ids[0]], dest, NeverConflict);
        await service.RenameFileAsync(ids[0], "c.txt", NeverConflict);
        await service.DeleteFilesAsync([ids[1], ids[2]]);

        Assert.Equal(
            [new OperationCount("delete", 1, 1), new OperationCount("move", 1, 0), new OperationCount("rename", 1, 0)],
            await _db.GetOperationCountsAsync());
        Assert.Empty(await _db.GetOperationCountsAsync(DateTime.UtcNow.AddMinutes(1)));
    }

    // --- Data-loss regressions ---------------------------------------------------------------

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Replace_FolderHoldingTheSource_IsRefused(bool move)
    {
        await InitCollection();
        var outer = Dir("Foo");
        var inner = Dir(Path.Combine("Foo", "Foo"));
        WriteFile(inner, "a.txt");
        var id = await IndexTree(inner);
        var replace = Always(ConflictResolution.Replace);

        var result = move
            ? await NewService().MoveFilesAsync([id], _root, replace)
            : await NewService().CopyFilesAsync([id], _root, replace);

        Assert.False(result.IsSuccess);
        Assert.Empty(_trash.Trashed);
        Assert.True(File.Exists(Path.Combine(outer, "Foo", "a.txt")));
    }

    [Theory]
    [InlineData("..")]
    [InlineData(".")]
    public async Task Rename_ToRelativeName_IsRefused(string newName)
    {
        await InitCollection();
        var folder = Dir(Path.Combine("a", "b"));
        var id = await IndexTree(folder);

        var result = await NewService().RenameFileAsync(id, newName, Always(ConflictResolution.Replace));

        Assert.False(result.IsSuccess);
        Assert.Empty(_trash.Trashed);
        Assert.True(Directory.Exists(folder));
    }

    [Fact]
    public async Task Delete_WithoutTrash_NeedsExplicitConsent()
    {
        await InitCollection();
        _trash.HasTrashFor = _ => false;
        var folder = Dir("folder");
        var readOnly = WriteFile(folder, "inner.txt");
        File.SetAttributes(readOnly, FileAttributes.ReadOnly);
        var id = await IndexTree(folder);

        var refused = await NewService().DeleteFilesAsync([id]);
        Assert.False(refused.IsSuccess);
        Assert.True(File.Exists(readOnly));

        var agreed = await NewService().DeleteFilesAsync([id], allowPermanent: true);
        Assert.True(agreed.IsSuccess, agreed.ErrorMessage);
        Assert.False(Directory.Exists(folder));
        Assert.Empty(_trash.Trashed);
        Assert.Empty(await AllIndexed());
    }

    [Fact]
    public async Task Delete_AllowPermanent_StillUsesTheTrashWhenThereIsOne()
    {
        await InitCollection();
        var file = WriteFile(Dir("src"), "a.txt");
        var ids = await Index(file);

        await NewService().DeleteFilesAsync(ids, allowPermanent: true);

        Assert.Equal(file, Assert.Single(_trash.Trashed));
    }

    [Fact]
    public async Task CleanEmptyFolders_KeepsRootToolFoldersAndExcluded()
    {
        var empty = Dir(Path.Combine("lib", "empty", "nested"));
        var refs = Dir(Path.Combine("lib", "repo", ".git", "refs", "heads"));
        var bare = Dir(Path.Combine("lib", "bare.git", "refs"));
        var excluded = Dir(Path.Combine("lib", "skipme"));
        var emptyRoot = Dir("emptyroot");

        var result = await NewService().CleanEmptyFoldersAsync([Path.Combine(_root, "lib"), emptyRoot], ["skipme"]);

        Assert.Equal([empty, Path.GetDirectoryName(empty)!], result.DeletedFolders);
        Assert.Equal(0, result.ErrorCount);
        Assert.All([refs, bare, excluded, emptyRoot], d => Assert.True(Directory.Exists(d), d));
    }

    [WindowsOnlyFact]
    public async Task Move_FolderWithFileInUse_LeavesTheSourceWhole()
    {
        await InitCollection();
        var folder = Dir("busy");
        WriteFile(folder, "1.txt");
        var locked = WriteFile(folder, "2.txt");
        var dest = Dir("dest");
        var id = await IndexTree(folder);

        using (new FileStream(locked, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            var result = await NewService().MoveFilesAsync([id], dest, NeverConflict);
            Assert.False(result.IsSuccess);
        }

        Assert.Equal(2, Directory.GetFiles(folder).Length);
        Assert.Empty(Directory.GetFileSystemEntries(dest));
    }

    [Fact]
    public async Task Copy_IsIndexedWhereItLands()
    {
        var (src, library, outside) = (Dir("src"), Dir("library"), Dir("outside"));
        _collectionId = (await _db.CreateCollectionAsync("src", null, paths: [src])).Id;
        var libraryId = (await _db.CreateCollectionAsync("library", null, paths: [library])).Id;
        var ids = await Index(WriteFile(src, "a.txt"));

        await NewService().CopyFilesAsync(ids, library, NeverConflict);
        await NewService().CopyFilesAsync(ids, outside, NeverConflict);

        Assert.Equal(libraryId, (await _db.GetFileByPathAsync(Path.Combine(library, "a.txt")))?.CollectionId);
        Assert.Null(await _db.GetFileByPathAsync(Path.Combine(outside, "a.txt")));
    }

    private sealed class FakeTrashService : ITrashService
    {
        public Func<string, bool> HasTrashFor { get; set; } = _ => true;
        public bool HasTrash(string path) => HasTrashFor(path);
        public List<string> Trashed { get; } = new();
        public Func<string, bool>? FailFor { get; set; }
        public bool IsSupported => true;

        public Task<OperationResult> MoveToTrashAsync(string path)
        {
            if (FailFor?.Invoke(path) == true || !HasTrash(path))
            {
                return Task.FromResult(OperationResult.Failure($"trash refused {path}"));
            }
            Trashed.Add(path);
            // Behave like a real trash: the item leaves its original location.
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
            else if (File.Exists(path)) File.Delete(path);
            return Task.FromResult(OperationResult.Success());
        }
    }
}
