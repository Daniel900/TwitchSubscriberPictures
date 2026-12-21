using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using TwitchSubscriberPictures.Core.Models;
using TwitchSubscriberPictures.Core.Services;

namespace TwitchSubscriberPictures.Tests;

public sealed class PhotoSyncEngineTests
{
    [Fact]
    public async Task ReconcileAsync_CopiesActiveSubscriberPhoto_AndDoesNotDeleteMaster()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "AllPhotos");
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(all);

        var source = Path.Combine(all, "alice.png");
        await File.WriteAllBytesAsync(source, new byte[] { 1, 2, 3 });

        var logger = new ListAppLogger();
        var engine = new PhotoSyncEngine(logger);

        var result = await engine.ReconcileAsync(
            new[] { new ActiveSubscriber("1", "alice", "Alice", "1000", false) },
            all,
            active);

        Assert.Empty(result.Errors);
        Assert.False(result.Subscribers.Single().IsMissingPhoto);
        Assert.True(File.Exists(Path.Combine(active, "alice.png")));
        Assert.True(File.Exists(source));
    }

    [Fact]
    public async Task ReconcileAsync_MissingPhoto_IsFlagged()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "AllPhotos");
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(all);

        var logger = new ListAppLogger();
        var engine = new PhotoSyncEngine(logger);

        var result = await engine.ReconcileAsync(
            new[] { new ActiveSubscriber("1", "alice", "Alice", "1000", false) },
            all,
            active);

        Assert.True(result.Subscribers.Single().IsMissingPhoto);
        Assert.Empty(Directory.EnumerateFiles(active));
    }

    [Fact]
    public async Task ReconcileAsync_RemovesOnlyInactivePhotoFromActivePhotos()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "AllPhotos");
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(all);
        Directory.CreateDirectory(active);

        await File.WriteAllBytesAsync(Path.Combine(all, "alice.png"), new byte[] { 1 });
        await File.WriteAllBytesAsync(Path.Combine(active, "alice.png"), new byte[] { 1 });
        await File.WriteAllBytesAsync(Path.Combine(active, "bob.jpg"), new byte[] { 2 });
        await File.WriteAllBytesAsync(Path.Combine(all, "bob.jpg"), new byte[] { 2 });

        var logger = new ListAppLogger();
        var engine = new PhotoSyncEngine(logger);

        var result = await engine.ReconcileAsync(
            new[] { new ActiveSubscriber("1", "alice", "Alice", "1000", false) },
            all,
            active);

        Assert.True(File.Exists(Path.Combine(active, "alice.png")));
        Assert.False(File.Exists(Path.Combine(active, "bob.jpg")));
        Assert.True(File.Exists(Path.Combine(all, "bob.jpg")));
        Assert.Empty(result.Errors);
    }

    [Fact]
    public async Task ReconcileAsync_MultipleMatches_UsesFirstAndLogsWarning()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "AllPhotos");
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(all);

        await File.WriteAllBytesAsync(Path.Combine(all, "alice.png"), new byte[] { 1 });
        await File.WriteAllBytesAsync(Path.Combine(all, "alice.jpg"), new byte[] { 2 });

        var logger = new ListAppLogger();
        var engine = new PhotoSyncEngine(logger);

        var result = await engine.ReconcileAsync(
            new[] { new ActiveSubscriber("1", "alice", "Alice", "1000", false) },
            all,
            active);

        Assert.False(result.Subscribers.Single().IsMissingPhoto);
        Assert.True(File.Exists(Path.Combine(active, "alice.jpg")));
        Assert.Contains(logger.Messages, message => message.Contains("Multiple files", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReconcileAsync_FallsBackToDisplayName_WhenLoginDoesNotMatch()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "AllPhotos");
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(all);

        await File.WriteAllBytesAsync(Path.Combine(all, "Alice Display Name.png"), new byte[] { 1, 2, 3 });

        var logger = new ListAppLogger();
        var engine = new PhotoSyncEngine(logger);

        var result = await engine.ReconcileAsync(
            new[] { new ActiveSubscriber("1", "alice", "Alice Display Name", "1000", false) },
            all,
            active);

        Assert.False(result.Subscribers.Single().IsMissingPhoto);
        Assert.True(File.Exists(Path.Combine(active, "Alice Display Name.png")));
        Assert.Contains(logger.Messages, message => message.Contains("display-name fallback", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public async Task ReconcileAsync_SameFolderForAllAndActive_RefusesAndKeepsMasterPhotos()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "Photos");
        Directory.CreateDirectory(all);
        var alice = Path.Combine(all, "alice.png");
        var bob = Path.Combine(all, "bob.png");
        await File.WriteAllBytesAsync(alice, new byte[] { 1 });
        await File.WriteAllBytesAsync(bob, new byte[] { 2 });

        var engine = new PhotoSyncEngine(new ListAppLogger());

        await Assert.ThrowsAsync<InvalidOperationException>(() => engine.ReconcileAsync(
            new[] { new ActiveSubscriber("1", "alice", "Alice", "1000", false) },
            all,
            all + Path.DirectorySeparatorChar));

        Assert.True(File.Exists(alice));
        Assert.True(File.Exists(bob));
    }

    [Fact]
    public async Task ReconcileAsync_IgnoresFilesWhoseNameOnlyStartsWithLogin()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "AllPhotos");
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(all);
        await File.WriteAllBytesAsync(Path.Combine(all, "alice.old.png"), new byte[] { 1 });

        var engine = new PhotoSyncEngine(new ListAppLogger());

        var result = await engine.ReconcileAsync(
            new[] { new ActiveSubscriber("1", "alice", "Alice", "1000", false) },
            all,
            active);

        Assert.True(result.Subscribers.Single().IsMissingPhoto);
        Assert.Empty(Directory.EnumerateFiles(active));
    }

    [Fact]
    public async Task ReconcileAsync_DoesNotRemoveHiddenFilesFromActivePhotos()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "AllPhotos");
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(all);
        Directory.CreateDirectory(active);

        // A leading dot marks a file hidden on Unix; on Windows set the attribute.
        var hidden = Path.Combine(active, ".desktop.ini");
        await File.WriteAllBytesAsync(hidden, new byte[] { 1 });
        File.SetAttributes(hidden, File.GetAttributes(hidden) | FileAttributes.Hidden);

        var engine = new PhotoSyncEngine(new ListAppLogger());

        var result = await engine.ReconcileAsync(Array.Empty<ActiveSubscriber>(), all, active);

        Assert.Empty(result.Errors);
        Assert.True(File.Exists(hidden));
    }

    [Fact]
    public async Task ReconcileAsync_AllPhotosUnavailable_KeepsActivePhotos()
    {
        using var temp = new TempDirectory();
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(active);
        var photo = Path.Combine(active, "alice.png");
        await File.WriteAllBytesAsync(photo, new byte[] { 1 });

        var engine = new PhotoSyncEngine(new ListAppLogger());
        await engine.ReconcileAsync(
            new[] { new ActiveSubscriber("1", "alice", "Alice", "1000", false) },
            Path.Combine(temp.Path, "disconnected-drive"),
            active);

        Assert.True(File.Exists(photo));
    }

    [Fact]
    public async Task ReconcileAsync_ReadOnlyHiddenMaster_CanBeReplacedAndRemoved()
    {
        using var temp = new TempDirectory();
        var all = Path.Combine(temp.Path, "AllPhotos");
        var active = Path.Combine(temp.Path, "ActivePhotos");
        Directory.CreateDirectory(all);
        var source = Path.Combine(all, "alice.png");
        await File.WriteAllBytesAsync(source, new byte[] { 1 });
        File.SetAttributes(source, FileAttributes.ReadOnly | FileAttributes.Hidden);

        try
        {
            var engine = new PhotoSyncEngine(new ListAppLogger());
            var alice = new[] { new ActiveSubscriber("1", "alice", "Alice", "1000", false) };

            Assert.Empty((await engine.ReconcileAsync(alice, all, active)).Errors);
            var copy = Path.Combine(active, "alice.png");
            Assert.False(File.GetAttributes(copy).HasFlag(FileAttributes.ReadOnly));

            Assert.Empty((await engine.ReconcileAsync(alice, all, active)).Errors);
            Assert.Empty((await engine.ReconcileAsync(Array.Empty<ActiveSubscriber>(), all, active)).Errors);
            Assert.False(File.Exists(copy));
        }
        finally
        {
            File.SetAttributes(source, FileAttributes.Normal);
        }
    }

    private sealed class TempDirectory : IDisposable
    {
        public TempDirectory()
        {
            Path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "tsp-tests", Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(Path);
        }

        public string Path { get; }

        public void Dispose()
        {
            if (Directory.Exists(Path))
            {
                Directory.Delete(Path, recursive: true);
            }
        }
    }
}
