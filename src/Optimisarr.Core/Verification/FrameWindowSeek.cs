using System.Globalization;
using Optimisarr.Core.Library;

namespace Optimisarr.Core.Verification;

/// <summary>
/// A video stream's packet presentation times, sorted, as the whole numbers the container stores.
/// They are never converted to decimal seconds, because rounding could make different times match.
/// </summary>
public sealed record FramePresentationTimes(long TimeBaseNumerator, long TimeBaseDenominator, IReadOnlyList<long> Ticks)
{
    internal static IReadOnlyList<string> Arguments(string path) =>
    [
        "-v", "error", "-select_streams", TimestampIntegrityCheck.MovingPictureStreamSpecifier,
        "-show_entries", "packet=pts:stream=time_base", "-of", "csv", path
    ];

    /// <summary>Null when the time base or any packet's time is missing, since then nothing can be proved.</summary>
    internal static async Task<FramePresentationTimes?> ParseAsync(TextReader reader, CancellationToken cancellationToken)
    {
        var ticks = new List<long>();
        string? timeBase = null;
        var complete = true;
        // Read to the end even after a gap, so ffprobe never blocks on a full pipe.
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            var fields = line.Split(',', StringSplitOptions.TrimEntries);
            if (fields[0] == "packet")
            {
                if (fields.Length > 1 && long.TryParse(fields[1], NumberStyles.AllowLeadingSign, CultureInfo.InvariantCulture, out var pts))
                    ticks.Add(pts);
                else
                    complete = false;
            }
            else if (fields[0] == "stream" && fields.Length > 1)
            {
                timeBase = fields[1];
            }
        }

        if (!complete || ticks.Count == 0 || timeBase?.Split('/') is not [var top, var bottom]
            || !long.TryParse(top, NumberStyles.None, CultureInfo.InvariantCulture, out var numerator)
            || !long.TryParse(bottom, NumberStyles.None, CultureInfo.InvariantCulture, out var denominator)
            || numerator <= 0 || denominator <= 0)
        {
            return null;
        }

        ticks.Sort();
        return new(numerator, denominator, ticks);
    }
}

/// <summary>
/// Proof that a frame number means the same instant in the source and the candidate, so a sampled
/// VMAF window can be reached by seeking instead of decoding both files from the beginning.
///
/// <para>Seeking by time alone once paired neighbouring pictures (#406). Here the time only finds
/// the window: both files hold the same number of decoded pictures at identical times, so the
/// pictures compared are the frame numbers a sequential decode would select.</para>
/// </summary>
public sealed class FrameWindowSeek
{
    private readonly FramePresentationTimes _times;
    private readonly double _sourceContainerStart;
    private readonly double _candidateContainerStart;

    private FrameWindowSeek(FramePresentationTimes times, double sourceContainerStart, double candidateContainerStart) =>
        (_times, _sourceContainerStart, _candidateContainerStart) = (times, sourceContainerStart, candidateContainerStart);

    /// <summary>
    /// Why these files must be decoded from the beginning, judged from what is already known about
    /// them; null when their frame times are worth reading.
    /// </summary>
    /// <param name="referenceUsesNeighbouringFrames">
    /// The reference is deinterlaced or noise-reduced to match the encode. Those filters read earlier
    /// pictures, which a seek leaves out, so the window's first pictures would come out different.
    /// </param>
    public static string? Objection(MediaProbeResult source, MediaProbeResult candidate, bool referenceUsesNeighbouringFrames)
    {
        MediaProbeResult[] files = [source, candidate];
        if (files.Any(file => file.Container?.Contains("matroska", StringComparison.OrdinalIgnoreCase) != true))
            return "both files must be MKV";
        if (files.Any(file => file.IsVariableFrameRate != false))
            return "both files must have a known constant frame rate";
        if (files.Any(file => file.VideoCodec is null || file.VideoCodec.Equals("vc1", StringComparison.OrdinalIgnoreCase)))
            return "VC-1 or unidentified video cannot be sought reliably";
        if (files.Any(file => file.IsHdr || file.IsDolbyVision))
            return "HDR video is not sought";
        if (referenceUsesNeighbouringFrames)
            return "deinterlacing and noise reduction need the frames before the window";
        if (files.Any(file => file.ContainerStartSeconds is null))
            return "a file does not report where its container starts";
        return null;
    }

    /// <summary>Null unless both files hold exactly the decoded number of pictures, at identical and distinct times.</summary>
    public static FrameWindowSeek? Prove(
        FramePresentationTimes? source,
        FramePresentationTimes? candidate,
        int decodedFrames,
        double sourceContainerStart,
        double candidateContainerStart)
    {
        if (source is null || candidate is null
            || !double.IsFinite(sourceContainerStart) || !double.IsFinite(candidateContainerStart)
            || (source.TimeBaseNumerator, source.TimeBaseDenominator) != (candidate.TimeBaseNumerator, candidate.TimeBaseDenominator)
            // A packet need not be a picture. Only equal totals make packet time N the time of picture N.
            || source.Ticks.Count != decodedFrames
            || !source.Ticks.SequenceEqual(candidate.Ticks))
        {
            return null;
        }

        for (var index = 1; index < source.Ticks.Count; index++)
        {
            if (source.Ticks[index] <= source.Ticks[index - 1]) return null;
        }

        return new(source, sourceContainerStart, candidateContainerStart);
    }

    /// <summary>
    /// The input seek that makes this frame the first one decoded from each file, or null when the
    /// window begins too close to the start of either file to need one.
    /// </summary>
    internal (double Source, double Candidate)? InputSeeksTo(long frame)
    {
        if (frame <= 0 || frame >= _times.Ticks.Count) return null;

        // Halfway between this picture and the one before it, so FFmpeg's own rounding of the seek
        // cannot reach either picture.
        var middle = (_times.Ticks[(int)frame - 1] + _times.Ticks[(int)frame]) / 2.0
            * _times.TimeBaseNumerator / _times.TimeBaseDenominator;
        // FFmpeg adds each container's own start to -ss. Audio that begins before the picture moves
        // that start in one file and not the other, which would seek them to different frames.
        var source = middle - _sourceContainerStart;
        var candidate = middle - _candidateContainerStart;
        return source > 0 && candidate > 0 ? (source, candidate) : null;
    }
}
