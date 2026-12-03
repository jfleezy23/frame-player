# macOS Runtime Staging

The macOS target of the universal Avalonia application uses pinned FFmpeg runtime files staged locally under:

- `Runtime/macos/osx-arm64/ffmpeg`

Tracked files in this area are limited to the immutable archive manifest, provenance, and per-library hash records. The actual `.dylib` files are intentionally ignored by git and restored from the pinned archive before hosted packaging or release-candidate validation.
Packaging also stages the first-party Rust FFmpeg native library under `Runtime/rust/osx-arm64/`; that generated `.dylib` is ignored and copied beside `FramePlayer.Avalonia` in the application bundle. It contains the runtime probe, exact decoded-frame global index builder, indexed decode-window helper, and BGRA frame converter.

Build the Apple Silicon 8.1.4 candidate in a separate scratch directory:

```bash
WORK_ROOT="$(mktemp -d)" scripts/ffmpeg/Build-FFmpeg-macOS-8.1.sh
```

Its default output is `$WORK_ROOT/candidate`. The active pins still describe the GPL/x264-enabled FFmpeg 8.1.2 build from the official `n8.1.2` tag at commit `38b88335f99e76ed89ff3c93f877fdefce736c13`. Validate 8.1.4 in a separate checkout before promoting it. Do not publish until its archive, hashes, provenance, and notices match the approved runtime.

Only the `osx-arm64` FFmpeg runtime is currently staged, so the macOS package targets Apple Silicon. Adding Intel compatibility requires a pinned `osx-x64` runtime with matching provenance, hashes, packaging support, and validation.
