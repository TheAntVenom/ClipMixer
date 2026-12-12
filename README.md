# AntVenom's Clip Mixer

**Cut, join, and remix video clips without re-rendering them.**

Clip Mixer is a Windows front-end for [FFmpeg](https://ffmpeg.org). Trimming a clip, joining a few recordings, or changing the volume of one audio track shouldn't mean re-encoding the whole video. Clip Mixer copies the original video stream wherever it can, so those jobs finish quickly and the picture stays exactly as it was recorded. When you do want to re-encode, that's one click away.

## What it does

### Clip & Mix
Trim one or more ranges out of a video, by time or by frame number. Export each range as its own file, or stitch them all into a single video in any order you like.

### Combine
Join separate videos into one. Clip Mixer compares the files first, and only offers the fast, no re-encode route when they're compatible.

### Encode
Process a whole list of videos in one go:

- **Compressed** makes smaller files, with H.264 by default.
- **Lossless** makes editing-friendly files, with ProRes by default.
- **Audio Only** copies every audio track of every video to its own file. Drop in a whole folder to extract hundreds at once.

Compressed and Lossless can also resize, rotate, flip, and change the frame rate.

### Audio Options
Available in all three tabs, and built with multi-track recordings in mind. Choose which tracks to keep, then reorder them, rename them, set their volume, or mix them into one. You can also add outside audio files, normalize loudness, or save any single track to its own file. In Clip & Mix and Combine, changing the audio doesn't force the video to be re-encoded.

## How cutting works

Most video formats store only an occasional complete picture, called a **keyframe**. The frames between keyframes depend on their neighbors, so a clip that's copied rather than re-encoded has to start on one.

Clip Mixer reads the real keyframe positions from each video and works with them:

| | Start point | End point | Video quality |
|---|---|---|---|
| **Copied** (default) | Snaps to a keyframe | Snaps to the nearest clean frame | Identical to the source |
| **Re-encode Video** | Any frame | Any frame | Depends on your Compressed or Lossless settings |

The **‹** and **›** buttons step from one keyframe to the next. If you need a start point that falls between them, turn on **Re-encode Video**.

> Stitching clips without re-encoding writes temporary files to the output folder. Leave free space for about twice the size of the finished video.

## Getting started

You'll need:

- Windows 10 or 11 (64-bit)
- [FFmpeg](https://ffmpeg.org/download.html), with `ffmpeg.exe` and `ffprobe.exe` in the same folder. Add that folder to your Windows PATH, or point Clip Mixer to `ffmpeg.exe` in Settings.

Then:

1. Open Clip Mixer and confirm your default codecs on the welcome screen.
2. Drag in your videos, or click **Open Videos**.
3. Pick a tab, choose your options, and set an output folder.
4. Click **Run Prompt On-Screen** to run the job inside the app, or **Copy & Open CMD** to paste the command into a terminal yourself.

The full FFmpeg command is always shown before you run it. With the default flags, existing files are skipped, never overwritten.

**Supported video files:** MP4, MOV, MKV, AVI, WMV, M4V, TS, MTS, M2TS, FLV, WebM, MPG, MPEG

## Settings

Choose your codecs, quality, file extensions, and extra FFmpeg flags, along with a dark, light, or custom color theme. Each mode remembers its own options. Everything is stored in `%AppData%\AntVenom\ClipMixer`.

## Building from source

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or newer, then run `build-win11-exe.bat`. It builds two versions:

| Version | Location | Size | Requires |
|---|---|---|---|
| Lightweight | `publish\Lightweight` | Under 1 MB | .NET 8 Desktop Runtime |
| Standalone | `publish\Standalone` | About 70 MB | Nothing extra |

Both still need FFmpeg.
