using System;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using FramePlayer.Engines.FFmpeg;
using Xunit;

namespace FramePlayer.Avalonia.Tests
{
    public sealed class AudioPlaybackLifecycleTests
    {
        private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(5);

        [Theory]
        [InlineData(false)]
        [InlineData(true)]
        public async Task Dispose_CancelsWriterAndDrainsPendingReadsBeforeClosingOutput(bool holdClockRead)
        {
            ConfigureRuntime();
            var path = Path.GetTempFileName();
            try
            {
                using (var wave = new BinaryWriter(File.Create(path)))
                {
                    // One PCM frame block: mono, 8 kHz, 16-bit silence.
                    wave.Write("RIFF"u8);
                    wave.Write(36 + 2048);
                    wave.Write("WAVEfmt "u8);
                    wave.Write(16);
                    wave.Write((short)1);
                    wave.Write((short)1);
                    wave.Write(8000);
                    wave.Write(16000);
                    wave.Write((short)2);
                    wave.Write((short)16);
                    wave.Write("data"u8);
                    wave.Write(2048);
                    wave.Write(new byte[2048]);
                }

                var output = new ControlledOutput { Ending = holdClockRead ? "held-clock" : string.Empty };
                using var session = FfmpegAudioPlaybackSession.Start(
                    path, TimeSpan.Zero, (_, _, _) => output, CancellationToken.None);
                await output.Writing.Task.WaitAsync(Timeout);
                var clock = holdClockRead ? Task.Run(() => session.PlaybackPosition) : null;
                if (clock != null)
                {
                    await output.Reading.Task.WaitAsync(Timeout);
                }
                var stop = Task.Run(session.Dispose);
                try
                {
                    await output.Cancelled.Task.WaitAsync(Timeout);
                }
                finally
                {
                    output.AllowRead.TrySetResult();
                }
                if (clock != null)
                {
                    await clock.WaitAsync(Timeout);
                }
                await stop.WaitAsync(Timeout);
                Assert.True(output.CancelledBeforeClose);
                Assert.False(output.ClosedDuringWrite);
                Assert.False(session.IsActive);
                Assert.Equal(TimeSpan.Zero, session.PlaybackPosition);
                Assert.Equal(16L, session.SubmittedAudioBytes);
                Assert.Equal(0, output.AccessAfterClose);
                Assert.Empty(session.LastErrorMessage);
            }
            finally
            {
                File.Delete(path);
            }
        }

        [Theory]
        [Trait("Category", "ReleaseCandidate")]
        [InlineData("pause")]
        [InlineData("eof")]
        [InlineData("clock-error")]
        [InlineData("startup-error")]
        [InlineData("dispose-error")]
        public async Task PlaybackEnd_ReleasesWriterBeforeStopOrReplay(string ending)
        {
            var root = ConfigureRuntime();
            var corpus = Environment.GetEnvironmentVariable("FRAMEPLAYER_MAC_CORPUS")
                ?? Path.Combine(root, "Video Test Files");
            var output = new ControlledOutput();
            using var engine = new FfmpegReviewEngine(null, null, "audio-test", (_, _, _) => output);
            string[] extensions = [".avi", ".m4v", ".mkv", ".mov", ".mp4", ".wmv"];
            foreach (var path in Directory.EnumerateFiles(corpus, "*", SearchOption.AllDirectories)
                .Where(p => extensions.Contains(Path.GetExtension(p), StringComparer.OrdinalIgnoreCase))
                .Order(StringComparer.Ordinal))
            {
                await engine.OpenAsync(path);
                if (engine.MediaInfo.IsAudioPlaybackAvailable && engine.MediaInfo.Duration > TimeSpan.FromSeconds(1))
                {
                    break;
                }
            }
            Assert.True(engine.MediaInfo.IsAudioPlaybackAvailable && engine.MediaInfo.Duration > TimeSpan.FromSeconds(1),
                "Audio lifecycle coverage requires a video with playable audio and at least one second of playback.");
            for (var pass = 0; pass < 2; pass++)
            {
                output = new ControlledOutput { Ending = ending };
                var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                void Observe(object? sender, FramePlayer.Core.Events.VideoReviewEngineStateChangedEventArgs e)
                {
                    if (!e.IsPlaying && output.Writing.Task.IsCompleted)
                    {
                        stopped.TrySetResult();
                    }
                }

                await engine.SeekToTimeAsync(engine.MediaInfo.Duration - TimeSpan.FromSeconds(1));
                engine.StateChanged += Observe;
                try
                {
                    await engine.PlayAsync();
                    await output.Writing.Task.WaitAsync(Timeout);
                    if (ending is "pause" or "startup-error")
                    {
                        await engine.PauseAsync();
                    }

                    await stopped.Task.WaitAsync(Timeout + Timeout);
                    Assert.True(output.CancelledBeforeClose);
                    Assert.False(output.ClosedDuringWrite);
                    Assert.False(engine.IsAudioPlaybackActive);
                    Assert.Equal(16L, engine.LastAudioSubmittedBytes);
                    Assert.Equal(0, output.AccessAfterClose);
                    Assert.Equal(ending == "clock-error" ? "Controlled clock failure" : string.Empty, engine.LastErrorMessage);
                    Assert.Equal(ending switch
                    {
                        "startup-error" => "Controlled startup failure",
                        "dispose-error" => "Controlled device close failure",
                        _ => string.Empty
                    }, engine.LastAudioErrorMessage);
                }
                finally
                {
                    engine.StateChanged -= Observe;
                }
            }
        }

        private static string ConfigureRuntime()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null && !File.Exists(Path.Combine(directory.FullName, "src", "FramePlayer.Avalonia", "FramePlayer.Avalonia.csproj")))
            {
                directory = directory.Parent;
            }

            var root = directory?.FullName ?? throw new DirectoryNotFoundException("Missing repository root.");
            var bundle = Environment.GetEnvironmentVariable("FRAMEPLAYER_MAC_APP_BUNDLE");
            FfmpegRuntimeBootstrap.ConfigureForCurrentPlatform(bundle == null ? root : Path.Combine(bundle, "Contents", "MacOS"));
            return root;
        }

        private sealed class ControlledOutput : IAudioOutput
        {
            private volatile bool _closed;
            private volatile bool _writing;
            private volatile bool _observedCancellation;
            private long _bytes;
            private int _lateAccess;

            public string Ending { get; init; } = string.Empty;
            public TaskCompletionSource Writing { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Reading { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource AllowRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public TaskCompletionSource Cancelled { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
            public bool CancelledBeforeClose { get; private set; }
            public bool ClosedDuringWrite { get; private set; }
            public int AccessAfterClose => Volatile.Read(ref _lateAccess);
            public bool IsOpen
            {
                get
                {
                    CheckAccess();
                    if (Ending == "startup-error" && Writing.Task.Wait(Timeout))
                    {
                        throw new InvalidOperationException("Controlled startup failure");
                    }
                    return !_closed;
                }
            }
            public long SubmittedBytes { get { CheckAccess(); return Interlocked.Read(ref _bytes); } }
            public TimeSpan PlayedDuration
            {
                get
                {
                    CheckAccess();
                    // Do not allow video EOF/failure before the worker reaches the output.
                    if (!Writing.Task.Wait(Timeout))
                    {
                        throw new TimeoutException("Audio writer did not start.");
                    }

                    if (Ending == "held-clock")
                    {
                        Reading.TrySetResult();
                        if (!AllowRead.Task.Wait(Timeout + Timeout))
                        {
                            throw new TimeoutException("Clock read was not released.");
                        }
                        CheckAccess();
                    }

                    return Ending switch
                    {
                        "clock-error" => throw new InvalidOperationException("Controlled clock failure"),
                        "eof" or "dispose-error" => TimeSpan.FromMinutes(1),
                        _ => TimeSpan.Zero
                    };
                }
            }

            public void Write(byte[] buffer, CancellationToken cancellationToken)
            {
                _writing = true;
                Writing.TrySetResult();
                try
                {
                    if (!cancellationToken.WaitHandle.WaitOne(Timeout))
                    {
                        throw new TimeoutException("Writer was not cancelled.");
                    }

                    _observedCancellation = true;
                    Cancelled.TrySetResult();
                    CheckAccess();
                    Interlocked.Exchange(ref _bytes, 16L);
                }
                finally
                {
                    _writing = false;
                }
                cancellationToken.ThrowIfCancellationRequested();
            }

            public void Dispose()
            {
                ClosedDuringWrite = _writing;
                CancelledBeforeClose = _observedCancellation;
                _closed = true;
                if (Ending == "dispose-error")
                {
                    throw new InvalidOperationException("Controlled device close failure");
                }
            }

            private void CheckAccess()
            {
                if (_closed)
                {
                    Interlocked.Increment(ref _lateAccess);
                }
            }
        }
    }
}
