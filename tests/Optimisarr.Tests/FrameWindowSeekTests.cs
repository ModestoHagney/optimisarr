using Optimisarr.Api.Queue;
using Optimisarr.Core.Domain;
using Optimisarr.Core.Library;
using Optimisarr.Core.Queue;
using Optimisarr.Core.Verification;

namespace Optimisarr.Tests;

public sealed class FrameWindowSeekTests : IDisposable
{
    private const int Frames = 7_500;
    private readonly string _root = Path.Combine(Path.GetTempPath(), "optimisarr-window-seek-" + Guid.NewGuid().ToString("N"));

    public FrameWindowSeekTests() => Directory.CreateDirectory(_root);

    public void Dispose() => Directory.Delete(_root, recursive: true);

    private static string ProbeJson(string format = "matroska,webm", string codec = "h264", string average = "25/1",
        string transfer = "bt709") =>
        $$$"""
        {"streams":[{"index":0,"codec_type":"video","codec_name":"{{{codec}}}","width":1920,"height":1080,"pix_fmt":"yuv420p",
        "color_transfer":"{{{transfer}}}","r_frame_rate":"25/1","avg_frame_rate":"{{{average}}}","start_time":"0.042000","duration":"300.0"}],
        "format":{"format_name":"{{{format}}}","duration":"300.0","start_time":"0.000000"} }
        """;

    private static MediaProbeResult Probe(string format = "matroska,webm", string codec = "h264", string average = "25/1",
        string transfer = "bt709") =>
        MediaProbeService.Parse(ProbeJson(format, codec, average, transfer));

    // 25 fps in Matroska's millisecond time base, with the first picture at 42 ms.
    private static FramePresentationTimes Times(int count = Frames, long denominator = 1000) =>
        new(1, denominator, [.. Enumerable.Range(0, count).Select(frame => 42L + frame * 40)]);

    private static QualityMeasurementContext Late(FrameWindowSeek? seek) => new(1920, 1080, false, false,
        ReferenceStartSeconds: 250, ReferenceDurationSeconds: 300, DistortedStartSeconds: 250, MeasureDurationSeconds: 40,
        ReferenceFrameRate: 25, PairFramesByNumber: true, ReferenceFrameCount: Frames,
        ModelVersion: QualityScoreCommandBuilder.LegacyHdModelVersion, WindowSeek: seek);

    private static QualityScoreCommand Build(QualityMeasurementContext context) =>
        QualityScoreCommandBuilder.Build("candidate.mkv", "source.mkv", "scores.json", context, 4);

    private static string[] Seeks(IReadOnlyList<string> arguments) =>
        [.. arguments.Select((value, index) => (value, index)).Where(item => item.value == "-ss").Select(item => arguments[item.index + 1])];

    [Fact]
    public void Constant_rate_sdr_mkv_pairs_are_worth_proving() =>
        Assert.Null(FrameWindowSeek.Objection(Probe(), Probe(codec: "av1"), false));

    [Fact]
    public void Anything_uncertain_about_either_file_keeps_the_sequential_decode()
    {
        MediaProbeResult[] uncertain =
        [
            Probe(format: "mov,mp4,m4a,3gp,3g2,mj2"), Probe(codec: "vc1"), Probe(average: "24/1"), Probe(average: "0/0"),
            Probe(transfer: "smpte2084"),
        ];
        Assert.All(uncertain, file =>
        {
            Assert.NotNull(FrameWindowSeek.Objection(file, Probe(), false));
            Assert.NotNull(FrameWindowSeek.Objection(Probe(), file, false));
        });
    }

    [Fact]
    public void A_reference_filter_that_reads_earlier_frames_keeps_the_sequential_decode() =>
        Assert.NotNull(FrameWindowSeek.Objection(Probe(), Probe(), referenceUsesNeighbouringFrames: true));

    [Fact]
    public void Proof_needs_exactly_the_decoded_number_of_pictures_at_identical_distinct_times()
    {
        FrameWindowSeek? Prove(FramePresentationTimes? source, FramePresentationTimes? candidate, int decoded = Frames) =>
            FrameWindowSeek.Prove(source, candidate, decoded);
        var oneTickLate = Times() with { Ticks = [.. Times().Ticks.Select((tick, index) => index == 5_000 ? tick + 1 : tick)] };
        var repeated = Times() with { Ticks = [.. Times().Ticks.Select((tick, index) => index == 5_000 ? tick - 40 : tick)] };

        Assert.NotNull(Prove(Times(), Times()));
        Assert.Null(Prove(null, Times()));
        Assert.Null(Prove(Times(), null));
        Assert.Null(Prove(Times(), oneTickLate));
        Assert.Null(Prove(repeated, repeated));
        Assert.Null(Prove(Times(), Times(denominator: 90_000)));
        // As many packets as each other, but not as many as the decoder produced pictures.
        Assert.Null(Prove(Times(), Times(), Frames - 1));
    }

    [Fact]
    public void Both_inputs_seek_half_a_frame_early_by_stored_time_whatever_their_containers_start_at()
    {
        // One file's container can start with its picture and the other's with earlier audio (#671),
        // and ffprobe need not report the start the measuring FFmpeg uses. Neither may move the seek.
        var command = Build(Late(FrameWindowSeek.Prove(Times(), Times(), Frames)) with
        {
            ReferenceContainerLeadSeconds = 0.065, DistortedContainerLeadSeconds = 0
        });

        // Frame 6250 is at 250.042 s and the frame before it at 250.002 s.
        Assert.Equal(["250.022", "250.022"], Seeks(command.Arguments));
        Assert.Equal(2, string.Join(' ', command.Arguments).Split("-seek_timestamp 1 -ss 250.022").Length - 1);
        Assert.Equal(2, command.FilterGraph.Split("trim=start_frame=0:end_frame=1000,settb=AVTB,setpts=N*40000").Length - 1);
        Assert.DoesNotContain("fps=", command.FilterGraph);
        Assert.Contains("sought", command.Preprocessing);
        Assert.DoesNotContain("sequential", command.Preprocessing);
    }

    [Fact]
    public void Without_proof_or_at_the_start_of_the_file_both_inputs_decode_from_the_beginning()
    {
        var seek = FrameWindowSeek.Prove(Times(), Times(), Frames);
        var unproved = Build(Late(null));
        var first = Build(Late(seek) with { ReferenceStartSeconds = 0, DistortedStartSeconds = 0 });

        Assert.Empty(Seeks(unproved.Arguments));
        Assert.DoesNotContain("-seek_timestamp", unproved.Arguments);
        Assert.Contains("trim=start_frame=6250:end_frame=7250", unproved.FilterGraph);
        Assert.Contains("sequential decode", unproved.Preprocessing);
        Assert.Empty(Seeks(first.Arguments));
        Assert.Contains("trim=start_frame=0:end_frame=1000", first.FilterGraph);
    }

    [Fact]
    public void A_sought_window_reports_no_lead_in_decoding()
    {
        var context = Late(FrameWindowSeek.Prove(Times(), Times(), Frames));
        var command = Build(context);
        Assert.Same(command, VmafDecodeProgress.Prepare(command, context).Command);
    }

    [Fact]
    public async Task Packet_times_are_read_exactly_and_sorted_into_presentation_order()
    {
        var times = await Parse("packet,42\npacket,122\npacket,82\nstream,1/1000\n");
        Assert.NotNull(times);
        Assert.Equal((1L, 1000L), (times.TimeBaseNumerator, times.TimeBaseDenominator));
        Assert.Equal([42L, 82, 122], times.Ticks);
    }

    [Theory]
    [InlineData("")]
    [InlineData("packet,42\npacket,N/A\nstream,1/1000\n")]
    [InlineData("packet,42\npacket,82\n")]
    [InlineData("packet,42\nstream,0/0\n")]
    [InlineData("stream,1/1000\n")]
    public async Task Incomplete_packet_times_prove_nothing(string output) => Assert.Null(await Parse(output));

    private static Task<FramePresentationTimes?> Parse(string output) =>
        FramePresentationTimes.ParseAsync(new StringReader(output), CancellationToken.None);

    [PosixFact]
    public async Task Verification_seeks_every_window_and_its_software_confirmation_when_frame_times_are_identical()
    {
        var commands = await VerifyWithFakeToolsAsync(candidateDelay: 0);

        // Three hardware windows, each below the gate and so scored again in software.
        Assert.Equal(6, commands.Length);
        Assert.Equal(3, commands.Count(command => command.Contains("-hwaccel")));
        Assert.All(commands, command =>
        {
            Assert.Equal(2, Seeks(command).Length);
            Assert.Contains(command, argument => argument.Contains("trim=start_frame=0:end_frame=1000", StringComparison.Ordinal));
        });
        // The confirmation scores the same pictures as the measurement it checks.
        Assert.All(commands.Chunk(2), pair => Assert.Equal(Seeks(pair[0]), Seeks(pair[1])));
    }

    [PosixFact]
    public async Task Verification_decodes_from_the_beginning_when_one_frame_time_differs()
    {
        var commands = await VerifyWithFakeToolsAsync(candidateDelay: 1);

        Assert.Equal(6, commands.Length);
        Assert.All(commands, command => Assert.Empty(Seeks(command)));
    }

    /// <summary>The VMAF commands a full verification runs, from tools that report a 300-second pair scoring under the gate.</summary>
    private async Task<string[][]> VerifyWithFakeToolsAsync(int candidateDelay)
    {
        var source = Path.Combine(_root, "source.mkv");
        var candidate = Path.Combine(_root, "candidate.mkv");
        var log = Path.Combine(_root, "commands.log");
        await File.WriteAllTextAsync(source, "source");
        await File.WriteAllTextAsync(candidate, "small");
        var ffprobe = Tool("ffprobe", $$"""
            import sys
            args = sys.argv[1:]
            candidate = args[-1].endswith('candidate.mkv')
            if '-count_frames' in args:
                print({{Frames}})
            elif 'packet=pts:stream=time_base' in args:
                for n in range({{Frames}}):
                    print('packet,%d' % (42 + n * 40 + ({{candidateDelay}} if candidate and n == 5000 else 0)))
                print('stream,1/1000')
            elif 'packet=pts_time,dts_time,duration_time' in args:
                print('0.042,0.042,0.040')
                print('299.960,299.960,0.040')
            else:
                print('''{{ProbeJson()}}''')
            """);
        var ffmpeg = Tool("ffmpeg", $$$"""
            import json, re, sys
            args = sys.argv[1:]
            graph = args[args.index('-lavfi') + 1] if '-lavfi' in args else ''
            if 'libvmaf' in graph:
                with open('{{{log}}}', 'a') as f: f.write('\t'.join(args) + '\n')
                with open(re.search('log_path=([^:]+)', graph).group(1).replace('\\', ''), 'w') as f:
                    json.dump({'frames': [{'frameNum': 0, 'metrics': {'vmaf': 60.0}}],
                        'pooled_metrics': {'vmaf': {'min': 60.0, 'max': 60.0, 'mean': 60.0, 'harmonic_mean': 60.0} } }, f)
            else:
                print('frame={{{Frames}}}\nout_time=00:05:00.000000\nprogress=end')
            """);
        var service = new VerificationService(
            new MediaProbeService(ffprobe), new DecodeHealthCheck(ffmpeg), new TimestampIntegrityCheck(ffprobe, ffmpeg),
            new ReferenceFrameAlignmentProbe(ffprobe), new QualityScoreService(ffmpeg), new LoudnessService(ffmpeg),
            new ImageQualityService(ffmpeg), new ImageMetadataService(ffmpeg), new TranscodeOptions(ffmpeg));

        await service.VerifyAsync(
            new OriginalSnapshot(source, 6, 300, 0, 0, false, false),
            candidate,
            VerificationPolicy.Default with { MeasureVmaf = true, ClipVmafEnabled = true },
            CancellationToken.None,
            vmafAcceleration: VmafAcceleration.Qsv);

        return [.. (await File.ReadAllLinesAsync(log)).Select(line => line.Split('\t'))];
    }

    private string Tool(string name, string script)
    {
        var path = Path.Combine(_root, name);
        File.WriteAllText(path, TestPython.Shebang + script + "\n");
        if (!OperatingSystem.IsWindows())
        {
            File.SetUnixFileMode(path, UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        return path;
    }
}
