using System.Diagnostics;
using System.Globalization;
using System.Text;

namespace AntVenomClipMixer.Services;

/// <summary>
/// The cut FFmpeg will really make for a stream-copied range. Times are seconds from the start of the file.
/// FrameCount is null when the cut runs to the end of the video or no frame index was available.
/// </summary>
public readonly record struct CopyCut(double Start, double End, int? FrameCount, bool IsExact, bool IsOpenGop)
{
    public double Duration => Math.Max(0.001, End - Start);
}

/// <summary>
/// Every video packet of one file, in stored (decode) order. Tells us where a stream copy can start (keyframes)
/// and where it can stop without losing or misplacing reordered B-frames.
/// </summary>
public sealed class VideoFrameIndex
{
    private const double Tolerance = 0.0005;

    private readonly double[] _pts;          // decode order, seconds from the start of the file
    private readonly double[] _displayPts;   // the same times in display order
    private readonly int[] _startPackets;    // packets a copy may start on
    private readonly double[] _startTimes;
    private readonly bool[] _startIsOpenGop;
    private readonly int[] _endPackets;      // a copy may stop just before this packet
    private readonly double[] _endTimes;

    public double EndTime { get; }
    public int FrameCount => _pts.Length;
    public int StartPointCount => _startTimes.Length;
    public bool EveryFrameIsKeyframe => _startTimes.Length == _pts.Length;

    /// <summary>Only open-GOP keyframes to start on: single clips are fine, but joined copies can glitch at the seam.</summary>
    public bool UsesOpenGops => _startIsOpenGop.Any(o => o);
    public double AverageStartSpacing => _startTimes.Length > 0 ? EndTime / _startTimes.Length : 0;

    public VideoFrameIndex(IReadOnlyList<double> decodeOrderPts, IReadOnlyList<bool> isKeyframe)
    {
        int n = decodeOrderPts.Count;
        if (n == 0 || isKeyframe.Count != n)
            throw new ArgumentException("A frame index needs at least one frame.");

        _pts = decodeOrderPts.ToArray();
        _displayPts = decodeOrderPts.ToArray();
        Array.Sort(_displayPts);
        double typicalFrame = n > 1 ? (_displayPts[n - 1] - _displayPts[0]) / (n - 1) : 1.0 / 60.0;
        EndTime = _displayPts[n - 1] + typicalFrame;

        // Stopping before packet i is clean when everything stored earlier is also displayed earlier.
        var earliestFrom = new double[n + 1];
        earliestFrom[n] = EndTime;
        for (int i = n - 1; i >= 0; i--)
            earliestFrom[i] = Math.Min(earliestFrom[i + 1], _pts[i]);

        var starts = new List<int>();
        var open = new List<bool>();
        var ends = new List<int>();
        double latestSoFar = double.NegativeInfinity;
        for (int i = 0; i < n; i++)
        {
            if (i > 0 && latestSoFar < earliestFrom[i])
                ends.Add(i);
            if (isKeyframe[i])
            {
                starts.Add(i);
                open.Add(earliestFrom[i] < _pts[i] - Tolerance);
            }
            latestSoFar = Math.Max(latestSoFar, _pts[i]);
        }

        // Frames before an open-GOP keyframe reference the previous group, so prefer closed ones when the file has them.
        if (open.Count(o => !o) > 1)
        {
            starts = starts.Where((_, i) => !open[i]).ToList();
            open = Enumerable.Repeat(false, starts.Count).ToList();
        }
        if (starts.Count == 0)
        {
            starts.Add(0);
            open.Add(false);
        }
        ends.Add(n);

        _startPackets = starts.ToArray();
        _startTimes = starts.Select(i => _pts[i]).ToArray();
        _startIsOpenGop = open.ToArray();
        _endPackets = ends.ToArray();
        _endTimes = ends.Select(i => earliestFrom[i]).ToArray();
    }

    public double SnapStart(double seconds) => _startTimes[Nearest(_startTimes, seconds)];

    public double PreviousStart(double seconds)
    {
        int i = Array.FindLastIndex(_startTimes, t => t < seconds - Tolerance);
        return _startTimes[Math.Max(0, i)];
    }

    public double NextStart(double seconds)
    {
        int i = Array.FindIndex(_startTimes, t => t > seconds + Tolerance);
        return _startTimes[i < 0 ? _startTimes.Length - 1 : i];
    }

    /// <summary>Nearest clean stopping time that is after the given start.</summary>
    public double SnapEnd(double seconds, double start) => _endTimes[NearestEnd(seconds, start)];

    public double PreviousEnd(double seconds, double start)
    {
        int i = Array.FindLastIndex(_endTimes, t => t < seconds - Tolerance);
        return i >= 0 && _endTimes[i] > start + Tolerance ? _endTimes[i] : SnapEnd(start, start);
    }

    public double NextEnd(double seconds, double start)
    {
        int i = Array.FindIndex(_endTimes, t => t > seconds + Tolerance);
        return i < 0 ? _endTimes[^1] : SnapEnd(_endTimes[i], start);
    }

    public CopyCut Resolve(double start, double end)
    {
        int s = Nearest(_startTimes, start);
        int startPacket = _startPackets[s];
        int e = NearestEnd(end, _startTimes[s]);
        int endPacket = _endPackets[e];

        // FFmpeg counts an open-GOP start's leading frames toward the limit even though they are then dropped
        int? count = endPacket < _pts.Length ? endPacket - startPacket : null;
        return new CopyCut(_startTimes[s], _endTimes[e], count, true, _startIsOpenGop[s]);
    }

    public double FrameToSeconds(int frame) =>
        frame >= _displayPts.Length ? EndTime : _displayPts[Math.Max(0, frame)];

    public int SecondsToFrame(double seconds)
    {
        int i = Nearest(_displayPts, seconds);
        return i == _displayPts.Length - 1 && Math.Abs(EndTime - seconds) < Math.Abs(_displayPts[i] - seconds)
            ? _displayPts.Length
            : i;
    }

    private int NearestEnd(double seconds, double start)
    {
        int e = Nearest(_endTimes, seconds);
        while (e < _endTimes.Length - 1 && _endTimes[e] <= start + Tolerance) e++;
        return e;
    }

    private static int Nearest(double[] sorted, double value)
    {
        int i = Array.BinarySearch(sorted, value);
        if (i >= 0) return i;
        i = ~i;
        if (i == 0) return 0;
        if (i == sorted.Length) return sorted.Length - 1;
        return value - sorted[i - 1] <= sorted[i] - value ? i - 1 : i;
    }

    /// <summary>Reads the MP4/MOV sample tables when possible (near instant), otherwise scans packets with ffprobe.</summary>
    public static async Task<VideoFrameIndex?> LoadAsync(ProbedClipInfo clip, string ffmpegExePath, CancellationToken ct)
    {
        try
        {
            if (clip.IsMp4Family)
            {
                var fromTables = await Task.Run(() => Mp4TrackTitleReader.TryReadVideoIndex(clip.FullPath, clip.FormatStartSec), ct);
                if (fromTables is not null) return fromTables;
            }
            return await ScanWithFfprobeAsync(clip, ffmpegExePath, ct);
        }
        catch (Exception)
        {
            return null; // Cancelled or unreadable: the caller falls back to unsnapped cuts
        }
    }

    private static async Task<VideoFrameIndex?> ScanWithFfprobeAsync(ProbedClipInfo clip, string ffmpegExePath, CancellationToken ct)
    {
        var psi = new ProcessStartInfo
        {
            FileName = FfprobeService.ResolveFfprobeExe(ffmpegExePath),
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = Encoding.UTF8,
            UseShellExecute = false,
            CreateNoWindow = true
        };
        foreach (string a in new[] { "-v", "error", "-select_streams", "v:0", "-show_entries", "packet=pts_time,dts_time,flags", "-of", "csv=p=0", clip.FullPath })
            psi.ArgumentList.Add(a);

        using var proc = Process.Start(psi)!;
        using var killer = ct.Register(() => { try { proc.Kill(true); } catch { } });
        Task<string> err = proc.StandardError.ReadToEndAsync();

        var pts = new List<double>();
        var keys = new List<bool>();
        while (await proc.StandardOutput.ReadLineAsync(ct) is { } line)
        {
            string[] f = line.Split(',');
            if (f.Length < 3) continue;
            if (!TryTime(f[0], out double t) && !TryTime(f[1], out t)) continue;
            pts.Add(t - clip.FormatStartSec);
            keys.Add(f[2].Contains('K'));
        }
        await proc.WaitForExitAsync(ct);
        await err;
        return pts.Count > 0 ? new VideoFrameIndex(pts, keys) : null;
    }

    private static bool TryTime(string raw, out double value) =>
        double.TryParse(raw, NumberStyles.Float, CultureInfo.InvariantCulture, out value) && double.IsFinite(value);
}
