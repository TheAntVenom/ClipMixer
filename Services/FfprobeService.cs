using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;

namespace AntVenomClipMixer.Services;

public sealed record ProbedAudioTrack(
    int AudioIndex,
    string Codec,
    string BitrateLabel,
    int SampleRate,
    int Channels,
    string Title,
    double DurationSec,
    double StartTimeSec);

public sealed record ProbedClipInfo(
    string FullPath,
    string FileName,
    string FileSizeLabel,
    double DurationSec,
    string VideoCodec,
    int Width,
    int Height,
    string FrameRateRaw,
    string FrameRateDisplay,
    string PixelFormat,
    double VideoStartTimeSec,
    double VideoDurationSec,
    List<ProbedAudioTrack> AudioTracks)
{
    public string AvgFrameRateRaw { get; init; } = "";
    public string FormatName { get; init; } = "";
    public double FormatStartSec { get; init; }
    public bool HasBFrames { get; init; }

    /// <summary>Filled in the background for Clip &amp; Mix. Null until read, or when it could not be read.</summary>
    public VideoFrameIndex? FrameIndex { get; set; }

    public bool IsMp4Family => FormatName.Contains("mp4", StringComparison.OrdinalIgnoreCase);
    public bool IsMatroska => FormatName.Contains("matroska", StringComparison.OrdinalIgnoreCase);
    public bool IsMpegTs => FormatName.Equals("mpegts", StringComparison.OrdinalIgnoreCase);
    public bool IsUnprobed => VideoCodec == "unprobed";

    public string FormatFiveLineSummary()
    {
        string trackCount = AudioTracks.Count == 1
            ? "1 audio track"
            : $"{AudioTracks.Count} audio tracks";
        string audDetail = AudioTracks.Count > 0
            ? $" ({AudioTracks[0].Codec} · {AudioTracks[0].SampleRate} Hz · {AudioTracks[0].Channels} ch)"
            : "";
        string durText = FfmpegScriptBuilder.FormatHHMMSS((int)Math.Round(DurationSec));

        return string.Join(Environment.NewLine,
            $"File: {FileName}",
            $"Video: {VideoCodec} codec · {Width}x{Height} · {FrameRateDisplay} fps · {PixelFormat}",
            $"Audio: {trackCount}{audDetail}",
            $"Length & Size: {durText} · {FileSizeLabel}",
            $"Path: {FullPath}");
    }

    public double GetExactFps()
    {
        static double ParseRate(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw)) return 0.0;
            string cleaned = raw.Trim();
            if (cleaned.Contains('/'))
            {
                string[] parts = cleaned.Split('/');
                if (parts.Length == 2 &&
                    double.TryParse(parts[0], NumberStyles.Float, CultureInfo.InvariantCulture, out double num) &&
                    double.TryParse(parts[1], NumberStyles.Float, CultureInfo.InvariantCulture, out double den) &&
                    den > 0.0 && num > 0.0)
                {
                    return num / den;
                }
            }
            if (double.TryParse(cleaned, NumberStyles.Float, CultureInfo.InvariantCulture, out double scalar) &&
                !double.IsNaN(scalar) && !double.IsInfinity(scalar) && scalar > 0.0)
            {
                return scalar;
            }
            return 0.0;
        }

        // r_frame_rate is exact for constant-rate video but can be far too high for variable-rate video
        double fps = ParseRate(FrameRateRaw);
        double avg = ParseRate(AvgFrameRateRaw);
        if (avg > 0.0 && (fps <= 0.0 || Math.Abs(fps - avg) / avg > 0.02)) fps = avg;
        if (fps <= 0.0) fps = ParseRate(FrameRateDisplay);
        return fps > 0.0 ? fps : 60.0;
    }
}

public static class FfprobeService
{
    public static string FormatFileSize(string filePath)
    {
        try
        {
            var info = new FileInfo(filePath);
            if (!info.Exists) return "Unknown size";
            double mb = info.Length / (1024.0 * 1024.0);
            return mb >= 1024.0
                ? $"{mb / 1024.0:F2} GB"
                : $"{mb:F1} MB";
        }
        catch
        {
            return "Unknown size";
        }
    }

    private static bool IsMuchLower(string avgRaw, string nominalRaw)
    {
        static double Rate(string raw)
        {
            var p = raw.Split('/');
            return p.Length == 2 &&
                   double.TryParse(p[0], CultureInfo.InvariantCulture, out double n) &&
                   double.TryParse(p[1], CultureInfo.InvariantCulture, out double d) && d > 0 ? n / d : 0;
        }
        double avg = Rate(avgRaw), nominal = Rate(nominalRaw);
        return avg > 0 && nominal > avg * 1.02;
    }

    private static string FormatCleanFps(string raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "60";
        var parts = raw.Split('/');
        if (parts.Length == 2 &&
            double.TryParse(parts[0], CultureInfo.InvariantCulture, out double num) &&
            double.TryParse(parts[1], CultureInfo.InvariantCulture, out double den) &&
            den > 0)
        {
            double fps = num / den;
            return Math.Abs(fps - Math.Round(fps)) < 0.02
                ? ((int)Math.Round(fps)).ToString(CultureInfo.InvariantCulture)
                : fps.ToString("F2", CultureInfo.InvariantCulture);
        }
        return raw;
    }

    private static string ParseAudioBitrateLabel(JsonElement st)
    {
        if (st.TryGetProperty("bit_rate", out var brp) &&
            long.TryParse(brp.GetString(), CultureInfo.InvariantCulture, out long bps) &&
            bps > 0)
        {
            return $"{Math.Max(1, (int)Math.Round(bps / 1000.0))}k";
        }

        if (st.TryGetProperty("tags", out var tags))
        {
            foreach (var prop in tags.EnumerateObject())
            {
                if ((prop.Name.Equals("BPS", StringComparison.OrdinalIgnoreCase) ||
                     prop.Name.StartsWith("BPS-", StringComparison.OrdinalIgnoreCase)) &&
                    long.TryParse(prop.Value.GetString(), CultureInfo.InvariantCulture, out long tagBps) &&
                    tagBps > 0)
                {
                    return $"{Math.Max(1, (int)Math.Round(tagBps / 1000.0))}k";
                }
            }
        }

        return "";
    }

    private static readonly HashSet<string> GenericMuxerTrackNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "SoundHandler",
        "AudioHandler",
        "VideoHandler",
        "SubtitleHandler",
        "Core Media Audio",
        "Core Media Video",
        "Sound Media Handler",
        "Apple Sound Media Handler",
        "GPAC ISO Audio Handler",
        "L-SMASH Audio Handler",
        "MainConcept MP4 Sound Media Handler",
        "Media Handler",
        "Audio Handler"
    };

    public static string SanitizeTrackTitleChars(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        return raw
            .Replace("\0", "")
            .Replace("\r", "")
            .Replace("\n", "")
            .Replace("\uFEFF", "")
            .Trim();
    }

    public static bool IsGenericMuxerTrackTitle(string? raw)
    {
        string trimmed = SanitizeTrackTitleChars(raw);
        if (trimmed.Length == 0) return true;
        if (GenericMuxerTrackNames.Contains(trimmed)) return true;
        if (trimmed.EndsWith("SoundHandler", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("AudioHandler", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("Media Handler", StringComparison.OrdinalIgnoreCase) ||
            trimmed.EndsWith("Audio Handler", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("ISO Media", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("GPAC ", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return false;
    }

    public static string CleanTrackTitle(string? raw)
    {
        string cleaned = SanitizeTrackTitleChars(raw);
        return IsGenericMuxerTrackTitle(cleaned) ? "" : cleaned;
    }

    public static string FormatDistinctTrackTitle(int zeroBasedIndex, string? rawTitle)
    {
        string cleaned = CleanTrackTitle(rawTitle);
        if (cleaned.Length == 0) return "";

        var m = Regex.Match(
            cleaned,
            @"^(?:audio\s+|video\s+)?track\s*0*(\d+)$",
            RegexOptions.IgnoreCase);
        if (m.Success && int.TryParse(m.Groups[1].Value, out int n) && n == zeroBasedIndex + 1)
            return "";

        return cleaned;
    }

    private static string ParseAudioTrackTitle(JsonElement st)
    {
        if (!st.TryGetProperty("tags", out var tags) || tags.ValueKind != JsonValueKind.Object)
            return "";

        string? explicitTitle = null;
        string? localizedTitle = null;
        string? handlerName = null;

        foreach (var prop in tags.EnumerateObject())
        {
            if (prop.Value.ValueKind != JsonValueKind.String) continue;
            string val = SanitizeTrackTitleChars(prop.Value.GetString());
            if (val.Length == 0) continue;

            if (prop.Name.Equals("title", StringComparison.OrdinalIgnoreCase) ||
                prop.Name.Equals("track_name", StringComparison.OrdinalIgnoreCase) ||
                prop.Name.Equals("name", StringComparison.OrdinalIgnoreCase))
            {
                explicitTitle ??= val;
            }
            else if (prop.Name.StartsWith("title-", StringComparison.OrdinalIgnoreCase))
            {
                localizedTitle ??= val;
            }
            else if (prop.Name.Equals("handler_name", StringComparison.OrdinalIgnoreCase))
            {
                handlerName ??= val;
            }
        }

        if (!IsGenericMuxerTrackTitle(explicitTitle))
            return explicitTitle!;
        if (!IsGenericMuxerTrackTitle(localizedTitle))
            return localizedTitle!;
        if (!IsGenericMuxerTrackTitle(handlerName))
            return handlerName!;

        return "";
    }

    public static string ResolveFfprobeExe(string ffmpegExePath)
    {
        if (!string.IsNullOrWhiteSpace(ffmpegExePath))
        {
            string candidate = Path.Combine(
                Path.GetDirectoryName(ffmpegExePath.Trim('"')) ?? "",
                "ffprobe.exe");
            if (File.Exists(candidate))
                return candidate;
        }
        return "ffprobe";
    }

    public static async Task<ProbedClipInfo> ProbeClipAsync(string filePath, string ffmpegExePath)
    {
        string sizeLabel = FormatFileSize(filePath);
        string ffprobe = ResolveFfprobeExe(ffmpegExePath);
        var psi = new ProcessStartInfo
        {
            FileName = ffprobe,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string a in new[] { "-v", "error", "-print_format", "json", "-show_format", "-show_streams", filePath })
            psi.ArgumentList.Add(a);

        try
        {
            using var proc = Process.Start(psi)!;
            // Both pipes must be drained or ffprobe can block forever on a damaged file that logs many errors
            Task<string> errTask = proc.StandardError.ReadToEndAsync();
            string json = await proc.StandardOutput.ReadToEndAsync();
            await errTask;
            await proc.WaitForExitAsync();

            using var doc = JsonDocument.Parse(json);
            double formatDur = 0, formatStart = 0;
            string formatName = "";
            if (doc.RootElement.TryGetProperty("format", out var fmtInfo))
            {
                formatName = fmtInfo.TryGetProperty("format_name", out var fnp) ? fnp.GetString() ?? "" : "";
                if (fmtInfo.TryGetProperty("start_time", out var fsp))
                    double.TryParse(fsp.GetString(), CultureInfo.InvariantCulture, out formatStart);
            }
            if (doc.RootElement.TryGetProperty("format", out var fmt) &&
                fmt.TryGetProperty("duration", out var durProp) &&
                double.TryParse(durProp.GetString(), CultureInfo.InvariantCulture, out double d))
            {
                formatDur = d;
            }

            string vCodec = "unknown", pixFmt = "unknown", fps = "60/1", avgFps = "";
            bool hasBFrames = false;
            int width = 0, height = 0;
            double vStart = 0, vDur = formatDur;
            var audioTracks = new List<ProbedAudioTrack>();
            int audCounter = 0;

            if (doc.RootElement.TryGetProperty("streams", out var streams))
            {
                foreach (var st in streams.EnumerateArray())
                {
                    string type = st.TryGetProperty("codec_type", out var ct) ? ct.GetString() ?? "" : "";
                    bool isCoverArt = st.TryGetProperty("disposition", out var disp) &&
                                      disp.TryGetProperty("attached_pic", out var pic) && pic.GetInt32() == 1;
                    if (type == "video" && vCodec == "unknown" && !isCoverArt)
                    {
                        vCodec = st.TryGetProperty("codec_name", out var cn) ? cn.GetString() ?? "unknown" : "unknown";
                        width = st.TryGetProperty("width", out var wp) ? wp.GetInt32() : 0;
                        height = st.TryGetProperty("height", out var hp) ? hp.GetInt32() : 0;
                        pixFmt = st.TryGetProperty("pix_fmt", out var pf) ? pf.GetString() ?? "unknown" : "unknown";
                        fps = st.TryGetProperty("r_frame_rate", out var rf) ? rf.GetString() ?? "60/1" : "60/1";
                        avgFps = st.TryGetProperty("avg_frame_rate", out var af) ? af.GetString() ?? "" : "";
                        hasBFrames = st.TryGetProperty("has_b_frames", out var hb) && hb.GetInt32() > 0;
                        if (st.TryGetProperty("start_time", out var vst))
                            double.TryParse(vst.GetString(), CultureInfo.InvariantCulture, out vStart);
                        if (st.TryGetProperty("duration", out var vdp))
                            double.TryParse(vdp.GetString(), CultureInfo.InvariantCulture, out vDur);
                    }
                    else if (type == "audio")
                    {
                        string aCodec = st.TryGetProperty("codec_name", out var acn) ? acn.GetString() ?? "aac" : "aac";
                        int sr = st.TryGetProperty("sample_rate", out var srp) && int.TryParse(srp.GetString(), out int parsedSr) ? parsedSr : 48000;
                        int ch = st.TryGetProperty("channels", out var chp) ? chp.GetInt32() : 2;
                        double aStart = 0, aDur = formatDur;
                        if (st.TryGetProperty("start_time", out var ast))
                            double.TryParse(ast.GetString(), CultureInfo.InvariantCulture, out aStart);
                        if (st.TryGetProperty("duration", out var adp))
                            double.TryParse(adp.GetString(), CultureInfo.InvariantCulture, out aDur);

                        string aBitrate = ParseAudioBitrateLabel(st);
                        string title = ParseAudioTrackTitle(st);

                        audioTracks.Add(new ProbedAudioTrack(audCounter++, aCodec, aBitrate, sr, ch, title, aDur, aStart));
                    }
                }
            }

            // Many ffprobe builds ignore MP4/MOV track-level user data boxes (trak -> udta -> name / meta / ©nam / titl)
            // that OBS Studio, FFmpeg movenc, and LAV Splitter (MPC-HC) use for custom per-track audio titles.
            if (audioTracks.Count == 0 || audioTracks.Any(t => string.IsNullOrWhiteSpace(t.Title)))
            {
                var mp4Info = await Task.Run(() => Mp4TrackTitleReader.TryRead(filePath));
                if (mp4Info is not null && mp4Info.Tracks.Count > 0)
                {
                    if (formatDur <= 0 && mp4Info.DurationSec > 0)
                        formatDur = mp4Info.DurationSec;

                    if (audioTracks.Count == 0)
                    {
                        audioTracks.AddRange(mp4Info.Tracks);
                    }
                    else
                    {
                        int count = Math.Min(audioTracks.Count, mp4Info.Tracks.Count);
                        for (int i = 0; i < count; i++)
                        {
                            if (string.IsNullOrWhiteSpace(audioTracks[i].Title) &&
                                !string.IsNullOrWhiteSpace(mp4Info.Tracks[i].Title))
                            {
                                audioTracks[i] = audioTracks[i] with { Title = mp4Info.Tracks[i].Title };
                            }
                            if (string.IsNullOrWhiteSpace(audioTracks[i].BitrateLabel) &&
                                !string.IsNullOrWhiteSpace(mp4Info.Tracks[i].BitrateLabel))
                            {
                                audioTracks[i] = audioTracks[i] with { BitrateLabel = mp4Info.Tracks[i].BitrateLabel };
                            }
                        }
                    }
                }
            }

            return new ProbedClipInfo(
                filePath, Path.GetFileName(filePath), sizeLabel, formatDur,
                vCodec, width, height, fps, FormatCleanFps(IsMuchLower(avgFps, fps) ? avgFps : fps), pixFmt, vStart, vDur, audioTracks)
            {
                AvgFrameRateRaw = avgFps,
                FormatName = formatName,
                FormatStartSec = formatStart,
                HasBFrames = hasBFrames
            };
        }
        catch
        {
            var mp4Fallback = await Task.Run(() => Mp4TrackTitleReader.TryRead(filePath));
            double dur = mp4Fallback?.DurationSec ?? 0;
            var fallbackTracks = mp4Fallback?.Tracks ?? new List<ProbedAudioTrack>();
            return new ProbedClipInfo(
                filePath, Path.GetFileName(filePath), sizeLabel, dur,
                "unprobed", 1920, 1080, "60/1", "60", "yuv420p", 0, dur, fallbackTracks);
        }
    }

    public static (bool IsCompatible, string MismatchReason) CheckConcatCompatibility(IReadOnlyList<ProbedClipInfo> clips, bool videoOnly = false)
    {
        if (clips.Count < 2) return (true, "");
        var first = clips[0];
        var diffs = new List<string>();

        for (int i = 1; i < clips.Count; i++)
        {
            var c = clips[i];
            if (c.VideoCodec != first.VideoCodec)
                diffs.Add($"{c.FileName}: {c.VideoCodec} codec != {first.VideoCodec} codec");
            if (c.Width != first.Width || c.Height != first.Height)
                diffs.Add($"{c.FileName}: resolution {c.Width}x{c.Height} != {first.Width}x{first.Height}");
            if (c.FrameRateRaw != first.FrameRateRaw)
                diffs.Add($"{c.FileName}: FPS {c.FrameRateDisplay} != {first.FrameRateDisplay}");
            if (c.PixelFormat != first.PixelFormat)
                diffs.Add($"{c.FileName}: pixel format {c.PixelFormat} != {first.PixelFormat}");
            if (!videoOnly)
            {
                if (c.AudioTracks.Count != first.AudioTracks.Count)
                {
                    diffs.Add($"{c.FileName}: {c.AudioTracks.Count} audio tracks != {first.AudioTracks.Count} audio tracks");
                    continue;
                }
                for (int t = 0; t < c.AudioTracks.Count; t++)
                {
                    var x = c.AudioTracks[t];
                    var y = first.AudioTracks[t];
                    if (x.Codec != y.Codec)
                        diffs.Add($"{c.FileName}: audio track {t + 1} {x.Codec} codec != {y.Codec}");
                    if (x.SampleRate != y.SampleRate)
                        diffs.Add($"{c.FileName}: audio track {t + 1} {x.SampleRate} Hz != {y.SampleRate} Hz");
                    if (x.Channels != y.Channels)
                        diffs.Add($"{c.FileName}: audio track {t + 1} {x.Channels} channels != {y.Channels} channels");
                }
            }
        }

        if (diffs.Count == 0) return (true, "");
        return (false, "Detected differences, so you must re-encode to run this operation:\n• " + string.Join("\n• ", diffs));
    }
}

internal sealed record Mp4ContainerProbeResult(double DurationSec, List<ProbedAudioTrack> Tracks);

/// <summary>
/// Direct ISO BMFF / QuickTime (MP4, Hybrid MP4, MOV, M4V) atom reader that extracts per-track audio titles
/// from trak/udta/name, trak/udta/meta/ilst/©nam, QuickTime mdta keys/ilst, 3GPP titl, ©nam, and mdia/hdlr
/// by seeking past multi-gigabyte mdat and stbl sample tables in O(1) without loading large buffers into RAM.
/// </summary>
internal static class Mp4TrackTitleReader
{
    private const uint BoxFtyp = 0x66747970u; // 'ftyp'
    private const uint BoxStyp = 0x73747970u; // 'styp'
    private const uint BoxMoov = 0x6D6F6F76u; // 'moov'
    private const uint BoxMvhd = 0x6D766864u; // 'mvhd'
    private const uint BoxTrak = 0x7472616Bu; // 'trak'
    private const uint BoxMdia = 0x6D646961u; // 'mdia'
    private const uint BoxHdlr = 0x68646C72u; // 'hdlr'
    private const uint BoxMhlr = 0x6D686C72u; // 'mhlr'
    private const uint BoxSoun = 0x736F756Eu; // 'soun'
    private const uint BoxMinf = 0x6D696E66u; // 'minf'
    private const uint BoxStbl = 0x7374626Cu; // 'stbl'
    private const uint BoxStsd = 0x73747364u; // 'stsd'
    private const uint BoxStts = 0x73747473u; // 'stts'
    private const uint BoxCtts = 0x63747473u; // 'ctts'
    private const uint BoxStss = 0x73747373u; // 'stss'
    private const uint BoxMdhd = 0x6D646864u; // 'mdhd'
    private const uint BoxEdts = 0x65647473u; // 'edts'
    private const uint BoxElst = 0x656C7374u; // 'elst'
    private const uint BoxVide = 0x76696465u; // 'vide'
    private const uint BoxBtrt = 0x62747274u; // 'btrt'
    private const uint BoxEsds = 0x65736473u; // 'esds'
    private const uint BoxUdta = 0x75647461u; // 'udta'
    private const uint BoxMeta = 0x6D657461u; // 'meta'
    private const uint BoxKeys = 0x6B657973u; // 'keys'
    private const uint BoxIlst = 0x696C7374u; // 'ilst'
    private const uint BoxData = 0x64617461u; // 'data'
    private const uint BoxName = 0x6E616D65u; // 'name'
    private const uint BoxTitl = 0x7469746Cu; // 'titl'
    private const uint BoxCnam = 0xA96E616Du; // '©nam'
    private const uint BoxCtrk = 0xA974726Bu; // '©trk'
    private const uint BoxFree = 0x66726565u; // 'free'
    private const uint BoxSkip = 0x736B6970u; // 'skip'
    private const uint BoxWide = 0x77696465u; // 'wide'
    private const uint BoxMdat = 0x6D646174u; // 'mdat'
    private const uint BoxMvex = 0x6D766578u; // 'mvex'
    private const uint BoxMoof = 0x6D6F6F66u; // 'moof'
    private const uint BoxUuid = 0x75756964u; // 'uuid'
    private const uint BoxPnot = 0x706E6F74u; // 'pnot'

    private readonly record struct Mp4BoxHeader(uint TypeCode, int HeaderSize, long Start, long End)
    {
        public long PayloadStart => Start + HeaderSize;
        public long PayloadLength => End - PayloadStart;
    }

    public static Mp4ContainerProbeResult? TryRead(string filePath)
    {
        try
        {
            if (string.IsNullOrWhiteSpace(filePath) || !File.Exists(filePath))
                return null;

            using var fs = new FileStream(
                filePath,
                FileMode.Open,
                FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete,
                4096,
                FileOptions.RandomAccess);

            long fileLen = fs.Length;
            if (fileLen < 16) return null;

            if (!TryReadStreamBoxHeader(fs, 0, fileLen, out var firstBox) ||
                !IsLikelyIsoBmffRootBox(firstBox.TypeCode))
            {
                return null;
            }

            if (!TryLocateMoovBox(fs, fileLen, out var moovBox))
                return null;

            double durationSec = 0;
            var tracks = new List<ProbedAudioTrack>();

            long pos = moovBox.PayloadStart;
            while (pos + 8 <= moovBox.End)
            {
                if (!TryReadStreamBoxHeader(fs, pos, moovBox.End, out var child))
                    break;

                if (child.TypeCode == BoxMvhd && child.PayloadLength >= 20)
                {
                    byte[] mvhd = ReadBytesClamped(fs, child.PayloadStart, (int)Math.Min(36, child.PayloadLength));
                    if (mvhd.Length >= 20)
                    {
                        byte version = mvhd[0];
                        if (version == 0 && mvhd.Length >= 20)
                        {
                            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(12, 4));
                            uint dur = BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(16, 4));
                            if (timescale > 0 && dur != uint.MaxValue)
                                durationSec = dur / (double)timescale;
                        }
                        else if (version == 1 && mvhd.Length >= 32)
                        {
                            uint timescale = BinaryPrimitives.ReadUInt32BigEndian(mvhd.AsSpan(20, 4));
                            ulong dur = BinaryPrimitives.ReadUInt64BigEndian(mvhd.AsSpan(24, 8));
                            if (timescale > 0 && dur != ulong.MaxValue)
                                durationSec = dur / (double)timescale;
                        }
                    }
                }
                else if (child.TypeCode == BoxTrak)
                {
                    if (TryParseAudioTrak(fs, child, tracks.Count, durationSec, out var parsedTrack))
                    {
                        tracks.Add(parsedTrack!);
                    }
                }

                pos = child.End;
            }

            if (durationSec > 0)
            {
                for (int i = 0; i < tracks.Count; i++)
                {
                    if (tracks[i].DurationSec <= 0)
                        tracks[i] = tracks[i] with { DurationSec = durationSec };
                }
            }

            return new Mp4ContainerProbeResult(durationSec, tracks);
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Builds the frame index of the first video track from its sample tables. Returns null for fragmented files
    /// and unusual edit lists, which are scanned with ffprobe instead.
    /// </summary>
    public static VideoFrameIndex? TryReadVideoIndex(string filePath, double formatStartSec)
    {
        try
        {
            using var fs = new FileStream(filePath, FileMode.Open, FileAccess.Read,
                FileShare.ReadWrite | FileShare.Delete, 4096, FileOptions.RandomAccess);
            if (!TryLocateMoovBox(fs, fs.Length, out var moov)) return null;

            var children = EnumerateStreamBoxes(fs, moov);
            if (children.Any(c => c.TypeCode == BoxMvex)) return null;

            uint movieScale = 0;
            foreach (var c in children.Where(c => c.TypeCode == BoxMvhd))
                movieScale = ReadTimescale(fs, c);

            foreach (var trak in children.Where(c => c.TypeCode == BoxTrak))
            {
                var trakBoxes = EnumerateStreamBoxes(fs, trak);
                var mdia = trakBoxes.FirstOrDefault(b => b.TypeCode == BoxMdia);
                if (mdia.TypeCode != BoxMdia) continue;
                var mdiaBoxes = EnumerateStreamBoxes(fs, mdia);
                var hdlr = mdiaBoxes.FirstOrDefault(b => b.TypeCode == BoxHdlr);
                byte[] hdlrBytes = hdlr.TypeCode == BoxHdlr ? ReadBytesClamped(fs, hdlr.PayloadStart, 12) : Array.Empty<byte>();
                if (hdlrBytes.Length < 12 || BinaryPrimitives.ReadUInt32BigEndian(hdlrBytes.AsSpan(8, 4)) != BoxVide) continue;

                uint scale = mdiaBoxes.Where(b => b.TypeCode == BoxMdhd).Select(b => ReadTimescale(fs, b)).FirstOrDefault();
                var minf = mdiaBoxes.FirstOrDefault(b => b.TypeCode == BoxMinf);
                if (scale == 0 || minf.TypeCode != BoxMinf) return null;
                var stbl = EnumerateStreamBoxes(fs, minf).FirstOrDefault(b => b.TypeCode == BoxStbl);
                if (stbl.TypeCode != BoxStbl) return null;
                var tables = EnumerateStreamBoxes(fs, stbl);

                double shift = 0; // seconds added to each media time by the edit list
                var edts = trakBoxes.FirstOrDefault(b => b.TypeCode == BoxEdts);
                if (edts.TypeCode == BoxEdts)
                {
                    var elst = EnumerateStreamBoxes(fs, edts).FirstOrDefault(b => b.TypeCode == BoxElst);
                    if (elst.TypeCode == BoxElst && !TryReadEditShift(fs, elst, scale, movieScale, out shift)) return null;
                }

                uint[]? stts = ReadTable(fs, tables, BoxStts);
                uint[]? ctts = ReadTable(fs, tables, BoxCtts);
                uint[]? stss = ReadTable(fs, tables, BoxStss);
                if (stts is null || stts.Length < 2) return null;

                long total = 0;
                for (int i = 0; i + 1 < stts.Length; i += 2) total += stts[i];
                if (total is <= 0 or > 50_000_000) return null;

                var pts = new double[total];
                long dts = 0;
                int n = 0;
                for (int i = 0; i + 1 < stts.Length; i += 2)
                {
                    for (uint k = 0; k < stts[i]; k++)
                    {
                        pts[n++] = dts;
                        dts += stts[i + 1];
                    }
                }
                if (ctts is not null)
                {
                    n = 0;
                    for (int i = 0; i + 1 < ctts.Length; i += 2)
                    {
                        for (uint k = 0; k < ctts[i] && n < pts.Length; k++)
                            pts[n++] += (int)ctts[i + 1];
                    }
                }
                for (int i = 0; i < pts.Length; i++)
                    pts[i] = pts[i] / scale + shift - formatStartSec;

                var keys = new bool[total];
                if (stss is null)
                    Array.Fill(keys, true); // No sync table means every frame is a keyframe
                else
                    foreach (uint sample in stss)
                        if (sample >= 1 && sample <= total) keys[sample - 1] = true;

                return new VideoFrameIndex(pts, keys);
            }
        }
        catch
        {
            // Damaged or unsupported tables: fall back to ffprobe
        }
        return null;
    }

    private static List<Mp4BoxHeader> EnumerateStreamBoxes(FileStream fs, Mp4BoxHeader parent)
    {
        var list = new List<Mp4BoxHeader>();
        long pos = parent.PayloadStart;
        while (pos + 8 <= parent.End && TryReadStreamBoxHeader(fs, pos, parent.End, out var box))
        {
            list.Add(box);
            pos = box.End;
        }
        return list;
    }

    private static uint ReadTimescale(FileStream fs, Mp4BoxHeader box)
    {
        byte[] b = ReadBytesClamped(fs, box.PayloadStart, (int)Math.Min(32, box.PayloadLength));
        int at = b.Length > 0 && b[0] == 1 ? 20 : 12;
        return b.Length >= at + 4 ? BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(at, 4)) : 0;
    }

    /// <summary>Reads a version/flags + entry-count table as raw 32-bit values (the count is left out).</summary>
    private static uint[]? ReadTable(FileStream fs, List<Mp4BoxHeader> boxes, uint type)
    {
        var box = boxes.FirstOrDefault(b => b.TypeCode == type);
        if (box.TypeCode != type || box.PayloadLength is < 8 or > 512L * 1024 * 1024) return null;
        byte[] b = ReadBytesClamped(fs, box.PayloadStart, (int)box.PayloadLength);
        if (b.Length < box.PayloadLength) return null;
        long count = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(4, 4)) * (type == BoxStss ? 1L : 2L);
        if (count * 4 > b.Length - 8) return null;
        var values = new uint[count];
        for (int i = 0; i < values.Length; i++)
            values[i] = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(8 + i * 4, 4));
        return values;
    }

    /// <summary>Supports any number of empty edits followed by exactly one normal edit, which is what real recorders write.</summary>
    private static bool TryReadEditShift(FileStream fs, Mp4BoxHeader elst, uint mediaScale, uint movieScale, out double shift)
    {
        shift = 0;
        byte[] b = ReadBytesClamped(fs, elst.PayloadStart, (int)Math.Min(4096, elst.PayloadLength));
        if (b.Length < 8) return false;
        bool v1 = b[0] == 1;
        int size = v1 ? 20 : 12;
        uint count = BinaryPrimitives.ReadUInt32BigEndian(b.AsSpan(4, 4));
        if (count == 0) return true;
        if (8 + count * (long)size > b.Length) return false;

        double empty = 0;
        for (int i = 0; i < count; i++)
        {
            var e = b.AsSpan(8 + i * size, size);
            long duration = v1 ? BinaryPrimitives.ReadInt64BigEndian(e) : BinaryPrimitives.ReadUInt32BigEndian(e);
            long mediaTime = v1 ? BinaryPrimitives.ReadInt64BigEndian(e[8..]) : BinaryPrimitives.ReadInt32BigEndian(e[4..]);
            short rate = BinaryPrimitives.ReadInt16BigEndian(e[(v1 ? 16 : 8)..]);
            if (mediaTime < 0)
            {
                if (movieScale == 0) return false;
                empty += duration / (double)movieScale;
                continue;
            }
            if (rate != 1 || i != count - 1) return false;
            shift = empty - mediaTime / (double)mediaScale;
            return true;
        }
        return false;
    }

    private static bool IsLikelyIsoBmffRootBox(uint typeCode) =>
        typeCode is BoxFtyp or BoxStyp or BoxMoov or BoxMdat or BoxFree
            or BoxSkip or BoxWide or BoxPnot or BoxUuid or BoxMoof or BoxMeta;

    private static bool TryLocateMoovBox(FileStream fs, long fileLen, out Mp4BoxHeader moovBox)
    {
        moovBox = default;
        long offset = 0;
        int steps = 0;

        // Fast forward box-header walk: skips multi-GB mdat boxes in 1 seek
        while (offset + 8 <= fileLen && steps < 4096)
        {
            if (!TryReadStreamBoxHeader(fs, offset, fileLen, out var hdr))
                return false;

            if (hdr.TypeCode == BoxMoov)
            {
                moovBox = hdr;
                return true;
            }

            offset = hdr.End;
            steps++;
        }

        if (offset >= fileLen)
            return false;

        // Multi-hour finalized OBS Hybrid MP4 files can contain thousands of fragment boxes before a trailing moov at EOF
        if (TryFindTrailingMoovBox(fs, offset, fileLen, out moovBox))
            return true;

        // Fallback: continue walking remaining top-level boxes if moov was larger than tail scan window
        while (offset + 8 <= fileLen && steps < 500_000)
        {
            if (!TryReadStreamBoxHeader(fs, offset, fileLen, out var hdr))
                return false;

            if (hdr.TypeCode == BoxMoov)
            {
                moovBox = hdr;
                return true;
            }

            offset = hdr.End;
            steps++;
        }

        return false;
    }

    private static bool TryFindTrailingMoovBox(
        FileStream fs,
        long minOffset,
        long fileLen,
        out Mp4BoxHeader moovBox)
    {
        moovBox = default;
        long maxScan = Math.Min(fileLen - minOffset, 256L * 1024L * 1024L);
        if (maxScan < 16) return false;

        const int windowSize = 4 * 1024 * 1024;
        byte[] buffer = new byte[windowSize + 16];
        long cursorEnd = fileLen;
        long stopAt = fileLen - maxScan;

        while (cursorEnd > stopAt)
        {
            long chunkStart = Math.Max(stopAt, cursorEnd - windowSize);
            int toRead = (int)Math.Min(fileLen - chunkStart, buffer.Length);
            int read = ReadIntoBuffer(fs, chunkStart, buffer, toRead);

            for (int i = read - 8; i >= 0; i--)
            {
                if (buffer[i + 4] == 0x6D && // 'm'
                    buffer[i + 5] == 0x6F && // 'o'
                    buffer[i + 6] == 0x6F && // 'o'
                    buffer[i + 7] == 0x76)   // 'v'
                {
                    long absPos = chunkStart + i;
                    if (!TryReadStreamBoxHeader(fs, absPos, fileLen, out var candidate) ||
                        candidate.TypeCode != BoxMoov)
                    {
                        continue;
                    }

                    bool reachesEof = candidate.End == fileLen;
                    if (!reachesEof && candidate.End + 8 <= fileLen)
                    {
                        long walk = candidate.End;
                        for (int s = 0; s < 8 && walk < fileLen; s++)
                        {
                            if (!TryReadStreamBoxHeader(fs, walk, fileLen, out var trailing))
                                break;
                            walk = trailing.End;
                        }
                        reachesEof = walk == fileLen;
                    }

                    if (reachesEof &&
                        TryReadStreamBoxHeader(fs, candidate.PayloadStart, candidate.End, out var firstChild) &&
                        firstChild.TypeCode is BoxMvhd or BoxTrak or BoxMvex or BoxUdta or BoxMeta or BoxFree)
                    {
                        moovBox = candidate;
                        return true;
                    }
                }
            }

            cursorEnd = chunkStart;
        }

        return false;
    }

    private static bool TryParseAudioTrak(
        FileStream fs,
        Mp4BoxHeader trakBox,
        int nextAudioIndex,
        double containerDurSec,
        out ProbedAudioTrack? track)
    {
        track = null;
        bool isAudio = false;
        string handlerTitle = "";
        string udtaTitle = "";
        string trakMetaTitle = "";
        string codec = "aac";
        string bitrateLabel = "";
        int channels = 2;
        int sampleRate = 48000;

        long tPos = trakBox.PayloadStart;
        while (tPos + 8 <= trakBox.End)
        {
            if (!TryReadStreamBoxHeader(fs, tPos, trakBox.End, out var tc))
                break;

            if (tc.TypeCode == BoxMdia)
            {
                long mPos = tc.PayloadStart;
                while (mPos + 8 <= tc.End)
                {
                    if (!TryReadStreamBoxHeader(fs, mPos, tc.End, out var mc))
                        break;

                    if (mc.TypeCode == BoxHdlr)
                    {
                        byte[] hdlrBytes = ReadBytesClamped(fs, mc.PayloadStart, (int)Math.Min(1024, mc.PayloadLength));
                        if (!TryParseHdlrAudio(hdlrBytes, out handlerTitle))
                            return false;
                        isAudio = true;
                    }
                    else if (mc.TypeCode == BoxMinf)
                    {
                        long mfPos = mc.PayloadStart;
                        while (mfPos + 8 <= mc.End)
                        {
                            if (!TryReadStreamBoxHeader(fs, mfPos, mc.End, out var mfc))
                                break;
                            if (mfc.TypeCode == BoxStbl)
                            {
                                long sPos = mfc.PayloadStart;
                                while (sPos + 8 <= mfc.End)
                                {
                                    if (!TryReadStreamBoxHeader(fs, sPos, mfc.End, out var sc))
                                        break;
                                    if (sc.TypeCode == BoxStsd && sc.PayloadLength >= 16)
                                    {
                                        byte[] stsdBytes = ReadBytesClamped(fs, sc.PayloadStart, (int)Math.Min(4096, sc.PayloadLength));
                                        ParseStsdAudioInfo(stsdBytes, out codec, out channels, out sampleRate, out bitrateLabel);
                                        break;
                                    }
                                    sPos = sc.End;
                                }
                            }
                            mfPos = mfc.End;
                        }
                    }

                    mPos = mc.End;
                }
            }
            else if (tc.TypeCode == BoxUdta && tc.PayloadLength > 0 && tc.PayloadLength <= 512 * 1024)
            {
                byte[] udtaBytes = ReadBytesClamped(fs, tc.PayloadStart, (int)tc.PayloadLength);
                udtaTitle = ExtractUdtaTitle(udtaBytes, 0, udtaBytes.Length);
            }
            else if (tc.TypeCode == BoxMeta && tc.PayloadLength > 0 && tc.PayloadLength <= 512 * 1024)
            {
                byte[] metaBytes = ReadBytesClamped(fs, tc.PayloadStart, (int)tc.PayloadLength);
                trakMetaTitle = ExtractMetaTitle(metaBytes, 0, metaBytes.Length);
            }

            tPos = tc.End;
        }

        if (!isAudio)
            return false;

        string bestTitle = !string.IsNullOrWhiteSpace(udtaTitle)
            ? udtaTitle
            : !string.IsNullOrWhiteSpace(trakMetaTitle)
                ? trakMetaTitle
                : handlerTitle;

        track = new ProbedAudioTrack(
            nextAudioIndex,
            codec,
            bitrateLabel,
            sampleRate,
            channels,
            bestTitle,
            containerDurSec,
            0);
        return true;
    }

    private static bool TryParseHdlrAudio(ReadOnlySpan<byte> hdlrPayload, out string handlerTitle)
    {
        handlerTitle = "";
        if (hdlrPayload.Length < 24)
            return false;

        uint componentType = BinaryPrimitives.ReadUInt32BigEndian(hdlrPayload.Slice(4, 4));
        uint handlerType = BinaryPrimitives.ReadUInt32BigEndian(hdlrPayload.Slice(8, 4));
        if (handlerType != BoxSoun)
            return false;

        ReadOnlySpan<byte> nameSlice = hdlrPayload[24..];
        if (nameSlice.Length > 1 &&
            (componentType == BoxMhlr || nameSlice[0] < 0x20) &&
            nameSlice[0] == nameSlice.Length - 1)
        {
            nameSlice = nameSlice[1..];
        }

        handlerTitle = FfprobeService.CleanTrackTitle(DecodeSmartText(nameSlice));
        return true;
    }

    private static void ParseStsdAudioInfo(
        ReadOnlySpan<byte> stsdPayload,
        out string codec,
        out int channels,
        out int sampleRate,
        out string bitrateLabel)
    {
        codec = "aac";
        channels = 2;
        sampleRate = 48000;
        bitrateLabel = "";

        const int entryStart = 8;
        if (entryStart + 36 > stsdPayload.Length)
            return;

        uint entrySize = BinaryPrimitives.ReadUInt32BigEndian(stsdPayload.Slice(entryStart, 4));
        string fourCc = Encoding.Latin1.GetString(stsdPayload.Slice(entryStart + 4, 4));
        codec = MapAudioFourCc(fourCc);

        ushort qtSoundVersion = BinaryPrimitives.ReadUInt16BigEndian(stsdPayload.Slice(entryStart + 16, 2));
        ushort ch = BinaryPrimitives.ReadUInt16BigEndian(stsdPayload.Slice(entryStart + 24, 2));
        uint srFixed = BinaryPrimitives.ReadUInt32BigEndian(stsdPayload.Slice(entryStart + 32, 4));
        int sr = (int)(srFixed >> 16);

        if (ch is > 0 and <= 16) channels = ch;
        if (sr is >= 8000 and <= 192000) sampleRate = sr;

        int subStart = entryStart + 36;
        if (qtSoundVersion == 1) subStart += 16;
        else if (qtSoundVersion == 2) subStart += 36;

        int entryEnd = entrySize >= 36
            ? Math.Min(stsdPayload.Length, entryStart + (int)Math.Min(entrySize, (uint)stsdPayload.Length))
            : stsdPayload.Length;

        if (subStart + 8 > entryEnd)
            return;

        byte[] copy = stsdPayload[..entryEnd].ToArray();
        foreach (var sb in EnumerateBufferBoxes(copy, subStart, entryEnd))
        {
            int sp = (int)sb.PayloadStart;
            int sEnd = (int)sb.End;
            if (sb.TypeCode == BoxBtrt && sp + 12 <= sEnd)
            {
                uint maxBr = BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(sp + 4, 4));
                uint avgBr = BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(sp + 8, 4));
                uint chosen = avgBr > 0 ? avgBr : maxBr;
                if (chosen is >= 8000 and <= 50_000_000)
                {
                    bitrateLabel = $"{Math.Max(1, (int)Math.Round(chosen / 1000.0))}k";
                }
            }
            else if (sb.TypeCode == BoxEsds && sp + 16 <= sEnd)
            {
                for (int i = sp + 4; i + 15 <= sEnd; i++)
                {
                    if (copy[i] == 0x04)
                    {
                        int lenPos = i + 1;
                        while (lenPos < sEnd && (copy[lenPos] & 0x80) != 0)
                            lenPos++;
                        int decCfgStart = lenPos + 1;
                        if (decCfgStart + 13 <= sEnd && copy[decCfgStart] == 0x40)
                        {
                            uint maxBr = BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(decCfgStart + 5, 4));
                            uint avgBr = BinaryPrimitives.ReadUInt32BigEndian(copy.AsSpan(decCfgStart + 9, 4));
                            uint chosen = avgBr > 0 ? avgBr : maxBr;
                            if (chosen is >= 8000 and <= 50_000_000)
                            {
                                bitrateLabel = $"{Math.Max(1, (int)Math.Round(chosen / 1000.0))}k";
                                break;
                            }
                        }
                    }
                }
            }
        }
    }

    private static string MapAudioFourCc(string fourCc)
    {
        string lower = fourCc.Trim().ToLowerInvariant();
        return lower switch
        {
            "mp4a" => "aac",
            "opus" => "opus",
            "flac" => "flac",
            "alac" => "alac",
            "ac-3" => "ac3",
            "ec-3" => "eac3",
            ".mp3" or "mp3" => "mp3",
            "sowt" or "twos" or "lpcm" or "in24" or "fl32" => "pcm_s16le",
            _ => string.IsNullOrEmpty(lower) ? "aac" : lower
        };
    }

    private static string ExtractUdtaTitle(byte[] bytes, int start, int end)
    {
        string fallback = "";
        foreach (var uc in EnumerateBufferBoxes(bytes, start, end))
        {
            int pStart = (int)uc.PayloadStart;
            int pEnd = (int)uc.End;
            if (pStart >= pEnd) continue;

            if (uc.TypeCode == BoxMeta)
            {
                string metaTitle = ExtractMetaTitle(bytes, pStart, pEnd);
                if (!string.IsNullOrEmpty(metaTitle))
                    return metaTitle;
            }
            else if (uc.TypeCode == BoxName)
            {
                var sub = EnumerateBufferBoxes(bytes, pStart, pEnd);
                if (sub.Count == 1 && sub[0].TypeCode == BoxData)
                {
                    string d = ExtractItunesDataBoxString(bytes, sub[0]);
                    if (!string.IsNullOrEmpty(d))
                        return d;
                }

                ReadOnlySpan<byte> slice = bytes.AsSpan(pStart, pEnd - pStart);
                if (slice.Length > 4 && slice[0] == 0 && slice[1] == 0 && slice[2] == 0 && slice[3] < 0x20)
                    slice = slice[4..];

                string cleaned = FfprobeService.CleanTrackTitle(DecodeSmartText(slice));
                if (!string.IsNullOrEmpty(cleaned))
                    return cleaned;
            }
            else if (uc.TypeCode is BoxCnam or BoxCtrk)
            {
                var sub = EnumerateBufferBoxes(bytes, pStart, pEnd);
                if (sub.Count >= 1 && sub[0].TypeCode == BoxData)
                {
                    string d = ExtractItunesDataBoxString(bytes, sub[0]);
                    if (!string.IsNullOrEmpty(d))
                        return d;
                }

                ReadOnlySpan<byte> payload = bytes.AsSpan(pStart, pEnd - pStart);
                if (payload.Length >= 4)
                {
                    ushort qtLen = BinaryPrimitives.ReadUInt16BigEndian(payload[..2]);
                    if (qtLen > 0 && 4 + qtLen <= payload.Length)
                    {
                        string qtText = FfprobeService.CleanTrackTitle(DecodeSmartText(payload.Slice(4, qtLen)));
                        if (!string.IsNullOrEmpty(qtText))
                        {
                            if (string.IsNullOrEmpty(fallback)) fallback = qtText;
                            continue;
                        }
                    }
                }

                string rawText = FfprobeService.CleanTrackTitle(DecodeSmartText(payload));
                if (!string.IsNullOrEmpty(rawText) && string.IsNullOrEmpty(fallback))
                    fallback = rawText;
            }
            else if (uc.TypeCode == BoxTitl)
            {
                ReadOnlySpan<byte> slice = bytes.AsSpan(pStart, pEnd - pStart);
                if (slice.Length > 6 && slice[0] == 0 && slice[1] == 0 && slice[2] == 0)
                    slice = slice[6..];

                string cleaned = FfprobeService.CleanTrackTitle(DecodeSmartText(slice));
                if (!string.IsNullOrEmpty(cleaned) && string.IsNullOrEmpty(fallback))
                    fallback = cleaned;
            }
        }

        return fallback;
    }

    private static string ExtractMetaTitle(byte[] bytes, int metaStart, int metaEnd)
    {
        if (metaStart + 8 > metaEnd) return "";

        int childrenOffset = metaStart + 4;
        uint directFirstType = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(metaStart + 4, 4));
        if (directFirstType is BoxHdlr or BoxKeys or BoxIlst)
        {
            childrenOffset = metaStart;
        }
        else if (metaStart + 12 <= metaEnd)
        {
            uint fullBoxFirstType = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(metaStart + 8, 4));
            if (fullBoxFirstType is BoxHdlr or BoxKeys or BoxIlst or BoxFree)
                childrenOffset = metaStart + 4;
        }

        var children = EnumerateBufferBoxes(bytes, childrenOffset, metaEnd);
        var titleKeyIndices = new HashSet<uint>();
        Mp4BoxHeader? ilstBox = null;

        foreach (var child in children)
        {
            if (child.TypeCode == BoxKeys)
            {
                int pStart = (int)child.PayloadStart;
                int pEnd = (int)child.End;
                if (pStart + 8 <= pEnd)
                {
                    uint entryCount = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pStart + 4, 4));
                    int kPos = pStart + 8;
                    for (uint idx = 1; idx <= entryCount && kPos + 8 <= pEnd; idx++)
                    {
                        uint keySize = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(kPos, 4));
                        if (keySize < 8 || kPos + (long)keySize > pEnd) break;
                        string keyName = Encoding.UTF8.GetString(bytes, kPos + 8, (int)keySize - 8).Trim();
                        if (IsTitleMetadataKeyName(keyName))
                            titleKeyIndices.Add(idx);
                        kPos += (int)keySize;
                    }
                }
            }
            else if (child.TypeCode == BoxIlst)
            {
                ilstBox = child;
            }
        }

        if (ilstBox is null) return "";

        var items = EnumerateBufferBoxes(bytes, (int)ilstBox.Value.PayloadStart, (int)ilstBox.Value.End);
        foreach (var item in items)
        {
            bool isStandardTitle = item.TypeCode is BoxCnam or BoxName or BoxTitl or BoxCtrk;
            bool isIndexedMdtaTitle = titleKeyIndices.Contains(item.TypeCode);
            if (!isStandardTitle && !isIndexedMdtaTitle) continue;

            foreach (var sub in EnumerateBufferBoxes(bytes, (int)item.PayloadStart, (int)item.End))
            {
                if (sub.TypeCode == BoxData)
                {
                    string val = ExtractItunesDataBoxString(bytes, sub);
                    if (!string.IsNullOrEmpty(val))
                        return val;
                }
            }
        }

        return "";
    }

    private static bool IsTitleMetadataKeyName(string keyName) =>
        keyName.Equals("com.apple.quicktime.title", StringComparison.OrdinalIgnoreCase) ||
        keyName.Equals("title", StringComparison.OrdinalIgnoreCase) ||
        keyName.Equals("track_name", StringComparison.OrdinalIgnoreCase) ||
        keyName.Equals("name", StringComparison.OrdinalIgnoreCase) ||
        keyName.Equals("com.apple.quicktime.AudioTrackRole", StringComparison.OrdinalIgnoreCase);

    private static string ExtractItunesDataBoxString(byte[] bytes, Mp4BoxHeader dataBox)
    {
        int pStart = (int)dataBox.PayloadStart;
        int pEnd = (int)dataBox.End;
        if (pStart + 8 > pEnd) return "";

        uint typeIndicator = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pStart, 4));
        ReadOnlySpan<byte> valSpan = bytes.AsSpan(pStart + 8, pEnd - (pStart + 8));
        if (valSpan.Length == 0) return "";

        string decoded = typeIndicator == 2
            ? Encoding.BigEndianUnicode.GetString(valSpan)
            : DecodeSmartText(valSpan);
        return FfprobeService.CleanTrackTitle(decoded);
    }

    private static string DecodeSmartText(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length == 0) return "";
        if (bytes.Length >= 2)
        {
            if (bytes[0] == 0xFE && bytes[1] == 0xFF)
                return Encoding.BigEndianUnicode.GetString(bytes[2..]);
            if (bytes[0] == 0xFF && bytes[1] == 0xFE)
                return Encoding.Unicode.GetString(bytes[2..]);
        }
        return Encoding.UTF8.GetString(bytes);
    }

    private static List<Mp4BoxHeader> EnumerateBufferBoxes(byte[] bytes, int start, int end)
    {
        var list = new List<Mp4BoxHeader>();
        int pos = start;
        while (pos + 8 <= end)
        {
            uint size32 = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos, 4));
            uint typeCode = BinaryPrimitives.ReadUInt32BigEndian(bytes.AsSpan(pos + 4, 4));
            if (size32 == 0 && typeCode == 0)
                break;

            long boxSize = size32;
            int headerSize = 8;

            if (size32 == 1)
            {
                if (pos + 16 > end) break;
                ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(bytes.AsSpan(pos + 8, 8));
                if (size64 > (ulong)(end - pos)) break;
                boxSize = (long)size64;
                headerSize = 16;
            }
            else if (size32 == 0)
            {
                boxSize = end - pos;
            }

            if (boxSize < headerSize || pos + boxSize > end)
                break;

            list.Add(new Mp4BoxHeader(typeCode, headerSize, pos, pos + boxSize));
            pos += (int)boxSize;
        }
        return list;
    }

    private static bool TryReadStreamBoxHeader(
        FileStream fs,
        long offset,
        long limitEnd,
        out Mp4BoxHeader header)
    {
        header = default;
        if (offset < 0 || offset + 8 > limitEnd)
            return false;

        Span<byte> hdr = stackalloc byte[16];
        int toRead = (int)Math.Min(16, limitEnd - offset);
        fs.Seek(offset, SeekOrigin.Begin);
        int total = 0;
        while (total < toRead)
        {
            int n = fs.Read(hdr.Slice(total, toRead - total));
            if (n <= 0) break;
            total += n;
        }

        if (total < 8)
            return false;

        uint size32 = BinaryPrimitives.ReadUInt32BigEndian(hdr[..4]);
        uint typeCode = BinaryPrimitives.ReadUInt32BigEndian(hdr.Slice(4, 4));
        if (size32 == 0 && typeCode == 0)
            return false;

        long boxSize = size32;
        int headerSize = 8;

        if (size32 == 1)
        {
            if (total < 16) return false;
            ulong size64 = BinaryPrimitives.ReadUInt64BigEndian(hdr.Slice(8, 8));
            if (size64 > (ulong)(limitEnd - offset)) return false;
            boxSize = (long)size64;
            headerSize = 16;
        }
        else if (size32 == 0)
        {
            boxSize = limitEnd - offset;
        }

        if (boxSize < headerSize || offset + boxSize > limitEnd)
            return false;

        header = new Mp4BoxHeader(typeCode, headerSize, offset, offset + boxSize);
        return true;
    }

    private static byte[] ReadBytesClamped(FileStream fs, long offset, int count)
    {
        if (count <= 0) return Array.Empty<byte>();
        byte[] buf = new byte[count];
        int read = ReadIntoBuffer(fs, offset, buf, count);
        return read == count ? buf : buf[..read];
    }

    private static int ReadIntoBuffer(FileStream fs, long offset, byte[] buf, int count)
    {
        fs.Seek(offset, SeekOrigin.Begin);
        int total = 0;
        while (total < count)
        {
            int n = fs.Read(buf, total, count - total);
            if (n <= 0) break;
            total += n;
        }
        return total;
    }
}
