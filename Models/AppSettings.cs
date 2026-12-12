using System.IO;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

namespace AntVenomClipMixer.Models;

public sealed class ModeRenderProfile
{
    public bool RememberSettings { get; set; } = true;
    public bool UseVideoOptions { get; set; } = false;
    public bool UseAudioOptions { get; set; } = false;

    // Video Render Options
    public string VidWidth { get; set; } = "";
    public string VidHeight { get; set; } = "";
    public string VidFps { get; set; } = "";
    public bool VidStretch { get; set; } = false;
    public bool VidInterpolate { get; set; } = false;
    public string VidRotate { get; set; } = "0"; // "0" | "90" | "180" | "270"
    public bool VidFlipHorizontal { get; set; } = false;
    public bool VidFlipVertical { get; set; } = false;

    // Universal Audio Options (Track Shuffling / Stem Mixing + Render Processing)
    public bool AudCombineTracks { get; set; } = false;
    public string AudCombinedTrackTitle { get; set; } = "";
    public bool AudLimitToVideoLength { get; set; } = false;
    public bool AudForceSampleRate { get; set; } = false;
    public string AudSampleRate { get; set; } = "48000";
    public bool AudForceChannels { get; set; } = false;
    public string AudChannels { get; set; } = "2";
    public bool AudLoudnorm { get; set; } = false;

    // Clip & Mix: stitching and re-encoding
    public bool ClipCombineIntoOne { get; set; } = false;
    public bool ClipReencodeVideo { get; set; } = false;
    public string ClipReencodeVideoMode { get; set; } = "compressed"; // "compressed" | "lossless"
    public bool ClipReencodeAudio { get; set; } = false;

    /// <summary>Only read from settings saved before "Re-encode Video" replaced the stitch-only render action.</summary>
    [JsonPropertyName("ClipCombineMode"), JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? LegacyClipCombineMode { get; set; }

    public void NormalizeAfterLoad()
    {
        if (LegacyClipCombineMode is "compressed" or "lossless")
        {
            ClipReencodeVideoMode = LegacyClipCombineMode;
            ClipReencodeVideo = ClipCombineIntoOne;
        }
        LegacyClipCombineMode = null;

        if (!RememberSettings)
        {
            UseVideoOptions = false;
            UseAudioOptions = false;
            VidWidth = "";
            VidHeight = "";
            VidFps = "";
            VidStretch = false;
            VidInterpolate = false;
            VidRotate = "0";
            VidFlipHorizontal = false;
            VidFlipVertical = false;
            AudCombineTracks = false;
            AudCombinedTrackTitle = "";
            AudLimitToVideoLength = false;
            AudForceSampleRate = false;
            AudSampleRate = "48000";
            AudForceChannels = false;
            AudChannels = "2";
            AudLoudnorm = false;
            ClipCombineIntoOne = false;
            ClipReencodeVideo = false;
            ClipReencodeVideoMode = "compressed";
            ClipReencodeAudio = false;
            return;
        }

        if (VidRotate != "90" && VidRotate != "180" && VidRotate != "270")
            VidRotate = "0";
        AudCombinedTrackTitle ??= "";
        if (string.IsNullOrWhiteSpace(AudSampleRate)) AudSampleRate = "48000";
        if (string.IsNullOrWhiteSpace(AudChannels)) AudChannels = "2";
        if (ClipReencodeVideoMode != "lossless")
            ClipReencodeVideoMode = "compressed";
    }
}

public sealed class CustomThemeConfig
{
    public string Bg { get; set; } = "111111";
    public string Text { get; set; } = "F2F4F8";
    public string Sub { get; set; } = "AAAAAA";
    public string FieldBg { get; set; } = "242834";
    public string FieldText { get; set; } = "FF8888";
    public string Accent { get; set; } = "FF4444";
}

public sealed class FlagExampleEntry
{
    public string Category { get; set; } = "OUTPUT"; // INPUT | OUTPUT | DIAGNOSTICS
    public string Flag { get; set; } = "";
    public string Description { get; set; } = "";
    public bool IsUserAdded { get; set; } = false;
}

public sealed class AppSettings
{
    public string FfmpegExePath { get; set; } = "";
    public string CodecLossless { get; set; } = "prores";
    public string CodecCompressed { get; set; } = "h264";
    public string OutExtLossless { get; set; } = "mov";
    public string OutExtCompressed { get; set; } = "";
    public string QualityProfileCompressed { get; set; } = "BITRATE";
    public string QualityValueCompressed { get; set; } = "20";
    public string QualityCustomTemplateCompressed { get; set; } = "-cq {Q} -preset p6";
    public string AudReencodeCodec { get; set; } = "aac";
    public string AudReencodeBitrate { get; set; } = "320k";
    public string InputFlags { get; set; } = "-hide_banner -stats -n -loglevel error";
    public string OutputFlags { get; set; } = "-movflags +faststart";
    public bool InjectSyncSafeFlags { get; set; } = true;
    public string LastOutputDir { get; set; } = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) + "\\";

    // Active Encode sub-mode toggle ("Use Lossless Mode" checkbox inside Encode tab)
    public bool EncodeUseLossless { get; set; } = false;
    public bool EncodeAudioOnly { get; set; } = false;

    // Window-Specific Profiles (Independent settings & "Remember settings?" per mode — Compressed & Lossless stay separate!)
    public ModeRenderProfile CompressedProfile { get; set; } = new ModeRenderProfile
    {
        RememberSettings = true,
        UseVideoOptions = false,
        UseAudioOptions = false,
        VidWidth = "",
        VidHeight = "",
        VidFps = "",
        VidStretch = false,
        VidInterpolate = false,
        VidRotate = "0",
        VidFlipHorizontal = false,
        VidFlipVertical = false,
        AudCombineTracks = false,
        AudCombinedTrackTitle = "",
        AudLimitToVideoLength = false,
        AudForceSampleRate = false,
        AudSampleRate = "48000",
        AudForceChannels = false,
        AudChannels = "2",
        AudLoudnorm = false,
        ClipCombineIntoOne = false,
        ClipReencodeAudio = false
    };
    public ModeRenderProfile LosslessProfile { get; set; } = new ModeRenderProfile
    {
        RememberSettings = true,
        UseVideoOptions = false,
        UseAudioOptions = false,
        VidWidth = "",
        VidHeight = "",
        VidFps = "",
        VidStretch = false,
        VidInterpolate = false,
        VidRotate = "0",
        VidFlipHorizontal = false,
        VidFlipVertical = false,
        AudCombineTracks = false,
        AudCombinedTrackTitle = "",
        AudLimitToVideoLength = false,
        AudForceSampleRate = false,
        AudSampleRate = "48000",
        AudForceChannels = false,
        AudChannels = "2",
        AudLoudnorm = false,
        ClipCombineIntoOne = false,
        ClipReencodeAudio = false
    };
    public ModeRenderProfile CombineProfile { get; set; } = new ModeRenderProfile
    {
        RememberSettings = true,
        UseVideoOptions = false,
        UseAudioOptions = false,
        VidWidth = "",
        VidHeight = "",
        VidFps = "",
        VidStretch = false,
        VidInterpolate = false,
        VidRotate = "0",
        VidFlipHorizontal = false,
        VidFlipVertical = false,
        AudCombineTracks = false,
        AudCombinedTrackTitle = "",
        AudLimitToVideoLength = false,
        AudForceSampleRate = false,
        AudSampleRate = "48000",
        AudForceChannels = false,
        AudChannels = "2",
        AudLoudnorm = false,
        ClipCombineIntoOne = false,
        ClipReencodeAudio = false
    };
    public ModeRenderProfile ExtractProfile { get; set; } = new ModeRenderProfile
    {
        RememberSettings = true,
        UseVideoOptions = false,
        UseAudioOptions = false,
        VidWidth = "",
        VidHeight = "",
        VidFps = "",
        VidStretch = false,
        VidInterpolate = false,
        VidRotate = "0",
        VidFlipHorizontal = false,
        VidFlipVertical = false,
        AudCombineTracks = false,
        AudCombinedTrackTitle = "",
        AudLimitToVideoLength = false,
        AudForceSampleRate = false,
        AudSampleRate = "48000",
        AudForceChannels = false,
        AudChannels = "2",
        AudLoudnorm = false,
        ClipCombineIntoOne = false,
        ClipReencodeAudio = false
    };

    public ModeRenderProfile AudioOnlyProfile { get; set; } = new ModeRenderProfile();

    // Theme: "Dark", "Light", or "Custom"
    public string ThemeMode { get; set; } = "Dark";
    public CustomThemeConfig CustomTheme { get; set; } = new();

    // Remembered Window Position & Size Across Restarts
    public double? WindowLeft { get; set; }
    public double? WindowTop { get; set; }
    public double? WindowWidth { get; set; }
    public double? WindowHeight { get; set; }
    public bool WindowMaximized { get; set; }

    // Expandable FFmpeg Flag Examples Cookbook
    public List<FlagExampleEntry> FlagExamples { get; set; } = DefaultFlagExamples();

    /// <summary>Set when Load() had to fall back to defaults, so the window can tell the user.</summary>
    public static string LoadWarning { get; private set; } = "";

    public static string SanitizeFlags(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return "";
        string cleaned = Regex.Replace(raw, @"(?:^|\s)-probsiz(?=\s|$)", " ", RegexOptions.IgnoreCase);
        return Regex.Replace(cleaned, @"\s+", " ").Trim();
    }

    public static List<FlagExampleEntry> DefaultFlagExamples() => new()
    {
        new() { Category = "INPUT", Flag = "-hide_banner", Description = "Suppress FFmpeg build version and library copyright banner on startup.", IsUserAdded = false },
        new() { Category = "INPUT", Flag = "-stats", Description = "Print live encoding progress stats even when -loglevel error is active.", IsUserAdded = false },
        new() { Category = "INPUT", Flag = "-n", Description = "Never overwrite existing output files (exit safely if target exists).", IsUserAdded = false },
        new() { Category = "INPUT", Flag = "-loglevel error", Description = "Silence routine console chatter and print fatal/error messages only.", IsUserAdded = false },
        new() { Category = "OUTPUT", Flag = "-avoid_negative_ts make_zero", Description = "Shift timestamps to start at zero (prevents A/V sync drift on stream-copy cuts).", IsUserAdded = false },
        new() { Category = "OUTPUT", Flag = "-shortest", Description = "Finish encoding when the shortest active video/audio stream ends.", IsUserAdded = false },
        new() { Category = "OUTPUT", Flag = "-af \"aresample=async=1:first_pts=0\"", Description = "Align starting audio PTS to zero and correct clock drift (requires audio re-encode).", IsUserAdded = false },
        new() { Category = "OUTPUT", Flag = "-movflags +faststart", Description = "Moves MP4/MOV/M4A moov atom index to the front for instant web and timeline scrubbing.", IsUserAdded = false },
        new() { Category = "INPUT", Flag = "-hwaccel auto", Description = "Hardware-accelerated decode when available on your GPU.", IsUserAdded = false },
        new() { Category = "INPUT", Flag = "-probesize 50M", Description = "Increases stream probing buffer to detect all tracks in complex multi-track files.", IsUserAdded = false },
        new() { Category = "INPUT", Flag = "-fflags +genpts", Description = "Regenerate presentation timestamps if source PTS values are missing or broken.", IsUserAdded = false },
        new() { Category = "INPUT", Flag = "-err_detect ignore_err", Description = "Continue decoding through minor packet corruption instead of aborting.", IsUserAdded = false },
        new() { Category = "INPUT", Flag = "-fps_mode passthrough", Description = "Avoid FFmpeg duplicating or dropping frames (modern replacement for -vsync 0).", IsUserAdded = false },
        new() { Category = "OUTPUT", Flag = "-map_metadata 0", Description = "Copy global container metadata from the primary input file.", IsUserAdded = false },
        new() { Category = "OUTPUT", Flag = "-pix_fmt yuv420p", Description = "8-bit 4:2:0 pixel format for maximum player, browser, and Discord compatibility.", IsUserAdded = false },
        new() { Category = "DIAGNOSTICS", Flag = "-loglevel warning", Description = "Suppress routine info chatter and print warnings and errors only.", IsUserAdded = false },
        new() { Category = "DIAGNOSTICS", Flag = "-report", Description = "Write a detailed timestamped FFmpeg diagnostic log file in the working folder.", IsUserAdded = false },
        new() { Category = "DIAGNOSTICS", Flag = "-benchmark", Description = "Print CPU time and peak memory usage stats when the encode finishes.", IsUserAdded = false }
    };

    public static string GetAppDataDir() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "AntVenom", "ClipMixer");

    public static string GetSettingsFilePath() =>
        Path.Combine(GetAppDataDir(), "Settings.json");

    public string GetHistoryDir()
    {
        string dir = Path.Combine(GetAppDataDir(), "History");
        Directory.CreateDirectory(dir);
        return dir;
    }

    public static (AppSettings Settings, bool IsFirstRun) Load()
    {
        string path = GetSettingsFilePath();
        if (!File.Exists(path))
        {
            var fresh = new AppSettings
            {
                CodecLossless = "prores",
                CodecCompressed = "h264",
                OutExtLossless = "mov",
                OutExtCompressed = "",
                QualityProfileCompressed = "BITRATE",
                QualityValueCompressed = "20",
                QualityCustomTemplateCompressed = "-cq {Q} -preset p6",
                AudReencodeCodec = "aac",
                AudReencodeBitrate = "320k",
                InputFlags = "-hide_banner -stats -n -loglevel error",
                OutputFlags = "-movflags +faststart",
                InjectSyncSafeFlags = true,
                LastOutputDir = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory) + "\\",
                EncodeUseLossless = false,
                CompressedProfile = new ModeRenderProfile(),
                LosslessProfile = new ModeRenderProfile(),
                CombineProfile = new ModeRenderProfile(),
                ExtractProfile = new ModeRenderProfile()
            };
            return (fresh, true);
        }

        try
        {
            string json = File.ReadAllText(path);
            var loaded = JsonSerializer.Deserialize<AppSettings>(json) ?? new AppSettings();
            loaded.InputFlags = SanitizeFlags(loaded.InputFlags);
            loaded.OutputFlags = SanitizeFlags(loaded.OutputFlags);

            loaded.CompressedProfile ??= new ModeRenderProfile();
            loaded.LosslessProfile ??= new ModeRenderProfile();
            loaded.AudioOnlyProfile ??= new ModeRenderProfile();
            loaded.CombineProfile ??= new ModeRenderProfile();
            loaded.ExtractProfile ??= new ModeRenderProfile();
            loaded.CustomTheme ??= new CustomThemeConfig();

            loaded.CompressedProfile.NormalizeAfterLoad();
            loaded.LosslessProfile.NormalizeAfterLoad();
            loaded.AudioOnlyProfile.NormalizeAfterLoad();
            loaded.CombineProfile.NormalizeAfterLoad();
            loaded.ExtractProfile.NormalizeAfterLoad();

            if (loaded.EncodeUseLossless && !loaded.LosslessProfile.RememberSettings)
                loaded.EncodeUseLossless = false;
            if (loaded.EncodeAudioOnly && !loaded.AudioOnlyProfile.RememberSettings)
                loaded.EncodeAudioOnly = false;

            if (loaded.FlagExamples.Count == 0)
                loaded.FlagExamples = DefaultFlagExamples();

            loaded.CleanupOldHistoryFiles();
            return (loaded, false);
        }
        catch
        {
            // Keep the unreadable file: the next Save() would otherwise replace it with defaults
            try
            {
                string backup = Path.Combine(GetAppDataDir(), $"Settings.unreadable-{DateTime.Now:yyyy-MM-dd_HH-mm-ss}.json");
                File.Copy(path, backup, overwrite: true);
                LoadWarning = $"Settings could not be read, so defaults were loaded. Your old file was kept as {Path.GetFileName(backup)}.";
            }
            catch
            {
                LoadWarning = "Settings could not be read, so defaults were loaded.";
            }
            return (new AppSettings(), false);
        }
    }

    public void Save()
    {
        InputFlags = SanitizeFlags(InputFlags);
        OutputFlags = SanitizeFlags(OutputFlags);
        Directory.CreateDirectory(GetAppDataDir());
        var opts = new JsonSerializerOptions { WriteIndented = true };
        // Write beside the real file first so a crash mid-save cannot leave a half-written settings file
        string path = GetSettingsFilePath();
        string temp = path + ".tmp";
        File.WriteAllText(temp, JsonSerializer.Serialize(this, opts));
        File.Move(temp, path, overwrite: true);
    }

    public void CleanupOldHistoryFiles(int maxAgeHours = 48)
    {
        try
        {
            string hist = GetHistoryDir();
            DateTime cutoff = DateTime.Now.AddHours(-maxAgeHours);
            foreach (string file in Directory.GetFiles(hist))
            {
                string ext = Path.GetExtension(file).ToLowerInvariant();
                if ((ext == ".bat" || ext == ".txt") && File.GetLastWriteTime(file) < cutoff)
                {
                    File.Delete(file);
                }
            }
        }
        catch { /* Non-fatal temp cleanup */ }
    }
}
