namespace Ips.Modbus.Client.Core.Observability;

/// <summary>
/// Thin file-system seam used by <see cref="RollingFileLoggerProvider"/> so mid-stream disk errors
/// and backpressure can be tested deterministically offline.
/// </summary>
public interface IRollingFileSystem
{
    void EnsureDirectory(string directoryPath);

    Stream OpenAppend(string path);

    long GetFileLength(string path);

    bool Exists(string path);

    void MoveOverwrite(string sourcePath, string destinationPath);

    void DeleteIfExists(string path);
}

/// <summary>
/// Default physical file-system implementation for <see cref="IRollingFileSystem"/>.
/// </summary>
public sealed class PhysicalRollingFileSystem : IRollingFileSystem
{
    public void EnsureDirectory(string directoryPath)
    {
        if (!string.IsNullOrEmpty(directoryPath))
        {
            Directory.CreateDirectory(directoryPath);
        }
    }

    public Stream OpenAppend(string path) =>
        new FileStream(path, FileMode.Append, FileAccess.Write, FileShare.ReadWrite | FileShare.Delete);

    public long GetFileLength(string path)
    {
        var info = new FileInfo(path);
        return info.Exists ? info.Length : 0;
    }

    public bool Exists(string path) => File.Exists(path);

    public void MoveOverwrite(string sourcePath, string destinationPath) =>
        File.Move(sourcePath, destinationPath, overwrite: true);

    public void DeleteIfExists(string path)
    {
        if (File.Exists(path))
        {
            File.Delete(path);
        }
    }
}
