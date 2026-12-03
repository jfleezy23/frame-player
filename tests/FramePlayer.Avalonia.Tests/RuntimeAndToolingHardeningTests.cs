using System;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using FFmpeg.AutoGen;
using FramePlayer.Services;
using Xunit;

namespace FramePlayer.Avalonia.Tests
{
    public sealed class RuntimeAndToolingHardeningTests
    {
        private const string PublishedFfmpegTag = "n8.1.2";
        private const string PublishedFfmpegCommit = "38b88335f99e76ed89ff3c93f877fdefce736c13";
        private const string CandidateFfmpegTag = "n8.1.4";
        private const string CandidateFfmpegCommit = "b591b1fc0f69af869a2462963b96ef8aeeb456b6";

        private static readonly string[] UniversalProjectPaths =
        {
            "src/FramePlayer.Avalonia/FramePlayer.Avalonia.csproj",
            "src/FramePlayer.Core/FramePlayer.Core.csproj",
            "src/FramePlayer.Engine.FFmpeg/FramePlayer.Engine.FFmpeg.csproj",
            "tests/FramePlayer.Avalonia.Tests/FramePlayer.Avalonia.Tests.csproj",
            "tests/FramePlayer.Core.Tests/FramePlayer.Core.Tests.csproj"
        };

        [Fact]
        public void ExportRuntimeManifestValidation_Succeeds_ForBundledRuntimeDirectory_WhenPresent()
        {
            var runtimeDirectory = Path.Combine(GetRepositoryRoot(), "Runtime", "ffmpeg-export");
            if (!Directory.Exists(runtimeDirectory))
            {
                return;
            }

            var valid = ExportRuntimeManifestService.TryValidateRuntimeDirectory(runtimeDirectory, out var errorMessage);

            Assert.True(valid, errorMessage);
            Assert.True(string.IsNullOrWhiteSpace(errorMessage));
        }

        [Fact]
        public void ExportRuntimeManifestValidation_Succeeds_ForBundledAppOutputDirectory()
        {
            var runtimeDirectory = Path.Combine(AppContext.BaseDirectory, ExportHostClient.ExportRuntimeFolderName);
            if (!Directory.Exists(runtimeDirectory) && !OperatingSystem.IsWindows())
            {
                return;
            }

            Assert.True(
                Directory.Exists(runtimeDirectory),
                "The built universal app output did not include the ffmpeg-export runtime directory.");

            var valid = ExportRuntimeManifestService.TryValidateRuntimeDirectory(runtimeDirectory, out var errorMessage);

            Assert.True(valid, errorMessage);
            Assert.True(string.IsNullOrWhiteSpace(errorMessage));
        }

        [Fact]
        public void BundledAppOutput_DoesNotContainExportToolExecutables()
        {
            Assert.False(Directory.Exists(Path.Combine(AppContext.BaseDirectory, "ffmpeg-tools")));
            Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "ffmpeg.exe")));
            Assert.False(File.Exists(Path.Combine(AppContext.BaseDirectory, "ffprobe.exe")));
        }

        [Theory]
        [InlineData("Build-FFmpeg-8.1.ps1")]
        [InlineData("Build-FFmpeg-ExportRuntime-8.1.ps1")]
        [InlineData("Build-FFmpeg-Tools-8.1.ps1")]
        public void FfmpegWindowsSourceBuildScripts_PinCandidateSource(string scriptName)
        {
            var scriptPath = Path.Combine(GetRepositoryRoot(), "scripts", "ffmpeg", scriptName);
            var script = File.ReadAllText(scriptPath);

            Assert.Contains(CandidateFfmpegTag, script, StringComparison.Ordinal);
            Assert.Contains(CandidateFfmpegCommit, script, StringComparison.Ordinal);
            Assert.DoesNotContain("--branch n8.1 --depth", script, StringComparison.Ordinal);
        }

        [Fact]
        public void FfmpegMacSourceBuild_PinsCandidateSource()
        {
            var root = GetRepositoryRoot();
            var buildScript = File.ReadAllText(Path.Combine(root, "scripts", "ffmpeg", "Build-FFmpeg-macOS-8.1.sh"));

            Assert.Contains($"FFMPEG_TAG=\"{CandidateFfmpegTag}\"", buildScript, StringComparison.Ordinal);
            Assert.Contains($"FFMPEG_COMMIT=\"{CandidateFfmpegCommit}\"", buildScript, StringComparison.Ordinal);
            Assert.Contains("MACOS_DEPLOYMENT_TARGET=\"13.0\"", buildScript, StringComparison.Ordinal);
            Assert.Contains("--extra-cflags=-mmacosx-version-min=$MACOS_DEPLOYMENT_TARGET", buildScript, StringComparison.Ordinal);
            Assert.Contains("otool -l", buildScript, StringComparison.Ordinal);
        }

        [Fact]
        public void FfmpegMacManifest_MatchesPinnedArchiveAndProvenance()
        {
            var root = GetRepositoryRoot();
            var runtimeRoot = Path.Combine(root, "Runtime", "macos", "osx-arm64");
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(runtimeRoot, "ffmpeg-runtime-manifest.json")));
            var local = AssertFfmpegArchivePin(manifest.RootElement, "macos-source", "FramePlayer-ffmpeg-runtime-osx-arm64",
                Path.Combine(root, "artifacts", "ffmpeg-8.1.4-mac-validation"));
            var provenance = File.ReadAllText(Path.Combine(runtimeRoot, "ffmpeg", "build-provenance.txt"));
            var checksums = File.ReadAllText(Path.Combine(runtimeRoot, "ffmpeg", "SHA256SUMS.txt"));

            Assert.Contains("FFmpeg tag: " + (local ? CandidateFfmpegTag : PublishedFfmpegTag), provenance, StringComparison.Ordinal);
            Assert.Contains("FFmpeg commit: " + (local ? CandidateFfmpegCommit : PublishedFfmpegCommit), provenance, StringComparison.Ordinal);
            Assert.Contains(local ? "libavcodec.62.28.104.dylib" : "libavcodec.62.28.102.dylib", checksums, StringComparison.Ordinal);
            Assert.DoesNotContain(".100.dylib", checksums, StringComparison.Ordinal);
            if (!local)
            {
                Assert.Equal("dc27d2333f39cd195cd520854f15f5e99d76f851561462c04ea46fe3cbc4bd1d",
                    manifest.RootElement.GetProperty("assetSha256").GetString());
            }
        }

        [Theory]
        [InlineData("runtime-manifest.json", "source", "FramePlayer-ffmpeg-runtime-x64")]
        [InlineData("export-runtime-manifest.json", "export-runtime", "FramePlayer-ffmpeg-export-runtime-x64")]
        [InlineData("export-tools-manifest.json", "export-tools", "FramePlayer-ffmpeg-tools-x64")]
        public void FfmpegWindowsManifests_PinPublishedOrLocalArchive(
            string manifestName,
            string versionSuffix,
            string assetStem)
        {
            var root = GetRepositoryRoot();
            using var manifest = JsonDocument.Parse(File.ReadAllText(Path.Combine(root, "Runtime", manifestName)));
            AssertFfmpegArchivePin(manifest.RootElement, versionSuffix, assetStem, Path.Combine(root, "artifacts"));
        }

        private static bool AssertFfmpegArchivePin(JsonElement manifest, string versionSuffix, string assetStem, string artifacts)
        {
            var assetUrl = manifest.GetProperty("assetUrl").GetString();
            var local = assetUrl == string.Empty;
            var sourceTag = local ? CandidateFfmpegTag : PublishedFfmpegTag;
            var assetName = $"{assetStem}-{sourceTag[1..]}.zip";
            var hash = manifest.GetProperty("assetSha256").GetString();

            Assert.Equal(sourceTag, manifest.GetProperty("sourceTag").GetString());
            Assert.Equal(local ? CandidateFfmpegCommit : PublishedFfmpegCommit, manifest.GetProperty("sourceCommit").GetString());
            Assert.Equal($"{sourceTag}-frameplayer-{versionSuffix}", manifest.GetProperty("ffmpegVersion").GetString());
            Assert.Equal(assetName, manifest.GetProperty("assetName").GetString());
            Assert.NotNull(hash);
            Assert.Matches(@"\A[0-9a-fA-F]{64}\z", hash);
            if (local)
            {
                Assert.Equal(string.Empty, manifest.GetProperty("tag").GetString());
                using var archive = File.OpenRead(Path.Combine(artifacts, assetName));
                Assert.Equal(hash, Convert.ToHexString(SHA256.HashData(archive)), ignoreCase: true);
            }
            else
            {
                Assert.Equal("v2.0.0", manifest.GetProperty("tag").GetString());
                Assert.Equal("https://github.com/jfleezy23/frame-player/releases/download/v2.0.0/" + assetName, assetUrl);
            }

            return local;
        }

        [Fact]
        public void ExportRuntimeBootstrap_DoesNotSeedFromDistinctDeveloperToolBundle()
        {
            var script = File.ReadAllText(Path.Combine(
                GetRepositoryRoot(),
                "scripts",
                "Ensure-DevExportRuntime.ps1"));

            Assert.DoesNotContain("ffmpeg-tools", script, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("$manifest.assetUrl", script, StringComparison.Ordinal);
            Assert.Contains("Test-ExportRuntimeIntegrity", script, StringComparison.Ordinal);
        }

        [Fact]
        public void MainWindow_RoutesLongRunningExportsThroughExportHost()
        {
            var source = File.ReadAllText(Path.Combine(
                GetRepositoryRoot(),
                "src",
                "FramePlayer.Avalonia",
                "Views",
                "MainWindow.axaml.cs"));

            Assert.Contains(
                "ClipExportService.ExportPlanAsync(",
                source,
                StringComparison.Ordinal);
            Assert.Contains(
                "CompareSideBySideExportService.ExportPlanAsync(",
                source,
                StringComparison.Ordinal);
            Assert.Contains(
                "AudioInsertionService.InsertPlanAsync(",
                source,
                StringComparison.Ordinal);
            Assert.DoesNotContain("NativeClipExportService.ExportAsync(plan)", source, StringComparison.Ordinal);
            Assert.DoesNotContain("NativeCompareSideBySideExportService.ExportAsync(plan)", source, StringComparison.Ordinal);
            Assert.DoesNotContain("NativeAudioInsertionService.InsertAsync(plan)", source, StringComparison.Ordinal);
        }

        [Fact]
        public void Repository_ContainsOnlyTheUniversalProjectSet()
        {
            var root = GetRepositoryRoot();
            var projects = Directory.GetFiles(root, "*.csproj", SearchOption.AllDirectories)
                .Select(path => Path.GetRelativePath(root, path).Replace('\\', '/'))
                .OrderBy(path => path, StringComparer.Ordinal)
                .ToArray();

            Assert.Equal(
                UniversalProjectPaths,
                projects);
        }

        [Fact]
        public void MediaProbeService_ReportsVideoMetadata_ForSampleClip()
        {
            var sampleFilePath = Path.Combine(GetRepositoryRoot(), "artifacts", "generated-test-media", "sample-test-h264.mp4");
            if (!File.Exists(sampleFilePath))
            {
                return;
            }

            var previousRootPath = ffmpeg.RootPath;
            try
            {
                ffmpeg.RootPath = FramePlayer.Engines.FFmpeg.FfmpegRuntimeBootstrap.ResolveRuntimeDirectory(
                    GetRepositoryRoot());
                var probed = MediaProbeService.TryProbeVideoMediaInfo(sampleFilePath, out var mediaInfo, out var errorMessage);

                Assert.True(probed, errorMessage);
                Assert.NotNull(mediaInfo);
                Assert.True(mediaInfo.Duration > TimeSpan.Zero);
                Assert.True(mediaInfo.PixelWidth > 0);
                Assert.True(mediaInfo.PixelHeight > 0);
                Assert.False(string.IsNullOrWhiteSpace(mediaInfo.VideoCodecName));
            }
            finally
            {
                ffmpeg.RootPath = previousRootPath;
            }
        }

        private static string GetRepositoryRoot()
        {
            var directory = new DirectoryInfo(AppContext.BaseDirectory);
            while (directory != null)
            {
                if (File.Exists(Path.Combine(
                    directory.FullName,
                    "src",
                    "FramePlayer.Avalonia",
                    "FramePlayer.Avalonia.csproj")))
                {
                    return directory.FullName;
                }

                directory = directory.Parent;
            }

            throw new InvalidOperationException("Could not locate the repository root from the test output directory.");
        }
    }
}
