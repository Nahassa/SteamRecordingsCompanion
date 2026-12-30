using System.Security.Cryptography;
using SteamRecordingCompanion.Core.Configuration;
using SteamRecordingCompanion.Core.Execution;
using SteamRecordingCompanion.Core.Probing;
using SteamRecordingCompanion.Core.Steam;
using SteamRecordingCompanion.Core.Youtube;
using Xunit;

namespace SteamRecordingCompanion.Core.Tests;

/// <summary>
/// A clip whose upload failed keeps its finished file. Running it again with the same request
/// uploads that file, checked by fingerprint, instead of cutting it again; anything that makes
/// the file no longer what is asked for cuts it afresh.
/// </summary>
public sealed class RetryUploadTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "sclip-retry-" + Guid.NewGuid().ToString("N"));
    private readonly string _output;
    private readonly string _logFile;

    public RetryUploadTests()
    {
        _output = Path.Combine(_root, "out");
        _logFile = Path.Combine(_root, "processed.json");
        Directory.CreateDirectory(_output);
        Clip("clip_730_20260828_221805", "clip_cropped_7435ms.pb");
        Clip("clip_730_20260829_221805", "clip_cropped_41707ms.pb");
    }

    public void Dispose()
    {
        try { Directory.Delete(_root, recursive: true); } catch (IOException) { }
    }

    private void Clip(string name, string fixture)
    {
        string clip = Path.Combine(_root, ClipFolder.ClipsFolderName, name);
        string video = Path.Combine(clip, "video", "bg_730_" + name[9..]);
        Directory.CreateDirectory(video);
        File.Copy(Path.Combine("Fixtures", fixture), Path.Combine(clip, "clip.pb"));
        File.WriteAllBytes(Path.Combine(video, "init-stream0.m4s"), new byte[] { 1 });
        File.WriteAllBytes(Path.Combine(video, "chunk-stream0-00001.m4s"), new byte[] { 2 });
    }

    // ----------------------------------------------------------------- fakes

    /// <summary>A remux is a copy: it writes a recognisable file and counts itself.</summary>
    private sealed class Ffmpeg : IProcessRunner
    {
        public int Remuxes;

        public Task<ProcessResult> RunAsync(string fileName, IReadOnlyList<string> arguments, CancellationToken ct = default)
        {
            var args = arguments.ToList();
            if (args.Contains("-version")) return Ok("ffmpeg version 6.1.1-test");
            if (args.Contains("streamhash")) return Ok("0,v,md5=abc\n");

            string destination = args[^1];
            Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
            File.WriteAllBytes(destination, new byte[] { 0x10, 0x05, 0x51 });
            Remuxes++;
            return Ok();
        }

        private static Task<ProcessResult> Ok(string stdout = "") => Task.FromResult(new ProcessResult(0, stdout, ""));
    }

    private sealed class Probe : IMediaProbe
    {
        public Task<SourceMedia> ProbeAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult(new SourceMedia
            {
                FilePath = filePath, Width = 1280, Height = 960, VideoCodec = "hevc",
                SampleAspect = new AspectRatio(4, 3), PixelFormat = "yuvj420p", ColorRange = "pc",
                DurationSeconds = 7.4, AudioCodec = "aac", AudioChannels = 2,
                Streams = new[] { new MediaStream(0, "video", "hevc"), new MediaStream(1, "audio", "aac") },
            });
    }

    /// <summary>Fingerprints the file's bytes, so changing the file changes the fingerprint.</summary>
    private sealed class Fingerprints : IVideoStreamHasher
    {
        public Task<string> HashAsync(string filePath, CancellationToken ct = default) =>
            Task.FromResult(Convert.ToHexString(MD5.HashData(File.ReadAllBytes(filePath))));
    }

    /// <summary>Range hashing for the remux's own check, which compares like with like.</summary>
    private sealed class Same : IVideoStreamHasher
    {
        public Task<string> HashAsync(string filePath, CancellationToken ct = default) => Task.FromResult("same");
    }

    private sealed class Uploader : IYouTubeUploader
    {
        public bool IsAuthenticated => true;
        public string? Fail { get; set; }
        public bool Throws { get; set; }
        public List<UploadRequest> Requests { get; } = new();

        public Task<UploadResult> UploadAsync(UploadRequest request, IProgress<int>? progress = null, CancellationToken ct = default)
        {
            Requests.Add(request);
            if (Throws) throw new HttpRequestException("connection reset");
            return Task.FromResult(Fail is { } error ? UploadResult.Failed(error) : UploadResult.Ok("vid" + Requests.Count));
        }
    }

    // --------------------------------------------------------------- harness

    private readonly Ffmpeg _ffmpeg = new();
    private readonly Uploader _uploader = new();

    private ClipBatchService Batch()
    {
        var probe = new Probe();
        return new ClipBatchService(
            new ClipRemuxService(_ffmpeg, probe, new Same()),
            new ClipStitchService(_ffmpeg, probe),
            new ClipHighlightService(_ffmpeg, probe, new Same()),
            fingerprints: new Fingerprints());
    }

    private AppSettings Settings() => new()
    {
        InputFolder = _root,
        OutputFolder = _output,
        RespectSteamCrop = false,
        EnableYouTubeUpload = true,
        YouTubeDescriptionTemplate = "Recorded {date}",
    };

    private ProcessedClipLog Log() => ProcessedClipLog.Load(_logFile);

    private static IReadOnlyList<ClipListing> Clips(AppSettings settings, ProcessedClipLog log) =>
        ClipBatchService.FindClips(settings, log).OrderBy(l => l.RecordedAt).ToList();

    /// <summary>Runs the first clip whole, as the Run button does.</summary>
    private async Task<IReadOnlyList<ClipOutcome>> RunWhole(AppSettings settings, int clips = 1, bool join = false)
    {
        ProcessedClipLog log = Log();
        IReadOnlyList<ClipListing> listings = Clips(settings, log).Take(clips).ToList();
        return await MixedRun.RunAsync(Batch(), Array.Empty<ClipListing>(), listings, join, settings, log,
            new HighlightWindowOptions(), _uploader);
    }

    // ----------------------------------------------------------------- tests

    [Fact]
    public async Task A_failed_upload_is_recorded_with_its_reason_description_and_what_was_asked()
    {
        _uploader.Fail = "quotaExceeded";
        await RunWhole(Settings());

        ProcessedClip entry = Assert.Single(Log().Entries);
        Assert.Equal(ClipState.Remuxed, entry.State);
        Assert.Equal("quotaExceeded", entry.UploadError);
        Assert.NotNull(entry.UploadFailedAt);
        Assert.StartsWith("Recorded ", entry.Description);
        Assert.Equal(CutSignature.Of(CutKind.Remux, joined: false, Settings()), entry.CutSignature);
        Assert.True(File.Exists(entry.OutputPath));
    }

    [Fact]
    public async Task An_upload_that_throws_is_recorded_too()
    {
        _uploader.Throws = true;
        await RunWhole(Settings());

        Assert.Equal("connection reset", Assert.Single(Log().Entries).UploadError);
    }

    [Fact]
    public async Task Running_it_again_uploads_the_finished_file_without_cutting_it_again()
    {
        _uploader.Fail = "quotaExceeded";
        await RunWhole(Settings());
        UploadRequest first = Assert.Single(_uploader.Requests);
        int remuxes = _ffmpeg.Remuxes;

        _uploader.Fail = null;
        IReadOnlyList<ClipOutcome> outcomes = await RunWhole(Settings());

        Assert.Equal(remuxes, _ffmpeg.Remuxes);
        UploadRequest retry = _uploader.Requests[^1];
        Assert.Equal(first.FilePath, retry.FilePath);
        Assert.Equal(first.Title, retry.Title);
        Assert.Equal(first.Description, retry.Description);
        Assert.True(Assert.Single(outcomes).Uploaded);

        ProcessedClip entry = Assert.Single(Log().Entries);
        Assert.Equal(ClipState.Uploaded, entry.State);
        Assert.Null(entry.UploadError);
        Assert.Equal("vid2", entry.YouTubeVideoId);
    }

    [Fact]
    public async Task A_finished_file_changed_since_it_was_made_is_cut_again_rather_than_uploaded()
    {
        _uploader.Fail = "quotaExceeded";
        await RunWhole(Settings());
        File.WriteAllBytes(Assert.Single(Log().Entries).OutputPath, new byte[] { 9, 9, 9 });
        int remuxes = _ffmpeg.Remuxes;

        _uploader.Fail = null;
        await RunWhole(Settings());

        Assert.True(_ffmpeg.Remuxes > remuxes);
        Assert.Equal(ClipState.Uploaded, Assert.Single(Log().Entries).State);
        Assert.Equal(new byte[] { 0x10, 0x05, 0x51 }, File.ReadAllBytes(Assert.Single(Log().Entries).OutputPath));
    }

    [Fact]
    public async Task A_finished_file_that_is_gone_is_cut_again()
    {
        _uploader.Fail = "quotaExceeded";
        await RunWhole(Settings());
        File.Delete(Assert.Single(Log().Entries).OutputPath);
        int remuxes = _ffmpeg.Remuxes;

        _uploader.Fail = null;
        await RunWhole(Settings());

        Assert.True(_ffmpeg.Remuxes > remuxes);
        Assert.Equal(ClipState.Uploaded, Assert.Single(Log().Entries).State);
    }

    [Fact]
    public async Task Asking_for_something_different_cuts_again()
    {
        _uploader.Fail = "quotaExceeded";
        await RunWhole(Settings());
        int remuxes = _ffmpeg.Remuxes;

        _uploader.Fail = null;
        AppSettings cropped = Settings();
        cropped.RespectSteamCrop = true;
        ProcessedClipLog log = Log();
        IReadOnlyList<ClipListing> listings = Clips(cropped, log).Take(1).ToList();

        Assert.Empty(MixedRun.Reusable(Array.Empty<ClipListing>(), listings, false, cropped, log, new HighlightWindowOptions()));
        Assert.Single(MixedRun.Reusable(Array.Empty<ClipListing>(), listings, false, Settings(), log, new HighlightWindowOptions()));
        // As a reel it would be a different file too.
        Assert.Empty(MixedRun.Reusable(listings, Array.Empty<ClipListing>(), false, Settings(), log, new HighlightWindowOptions()));
        Assert.Equal(remuxes, _ffmpeg.Remuxes);
    }

    [Fact]
    public void A_join_is_reused_only_for_exactly_its_clips_joined_again_and_then_uploaded_once()
    {
        AppSettings settings = Settings();
        var log = new ProcessedClipLog(Array.Empty<ProcessedClip>(), _logFile);
        IReadOnlyList<ClipListing> both = Clips(settings, log);
        string output = Path.Combine(_output, "joined.mp4");
        File.WriteAllBytes(output, new byte[] { 1 });
        foreach (ClipListing l in both)
        {
            log.MarkRemuxed(l.Clip.Manifest.Id, l.Clip.FolderName, "Joined", output, l.RecordedAt,
                cutSignature: CutSignature.Of(CutKind.Join, joined: true, settings));
        }

        var none = Array.Empty<ClipListing>();
        var options = new HighlightWindowOptions();
        Assert.Empty(MixedRun.Reusable(none, both.Take(1).ToList(), true, settings, log, options));
        Assert.Empty(MixedRun.Reusable(none, both, false, settings, log, options));
        PendingUpload joined = Assert.Single(MixedRun.Reusable(none, both, true, settings, log, options));
        Assert.Equal(2, joined.Entries.Count);
    }

    [Fact]
    public async Task Upload_pending_sends_a_join_once_and_marks_every_clip_in_it()
    {
        AppSettings settings = Settings();
        var log = new ProcessedClipLog(Array.Empty<ProcessedClip>(), _logFile);
        string output = Path.Combine(_output, "joined.mp4");
        File.WriteAllBytes(output, new byte[] { 1 });
        foreach (ClipListing l in Clips(settings, log))
        {
            log.MarkRemuxed(l.Clip.Manifest.Id, l.Clip.FolderName, "Joined", output, l.RecordedAt,
                outputVideoMd5: Convert.ToHexString(MD5.HashData(new byte[] { 1 })),
                description: "With chapters");
        }

        PendingUpload pending = Assert.Single(PendingUpload.All(log));
        (IReadOnlyList<ClipOutcome> outcomes, IReadOnlyList<PendingUpload> refused) =
            await Batch().UploadExistingAsync(PendingUpload.All(log), settings, log, _uploader);

        Assert.Empty(refused);
        Assert.True(Assert.Single(outcomes).Uploaded);
        UploadRequest request = Assert.Single(_uploader.Requests);
        Assert.Equal(("Joined", "With chapters"), (request.Title, request.Description));
        Assert.Equal(pending.RecordedAt, request.RecordedAt);
        Assert.All(log.Entries, e => Assert.Equal("vid1", e.YouTubeVideoId));
        Assert.Empty(PendingUpload.All(log));
    }

    [Fact]
    public async Task A_file_older_versions_moved_into_uploaded_is_found_and_the_log_follows_it()
    {
        AppSettings settings = Settings();
        var log = new ProcessedClipLog(Array.Empty<ProcessedClip>(), _logFile);
        ClipListing clip = Clips(settings, log)[0];
        string written = Path.Combine(_output, "clip.mp4");
        string moved = Path.Combine(_output, ClipCleanup.LegacyUploadedFolderName, "clip.mp4");
        Directory.CreateDirectory(Path.GetDirectoryName(moved)!);
        File.WriteAllBytes(moved, new byte[] { 1 });
        log.MarkRemuxed(clip.Clip.Manifest.Id, clip.Clip.FolderName, "Clip", written, clip.RecordedAt);

        await Batch().UploadExistingAsync(PendingUpload.All(log), settings, log, _uploader);

        Assert.Equal(moved, Assert.Single(_uploader.Requests).FilePath);
        Assert.Equal(moved, log.Find(clip.Clip.Manifest.Id)!.OutputPath);
    }
}
