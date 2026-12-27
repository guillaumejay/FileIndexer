namespace FileIndexer.Services;

public interface ITrashService
{
    Task<OperationResult> MoveToTrashAsync(string path);
    bool IsSupported { get; }

    // False when deleting this path could only be permanent (e.g. a network drive on Windows).
    // MoveToTrashAsync must then fail rather than destroy the item.
    bool HasTrash(string path) => true;
}

public static class TrashServices
{
    public static ITrashService ForCurrentPlatform() =>
        OperatingSystem.IsWindows() ? new WindowsTrashService()
        : OperatingSystem.IsMacOS() || OperatingSystem.IsMacCatalyst() ? new MacTrashService()
        : new LinuxTrashService();
}
