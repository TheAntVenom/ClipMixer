# Clip Mixer

- WPF front-end for FFmpeg (.NET 8, C#). Main goal: process clips without re-rendering them.
- After any change, build the executables: run the two `dotnet publish` commands in
  `build-win11-exe.bat`. The user runs the files in `publish\`, so a change is not done until they are rebuilt.
- The code came from an older, free Gemini model and grew by patches. Removing unused code is welcome.
- The app writes to `%AppData%\AntVenom\ClipMixer`. Point tests somewhere inside this folder instead.

## Facts measured with FFmpeg 8.0.1

- A copied clip must start on a keyframe. It can end only where no later-stored frame is displayed earlier
  (`VideoFrameIndex`), and `-frames:v` makes that end exact.
- Matroska seeks 3/23 s early when the video has B-frames, so cuts use `-itsoffset` plus a nudged `-ss`.
- The concat demuxer cannot stop on an exact frame and drops track titles. Stitched copies use temporary segments.
- FFmpeg exits 0 when `-n` skips an existing file, and can exit with negative codes (`if errorlevel 1` misses those).
- Re-encoded cuts sit half a millisecond early so rounding cannot add or drop a frame. MPEG-TS seeks past the keyframe
  it needs, so those cuts seek early with a negative `-itsoffset` (over 10 s needs `-dts_delta_threshold`).
- The published exe is locked while the user has it open. Publish to a sibling folder rather than closing their app.
