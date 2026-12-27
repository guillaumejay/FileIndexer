using System.Runtime.InteropServices;
using Microsoft.VisualBasic.FileIO;

namespace FileIndexer.Services;

public class WindowsTrashService : ITrashService
{
    public bool IsSupported => RuntimeInformation.IsOSPlatform(OSPlatform.Windows);

    // Only fixed drives have a recycle bin. Elsewhere (network, USB) the shell ignores
    // SendToRecycleBin and deletes permanently, without a word.
    public bool HasTrash(string path)
    {
        try
        {
            return Path.GetPathRoot(Path.GetFullPath(path)) is { Length: > 0 } root
                && !root.StartsWith(@"\\", StringComparison.Ordinal)
                && new DriveInfo(root).DriveType == DriveType.Fixed;
        }
        catch (Exception ex) when (ex is ArgumentException or IOException)
        {
            return false;
        }
    }

    public Task<OperationResult> MoveToTrashAsync(string path)
    {
        return Task.Run(() =>
        {
            try
            {
                if (Path.Exists(path) && !HasTrash(path))
                {
                    return OperationResult.Failure("Pas de corbeille sur ce lecteur : la suppression serait définitive");
                }
                if (File.Exists(path))
                {
                    FileSystem.DeleteFile(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                }
                else if (Directory.Exists(path))
                {
                    FileSystem.DeleteDirectory(path, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                }
                else
                {
                    return OperationResult.Failure("Le fichier n'existe pas");
                }
                return OperationResult.Success();
            }
            catch (Exception ex)
            {
                return OperationResult.Failure($"Impossible de supprimer : {ex.Message}");
            }
        });
    }
}
