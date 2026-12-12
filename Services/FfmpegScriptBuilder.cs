using System.Globalization;
using System.IO;
using System.Text;
using System.Text.RegularExpressions;
using AntVenomClipMixer.Models;

namespace AntVenomClipMixer.Services;

public sealed class InjectAudioTrackItem
{
    public bool IsExistingTrack { get; set; }
    public bool IsEnabled { get; set; } = true;
    public int SourceStreamIndex { get; set; }
    public string OriginalTitle { get; set; } = "";
    public string FullPath { get; set; } = "";
    public string DisplayLabel { get; set; } = "";
    public string CustomTitle { get; set; } = "";
    public string VolumePercent { get; set; } = "100";
}

public sealed class ClipTrimRangeItem
{
    public double StartSeconds { get; set; }
    public double EndSeconds { get; set; } = 817.0;

    /// <summary>The times before keyframe snapping moved them, so turning on Re-encode Video can bring them back.</summary>
    public (double Start, double End)? Unsnapped { get; set; }

    public string VolumePercent { get; set; } = "100";
}

public static class FfmpegScriptBuilder
{
    public const int BatchThreshold = 5;
    public const int CmdSpilloverCharLimit = 7500;

    public static string FormatHHMMSS(int totalSeconds)
    {
        totalSeconds = Math.Max(0, totalSeconds);
        int h = totalSeconds / 3600;
        int m = (totalSeconds % 3600) / 60;
        int s = totalSeconds % 60;
        return $"{h:D2}:{m:D2}:{s:D2}";
    }

    public static string FormatTimecodeWithOptionalMs(double totalSeconds)
    {
        if (double.IsNaN(totalSeconds) || double.IsInfinity(totalSeconds))
            totalSeconds = 0.0;
        long totalMs = Math.Max(0L, (long)Math.Round(totalSeconds * 1000.0));
        long wholeSec = totalMs / 1000L;
        long ms = totalMs % 1000L;
        long h = wholeSec / 3600L;
        long m = (wholeSec % 3600L) / 60L;
        long s = wholeSec % 60L;
        return ms == 0L
            ? $"{h:D2}:{m:D2}:{s:D2}"
            : $"{h:D2}:{m:D2}:{s:D2}.{ms:D3}";
    }

    public static int SecondsToFrameIndex(double seconds, double fps)
    {
        double safeFps = (!double.IsNaN(fps) && !double.IsInfinity(fps) && fps > 0.0) ? fps : 60.0;
        double safeSec = (!double.IsNaN(seconds) && !double.IsInfinity(seconds)) ? Math.Max(0.0, seconds) : 0.0;
        return Math.Max(0, (int)Math.Round(safeSec * safeFps));
    }

    public static bool TryParseTimecodeSeconds(string? text, out double seconds)
    {
        seconds = 0.0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string trimmed = text.Trim();
        string[] parts = trimmed.Split(':');
        if (parts.Length == 3)
        {
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int h) &&
                int.TryParse(parts[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
                double.TryParse(parts[2], NumberStyles.Float, CultureInfo.InvariantCulture, out double s) &&
                h >= 0 && m >= 0 && m < 60 && s >= 0.0 && s < 60.0 && !double.IsNaN(s) && !double.IsInfinity(s))
            {
                seconds = Math.Round(h * 3600.0 + m * 60.0 + s, 3);
                return true;
            }
            return false;
        }
        if (parts.Length == 2)
        {
            if (int.TryParse(parts[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out int m) &&
                double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double s) &&
                m >= 0 && m < 60 && s >= 0.0 && s < 60.0 && !double.IsNaN(s) && !double.IsInfinity(s))
            {
                seconds = Math.Round(m * 60.0 + s, 3);
                return true;
            }
            return false;
        }
        if (parts.Length == 1 &&
            double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double rawSec) &&
            rawSec >= 0.0 && !double.IsNaN(rawSec) && !double.IsInfinity(rawSec))
        {
            seconds = Math.Round(rawSec, 3);
            return true;
        }
        return false;
    }

    public static bool TryParseFrameIndex(string? text, out int frame)
    {
        frame = 0;
        if (string.IsNullOrWhiteSpace(text)) return false;
        string cleaned = text.Trim().TrimEnd('f', 'F').Replace(",", "").Replace(" ", "");
        if (int.TryParse(cleaned, NumberStyles.Integer, CultureInfo.InvariantCulture, out int parsed) && parsed >= 0)
        {
            frame = parsed;
            return true;
        }
        return false;
    }

    public static bool TryGetVolumeFilter(string? rawPercent, out string volumeFilter)
    {
        volumeFilter = "";
        string cleaned = (rawPercent ?? "").Trim().TrimEnd('%').Trim();
        if (string.IsNullOrEmpty(cleaned)) return false;
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) ||
            double.IsNaN(pct) || double.IsInfinity(pct))
        {
            return false;
        }
        pct = Math.Clamp(pct, 0.0, 1000.0);
        if (Math.Abs(pct - 100.0) < 0.001) return false;
        double mult = pct / 100.0;
        volumeFilter = $"volume={mult.ToString("0.####", CultureInfo.InvariantCulture)}";
        return true;
    }

    public static bool TryGetCombinedVolumeFilter(string? rawEntryPercent, string? rawScalePercent, out string volumeFilter)
    {
        volumeFilter = "";
        double m1 = 1.0;
        string c1 = (rawEntryPercent ?? "").Trim().TrimEnd('%').Trim();
        if (!string.IsNullOrEmpty(c1) &&
            double.TryParse(c1, NumberStyles.Float, CultureInfo.InvariantCulture, out double p1) &&
            !double.IsNaN(p1) && !double.IsInfinity(p1))
        {
            m1 = Math.Clamp(p1, 0.0, 1000.0) / 100.0;
        }

        double m2 = 1.0;
        string c2 = (rawScalePercent ?? "").Trim().TrimEnd('%').Trim();
        if (!string.IsNullOrEmpty(c2) &&
            double.TryParse(c2, NumberStyles.Float, CultureInfo.InvariantCulture, out double p2) &&
            !double.IsNaN(p2) && !double.IsInfinity(p2))
        {
            m2 = Math.Clamp(p2, 0.0, 1000.0) / 100.0;
        }

        double combined = m1 * m2;
        if (Math.Abs(combined - 1.0) < 0.0001) return false;
        volumeFilter = $"volume={combined.ToString("0.####", CultureInfo.InvariantCulture)}";
        return true;
    }

    public static bool HasModifiedVolumePercent(string? rawPercent)
    {
        string cleaned = (rawPercent ?? "").Trim().TrimEnd('%').Trim();
        if (string.IsNullOrEmpty(cleaned)) return false;
        if (!double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double pct) ||
            double.IsNaN(pct) || double.IsInfinity(pct))
        {
            return true;
        }
        return Math.Abs(pct - 100.0) >= 0.001;
    }

    public static List<string> GetClipForcedAudioReencodeReasons(
        ModeRenderProfile profile,
        IReadOnlyList<ClipTrimRangeItem> ranges,
        IReadOnlyList<InjectAudioTrackItem>? clipTracks = null)
    {
        var reasons = new List<string>();

        if (ranges.Count > 1 && profile.ClipCombineIntoOne && profile.ClipReencodeVideo)
            reasons.Add("Re-encode Video is on while exporting all clips as one video");

        if (ranges.Any(r => HasModifiedVolumePercent(r.VolumePercent)))
        {
            reasons.Add("Per-clip volume in Trim Window is not 100%");
        }

        if (profile.UseAudioOptions)
        {
            var activeTracks = clipTracks != null
                ? clipTracks.Where(t => t.IsEnabled).ToList()
                : new List<InjectAudioTrackItem>();

            if (activeTracks.Any(t => !t.IsExistingTrack))
            {
                reasons.Add("External audio file(s) are active in Audio Options");
            }
            if (profile.AudCombineTracks)
            {
                reasons.Add("\"Combine all selected tracks\" is enabled in Audio Options");
            }
            if (activeTracks.Any(t => HasModifiedVolumePercent(t.VolumePercent)))
            {
                reasons.Add("Track volume in Audio Options is not 100%");
            }
            if (profile.AudForceSampleRate)
            {
                reasons.Add("Force Sample Rate is enabled in Audio Options");
            }
            if (profile.AudForceChannels)
            {
                reasons.Add("Force Channels is enabled in Audio Options");
            }
            if (profile.AudLoudnorm)
            {
                reasons.Add("Loudness Normalization is enabled in Audio Options");
            }
        }

        return reasons;
    }

    public static string GetFfmpegInvocation(AppSettings s) =>
        string.IsNullOrWhiteSpace(s.FfmpegExePath) ? "ffmpeg" : $"\"{s.FfmpegExePath.Trim('"')}\"";

    public static string BuildCompressedQualityArgs(AppSettings s)
    {
        string val = s.QualityValueCompressed.Trim();
        if (string.IsNullOrEmpty(val) || s.QualityProfileCompressed == "NONE") return "";

        return s.QualityProfileCompressed switch
        {
            "CRF" => $" -crf {val}",
            "BITRATE" => $" -b:v {val}M",
            "NVENC_QP" => $" -rc constqp -qp {val} -b:v 0K",
            "CUSTOM" when !string.IsNullOrWhiteSpace(s.QualityCustomTemplateCompressed) =>
                " " + s.QualityCustomTemplateCompressed.Trim().Replace("{Q}", val).Replace("{BR}", val),
            _ => ""
        };
    }

    public static double GetClipVideoDuration(ProbedClipInfo clip)
    {
        double d = Math.Max(clip.DurationSec, clip.VideoDurationSec);
        return double.IsFinite(d) && d > 0 ? d : 0;
    }

    /// <summary>Plain seconds with microsecond precision, for FFmpeg arguments.</summary>
    public static string FormatExactSeconds(double sec) =>
        Math.Max(0.0, sec).ToString("0.######", CultureInfo.InvariantCulture);

    /// <summary>Rounds down so a seek never lands past the keyframe and the keyframe keeps a non-negative timestamp.</summary>
    private static string FormatSeekSeconds(double sec) =>
        FormatExactSeconds(Math.Floor(Math.Max(0.0, sec) * 1e6 + 1e-3) / 1e6);

    public static List<string> BuildOrientationFilters(ModeRenderProfile p)
    {
        var filters = new List<string>();
        if (!p.UseVideoOptions) return filters;

        if (p.VidRotate == "90")
            filters.Add("transpose=1");
        else if (p.VidRotate == "180")
        {
            filters.Add("hflip");
            filters.Add("vflip");
        }
        else if (p.VidRotate == "270")
            filters.Add("transpose=2");

        if (p.VidFlipHorizontal)
            filters.Add("hflip");
        if (p.VidFlipVertical)
            filters.Add("vflip");

        return filters;
    }

    public static string BuildVideoFilterChain(ModeRenderProfile p)
    {
        if (!p.UseVideoOptions) return "";
        var filters = BuildOrientationFilters(p);
        string w = p.VidWidth.Trim(), h = p.VidHeight.Trim(), fps = p.VidFps.Trim();

        if (!string.IsNullOrEmpty(w) && !string.IsNullOrEmpty(h))
        {
            filters.Add(p.VidStretch
                ? $"scale={w}:{h},setsar=1"
                : $"scale={w}:{h}:force_original_aspect_ratio=decrease,pad={w}:{h}:(ow-iw)/2:(oh-ih)/2,setsar=1");
        }

        if (!string.IsNullOrEmpty(fps))
        {
            filters.Add(p.VidInterpolate ? $"minterpolate=fps={fps}" : $"fps={fps}");
        }

        return string.Join(",", filters);
    }

    public static string BuildVideoFilterArgs(ModeRenderProfile p)
    {
        string chain = BuildVideoFilterChain(p);
        return string.IsNullOrEmpty(chain) ? "" : $" -vf \"{chain}\"";
    }

    private static string BuildAudioRenderArgs(string baseCodecArgs, ModeRenderProfile p, AppSettings s, string? extraFilter = null)
    {
        bool enabled = p.UseAudioOptions;
        bool forceSr = enabled && p.AudForceSampleRate;
        bool forceCh = enabled && p.AudForceChannels;
        bool loudnorm = enabled && p.AudLoudnorm;
        bool needReencode = forceSr || forceCh || loudnorm || !string.IsNullOrEmpty(extraFilter);

        string args = baseCodecArgs.Trim();
        if (needReencode && args.Contains("-c:a copy"))
            args = args.Replace("-c:a copy", GetAudioEncodeArgs(s));

        if (forceSr && !string.IsNullOrWhiteSpace(p.AudSampleRate))
            args += $" -ar {p.AudSampleRate.Trim()}";
        if (forceCh && !string.IsNullOrWhiteSpace(p.AudChannels))
            args += $" -ac {p.AudChannels.Trim()}";

        var af = new List<string>();
        if (s.InjectSyncSafeFlags && !args.Contains("-c:a copy", StringComparison.OrdinalIgnoreCase))
            af.Add("aresample=async=1:first_pts=0");
        if (!string.IsNullOrEmpty(extraFilter)) af.Add(extraFilter);
        if (loudnorm) af.Add(LoudnormFilter(p));
        if (af.Count > 0) args += $" -af \"{string.Join(",", af)}\"";
        return " " + args;
    }

    private static string MergeSyncOutputFlags(string cleanOut, bool enabled, params string[] syncClauses)
    {
        if (!enabled || syncClauses.Length == 0) return cleanOut;
        var additions = new List<string>();
        foreach (string clause in syncClauses)
        {
            string key = clause.Split(' ', StringSplitOptions.RemoveEmptyEntries)[0];
            if (!cleanOut.Contains(key, StringComparison.OrdinalIgnoreCase))
                additions.Add(clause);
        }
        if (!string.IsNullOrWhiteSpace(cleanOut))
            additions.Add(cleanOut);
        return string.Join(" ", additions).Trim();
    }

    private static List<InjectAudioTrackItem> BuildDefaultExistingTrackItems(ProbedClipInfo clip)
    {
        var list = new List<InjectAudioTrackItem>();
        for (int i = 0; i < clip.AudioTracks.Count; i++)
        {
            var tr = clip.AudioTracks[i];
            string distinctTitle = FfprobeService.FormatDistinctTrackTitle(i, tr.Title);
            list.Add(new InjectAudioTrackItem
            {
                IsExistingTrack = true,
                IsEnabled = true,
                SourceStreamIndex = i,
                OriginalTitle = distinctTitle,
                CustomTitle = distinctTitle,
                VolumePercent = "100"
            });
        }
        return list;
    }

    private static string GetOutDir(AppSettings s)
    {
        string dir = string.IsNullOrWhiteSpace(s.LastOutputDir)
            ? Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
            : s.LastOutputDir.Trim();
        return dir.EndsWith('\\') ? dir : dir + "\\";
    }

    private static string GetAudioEncodeArgs(AppSettings s)
    {
        string codec = string.IsNullOrWhiteSpace(s.AudReencodeCodec) ? "aac" : s.AudReencodeCodec.Trim();
        string bitrate = string.IsNullOrWhiteSpace(s.AudReencodeBitrate) ? "320k" : s.AudReencodeBitrate.Trim();
        return IsLosslessAudioCodec(codec) ? $"-c:a {codec}" : $"-c:a {codec} -b:a {bitrate}";
    }

    /// <summary>loudnorm resamples to 192 kHz internally, so bring the rate back down afterwards.</summary>
    private static string LoudnormFilter(ModeRenderProfile? p)
    {
        string rate = p is { AudForceSampleRate: true } && !string.IsNullOrWhiteSpace(p.AudSampleRate)
            ? p.AudSampleRate.Trim()
            : "48000";
        return $"loudnorm,aresample={rate}";
    }

    private static string FlagsBefore(string flags) => string.IsNullOrWhiteSpace(flags) ? "" : flags + " ";
    private static string FlagsAfter(string flags) => string.IsNullOrWhiteSpace(flags) ? "" : " " + flags;

    private static string GetOutFlags(AppSettings s) => FlagsAfter(MergeSyncOutputFlags(
        AppSettings.SanitizeFlags(s.OutputFlags), s.InjectSyncSafeFlags, "-avoid_negative_ts make_zero"));

    /// <summary>Titles for output audio tracks. A cleared title is written as empty so the source title does not survive.</summary>
    private static string BuildTitleMeta(IReadOnlyList<InjectAudioTrackItem> outputTracks)
    {
        var meta = new StringBuilder();
        for (int i = 0; i < outputTracks.Count; i++)
        {
            string title = (outputTracks[i].CustomTitle ?? "").Trim().Replace("\"", "'");
            if (title.Length > 0)
                meta.Append($" -metadata:s:a:{i} title=\"{title}\"");
            else if (outputTracks[i].IsExistingTrack && !string.IsNullOrWhiteSpace(outputTracks[i].OriginalTitle))
                meta.Append($" -metadata:s:a:{i} title=\"\"");
        }
        return meta.ToString();
    }

    private static string BuildMergedTitleMeta(string? title)
    {
        string clean = (title ?? "").Trim().Replace("\"", "'");
        return clean.Length == 0 ? "" : $" -metadata:s:a:0 title=\"{clean}\"";
    }

    private static IReadOnlyList<InjectAudioTrackItem> EffectiveTracks(
        bool useAudioOptions, IReadOnlyList<InjectAudioTrackItem>? chosen, IReadOnlyList<ProbedClipInfo> clips)
    {
        if (useAudioOptions && chosen is { Count: > 0 }) return chosen;
        return BuildDefaultExistingTrackItems(clips.MaxBy(c => c.AudioTracks.Count)!);
    }

    private static void WriteHistoryLines(string path, IEnumerable<string> lines)
    {
        // Batch labels and multi-byte text are only read reliably with CRLF line ends
        File.WriteAllText(path, string.Join("\r\n", lines) + "\r\n", new UTF8Encoding(false));
    }

    private static string EscapeForBatch(string command) => command.Replace("%", "%%");

    /// <summary>
    /// Short jobs stay a plain command line. Long jobs, many jobs, and any text with a percent sign (which CMD would
    /// try to expand) go through a batch file that keeps going after a failure but reports it at the end.
    /// </summary>
    /// <summary>Printed by batch files before each job so the window can show "Job 12 of 300".</summary>
    public const string JobMarker = "ClipMixer job";

    private static string FinishCommands(IReadOnlyList<string> commands, string prefix, AppSettings s, bool writeHistoryFiles)
    {
        string joined = string.Join(" && ", commands);
        if (commands.Count < BatchThreshold && joined.Length <= CmdSpilloverCharLimit && !joined.Contains('%'))
            return joined;

        string batPath = Path.Combine(s.GetHistoryDir(), $"{prefix}_{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.bat");
        if (writeHistoryFiles)
        {
            var lines = new List<string>
            {
                "@echo off",
                "setlocal DisableDelayedExpansion",
                "chcp 65001 >nul",
                "set /a FAILED=0"
            };
            for (int i = 0; i < commands.Count; i++)
            {
                lines.Add($"echo {JobMarker} {i + 1} of {commands.Count}");
                // Not "if errorlevel 1": FFmpeg can exit with negative codes, which that test treats as success
                lines.Add(EscapeForBatch(commands[i]) + " || set /a FAILED+=1");
            }
            lines.Add($"if not %FAILED%==0 echo %FAILED% of {commands.Count} FFmpeg jobs failed.");
            lines.Add("if not %FAILED%==0 exit /b 1");
            lines.Add("exit /b 0");
            WriteHistoryLines(batPath, lines);
        }
        return $"call \"{batPath}\"";
    }

    /// <summary>
    /// Encode tab, Audio Only: one FFmpeg job per clip, writing each chosen audio track to its own file.
    /// Tracks are copied untouched unless Audio Options asks for volume, sample rate, channels or loudness changes,
    /// or for the tracks to be mixed into one file; those use the audio codec from Settings.
    /// </summary>
    public static string BuildAudioOnlyCommand(
        IReadOnlyList<ProbedClipInfo> clips,
        AppSettings s,
        IReadOnlyList<InjectAudioTrackItem>? chosenTracks = null,
        bool writeHistoryFiles = true)
    {
        if (clips.Count == 0) return "";
        var prof = s.AudioOnlyProfile;
        bool options = prof.UseAudioOptions;
        bool forceSr = options && prof.AudForceSampleRate && !string.IsNullOrWhiteSpace(prof.AudSampleRate);
        bool forceCh = options && prof.AudForceChannels && !string.IsNullOrWhiteSpace(prof.AudChannels);
        bool loudnorm = options && prof.AudLoudnorm;

        string ff = GetFfmpegInvocation(s);
        string inFlags = FlagsBefore(AppSettings.SanitizeFlags(s.InputFlags));
        string outFlags = GetOutFlags(s).Trim();
        string outDir = GetOutDir(s);
        string encodeExt = InferSettingsAudioExtension(string.IsNullOrWhiteSpace(s.AudReencodeCodec) ? "aac" : s.AudReencodeCodec.Trim());
        string encodeArgs = GetAudioEncodeArgs(s)
            + (forceSr ? $" -ar {prof.AudSampleRate.Trim()}" : "")
            + (forceCh ? $" -ac {prof.AudChannels.Trim()}" : "");

        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var commands = new List<string>();
        foreach (var clip in clips)
        {
            // Two videos with the same name from different folders must not overwrite or skip each other
            string baseName = Path.GetFileNameWithoutExtension(clip.FullPath);
            string name = baseName;
            for (int n = 2; !usedNames.Add(name); n++) name = $"{baseName}_{n}";

            int available = clip.IsUnprobed ? 1 : clip.AudioTracks.Count;
            var tracks = (options && chosenTracks is { Count: > 0 } ? chosenTracks : BuildDefaultExistingTrackItems(clip))
                .Where(t => t.IsEnabled && t.IsExistingTrack && t.SourceStreamIndex >= 0 && t.SourceStreamIndex < available)
                .ToList();
            if (tracks.Count == 0) continue;

            var outputs = new StringBuilder();
            if (options && prof.AudCombineTracks && tracks.Count > 1)
            {
                var mixInputs = new StringBuilder();
                var chains = new List<string>();
                for (int i = 0; i < tracks.Count; i++)
                {
                    if (TryGetVolumeFilter(tracks[i].VolumePercent, out string vf))
                    {
                        chains.Add($"[0:a:{tracks[i].SourceStreamIndex}]{vf}[m{i}]");
                        mixInputs.Append($"[m{i}]");
                    }
                    else
                    {
                        mixInputs.Append($"[0:a:{tracks[i].SourceStreamIndex}]");
                    }
                }
                string mix = $"{mixInputs}amix=inputs={tracks.Count}:duration=longest:dropout_transition=0:normalize=0";
                if (loudnorm) mix += "," + LoudnormFilter(prof);
                chains.Add(mix + "[mix]");
                outputs.Append($" -filter_complex \"{string.Join(";", chains)}\" -map \"[mix]\" {encodeArgs}{BuildMergedTitleMeta(prof.AudCombinedTrackTitle)}{SanitizePureAudioOutFlags(outFlags, encodeExt)} \"{outDir}{name}.{encodeExt}\"");
            }
            else
            {
                foreach (var t in tracks)
                {
                    int index = t.SourceStreamIndex;
                    var filters = new List<string>();
                    if (options && TryGetVolumeFilter(t.VolumePercent, out string vf)) filters.Add(vf);
                    if (loudnorm) filters.Add(LoudnormFilter(prof));
                    bool encode = filters.Count > 0 || forceSr || forceCh;

                    string codec = clip.AudioTracks.Count > index ? clip.AudioTracks[index].Codec : "";
                    string ext = encode ? encodeExt : InferCopyAudioExtension(codec);
                    string title = FfprobeService.FormatDistinctTrackTitle(index, options ? t.CustomTitle : t.OriginalTitle);
                    string slug = Regex.Replace(title, @"[^A-Za-z0-9_-]+", "_").Trim('_');
                    string file = tracks.Count == 1
                        ? $"{outDir}{name}.{ext}"
                        : $"{outDir}{name}_Track{index + 1:D2}{(slug.Length > 0 ? "_" + slug : "")}.{ext}";
                    string codecArgs = encode
                        ? encodeArgs + (filters.Count > 0 ? $" -af \"{string.Join(",", filters)}\"" : "")
                        : "-c:a copy";
                    outputs.Append($" -map 0:a:{index} -vn -sn -dn {codecArgs}{SanitizePureAudioOutFlags(outFlags, ext)} \"{file}\"");
                }
            }
            commands.Add($"{ff} {inFlags}-i \"{clip.FullPath}\"{outputs}");
        }

        if (commands.Count == 0)
            return "[None of the selected clips have an audio track to extract]";
        return FinishCommands(commands, "AudioOnly", s, writeHistoryFiles);
    }

    public static string BuildReencodeCommand(
        IReadOnlyList<ProbedClipInfo> clips,
        bool isCompressed,
        AppSettings s,
        IReadOnlyList<InjectAudioTrackItem>? encodeTracks = null,
        bool writeHistoryFiles = true)
    {
        if (clips.Count == 0) return "";
        string targetCodec = isCompressed ? s.CodecCompressed.Trim() : s.CodecLossless.Trim();
        if (string.IsNullOrEmpty(targetCodec))
            return $"[Set your {(isCompressed ? "Compressed" : "Lossless")} Codec in Settings first]";

        string ff = GetFfmpegInvocation(s);
        ModeRenderProfile profile = isCompressed ? s.CompressedProfile : s.LosslessProfile;
        string qualArgs = isCompressed ? BuildCompressedQualityArgs(s) : "";
        string vfChain = BuildVideoFilterChain(profile);
        string outDir = GetOutDir(s);
        string forcedExt = (isCompressed ? s.OutExtCompressed : s.OutExtLossless).Trim().TrimStart('.').ToLowerInvariant();
        string inFlags = FlagsBefore(AppSettings.SanitizeFlags(s.InputFlags));
        string outFlags = GetOutFlags(s);
        bool limitDur = profile.UseAudioOptions && profile.AudLimitToVideoLength;

        var commands = new List<string>();
        foreach (var c in clips)
        {
            string ext = string.IsNullOrEmpty(forcedExt) ? Path.GetExtension(c.FullPath).TrimStart('.') : forcedExt;
            string outFile = $"{outDir}{Path.GetFileNameWithoutExtension(c.FullPath)}_{targetCodec}.{ext}";

            if (!profile.UseAudioOptions)
            {
                string audArgs = BuildAudioRenderArgs("-c:a copy", profile, s);
                commands.Add($"{ff} {inFlags}-i \"{c.FullPath}\" -map 0:v:0 -map 0:a?{BuildVideoFilterArgs(profile)} -c:v {targetCodec}{qualArgs}{audArgs}{BuildTitleMeta(BuildDefaultExistingTrackItems(c))}{outFlags} \"{outFile}\"");
                continue;
            }

            double clipDur = GetClipVideoDuration(c);
            string durArg = limitDur && clipDur > 0 ? $" -t {FormatExactSeconds(clipDur)}" : "";
            var plan = BuildShuffleMixAudioPlan(
                c,
                EffectiveTracks(true, encodeTracks, new[] { c }),
                profile.AudCombineTracks,
                profile.AudCombinedTrackTitle,
                profile,
                s,
                vfChain: vfChain,
                allowStreamCopyWhenUnfiltered: true);
            commands.Add($"{ff} {inFlags}-i \"{c.FullPath}\"{plan.ExtraInputs}{plan.FilterArg} {plan.MapArgs}{plan.VfArg} -c:v {targetCodec}{qualArgs}{plan.AudEncodeArgs}{plan.MetaArgs}{durArg}{outFlags} \"{outFile}\"");
        }

        return FinishCommands(commands, isCompressed ? "ReEncodeC" : "ReEncodeU", s, writeHistoryFiles);
    }

    /// <summary>
    /// Adds the filter chains that join each chosen audio track across all segments, then mixes or maps them.
    /// Used wherever segments have to be joined with re-encoded audio.
    /// </summary>
    private static (string Maps, string Meta) BuildJoinedAudio(
        List<string> chains,
        List<string> inputs,
        int firstExternalInput,
        int segmentCount,
        Func<int, int, bool> segmentHasTrack,
        Func<int, int> segmentInput,
        Func<int, double> segmentSeconds,
        Func<int, string?> segmentVolume,
        IReadOnlyList<InjectAudioTrackItem> active,
        ModeRenderProfile profile,
        AppSettings s)
    {
        bool options = profile.UseAudioOptions;
        bool forceSr = options && profile.AudForceSampleRate && !string.IsNullOrWhiteSpace(profile.AudSampleRate);
        bool forceCh = options && profile.AudForceChannels && !string.IsNullOrWhiteSpace(profile.AudChannels);
        string sr = forceSr ? profile.AudSampleRate.Trim() : "48000";
        string ch = forceCh ? profile.AudChannels.Trim() : "2";
        string layout = ch == "1" ? "mono" : ch == "6" ? "5.1" : "stereo";
        string format = $"aformat=sample_fmts=fltp:channel_layouts={layout}";
        string resample = s.InjectSyncSafeFlags ? $"aresample={sr}:async=1:first_pts=0" : $"aresample={sr}";
        bool loudnorm = options && profile.AudLoudnorm;

        foreach (int track in active.Where(t => t.IsExistingTrack && t.SourceStreamIndex >= 0).Select(t => t.SourceStreamIndex).Distinct())
        {
            var pads = new StringBuilder();
            for (int i = 0; i < segmentCount; i++)
            {
                if (segmentHasTrack(i, track))
                {
                    string volume = TryGetVolumeFilter(segmentVolume(i), out string vf) ? $",{vf}" : "";
                    chains.Add($"[{segmentInput(i)}:a:{track}]{resample}{volume},{format}[ca_{i}_{track}]");
                }
                else
                {
                    double sec = segmentSeconds(i);
                    chains.Add($"anullsrc=r={sr}:cl={layout}:d={FormatExactSeconds(sec > 0 ? sec : 1.0)},{format}[ca_{i}_{track}]");
                }
                pads.Append($"[ca_{i}_{track}]");
            }
            chains.Add($"{pads}concat=n={segmentCount}:v=0:a=1[cat_a_{track}]");
        }

        int nextExternal = firstExternalInput;
        var specs = new List<string>();
        foreach (var item in active)
        {
            if (item.IsExistingTrack)
            {
                specs.Add($"cat_a_{item.SourceStreamIndex}");
            }
            else
            {
                inputs.Add($"-i \"{item.FullPath}\"");
                specs.Add($"{nextExternal++}:a:0");
            }
        }

        List<string> FiltersFor(InjectAudioTrackItem item)
        {
            var list = new List<string>();
            if (!item.IsExistingTrack && s.InjectSyncSafeFlags) list.Add("aresample=async=1:first_pts=0");
            if (TryGetVolumeFilter(item.VolumePercent, out string vf)) list.Add(vf);
            return list;
        }

        if (options && profile.AudCombineTracks && active.Count > 1)
        {
            var mixInputs = new StringBuilder();
            for (int i = 0; i < active.Count; i++)
            {
                var filters = FiltersFor(active[i]);
                if (filters.Count > 0)
                {
                    chains.Add($"[{specs[i]}]{string.Join(",", filters)}[cmix_{i}]");
                    mixInputs.Append($"[cmix_{i}]");
                }
                else
                {
                    mixInputs.Append($"[{specs[i]}]");
                }
            }
            string amix = $"amix=inputs={active.Count}:duration=longest:dropout_transition=0:normalize=0";
            if (loudnorm) amix += "," + LoudnormFilter(profile);
            chains.Add($"{mixInputs}{amix}[outa]");
            return (" -map \"[outa]\"", BuildMergedTitleMeta(profile.AudCombinedTrackTitle));
        }

        var maps = new StringBuilder();
        for (int i = 0; i < active.Count; i++)
        {
            var filters = FiltersFor(active[i]);
            if (loudnorm) filters.Add(LoudnormFilter(profile));
            if (filters.Count > 0)
            {
                chains.Add($"[{specs[i]}]{string.Join(",", filters)}[outa_{i}]");
                maps.Append($" -map \"[outa_{i}]\"");
            }
            else
            {
                maps.Append(active[i].IsExistingTrack ? $" -map \"[{specs[i]}]\"" : $" -map {specs[i]}");
            }
        }
        string meta = options && profile.AudCombineTracks
            ? BuildMergedTitleMeta(profile.AudCombinedTrackTitle)
            : BuildTitleMeta(active);
        return (maps.ToString(), meta);
    }

    private static string GetJoinedAudioEncodeArgs(ModeRenderProfile p, AppSettings s)
    {
        string args = GetAudioEncodeArgs(s);
        if (p.UseAudioOptions && p.AudForceSampleRate && !string.IsNullOrWhiteSpace(p.AudSampleRate))
            args += $" -ar {p.AudSampleRate.Trim()}";
        if (p.UseAudioOptions && p.AudForceChannels && !string.IsNullOrWhiteSpace(p.AudChannels))
            args += $" -ac {p.AudChannels.Trim()}";
        return args;
    }

    public static string BuildCombineCommand(
        IReadOnlyList<ProbedClipInfo> clips,
        bool noReencode,
        bool targetLossless,
        AppSettings s,
        IReadOnlyList<InjectAudioTrackItem>? combineTracks = null,
        bool writeHistoryFiles = true)
    {
        if (clips.Count < 2) return "";
        string ff = GetFfmpegInvocation(s);
        string outDir = GetOutDir(s);
        string ts = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");

        var prof = s.CombineProfile;
        bool fullCompatible = FfprobeService.CheckConcatCompatibility(clips).IsCompatible;
        bool videoCompatible = FfprobeService.CheckConcatCompatibility(clips, videoOnly: true).IsCompatible;
        bool copyVideo = noReencode && !prof.UseVideoOptions && (prof.UseAudioOptions ? videoCompatible : fullCompatible);

        string forcedExt = (targetLossless && !copyVideo ? s.OutExtLossless : s.OutExtCompressed).Trim().TrimStart('.').ToLowerInvariant();
        string outExt = string.IsNullOrEmpty(forcedExt) ? Path.GetExtension(clips[0].FullPath).TrimStart('.') : forcedExt;
        string outPath = $"{outDir}CombinedOutput_{ts}.{outExt}";

        string inFlags = FlagsBefore(AppSettings.SanitizeFlags(s.InputFlags));
        string outFlags = GetOutFlags(s);
        double totalSec = clips.Sum(GetClipVideoDuration);
        string limitArg = prof.UseAudioOptions && prof.AudLimitToVideoLength && totalSec > 0
            ? $" -t {FormatExactSeconds(totalSec)}"
            : "";

        var tracks = EffectiveTracks(prof.UseAudioOptions, combineTracks, clips);
        var active = tracks.Where(t => t.IsEnabled).ToList();
        var chains = new List<string>();
        var inputs = new List<string>();

        string Finish(string command) => FinishCommands(new[] { command }, "Combined", s, writeHistoryFiles);

        (string Maps, string Meta) JoinAudio(int firstClipInput) => BuildJoinedAudio(
            chains, inputs, firstClipInput + clips.Count, clips.Count,
            (i, t) => t < clips[i].AudioTracks.Count || (clips[i].IsUnprobed && t == 0),
            i => firstClipInput + i,
            i => GetClipVideoDuration(clips[i]),
            _ => null,
            active, prof, s);

        if (copyVideo)
        {
            string listPath = Path.Combine(s.GetHistoryDir(), $"Combined_{ts}.txt");
            if (writeHistoryFiles)
                File.WriteAllLines(listPath, clips.Select(c => ConcatFileLine(c.FullPath)), new UTF8Encoding(false));
            string listInput = $"-f concat -safe 0 -i \"{listPath}\"";

            // -map is required: without it FFmpeg keeps only one audio track. The concat demuxer also drops track titles.
            if (!prof.UseAudioOptions)
                return Finish($"{ff} {inFlags}{listInput} -map 0:v:0 -map 0:a? -c copy{BuildTitleMeta(tracks)}{outFlags} \"{outPath}\"");

            if (fullCompatible)
            {
                var plan = BuildShuffleMixAudioPlan(
                    clips[0],
                    tracks,
                    prof.AudCombineTracks,
                    prof.AudCombinedTrackTitle,
                    prof,
                    s,
                    allowStreamCopyWhenUnfiltered: true);
                return Finish($"{ff} {inFlags}{listInput}{plan.ExtraInputs}{plan.FilterArg} {plan.MapArgs} -c:v copy{plan.AudEncodeArgs}{plan.MetaArgs}{limitArg}{outFlags} \"{outPath}\"");
            }

            // Only the audio differs: copy video from the list (input 0) and join audio from the clips themselves
            if (active.Count == 0)
                return Finish($"{ff} {inFlags}{listInput} -map 0:v:0 -an -c:v copy{limitArg}{outFlags} \"{outPath}\"");

            inputs.Add(listInput);
            inputs.AddRange(clips.Select(c => $"-i \"{c.FullPath}\""));
            var (copyMaps, copyMeta) = JoinAudio(1);
            string copyFilter = chains.Count > 0 ? $" -filter_complex \"{string.Join(";", chains)}\"" : "";
            return Finish($"{ff} {inFlags}{string.Join(" ", inputs)}{copyFilter} -map 0:v:0{copyMaps} -c:v copy {GetJoinedAudioEncodeArgs(prof, s)}{copyMeta}{limitArg}{outFlags} \"{outPath}\"");
        }

        string targetCodec = (targetLossless ? s.CodecLossless : s.CodecCompressed).Trim();
        if (string.IsNullOrEmpty(targetCodec))
            return $"[Set your {(targetLossless ? "Lossless" : "Compressed")} Codec in Settings first]";
        string qualArgs = targetLossless ? "" : BuildCompressedQualityArgs(s);

        bool useVideo = prof.UseVideoOptions;
        string customW = useVideo ? prof.VidWidth.Trim() : "";
        string customH = useVideo ? prof.VidHeight.Trim() : "";
        string customFps = useVideo ? prof.VidFps.Trim() : "";
        bool hasCustomRes = customW.Length > 0 && customH.Length > 0;
        bool quarterTurn = useVideo && prof.VidRotate is "90" or "270";

        int baseW = clips[0].Width > 0 ? clips[0].Width : 1920;
        int baseH = clips[0].Height > 0 ? clips[0].Height : 1080;
        string targetW = hasCustomRes ? customW : (quarterTurn ? baseH : baseW).ToString(CultureInfo.InvariantCulture);
        string targetH = hasCustomRes ? customH : (quarterTurn ? baseW : baseH).ToString(CultureInfo.InvariantCulture);
        string targetFps = customFps.Length > 0 ? customFps : clips[0].GetExactFps().ToString("0.######", CultureInfo.InvariantCulture);

        var videoFilters = BuildOrientationFilters(prof);
        videoFilters.Add(hasCustomRes && prof.VidStretch
            ? $"scale={targetW}:{targetH},setsar=1"
            : $"scale={targetW}:{targetH}:force_original_aspect_ratio=decrease,pad={targetW}:{targetH}:(ow-iw)/2:(oh-ih)/2,setsar=1");
        videoFilters.Add(customFps.Length > 0 && prof.VidInterpolate ? $"minterpolate=fps={targetFps}" : $"fps={targetFps}");
        string perClip = string.Join(",", videoFilters);

        inputs.AddRange(clips.Select(c => $"-i \"{c.FullPath}\""));
        for (int i = 0; i < clips.Count; i++)
            chains.Add($"[{i}:v:0]{perClip}[v{i}]");
        chains.Add($"{string.Concat(Enumerable.Range(0, clips.Count).Select(i => $"[v{i}]"))}concat=n={clips.Count}:v=1:a=0[outv]");

        string audio = " -an";
        if (active.Count > 0)
        {
            var (maps, meta) = JoinAudio(0);
            audio = $"{maps} {GetJoinedAudioEncodeArgs(prof, s)}{meta}";
        }
        return Finish($"{ff} {inFlags}{string.Join(" ", inputs)} -filter_complex \"{string.Join(";", chains)}\" -map \"[outv]\"{audio} -c:v {targetCodec}{qualArgs}{limitArg}{outFlags} \"{outPath}\"");
    }

    private static string ConcatFileLine(string path) => $"file '{path.Replace("'", "'\\''")}'";

    private static (string ExtraInputs, string FilterArg, string VfArg, string MapArgs, string AudEncodeArgs, string MetaArgs) BuildShuffleMixAudioPlan(
        ProbedClipInfo clip,
        IReadOnlyList<InjectAudioTrackItem> tracks,
        bool combineTracks,
        string combinedTrackTitle,
        ModeRenderProfile? renderProf,
        AppSettings s,
        string vfChain = "",
        bool allowStreamCopyWhenUnfiltered = false,
        string? existingVolumePercent = null,
        IReadOnlyList<string>? existingExtraFilters = null)
    {
        var activeTracks = tracks
            .Where(t => t.IsEnabled && (!t.IsExistingTrack || (t.SourceStreamIndex >= 0 && t.SourceStreamIndex < (clip.IsUnprobed ? 1 : clip.AudioTracks.Count))))
            .ToList();

        string baseAudEncode = GetAudioEncodeArgs(s);

        bool forceSr = renderProf != null && renderProf.UseAudioOptions && renderProf.AudForceSampleRate && !string.IsNullOrWhiteSpace(renderProf.AudSampleRate);
        bool forceCh = renderProf != null && renderProf.UseAudioOptions && renderProf.AudForceChannels && !string.IsNullOrWhiteSpace(renderProf.AudChannels);
        bool useLoudnorm = renderProf != null && renderProf.UseAudioOptions && renderProf.AudLoudnorm;

        if (forceSr)
            baseAudEncode += $" -ar {renderProf!.AudSampleRate.Trim()}";
        if (forceCh)
            baseAudEncode += $" -ac {renderProf!.AudChannels.Trim()}";

        string standaloneVfArg = string.IsNullOrEmpty(vfChain) ? "" : $" -vf \"{vfChain}\"";

        if (activeTracks.Count == 0)
        {
            return ("", "", standaloneVfArg, "-map 0:v:0 -an", "", "");
        }

        var extraInputs = new StringBuilder();
        var inputSpecByItem = new Dictionary<InjectAudioTrackItem, string>();
        int nextInputIdx = 1;
        foreach (var item in activeTracks)
        {
            if (item.IsExistingTrack)
            {
                inputSpecByItem[item] = $"0:a:{item.SourceStreamIndex}";
            }
            else
            {
                extraInputs.Append($" -i \"{item.FullPath}\"");
                inputSpecByItem[item] = $"{nextInputIdx}:a:0";
                nextInputIdx++;
            }
        }

        List<string> BuildItemGainFilters(InjectAudioTrackItem item)
        {
            var list = new List<string>();
            if (item.IsExistingTrack && existingExtraFilters != null && existingExtraFilters.Count > 0)
                list.AddRange(existingExtraFilters);
            if (TryGetCombinedVolumeFilter(item.VolumePercent, item.IsExistingTrack ? existingVolumePercent : null, out string vf))
                list.Add(vf);
            return list;
        }

        bool hasExternalStems = nextInputIdx > 1;
        bool anyVol = activeTracks.Any(t => BuildItemGainFilters(t).Count > 0);
        bool canStreamCopy = allowStreamCopyWhenUnfiltered && !hasExternalStems && !combineTracks && !anyVol && !forceSr && !forceCh && !useLoudnorm;

        if (canStreamCopy)
        {
            var copyMaps = new StringBuilder("-map 0:v:0");
            for (int i = 0; i < activeTracks.Count; i++)
            {
                var item = activeTracks[i];
                copyMaps.Append($" -map {inputSpecByItem[item]}");
            }
            return (extraInputs.ToString(), "", standaloneVfArg, copyMaps.ToString(), " -c:a copy", BuildTitleMeta(activeTracks));
        }

        bool useSyncResample = s.InjectSyncSafeFlags && renderProf != null;
        var postFilters = new List<string>();
        if (useSyncResample) postFilters.Add("aresample=async=1:first_pts=0");
        if (useLoudnorm) postFilters.Add(LoudnormFilter(renderProf));

        if (combineTracks)
        {
            var chains = new List<string>();
            string audMapArg;
            if (activeTracks.Count == 1)
            {
                var single = activeTracks[0];
                string spec = inputSpecByItem[single];
                var singleChain = BuildItemGainFilters(single);
                singleChain.AddRange(postFilters);
                if (singleChain.Count > 0)
                {
                    chains.Add($"[{spec}]{string.Join(",", singleChain)}[aout]");
                    audMapArg = "-map \"[aout]\"";
                }
                else
                {
                    audMapArg = $"-map {spec}";
                }
            }
            else
            {
                var mixInputs = new StringBuilder();
                for (int i = 0; i < activeTracks.Count; i++)
                {
                    var item = activeTracks[i];
                    string spec = inputSpecByItem[item];
                    var itemGain = BuildItemGainFilters(item);
                    if (itemGain.Count > 0)
                    {
                        chains.Add($"[{spec}]{string.Join(",", itemGain)}[av{i}]");
                        mixInputs.Append($"[av{i}]");
                    }
                    else
                    {
                        mixInputs.Append($"[{spec}]");
                    }
                }
                string amix = $"amix=inputs={activeTracks.Count}:duration=longest:dropout_transition=0:normalize=0";
                if (postFilters.Count > 0)
                    amix += "," + string.Join(",", postFilters);
                chains.Add($"{mixInputs}{amix}[aout]");
                audMapArg = "-map \"[aout]\"";
            }

            string vMapArg = "-map 0:v:0";
            string outVfArg = standaloneVfArg;
            if (chains.Count > 0 && !string.IsNullOrEmpty(vfChain))
            {
                chains.Insert(0, $"[0:v:0]{vfChain}[vout]");
                vMapArg = "-map \"[vout]\"";
                outVfArg = "";
            }

            string filterArg = chains.Count > 0 ? $" -filter_complex \"{string.Join(";", chains)}\"" : "";
            string metaArgs = BuildMergedTitleMeta(combinedTrackTitle);
            return (extraInputs.ToString(), filterArg, outVfArg, $"{vMapArg} {audMapArg}", " " + baseAudEncode, metaArgs);
        }

        if (!anyVol && postFilters.Count == 0)
        {
            var maps = new StringBuilder("-map 0:v:0");
            for (int i = 0; i < activeTracks.Count; i++)
            {
                var item = activeTracks[i];
                maps.Append($" -map {inputSpecByItem[item]}");
            }
            return (extraInputs.ToString(), "", standaloneVfArg, maps.ToString(), " " + baseAudEncode, BuildTitleMeta(activeTracks));
        }
        else
        {
            var chains = new List<string>();
            var audMaps = new StringBuilder();
            for (int i = 0; i < activeTracks.Count; i++)
            {
                var item = activeTracks[i];
                string spec = inputSpecByItem[item];
                var trackChain = BuildItemGainFilters(item);
                trackChain.AddRange(postFilters);

                if (trackChain.Count > 0)
                {
                    chains.Add($"[{spec}]{string.Join(",", trackChain)}[a{i}]");
                    audMaps.Append($" -map \"[a{i}]\"");
                }
                else
                {
                    audMaps.Append($" -map {spec}");
                }

            }

            string vMapArg = "-map 0:v:0";
            string outVfArg = standaloneVfArg;
            if (chains.Count > 0 && !string.IsNullOrEmpty(vfChain))
            {
                chains.Insert(0, $"[0:v:0]{vfChain}[vout]");
                vMapArg = "-map \"[vout]\"";
                outVfArg = "";
            }

            string filterArg = chains.Count > 0 ? $" -filter_complex \"{string.Join(";", chains)}\"" : "";
            return (extraInputs.ToString(), filterArg, outVfArg, $"{vMapArg}{audMaps}", " " + baseAudEncode, BuildTitleMeta(activeTracks));
        }
    }

    /// <summary>True when the current Clip &amp; Mix settings copy the video instead of re-encoding it.</summary>
    public static bool IsClipVideoCopied(ModeRenderProfile p) => !p.ClipReencodeVideo;

    public static CopyCut ResolveCut(ProbedClipInfo clip, ClipTrimRangeItem r, bool copiesVideo)
    {
        double start = Math.Max(0.0, r.StartSeconds);
        double end = Math.Max(start + 0.001, r.EndSeconds);
        return copiesVideo && clip.FrameIndex is { } index
            ? index.Resolve(start, end)
            : new CopyCut(start, end, null, false, false);
    }

    /// <summary>
    /// Input-side arguments that land exactly on the cut's keyframe. Matroska input needs a nudge because FFmpeg
    /// seeks 3/23 s early there when the video has B-frames, which would select the previous keyframe.
    /// </summary>
    private static string BuildCopySeek(ProbedClipInfo clip, CopyCut cut)
    {
        double length = cut.FrameCount is null && cut.IsExact
            ? Math.Max(cut.End, GetClipVideoDuration(clip)) - cut.Start
            : cut.Duration;
        if (!cut.IsExact)
            return $"-ss {FormatTimecodeWithOptionalMs(cut.Start)} -t {FormatTimecodeWithOptionalMs(length)} -i \"{clip.FullPath}\"";

        double nudge = clip.IsMatroska && clip.HasBFrames ? 0.131434 : 0.0;
        string offset = nudge > 0 ? $"-itsoffset {FormatSeekSeconds(nudge)} " : "";
        return $"{offset}-ss {FormatSeekSeconds(cut.Start + nudge)} -t {FormatExactSeconds(length)} -i \"{clip.FullPath}\"";
    }

    /// <summary>
    /// Input-side arguments for a re-encoded cut. The window sits half a millisecond early so rounding can neither
    /// drop the first frame nor let in the frame that belongs after the end.
    /// </summary>
    private static string BuildReencodeSeek(ProbedClipInfo clip, CopyCut cut)
    {
        double start = Math.Max(0.0, cut.Start - 0.0005);
        double end = cut.End >= GetClipVideoDuration(clip) - 0.0005 ? cut.End : cut.End - 0.0005;
        double leadIn = 0.0;
        if (clip.IsMpegTs)
        {
            // MPEG-TS seeks can land after the keyframe this cut needs. Seek well before it; the negative offset
            // makes FFmpeg discard everything up to the real start. Offsets over 10 s would otherwise be "corrected"
            // as a timestamp jump, which silently exports the wrong footage.
            double keyframe = clip.FrameIndex is { } index ? index.PreviousStart(cut.Start) : cut.Start - 30.0;
            leadIn = Math.Min(start, Math.Max(0.0, cut.Start - keyframe) + 2.0);
        }
        string offset = leadIn > 0 ? $"-dts_delta_threshold 3600 -itsoffset -{FormatExactSeconds(leadIn)} " : "";
        return $"{offset}-ss {FormatExactSeconds(start - leadIn)} -t {FormatExactSeconds(Math.Max(0.001, end - start))} -i \"{clip.FullPath}\"";
    }

    private static (string Codec, string Quality, string Ext) GetClipEncodeTarget(ProbedClipInfo clip, AppSettings s)
    {
        bool lossless = s.ExtractProfile.ClipReencodeVideoMode == "lossless";
        string forcedExt = (lossless ? s.OutExtLossless : s.OutExtCompressed).Trim().TrimStart('.').ToLowerInvariant();
        return (
            (lossless ? s.CodecLossless : s.CodecCompressed).Trim(),
            lossless ? "" : BuildCompressedQualityArgs(s),
            forcedExt.Length > 0 ? forcedExt : lossless ? "mov" : GetSourceExt(clip));
    }

    /// <summary>Output-side arguments that finish the cut: no early audio, no undecodable leading frames, exact last frame.</summary>
    private static string BuildCopyLimits(ProbedClipInfo clip, CopyCut cut, bool copiesAudio)
    {
        if (!cut.IsExact) return "";
        string args = "";
        if (copiesAudio && clip.AudioTracks.Count > 0) args += " -copypriorss:a 0";
        if (cut.IsOpenGop) args += " -copypriorss:v 0";
        if (cut.FrameCount is { } n) args += $" -frames:v {n}";
        return args;
    }

    public static string BuildTimecodeCommand(
        ProbedClipInfo clip,
        IReadOnlyList<ClipTrimRangeItem> ranges,
        AppSettings s,
        IReadOnlyList<InjectAudioTrackItem>? clipTracks = null,
        bool writeHistoryFiles = true)
    {
        if (writeHistoryFiles) LastStitchTempDir = null;
        if (ranges is null || ranges.Count == 0) return "";
        var prof = s.ExtractProfile;
        var tracks = EffectiveTracks(prof.UseAudioOptions, clipTracks, new[] { clip });
        bool copiesVideo = IsClipVideoCopied(prof);
        var cuts = ranges.Select(r => ResolveCut(clip, r, copiesVideo)).ToList();
        bool reencodeAudio = prof.ClipReencodeAudio || GetClipForcedAudioReencodeReasons(prof, ranges, tracks).Count > 0;

        var target = GetClipEncodeTarget(clip, s);
        if (!copiesVideo && target.Codec.Length == 0)
            return $"[Set your {(prof.ClipReencodeVideoMode == "lossless" ? "Lossless" : "Compressed")} Codec in Settings first]";

        if (ranges.Count > 1 && prof.ClipCombineIntoOne)
        {
            return copiesVideo
                ? BuildStitchedCopy(clip, ranges, cuts, s, tracks, reencodeAudio, writeHistoryFiles)
                : BuildStitchedReencode(clip, ranges, cuts, s, tracks, writeHistoryFiles);
        }

        string ff = GetFfmpegInvocation(s);
        string inFlags = FlagsBefore(AppSettings.SanitizeFlags(s.InputFlags));
        string outFlags = GetOutFlags(s);
        string outBase = $"{GetOutDir(s)}{Path.GetFileNameWithoutExtension(clip.FullPath)}_CLIP_";
        string ext = copiesVideo ? GetSourceExt(clip) : target.Ext;
        string videoArgs = copiesVideo ? "-c:v copy" : $"-c:v {target.Codec}{target.Quality}";
        int rnd = Random.Shared.Next(1000, 9999);
        var commands = new List<string>();

        for (int i = 0; i < ranges.Count; i++)
        {
            var cut = cuts[i];
            string outFile = ranges.Count == 1
                ? $"{outBase}{rnd}.{ext}"
                : $"{outBase}{i + 1:D2}_{FileSlug(cut.Start)}_to_{FileSlug(cut.End)}_{rnd}.{ext}";
            string seek = copiesVideo ? BuildCopySeek(clip, cut) : BuildReencodeSeek(clip, cut);

            if (prof.UseAudioOptions)
            {
                var plan = BuildShuffleMixAudioPlan(
                    clip,
                    tracks,
                    prof.AudCombineTracks,
                    prof.AudCombinedTrackTitle,
                    prof,
                    s,
                    allowStreamCopyWhenUnfiltered: !reencodeAudio,
                    existingVolumePercent: ranges[i].VolumePercent);
                string limits = BuildClipLimits(clip, cut, copiesVideo, plan.AudEncodeArgs.Contains("-c:a copy"));
                string limitArg = prof.AudLimitToVideoLength ? $" -t {FormatExactSeconds(cut.Duration)}" : "";
                commands.Add($"{ff} {inFlags}{seek}{plan.ExtraInputs}{plan.FilterArg} {plan.MapArgs} {videoArgs}{plan.AudEncodeArgs}{plan.MetaArgs}{limits}{limitArg}{outFlags} \"{outFile}\"");
            }
            else
            {
                string? volume = TryGetVolumeFilter(ranges[i].VolumePercent, out string vf) ? vf : null;
                string audArgs = BuildAudioRenderArgs(reencodeAudio ? GetAudioEncodeArgs(s) : "-c:a copy", prof, s, volume);
                string limits = BuildClipLimits(clip, cut, copiesVideo, audArgs.Contains("-c:a copy"));
                commands.Add($"{ff} {inFlags}{seek} -map 0:v:0 -map 0:a? {videoArgs}{audArgs}{BuildTitleMeta(tracks)}{limits}{outFlags} \"{outFile}\"");
            }
        }
        return FinishCommands(commands, "ClipExtract", s, writeHistoryFiles);
    }

    /// <summary>Copied audio must not begin at the keyframe FFmpeg seeked to when re-encoded video begins later.</summary>
    private static string BuildClipLimits(ProbedClipInfo clip, CopyCut cut, bool copiesVideo, bool copiesAudio) =>
        copiesVideo ? BuildCopyLimits(clip, cut, copiesAudio)
        : copiesAudio && clip.AudioTracks.Count > 0 ? " -copypriorss:a 0"
        : "";

    private static string GetSourceExt(ProbedClipInfo clip)
    {
        string ext = Path.GetExtension(clip.FullPath).TrimStart('.');
        return ext.Length == 0 ? "mp4" : ext;
    }

    private static string FileSlug(double seconds) =>
        FormatTimecodeWithOptionalMs(seconds).Replace(":", "-").Replace(".", "ms");

    public const string StitchTempPrefix = "_ClipMixerTemp_";

    /// <summary>Temporary folder of the last built job, or null when it was not a stitched copy.</summary>
    public static string? LastStitchTempDir { get; private set; }

    public static async Task CleanUpStitchTempAsync(string? dir)
    {
        if (dir is null || !Path.GetFileName(dir).StartsWith(StitchTempPrefix, StringComparison.Ordinal)) return;
        for (int attempt = 0; attempt < 5 && Directory.Exists(dir); attempt++)
        {
            try
            {
                foreach (string f in Directory.GetFiles(dir, "seg*.*")) File.Delete(f);
                Directory.Delete(dir); // Only succeeds when nothing else is in it
            }
            catch
            {
                await Task.Delay(400); // FFmpeg can hold the file briefly after being stopped
            }
        }
    }

    /// <summary>
    /// Copies each range to its own temporary segment, then joins the segments. Joining ranges directly from the
    /// source misplaces frames at the seams because the concat demuxer cannot stop on an exact frame.
    /// </summary>
    private static string BuildStitchedCopy(
        ProbedClipInfo clip,
        IReadOnlyList<ClipTrimRangeItem> ranges,
        IReadOnlyList<CopyCut> cuts,
        AppSettings s,
        IReadOnlyList<InjectAudioTrackItem> tracks,
        bool reencodeAudio,
        bool writeHistoryFiles)
    {
        var prof = s.ExtractProfile;
        string ff = GetFfmpegInvocation(s);
        string outDir = GetOutDir(s);
        string ext = GetSourceExt(clip);
        int rnd = Random.Shared.Next(1000, 9999);
        string ts = DateTime.Now.ToString("yyyy-MM-dd_HH-mm-ss");
        string inFlags = FlagsBefore(AppSettings.SanitizeFlags(s.InputFlags));
        string outPath = $"{outDir}{Path.GetFileNameWithoutExtension(clip.FullPath)}_CLIP_COMBINED_{rnd}.{ext}";
        string tempDir = $"{outDir}{StitchTempPrefix}{ts}_{rnd}";
        string listPath = Path.Combine(s.GetHistoryDir(), $"ClipCombined_{ts}_{rnd}.txt");
        string batPath = Path.Combine(s.GetHistoryDir(), $"ClipCombined_{ts}_{rnd}.bat");

        var segFiles = new List<string>();
        var segCommands = new List<string>();
        var listLines = new List<string>();
        var volumeFilters = new List<string>();
        double at = 0.0;
        for (int i = 0; i < ranges.Count; i++)
        {
            string seg = $"{tempDir}\\seg{i + 1:D3}.{ext}";
            segFiles.Add(seg);
            segCommands.Add($"{ff} {inFlags}{BuildCopySeek(clip, cuts[i])} -map 0:v:0 -map 0:a? -c copy{BuildCopyLimits(clip, cuts[i], true)} \"{seg}\"");
            listLines.Add(ConcatFileLine(seg));
            // Without a frame index the real segment length is unknown, so let FFmpeg measure the file instead
            if (cuts[i].IsExact) listLines.Add($"duration {FormatExactSeconds(cuts[i].Duration)}");
            if (TryGetVolumeFilter(ranges[i].VolumePercent, out string vf))
                volumeFilters.Add($"{vf}:enable='gte(t,{FormatExactSeconds(at)})*lt(t,{FormatExactSeconds(at + cuts[i].Duration)})'");
            at += cuts[i].Duration;
        }

        string join;
        string listInput = $"-f concat -safe 0 -i \"{listPath}\"";
        if (prof.UseAudioOptions)
        {
            var plan = BuildShuffleMixAudioPlan(
                clip,
                tracks,
                prof.AudCombineTracks,
                prof.AudCombinedTrackTitle,
                prof,
                s,
                allowStreamCopyWhenUnfiltered: !reencodeAudio,
                existingExtraFilters: volumeFilters);
            string limitArg = prof.AudLimitToVideoLength ? $" -t {FormatExactSeconds(at)}" : "";
            join = $"{ff} {inFlags}{listInput}{plan.ExtraInputs}{plan.FilterArg} {plan.MapArgs} -c:v copy{plan.AudEncodeArgs}{plan.MetaArgs}{limitArg}{GetOutFlags(s)} \"{outPath}\"";
        }
        else
        {
            string? volume = volumeFilters.Count > 0 ? string.Join(",", volumeFilters) : null;
            string audArgs = BuildAudioRenderArgs(reencodeAudio ? GetAudioEncodeArgs(s) : "-c:a copy", prof, s, volume);
            join = $"{ff} {inFlags}{listInput} -map 0:v:0 -map 0:a? -c:v copy{audArgs}{BuildTitleMeta(tracks)}{GetOutFlags(s)} \"{outPath}\"";
        }

        if (writeHistoryFiles)
        {
            LastStitchTempDir = tempDir;
            File.WriteAllLines(listPath, listLines, new UTF8Encoding(false));
            var lines = new List<string>
            {
                "@echo off",
                "setlocal DisableDelayedExpansion",
                "chcp 65001 >nul",
                "set RESULT=1",
                EscapeForBatch($"mkdir \"{tempDir}\" || goto done")
            };
            lines.AddRange(segCommands.Select(c => EscapeForBatch(c + " || goto cleanup")));
            lines.Add(EscapeForBatch(join + " || goto cleanup"));
            lines.Add("set RESULT=0");
            lines.Add(":cleanup");
            lines.AddRange(segFiles.Select(f => EscapeForBatch($"if exist \"{f}\" del /q \"{f}\"")));
            lines.Add(EscapeForBatch($"rmdir \"{tempDir}\""));
            lines.Add(":done");
            lines.Add("exit /b %RESULT%");
            WriteHistoryLines(batPath, lines);
        }
        return $"call \"{batPath}\"";
    }

    private static string BuildStitchedReencode(
        ProbedClipInfo clip,
        IReadOnlyList<ClipTrimRangeItem> ranges,
        IReadOnlyList<CopyCut> cuts,
        AppSettings s,
        IReadOnlyList<InjectAudioTrackItem> tracks,
        bool writeHistoryFiles)
    {
        var prof = s.ExtractProfile;
        var (targetCodec, qualArgs, ext) = GetClipEncodeTarget(clip, s);
        int rnd = Random.Shared.Next(1000, 9999);
        string outPath = $"{GetOutDir(s)}{Path.GetFileNameWithoutExtension(clip.FullPath)}_CLIP_COMBINED_{rnd}.{ext}";
        string ff = GetFfmpegInvocation(s);
        string inFlags = FlagsBefore(AppSettings.SanitizeFlags(s.InputFlags));
        double totalSec = cuts.Sum(c => c.Duration);
        string limitArg = prof.UseAudioOptions && prof.AudLimitToVideoLength ? $" -t {FormatExactSeconds(totalSec)}" : "";

        var inputs = cuts.Select(c => BuildReencodeSeek(clip, c)).ToList();
        var chains = new List<string>();
        for (int i = 0; i < ranges.Count; i++)
            chains.Add($"[{i}:v:0]setsar=1[v{i}]");
        chains.Add($"{string.Concat(Enumerable.Range(0, ranges.Count).Select(i => $"[v{i}]"))}concat=n={ranges.Count}:v=1:a=0[outv]");

        var active = tracks.Where(t => t.IsEnabled).ToList();
        string audio = " -an";
        if (active.Count > 0)
        {
            var (maps, meta) = BuildJoinedAudio(
                chains, inputs, ranges.Count, ranges.Count,
                (_, t) => t < clip.AudioTracks.Count || (clip.IsUnprobed && t == 0),
                i => i,
                i => cuts[i].Duration,
                i => ranges[i].VolumePercent,
                active, prof, s);
            audio = $"{maps} {GetJoinedAudioEncodeArgs(prof, s)}{meta}";
        }
        string command = $"{ff} {inFlags}{string.Join(" ", inputs)} -filter_complex \"{string.Join(";", chains)}\" -map \"[outv]\"{audio} -c:v {targetCodec}{qualArgs}{limitArg}{GetOutFlags(s)} \"{outPath}\"";
        return FinishCommands(new[] { command }, "ClipCombined", s, writeHistoryFiles);
    }

    public static bool IsLosslessAudioCodec(string codec)
    {
        string c = (codec ?? "").Trim().ToLowerInvariant();
        return c.StartsWith("pcm_") || c == "flac" || c == "alac";
    }

    private static string InferCopyAudioExtension(string streamCodec)
    {
        string c = (streamCodec ?? "").Trim().ToLowerInvariant();
        if (c.StartsWith("pcm_")) return "wav";
        return c switch
        {
            "aac" or "alac" => "m4a",
            "mp3" => "mp3",
            "opus" => "opus",
            "vorbis" => "ogg",
            "flac" => "flac",
            "ac3" => "ac3",
            "eac3" => "eac3",
            _ => "mka"
        };
    }

    private static string InferSettingsAudioExtension(string encoderName)
    {
        string c = (encoderName ?? "").Trim().ToLowerInvariant();
        if (c.StartsWith("pcm_")) return "wav";
        return c switch
        {
            "aac" or "alac" => "m4a",
            "libmp3lame" or "mp3" => "mp3",
            "libopus" or "opus" => "opus",
            "libvorbis" or "vorbis" => "ogg",
            "flac" => "flac",
            "ac3" => "ac3",
            "eac3" => "eac3",
            _ => "mka"
        };
    }

    private static string SanitizePureAudioOutFlags(string cleanOut, string ext)
    {
        if (string.IsNullOrWhiteSpace(cleanOut)) return "";
        string lowerExt = ext.Trim().TrimStart('.').ToLowerInvariant();
        if (lowerExt is "m4a" or "mp4" or "mov")
            return " " + cleanOut;

        string stripped = Regex.Replace(cleanOut, @"(?:^|\s)-movflags\s+\+?faststart(?=\s|$)", " ", RegexOptions.IgnoreCase);
        stripped = Regex.Replace(stripped, @"\s+", " ").Trim();
        return string.IsNullOrEmpty(stripped) ? "" : " " + stripped;
    }

    public static string BuildSingleTrackExtractCommand(
        ProbedClipInfo clip,
        InjectAudioTrackItem item,
        bool useSettingsCodec,
        AppSettings s,
        out string outFilePath,
        bool writeHistoryFiles = true)
    {
        outFilePath = "";
        if (clip.AudioTracks.Count == 0 || !item.IsExistingTrack) return "";

        int trackIdx = Math.Clamp(item.SourceStreamIndex, 0, Math.Max(0, clip.AudioTracks.Count - 1));
        var tr = clip.AudioTracks[trackIdx];

        string ff = GetFfmpegInvocation(s);
        string outDir = GetOutDir(s);
        string nameNoExt = Path.GetFileNameWithoutExtension(clip.FullPath);
        string cleanIn = AppSettings.SanitizeFlags(s.InputFlags);
        string cleanOut = AppSettings.SanitizeFlags(s.OutputFlags);
        string inFlags = string.IsNullOrWhiteSpace(cleanIn) ? "" : cleanIn + " ";

        string audCodec = string.IsNullOrWhiteSpace(s.AudReencodeCodec) ? "aac" : s.AudReencodeCodec.Trim();

        string codecArgs;
        string ext;
        if (useSettingsCodec)
        {
            codecArgs = GetAudioEncodeArgs(s);
            if (TryGetVolumeFilter(item.VolumePercent, out string volFilter))
                codecArgs += $" -af \"{volFilter}\"";
            ext = InferSettingsAudioExtension(audCodec);
        }
        else
        {
            codecArgs = "-c:a copy";
            ext = InferCopyAudioExtension(tr.Codec);
        }

        string chosenTitle = !string.IsNullOrWhiteSpace(item.CustomTitle)
            ? item.CustomTitle.Trim()
            : FfprobeService.FormatDistinctTrackTitle(trackIdx, tr.Title);
        string safeTitle = string.IsNullOrWhiteSpace(chosenTitle)
            ? ""
            : "_" + Regex.Replace(chosenTitle, @"[^A-Za-z0-9_-]+", "_").Trim('_');
        if (safeTitle == "_") safeTitle = "";

        string audioOutFlags = SanitizePureAudioOutFlags(cleanOut, ext);
        outFilePath = $"{outDir}{nameNoExt}_Track{trackIdx + 1:D2}{safeTitle}.{ext}";

        string fullCmd = $"{ff} {inFlags}-i \"{clip.FullPath}\" -map 0:a:{trackIdx} -vn {codecArgs}{audioOutFlags} \"{outFilePath}\"";
        return FinishCommands(new[] { fullCmd }, "AudioExtract", s, writeHistoryFiles);
    }
}
