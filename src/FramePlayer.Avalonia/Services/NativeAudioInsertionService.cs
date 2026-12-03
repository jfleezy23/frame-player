using System;
using System.Threading;
using System.Threading.Tasks;
using FFmpeg.AutoGen;
using FramePlayer.Core.Models;
using FramePlayer.Engines.FFmpeg;

namespace FramePlayer.Services
{
    internal static unsafe class NativeAudioInsertionService
    {
        public static Task<AudioInsertionResult> InsertAsync(
            AudioInsertionPlan plan,
            ExportOutputOptions outputOptions = default,
            CancellationToken cancellationToken = default)
        {
            ArgumentNullException.ThrowIfNull(plan);

            return Task.Run(
                () =>
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    AVFormatContext* inputFormatContext = null;
                    AVFormatContext* outputFormatContext = null;
                    AVFilterGraph* filterGraph = null;
                    AVFilterContext* audioSinkContext = null;
                    AVCodecContext* audioEncoderContext = null;
                    AVFrame* nextAudioFrame = null;
                    AVPacket* nextVideoPacket = null;
                    ExportOutputFile? output = null;

                    var stopwatch = System.Diagnostics.Stopwatch.StartNew();
                    try
                    {
                        output = new ExportOutputFile(plan.OutputFilePath, outputOptions);
                        output.EnsureNotInput(plan.SourceFilePath);
                        output.EnsureNotInput(plan.ReplacementAudioFilePath);
                        FfmpegNativeHelpers.ThrowIfError(
                            FfmpegNativeHelpers.OpenInput(&inputFormatContext, plan.SourceFilePath, null, null),
                            "Open source media container");
                        FfmpegNativeHelpers.ThrowIfError(
                            ffmpeg.avformat_find_stream_info(inputFormatContext, null),
                            "Probe source media streams");

                        var videoStreamIndex = ffmpeg.av_find_best_stream(
                            inputFormatContext,
                            AVMediaType.AVMEDIA_TYPE_VIDEO,
                            -1,
                            -1,
                            null,
                            0);
                        FfmpegNativeHelpers.ThrowIfError(videoStreamIndex, "Select source video stream");
                        var inputVideoStream = inputFormatContext->streams[videoStreamIndex];

                        filterGraph = AllocateAudioInsertionFilterGraph();

                        var audioGraph = BuildAudioFilterGraph(plan);
                        NativeExportSupport.ConfigureFilterGraph(
                            filterGraph,
                            audioGraph,
                            BuildFileSources(plan));

                        audioSinkContext = ResolveRequiredAudioSink(filterGraph);

                        nextAudioFrame = ReadRequiredAudioFrame(audioSinkContext);

                        var audioSinkTimeBase = ffmpeg.av_buffersink_get_time_base(audioSinkContext);
                        outputFormatContext = NativeExportSupport.CreateMp4OutputContext(output.TemporaryPath);
                        var outputVideoStream = NativeExportSupport.AddCopiedStream(outputFormatContext, inputVideoStream);
                        var outputAudioStream = NativeExportSupport.AddAudioEncoderStream(
                            outputFormatContext,
                            nextAudioFrame,
                            out audioEncoderContext);

                        NativeExportSupport.OpenOutputIo(outputFormatContext, output.TemporaryPath);
                        NativeExportSupport.WriteOutputHeader(outputFormatContext);

                        nextVideoPacket = AllocateVideoCopyPacket();

                        long? lastAudioFramePts = null;

                        var hasVideoPacket = NativeExportSupport.TryReadNextPacketForStream(
                            inputFormatContext,
                            videoStreamIndex,
                            nextVideoPacket);
                        while (hasVideoPacket || nextAudioFrame != null)
                        {
                            cancellationToken.ThrowIfCancellationRequested();

                            if (hasVideoPacket &&
                                NativeExportSupport.ShouldProcessVideoPacketFirst(
                                    nextVideoPacket,
                                    inputVideoStream->time_base,
                                    nextAudioFrame,
                                    audioSinkTimeBase))
                            {
                                NativeExportSupport.WriteCopiedPacket(
                                    outputFormatContext,
                                    inputVideoStream,
                                    outputVideoStream,
                                    nextVideoPacket);
                                ffmpeg.av_packet_unref(nextVideoPacket);
                                hasVideoPacket = NativeExportSupport.TryReadNextPacketForStream(
                                    inputFormatContext,
                                    videoStreamIndex,
                                    nextVideoPacket);
                                continue;
                            }

                            if (nextAudioFrame != null)
                            {
                                NativeExportSupport.WriteAudioFrame(
                                    outputFormatContext,
                                    outputAudioStream,
                                    audioEncoderContext,
                                    nextAudioFrame,
                                    audioSinkTimeBase,
                                    ref lastAudioFramePts);
                                NativeExportSupport.FreeFrame(ref nextAudioFrame);
                                nextAudioFrame = NativeExportSupport.ReadNextFilterFrame(audioSinkContext);
                            }
                        }

                        NativeExportSupport.FlushEncoder(
                            outputFormatContext,
                            outputAudioStream,
                            audioEncoderContext,
                            "Flush audio insertion encoder");
                        FfmpegNativeHelpers.ThrowIfError(
                            ffmpeg.av_write_trailer(outputFormatContext),
                            "Finalize audio insertion output");

                        var media = NativeExportSupport.CloseAndValidateOutput(ref outputFormatContext, output.TemporaryPath,
                            inputVideoStream->codecpar->width, inputVideoStream->codecpar->height, expectedAudio: true);
                        output.CommitIfOwner(cancellationToken);
                        stopwatch.Stop();
                        return new AudioInsertionResult(
                            true,
                            plan,
                            "Audio insertion completed.",
                            0,
                            stopwatch.Elapsed,
                            media.Duration,
                            media.HasAudioStream,
                            string.Empty,
                            string.Empty);
                    }
                    catch (Exception ex)
                    {
                        stopwatch.Stop();
                        return new AudioInsertionResult(
                            false,
                            plan,
                            ex.Message,
                            -1,
                            stopwatch.Elapsed,
                            null,
                            null,
                            string.Empty,
                            ex.ToString());
                    }
                    finally
                    {
                        NativeExportSupport.FreeFrame(ref nextAudioFrame);
                        NativeExportSupport.FreePacket(ref nextVideoPacket);
                        NativeExportSupport.FreeCodecContext(ref audioEncoderContext);
                        NativeExportSupport.CloseOutputContext(ref outputFormatContext);
                        NativeExportSupport.FreeFilterGraph(ref filterGraph);
                        output?.Dispose();

                        if (inputFormatContext != null)
                        {
                            var inputFormatContextToClose = inputFormatContext;
                            ffmpeg.avformat_close_input(&inputFormatContextToClose);
                        }
                    }
                },
                cancellationToken);
        }

        private static AVFilterGraph* AllocateAudioInsertionFilterGraph()
        {
            var filterGraph = ffmpeg.avfilter_graph_alloc();
            if (filterGraph == null)
            {
                throw new InvalidOperationException("Could not allocate the FFmpeg audio insertion filter graph.");
            }

            return filterGraph;
        }

        private static AVFilterContext* ResolveRequiredAudioSink(AVFilterGraph* filterGraph)
        {
            var audioSinkContext = NativeExportSupport.ResolveFilterContext(filterGraph, "outa", "abuffersink");
            if (audioSinkContext == null)
            {
                throw new InvalidOperationException("The audio insertion filter graph did not expose the expected audio sink.");
            }

            return audioSinkContext;
        }

        private static AVFrame* ReadRequiredAudioFrame(AVFilterContext* audioSinkContext)
        {
            var audioFrame = NativeExportSupport.ReadNextFilterFrame(audioSinkContext);
            if (audioFrame == null)
            {
                throw new InvalidOperationException("The replacement audio file did not produce any decodable audio samples.");
            }

            return audioFrame;
        }

        private static AVPacket* AllocateVideoCopyPacket()
        {
            var videoPacket = ffmpeg.av_packet_alloc();
            if (videoPacket == null)
            {
                throw new InvalidOperationException("Could not allocate the FFmpeg packet used for source video copy.");
            }

            return videoPacket;
        }

        internal static string BuildAudioFilterGraph(AudioInsertionPlan plan)
        {
            return string.Format(
                System.Globalization.CultureInfo.InvariantCulture,
                "amovie@insertionsrc,apad=whole_dur={0},atrim=duration={0},asetpts=PTS-STARTPTS,aformat=sample_fmts=fltp,asetnsamples=n=1024:p=0,abuffersink@outa",
                NativeExportSupport.FormatFilterTime(plan.VideoDuration));
        }

        internal static NativeExportSupport.FilterFileSource[] BuildFileSources(AudioInsertionPlan plan)
        {
            ArgumentNullException.ThrowIfNull(plan);

            return new[]
            {
                new NativeExportSupport.FilterFileSource(
                    "insertionsrc",
                    "amovie",
                    plan.ReplacementAudioFilePath)
            };
        }
    }
}
