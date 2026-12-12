# AntVenom's Clip Mixer — v1.0.0 (Windows 11 C# / .NET 8 WPF)

Ported from the 2,926-line AutoHotkey v1.1 script into a single-window native Windows 11 WPF desktop studio.

## Highlights in v1.0.0
1. **Dual Release Build Script (`build-win11-exe.bat`)**: One double-click builds **both** distribution flavors:
   - `publish\Lightweight\AntVenomClipMixer.exe` (**~200 KB** framework-dependent single-file `.exe`; uses Windows' shared .NET 8 Desktop Runtime and prompts to install if missing).
   - `publish\Standalone\AntVenomClipMixer.exe` (**~65 MB** LZ4-compressed self-contained single-file `.exe`; runs on any clean Windows 10/11 PC with zero installs).
2. **Segregated Settings Windows**: `Settings, Codecs, Quality & Window Theme`, `Additional FFmpeg Input & Output Flags`, and `FFmpeg Flag Examples Cookbook` each live inside their own visibly drawn box, complete with recommended encoder/container and quality hints (`20 = Sharp, 25 = Good, 30 = Meh`).
3. **Custom Theme 6-Hex Editor**: Selecting `Custom` under Window Theme reveals the 6 editable 6-digit hex color boxes (`Main BG`, `Main Text`, `Sub-Text`, `Field BG`, `Field Text`, `Highlight`) with live color swatches and instant preview.
4. **Unified `Encode` Tab + `Clip & Mix` Tab**: The streamlined 4-tab top menu bar (`Encode`, `Combine`, `Clip & Mix`, `Settings`) consolidates Compressed and Lossless encoding under `Encode`, while `Clip & Mix` handles multi-clip timecode extraction, non-chronological stitched single-video editing (`Export All Clips as One Video`) with spanning external audio tracks, track shuffling/mixing, and space-efficient per-track audio extraction (`↗` for lossless stream copy or `↗↗` for chosen codec & volume across all `Audio Options` windows).
5. **Custom `Icon.ico` & Per-Mode Independent Profiles**: `Icon.ico` is embedded into both `.exe` editions and the clean `AntVenom's Clip Mixer` window title bar (with `v1.0.0` shown below the brand title inside `Settings`). Every mode saves its own options & `Remember settings?` state in `%AppData%\AntVenom\ClipMixer\Settings.json`.

## Keyframe-Aware Cutting
Copied clips must start on a keyframe, so `Clip & Mix` reads every keyframe when a video is opened. Start points snap to keyframes (`<` and `>` step between them) and end points snap to the nearest frame that can be cut cleanly. Turn on `Re-encode Video` (Compressed or Lossless) to start and stop on any frame instead. `Export All Clips as One Video` without re-encoding writes temporary segments to the output folder, so it briefly needs about twice the finished file's space.

## Building Both Windows `.exe` Editions
1. Install the **.NET 8 SDK** (`winget install Microsoft.DotNet.SDK.8`).
2. Double-click `build-win11-exe.bat` (or run `dotnet run` during development).
3. Grab both finished executables from `publish\Lightweight\` (~200 KB) and `publish\Standalone\` (~65 MB)!
