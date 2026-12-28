using Lumora.Auth.Web;
using Lumora.Auth.Web.Builds;
using Microsoft.Extensions.FileProviders;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Options;

namespace Lumora.Auth.Tests;

public sealed class BuildFileStoreTests
{
    [Fact]
    public async Task SaveAsync_streams_a_300_mib_file_and_reports_completed_progress()
    {
        const long fileSize = 300L * 1024 * 1024;
        var root = Path.Combine(Path.GetTempPath(), "lumora-build-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new LumoraPaths(
                Options.Create(new LumoraOptions { DataPath = root }),
                new TestHostEnvironment(root));
            var store = new BuildFileStore(paths);
            var progress = new RecordingProgress();

            var (sha1, size) = await store.SaveAsync(new RepeatingByteStream(fileSize), maxBytes: fileSize, progress: progress);

            Assert.Equal(fileSize, size);
            Assert.True(BuildFileStore.IsSha1(sha1));
            Assert.True(store.Exists(sha1));
            Assert.Equal(fileSize, new FileInfo(store.PathOf(sha1)).Length);
            Assert.True(progress.Values.Count > 1);
            Assert.Equal(fileSize, progress.Values[^1]);
            Assert.Equal(progress.Values.Order(), progress.Values);
            Assert.False(Directory.EnumerateFiles(paths.Temp).Any());
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_removes_partial_file_when_size_limit_is_exceeded()
    {
        var root = Path.Combine(Path.GetTempPath(), "lumora-build-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new LumoraPaths(Options.Create(new LumoraOptions { DataPath = root }), new TestHostEnvironment(root));
            var store = new BuildFileStore(paths);

            await Assert.ThrowsAsync<InvalidDataException>(() =>
                store.SaveAsync(new RepeatingByteStream(81921), maxBytes: 81920));

            Assert.Empty(Directory.EnumerateFiles(paths.Temp));
            Assert.False(Directory.Exists(paths.Files));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Theory]
    [InlineData(3, 4)]
    [InlineData(5, 4)]
    public async Task SaveAsync_rejects_streams_that_do_not_match_the_declared_upload_size(long actualBytes, long expectedBytes)
    {
        var root = Path.Combine(Path.GetTempPath(), "lumora-build-store-size-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new LumoraPaths(Options.Create(new LumoraOptions { DataPath = root }), new TestHostEnvironment(root));
            var store = new BuildFileStore(paths);

            await Assert.ThrowsAsync<InvalidDataException>(() => store.SaveAsync(
                new RepeatingByteStream(actualBytes), maxBytes: 10, expectedBytes: expectedBytes));

            Assert.Empty(Directory.EnumerateFiles(paths.Temp));
            Assert.False(Directory.Exists(paths.Files));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_removes_partial_file_when_stream_is_cancelled()
    {
        var root = Path.Combine(Path.GetTempPath(), "lumora-build-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new LumoraPaths(Options.Create(new LumoraOptions { DataPath = root }), new TestHostEnvironment(root));
            var store = new BuildFileStore(paths);
            using var cancellation = new CancellationTokenSource();

            await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
                store.SaveAsync(new RepeatingByteStream(81921), cancellation.Token,
                    progress: new CancelOnFirstProgress(cancellation)));

            Assert.Empty(Directory.EnumerateFiles(paths.Temp));
            Assert.False(Directory.Exists(paths.Files));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public async Task SaveAsync_repairs_a_corrupted_blob_when_the_same_content_is_uploaded_again()
    {
        var root = Path.Combine(Path.GetTempPath(), "lumora-build-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new LumoraPaths(Options.Create(new LumoraOptions { DataPath = root }), new TestHostEnvironment(root));
            var store = new BuildFileStore(paths);
            var payload = "correct build artifact"u8.ToArray();
            var (sha1, size) = await store.SaveAsync(new MemoryStream(payload));
            var path = store.PathOf(sha1);
            await File.WriteAllTextAsync(path, "corrupted");

            var repaired = await store.SaveAsync(new MemoryStream(payload));

            Assert.Equal((sha1, (long)payload.Length), repaired);
            Assert.Equal(payload, await File.ReadAllBytesAsync(path));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void Exists_rejects_a_symbolic_link_instead_of_serving_its_target()
    {
        if (OperatingSystem.IsWindows())
            return; // Creating symbolic links may require elevated privileges on Windows.

        var root = Path.Combine(Path.GetTempPath(), "lumora-build-store-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        try
        {
            var paths = new LumoraPaths(Options.Create(new LumoraOptions { DataPath = root }), new TestHostEnvironment(root));
            var store = new BuildFileStore(paths);
            const string hash = "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa";
            var path = store.PathOf(hash);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var outside = Path.Combine(root, "outside.bin");
            File.WriteAllText(outside, "not a content-addressed build file");
            try { File.CreateSymbolicLink(path, outside); }
            catch (Exception ex) when (ex is UnauthorizedAccessException or PlatformNotSupportedException or IOException)
            {
                return;
            }

            Assert.False(store.Exists(hash));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    private sealed class RecordingProgress : IProgress<long>
    {
        public List<long> Values { get; } = [];
        public void Report(long value) => Values.Add(value);
    }

    private sealed class CancelOnFirstProgress(CancellationTokenSource cancellation) : IProgress<long>
    {
        private bool _cancelled;
        public void Report(long value)
        {
            if (_cancelled) return;
            _cancelled = true;
            cancellation.Cancel();
        }
    }

    private sealed class RepeatingByteStream(long length) : Stream
    {
        private long _position;
        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => length;
        public override long Position { get => _position; set => throw new NotSupportedException(); }
        public override int Read(byte[] buffer, int offset, int count) => throw new NotSupportedException();
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var count = (int)Math.Min(buffer.Length, length - _position);
            buffer.Span[..count].Fill(0x5A);
            _position += count;
            return ValueTask.FromResult(count);
        }
        public override void Flush() => throw new NotSupportedException();
        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    private sealed class TestHostEnvironment(string root) : IHostEnvironment
    {
        public string EnvironmentName { get; set; } = "Testing";
        public string ApplicationName { get; set; } = "Lumora.Auth.Tests";
        public string ContentRootPath { get; set; } = root;
        public IFileProvider ContentRootFileProvider { get; set; } = new NullFileProvider();
    }
}
