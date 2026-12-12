<div align="center">

<img src="docs/icon.png" alt="" width="96">

# AntVenom's Clip Mixer

**Cut, join, and remix video clips without re-rendering them.**

![Windows 10 and 11](https://img.shields.io/badge/Windows-10_%7C_11-FF4444?style=flat-square&labelColor=1A1A1E) ![.NET 8](https://img.shields.io/badge/.NET-8-FF4444?style=flat-square&labelColor=1A1A1E) ![Powered by FFmpeg](https://img.shields.io/badge/Powered_by-FFmpeg-FF4444?style=flat-square&labelColor=1A1A1E)

[**Download**](https://github.com/TheAntVenom/ClipMixer/releases/latest) · [Features](#features) · [How cutting works](#how-cutting-works) · [Getting started](#getting-started) · [Build it yourself](#building-from-source)

<br>

<img src="docs/screenshot.png" alt="Clip Mixer in dark mode, with two clips being cut from a recording that has three audio tracks" width="900">

</div>

<br>

Trimming a clip, joining a few recordings, or turning up your microphone shouldn't mean re-encoding the whole video. Clip Mixer is a Windows front-end for [FFmpeg](https://ffmpeg.org) that copies the original video stream wherever it can, so those jobs finish quickly and the picture stays exactly as it was recorded.

When you do want to re-encode, that's one click away.

## Features

<table>
<tr>
<td width="50%" valign="top">

### ✂️ Clip & Mix

Trim one or more ranges out of a video, by time or by frame number. Export each one as its own file, or stitch them into a single video in any order.

</td>
<td width="50%" valign="top">

### 🔗 Combine

Join separate videos into one. Clip Mixer compares the files first, and only offers the fast, no re-encode route when they're compatible.

</td>
</tr>
<tr>
<td width="50%" valign="top">

### 🎬 Encode

Process a whole list of videos in one go. Make smaller files with **Compressed**, or editing-friendly ones with **Lossless**. Resize, rotate, flip, or change the frame rate along the way.

</td>
<td width="50%" valign="top">

### 🎧 Audio Only

Copy every audio track of every video to its own file, without re-encoding. Drop in a whole folder to extract hundreds at once.

</td>
</tr>
</table>

### 🎚️ Built for multi-track audio

If your recordings keep game audio, microphone, and voice chat on separate tracks, **Audio Options** lets you work with each one:

- Choose which tracks to keep, then reorder and rename them
- Set the volume of each track, or mix them all into one
- Add outside audio files, or normalize loudness
- Save any single track to its own file

In Clip & Mix and Combine, none of this forces the video to be re-encoded.

## How cutting works

Most video formats store only an occasional complete picture, called a **keyframe**. The frames in between depend on their neighbors, so a clip that's copied rather than re-encoded has to start on one.

Clip Mixer reads the real keyframe positions from each video and works with them:

| | Start point | End point | Video quality |
|:--|:--|:--|:--|
| **Copied** (default) | Snaps to a keyframe | Snaps to the nearest clean frame | Identical to the source |
| **Re-encode Video** | Any frame | Any frame | Depends on your settings |

> [!TIP]
> Drag the **Start** slider and it lands on a keyframe for you. If you need a start point that falls between keyframes, turn on **Re-encode Video**.

> [!NOTE]
> Stitching clips without re-encoding writes temporary files to the output folder. Leave free space for about twice the size of the finished video.

## Getting started

### 1. Download Clip Mixer

Get it from the [latest release](https://github.com/TheAntVenom/ClipMixer/releases/latest). There's nothing to install.

| Version | Size | Requires |
|:--|:--|:--|
| **Standalone** | About 70 MB | Nothing extra. Pick this one if you're not sure. |
| **Lightweight** | Under 1 MB | [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) |

### 2. Get FFmpeg

Both versions need [FFmpeg](https://ffmpeg.org/download.html), with `ffmpeg.exe` and `ffprobe.exe` in the same folder. Add that folder to your Windows PATH, or point Clip Mixer to `ffmpeg.exe` in Settings.

### 3. Make something

1. Open Clip Mixer and confirm your default codecs on the welcome screen.
2. Pick a tab, then drag in your videos.
3. Choose your options and an output folder.
4. Click **Run Prompt On-Screen** to run the job inside the app, or **Copy & Open CMD** to paste the command into a terminal yourself.

The command is always shown before you run it, and bigger jobs are saved as a batch file. With the default flags, existing files are skipped, never overwritten.

<details>
<summary><b>Supported video files</b></summary>
<br>

MP4, MOV, MKV, AVI, WMV, M4V, TS, MTS, M2TS, FLV, WebM, MPG, and MPEG

</details>

## Make it yours

Choose a dark or light theme, or set your own colors, and the whole window follows. You can also change the codecs, quality, file extensions, and extra FFmpeg flags.

Each mode remembers its own options. Everything is stored in `%AppData%\AntVenom\ClipMixer`.

## Building from source

Install the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0) or newer, then run:

```bat
build-win11-exe.bat
```

Both versions are built into the `publish` folder.

## License

Clip Mixer is free to use, and its source code is available under the [MIT License with the Commons Clause](LICENSE). In short:

- ✅ **Use it for anything, including paid work.** Whatever you make with it is yours.
- ✅ **Change it and share it for free**, as long as you include the license and credit.
- ❌ **Don't sell it**, or a product or service that's mostly Clip Mixer.

This is only a summary. The [LICENSE](LICENSE) file has the actual terms.

---

<div align="center">

Made by [AntVenom](https://x.com/AntVenom)

</div>
