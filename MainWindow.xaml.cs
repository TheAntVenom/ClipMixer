using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using AntVenomClipMixer.Models;
using AntVenomClipMixer.Services;

namespace AntVenomClipMixer;

public partial class MainWindow : Window
{
    private static readonly Regex FfmpegTimeRegex =
        new(@"time=(\d{2}):(\d{2}):(\d{2}(?:\.\d+)?)", RegexOptions.Compiled);

    private static readonly Regex FfmpegJobRegex =
        new($@"^{FfmpegScriptBuilder.JobMarker} (\d+) of (\d+)$", RegexOptions.Compiled);

    private static readonly Regex FfmpegSpeedRegex =
        new(@"speed=\s*([0-9.]+x)", RegexOptions.Compiled);

    private static readonly HashSet<string> AudioOnlyExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".wav", ".mp3", ".flac", ".m4a", ".aac", ".ogg", ".opus", ".ac3", ".eac3", ".wma", ".aiff", ".alac", ".mka"
    };

    private AppSettings _settings;

    // Segregated selected clips per mode!
    private readonly Dictionary<string, List<ProbedClipInfo>> _clipsByMode = new()
    {
        ["Encode"] = new(),
        ["Combine"] = new(),
        ["Extract"] = new()
    };

    private readonly Dictionary<string, int> _selectedClipIndexByMode = new()
    {
        ["Encode"] = -1,
        ["Combine"] = -1,
        ["Extract"] = -1
    };

    // Unified reorderable audio track queues per mode
    private readonly Dictionary<string, List<InjectAudioTrackItem>> _audioTracksByMode = new()
    {
        ["Encode"] = new(),
        ["Combine"] = new(),
        ["Extract"] = new()
    };

    // Session-scoped memory of track selection when consecutive clips share the same track count
    private readonly Dictionary<string, int> _lastClipAudioTrackCountByMode = new();
    private readonly Dictionary<string, Dictionary<int, bool>> _lastEnabledStreamsByMode = new();

    private string _activeModeKey = "Encode";
    private bool _suppressTimecodeSync;
    private bool _suppressClipReencodeCheckSync;
    private bool _suppressSettingsSync = true;
    private bool _clipUseFrames;
    private readonly List<ClipTrimRangeItem> _clipTrimRanges = new()
    {
        new ClipTrimRangeItem { StartSeconds = 0.0, EndSeconds = 817.0 }
    };
    private string? _overrideCommandPreview;
    private bool _isRunningDirect;
    private CancellationTokenSource? _directRunCts;
    private bool _closeWhenRunStops;
    private CancellationTokenSource? _frameIndexCts;
    private bool _frameIndexLoading;

    public MainWindow()
    {
        InitializeComponent();
        var (loaded, isFirstRun) = AppSettings.Load();
        _settings = loaded;

        RestoreSavedWindowBounds();

        LoadCustomThemeFieldsIntoUi();
        ApplyTheme(_settings.ThemeMode);
        SelectComboByContent(CmbTheme, _settings.ThemeMode);
        SelectComboByContent(CmbQualityProfile, _settings.QualityProfileCompressed);

        TxtOutputDir.Text = _settings.LastOutputDir;
        UpdateOpenOutputDirButtonState();
        TxtSetLossless.Text = _settings.CodecLossless;
        TxtSetCompressed.Text = _settings.CodecCompressed;
        TxtSetExtLossless.Text = _settings.OutExtLossless;
        TxtSetExtCompressed.Text = _settings.OutExtCompressed;
        TxtQualityVal.Text = _settings.QualityValueCompressed;
        TxtQualityCustomTemplate.Text = _settings.QualityCustomTemplateCompressed;
        TxtAudCodec.Text = _settings.AudReencodeCodec;
        TxtAudBitrate.Text = _settings.AudReencodeBitrate;
        TxtInjectAudCodec.Text = _settings.AudReencodeCodec;
        TxtInjectAudBitrate.Text = _settings.AudReencodeBitrate;
        TxtSetFfmpegExe.Text = _settings.FfmpegExePath;
        TxtInputFlags.Text = _settings.InputFlags;
        TxtOutputFlags.Text = _settings.OutputFlags;
        ChkInjectSyncSafe.IsChecked = _settings.InjectSyncSafeFlags;

        SyncWelcomeBannerControlsFromSettings();
        if (isFirstRun)
        {
            FirstRunBanner.Visibility = Visibility.Visible;
        }

        UpdateQualityHintsUi();
        UpdateWelcomeBannerState();
        UpdateEncodeHeaderAndToggleUi();
        RebuildFlagCookbookButtons();
        _suppressSettingsSync = false;

        LoadActiveProfileIntoUi();
        SyncClipTrimControlsFromState();
        RenderActiveModeClipsList();
        RenderUniversalAudioQueueRows();
        ValidateConcatState();
        RefreshCommandPreview();
        if (AppSettings.LoadWarning.Length > 0)
            SetRunStatus(AppSettings.LoadWarning, "F59E0B");
    }

    private void ImgBrandIcon_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = "https://x.com/AntVenom",
                UseShellExecute = true
            });
        }
        catch { }
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateDynamicMinWidth();
    }

    protected override void OnDpiChanged(DpiScale oldDpi, DpiScale newDpi)
    {
        base.OnDpiChanged(oldDpi, newDpi);
        UpdateDynamicMinWidth();
    }

    private void UpdateDynamicMinWidth()
    {
        if (TopMenuStack is null || TopNavBorder is null || RootLayoutGrid is null) return;

        // Measure the exact unconstrained width of the top navigation bar for the user's rendered fonts & DPI
        TopMenuStack.Measure(new Size(double.PositiveInfinity, double.PositiveInfinity));

        double navChrome = TopNavBorder.Padding.Left + TopNavBorder.Padding.Right
                         + TopNavBorder.BorderThickness.Left + TopNavBorder.BorderThickness.Right;
        double rootMargin = RootLayoutGrid.Margin.Left + RootLayoutGrid.Margin.Right;

        // Account for Windows 10/11 invisible non-client resize borders (~16px total)
        double nonClientWidth = (Content is FrameworkElement fe && fe.ActualWidth > 0 && ActualWidth > fe.ActualWidth)
            ? (ActualWidth - fe.ActualWidth)
            : 16.0;

        double requiredMinWidth = Math.Ceiling(TopMenuStack.DesiredSize.Width + navChrome + rootMargin + nonClientWidth + 8.0);
        MinWidth = Math.Max(760.0, requiredMinWidth);

        if (WindowState == WindowState.Normal && Width < MinWidth)
        {
            Width = MinWidth;
        }
    }

    private void RestoreSavedWindowBounds()
    {
        if (_settings.WindowWidth is > 400 && _settings.WindowHeight is > 300)
        {
            Width = Math.Max(MinWidth, _settings.WindowWidth.Value);
            Height = Math.Max(MinHeight, _settings.WindowHeight.Value);
        }

        if (_settings.WindowLeft.HasValue && _settings.WindowTop.HasValue
            && !double.IsNaN(_settings.WindowLeft.Value) && !double.IsNaN(_settings.WindowTop.Value))
        {
            double savedLeft = _settings.WindowLeft.Value;
            double savedTop = _settings.WindowTop.Value;
            double savedW = Width;
            double savedH = Height;

            double vLeft = SystemParameters.VirtualScreenLeft;
            double vTop = SystemParameters.VirtualScreenTop;
            double vRight = vLeft + SystemParameters.VirtualScreenWidth;
            double vBottom = vTop + SystemParameters.VirtualScreenHeight;

            // Ensure at least 120x80 of the window remains visible on active monitor(s)
            bool visibleHorizontally = (savedLeft + savedW > vLeft + 120) && (savedLeft < vRight - 120);
            bool visibleVertically = (savedTop + savedH > vTop + 80) && (savedTop < vBottom - 80);

            if (visibleHorizontally && visibleVertically)
            {
                WindowStartupLocation = WindowStartupLocation.Manual;
                Left = savedLeft;
                Top = savedTop;
            }
        }

        if (_settings.WindowMaximized)
        {
            WindowState = WindowState.Maximized;
        }
    }

    private void Window_Closing(object? sender, System.ComponentModel.CancelEventArgs e)
    {
        if (_settings is null) return;

        // Closing used to leave FFmpeg running in the background, so stop it first and close once it has exited
        if (_isRunningDirect)
        {
            e.Cancel = true;
            if (_closeWhenRunStops) return;

            var answer = MessageBox.Show(
                this,
                "FFmpeg is still running. Stop it and close Clip Mixer?\n\nThe file it's working on will be left unfinished.",
                "Close Clip Mixer?",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning,
                MessageBoxResult.No);
            if (answer != MessageBoxResult.Yes) return;
            if (!_isRunningDirect)
            {
                Dispatcher.BeginInvoke(Close); // The run finished while the question was open
                return;
            }

            _closeWhenRunStops = true;
            SetRunStatus("Stopping FFmpeg before closing...", "F59E0B");
            _directRunCts?.Cancel();
            return;
        }

        Rect bounds = WindowState == WindowState.Normal
            ? new Rect(Left, Top, Width, Height)
            : RestoreBounds;

        if (!bounds.IsEmpty && bounds.Width > 0 && bounds.Height > 0
            && !double.IsNaN(bounds.Left) && !double.IsNaN(bounds.Top)
            && !double.IsInfinity(bounds.Left) && !double.IsInfinity(bounds.Top))
        {
            _settings.WindowLeft = Math.Round(bounds.Left);
            _settings.WindowTop = Math.Round(bounds.Top);
            _settings.WindowWidth = Math.Round(bounds.Width);
            _settings.WindowHeight = Math.Round(bounds.Height);
        }

        _settings.WindowMaximized = WindowState == WindowState.Maximized;
        _settings.Save();
    }

    private string DetermineCheckedModeKey()
    {
        if (TabCombine?.IsChecked == true) return "Combine";
        if (TabExtract?.IsChecked == true) return "Extract";
        if (TabSettings?.IsChecked == true) return "Settings";
        return "Encode";
    }

    private List<ProbedClipInfo> GetActiveClips() =>
        _clipsByMode.TryGetValue(_activeModeKey, out var list) ? list : new List<ProbedClipInfo>();

    private ModeRenderProfile? GetActiveModeProfile() => _activeModeKey switch
    {
        "Encode" => _settings.EncodeAudioOnly ? _settings.AudioOnlyProfile
            : _settings.EncodeUseLossless ? _settings.LosslessProfile
            : _settings.CompressedProfile,
        "Combine" => _settings.CombineProfile,
        "Extract" => _settings.ExtractProfile,
        _ => null
    };

    private void UpdateEncodeHeaderAndToggleUi()
    {
        if (_settings is null) return;
        if (RbEncodeCompressed is not null && RbEncodeLossless is not null && RbEncodeAudioOnly is not null)
        {
            bool prevSuppress = _suppressSettingsSync;
            _suppressSettingsSync = true;
            var wanted = _settings.EncodeAudioOnly ? RbEncodeAudioOnly
                : _settings.EncodeUseLossless ? RbEncodeLossless
                : RbEncodeCompressed;
            if (wanted.IsChecked != true) wanted.IsChecked = true;
            _suppressSettingsSync = prevSuppress;
        }

        // Audio Only has no video to set up, and only works with the videos' own tracks
        bool audioOnly = _activeModeKey == "Encode" && _settings.EncodeAudioOnly;
        if (TxtReencodeHeading is not null)
            TxtReencodeHeading.Text = audioOnly ? "Extract Audio from All Clips" : "Encode Video(s)";
        if (ChkUseVideo is not null)
        {
            var videoVisibility = audioOnly ? Visibility.Collapsed : Visibility.Visible;
            ChkUseVideo.Visibility = videoVisibility;
            BorderVideoOptionsBody.Visibility = videoVisibility;
            BtnAddUniversalAudio.Visibility = videoVisibility;
            ChkUniversalLimitToVideo.Visibility = videoVisibility;
            TxtAudioOnlyHint.Visibility = audioOnly ? Visibility.Visible : Visibility.Collapsed;
        }

        string compressedLabel = string.IsNullOrWhiteSpace(_settings.CodecCompressed)
            ? "not set"
            : _settings.CodecCompressed.Trim();
        string losslessLabel = string.IsNullOrWhiteSpace(_settings.CodecLossless)
            ? "not set"
            : _settings.CodecLossless.Trim();

        if (TxtEncodeCompressedCodecSub is not null)
            TxtEncodeCompressedCodecSub.Text = compressedLabel;
        if (TxtEncodeLosslessCodecSub is not null)
            TxtEncodeLosslessCodecSub.Text = losslessLabel;
        if (TxtCombineCompressedCodecSub is not null)
            TxtCombineCompressedCodecSub.Text = compressedLabel;
        if (TxtCombineLosslessCodecSub is not null)
            TxtCombineLosslessCodecSub.Text = losslessLabel;
        if (RbClipVideoCompressed is not null)
            RbClipVideoCompressed.Content = $"Compressed ({compressedLabel})";
        if (RbClipVideoLossless is not null)
            RbClipVideoLossless.Content = $"Lossless ({losslessLabel})";
    }

    private void LoadCustomThemeFieldsIntoUi()
    {
        var c = _settings.CustomTheme;
        if (!IsValidHex6(c.Accent)) c.Accent = "FF4444";
        TxtCustomBg.Text = c.Bg;
        TxtCustomText.Text = c.Text;
        TxtCustomSub.Text = c.Sub;
        TxtCustomFieldBg.Text = c.FieldBg;
        TxtCustomFieldText.Text = c.FieldText;
        TxtCustomAccent.Text = c.Accent;
        UpdateCustomThemeSwatches();
    }

    private void UpdateCustomThemeSwatches()
    {
        var c = _settings.CustomTheme;
        SwatchCustomBg.Background = BrushFromHex(c.Bg, "111111");
        SwatchCustomText.Background = BrushFromHex(c.Text, "F2F4F8");
        SwatchCustomSub.Background = BrushFromHex(c.Sub, "AAAAAA");
        SwatchCustomFieldBg.Background = BrushFromHex(c.FieldBg, "242834");
        SwatchCustomFieldText.Background = BrushFromHex(c.FieldText, "FF8888");
        SwatchCustomAccent.Background = BrushFromHex(c.Accent, "FF4444");
    }

    private void UpdateQualityHintsUi()
    {
        if (TxtQualityHint is null || PanelCustomQualityTemplate is null || TxtQualityVal is null || _settings is null) return;

        string prof = _settings.QualityProfileCompressed;
        string val = string.IsNullOrWhiteSpace(_settings.QualityValueCompressed) ? "20" : _settings.QualityValueCompressed.Trim();

        TxtQualityVal.IsEnabled = prof != "NONE";
        PanelCustomQualityTemplate.Visibility = prof == "CUSTOM" ? Visibility.Visible : Visibility.Collapsed;

        TxtQualityHint.Text = prof switch
        {
            "NONE" => "No quality flags will be added. (Encoder falls back to default low bitrate — usually blurry!)",
            "CRF" => $"Value is CRF (lower = higher quality) · Injected as: -crf {val} · Recommended: 20 = Sharp, 24 = Good, 28 = Meh",
            "BITRATE" => $"Value is target video bitrate in Mbps · Injected as: -b:v {val}M · Recommended: 20+ = Sharp",
            "NVENC_QP" => $"Value is NVENC Constant QP (lower = higher quality) · Injected as: -rc constqp -qp {val} -b:v 0K · Recommended: 20 = Sharp, 25 = Good, 30 = Meh",
            "CUSTOM" => $"For custom templates, use {{Q}} or {{BR}} (Value above replaces both) · Preview: {(_settings.QualityCustomTemplateCompressed ?? "").Replace("{Q}", val).Replace("{BR}", val)}",
            _ => ""
        };
    }

    private void LoadActiveProfileIntoUi()
    {
        if (_settings is null) return;

        var profile = GetActiveModeProfile();
        if (profile is null) return;

        _suppressSettingsSync = true;

        UpdateEncodeHeaderAndToggleUi();
        if (TxtInjectAudCodec is not null) TxtInjectAudCodec.Text = _settings.AudReencodeCodec;
        if (TxtInjectAudBitrate is not null) TxtInjectAudBitrate.Text = _settings.AudReencodeBitrate;

        ChkUseVideo.IsChecked = profile.UseVideoOptions;
        TxtVidW.Text = profile.VidWidth;
        TxtVidH.Text = profile.VidHeight;
        TxtVidFps.Text = profile.VidFps;
        ChkStretch.IsChecked = profile.VidStretch;
        ChkInterp.IsChecked = profile.VidInterpolate;
        if (CmbVidRotate is not null)
        {
            string rot = profile.VidRotate ?? "0";
            foreach (ComboBoxItem item in CmbVidRotate.Items)
            {
                if ((item.Tag?.ToString() ?? "0") == rot)
                {
                    CmbVidRotate.SelectedItem = item;
                    break;
                }
            }
        }
        if (ChkVidFlipH is not null) ChkVidFlipH.IsChecked = profile.VidFlipHorizontal;
        if (ChkVidFlipV is not null) ChkVidFlipV.IsChecked = profile.VidFlipVertical;

        ChkUseAudio.IsChecked = profile.UseAudioOptions;
        ChkUniversalLimitToVideo.IsChecked = profile.AudLimitToVideoLength;
        ChkUniversalCombineTracks.IsChecked = profile.AudCombineTracks;
        TxtUniversalCombinedTitle.Text = profile.AudCombinedTrackTitle ?? "";
        PanelUniversalCombinedTitle.Visibility = profile.AudCombineTracks ? Visibility.Visible : Visibility.Collapsed;

        ChkAudForceSr.IsChecked = profile.AudForceSampleRate;
        TxtAudSr.Text = profile.AudSampleRate;
        ChkAudForceCh.IsChecked = profile.AudForceChannels;
        TxtAudCh.Text = profile.AudChannels;
        ChkAudLoudnorm.IsChecked = profile.AudLoudnorm;

        ChkRememberHub.IsChecked = profile.RememberSettings;
        TxtRememberHint.Text = _activeModeKey switch
        {
            "Encode" => _settings.EncodeAudioOnly
                ? "Saved independently for Audio Only mode"
                : _settings.EncodeUseLossless
                ? "Saved independently for Lossless mode"
                : "Saved independently for Compressed mode",
            "Combine" => "Saved independently for Combine mode",
            "Extract" => "Saved independently for Clip & Mix mode",
            _ => "Saved independently for Compressed mode"
        };

        if (_activeModeKey == "Combine" && profile.UseVideoOptions && RbCombineNoReencode?.IsChecked == true)
        {
            RbCombineNoReencode.IsChecked = false;
            RbCombineCompressed.IsChecked = true;
        }

        if (ChkCombineClipRanges is not null)
        {
            ChkCombineClipRanges.IsChecked = _settings.ExtractProfile.ClipCombineIntoOne;
        }
        var clipProfile = _settings.ExtractProfile;
        ChkClipReencodeVideo.IsChecked = clipProfile.ClipReencodeVideo;
        RbClipVideoLossless.IsChecked = clipProfile.ClipReencodeVideoMode == "lossless";
        RbClipVideoCompressed.IsChecked = clipProfile.ClipReencodeVideoMode != "lossless";
        UpdateClipVideoReencodeUiState();

        _suppressSettingsSync = false;
        UpdateSectionEnabledStates();
        UpdateClipCombineUiState();
        UpdateClipAudioReencodeUiState();
        if (_activeModeKey is "Encode" or "Combine" or "Extract")
            RenderUniversalAudioQueueRows();
    }

    private void RenderActiveModeClipsList()
    {
        if (ClipsListBox is null) return;
        var clips = GetActiveClips();

        ClipsListBox.Items.Clear();
        for (int i = 0; i < clips.Count; i++)
        {
            var probed = clips[i];
            var item = new ListBoxItem
            {
                Content = $"{i + 1:D2}. {probed.FileName}",
                ToolTip = probed.FormatFiveLineSummary(),
                Padding = new Thickness(4, 3, 4, 3)
            };
            ClipsListBox.Items.Add(item);
        }

        if (_activeModeKey == "Extract")
        {
            BtnSelectFiles.Content = "Open Video...";
            TxtClipCountSummary.Text = clips.Count == 0
                ? "0 clips selected · 1 source video in Clip & Mix mode"
                : "1 clip selected · Click item to inspect details below";
            if (TxtEmptyClipsHint is not null)
                TxtEmptyClipsHint.Text = "Drag & Drop, or click Open Video";
        }
        else
        {
            BtnSelectFiles.Content = "Open Videos...";
            TxtClipCountSummary.Text = clips.Count == 1
                ? "1 clip selected · Click item to inspect details below"
                : $"{clips.Count} clips selected · Click any item to inspect details below";
            if (TxtEmptyClipsHint is not null)
                TxtEmptyClipsHint.Text = "Drag & Drop, or click Open Videos";
        }

        if (TxtEmptyClipsHint is not null)
        {
            TxtEmptyClipsHint.Visibility = clips.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        }

        if (clips.Count > 0)
        {
            int savedIdx = _selectedClipIndexByMode.TryGetValue(_activeModeKey, out int idx) ? idx : 0;
            if (savedIdx < 0 || savedIdx >= clips.Count) savedIdx = 0;
            ClipsListBox.SelectedIndex = savedIdx;
            TxtSelectedClipInfo.Text = clips[savedIdx].FormatFiveLineSummary();
        }
        else
        {
            TxtSelectedClipInfo.Text = "Select a clip in the list above to inspect its codec, resolution, audio tracks, duration, and file size.";
        }
    }

    private static void SelectComboByContent(ComboBox cmb, string target)
    {
        foreach (var obj in cmb.Items)
        {
            if (obj is ComboBoxItem item && string.Equals(item.Content?.ToString(), target, StringComparison.OrdinalIgnoreCase))
            {
                cmb.SelectedItem = item;
                return;
            }
        }
        if (cmb.Items.Count > 0) cmb.SelectedIndex = 0;
    }

    private void UpdateSectionEnabledStates()
    {
        if (BorderVideoOptionsBody is null || BorderAudioOptionsBody is null) return;

        bool videoOn = ChkUseVideo.IsChecked == true;
        BorderVideoOptionsBody.IsEnabled = videoOn;
        BorderVideoOptionsBody.Opacity = videoOn ? 1.0 : 0.35;

        bool audioOn = ChkUseAudio.IsChecked == true;
        BorderAudioOptionsBody.IsEnabled = audioOn;
        BorderAudioOptionsBody.Opacity = audioOn ? 1.0 : 0.35;

        if (PanelUniversalCombinedTitle is not null && ChkUniversalCombineTracks is not null)
        {
            bool combineOn = ChkUniversalCombineTracks.IsChecked == true;
            PanelUniversalCombinedTitle.Visibility = combineOn ? Visibility.Visible : Visibility.Collapsed;
        }
    }

    private void FlagCookbookScroll_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            sv.ScrollToVerticalOffset(sv.VerticalOffset - e.Delta / 3.0);
            e.Handled = true;
        }
    }

    private void RebuildFlagCookbookButtons()
    {
        FlagExamplesItems.Items.Clear();
        foreach (var entry in _settings.FlagExamples)
        {
            var row = new DockPanel { Margin = new Thickness(0, 0, 0, 8) };

            if (entry.IsUserAdded)
            {
                var delBtn = new Button
                {
                    Content = "✕",
                    Padding = new Thickness(7, 2, 7, 2),
                    Margin = new Thickness(6, 0, 0, 0),
                    ToolTip = "Delete custom flag note"
                };
                DockPanel.SetDock(delBtn, Dock.Right);
                delBtn.Click += (_, _) =>
                {
                    _settings.FlagExamples.Remove(entry);
                    _settings.Save();
                    RebuildFlagCookbookButtons();
                };
                row.Children.Add(delBtn);
            }

            var addOutBtn = new Button
            {
                Content = "+O",
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(5, 0, 0, 0),
                ToolTip = "Append to Output Flags"
            };
            DockPanel.SetDock(addOutBtn, Dock.Right);
            addOutBtn.Click += (_, _) =>
            {
                if (!TxtOutputFlags.Text.Contains(entry.Flag, StringComparison.OrdinalIgnoreCase))
                    TxtOutputFlags.Text = (TxtOutputFlags.Text.Trim() + " " + entry.Flag).Trim();
            };
            row.Children.Add(addOutBtn);

            var addInBtn = new Button
            {
                Content = "+I",
                FontWeight = FontWeights.SemiBold,
                Padding = new Thickness(8, 2, 8, 2),
                Margin = new Thickness(10, 0, 0, 0),
                ToolTip = "Append to Input Flags"
            };
            DockPanel.SetDock(addInBtn, Dock.Right);
            addInBtn.Click += (_, _) =>
            {
                if (!TxtInputFlags.Text.Contains(entry.Flag, StringComparison.OrdinalIgnoreCase))
                    TxtInputFlags.Text = (TxtInputFlags.Text.Trim() + " " + entry.Flag).Trim();
            };
            row.Children.Add(addInBtn);

            row.Children.Add(new TextBlock
            {
                Text = $"[{entry.Category}] {entry.Flag} — {entry.Description}",
                VerticalAlignment = VerticalAlignment.Center,
                TextWrapping = TextWrapping.Wrap
            });
            FlagExamplesItems.Items.Add(row);
        }
    }

    private void BtnAddFlagNote_Click(object sender, RoutedEventArgs e)
    {
        string rawFlag = TxtNewFlag.Text.Trim();
        string desc = TxtNewFlagDesc.Text.Trim();
        if (string.IsNullOrEmpty(rawFlag) || string.IsNullOrEmpty(desc)) return;

        string cat = (CmbNewFlagCat.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "OUTPUT";
        if (!rawFlag.StartsWith('-')) rawFlag = "-" + rawFlag;

        _settings.FlagExamples.Add(new FlagExampleEntry
        {
            Category = cat,
            Flag = rawFlag,
            Description = desc,
            IsUserAdded = true
        });
        TxtNewFlag.Text = "";
        TxtNewFlagDesc.Text = "";
        _settings.Save();
        RebuildFlagCookbookButtons();
    }

    private void BtnResetInputFlags_Click(object sender, RoutedEventArgs e) =>
        TxtInputFlags.Text = "-hide_banner -stats -n -loglevel error";

    private void BtnResetOutputFlags_Click(object sender, RoutedEventArgs e) =>
        TxtOutputFlags.Text = "-movflags +faststart";

    private void ChkInjectSyncSafe_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;
        _settings.InjectSyncSafeFlags = ChkInjectSyncSafe.IsChecked == true;
        _settings.Save();
        RefreshCommandPreview();
    }

    private static bool IsValidHex6(string? s) =>
        !string.IsNullOrWhiteSpace(s) && Regex.IsMatch(s.Trim(), "^[0-9A-Fa-f]{6}$");

    private static string NudgeHexBrightness(string hex6, int delta)
    {
        string clean = IsValidHex6(hex6) ? hex6.Trim() : "1B1D22";
        int r = Math.Clamp(Convert.ToInt32(clean.Substring(0, 2), 16) + delta, 0, 255);
        int g = Math.Clamp(Convert.ToInt32(clean.Substring(2, 2), 16) + delta, 0, 255);
        int b = Math.Clamp(Convert.ToInt32(clean.Substring(4, 2), 16) + delta, 0, 255);
        return $"{r:X2}{g:X2}{b:X2}";
    }

    private static bool IsLightHex(string hex6)
    {
        string clean = IsValidHex6(hex6) ? hex6.Trim() : "1B1D22";
        int r = Convert.ToInt32(clean.Substring(0, 2), 16);
        int g = Convert.ToInt32(clean.Substring(2, 2), 16);
        int b = Convert.ToInt32(clean.Substring(4, 2), 16);
        return (r * 299 + g * 587 + b * 114) / 1000 > 145;
    }

    private static SolidColorBrush TranslucentBrushFromHex(string? hex6, byte alpha = 0x33, string fallback = "FF4444")
    {
        string clean = (hex6 ?? "").Trim().TrimStart('#');
        if (!IsValidHex6(clean)) clean = fallback;
        byte r = Convert.ToByte(clean.Substring(0, 2), 16);
        byte g = Convert.ToByte(clean.Substring(2, 2), 16);
        byte b = Convert.ToByte(clean.Substring(4, 2), 16);
        return new SolidColorBrush(Color.FromArgb(alpha, r, g, b));
    }

    public void ApplyTheme(string mode)
    {
        _settings.ThemeMode = mode;
        if (PanelCustomTheme is not null)
        {
            PanelCustomTheme.Visibility = mode == "Custom" ? Visibility.Visible : Visibility.Collapsed;
        }

        var res = Application.Current.Resources;
        if (mode == "Light")
        {
            res["AvBgBrush"] = BrushFromHex("F1F5F9");
            res["AvSurfaceBrush"] = BrushFromHex("FFFFFF");
            res["AvFieldBgBrush"] = BrushFromHex("F8FAFC");
            res["AvBorderBrush"] = BrushFromHex("CBD5E1");
            res["AvTextBrush"] = BrushFromHex("0F172A");
            res["AvSubBrush"] = BrushFromHex("475569");
            res["AvFieldTextBrush"] = BrushFromHex("0F172A");
            res["AvAccentBrush"] = BrushFromHex("0284C7");
            res["AvSelectionBgBrush"] = TranslucentBrushFromHex("0284C7", 0x26);
        }
        else if (mode == "Custom")
        {
            var c = _settings.CustomTheme;
            string bg = IsValidHex6(c.Bg) ? c.Bg : "111111";
            bool light = IsLightHex(bg);
            string surface = NudgeHexBrightness(bg, light ? -8 : 10);
            string border = NudgeHexBrightness(bg, light ? -36 : 36);
            string accent = IsValidHex6(c.Accent) ? c.Accent : "FF4444";

            res["AvBgBrush"] = BrushFromHex(bg, "111111");
            res["AvSurfaceBrush"] = BrushFromHex(surface, "1A1A1E");
            res["AvBorderBrush"] = BrushFromHex(border, "333846");
            res["AvFieldBgBrush"] = BrushFromHex(c.FieldBg, "242834");
            res["AvTextBrush"] = BrushFromHex(c.Text, "F2F4F8");
            res["AvSubBrush"] = BrushFromHex(c.Sub, "AAAAAA");
            res["AvFieldTextBrush"] = BrushFromHex(c.FieldText, "FF8888");
            res["AvAccentBrush"] = BrushFromHex(accent, "FF4444");
            res["AvSelectionBgBrush"] = TranslucentBrushFromHex(accent, light ? (byte)0x28 : (byte)0x38, "FF4444");
        }
        else
        {
            // Default Dark Theme
            res["AvBgBrush"] = BrushFromHex("111111");
            res["AvSurfaceBrush"] = BrushFromHex("1A1A1E");
            res["AvFieldBgBrush"] = BrushFromHex("242834");
            res["AvBorderBrush"] = BrushFromHex("333846");
            res["AvTextBrush"] = BrushFromHex("F2F4F8");
            res["AvSubBrush"] = BrushFromHex("AAAAAA");
            res["AvFieldTextBrush"] = BrushFromHex("FF8888");
            res["AvAccentBrush"] = BrushFromHex("FF4444");
            res["AvSelectionBgBrush"] = TranslucentBrushFromHex("FF4444", 0x33);
        }

        ApplyThemeToWindowFrame();
    }

    private void ApplyThemeToWindowFrame()
    {
        var res = Application.Current.Resources;
        Color bg = ((SolidColorBrush)res["AvBgBrush"]).Color;
        WindowFrame.Apply(
            this,
            caption: bg,
            text: ((SolidColorBrush)res["AvTextBrush"]).Color,
            border: ((SolidColorBrush)res["AvBorderBrush"]).Color,
            dark: !IsLightHex($"{bg.R:X2}{bg.G:X2}{bg.B:X2}"));
    }

    // The constructor applies the theme before the window has a handle, so the frame is colored here
    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        ApplyThemeToWindowFrame();
    }

    private static SolidColorBrush BrushFromHex(string? hex6, string fallback = "111111")
    {
        string clean = (hex6 ?? "").Trim().TrimStart('#');
        if (!IsValidHex6(clean)) clean = fallback;
        return (SolidColorBrush)new BrushConverter().ConvertFromString("#" + clean)!;
    }

    private void CustomThemeHex_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;

        string bg = TxtCustomBg.Text.Trim();
        string txt = TxtCustomText.Text.Trim();
        string sub = TxtCustomSub.Text.Trim();
        string fbg = TxtCustomFieldBg.Text.Trim();
        string ftxt = TxtCustomFieldText.Text.Trim();
        string acc = TxtCustomAccent.Text.Trim();

        bool allValid = IsValidHex6(bg) && IsValidHex6(txt) && IsValidHex6(sub)
                        && IsValidHex6(fbg) && IsValidHex6(ftxt) && IsValidHex6(acc);
        TxtCustomHexHint.Text = allValid
            ? "Custom Theme Colors — Live 6-digit hex RGB applied & saved:"
            : "Enter 6 hex digits (0–9, A–F) per box — e.g. 111111:";

        if (IsValidHex6(bg)) _settings.CustomTheme.Bg = bg.ToUpperInvariant();
        if (IsValidHex6(txt)) _settings.CustomTheme.Text = txt.ToUpperInvariant();
        if (IsValidHex6(sub)) _settings.CustomTheme.Sub = sub.ToUpperInvariant();
        if (IsValidHex6(fbg)) _settings.CustomTheme.FieldBg = fbg.ToUpperInvariant();
        if (IsValidHex6(ftxt)) _settings.CustomTheme.FieldText = ftxt.ToUpperInvariant();
        if (IsValidHex6(acc)) _settings.CustomTheme.Accent = acc.ToUpperInvariant();

        UpdateCustomThemeSwatches();
        if (_settings.ThemeMode == "Custom")
        {
            ApplyTheme("Custom");
        }
        _settings.Save();
    }

    private void BtnResetCustomTheme_Click(object sender, RoutedEventArgs e)
    {
        _suppressSettingsSync = true;
        _settings.CustomTheme = new CustomThemeConfig
        {
            Bg = "111111",
            Text = "F2F4F8",
            Sub = "AAAAAA",
            FieldBg = "242834",
            FieldText = "FF8888",
            Accent = "FF4444"
        };
        LoadCustomThemeFieldsIntoUi();
        _suppressSettingsSync = false;

        if (_settings.ThemeMode == "Custom")
            ApplyTheme("Custom");
        _settings.Save();
    }

    private static bool IsFfmpegInEnvironmentPath()
    {
        try
        {
            var candidates = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            void Collect(string? raw)
            {
                if (string.IsNullOrWhiteSpace(raw)) return;
                foreach (string part in raw.Split(';', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                {
                    string cleanDir = Environment.ExpandEnvironmentVariables(part.Trim('"'));
                    if (!string.IsNullOrWhiteSpace(cleanDir))
                        candidates.Add(cleanDir);
                }
            }

            Collect(Environment.GetEnvironmentVariable("PATH"));
            Collect(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.User));
            Collect(Environment.GetEnvironmentVariable("PATH", EnvironmentVariableTarget.Machine));

            foreach (string dir in candidates)
            {
                try
                {
                    if (File.Exists(Path.Combine(dir, "ffmpeg.exe")))
                        return true;
                }
                catch { }
            }
        }
        catch { }

        return false;
    }

    private static bool IsValidFfmpegExeFile(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath)) return false;
        string clean = rawPath.Trim().Trim('"');
        try
        {
            return clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) && File.Exists(clean);
        }
        catch
        {
            return false;
        }
    }

    private void SyncWelcomeBannerControlsFromSettings()
    {
        if (_settings is null || TxtWelcomeLossless is null) return;

        bool prev = _suppressSettingsSync;
        _suppressSettingsSync = true;
        TxtWelcomeLossless.Text = _settings.CodecLossless;
        TxtWelcomeCompressed.Text = _settings.CodecCompressed;
        TxtWelcomeExtLossless.Text = _settings.OutExtLossless;
        TxtWelcomeExtCompressed.Text = _settings.OutExtCompressed;
        SelectComboByContent(CmbWelcomeQualityProfile, _settings.QualityProfileCompressed);
        TxtWelcomeQualityVal.Text = _settings.QualityValueCompressed;
        TxtWelcomeQualityCustomTemplate.Text = _settings.QualityCustomTemplateCompressed;
        TxtWelcomeAudCodec.Text = _settings.AudReencodeCodec;
        TxtWelcomeAudBitrate.Text = _settings.AudReencodeBitrate;
        TxtWelcomeFfmpeg.Text = _settings.FfmpegExePath;
        _suppressSettingsSync = prev;
    }

    private void UpdateWelcomeBannerState()
    {
        if (TxtWelcomeFfmpeg is null || TxtWelcomeFfmpegPlaceholder is null || BtnWelcomeCopyEncoders is null)
            return;

        if (TxtWelcomeExtLosslessHint is not null && TxtWelcomeExtLossless is not null)
        {
            TxtWelcomeExtLosslessHint.Visibility = string.IsNullOrEmpty(TxtWelcomeExtLossless.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (TxtWelcomeExtCompressedHint is not null && TxtWelcomeExtCompressed is not null)
        {
            TxtWelcomeExtCompressedHint.Visibility = string.IsNullOrEmpty(TxtWelcomeExtCompressed.Text)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (_settings is not null)
        {
            string prof = _settings.QualityProfileCompressed;
            string val = string.IsNullOrWhiteSpace(_settings.QualityValueCompressed) ? "20" : _settings.QualityValueCompressed.Trim();

            if (TxtWelcomeQualityVal is not null)
                TxtWelcomeQualityVal.IsEnabled = prof != "NONE";

            if (PanelWelcomeCustomQualityTemplate is not null)
                PanelWelcomeCustomQualityTemplate.Visibility = prof == "CUSTOM" ? Visibility.Visible : Visibility.Collapsed;

            if (TxtWelcomeQualityHint is not null)
            {
                string qualSummary = prof switch
                {
                    "NONE" => "Compressed Quality: NONE (encoder default)",
                    "CRF" => $"Compressed Quality: -crf {val} (20 = Sharp · 24 = Good)",
                    "BITRATE" => $"Compressed Quality: -b:v {val}M (Mbps · 20+ = Sharp)",
                    "NVENC_QP" => $"Compressed Quality: -rc constqp -qp {val} -b:v 0K",
                    "CUSTOM" => $"Compressed Quality: {(_settings.QualityCustomTemplateCompressed ?? "").Replace("{Q}", val).Replace("{BR}", val)}",
                    _ => ""
                };
                string audCodec = string.IsNullOrWhiteSpace(_settings.AudReencodeCodec) ? "aac" : _settings.AudReencodeCodec.Trim();
                string audBr = string.IsNullOrWhiteSpace(_settings.AudReencodeBitrate) ? "320k" : _settings.AudReencodeBitrate.Trim();
                string audSummary = FfmpegScriptBuilder.IsLosslessAudioCodec(audCodec)
                    ? $"Audio Re-Encode: {audCodec}"
                    : $"Audio Re-Encode: {audCodec} @ {audBr}";
                TxtWelcomeQualityHint.Text = $"{qualSummary} · {audSummary} · Leave Ext blank to match input (prores uses mov; utvideo uses avi/mkv)";
            }
        }

        if (BtnSaveWelcome is not null && TxtWelcomeLossless is not null && TxtWelcomeCompressed is not null)
        {
            bool canSave = !string.IsNullOrWhiteSpace(TxtWelcomeLossless.Text) &&
                           !string.IsNullOrWhiteSpace(TxtWelcomeCompressed.Text);
            BtnSaveWelcome.IsEnabled = canSave;
            BtnSaveWelcome.Opacity = canSave ? 1.0 : 0.45;
        }

        bool foundInPath = IsFfmpegInEnvironmentPath();
        string welcomeExeRaw = TxtWelcomeFfmpeg.Text ?? "";
        string welcomeExeTrimmed = welcomeExeRaw.Trim().Trim('"');

        // Background watermark inside the Optional ffmpeg.exe box when empty
        if (string.IsNullOrEmpty(welcomeExeRaw))
        {
            TxtWelcomeFfmpegPlaceholder.Visibility = Visibility.Visible;
            if (foundInPath)
            {
                TxtWelcomeFfmpegPlaceholder.Text = "FFmpeg found in Windows PATH";
                TxtWelcomeFfmpegPlaceholder.Foreground = BrushFromHex("10B981");
            }
            else
            {
                TxtWelcomeFfmpegPlaceholder.Text = "FFmpeg not in PATH — browse for .exe";
                TxtWelcomeFfmpegPlaceholder.Foreground = BrushFromHex("F59E0B");
            }
        }
        else
        {
            TxtWelcomeFfmpegPlaceholder.Visibility = Visibility.Collapsed;
        }

        // Welcome "Copy: ffmpeg -encoders": enabled ONLY if a valid .exe is typed (when non-blank), OR if blank and FFmpeg is in PATH
        bool welcomeEncodersReady = string.IsNullOrWhiteSpace(welcomeExeTrimmed)
            ? foundInPath
            : IsValidFfmpegExeFile(welcomeExeTrimmed);
        BtnWelcomeCopyEncoders.IsEnabled = welcomeEncodersReady;
        BtnWelcomeCopyEncoders.Opacity = welcomeEncodersReady ? 1.0 : 0.45;

        if (BtnSettingsCopyEncoders is not null && _settings is not null)
        {
            string settingsExeTrimmed = (_settings.FfmpegExePath ?? "").Trim().Trim('"');
            bool settingsEncodersReady = string.IsNullOrWhiteSpace(settingsExeTrimmed)
                ? foundInPath
                : IsValidFfmpegExeFile(settingsExeTrimmed);
            BtnSettingsCopyEncoders.IsEnabled = settingsEncodersReady;
            BtnSettingsCopyEncoders.Opacity = settingsEncodersReady ? 1.0 : 0.45;
        }
    }

    private void WelcomeField_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;

        string lossless = TxtWelcomeLossless.Text.Trim();
        string compressed = TxtWelcomeCompressed.Text.Trim();
        string extLossless = TxtWelcomeExtLossless.Text.Trim().TrimStart('.').ToLowerInvariant();
        string extCompressed = TxtWelcomeExtCompressed.Text.Trim().TrimStart('.').ToLowerInvariant();
        string qualVal = TxtWelcomeQualityVal.Text.Trim();
        string qualCustom = TxtWelcomeQualityCustomTemplate.Text;
        string audCodec = TxtWelcomeAudCodec.Text.Trim();
        string audBitrate = TxtWelcomeAudBitrate.Text.Trim();
        string ffExe = TxtWelcomeFfmpeg.Text.Trim().Trim('"');

        // Sync live into _settings AND the Settings window controls without cascading event overwrites!
        _suppressSettingsSync = true;
        if (!string.IsNullOrWhiteSpace(lossless))
        {
            _settings.CodecLossless = lossless;
            TxtSetLossless.Text = lossless;
        }
        if (!string.IsNullOrWhiteSpace(compressed))
        {
            _settings.CodecCompressed = compressed;
            TxtSetCompressed.Text = compressed;
        }
        _settings.OutExtLossless = extLossless;
        _settings.OutExtCompressed = extCompressed;
        _settings.QualityValueCompressed = qualVal;
        _settings.QualityCustomTemplateCompressed = qualCustom;
        _settings.AudReencodeCodec = audCodec;
        _settings.AudReencodeBitrate = audBitrate;
        _settings.FfmpegExePath = ffExe;

        TxtSetExtLossless.Text = extLossless;
        TxtSetExtCompressed.Text = extCompressed;
        TxtQualityVal.Text = qualVal;
        TxtQualityCustomTemplate.Text = qualCustom;
        TxtAudCodec.Text = audCodec;
        TxtAudBitrate.Text = audBitrate;
        if (TxtInjectAudCodec is not null) TxtInjectAudCodec.Text = audCodec;
        if (TxtInjectAudBitrate is not null) TxtInjectAudBitrate.Text = audBitrate;
        TxtSetFfmpegExe.Text = ffExe;
        _suppressSettingsSync = false;

        UpdateQualityHintsUi();
        UpdateWelcomeBannerState();
        UpdateEncodeHeaderAndToggleUi();
        RefreshCommandPreview();
    }

    private void CmbWelcomeQualityProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null || CmbWelcomeQualityProfile.SelectedItem is not ComboBoxItem item)
            return;

        _settings.QualityProfileCompressed = item.Content?.ToString() ?? "BITRATE";

        _suppressSettingsSync = true;
        SelectComboByContent(CmbQualityProfile, _settings.QualityProfileCompressed);
        _suppressSettingsSync = false;

        UpdateQualityHintsUi();
        UpdateWelcomeBannerState();
        RefreshCommandPreview();
    }

    private void BtnBrowseWelcomeFfmpegExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select ffmpeg.exe",
            Filter = "ffmpeg.exe|ffmpeg.exe|Executable Files (*.exe)|*.exe"
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtWelcomeFfmpeg.Text = dlg.FileName;
        }
    }

    private void BtnBrowseFfmpegExe_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Select ffmpeg.exe",
            Filter = "ffmpeg.exe|ffmpeg.exe|Executable Files (*.exe)|*.exe"
        };
        if (dlg.ShowDialog(this) == true)
        {
            TxtSetFfmpegExe.Text = dlg.FileName;
        }
    }

    private void BtnSaveWelcome_Click(object sender, RoutedEventArgs e)
    {
        string lossless = TxtWelcomeLossless.Text.Trim();
        string compressed = TxtWelcomeCompressed.Text.Trim();
        string extLossless = TxtWelcomeExtLossless.Text.Trim().TrimStart('.').ToLowerInvariant();
        string extCompressed = TxtWelcomeExtCompressed.Text.Trim().TrimStart('.').ToLowerInvariant();
        string qualProfile = (CmbWelcomeQualityProfile.SelectedItem as ComboBoxItem)?.Content?.ToString() ?? "BITRATE";
        string qualVal = TxtWelcomeQualityVal.Text.Trim();
        string qualCustom = TxtWelcomeQualityCustomTemplate.Text;
        string audCodec = TxtWelcomeAudCodec.Text.Trim();
        string audBitrate = TxtWelcomeAudBitrate.Text.Trim();
        string ffExe = TxtWelcomeFfmpeg.Text.Trim().Trim('"');

        if (string.IsNullOrWhiteSpace(lossless) || string.IsNullOrWhiteSpace(compressed))
            return;

        // Guard SettingsField_Changed with _suppressSettingsSync so syncing Settings controls never causes stale overwrites
        _suppressSettingsSync = true;
        _settings.CodecLossless = lossless;
        _settings.CodecCompressed = compressed;
        _settings.OutExtLossless = extLossless;
        _settings.OutExtCompressed = extCompressed;
        _settings.QualityProfileCompressed = qualProfile;
        _settings.QualityValueCompressed = qualVal;
        _settings.QualityCustomTemplateCompressed = qualCustom;
        _settings.AudReencodeCodec = audCodec;
        _settings.AudReencodeBitrate = audBitrate;
        _settings.FfmpegExePath = ffExe;

        TxtSetLossless.Text = _settings.CodecLossless;
        TxtSetCompressed.Text = _settings.CodecCompressed;
        TxtSetExtLossless.Text = _settings.OutExtLossless;
        TxtSetExtCompressed.Text = _settings.OutExtCompressed;
        SelectComboByContent(CmbQualityProfile, _settings.QualityProfileCompressed);
        TxtQualityVal.Text = _settings.QualityValueCompressed;
        TxtQualityCustomTemplate.Text = _settings.QualityCustomTemplateCompressed;
        TxtAudCodec.Text = _settings.AudReencodeCodec;
        TxtAudBitrate.Text = _settings.AudReencodeBitrate;
        if (TxtInjectAudCodec is not null) TxtInjectAudCodec.Text = _settings.AudReencodeCodec;
        if (TxtInjectAudBitrate is not null) TxtInjectAudBitrate.Text = _settings.AudReencodeBitrate;
        TxtSetFfmpegExe.Text = _settings.FfmpegExePath;
        _suppressSettingsSync = false;

        UpdateQualityHintsUi();
        UpdateWelcomeBannerState();
        UpdateEncodeHeaderAndToggleUi();
        _settings.Save();
        FirstRunBanner.Visibility = Visibility.Collapsed;
        RefreshCommandPreview();
    }

    private void BtnShowWelcomeAgain_Click(object sender, RoutedEventArgs e)
    {
        SyncWelcomeBannerControlsFromSettings();
        UpdateWelcomeBannerState();
        FirstRunBanner.Visibility = Visibility.Visible;
    }

    private void BtnWelcomeCopyEncoders_Click(object sender, RoutedEventArgs e)
    {
        string typedExe = (TxtWelcomeFfmpeg.Text ?? "").Trim().Trim('"');
        string ff;
        if (!string.IsNullOrWhiteSpace(typedExe))
        {
            if (!IsValidFfmpegExeFile(typedExe)) return;
            ff = $"\"{typedExe}\"";
        }
        else
        {
            if (!IsFfmpegInEnvironmentPath()) return;
            ff = "ffmpeg";
        }

        ProcessLauncher.CopyAndOpenCmd($"{ff} -encoders", _settings.LastOutputDir);
        SetRunStatus("Copied -encoders command & opened CMD — right-click inside Command Prompt and hit Enter.");
    }

    private void BtnCopyEncoders_Click(object sender, RoutedEventArgs e)
    {
        string configuredExe = (_settings.FfmpegExePath ?? "").Trim().Trim('"');
        string ff;
        if (!string.IsNullOrWhiteSpace(configuredExe))
        {
            if (!IsValidFfmpegExeFile(configuredExe)) return;
            ff = $"\"{configuredExe}\"";
        }
        else
        {
            if (!IsFfmpegInEnvironmentPath()) return;
            ff = "ffmpeg";
        }

        ProcessLauncher.CopyAndOpenCmd($"{ff} -encoders", _settings.LastOutputDir);
        SetRunStatus("Copied -encoders command & opened CMD — right-click inside Command Prompt and hit Enter.");
    }

    private void BtnOpenAppData_Click(object sender, RoutedEventArgs e) =>
        ProcessLauncher.OpenAppDataConfigFolder();

    private async void BtnSelectFiles_Click(object sender, RoutedEventArgs e)
    {
        if (_activeModeKey == "Settings") return;
        bool singleOnly = _activeModeKey == "Extract";
        var dlg = new OpenFileDialog
        {
            Title = singleOnly ? "Select a video file" : "Select video files",
            Filter = "Video Files (*.mp4;*.mkv;*.mov;*.avi;*.wmv)|*.mp4;*.mkv;*.mov;*.avi;*.wmv|All Files (*.*)|*.*",
            Multiselect = !singleOnly
        };

        if (dlg.ShowDialog(this) == true)
        {
            IEnumerable<string> chosen = singleOnly ? dlg.FileNames.Take(1) : dlg.FileNames;
            await LoadClipsForActiveModeAsync(chosen);
        }
    }

    private async void Window_Drop(object sender, DragEventArgs e)
    {
        if (_activeModeKey == "Settings") return;
        if (e.Data.GetDataPresent(DataFormats.FileDrop) && e.Data.GetData(DataFormats.FileDrop) is string[] files && files.Length > 0)
        {
            files = ExpandDroppedFolders(files);
            var audioDropped = files.Where(f => AudioOnlyExtensions.Contains(Path.GetExtension(f))).ToList();
            var videoDropped = files.Where(f => !AudioOnlyExtensions.Contains(Path.GetExtension(f))).ToList();

            if (videoDropped.Count > 0)
            {
                IEnumerable<string> toLoad = _activeModeKey == "Extract" ? videoDropped.Take(1) : videoDropped;
                await LoadClipsForActiveModeAsync(toLoad);
            }

            if (audioDropped.Count > 0 && _activeModeKey is "Encode" or "Combine" or "Extract")
            {
                AddAudioFilesToUniversalQueue(_activeModeKey, audioDropped);
            }
        }
    }

    private static readonly HashSet<string> VideoExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".mp4", ".mkv", ".mov", ".avi", ".wmv", ".m4v", ".ts", ".mts", ".m2ts", ".flv", ".webm", ".mpg", ".mpeg"
    };

    /// <summary>A dropped folder adds every video in it and its subfolders, in name order.</summary>
    private static string[] ExpandDroppedFolders(string[] dropped) =>
        dropped.SelectMany<string, string>(p => Directory.Exists(p)
                ? Directory.EnumerateFiles(p, "*", SearchOption.AllDirectories)
                    .Where(f => VideoExtensions.Contains(Path.GetExtension(f)))
                    .OrderBy(f => f, StringComparer.OrdinalIgnoreCase)
                : new[] { p })
            .ToArray();

    private async Task LoadClipsForActiveModeAsync(IEnumerable<string> paths)
    {
        string targetMode = _activeModeKey;
        if (!_clipsByMode.TryGetValue(targetMode, out var targetList)) return;

        bool singleOnly = targetMode == "Extract";
        bool wasNonEmpty = !singleOnly && targetList.Count > 0;

        if (singleOnly)
        {
            targetList.Clear();
        }

        var candidatePaths = (singleOnly ? paths.Take(1) : paths)
            .Where(p => !string.IsNullOrWhiteSpace(p))
            .Where(p => targetMode != "Encode" ||
                        !targetList.Any(existing => string.Equals(existing.FullPath, p, StringComparison.OrdinalIgnoreCase)))
            .Distinct(targetMode == "Encode" ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal)
            .ToList();

        // Probe several files at once so hundreds of clips load in seconds; the list keeps the dropped order
        int done = 0;
        using var gate = new SemaphoreSlim(6);
        var probes = candidatePaths.Select(async p =>
        {
            await gate.WaitAsync();
            try { return await FfprobeService.ProbeClipAsync(p, _settings.FfmpegExePath); }
            finally
            {
                gate.Release();
                int n = Interlocked.Increment(ref done);
                if (candidatePaths.Count > 10) // Runs on the window's thread, so it is safe to update directly
                    SetRunStatus($"Reading clip {n} of {candidatePaths.Count}...", "38BDF8");
            }
        }).ToList();
        targetList.AddRange(await Task.WhenAll(probes));
        if (candidatePaths.Count > 10)
            SetRunStatus($"Added {candidatePaths.Count} clips.", "10B981");

        _selectedClipIndexByMode[targetMode] = targetList.Count > 0
            ? (wasNonEmpty ? targetList.Count - 1 : 0)
            : -1;

        if (_activeModeKey == targetMode)
        {
            RenderActiveModeClipsList();
        }

        if (!wasNonEmpty)
        {
            SyncModeAudioTracksWithClips(targetMode);
        }
        else
        {
            ExtendModeExistingAudioTracksIfNeeded(targetMode);
        }

        if (targetMode == "Extract")
        {
            if (targetList.Count > 0)
            {
                SyncSlidersToExtractClip();
                _ = LoadFrameIndexAsync(targetList[0]);
            }
            if (_activeModeKey == targetMode)
                RenderUniversalAudioQueueRows();
        }
        else if (targetMode is "Encode" or "Combine")
        {
            if (_activeModeKey == targetMode)
                RenderUniversalAudioQueueRows();
        }

        if (_activeModeKey == "Combine")
        {
            ValidateConcatState();
        }

        RefreshCommandPreview();
    }

    private static string FormatDistinctTrackTitle(int zeroBasedIndex, string? rawTitle) =>
        FfprobeService.FormatDistinctTrackTitle(zeroBasedIndex, rawTitle);

    private void SaveExistingTrackSelectionSnapshot(string modeKey, List<InjectAudioTrackItem> tracks)
    {
        var existing = tracks.Where(t => t.IsExistingTrack).ToList();
        if (existing.Count == 0) return;
        _lastClipAudioTrackCountByMode[modeKey] = existing.Count;
        var map = new Dictionary<int, bool>();
        foreach (var t in existing)
        {
            map[t.SourceStreamIndex] = t.IsEnabled;
        }
        _lastEnabledStreamsByMode[modeKey] = map;
    }

    private void ExtendModeExistingAudioTracksIfNeeded(string modeKey)
    {
        if (!_audioTracksByMode.TryGetValue(modeKey, out var trackList) ||
            !_clipsByMode.TryGetValue(modeKey, out var modeClips) ||
            modeClips.Count == 0)
            return;

        int maxTracks = modeClips.Max(c => c.AudioTracks.Count);
        int currentMaxExisting = trackList
            .Where(t => t.IsExistingTrack)
            .Select(t => t.SourceStreamIndex + 1)
            .DefaultIfEmpty(0)
            .Max();

        if (maxTracks <= currentMaxExisting) return;

        int insertAt = trackList.FindLastIndex(t => t.IsExistingTrack);
        insertAt = insertAt < 0 ? 0 : insertAt + 1;

        for (int i = currentMaxExisting; i < maxTracks; i++)
        {
            var tr = modeClips.First(c => i < c.AudioTracks.Count).AudioTracks[i];
            string chLabel = tr.Channels == 1 ? "Mono" : tr.Channels == 2 ? "Stereo" : $"{tr.Channels} ch";
            string distinctTitle = FormatDistinctTrackTitle(i, tr.Title);
            string trackPrefix = string.IsNullOrWhiteSpace(distinctTitle)
                ? $"Track {i + 1:D2}"
                : $"Track {i + 1:D2} — {distinctTitle}";
            trackList.Insert(insertAt++, new InjectAudioTrackItem
            {
                IsExistingTrack = true,
                IsEnabled = true,
                SourceStreamIndex = i,
                OriginalTitle = distinctTitle,
                DisplayLabel = $"{trackPrefix} ({tr.Codec} · {tr.SampleRate} Hz · {chLabel})",
                CustomTitle = distinctTitle,
                VolumePercent = "100"
            });
        }
    }

    private void SyncModeAudioTracksWithClips(string modeKey)
    {
        if (!_audioTracksByMode.TryGetValue(modeKey, out var trackList) ||
            !_clipsByMode.TryGetValue(modeKey, out var modeClips))
            return;

        var preservedImported = trackList.Where(t => !t.IsExistingTrack).ToList();
        trackList.Clear();

        if (modeClips.Count > 0)
        {
            int maxTracks = modeKey == "Extract"
                ? modeClips[0].AudioTracks.Count
                : modeClips.Max(c => c.AudioTracks.Count);

            if (maxTracks == 0)
            {
                _lastClipAudioTrackCountByMode[modeKey] = 0;
                _lastEnabledStreamsByMode[modeKey] = new Dictionary<int, bool>();
            }
            else
            {
                bool sameTrackCount = _lastClipAudioTrackCountByMode.TryGetValue(modeKey, out int prevCount)
                                      && prevCount == maxTracks;
                _lastEnabledStreamsByMode.TryGetValue(modeKey, out var prevEnabledMap);
                var nextEnabledMap = new Dictionary<int, bool>();

                for (int i = 0; i < maxTracks; i++)
                {
                    bool isEnabled = sameTrackCount && prevEnabledMap is not null && prevEnabledMap.TryGetValue(i, out bool savedEnabled)
                        ? savedEnabled
                        : true;
                    nextEnabledMap[i] = isEnabled;

                    var tr = i < modeClips[0].AudioTracks.Count
                        ? modeClips[0].AudioTracks[i]
                        : modeClips.First(c => i < c.AudioTracks.Count).AudioTracks[i];

                    string chLabel = tr.Channels == 1 ? "Mono" : tr.Channels == 2 ? "Stereo" : $"{tr.Channels} ch";
                    string distinctTitle = FormatDistinctTrackTitle(i, tr.Title);
                    string trackPrefix = string.IsNullOrWhiteSpace(distinctTitle)
                        ? $"Track {i + 1:D2}"
                        : $"Track {i + 1:D2} — {distinctTitle}";
                    trackList.Add(new InjectAudioTrackItem
                    {
                        IsExistingTrack = true,
                        IsEnabled = isEnabled,
                        SourceStreamIndex = i,
                        OriginalTitle = distinctTitle,
                        DisplayLabel = $"{trackPrefix} ({tr.Codec} · {tr.SampleRate} Hz · {chLabel})",
                        CustomTitle = distinctTitle,
                        VolumePercent = "100"
                    });
                }

                _lastClipAudioTrackCountByMode[modeKey] = maxTracks;
                _lastEnabledStreamsByMode[modeKey] = nextEnabledMap;
            }
        }

        trackList.AddRange(preservedImported);
    }

    private void RenderShuffleTrackRows(
        string modeKey,
        List<InjectAudioTrackItem> tracks,
        StackPanel container,
        TextBlock emptyHint,
        TextBlock countLabel,
        bool combineTracks,
        Action rerenderCallback)
    {
        container.Children.Clear();
        int activeCount = tracks.Count(t => t.IsEnabled);
        if (combineTracks && activeCount > 0)
        {
            countLabel.Text = $"Mixing {activeCount} track{(activeCount == 1 ? "" : "s")} → 1 combined track";
        }
        else
        {
            countLabel.Text = activeCount == 1
                ? "1 active output track"
                : $"{activeCount} active output tracks";
        }
        emptyHint.Visibility = tracks.Count == 0 ? Visibility.Visible : Visibility.Collapsed;

        bool hasImported = tracks.Any(t => !t.IsExistingTrack);
        string audCodecHint = string.IsNullOrWhiteSpace(_settings?.AudReencodeCodec) ? "aac" : _settings!.AudReencodeCodec.Trim();
        string audBitrateHint = string.IsNullOrWhiteSpace(_settings?.AudReencodeBitrate) ? "320k" : _settings!.AudReencodeBitrate.Trim();

        for (int i = 0; i < tracks.Count; i++)
        {
            int idx = i;
            var item = tracks[i];
            bool isRowActive = item.IsEnabled;
            double rowDimOpacity = isRowActive ? 1.0 : 0.5;

            var rowBorder = new Border
            {
                Background = (Brush)Application.Current.Resources["AvSurfaceBrush"],
                BorderBrush = (Brush)Application.Current.Resources["AvBorderBrush"],
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(4),
                Padding = new Thickness(8, 5, 8, 5),
                Margin = new Thickness(0, 0, 0, 5)
            };

            var dock = new DockPanel { LastChildFill = true };

            if (!item.IsExistingTrack)
            {
                var delBtn = new Button
                {
                    Content = "−",
                    Width = 17,
                    Padding = new Thickness(0, 2, 0, 2),
                    Margin = new Thickness(4, 0, 0, 0),
                    FontWeight = FontWeights.Bold,
                    ToolTip = "Remove imported audio file"
                };
                DockPanel.SetDock(delBtn, Dock.Right);
                delBtn.Click += (_, _) =>
                {
                    tracks.RemoveAt(idx);
                    rerenderCallback();
                    RefreshCommandPreview();
                };
                dock.Children.Add(delBtn);
            }
            else if (hasImported)
            {
                var rightSpacer = new Border
                {
                    Width = 17,
                    Margin = new Thickness(4, 0, 0, 0)
                };
                DockPanel.SetDock(rightSpacer, Dock.Right);
                dock.Children.Add(rightSpacer);
            }

            var downBtn = new Button
            {
                Content = "↓",
                Width = 17,
                Padding = new Thickness(0, 2, 0, 2),
                Margin = new Thickness(2, 0, 0, 0),
                IsEnabled = idx < tracks.Count - 1,
                ToolTip = "Move track down"
            };
            DockPanel.SetDock(downBtn, Dock.Right);
            downBtn.Click += (_, _) =>
            {
                if (idx >= tracks.Count - 1) return;
                (tracks[idx], tracks[idx + 1]) = (tracks[idx + 1], tracks[idx]);
                rerenderCallback();
                RefreshCommandPreview();
            };
            dock.Children.Add(downBtn);

            var upBtn = new Button
            {
                Content = "↑",
                Width = 17,
                Padding = new Thickness(0, 2, 0, 2),
                Margin = new Thickness(6, 0, 0, 0),
                IsEnabled = idx > 0,
                ToolTip = "Move track up"
            };
            DockPanel.SetDock(upBtn, Dock.Right);
            upBtn.Click += (_, _) =>
            {
                if (idx <= 0) return;
                (tracks[idx], tracks[idx - 1]) = (tracks[idx - 1], tracks[idx]);
                rerenderCallback();
                RefreshCommandPreview();
            };
            dock.Children.Add(upBtn);

            // Across all Audio Options windows (Encode, Combine, Clip & Mix), each video-attached track gets compact ↗ (Stream Copy) and ↗↗ (Chosen Codec) extract buttons!
            if (item.IsExistingTrack)
            {
                var extractCodecBtn = new Button
                {
                    Content = "↗↗",
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(4, 0, 0, 0),
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 11.5,
                    ToolTip = $"Extract this video track using chosen audio codec ({audCodecHint} · {audBitrateHint}) and row volume"
                };
                DockPanel.SetDock(extractCodecBtn, Dock.Right);
                extractCodecBtn.Click += async (_, _) => await ExtractSingleVideoAudioTrackAsync(modeKey, item, useSettingsCodec: true);
                dock.Children.Add(extractCodecBtn);

                var extractCopyBtn = new Button
                {
                    Content = "↗",
                    Padding = new Thickness(6, 2, 6, 2),
                    Margin = new Thickness(8, 0, 0, 0),
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 11.5,
                    ToolTip = "Extract this video track as a standalone audio file via fast Stream Copy (-c:a copy)"
                };
                DockPanel.SetDock(extractCopyBtn, Dock.Right);
                extractCopyBtn.Click += async (_, _) => await ExtractSingleVideoAudioTrackAsync(modeKey, item, useSettingsCodec: false);
                dock.Children.Add(extractCopyBtn);
            }

            var titleBox = new TextBox
            {
                Width = 120,
                Text = item.CustomTitle,
                IsEnabled = isRowActive && !combineTracks,
                Opacity = rowDimOpacity,
                Padding = new Thickness(6, 2, 6, 2),
                Margin = new Thickness(6, 0, 0, 0),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = combineTracks
                    ? "Individual track titles are disabled when combining onto one track"
                    : "Optional Track Title metadata (leave blank for none)"
            };
            titleBox.SetResourceReference(Control.BackgroundProperty, "AvFieldBgBrush");
            titleBox.SetResourceReference(Control.ForegroundProperty, "AvFieldTextBrush");
            DockPanel.SetDock(titleBox, Dock.Right);
            titleBox.TextChanged += (_, _) =>
            {
                item.CustomTitle = titleBox.Text;
                RefreshCommandPreview();
            };
            dock.Children.Add(titleBox);

            var titleLbl = new TextBlock
            {
                Text = "Title:",
                FontSize = 11.5,
                Opacity = rowDimOpacity,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 0, 0)
            };
            titleLbl.SetResourceReference(TextBlock.ForegroundProperty, "AvSubBrush");
            DockPanel.SetDock(titleLbl, Dock.Right);
            dock.Children.Add(titleLbl);

            var pctLbl = new TextBlock
            {
                Text = "%",
                FontSize = 11.5,
                Opacity = rowDimOpacity,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0)
            };
            pctLbl.SetResourceReference(TextBlock.ForegroundProperty, "AvSubBrush");
            DockPanel.SetDock(pctLbl, Dock.Right);
            dock.Children.Add(pctLbl);

            var volBox = new TextBox
            {
                Width = 48,
                Text = string.IsNullOrWhiteSpace(item.VolumePercent) ? "100" : item.VolumePercent,
                IsEnabled = isRowActive,
                Opacity = rowDimOpacity,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                Padding = new Thickness(5, 2, 5, 2),
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Output Volume (%) for this track (e.g. 100 = original, 50 = half, 150 = boost)"
            };
            volBox.SetResourceReference(Control.BackgroundProperty, "AvFieldBgBrush");
            volBox.SetResourceReference(Control.ForegroundProperty, "AvFieldTextBrush");
            DockPanel.SetDock(volBox, Dock.Right);
            volBox.TextChanged += (_, _) =>
            {
                item.VolumePercent = volBox.Text;
                RefreshCommandPreview();
            };
            dock.Children.Add(volBox);

            var volLbl = new TextBlock
            {
                Text = "Vol:",
                FontSize = 11.5,
                Opacity = rowDimOpacity,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(8, 0, 4, 0)
            };
            volLbl.SetResourceReference(TextBlock.ForegroundProperty, "AvSubBrush");
            DockPanel.SetDock(volLbl, Dock.Right);
            dock.Children.Add(volLbl);

            var trackChk = new CheckBox
            {
                Content = new TextBlock
                {
                    Text = item.IsExistingTrack ? item.DisplayLabel : $"[Audio] {item.DisplayLabel}",
                    TextTrimming = TextTrimming.CharacterEllipsis,
                    ToolTip = item.IsExistingTrack ? item.DisplayLabel : item.FullPath
                },
                IsChecked = item.IsEnabled,
                Opacity = rowDimOpacity,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = "Uncheck to mute/exclude this track from the output"
            };
            trackChk.SetResourceReference(Control.ForegroundProperty, "AvTextBrush");
            trackChk.Checked += (_, _) =>
            {
                item.IsEnabled = true;
                if (item.IsExistingTrack)
                    SaveExistingTrackSelectionSnapshot(modeKey, tracks);
                rerenderCallback();
                RefreshCommandPreview();
            };
            trackChk.Unchecked += (_, _) =>
            {
                item.IsEnabled = false;
                if (item.IsExistingTrack)
                    SaveExistingTrackSelectionSnapshot(modeKey, tracks);
                rerenderCallback();
                RefreshCommandPreview();
            };
            dock.Children.Add(trackChk);

            rowBorder.Child = dock;
            container.Children.Add(rowBorder);
        }
    }

    private async Task ExtractSingleVideoAudioTrackAsync(string modeKey, InjectAudioTrackItem item, bool useSettingsCodec)
    {
        if (!_clipsByMode.TryGetValue(modeKey, out var modeClips) || modeClips.Count == 0 || !item.IsExistingTrack)
        {
            SetRunStatus("Open a source video first before extracting an audio track.", "F59E0B");
            return;
        }

        int selIdx = _selectedClipIndexByMode.TryGetValue(modeKey, out int savedIdx) ? savedIdx : 0;
        if (selIdx < 0 || selIdx >= modeClips.Count) selIdx = 0;
        var clip = modeClips[selIdx];

        string cmd = FfmpegScriptBuilder.BuildSingleTrackExtractCommand(
            clip,
            item,
            useSettingsCodec,
            _settings,
            out string outFilePath,
            writeHistoryFiles: true);

        if (string.IsNullOrWhiteSpace(cmd))
        {
            SetRunStatus("Selected video has no audio streams to extract.", "F59E0B");
            return;
        }

        _overrideCommandPreview = cmd;
        TxtCommandPreview.Text = cmd;

        if (_isRunningDirect)
        {
            SetRunStatus("Previewed track extract command in box below (wait for current run to finish or click Copy & Open CMD).", "38BDF8");
            return;
        }

        string modeLabel = useSettingsCodec ? "chosen codec" : "stream copy";
        await RunFfmpegCommandDirectCoreAsync(
            cmd,
            Math.Max(0.1, clip.DurationSec),
            $"Completed! Extracted Track {item.SourceStreamIndex + 1:D2} ({modeLabel}) → {Path.GetFileName(outFilePath)}");
    }

    private void RenderUniversalAudioQueueRows()
    {
        if (StackUniversalAudioFiles is null || TxtEmptyUniversalAudioHint is null || TxtUniversalAudioCount is null)
            return;

        string modeKey = _activeModeKey is "Encode" or "Combine" or "Extract" ? _activeModeKey : "Encode";
        if (!_audioTracksByMode.TryGetValue(modeKey, out var tracks))
            return;

        TxtEmptyUniversalAudioHint.Text = modeKey == "Extract"
            ? "Open a video on the left to inspect or extract its audio tracks, or click Add Audio Files above."
            : "Open video clip(s) on the left to inspect their audio tracks, or click Add Audio Files above.";

        var profile = GetActiveModeProfile();
        bool combine = profile?.AudCombineTracks == true;
        RenderShuffleTrackRows(
            modeKey,
            tracks,
            StackUniversalAudioFiles,
            TxtEmptyUniversalAudioHint,
            TxtUniversalAudioCount,
            combine,
            RenderUniversalAudioQueueRows);
    }

    private void AddAudioFilesToUniversalQueue(string modeKey, IEnumerable<string> paths)
    {
        if (!_audioTracksByMode.TryGetValue(modeKey, out var tracks)) return;
        bool addedAny = false;
        foreach (string p in paths)
        {
            if (string.IsNullOrWhiteSpace(p)) continue;
            tracks.Add(new InjectAudioTrackItem
            {
                IsExistingTrack = false,
                IsEnabled = true,
                FullPath = p,
                DisplayLabel = Path.GetFileName(p),
                CustomTitle = Path.GetFileNameWithoutExtension(p),
                VolumePercent = "100"
            });
            addedAny = true;
        }

        if (addedAny && _activeModeKey == modeKey && ChkUseAudio.IsChecked != true)
        {
            ChkUseAudio.IsChecked = true;
        }

        if (_activeModeKey == modeKey)
        {
            RenderUniversalAudioQueueRows();
        }
        RefreshCommandPreview();
    }

    private void BtnAddUniversalAudio_Click(object sender, RoutedEventArgs e)
    {
        if (_activeModeKey is not ("Encode" or "Combine" or "Extract")) return;
        var dlg = new OpenFileDialog
        {
            Title = "Select external audio files to mix / shuffle",
            Filter = "Audio Files (*.wav;*.mp3;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.ac3;*.eac3;*.wma;*.aiff)|*.wav;*.mp3;*.flac;*.m4a;*.aac;*.ogg;*.opus;*.ac3;*.eac3;*.wma;*.aiff|All Files (*.*)|*.*",
            Multiselect = true
        };
        if (dlg.ShowDialog(this) == true)
        {
            AddAudioFilesToUniversalQueue(_activeModeKey, dlg.FileNames);
        }
    }

    private void InjectAudioCodec_TextChanged(object sender, TextChangedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;
        _settings.AudReencodeCodec = TxtInjectAudCodec.Text.Trim();
        _settings.AudReencodeBitrate = TxtInjectAudBitrate.Text.Trim();

        _suppressSettingsSync = true;
        TxtAudCodec.Text = _settings.AudReencodeCodec;
        TxtAudBitrate.Text = _settings.AudReencodeBitrate;
        _suppressSettingsSync = false;

        SyncWelcomeBannerControlsFromSettings();
        UpdateWelcomeBannerState();
        _settings.Save();
        if (_activeModeKey is "Encode" or "Combine" or "Extract")
        {
            RenderUniversalAudioQueueRows();
        }
        RefreshCommandPreview();
    }

    private void UpdateClipCombineUiState()
    {
        if (BorderClipCombineRow is null || _settings is null) return;
        bool multi = _clipTrimRanges.Count > 1;
        BorderClipCombineRow.Visibility = multi ? Visibility.Visible : Visibility.Collapsed;

        double totalSec = _clipTrimRanges.Sum(r => Math.Max(0.0, r.EndSeconds - r.StartSeconds));
        if (TxtCombineClipsDurationSub is not null)
        {
            TxtCombineClipsDurationSub.Text = multi
                ? $"({_clipTrimRanges.Count} clips · {FfmpegScriptBuilder.FormatTimecodeWithOptionalMs(totalSec)} total)"
                : "";
        }
    }

    private void ClipCombineOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;

        _settings.ExtractProfile.ClipCombineIntoOne = ChkCombineClipRanges?.IsChecked == true;
        _settings.Save();
        ApplyClipCutRules();
    }

    private void ClipReencodeVideo_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;

        _settings.ExtractProfile.ClipReencodeVideo = ChkClipReencodeVideo.IsChecked == true;
        _settings.ExtractProfile.ClipReencodeVideoMode = RbClipVideoLossless.IsChecked == true ? "lossless" : "compressed";
        _settings.Save();
        UpdateClipVideoReencodeUiState();
        ApplyClipCutRules();
    }

    private void UpdateClipVideoReencodeUiState()
    {
        bool on = _settings.ExtractProfile.ClipReencodeVideo;
        PanelClipVideoModes.IsEnabled = on;
        PanelClipVideoModes.Opacity = on ? 1.0 : 0.45;
        TxtClipReencodeVideoHint.Text = on
            ? "Exact timing: clips can start and stop on any frame."
            : "To get exact timing, the video must be re-encoded. Otherwise it is copied, and clips start on keyframes.";
    }

    /// <summary>Snaps to keyframes when the video is copied, or brings back the exact times when it is re-encoded.</summary>
    private void ApplyClipCutRules()
    {
        if (FfmpegScriptBuilder.IsClipVideoCopied(_settings.ExtractProfile))
        {
            SnapClipRangesIfCopied();
        }
        else
        {
            foreach (var r in _clipTrimRanges)
            {
                if (r.Unsnapped is not { } exact) continue;
                (r.StartSeconds, r.EndSeconds) = exact;
                r.Unsnapped = null;
            }
        }
        SyncClipTrimControlsFromState();
        RefreshCommandPreview();
    }

    private void UpdateClipAudioReencodeUiState()
    {
        if (ChkClipReencodeAudio is null || BorderClipAudioReencode is null || _settings is null)
            return;

        IReadOnlyList<InjectAudioTrackItem> clipTracks = _audioTracksByMode.TryGetValue("Extract", out var list)
            ? list
            : Array.Empty<InjectAudioTrackItem>();

        var forcedReasons = FfmpegScriptBuilder.GetClipForcedAudioReencodeReasons(
            _settings.ExtractProfile,
            _clipTrimRanges,
            clipTracks);

        bool isForced = forcedReasons.Count > 0;
        bool effectiveChecked = isForced || _settings.ExtractProfile.ClipReencodeAudio;

        _suppressClipReencodeCheckSync = true;
        ChkClipReencodeAudio.IsChecked = effectiveChecked;
        _suppressClipReencodeCheckSync = false;

        ChkClipReencodeAudio.Cursor = isForced ? Cursors.Help : Cursors.Hand;

        if (PanelClipReencodeCodecFields is not null)
        {
            PanelClipReencodeCodecFields.Opacity = effectiveChecked ? 1.0 : 0.65;
        }

        string tip = isForced
            ? $"Re-encode Audio is required ({string.Join("; ", forcedReasons)}). Undo that setting to allow lossless audio stream copy (-c:a copy)."
            : effectiveChecked
                ? "Checked: Audio will be re-encoded using this Codec & Bitrate (synced with Settings). Uncheck to stream-copy audio (-c:a copy)."
                : "Unchecked: Audio is stream-copied losslessly (-c:a copy) for maximum speed. Check to re-encode audio, or it will check automatically when volume, mixing, or audio filters require it.";

        BorderClipAudioReencode.ToolTip = tip;
        ChkClipReencodeAudio.ToolTip = tip;
    }

    private void ClipReencodeAudio_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _suppressClipReencodeCheckSync || _settings is null || ChkClipReencodeAudio is null)
            return;

        IReadOnlyList<InjectAudioTrackItem> clipTracks = _audioTracksByMode.TryGetValue("Extract", out var list)
            ? list
            : Array.Empty<InjectAudioTrackItem>();

        var forcedReasons = FfmpegScriptBuilder.GetClipForcedAudioReencodeReasons(
            _settings.ExtractProfile,
            _clipTrimRanges,
            clipTracks);

        if (forcedReasons.Count > 0)
        {
            if (_settings.ExtractProfile.ClipReencodeAudio)
            {
                _settings.ExtractProfile.ClipReencodeAudio = false;
                _settings.Save();
            }
            UpdateClipAudioReencodeUiState();
            return;
        }

        _settings.ExtractProfile.ClipReencodeAudio = ChkClipReencodeAudio.IsChecked == true;
        _settings.Save();
        UpdateClipAudioReencodeUiState();
        RefreshCommandPreview();
    }

    private (double Fps, string FpsDisplay, double MaxSec, int TotalFrames) GetExtractClipTimingBounds()
    {
        var clip = _clipsByMode["Extract"].FirstOrDefault();
        if (clip is null)
            return (60.0, "60", 817.0, 817 * 60);

        double fps = clip.GetExactFps();
        string fpsLabel = string.IsNullOrWhiteSpace(clip.FrameRateDisplay) ? "60" : clip.FrameRateDisplay;
        double maxSec = Math.Max(1.0 / fps, Math.Max(clip.DurationSec, clip.FrameIndex?.EndTime ?? 0.0));
        int totalFrames = clip.FrameIndex?.FrameCount ?? Math.Max(1, FfmpegScriptBuilder.SecondsToFrameIndex(maxSec, fps));
        return (fps, fpsLabel, maxSec, totalFrames);
    }

    /// <summary>The frame index to snap to, or null when the video is re-encoded or its frames are not known.</summary>
    private VideoFrameIndex? GetSnapIndex() =>
        FfmpegScriptBuilder.IsClipVideoCopied(_settings.ExtractProfile)
            ? _clipsByMode["Extract"].FirstOrDefault()?.FrameIndex
            : null;

    private int SecondsToClipFrame(double seconds)
    {
        var clip = _clipsByMode["Extract"].FirstOrDefault();
        return clip?.FrameIndex?.SecondsToFrame(seconds)
            ?? FfmpegScriptBuilder.SecondsToFrameIndex(seconds, clip?.GetExactFps() ?? 60.0);
    }

    private double ClipFrameToSeconds(int frame)
    {
        var clip = _clipsByMode["Extract"].FirstOrDefault();
        return clip?.FrameIndex?.FrameToSeconds(frame) ?? frame / (clip?.GetExactFps() ?? 60.0);
    }

    private void SnapClipRangesIfCopied()
    {
        if (GetSnapIndex() is not { } index) return;
        foreach (var r in _clipTrimRanges)
        {
            var exact = index.Resolve(r.StartSeconds, r.EndSeconds);
            if (Math.Abs(exact.Start - r.StartSeconds) > 0.0005 || Math.Abs(exact.End - r.EndSeconds) > 0.0005)
                r.Unsnapped ??= (r.StartSeconds, r.EndSeconds);
            r.StartSeconds = exact.Start;
            r.EndSeconds = exact.End;
        }
    }

    private async Task LoadFrameIndexAsync(ProbedClipInfo clip)
    {
        _frameIndexCts?.Cancel();
        var cts = _frameIndexCts = new CancellationTokenSource();
        _frameIndexLoading = true;
        UpdateClipUnitHint();

        var index = await VideoFrameIndex.LoadAsync(clip, _settings.FfmpegExePath, cts.Token);
        if (cts.IsCancellationRequested) return;

        clip.FrameIndex = index;
        _frameIndexLoading = false;
        SnapClipRangesIfCopied();
        SyncClipTrimControlsFromState();
        RefreshCommandPreview();
    }

    private void CancelFrameIndexLoad()
    {
        _frameIndexCts?.Cancel();
        _frameIndexLoading = false;
    }

    private bool IsWaitingForKeyframes() =>
        _activeModeKey == "Extract" && _frameIndexLoading &&
        (FfmpegScriptBuilder.IsClipVideoCopied(_settings.ExtractProfile) ||
         _clipsByMode["Extract"].FirstOrDefault()?.IsMpegTs == true); // TS needs keyframes even to re-encode

    private void UpdateClipUnitHint()
    {
        if (TxtClipUnitHint is null) return;
        var (_, fpsLabel, _, _) = GetExtractClipTimingBounds();
        bool hasClip = _clipsByMode["Extract"].Count > 0;
        bool copied = FfmpegScriptBuilder.IsClipVideoCopied(_settings.ExtractProfile);

        if (!hasClip)
            TxtClipUnitHint.Text = _clipUseFrames ? "Frame number" : "HH:MM:SS.mmm";
        else if (!copied)
            TxtClipUnitHint.Text = $"Frame-exact, re-encoded ({fpsLabel} fps)";
        else if (_frameIndexLoading)
            TxtClipUnitHint.Text = "Reading keyframes...";
        else if (GetSnapIndex() is not { } index)
            TxtClipUnitHint.Text = "Keyframes unreadable: clips may start early";
        else if (index.UsesOpenGops && _clipTrimRanges.Count > 1 && _settings.ExtractProfile.ClipCombineIntoOne)
            TxtClipUnitHint.Text = "Open-GOP video: copied joins may glitch, re-encode instead";
        else if (index.EveryFrameIsKeyframe)
            TxtClipUnitHint.Text = "Every frame is a keyframe: cuts anywhere";
        else
            TxtClipUnitHint.Text = $"Starts on keyframes (about every {index.AverageStartSpacing.ToString("0.#", CultureInfo.InvariantCulture)} s)";

        TxtClipUnitHint.ToolTip = copied
            ? "Video is copied without re-encoding, so each clip must start on a keyframe. Ends may shift by a few frames so no frame is lost."
            : "Video is re-encoded, so any frame can be used.";
    }

    private void SyncClipTrimControlsFromState()
    {
        if (StackClipTrimRows is null) return;

        _suppressTimecodeSync = true;
        if (RbClipUnitSeconds is not null) RbClipUnitSeconds.IsChecked = !_clipUseFrames;
        if (RbClipUnitFrames is not null) RbClipUnitFrames.IsChecked = _clipUseFrames;
        UpdateClipUnitHint();
        _suppressTimecodeSync = false;

        RenderClipTrimRows();
    }

    private void RenderClipTrimRows()
    {
        if (StackClipTrimRows is null) return;
        StackClipTrimRows.Children.Clear();

        if (_clipTrimRanges.Count == 0)
        {
            _clipTrimRanges.Add(new ClipTrimRangeItem { StartSeconds = 0.0, EndSeconds = 817.0, VolumePercent = "100" });
        }

        UpdateClipCombineUiState();

        var (fps, fpsLabel, maxSec, totalFrames) = GetExtractClipTimingBounds();
        var snapIndex = GetSnapIndex();
        bool showIndex = _clipTrimRanges.Count > 1;

        for (int i = 0; i < _clipTrimRanges.Count; i++)
        {
            int rowIdx = i;
            var item = _clipTrimRanges[i];

            var rowGrid = new Grid
            {
                Margin = new Thickness(0, 0, 0, i < _clipTrimRanges.Count - 1 ? 8 : 0)
            };

            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = showIndex ? new GridLength(30) : new GridLength(0) });
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Start:
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(102) }); // Start TextBox
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 46 }); // Start Slider
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // End:
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(102) }); // End TextBox
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star), MinWidth = 46 }); // End Slider
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Per-clip Vol % (to the left of arrows)
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Skinny Up/Down reorder buttons when 2+ clips
            rowGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto }); // Skinny Minus remove button when 2+ clips

            if (showIndex)
            {
                var idxLbl = new TextBlock
                {
                    Text = $"#{rowIdx + 1:D2}",
                    FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                    FontSize = 11,
                    FontWeight = FontWeights.SemiBold,
                    VerticalAlignment = VerticalAlignment.Center
                };
                idxLbl.SetResourceReference(TextBlock.ForegroundProperty, "AvSubBrush");
                Grid.SetColumn(idxLbl, 0);
                rowGrid.Children.Add(idxLbl);
            }

            var startLbl = new TextBlock
            {
                Text = "Start:",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            Grid.SetColumn(startLbl, 1);
            rowGrid.Children.Add(startLbl);

            var startBox = new TextBox
            {
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11.5,
                Padding = new Thickness(4, 3, 4, 3),
                VerticalAlignment = VerticalAlignment.Center
            };
            startBox.SetResourceReference(Control.BackgroundProperty, "AvBgBrush");
            startBox.SetResourceReference(Control.ForegroundProperty, "AvFieldTextBrush");
            Grid.SetColumn(startBox, 2);
            rowGrid.Children.Add(startBox);

            var startSlider = new Slider
            {
                Minimum = 0,
                Maximum = _clipUseFrames ? totalFrames : maxSec,
                IsSnapToTickEnabled = true,
                TickFrequency = 1,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 10, 0)
            };
            Grid.SetColumn(startSlider, 3);
            rowGrid.Children.Add(startSlider);

            var endLbl = new TextBlock
            {
                Text = "End:",
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 5, 0)
            };
            Grid.SetColumn(endLbl, 4);
            rowGrid.Children.Add(endLbl);

            var endBox = new TextBox
            {
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11.5,
                Padding = new Thickness(4, 3, 4, 3),
                VerticalAlignment = VerticalAlignment.Center
            };
            endBox.SetResourceReference(Control.BackgroundProperty, "AvBgBrush");
            endBox.SetResourceReference(Control.ForegroundProperty, "AvFieldTextBrush");
            Grid.SetColumn(endBox, 5);
            rowGrid.Children.Add(endBox);

            var endSlider = new Slider
            {
                Minimum = 0,
                Maximum = _clipUseFrames ? totalFrames : maxSec,
                IsSnapToTickEnabled = true,
                TickFrequency = 1,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(6, 0, 8, 0)
            };
            Grid.SetColumn(endSlider, 6);
            rowGrid.Children.Add(endSlider);

            var volPanel = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, showIndex ? 6 : 0, 0)
            };
            var volLbl = new TextBlock
            {
                Text = "Vol:",
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(0, 0, 4, 0)
            };
            volLbl.SetResourceReference(TextBlock.ForegroundProperty, "AvSubBrush");
            volPanel.Children.Add(volLbl);

            var volBox = new TextBox
            {
                Text = string.IsNullOrWhiteSpace(item.VolumePercent) ? "100" : item.VolumePercent,
                Width = 42,
                FontFamily = new FontFamily("Cascadia Mono, Consolas"),
                FontSize = 11.5,
                Padding = new Thickness(4, 3, 4, 3),
                TextAlignment = TextAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
                ToolTip = $"Clip #{rowIdx + 1} audio volume % (100 = unchanged, 0 = mute, 150 = +50% boost)"
            };
            volBox.SetResourceReference(Control.BackgroundProperty, "AvBgBrush");
            volBox.SetResourceReference(Control.ForegroundProperty, "AvFieldTextBrush");
            volBox.TextChanged += (_, _) =>
            {
                item.VolumePercent = volBox.Text;
                RefreshCommandPreview();
            };
            volPanel.Children.Add(volBox);

            var pctLbl = new TextBlock
            {
                Text = "%",
                FontSize = 11.5,
                VerticalAlignment = VerticalAlignment.Center,
                Margin = new Thickness(3, 0, 0, 0)
            };
            pctLbl.SetResourceReference(TextBlock.ForegroundProperty, "AvSubBrush");
            volPanel.Children.Add(pctLbl);

            Grid.SetColumn(volPanel, 7);
            rowGrid.Children.Add(volPanel);

            if (showIndex)
            {
                var reorderPanel = new StackPanel
                {
                    Orientation = Orientation.Horizontal,
                    VerticalAlignment = VerticalAlignment.Center,
                    Margin = new Thickness(0, 0, 3, 0)
                };

                var upClipBtn = new Button
                {
                    Content = "↑",
                    Width = 17,
                    Height = 26,
                    Padding = new Thickness(0),
                    IsEnabled = rowIdx > 0,
                    Opacity = rowIdx > 0 ? 1.0 : 0.35,
                    ToolTip = $"Move clip #{rowIdx + 1} earlier in playback/export order"
                };
                upClipBtn.Click += (_, _) =>
                {
                    if (rowIdx <= 0) return;
                    (_clipTrimRanges[rowIdx], _clipTrimRanges[rowIdx - 1]) = (_clipTrimRanges[rowIdx - 1], _clipTrimRanges[rowIdx]);
                    RenderClipTrimRows();
                    RefreshCommandPreview();
                };
                reorderPanel.Children.Add(upClipBtn);

                var downClipBtn = new Button
                {
                    Content = "↓",
                    Width = 17,
                    Height = 26,
                    Padding = new Thickness(0),
                    Margin = new Thickness(2, 0, 0, 0),
                    IsEnabled = rowIdx < _clipTrimRanges.Count - 1,
                    Opacity = rowIdx < _clipTrimRanges.Count - 1 ? 1.0 : 0.35,
                    ToolTip = $"Move clip #{rowIdx + 1} later in playback/export order"
                };
                downClipBtn.Click += (_, _) =>
                {
                    if (rowIdx >= _clipTrimRanges.Count - 1) return;
                    (_clipTrimRanges[rowIdx], _clipTrimRanges[rowIdx + 1]) = (_clipTrimRanges[rowIdx + 1], _clipTrimRanges[rowIdx]);
                    RenderClipTrimRows();
                    RefreshCommandPreview();
                };
                reorderPanel.Children.Add(downClipBtn);

                Grid.SetColumn(reorderPanel, 8);
                rowGrid.Children.Add(reorderPanel);

                var minusBtn = new Button
                {
                    Content = "−",
                    Width = 17,
                    Height = 26,
                    Padding = new Thickness(0),
                    FontWeight = FontWeights.Bold,
                    VerticalAlignment = VerticalAlignment.Center,
                    ToolTip = $"Remove clip #{rowIdx + 1}"
                };
                minusBtn.Click += (_, _) =>
                {
                    if (_clipTrimRanges.Count <= 1) return;
                    _clipTrimRanges.Remove(item);
                    SnapClipRangesIfCopied();
                    SyncClipTrimControlsFromState();
                    RefreshCommandPreview();
                };
                Grid.SetColumn(minusBtn, 9);
                rowGrid.Children.Add(minusBtn);
            }

            bool localSuppress = false;
            double minGap = 1.0 / fps;

            void SyncRowVisuals()
            {
                localSuppress = true;
                int sFrame = SecondsToClipFrame(item.StartSeconds);
                int eFrame = SecondsToClipFrame(item.EndSeconds);
                string startTime = FfmpegScriptBuilder.FormatTimecodeWithOptionalMs(item.StartSeconds);
                string endTime = FfmpegScriptBuilder.FormatTimecodeWithOptionalMs(item.EndSeconds);

                if (_clipUseFrames)
                {
                    startSlider.Value = sFrame;
                    endSlider.Value = eFrame;
                    startBox.Text = sFrame.ToString(CultureInfo.InvariantCulture);
                    endBox.Text = eFrame.ToString(CultureInfo.InvariantCulture);
                    startBox.ToolTip = $"{startTime} @ {fpsLabel} fps";
                    endBox.ToolTip = $"{endTime} @ {fpsLabel} fps";
                }
                else
                {
                    startSlider.Value = item.StartSeconds;
                    endSlider.Value = item.EndSeconds;
                    startBox.Text = startTime;
                    endBox.Text = endTime;
                    startBox.ToolTip = $"Frame {sFrame:N0} @ {fpsLabel} fps (supports HH:MM:SS or HH:MM:SS.mmm)";
                    endBox.ToolTip = $"Frame {eFrame:N0} @ {fpsLabel} fps (supports HH:MM:SS or HH:MM:SS.mmm)";
                }
                localSuppress = false;
            }

            // Whole seconds are kept as typed; anything finer lands on a real frame
            double ToFrameGrid(double sec) =>
                !_clipUseFrames && Math.Abs(sec - Math.Round(sec)) < 0.0005 ? sec : ClipFrameToSeconds(SecondsToClipFrame(sec));

            void AfterRowChange()
            {
                SyncRowVisuals();
                UpdateClipCombineUiState();
                RefreshCommandPreview();
            }

            void SetStart(double sec)
            {
                item.Unsnapped = null;
                if (snapIndex is not null)
                {
                    double snapped = snapIndex.SnapStart(sec);
                    item.StartSeconds = snapped < item.EndSeconds - 0.0005 ? snapped : snapIndex.PreviousStart(item.EndSeconds);
                    item.EndSeconds = snapIndex.SnapEnd(item.EndSeconds, item.StartSeconds);
                }
                else
                {
                    item.StartSeconds = Math.Clamp(ToFrameGrid(sec), 0.0, Math.Max(0.0, item.EndSeconds - minGap));
                }
                AfterRowChange();
            }

            void SetEnd(double sec)
            {
                item.Unsnapped = null;
                double earliest = item.StartSeconds + minGap;
                item.EndSeconds = snapIndex is not null
                    ? snapIndex.SnapEnd(sec, item.StartSeconds)
                    : sec >= maxSec - 0.0005
                        ? Math.Max(earliest, maxSec)
                        : Math.Clamp(ToFrameGrid(sec), earliest, Math.Max(earliest, maxSec));
                AfterRowChange();
            }

            double SliderToSeconds(double value) => _clipUseFrames ? ClipFrameToSeconds((int)Math.Round(value)) : value;

            SyncRowVisuals();

            startSlider.ValueChanged += (_, e) =>
            {
                if (_suppressTimecodeSync || localSuppress) return;
                double sec = SliderToSeconds(e.NewValue);
                // A click beside the thumb moves less than one keyframe gap, so step to the neighbouring keyframe instead of snapping back
                if (snapIndex is not null && !startSlider.IsMouseCaptureWithin &&
                    Math.Abs(snapIndex.SnapStart(sec) - item.StartSeconds) < 0.0005)
                {
                    sec = e.NewValue > e.OldValue ? snapIndex.NextStart(item.StartSeconds) : snapIndex.PreviousStart(item.StartSeconds);
                }
                SetStart(sec);
            };

            endSlider.ValueChanged += (_, e) =>
            {
                if (_suppressTimecodeSync || localSuppress) return;
                SetEnd(SliderToSeconds(e.NewValue));
            };

            // The slider's own arrow-key step is a tenth of a tick, which snapping rounds back (or the wrong way),
            // so arrow keys step to the next usable point themselves: a keyframe or clean end when copying, else one frame
            double StepFrame(double sec, bool forward) =>
                ClipFrameToSeconds(Math.Max(0, SecondsToClipFrame(sec) + (forward ? 1 : -1)));

            static bool? ArrowDirection(Key key) => key switch
            {
                Key.Right or Key.Up => true,
                Key.Left or Key.Down => false,
                _ => null
            };

            startSlider.PreviewKeyDown += (_, e) =>
            {
                if (ArrowDirection(e.Key) is not bool forward) return;
                e.Handled = true;
                SetStart(snapIndex is null
                    ? StepFrame(item.StartSeconds, forward)
                    : forward ? snapIndex.NextStart(item.StartSeconds) : snapIndex.PreviousStart(item.StartSeconds));
            };

            endSlider.PreviewKeyDown += (_, e) =>
            {
                if (ArrowDirection(e.Key) is not bool forward) return;
                e.Handled = true;
                SetEnd(snapIndex is null
                    ? StepFrame(item.EndSeconds, forward)
                    : forward ? snapIndex.NextEnd(item.EndSeconds, item.StartSeconds) : snapIndex.PreviousEnd(item.EndSeconds, item.StartSeconds));
            };

            bool TryReadBox(TextBox box, out double sec)
            {
                if (!_clipUseFrames)
                    return FfmpegScriptBuilder.TryParseTimecodeSeconds(box.Text, out sec);
                bool ok = FfmpegScriptBuilder.TryParseFrameIndex(box.Text, out int frame);
                sec = ok ? ClipFrameToSeconds(Math.Min(frame, totalFrames)) : 0.0;
                return ok;
            }

            void CommitRowStart()
            {
                if (startBox.Text != LastShown(true) && TryReadBox(startBox, out double sec)) SetStart(sec);
                else AfterRowChange();
            }

            void CommitRowEnd()
            {
                if (endBox.Text != LastShown(false) && TryReadBox(endBox, out double sec)) SetEnd(sec);
                else AfterRowChange();
            }

            // Leaving a box untouched must not round the stored time to what the box can display
            string LastShown(bool start)
            {
                double sec = start ? item.StartSeconds : item.EndSeconds;
                return _clipUseFrames
                    ? SecondsToClipFrame(sec).ToString(CultureInfo.InvariantCulture)
                    : FfmpegScriptBuilder.FormatTimecodeWithOptionalMs(sec);
            }

            startBox.LostFocus += (_, _) => CommitRowStart();
            endBox.LostFocus += (_, _) => CommitRowEnd();
            startBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    CommitRowStart();
                    e.Handled = true;
                }
            };
            endBox.KeyDown += (_, e) =>
            {
                if (e.Key == Key.Enter)
                {
                    CommitRowEnd();
                    e.Handled = true;
                }
            };

            StackClipTrimRows.Children.Add(rowGrid);
        }
    }

    private void BtnAddClipRange_Click(object sender, RoutedEventArgs e)
    {
        _clipTrimRanges.Add(new ClipTrimRangeItem
        {
            StartSeconds = 0.0,
            EndSeconds = GetExtractClipTimingBounds().MaxSec
        });
        SnapClipRangesIfCopied();
        SyncClipTrimControlsFromState();
        ScrollClipTrimRows?.ScrollToBottom();
        RefreshCommandPreview();
    }

    private void ClipTrimUnit_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _suppressTimecodeSync || RbClipUnitFrames is null) return;
        bool wantFrames = RbClipUnitFrames.IsChecked == true;
        if (wantFrames == _clipUseFrames) return;

        // Only the display changes; the chosen times stay exactly as they are
        _clipUseFrames = wantFrames;
        SyncClipTrimControlsFromState();
        RefreshCommandPreview();
    }

    private void SyncSlidersToExtractClip()
    {
        _clipTrimRanges.Clear();
        _clipTrimRanges.Add(new ClipTrimRangeItem
        {
            StartSeconds = 0.0,
            EndSeconds = GetExtractClipTimingBounds().MaxSec
        });
        SyncClipTrimControlsFromState();
    }

    private void ClipsListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        var clips = GetActiveClips();
        int idx = ClipsListBox.SelectedIndex;
        if (idx >= 0 && idx < clips.Count)
        {
            _selectedClipIndexByMode[_activeModeKey] = idx;
            TxtSelectedClipInfo.Text = clips[idx].FormatFiveLineSummary();
        }
    }

    private void ValidateConcatState()
    {
        if (RbCombineNoReencode is null || RbCombineCompressed is null || InfoMismatchBadge is null) return;
        var combineClips = _clipsByMode["Combine"];
        bool videoOnly = _settings?.CombineProfile.UseAudioOptions == true;
        var (ok, reason) = FfprobeService.CheckConcatCompatibility(combineClips, videoOnly);

        if (!ok && combineClips.Count >= 2)
        {
            _suppressSettingsSync = true;
            if (RbCombineNoReencode.IsChecked == true)
            {
                RbCombineNoReencode.IsChecked = false;
                RbCombineCompressed.IsChecked = true;
            }
            RbCombineNoReencode.IsEnabled = false;
            _suppressSettingsSync = false;
            InfoMismatchBadge.Visibility = Visibility.Visible;
            InfoMismatchBadge.ToolTip = reason;
        }
        else
        {
            bool wasDisabledByMismatch = !RbCombineNoReencode.IsEnabled;
            InfoMismatchBadge.Visibility = Visibility.Collapsed;
            InfoMismatchBadge.ToolTip = null;
            RbCombineNoReencode.IsEnabled = true;

            if (wasDisabledByMismatch &&
                _settings is not null &&
                !_settings.CombineProfile.UseVideoOptions)
            {
                _suppressSettingsSync = true;
                RbCombineNoReencode.IsChecked = true;
                _suppressSettingsSync = false;
            }
        }
    }

    private void UpdateOpenOutputDirButtonState()
    {
        if (BtnOpenOutputDir is null) return;
        bool hasDir = !string.IsNullOrWhiteSpace(TxtOutputDir?.Text);
        BtnOpenOutputDir.IsEnabled = hasDir;
        BtnOpenOutputDir.Opacity = hasDir ? 1.0 : 0.45;
    }

    private void BtnOpenOutputDir_Click(object sender, RoutedEventArgs e)
    {
        string raw = TxtOutputDir?.Text ?? "";
        if (string.IsNullOrWhiteSpace(raw)) return;
        if (!ProcessLauncher.OpenFolderInExplorer(raw))
        {
            SetRunStatus("Output folder was not found on disk yet.", "F59E0B");
        }
    }

    private void BtnBrowseOutput_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Choose Output Directory (Remembered Across Restarts)",
            InitialDirectory = Directory.Exists(_settings.LastOutputDir) ? _settings.LastOutputDir : ""
        };
        if (dlg.ShowDialog(this) == true)
        {
            string picked = dlg.FolderName.EndsWith("\\") ? dlg.FolderName : dlg.FolderName + "\\";
            _settings.LastOutputDir = picked;
            TxtOutputDir.Text = picked;
            UpdateOpenOutputDirButtonState();
            _settings.Save();
            RefreshCommandPreview();
        }
    }

    private void TxtOutputDir_TextChanged(object sender, TextChangedEventArgs e)
    {
        UpdateOpenOutputDirButtonState();
        if (_suppressSettingsSync || _settings is null) return;
        _settings.LastOutputDir = TxtOutputDir.Text.Trim();
        _settings.Save();
        RefreshCommandPreview();
    }

    private void SettingsField_Changed(object sender, TextChangedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;
        _settings.CodecLossless = TxtSetLossless.Text.Trim();
        _settings.CodecCompressed = TxtSetCompressed.Text.Trim();
        _settings.OutExtLossless = TxtSetExtLossless.Text.Trim().TrimStart('.');
        _settings.OutExtCompressed = TxtSetExtCompressed.Text.Trim().TrimStart('.');
        _settings.QualityValueCompressed = TxtQualityVal.Text.Trim();
        _settings.QualityCustomTemplateCompressed = TxtQualityCustomTemplate.Text;
        _settings.AudReencodeCodec = TxtAudCodec.Text.Trim();
        _settings.AudReencodeBitrate = TxtAudBitrate.Text.Trim();
        _settings.FfmpegExePath = TxtSetFfmpegExe.Text.Trim().Trim('"');
        _settings.InputFlags = AppSettings.SanitizeFlags(TxtInputFlags.Text);
        _settings.OutputFlags = AppSettings.SanitizeFlags(TxtOutputFlags.Text);

        // Keep Welcome Banner & Audio Inject codec inputs in sync
        _suppressSettingsSync = true;
        if (TxtInjectAudCodec is not null) TxtInjectAudCodec.Text = _settings.AudReencodeCodec;
        if (TxtInjectAudBitrate is not null) TxtInjectAudBitrate.Text = _settings.AudReencodeBitrate;
        _suppressSettingsSync = false;

        SyncWelcomeBannerControlsFromSettings();
        UpdateQualityHintsUi();
        UpdateWelcomeBannerState();
        UpdateEncodeHeaderAndToggleUi();
        _settings.Save();
        if (_activeModeKey == "Extract")
        {
            RenderUniversalAudioQueueRows();
        }
        RefreshCommandPreview();
    }

    private void CmbQualityProfile_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsSync || CmbQualityProfile.SelectedItem is not ComboBoxItem item) return;
        _settings.QualityProfileCompressed = item.Content?.ToString() ?? "BITRATE";
        SyncWelcomeBannerControlsFromSettings();
        UpdateQualityHintsUi();
        UpdateWelcomeBannerState();
        _settings.Save();
        RefreshCommandPreview();
    }

    private void CmbTheme_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressSettingsSync || CmbTheme.SelectedItem is not ComboBoxItem item) return;
        ApplyTheme(item.Content?.ToString() ?? "Dark");
        _settings.Save();
    }

    private void ModeTab_Checked(object sender, RoutedEventArgs e)
    {
        if (PanelVideoSection is null || PanelSettings is null || PanelBottomCommandArea is null || BorderRightWorkspace is null || _settings is null) return;

        // Remember selected item index in the pane we are leaving
        if (_selectedClipIndexByMode.ContainsKey(_activeModeKey) && ClipsListBox is not null)
        {
            _selectedClipIndexByMode[_activeModeKey] = ClipsListBox.SelectedIndex;
        }

        _activeModeKey = DetermineCheckedModeKey();

        bool isEncode = _activeModeKey == "Encode";
        bool isCombine = _activeModeKey == "Combine";
        bool isExtract = _activeModeKey == "Extract";
        bool isSettings = _activeModeKey == "Settings";

        // Within Settings, nudge "AntVenom's Clip Mixer" upward slightly and display the version below it in subtext color
        if (TxtAppBrandTitle is not null && TxtAppVersionSub is not null)
        {
            TxtAppBrandTitle.Margin = isSettings ? new Thickness(0, -2, 0, 0) : new Thickness(0);
            TxtAppVersionSub.Visibility = isSettings ? Visibility.Visible : Visibility.Collapsed;
        }

        // Collapse left Open Videos column when viewing Settings
        ColLeftClips.Width = isSettings ? new GridLength(0) : new GridLength(380);
        ColLeftSpacer.Width = isSettings ? new GridLength(0) : new GridLength(16);
        BorderLeftClips.Visibility = isSettings ? Visibility.Collapsed : Visibility.Visible;

        // In Settings mode, remove outer right wrapper frame so the 3 visibly drawn Settings boxes stand on their own!
        if (isSettings)
        {
            BorderRightWorkspace.Background = Brushes.Transparent;
            BorderRightWorkspace.BorderThickness = new Thickness(0);
            BorderRightWorkspace.Padding = new Thickness(0, 0, 4, 0);
        }
        else
        {
            BorderRightWorkspace.SetResourceReference(Border.BackgroundProperty, "AvSurfaceBrush");
            BorderRightWorkspace.BorderThickness = new Thickness(1);
            BorderRightWorkspace.Padding = new Thickness(18, 16, 8, 16);
        }

        // Bottom dock: show ONLY "Choose Output Folder" when in Settings
        PanelBottomCommandArea.Visibility = isSettings ? Visibility.Collapsed : Visibility.Visible;
        DockOutputFolderRow.Margin = isSettings ? new Thickness(0) : new Thickness(0, 0, 0, 10);

        TxtReencodeHeading.Visibility = isEncode ? Visibility.Visible : Visibility.Collapsed;
        if (PanelEncodeModeToggle is not null)
        {
            PanelEncodeModeToggle.Visibility = isEncode ? Visibility.Visible : Visibility.Collapsed;
        }
        UpdateEncodeHeaderAndToggleUi(); // Also restores the video controls that Audio Only hides

        PanelCombine.Visibility = isCombine ? Visibility.Visible : Visibility.Collapsed;
        PanelExtract.Visibility = isExtract ? Visibility.Visible : Visibility.Collapsed;
        PanelVideoSection.Visibility = (isEncode || isCombine) ? Visibility.Visible : Visibility.Collapsed;
        PanelAudioSection.Visibility = (isEncode || isCombine || isExtract) ? Visibility.Visible : Visibility.Collapsed;
        PanelRememberFooter.Visibility = !isSettings ? Visibility.Visible : Visibility.Collapsed;
        PanelSettings.Visibility = isSettings ? Visibility.Visible : Visibility.Collapsed;

        LoadActiveProfileIntoUi();
        if (!isSettings)
        {
            RenderActiveModeClipsList();
        }
        if (isCombine)
        {
            ValidateConcatState();
        }

        RefreshCommandPreview();

        // Force clean ScrollViewer viewport re-measure after tab switch so wrapped TextBlocks never trigger a phantom scrollbar
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Loaded, new Action(() =>
        {
            if (RightWorkspaceScroll is null) return;
            RightWorkspaceScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Hidden;
            RightWorkspaceScroll.UpdateLayout();
            RightWorkspaceScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            RightWorkspaceScroll.UpdateLayout();
            RightWorkspaceScroll.ScrollToHome();
        }));
    }

    private void EncodeSubMode_Checked(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;
        bool nextAudioOnly = RbEncodeAudioOnly?.IsChecked == true;
        bool nextLossless = nextAudioOnly ? _settings.EncodeUseLossless : RbEncodeLossless?.IsChecked == true;
        if (_settings.EncodeUseLossless == nextLossless && _settings.EncodeAudioOnly == nextAudioOnly) return;
        _settings.EncodeUseLossless = nextLossless;
        _settings.EncodeAudioOnly = nextAudioOnly;
        _settings.Save();

        // Swap cleanly between CompressedProfile and LosslessProfile without overwriting either profile!
        UpdateEncodeHeaderAndToggleUi();
        LoadActiveProfileIntoUi();
        RefreshCommandPreview();
    }

    private void CombineModeRadio_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;

        if (RbCombineNoReencode?.IsChecked == true && _activeModeKey == "Combine")
        {
            // Fast stream-copy video cannot run Video Options filters, so uncheck Video Options while keeping Audio Options intact
            _suppressSettingsSync = true;
            ChkUseVideo.IsChecked = false;
            _suppressSettingsSync = false;
        }

        UpdateSectionEnabledStates();
        SyncUiToSettingsAndRefresh();
    }

    private void VideoMasterToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;

        if (_activeModeKey == "Combine" && ChkUseVideo.IsChecked == true && RbCombineNoReencode?.IsChecked == true)
        {
            _suppressSettingsSync = true;
            RbCombineNoReencode.IsChecked = false;
            RbCombineCompressed.IsChecked = true;
            _suppressSettingsSync = false;
        }

        UpdateSectionEnabledStates();
        SyncUiToSettingsAndRefresh();
    }

    private void AudioMasterToggle_Changed(object sender, RoutedEventArgs e)
    {
        if (_suppressSettingsSync || _settings is null) return;

        UpdateSectionEnabledStates();
        if (_activeModeKey == "Combine")
        {
            _settings.CombineProfile.UseAudioOptions = ChkUseAudio.IsChecked == true;
            ValidateConcatState();
        }
        SyncUiToSettingsAndRefresh();
    }

    private void AnyOption_Changed(object sender, RoutedEventArgs e)
    {
        UpdateSectionEnabledStates();
        SyncUiToSettingsAndRefresh();
        if (_activeModeKey is "Encode" or "Combine" or "Extract")
        {
            RenderUniversalAudioQueueRows();
        }
    }

    private void AnyOption_TextChanged(object sender, TextChangedEventArgs e) =>
        SyncUiToSettingsAndRefresh();

    private void CmbVidRotate_SelectionChanged(object sender, SelectionChangedEventArgs e) =>
        SyncUiToSettingsAndRefresh();

    private void SyncUiToSettingsAndRefresh()
    {
        if (_suppressSettingsSync || _settings is null || ChkUseVideo is null) return;

        var profile = GetActiveModeProfile();
        if (profile is not null)
        {
            if (_activeModeKey == "Encode" || _activeModeKey == "Combine")
            {
                profile.UseVideoOptions = ChkUseVideo.IsChecked == true;
                profile.VidWidth = TxtVidW.Text;
                profile.VidHeight = TxtVidH.Text;
                profile.VidFps = TxtVidFps.Text;
                profile.VidStretch = ChkStretch.IsChecked == true;
                profile.VidInterpolate = ChkInterp.IsChecked == true;
                if (CmbVidRotate?.SelectedItem is ComboBoxItem rotItem)
                {
                    profile.VidRotate = rotItem.Tag?.ToString() ?? "0";
                }
                profile.VidFlipHorizontal = ChkVidFlipH?.IsChecked == true;
                profile.VidFlipVertical = ChkVidFlipV?.IsChecked == true;
            }

            profile.UseAudioOptions = ChkUseAudio.IsChecked == true;
            profile.RememberSettings = ChkRememberHub.IsChecked == true;
            profile.AudCombineTracks = ChkUniversalCombineTracks.IsChecked == true;
            profile.AudCombinedTrackTitle = TxtUniversalCombinedTitle.Text;
            profile.AudLimitToVideoLength = ChkUniversalLimitToVideo.IsChecked == true;

            profile.AudForceSampleRate = ChkAudForceSr.IsChecked == true;
            profile.AudSampleRate = TxtAudSr.Text;
            profile.AudForceChannels = ChkAudForceCh.IsChecked == true;
            profile.AudChannels = TxtAudCh.Text;
            profile.AudLoudnorm = ChkAudLoudnorm.IsChecked == true;

            _settings.Save();
        }

        RefreshCommandPreview();
    }

    private void BtnClearFiles_Click(object sender, RoutedEventArgs e)
    {
        if (!_clipsByMode.TryGetValue(_activeModeKey, out var clips)) return;
        clips.Clear();
        _selectedClipIndexByMode[_activeModeKey] = -1;
        RenderActiveModeClipsList();

        SyncModeAudioTracksWithClips(_activeModeKey);

        if (_activeModeKey == "Extract")
        {
            CancelFrameIndexLoad();
            _clipTrimRanges.Clear();
            _clipTrimRanges.Add(new ClipTrimRangeItem { StartSeconds = 0.0, EndSeconds = 817.0, VolumePercent = "100" });
            SyncClipTrimControlsFromState();
            RenderUniversalAudioQueueRows();
        }
        else if (_activeModeKey is "Encode" or "Combine")
        {
            RenderUniversalAudioQueueRows();
        }

        // Clearing mismatched Combine clips hides the orange (i) icon and re-enables No Re-encode!
        ValidateConcatState();
        RefreshCommandPreview();
    }

    private void BtnOpenVideo_Click(object sender, RoutedEventArgs e)
    {
        var extractClips = _clipsByMode["Extract"];
        if (extractClips.Count > 0)
            ProcessLauncher.OpenVideoFileInDefaultPlayer(extractClips[0].FullPath);
    }

    private void RefreshCommandPreview()
    {
        if (TxtCommandPreview is null || _settings is null) return;
        UpdateClipAudioReencodeUiState();
        _overrideCommandPreview = null;
        var clips = GetActiveClips();

        if (_activeModeKey == "Extract")
        {
            TxtCommandPreview.Text = clips.Count > 0
                ? FfmpegScriptBuilder.BuildTimecodeCommand(
                    clips[0],
                    _clipTrimRanges,
                    _settings,
                    _audioTracksByMode["Extract"],
                    writeHistoryFiles: false)
                : "";
        }
        else if (_activeModeKey == "Combine")
        {
            TxtCommandPreview.Text = FfmpegScriptBuilder.BuildCombineCommand(
                clips,
                RbCombineNoReencode?.IsChecked == true,
                RbCombineLossless?.IsChecked == true,
                _settings,
                _audioTracksByMode["Combine"],
                writeHistoryFiles: false);
        }
        else if (_activeModeKey == "Encode")
        {
            TxtCommandPreview.Text = (_settings.EncodeAudioOnly
                ? FfmpegScriptBuilder.BuildAudioOnlyCommand(clips, _settings, _audioTracksByMode["Encode"], writeHistoryFiles: false)
                : FfmpegScriptBuilder.BuildReencodeCommand(
                clips,
                !_settings.EncodeUseLossless,
                _settings,
                _audioTracksByMode["Encode"],
                writeHistoryFiles: false));
        }
        else
        {
            TxtCommandPreview.Text = "";
        }
    }

    private string BuildFinalCommandForExecution()
    {
        if (!string.IsNullOrWhiteSpace(_overrideCommandPreview))
            return _overrideCommandPreview;

        var clips = GetActiveClips();
        if (_activeModeKey == "Extract")
        {
            return clips.Count > 0
                ? FfmpegScriptBuilder.BuildTimecodeCommand(
                    clips[0],
                    _clipTrimRanges,
                    _settings,
                    _audioTracksByMode["Extract"],
                    writeHistoryFiles: true)
                : "";
        }
        if (_activeModeKey == "Combine")
            return FfmpegScriptBuilder.BuildCombineCommand(
                clips,
                RbCombineNoReencode?.IsChecked == true,
                RbCombineLossless?.IsChecked == true,
                _settings,
                _audioTracksByMode["Combine"],
                writeHistoryFiles: true);
        if (_activeModeKey == "Encode")
            return _settings.EncodeAudioOnly
                ? FfmpegScriptBuilder.BuildAudioOnlyCommand(clips, _settings, _audioTracksByMode["Encode"], writeHistoryFiles: true)
                : FfmpegScriptBuilder.BuildReencodeCommand(
                clips,
                !_settings.EncodeUseLossless,
                _settings,
                _audioTracksByMode["Encode"],
                writeHistoryFiles: true);
        return TxtCommandPreview.Text;
    }

    private double EstimateExpectedDurationSec()
    {
        var clips = GetActiveClips();
        if (clips.Count == 0) return 0;
        if (_activeModeKey == "Extract")
        {
            if (_clipTrimRanges.Count == 1)
                return Math.Max(0.1, _clipTrimRanges[0].EndSeconds - _clipTrimRanges[0].StartSeconds);
            if (_clipTrimRanges.Count > 1 && _settings.ExtractProfile.ClipCombineIntoOne)
                return Math.Max(0.1, _clipTrimRanges.Sum(r => Math.Max(0.001, r.EndSeconds - r.StartSeconds)));
            return 0;
        }
        return clips.Sum(c => Math.Max(0, c.DurationSec));
    }

    private void SetRunStatus(string message, string? hexColor = null)
    {
        TxtRunStatus.Text = message;
        TxtRunStatus.ToolTip = string.IsNullOrEmpty(message) ? null : message;
        if (hexColor is not null)
            TxtRunStatus.Foreground = BrushFromHex(hexColor);
        else
            TxtRunStatus.SetResourceReference(TextBlock.ForegroundProperty, "AvSubBrush");
    }

    private void BtnCopyOpenCmd_Click(object sender, RoutedEventArgs e)
    {
        if (IsWaitingForKeyframes())
        {
            SetRunStatus("Still reading keyframes. Try again in a moment.", "F59E0B");
            return;
        }

        string cmd = BuildFinalCommandForExecution();
        if (string.IsNullOrWhiteSpace(cmd) || cmd.StartsWith("[", StringComparison.Ordinal))
        {
            SetRunStatus(cmd.StartsWith("[") ? cmd.Trim('[', ']') : "Select video clip(s) first.", "F59E0B");
            return;
        }

        ProcessLauncher.CopyAndOpenCmd(cmd, _settings.LastOutputDir);
        SetRunStatus("Copied script & opened CMD — right-click inside Command Prompt and hit Enter.");
    }

    private async void BtnRunDirect_Click(object sender, RoutedEventArgs e)
    {
        // Allow stopping an active run cleanly
        if (_isRunningDirect)
        {
            _directRunCts?.Cancel();
            return;
        }

        if (IsWaitingForKeyframes())
        {
            SetRunStatus("Still reading keyframes. Try again in a moment.", "F59E0B");
            return;
        }

        string cmd = BuildFinalCommandForExecution();
        if (string.IsNullOrWhiteSpace(cmd) || cmd.StartsWith("[", StringComparison.Ordinal))
        {
            SetRunStatus(cmd.StartsWith("[") ? cmd.Trim('[', ']') : "Select video clip(s) first.", "F59E0B");
            return;
        }

        string? stitchTemp = _activeModeKey == "Extract" ? FfmpegScriptBuilder.LastStitchTempDir : null;
        await RunFfmpegCommandDirectCoreAsync(
            cmd,
            EstimateExpectedDurationSec(),
            "Completed! Output file(s) finished writing to Output Folder.");
        await FfmpegScriptBuilder.CleanUpStitchTempAsync(stitchTemp); // Only has work to do after a cancelled run

        if (_closeWhenRunStops)
            Close();
    }

    private async Task RunFfmpegCommandDirectCoreAsync(string cmd, double totalExpectedSec, string successMessage)
    {
        string lastOutputDetail = "";
        int skippedExisting = 0;
        string jobLabel = "";

        _isRunningDirect = true;
        BtnRunDirect.Content = "Stop Running";
        SetRunStatus("Starting FFmpeg...", "38BDF8");

        _directRunCts?.Cancel();
        _directRunCts = new CancellationTokenSource();

        int exitCode = await ProcessLauncher.RunCommandDirectlyAsync(
            cmd,
            _settings.LastOutputDir,
            line =>
            {
                Dispatcher.Invoke(() =>
                {
                    var jm = FfmpegJobRegex.Match(line);
                    if (jm.Success)
                    {
                        jobLabel = $"Job {jm.Groups[1].Value} of {jm.Groups[2].Value}";
                        SetRunStatus($"Running FFmpeg — {jobLabel}", "38BDF8");
                        return;
                    }
                    var tm = FfmpegTimeRegex.Match(line);
                    if (tm.Success &&
                        int.TryParse(tm.Groups[1].Value, out int h) &&
                        int.TryParse(tm.Groups[2].Value, out int m) &&
                        double.TryParse(tm.Groups[3].Value, CultureInfo.InvariantCulture, out double s))
                    {
                        double curSec = h * 3600 + m * 60 + s;
                        string timeLabel = $"{h:D2}:{m:D2}:{(int)Math.Floor(s):D2}";
                        var sm = FfmpegSpeedRegex.Match(line);
                        string speedPart = sm.Success ? $" · {sm.Groups[1].Value} speed" : "";

                        if (jobLabel.Length > 0)
                        {
                            // A batch restarts the clock for every job, so a percentage would be meaningless
                            SetRunStatus($"Running FFmpeg — {jobLabel} (time {timeLabel}{speedPart})", "38BDF8");
                        }
                        else if (totalExpectedSec > 0.5)
                        {
                            int pct = Math.Clamp((int)Math.Round((curSec / totalExpectedSec) * 100.0), 0, 99);
                            SetRunStatus($"Running FFmpeg — {pct}% (time {timeLabel}{speedPart})", "38BDF8");
                        }
                        else
                        {
                            SetRunStatus($"Running FFmpeg — time {timeLabel}{speedPart}", "38BDF8");
                        }
                    }
                    else
                    {
                        lastOutputDetail = line;
                        if (line.Contains("already exists. Exiting", StringComparison.OrdinalIgnoreCase)) skippedExisting++;
                    }
                });
            },
            _directRunCts.Token);

        _isRunningDirect = false;
        BtnRunDirect.Content = "Run Prompt On-Screen";

        if (exitCode == 0 && skippedExisting > 0)
        {
            // FFmpeg reports success when -n makes it skip a file
            SetRunStatus($"{skippedExisting} file(s) skipped because the output already exists.", "F59E0B");
        }
        else if (exitCode == 0)
        {
            SetRunStatus(successMessage, "10B981");
        }
        else if (exitCode == -1)
        {
            SetRunStatus("Operation cancelled.", "F59E0B");
        }
        else
        {
            string errDetail = string.IsNullOrWhiteSpace(lastOutputDetail)
                ? $"FFmpeg exited with code {exitCode}."
                : $"FFmpeg error (code {exitCode}): {lastOutputDetail}";
            SetRunStatus(errDetail, "F87171");
        }
    }
}
