using Modules.System.FileStorage.Application.Abstraction.Interfaces;

namespace Modules.System.FileStorage.Infrastructure.Services
{
    public class TempFileWorkspace : ITempFileWorkspace
    {
        public string CreateWorkspace(Guid mediaId)
        {
            // Create a unique attempt directory even for concurrent/retried jobs
            // processing the same media. On Unix the runtime creates this
            // temporary directory with owner-only permissions.
            return Directory.CreateTempSubdirectory($"eramesh-media-{mediaId:N}-").FullName;
        }

        public string GetFilePath(string workspace, string fileName)
        {
            // The caller supplies a leaf name, never a path. Reject separators
            // on both platforms, including Windows separators on Linux.
            if (string.IsNullOrWhiteSpace(fileName) ||
                fileName is "." or ".." ||
                fileName.Contains('/') || fileName.Contains('\\') ||
                fileName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
                Path.IsPathRooted(fileName))
                throw new ArgumentException("Expected a file name, not a path.", nameof(fileName));

            return Path.Combine(workspace, fileName);
        }

        public async Task WriteAsync(string filePath, byte[] data, CancellationToken cancellationToken = default)
        {
            await File.WriteAllBytesAsync(filePath, data, cancellationToken);
        }

        public Task<byte[]> ReadAsync(string filePath, CancellationToken cancellationToken = default)
        {
            return File.ReadAllBytesAsync(filePath, cancellationToken);
        }

        public void Cleanup(string workspace)
        {
            if (Directory.Exists(workspace))
                Directory.Delete(workspace, true);
        }
    }
}
