using Modules.System.FileStorage.Infrastructure.Services;
using Xunit;

namespace Foundation.Database.Tests;

public sealed class MediaWorkspaceTests
{
    [Fact]
    public async Task Attempts_for_same_media_have_independent_files_and_cleanup()
    {
        var workspace = new TempFileWorkspace();
        var id = Guid.NewGuid();
        var first = workspace.CreateWorkspace(id);
        string? second = null;
        try
        {
            second = workspace.CreateWorkspace(id);
            Assert.NotEqual(first, second);
            var firstFile = workspace.GetFilePath(first, "original.mp4");
            var secondFile = workspace.GetFilePath(second, "original.mp4");
            await workspace.WriteAsync(firstFile, new byte[] { 1, 2 });
            await workspace.WriteAsync(secondFile, new byte[] { 3, 4 });
            Assert.Equal(new byte[] { 1, 2 }, await workspace.ReadAsync(firstFile));
            workspace.Cleanup(first);
            Assert.False(Directory.Exists(first));
            Assert.Equal(new byte[] { 3, 4 }, await workspace.ReadAsync(secondFile));
            workspace.Cleanup(first); // repeated cleanup must not affect another attempt
            Assert.True(Directory.Exists(second));
        }
        finally
        {
            workspace.Cleanup(first);
            if (second is not null)
                workspace.Cleanup(second);
        }

        Assert.False(Directory.Exists(second));
    }

    [Theory]
    [InlineData("")]
    [InlineData(" ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../other.bin")]
    [InlineData("..\\other.bin")]
    [InlineData("/tmp/other.bin")]
    [InlineData("C:\\other.bin")]
    [InlineData("folder/file.bin")]
    [InlineData("folder\\file.bin")]
    public void File_paths_accept_only_leaves(string fileName)
    {
        var workspace = new TempFileWorkspace();
        var path = workspace.CreateWorkspace(Guid.NewGuid());
        try
        {
            Assert.Throws<ArgumentException>(() => workspace.GetFilePath(path, fileName));
            Assert.Equal(Path.Combine(path, "thumbnail.webp"),
                workspace.GetFilePath(path, "thumbnail.webp"));
        }
        finally
        {
            workspace.Cleanup(path);
        }
    }
}
