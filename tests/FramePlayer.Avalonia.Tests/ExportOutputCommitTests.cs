using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using FramePlayer.Core.Models;
using FramePlayer.Services;
using Xunit;

namespace FramePlayer.Avalonia.Tests
{
    public sealed class ExportOutputCommitTests : IDisposable
    {
        private readonly DirectoryInfo _workspace = Directory.CreateTempSubdirectory("frameplayer-export-commit-");
        private readonly string? _previousRuntimeBase = Environment.GetEnvironmentVariable(ExportHostClient.AppRuntimeBaseEnvironmentVariable);

        public ExportOutputCommitTests()
        {
            if (OperatingSystem.IsMacOS() && string.IsNullOrEmpty(_previousRuntimeBase))
            {
                // CI stages the pinned macOS runtime in the checkout, not the test output.
                var root = new DirectoryInfo(AppContext.BaseDirectory);
                while (root != null && !Directory.Exists(Path.Combine(root.FullName, "Runtime", "macos")))
                {
                    root = root.Parent;
                }
                Assert.NotNull(root);
                Environment.SetEnvironmentVariable(ExportHostClient.AppRuntimeBaseEnvironmentVariable, root.FullName);
            }
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task ClipWithNoFramesAfterTrim_DoesNotPublishEmptyContainer(bool existingDestination)
        {
            var source = WriteVideo();
            var output = Path.Combine(_workspace.FullName, "export.mp4");
            var sourceHash = Hash(source);
            if (existingDestination)
            {
                File.WriteAllText(output, "previous completed export");
            }
            var previousHash = existingDestination ? Hash(output) : null;
            var client = new ExportHostClient();
            var probe = await client.ProbeAsync(source);
            Assert.Equal(16, probe.PixelWidth);
            // The input ends before this trim starts, so the closed container has no video.
            var result = await client.ExportClipAsync(Clip(source, output, TimeSpan.FromSeconds(1)), existingDestination);

            Assert.Equal(previousHash, File.Exists(output) ? Hash(output) : null);
            Assert.Equal(sourceHash, Hash(source));
            Assert.False(result.Succeeded);
            Assert.Equal(existingDestination ? 2 : 1, _workspace.GetFiles().Length);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task AudioInsertion_HeaderWriteFailure_PreservesInputsAndDestination(bool existingDestination)
        {
            // The MP4 muxer rejects copied raw YUV video when writing the output header.
            var video = WriteVideo();
            var audio = Path.Combine(_workspace.FullName, "replacement.wav");
            using (var writer = new BinaryWriter(File.Create(audio)))
            {
                writer.Write("RIFF"u8);
                writer.Write(36 + 9600);
                writer.Write("WAVEfmt "u8);
                writer.Write(16);
                writer.Write((short)1);
                writer.Write((short)1);
                writer.Write(48000);
                writer.Write(96000);
                writer.Write((short)2);
                writer.Write((short)16);
                writer.Write("data"u8);
                writer.Write(9600);
                writer.Write(new byte[9600]);
            }
            var output = Path.Combine(_workspace.FullName, "inserted.mp4");
            if (existingDestination)
            {
                File.WriteAllText(output, "previous completed export");
            }
            var videoHash = Hash(video);
            var audioHash = Hash(audio);
            var previousHash = existingDestination ? Hash(output) : null;
            var result = await new ExportHostClient().InsertAudioAsync(new AudioInsertionPlan(video, audio, output,
                "header failure", TimeSpan.FromMilliseconds(120), string.Empty, string.Empty, string.Empty),
                overwriteExisting: existingDestination);

            Assert.False(result.Succeeded);
            Assert.Contains("Write export output header", result.Message);
            Assert.Equal(previousHash, File.Exists(output) ? Hash(output) : null);
            Assert.Equal(videoHash, Hash(video));
            Assert.Equal(audioHash, Hash(audio));
            Assert.Equal(existingDestination ? 3 : 2, _workspace.GetFiles().Length);
        }

        [Fact]
        public async Task Clip_ReplacesOnlyAnApprovedExistingOutput()
        {
            var source = WriteVideo();
            var sourceHash = Hash(source);
            var output = Path.Combine(_workspace.FullName, "clip.mp4");
            File.WriteAllText(output, "previous result");
            var previousHash = Hash(output);
            var client = new ExportHostClient();
            var plan = Clip(source, output, TimeSpan.Zero);

            await Assert.ThrowsAsync<IOException>(() => client.ExportClipAsync(plan));
            Assert.Equal(previousHash, Hash(output));
            var result = await client.ExportClipAsync(plan, overwriteExisting: true);
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal(16, (await client.ProbeAsync(output)).PixelWidth);
            Assert.Equal(sourceHash, Hash(source));
            Assert.Equal(2, _workspace.GetFiles().Length);
        }

        [Fact]
        public async Task ApprovedOverwrite_CannotReplaceSource()
        {
            var source = WriteVideo();
            var sourceHash = Hash(source);
            var result = await new ExportHostClient().ExportClipAsync(Clip(source, source, TimeSpan.Zero), overwriteExisting: true);
            Assert.False(result.Succeeded);
            Assert.Contains("input file", result.Message);
            Assert.Equal(sourceHash, Hash(source));
            Assert.Single(_workspace.GetFiles());
        }

        [Fact]
        public async Task CancelActiveCompare_DiscardsStagingAfterHostExits()
        {
            var source = WriteVideo();
            var sourceHash = Hash(source);
            var output = Path.Combine(_workspace.FullName, "compare.mp4");
            File.WriteAllText(output, "previous result");
            var previousHash = Hash(output);
            var content = TimeSpan.FromMilliseconds(120);
            var pad = TimeSpan.FromHours(4);
            var plan = new CompareSideBySideExportPlan
            {
                PrimarySourceFilePath = source,
                CompareSourceFilePath = source,
                OutputFilePath = output,
                PrimaryContentDuration = content,
                CompareContentDuration = content,
                OutputDuration = content + pad,
                PrimaryTrailingPad = pad,
                CompareTrailingPad = pad,
                PrimaryRenderWidth = 16,
                CompareRenderWidth = 16,
                PrimaryRenderHeight = 16,
                CompareRenderHeight = 16,
                OutputHeight = 16,
                OutputWidth = 32,
                PrimaryViewportSnapshot = PaneViewportSnapshot.CreateFullFrame(16, 16),
                CompareViewportSnapshot = PaneViewportSnapshot.CreateFullFrame(16, 16)
            };
            using var cancel = new CancellationTokenSource(TimeSpan.FromSeconds(30));
            var export = new ExportHostClient().ExportCompareAsync(plan, overwriteExisting: true, cancellationToken: cancel.Token);
            try
            {
                // Observe real muxed bytes before interrupting the hidden process.
                while (!export.IsCompleted && !_workspace.EnumerateFiles("*.mp4").Any(f => f.FullName != output && f.Length > 0))
                {
                    await Task.Delay(10, cancel.Token);
                }
                Assert.False(export.IsCompleted, "The padded export finished before cancellation could be exercised.");
            }
            finally
            {
                cancel.Cancel();
                await Assert.ThrowsAnyAsync<OperationCanceledException>(() => export);
            }
            Assert.Equal(previousHash, Hash(output));
            Assert.Equal(sourceHash, Hash(source));
            Assert.Equal(2, _workspace.GetFiles().Length);
        }

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public void Promotion_DoesNotOverwriteACollisionDuringEncoding(bool destinationExisted)
        {
            var destination = Path.Combine(_workspace.FullName, "destination.mp4");
            if (destinationExisted)
            {
                File.WriteAllText(destination, "approved export");
            }
            using (var stage = new ExportOutputFile(destination, new(null, destinationExisted)))
            {
                File.WriteAllText(stage.TemporaryPath, "completed media");
                File.WriteAllText(destination, "another writer's completed output");
                Assert.Throws<IOException>(() => stage.CommitIfOwner(CancellationToken.None));
            }
            Assert.Equal("another writer's completed output", File.ReadAllText(destination));
            Assert.Single(_workspace.GetFiles());
        }

        private string WriteVideo()
        {
            var path = Path.Combine(_workspace.FullName, "source.y4m");
            using var stream = File.Create(path);
            stream.Write("YUV4MPEG2 W16 H16 F25:1 Ip A1:1 C420jpeg\n"u8);
            for (var i = 0; i < 3; i++)
            {
                stream.Write("FRAME\n"u8);
                stream.Write(new byte[384]);
            }
            return path;
        }

        [Fact]
        public void Promotion_RejectsAnEmptyReservation()
        {
            var destination = Path.Combine(_workspace.FullName, "destination.mp4");
            using (var stage = new ExportOutputFile(destination, default))
            {
                Assert.Throws<IOException>(() => stage.CommitIfOwner(CancellationToken.None));
            }

            Assert.Empty(_workspace.GetFiles());
        }

        [Fact]
        public void Reservation_RejectsADestinationWithoutAFileName()
        {
            var root = Path.GetPathRoot(_workspace.FullName);
            Assert.NotNull(root);
            Assert.Throws<IOException>(() =>
            {
                using var stage = new ExportOutputFile(root, default);
            });
        }

        private static ClipExportPlan Clip(string source, string output, TimeSpan start)
            => new(source, output, "test clip", "primary", true, start, start + TimeSpan.FromSeconds(1),
                null, null, "test", PaneViewportSnapshot.CreateFullFrame(16, 16), string.Empty, string.Empty, string.Empty);

        private static byte[] Hash(string path) => SHA256.HashData(File.ReadAllBytes(path));

        public void Dispose()
        {
            Environment.SetEnvironmentVariable(ExportHostClient.AppRuntimeBaseEnvironmentVariable, _previousRuntimeBase);
            _workspace.Delete(recursive: true);
        }
    }
}
