# FFmpeg 8.1 Source Build Notes

This file records the isolated source-build workflow for the FFmpeg 8.1.4 candidate. The active source checkout still restores FFmpeg 8.1.2. Promote the new runtime on both platforms together after its archive and per-file hashes are recorded and validated.

## Build Command

```powershell
.\scripts\ffmpeg\Build-FFmpeg-8.1.ps1
```

The default source/build scratch path is `%TEMP%\frameplayer-ffmpeg-8.1.4-source-build`. If it contains whitespace, supply a fresh `-WorkRoot` without spaces.

## Source

- Source repository: `https://git.ffmpeg.org/ffmpeg.git`
- Source tag: `n8.1.4`
- Expected annotated tag object: `c76d21d928d5f6e10e3c7c896ce0c29681baacff`
- Expected source commit: `b591b1fc0f69af869a2462963b96ef8aeeb456b6`
- Official signed source tarball SHA-256: `8155bdaf6640bfcec206d543a152832d1737a225eb64edf7d9e4f912f0f04bac`. The build recipes check the equivalent tagged source commit.

## Toolchain

- Windows x64
- MSYS2 MinGW-w64 x64 environment
- Required packages: `git`, `make`, `pkgconf`, `diffutils`, `mingw-w64-x86_64-gcc`, `mingw-w64-x86_64-nasm`, `mingw-w64-x86_64-pkgconf`
- For the FFmpeg Vulkan decode path, the MinGW-w64 environment also needs Vulkan headers available to `configure`, which in practice means installing `mingw-w64-x86_64-vulkan-headers`. Installing `mingw-w64-x86_64-vulkan-loader` alongside it is also recommended so the MinGW toolchain has the matching loader import library and `vulkan.pc` metadata.

## Configure Scope

The initial candidate build is intentionally scoped to the universal Avalonia application:

- `--enable-shared`
- `--disable-static`
- `--disable-programs`
- `--disable-doc`
- `--disable-debug`
- `--disable-avdevice`
- `--disable-avfilter`
- `--disable-network`
- `--disable-autodetect`
- `--disable-encoders`
- `--disable-muxers`

This should produce the libraries Frame Player directly uses today: `avcodec`, `avformat`, `avutil`, `swresample`, and `swscale`, with broad native demuxer/decoder coverage but without FFmpeg CLI programs, muxers, encoders, network protocols, filters, or devices. If corpus validation later shows demuxer/decoder coverage gaps, widen the source build configuration in a separate pass.

The MinGW-w64 build can also require `libwinpthread-1.dll` at runtime. The build script stages that toolchain runtime DLL if the built FFmpeg DLLs require it. It is not an FFmpeg prebuilt binary.

## Vulkan Decode Enablement

- The source-build script now configures FFmpeg with `--enable-vulkan` so the runtime can expose FFmpeg's Vulkan hardware-device path to the app.
- The source-build script verifies that FFmpeg `configure` actually enabled `CONFIG_VULKAN`, `CONFIG_H264_VULKAN_HWACCEL`, `CONFIG_HEVC_VULKAN_HWACCEL`, and `CONFIG_AV1_VULKAN_HWACCEL` before compiling the runtime.
- Frame Player uses GPU decode plus CPU readback into its Avalonia rendering path. The runtime archive does not bundle a verified Vulkan loader.
- Actual GPU acceleration therefore depends on a working system Vulkan loader/driver on the target machine. Unsupported hardware, unsupported codecs, or failed Vulkan device creation must fall back to CPU decode.

## Candidate Output

The script stages output in:

```text
Runtime\ffmpeg-8.1.4-candidate\
```

The script also stages a local runtime bundle in:

```text
artifacts\FramePlayer-ffmpeg-runtime-x64-8.1.4.zip
```

Both paths are intentionally ignored by git. Stage the archive under `artifacts\` in a separate test checkout and supply a manifest with its actual archive and file hashes. The restore script can validate that archive without a remote URL.

## Current Restore Model

- `Runtime\runtime-manifest.json` records the expected FFmpeg 8.1.2 DLL hashes, archive filename, archive SHA256, and source-build provenance.
- `scripts\Ensure-DevRuntime.ps1` restores `Runtime\ffmpeg\` from `Runtime\ffmpeg-8.1.2-candidate\` or the staged local runtime archive before attempting any remote download path.
- If neither local source exists, the script downloads the immutable 8.1.2 archive declared in the manifest and validates both the archive SHA256 and extracted DLL hashes.
- `Runtime\runtime-manifest.json` now also records that the current source-built runtime targets FFmpeg Vulkan hardware-device support while still requiring a system Vulkan loader at runtime.

## Windows-Target CI

GitHub Actions stages the pinned playback and export runtimes, builds and tests the universal Avalonia project, and packages its Windows target on clean runners. The relevant build command is:

```powershell
.\scripts\Ensure-DevRuntime.ps1
.\scripts\Ensure-DevExportTools.ps1
.\scripts\Ensure-DevExportRuntime.ps1 -Required
dotnet build .\src\FramePlayer.Avalonia\FramePlayer.Avalonia.csproj -c Release
.\scripts\Package-UnifiedWindows.ps1
```

Clean GitHub runners restore the verified 8.1.2 playback, export-runtime, and developer-tool archives recorded by the manifests. The same application project is built and packaged for every supported platform target.

## Still Needed Beyond Clean-Runner Restore

- Keep the published runtime archive, `assetSha256`, and per-DLL SHA256 entries aligned whenever the pinned runtime changes.
- Rebuild and revalidate all affected archives before changing a source tag or build configuration.
- Do not retarget the manifest to any future published archive unless the archive SHA256 and extracted DLL hashes are proven to match the pinned runtime.
- If the pinned runtime ever changes again, update `tag`/`assetUrl`, archive SHA256, and CI expectations together after the new asset is live and hash-verified.
