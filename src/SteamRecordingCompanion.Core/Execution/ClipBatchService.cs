using SteamRecordingCompanion.Core.Configuration;
using SteamRecordingCompanion.Core.Highlights;
using SteamRecordingCompanion.Core.Planning;
using SteamRecordingCompanion.Core.Steam;
using SteamRecordingCompanion.Core.Timelines;
using SteamRecordingCompanion.Core.Youtube;

namespace SteamRecordingCompanion.Core.Execution;

/// <summary>A clip folder as the list shows it: what it contains, and whether it is already done.</summary>
public sealed record ClipListing
{
    public required ClipFolder Clip { get; init; }
    public required ClipState State { get; init; }

    /// <summary>What has already been done with this clip, as the list's columns show it.</summary>
    public ClipStatus Status { get; init; } = ClipStatus.New;

    /// <summary>What the clip shows, when the timeline could be read.</summary>
    public Highlight? Highlight { get; init; }

    /// <summary>
    /// The name the output file is given: the one the user set for this clip, or the generated
    /// one when they have not set any.
    /// </summary>
    public required string SuggestedName { get; init; }

    /// <summary>The name the user set, or null when the generated one is in use.</summary>
    public string? CustomName { get; init; }

    /// <summary>Whether the name came from the user rather than the template.</summary>
    public bool IsRenamed => CustomName is { Length: > 0 };

    /// <summary>
    /// The game's name. Resolved from the app id where the settings are in scope, so a name the
    /// user has set for an id reaches the file name and the YouTube title alike.
    /// </summary>
    public required string GameName { get; init; }

    public DateTimeOffset RecordedAt => Clip.Manifest.SessionStart + Clip.Manifest.StartInSession;

    /// <summary>
    /// What the clip shows, without the timestamp or the state - the list has columns for both.
    /// </summary>
    public string Summary()
    {
        string what = Highlight?.Describe() ?? "Clip";
        string where = Highlight?.Map is { Length: > 0 } map ? $" - {map}" : "";
        return what + where;
    }

    /// <summary>The whole row as one line, for logs and anywhere without columns.</summary>
    public string Describe()
    {
        string what = Highlight?.Describe() ?? "Clip";
        string where = Highlight?.Map is { Length: > 0 } map ? $" - {map}" : "";
        string length = $" ({Clip.Manifest.Duration.TotalSeconds:0.#}s)";
        string done = State switch
        {
            ClipState.Uploaded => "  [uploaded]",
            ClipState.Remuxed => "  [remuxed]",
            _ => "",
        };

        return $"{RecordedAt.ToLocalTime():yyyy-MM-dd HH:mm}  {what}{where}{length}{done}";
    }
}

/// <summary>
/// Runs the job for Steam's own clip folders, replacing the export step: the clip goes straight
/// from what Steam recorded to a finished file, without being exported first.
///
/// Kept apart from BatchService because almost nothing is shared. There is no input file to move
/// aside afterwards, the output has to be named rather than inherited, and the metadata that
/// makes a real title possible only exists on this path.
/// </summary>
public sealed class ClipBatchService
{
    /// <summary>
    /// The file name a reel cut from this one clip is given: the user's own name for the clip, or
    /// the highlights template. The one definition both the run and the clip list use, so the
    /// list cannot show a name the reel will not get.
    /// </summary>
    /// <param name="fights">Fights kept, which only the cut knows; null leaves {fights} empty.</param>
    public static string HighlightsNameFor(ClipListing listing, AppSettings settings, int? fights = null) =>
        listing.CustomName ?? ClipNaming.Expand(
            settings.HighlightsFileNameTemplate,
            listing.GameName, listing.RecordedAt, listing.Highlight,
            count: 1, clipName: listing.SuggestedName, fights: fights);

    /// <summary>
    /// The YouTube title a reel cut from this one clip is given, for a reel written to
    /// <paramref name="outputPath"/>. Shares its rules with <see cref="PublishAsync"/>.
    /// </summary>
    public static string HighlightsTitleFor(
        ClipListing listing, AppSettings settings, string outputPath, int? fights = null) =>
        listing.CustomName ?? TitleTemplate.Expand(
            settings.YouTubeHighlightsTitleTemplate, outputPath,
            settings.YouTubeTitleTimestamp, settings.YouTubeRemoveTextPatterns,
            highlight: listing.Highlight, recordedAt: listing.RecordedAt,
            game: listing.GameName, count: 1, fights: fights);

    /// <summary>The YouTube title a whole clip is given when it is remuxed to <paramref name="outputPath"/>.</summary>
    public static string ClipTitleFor(ClipListing listing, AppSettings settings, string outputPath) =>
        listing.CustomName ?? TitleTemplate.Expand(
            settings.YouTubeClipTitleTemplate, outputPath,
            settings.YouTubeTitleTimestamp, settings.YouTubeRemoveTextPatterns,
            highlight: listing.Highlight, recordedAt: listing.RecordedAt,
            game: listing.GameName);

    private readonly ClipRemuxService _remux;
    private readonly ClipStitchService _stitch;
    private readonly ClipHighlightService _highlights;
    private readonly IPipelineLog _log;

    public ClipBatchService(
        ClipRemuxService remux,
        ClipStitchService stitch,
        ClipHighlightService highlights,
        IPipelineLog? log = null,
        ClipUpscaleService? upscale = null,
        IVideoStreamHasher? fingerprints = null)
    {
        _fingerprints = fingerprints;
        _remux = remux;
        _stitch = stitch;
        _highlights = highlights;
        _log = log ?? NullPipelineLog.Instance;
        _upscale = upscale;
    }

    /// <summary>
    /// Scales a finished file up before upload, when that is switched on. Optional: without one
    /// the setting simply has no effect, which keeps every existing caller working and keeps the
    /// lossless paths free of it.
    /// </summary>
    private readonly ClipUpscaleService? _upscale;

    /// <summary>
    /// Hashes each finished output's video stream for the processed log, so the clip can later
    /// be deleted only once that same file is proved still to be there. Optional: without it
    /// nothing is recorded and such clips are never offered for deletion.
    /// </summary>
    private readonly IVideoStreamHasher? _fingerprints;

    private async Task<string?> FingerprintAsync(string outputPath, CancellationToken ct)
    {
        if (_fingerprints is null) return null;
        try
        {
            return await _fingerprints.HashAsync(outputPath, ct).ConfigureAwait(false);
        }
        catch (IntegrityCheckException ex)
        {
            _log.Warning($"  could not fingerprint {Path.GetFileName(outputPath)}, so its clip will not be offered for deletion: {ex.Message}");
            return null;
        }
    }

    private static long? SourceBytesOf(ClipFolder clip)
    {
        try { return ClipFolder.ContentBytes(clip.Path); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return null; }
    }

    /// <summary>
    /// Works out what to upload and what to keep.
    ///
    /// Anything other than a finished, verified scale returns the lossless file: a failed upscale
    /// costs the upscale, never the upload. The reason is logged either way, because an upload
    /// that silently ignores a setting is indistinguishable from a broken one.
    /// </summary>
    private async Task<UploadPayload> PrepareUploadAsync(
        string losslessPath, AppSettings settings, string workspace, CancellationToken ct)
    {
        if (settings.YouTubeUpscale == Configuration.YouTubeUpscale.Off)
            return UploadPayload.Lossless(losslessPath);

        if (_upscale is null)
        {
            _log.Warning("  upscaling is switched on but no encoder is wired up; uploading the original.");
            return UploadPayload.Lossless(losslessPath);
        }

        UpscaleResult scaled = await _upscale
            .UpscaleAsync(losslessPath, workspace, settings, ct)
            .ConfigureAwait(false);

        if (scaled.OutputPath is null)
        {
            _log.Info($"  uploading the original rather than a scaled copy: {scaled.Skipped}.");
            return UploadPayload.Lossless(losslessPath);
        }

        return UploadPayload.Scaled(losslessPath, scaled.OutputPath);
    }

    /// <summary>A private scratch folder for the scaled copy, never the output folder.</summary>
    private static string UpscaleWorkspace() =>
        Path.Combine(Path.GetTempPath(), "sclip-upscale-" + Guid.NewGuid().ToString("N"));

    /// <summary>
    /// Every clip worth showing, newest first. Clips left at the full recording buffer are
    /// excluded here, because an untouched clip spans whole rounds and has no single moment to
    /// upload. Clips already processed are still listed, so the reason one is not going to run
    /// is visible rather than being an unexplained absence.
    /// </summary>
    public static IReadOnlyList<ClipListing> FindClips(
        AppSettings settings,
        ProcessedClipLog? processed = null,
        ClipNames? names = null,
        IPipelineLog? log = null)
    {
        log ??= NullPipelineLog.Instance;
        processed ??= new ProcessedClipLog();
        names ??= new ClipNames();

        IReadOnlyList<ClipFolder> folders = ClipFolder.Discover(settings.InputFolder, log);
        if (folders.Count == 0) return Array.Empty<ClipListing>();

        var buffer = TimeSpan.FromSeconds(Math.Max(1, settings.MaxClipSeconds));
        var listings = new List<ClipListing>();
        int skipped = 0;

        foreach (ClipFolder clip in folders)
        {
            if (!settings.IncludeLongClips && !clip.Manifest.IsCropped(buffer))
            {
                skipped++;
                continue;
            }

            Highlight? highlight = ReadHighlight(clip, log);
            DateTimeOffset recordedAt = clip.Manifest.SessionStart + clip.Manifest.StartInSession;

            string game = SteamApps.NameFor(clip.Manifest.AppId, settings.GameNames);

            if (SteamApps.IsUnknown(clip.Manifest.AppId, settings.GameNames))
            {
                log.Warning(
                    $"  App id {clip.Manifest.AppId} has no name, so clips from it are called "
                    + $"'{game}'. Set one in Settings under Game names.");
            }

            string? custom = names.For(clip.Manifest.Id);

            listings.Add(new ClipListing
            {
                Clip = clip,
                State = processed.StateOf(clip.Manifest.Id),
                Status = ClipStatus.For(processed.Find(clip.Manifest.Id)),
                Highlight = highlight,
                GameName = game,
                CustomName = custom,
                SuggestedName = custom ?? ClipNaming.Expand(
                    settings.ClipFileNameTemplate, game, recordedAt, highlight),
            });
        }

        if (settings.IncludeLongClips)
        {
            int long_ = listings.Count(l => !l.Clip.Manifest.IsCropped(buffer));
            if (long_ > 0)
            {
                log.Info(
                    $"{long_} clip(s) at or above {settings.MaxClipSeconds}s are listed because "
                    + "'Also list clips at or above the threshold' is on.");
            }
        }

        if (skipped > 0)
        {
            log.Info(
                $"{skipped} clip(s) were not shorter than {settings.MaxClipSeconds}s, so they were "
                + "left out; crop a clip in Steam, or turn on 'Also list clips at or above the "
                + "threshold' to keep them.");
        }

        return listings;
    }

    /// <summary>Reads what the clip shows. A missing or unreadable timeline is not fatal.</summary>
    private static Highlight? ReadHighlight(ClipFolder clip, IPipelineLog log)
    {
        if (clip.TimelinePath is null) return null;

        try
        {
            SessionTimeline timeline = SessionTimeline.Load(clip.TimelinePath);
            return HighlightSelector.Select(
                timeline, clip.Manifest.StartInSession, clip.Manifest.EndInSession);
        }
        catch (Exception ex) when (ex is IOException or System.Text.Json.JsonException)
        {
            log.Warning($"  {clip.FolderName}: timeline unreadable ({ex.Message}); no title from it.");
            return null;
        }
    }

    public async Task<IReadOnlyList<ClipOutcome>> RunAsync(
        IReadOnlyList<ClipListing> clips,
        AppSettings settings,
        ProcessedClipLog processed,
        IYouTubeUploader? youtube = null,
        IProgress<BatchProgress>? progress = null,
        CancellationToken ct = default)
    {
        var outcomes = new List<ClipOutcome>();
        var options = new RemuxOptions
        {
            TargetDisplayAspect = settings.ParsedTargetAspect,
            FastStart = settings.FastStart,
        };

        bool uploading = settings.EnableYouTubeUpload && youtube is { IsAuthenticated: true };

        for (int i = 0; i < clips.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            ClipListing listing = clips[i];
            string id = listing.Clip.Manifest.Id;

            progress?.Report(new BatchProgress(i, clips.Count, listing.SuggestedName));

            if (settings.SkipAlreadyProcessed && processed.ShouldSkip(id, uploading))
            {
                _log.Info($"[{i + 1}/{clips.Count}] {listing.SuggestedName}: already done, skipped");
                continue;
            }

            _log.Info($"[{i + 1}/{clips.Count}] {listing.SuggestedName}");
            outcomes.Add(await ProcessOneAsync(
                listing, settings, options, processed, uploading ? youtube : null, ct).ConfigureAwait(false));

            // Saved as we go: a crash halfway through a batch must not lose the record of what
            // has already gone to YouTube.
            processed.Save(onError: m => _log.Warning(m));
        }

        progress?.Report(new BatchProgress(clips.Count, clips.Count, string.Empty));
        return outcomes;
    }

    private async Task<ClipOutcome> ProcessOneAsync(
        ClipListing listing,
        AppSettings settings,
        RemuxOptions options,
        ProcessedClipLog processed,
        IYouTubeUploader? youtube,
        CancellationToken ct)
    {
        ClipManifest manifest = listing.Clip.Manifest;

        try
        {
            ClipRemuxResult remux = await _remux
                .RemuxAsync(listing.Clip, settings.OutputFolder, listing.SuggestedName,
                    options, settings.RespectSteamCrop, ct)
                .ConfigureAwait(false);

            _log.Success($"  {Path.GetFileName(remux.OutputPath)}"
                + (remux.AspectOverridden ? " (stretched, video copied)" : " (video copied)"));

            string title = ClipTitleFor(listing, settings, remux.OutputPath);
            string description = TitleTemplate.Expand(
                settings.YouTubeDescriptionTemplate, remux.OutputPath,
                settings.YouTubeTitleTimestamp, settings.YouTubeRemoveTextPatterns,
                highlight: listing.Highlight, recordedAt: listing.RecordedAt,
                game: listing.GameName);

            processed.MarkRemuxed(
                manifest.Id, listing.Clip.FolderName, title, remux.OutputPath, listing.RecordedAt,
                outputVideoMd5: await FingerprintAsync(remux.OutputPath, ct).ConfigureAwait(false),
                sourceBytes: SourceBytesOf(listing.Clip),
                description: description,
                cutSignature: CutSignature.Of(CutKind.Remux, joined: false, settings));

            var outcome = new ClipOutcome
            {
                InputPath = listing.Clip.Path,
                OutputPath = remux.OutputPath,
                Remuxed = true,
                AspectOverridden = remux.AspectOverridden,
                Elapsed = remux.Elapsed,
            };

            if (youtube is null) return outcome;

            return await UploadOutputAsync(
                    outcome, title, description, listing.RecordedAt, new[] { manifest.Id },
                    settings, processed, youtube, ct)
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"  {ex.Message}");
            return new ClipOutcome { InputPath = listing.Clip.Path, Error = ex.Message };
        }
    }

    /// <summary>
    /// Uploads one finished output and records the result against every clip in it: uploaded,
    /// or why not. Shared by every path that makes an output and by the retry of one whose
    /// upload failed, so a retry cannot drift from what a first attempt would have sent.
    ///
    /// The output stays where it was written and stays recorded as made whatever happens here:
    /// only the upload is at stake. The scaled copy, when there is one, is a temporary and goes.
    /// </summary>
    private async Task<ClipOutcome> UploadOutputAsync(
        ClipOutcome outcome,
        string title,
        string description,
        DateTimeOffset? recordedAt,
        IReadOnlyList<string> ids,
        AppSettings settings,
        ProcessedClipLog processed,
        IYouTubeUploader youtube,
        CancellationToken ct)
    {
        string output = outcome.OutputPath!;
        string workspace = UpscaleWorkspace();

        void Failed(string reason)
        {
            foreach (string id in ids) processed.MarkUploadFailed(id, reason);
            processed.Save(onError: m => _log.Warning(m));
        }

        try
        {
            UploadPayload payload = await PrepareUploadAsync(output, settings, workspace, ct)
                .ConfigureAwait(false);

            _log.Info("  uploading to YouTube...");

            var request = new UploadRequest
            {
                // The scaled copy when there is one. The description was worked out from the
                // lossless file, whose name and timings the scale does not change.
                FilePath = payload.UploadPath,
                Title = title,
                Description = description,
                Tags = settings.ParsedTags,
                PrivacyStatus = settings.YouTubePrivacyStatus,
                CategoryId = settings.YouTubeCategoryId,
                MadeForKids = settings.YouTubeMadeForKids,
                AgeRestricted = settings.YouTubeAgeRestricted,
                // Keeps the moment without spending title characters on it; for a join, the
                // earliest clip in it, which is when its footage begins.
                RecordedAt = recordedAt,
            };

            UploadResult result = await PostAsync(request, youtube, ct).ConfigureAwait(false);

            if (!result.Success)
            {
                // The output is kept and recorded as made, so a later run uploads it rather
                // than doing the work again.
                _log.Error($"  upload failed: {result.Error}");
                Failed(result.Error ?? "The upload did not complete.");
                return outcome with { Error = result.Error };
            }

            _log.Success($"  {result.VideoUrl}");
            foreach (string id in ids) processed.MarkUploaded(id, result.VideoId);

            // The file stays where it was written: the log records the upload, so nothing is
            // moved and the log's path stays true. The lossless file is the output, never the scaled copy.
            processed.Save(onError: m => _log.Warning(m));
            return outcome with { Uploaded = true, VideoUrl = result.VideoUrl, OutputPath = payload.ArchivePath };
        }
        catch (OperationCanceledException)
        {
            Failed("Cancelled before the upload finished.");
            throw;
        }
        catch (Exception ex)
        {
            Failed(ex.Message);
            throw;
        }
        finally
        {
            // However the upload went, the scaled copy goes. It is not an output.
            TryDeleteDirectory(workspace);
        }
    }

    /// <summary>
    /// Uploads outputs already in the finished folder whose upload failed or never happened,
    /// without cutting anything again.
    ///
    /// Each file is found where the log says (or in "uploaded" beside it, where older versions
    /// moved files) and hashed: a file that is missing, or whose video is no longer the one
    /// recorded when it was made, is refused rather than uploaded, and handed back so the caller
    /// can cut that clip afresh. An entry from before fingerprints were recorded is uploaded as
    /// found, with a warning. Title and description are the ones recorded at cut time, chapters
    /// included; a name set on the clip since wins over the recorded title.
    /// </summary>
    /// <param name="listings">Current listings by clip id, for names set since; may be empty.</param>
    public async Task<(IReadOnlyList<ClipOutcome> Outcomes, IReadOnlyList<PendingUpload> Refused)> UploadExistingAsync(
        IReadOnlyList<PendingUpload> uploads,
        AppSettings settings,
        ProcessedClipLog processed,
        IYouTubeUploader youtube,
        IReadOnlyDictionary<string, ClipListing>? listings = null,
        IProgress<BatchProgress>? progress = null,
        CancellationToken ct = default)
    {
        var outcomes = new List<ClipOutcome>();
        var refused = new List<PendingUpload>();
        listings ??= new Dictionary<string, ClipListing>();

        for (int i = 0; i < uploads.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            PendingUpload upload = uploads[i];
            ProcessedClip first = upload.First;
            listings.TryGetValue(first.Id, out ClipListing? listing);
            string name = Path.GetFileNameWithoutExtension(upload.OutputPath);

            progress?.Report(new BatchProgress(i, uploads.Count, name, "uploading the finished file"));
            _log.Info($"[{i + 1}/{uploads.Count}] {name}: uploading the finished file");

            string? path = ClipCleanup.LocateOutput(first);
            if (path is null)
            {
                Refuse(upload, $"the finished file is no longer at {upload.OutputPath}");
                continue;
            }

            if (first.OutputVideoMd5 is { Length: > 0 } recorded)
            {
                string? actual = await FingerprintAsync(path, ct).ConfigureAwait(false);
                if (!string.Equals(actual, recorded, StringComparison.OrdinalIgnoreCase))
                {
                    Refuse(upload, actual is null
                        ? "the finished file could not be checked against the one made"
                        : "the finished file's video is no longer the one made");
                    continue;
                }
            }
            else
            {
                _log.Warning("  no fingerprint was recorded when this was made, so it is uploaded as found.");
            }

            if (!string.Equals(path, upload.OutputPath, StringComparison.OrdinalIgnoreCase))
                processed.MoveOutput(upload.OutputPath, path);

            string title = listing?.CustomName is { Length: > 0 } custom ? custom
                : first.Title.Length > 0 ? first.Title
                : name;

            string description = first.Description ?? string.Empty;
            if (first.Description is null)
            {
                _log.Info("  made before descriptions were recorded, so it goes up without the chapter list.");
                if (listing is not null)
                {
                    description = TitleTemplate.Expand(
                        settings.YouTubeDescriptionTemplate, path,
                        settings.YouTubeTitleTimestamp, settings.YouTubeRemoveTextPatterns,
                        highlight: upload.Entries.Count == 1 ? listing.Highlight : null,
                        recordedAt: upload.RecordedAt, game: listing.GameName,
                        count: upload.Entries.Count);
                }
            }

            var outcome = new ClipOutcome
            {
                InputPath = listing?.Clip.Path ?? first.ClipFolder,
                OutputPath = path,
                Remuxed = true,
            };

            try
            {
                outcomes.Add(await UploadOutputAsync(
                        outcome, title, description, upload.RecordedAt,
                        upload.Entries.Select(e => e.Id).ToList(),
                        settings, processed, youtube, ct)
                    .ConfigureAwait(false));
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                // Recorded against the clips by the upload itself; the file stays as it was.
                _log.Error($"  {ex.Message}");
                outcomes.Add(outcome with { Error = ex.Message });
            }
        }

        progress?.Report(new BatchProgress(uploads.Count, uploads.Count, string.Empty));
        return (outcomes, refused);

        void Refuse(PendingUpload upload, string reason)
        {
            _log.Warning($"  not uploaded: {reason}.");
            refused.Add(upload);
        }
    }

    /// <summary>Sends one upload, reporting its progress in quarters rather than every percent.</summary>
    private async Task<UploadResult> PostAsync(
        UploadRequest request, IYouTubeUploader youtube, CancellationToken ct)
    {
        var reported = new HashSet<int>();
        var progress = new Progress<int>(p =>
        {
            int step = p / 25 * 25;
            if (p >= 0 && reported.Add(step) && step > 0) _log.Info($"  upload {step}%");
        });

        return await youtube.UploadAsync(request, progress, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Joins the selected clips into a single compilation instead of producing one file each.
    ///
    /// Every clip that goes in is recorded as processed, and as uploaded once the compilation
    /// reaches YouTube, so it greys out and is not swept into a second compilation later. The
    /// cost of that choice is that uploading one of them on its own again means forgetting its
    /// entry in the processed log first.
    /// </summary>
    public async Task<IReadOnlyList<ClipOutcome>> RunStitchAsync(
        IReadOnlyList<ClipListing> clips,
        AppSettings settings,
        ProcessedClipLog processed,
        IYouTubeUploader? youtube = null,
        IProgress<BatchProgress>? progress = null,
        CancellationToken ct = default)
    {
        var options = new RemuxOptions
        {
            TargetDisplayAspect = settings.ParsedTargetAspect,
            FastStart = settings.FastStart,
        };

        bool uploading = settings.EnableYouTubeUpload && youtube is { IsAuthenticated: true };

        // Oldest first: the list shows newest at the top, which is the wrong way round to watch.
        List<ClipListing> ordered = clips
            .Where(c => !settings.SkipAlreadyProcessed
                || !processed.ShouldSkip(c.Clip.Manifest.Id, uploading))
            .OrderBy(c => c.RecordedAt)
            .ToList();

        int alreadyDone = clips.Count - ordered.Count;
        if (alreadyDone > 0)
            _log.Info($"{alreadyDone} clip(s) already done were left out of the compilation.");

        if (ordered.Count < 2)
        {
            const string message =
                "A compilation needs at least two clips that have not already been processed.";
            _log.Error(message);
            return new[] { new ClipOutcome
            {
                InputPath = clips.FirstOrDefault()?.Clip.Path ?? string.Empty,
                Error = message,
            } };
        }

        string workspace = Path.Combine(
            Path.GetTempPath(), "sclip-parts-" + Guid.NewGuid().ToString("N"));

        try
        {
            (IReadOnlyList<StitchInput> inputs, Dictionary<string, ClipListing> byPath) =
                await BuildPartsAsync(ordered, settings, options, workspace, progress, ct)
                    .ConfigureAwait(false);

            if (inputs.Count < 2)
            {
                const string message = "Fewer than two clips could be prepared, so nothing was joined.";
                _log.Error(message);
                return new[] { new ClipOutcome { InputPath = ordered[0].Clip.Path, Error = message } };
            }

            ClipListing first = byPath[inputs[0].Path];
            ClipStitchResult stitched = await _stitch
                .StitchAsync(
                    inputs, settings.OutputFolder,
                    kept => first.CustomName ?? ClipNaming.Expand(
                        settings.CompilationFileNameTemplate,
                        first.GameName, first.RecordedAt, highlight: null, count: kept),
                    options, ct)
                .ConfigureAwait(false);

            List<ClipListing> included = stitched.Parts.Select(part => byPath[part.Path]).ToList();

            _log.Success($"  {Path.GetFileName(stitched.OutputPath)}"
                + $" ({included.Count} clips joined, video copied)");

            return new[] { await PublishAsync(
                stitched, included, settings.YouTubeCompilationTitleTemplate,
                settings, processed, uploading ? youtube : null,
                cutToHighlights: false,
                _ => CutSignature.Of(CutKind.Join, joined: true, settings), ct)
                .ConfigureAwait(false) };
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"  {ex.Message}");
            return new[] { new ClipOutcome { InputPath = ordered[0].Clip.Path, Error = ex.Message } };
        }
        finally
        {
            progress?.Report(new BatchProgress(ordered.Count, ordered.Count, string.Empty));
            TryDeleteDirectory(workspace);
        }
    }

    /// <summary>
    /// Remuxes each clip into a part of the compilation. One clip failing costs that clip, not
    /// the whole compilation, so the rest are still joined.
    /// </summary>
    private async Task<(IReadOnlyList<StitchInput> Inputs, Dictionary<string, ClipListing> ByPath)>
        BuildPartsAsync(
            IReadOnlyList<ClipListing> ordered,
            AppSettings settings,
            RemuxOptions options,
            string workspace,
            IProgress<BatchProgress>? progress,
            CancellationToken ct)
    {
        var inputs = new List<StitchInput>();
        var byPath = new Dictionary<string, ClipListing>(StringComparer.Ordinal);

        for (int i = 0; i < ordered.Count; i++)
        {
            ct.ThrowIfCancellationRequested();

            ClipListing listing = ordered[i];
            progress?.Report(new BatchProgress(i, ordered.Count, listing.SuggestedName));
            _log.Info($"[{i + 1}/{ordered.Count}] {listing.SuggestedName}");

            try
            {
                ClipRemuxResult part = await _remux
                    .RemuxAsync(listing.Clip, workspace, $"part{i:00}", options,
                        settings.RespectSteamCrop, ct)
                    .ConfigureAwait(false);

                inputs.Add(new StitchInput(part.OutputPath, listing.Highlight?.Describe() ?? "Clip"));
                byPath[part.OutputPath] = listing;
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception ex)
            {
                _log.Error($"  {ex.Message}; left out of the compilation.");
            }
        }

        return (inputs, byPath);
    }

    /// <summary>
    /// Records the compilation against every clip in it, and uploads it once. The description
    /// carries a timestamp per clip, which YouTube turns into chapters when they are long
    /// enough.
    /// </summary>
    private async Task<ClipOutcome> PublishAsync(
        ClipStitchResult stitched,
        IReadOnlyList<ClipListing> included,
        string titleTemplate,
        AppSettings settings,
        ProcessedClipLog processed,
        IYouTubeUploader? youtube,
        bool cutToHighlights,
        Func<ClipListing, string> signatureFor,
        CancellationToken ct,
        int? fights = null)
    {
        ClipListing first = included[0];

        // Which template this is depends on what was built: naming one highlight would be a lie
        // about a compilation, and calling a single clip's reel a "1 clip compilation" was a lie
        // the other way. A name the user set on the clip beats either.
        //
        // {highlight} is only offered for a reel of one clip, where HighlightSelector has already
        // picked that clip's largest engagement. Across several clips there is no one fight to
        // name, so it is left null and collapses away.
        string title = first.CustomName ?? TitleTemplate.Expand(
            titleTemplate, stitched.OutputPath,
            settings.YouTubeTitleTimestamp, settings.YouTubeRemoveTextPatterns,
            highlight: included.Count == 1 ? first.Highlight : null,
            recordedAt: first.RecordedAt, game: first.GameName,
            count: included.Count, fights: fights ?? stitched.Parts.Count);

        // Worked out now, while the parts are known: they are the chapters, and a retry of a
        // failed upload has only the log to go on.
        string description = WithChapters(
            TitleTemplate.Expand(
                settings.YouTubeDescriptionTemplate, stitched.OutputPath,
                settings.YouTubeTitleTimestamp, settings.YouTubeRemoveTextPatterns,
                highlight: included.Count == 1 ? first.Highlight : null,
                recordedAt: first.RecordedAt, game: first.GameName,
                count: included.Count, fights: stitched.Parts.Count),
            stitched.Parts);

        string? fingerprint = await FingerprintAsync(stitched.OutputPath, ct).ConfigureAwait(false);
        foreach (ClipListing listing in included)
        {
            processed.MarkRemuxed(
                listing.Clip.Manifest.Id, listing.Clip.FolderName, title,
                stitched.OutputPath, listing.RecordedAt, cutToHighlights,
                fingerprint, SourceBytesOf(listing.Clip),
                description, signatureFor(listing));
        }

        processed.Save(onError: m => _log.Warning(m));

        var outcome = new ClipOutcome
        {
            InputPath = first.Clip.Path,
            OutputPath = stitched.OutputPath,
            Remuxed = true,
            AspectOverridden = stitched.AspectOverridden,
            Elapsed = stitched.Elapsed,
        };

        if (youtube is null) return outcome;

        if (!StitchChapters.QualifyAsYouTubeChapters(stitched.Parts))
        {
            _log.Info(
                "  the clips are listed with timestamps, but they are too few or too short for "
                + "YouTube to show them as chapters.");
        }

        return await UploadOutputAsync(
                outcome, title, description, first.RecordedAt,
                included.Select(l => l.Clip.Manifest.Id).ToList(),
                settings, processed, youtube, ct)
            .ConfigureAwait(false);
    }

    /// <summary>Appends the timestamp list to a description, without leaving a blank line when there is none.</summary>
    public static string WithChapters(string description, IReadOnlyList<StitchPart> parts)
    {
        string chapters = StitchChapters.Describe(parts);
        return string.IsNullOrWhiteSpace(description)
            ? chapters
            : description + Environment.NewLine + Environment.NewLine + chapters;
    }

    /// <summary>
    /// Cuts each clip down to the fights in it and joins what is left.
    ///
    /// Only Steam's own clip folders can go through this: the kill times come from the clip's
    /// timeline, and an exported file does not have one.
    ///
    /// With <paramref name="joinAcrossClips"/> the result is one reel covering every selected
    /// clip; without it, one reel per clip. Either way the clips that contributed are recorded as
    /// processed, the same bargain the compilation path makes.
    /// </summary>
    public async Task<IReadOnlyList<ClipOutcome>> RunHighlightsAsync(
        IReadOnlyList<ClipListing> clips,
        AppSettings settings,
        ProcessedClipLog processed,
        HighlightWindowOptions windowOptions,
        bool joinAcrossClips = false,
        IYouTubeUploader? youtube = null,
        IProgress<BatchProgress>? progress = null,
        CancellationToken ct = default,
        Func<ClipListing, HighlightWindowOptions>? optionsFor = null,
        Func<ClipListing, ClipEdit>? editFor = null,
        bool wholeClips = false)
    {
        var options = new RemuxOptions
        {
            TargetDisplayAspect = settings.ParsedTargetAspect,
            FastStart = settings.FastStart,
        };

        bool uploading = settings.EnableYouTubeUpload && youtube is { IsAuthenticated: true };

        List<ClipListing> ordered = clips
            .Where(c => !settings.SkipAlreadyProcessed
                || !processed.ShouldSkip(c.Clip.Manifest.Id, uploading))
            .OrderBy(c => c.RecordedAt)
            .ToList();

        int alreadyDone = clips.Count - ordered.Count;
        if (alreadyDone > 0) _log.Info($"{alreadyDone} clip(s) already done were left out.");

        if (ordered.Count == 0)
        {
            const string message = "Every selected clip has already been processed.";
            _log.Error(message);
            return new[] { new ClipOutcome
            {
                InputPath = clips.FirstOrDefault()?.Clip.Path ?? string.Empty,
                Error = message,
            } };
        }

        string workspace = Path.Combine(
            Path.GetTempPath(), "sclip-highlights-" + Guid.NewGuid().ToString("N"));

        try
        {
            var cuts = new List<(ClipListing Listing, IReadOnlyList<StitchInput> Parts)>();

            // What was asked for each clip, recorded beside the output so a retry of a failed
            // upload can tell whether the file on disk is still that.
            string SignatureOf(ClipListing l, bool joined) => CutSignature.Of(
                wholeClips ? CutKind.WholeCut : CutKind.Reel, joined, settings,
                optionsFor?.Invoke(l) ?? windowOptions, editFor?.Invoke(l));

            for (int i = 0; i < ordered.Count; i++)
            {
                ct.ThrowIfCancellationRequested();

                ClipListing listing = ordered[i];
                progress?.Report(new BatchProgress(i, ordered.Count, listing.SuggestedName));
                _log.Info($"[{i + 1}/{ordered.Count}] {listing.SuggestedName}");

                // Copied out of the loop variable: a closure captures the variable rather than
                // its value, so reporting would otherwise name whichever clip the loop had
                // reached by the time the report arrived.
                int index = i;

                var cutProgress = new Progress<(int Completed, int Total)>(c => progress?.Report(
                    new BatchProgress(
                        index, ordered.Count, listing.SuggestedName,
                        c.Completed >= c.Total
                            ? "joining the fights"
                            : $"cutting fight {c.Completed + 1} of {c.Total}",
                        c.Completed, c.Total)));

                try
                {
                    ClipHighlightResult cut = await _highlights
                        .CutAsync(listing.Clip, Path.Combine(workspace, $"clip{i:00}"),
                            options, optionsFor?.Invoke(listing) ?? windowOptions, cutProgress, ct,
                            wholeClips ? ClipMode.Whole : ClipMode.Highlights,
                            editFor?.Invoke(listing))
                        .ConfigureAwait(false);

                    if (cut.Parts.Count == 0)
                    {
                        // Not a failure: a clip with no qualifying fight simply has nothing to
                        // show, and saying which rule dropped it beats an unexplained absence.
                        _log.Warning($"  nothing kept - {cut.Nothing}.");
                        continue;
                    }

                    cuts.Add((listing, cut.Parts));
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _log.Error($"  {ex.Message}");
                }
            }

            if (cuts.Count == 0)
            {
                const string message = "No clip held a fight worth keeping.";
                _log.Error(message);
                return new[] { new ClipOutcome { InputPath = ordered[0].Clip.Path, Error = message } };
            }

            // Joining needs two clips that kept something. With one, the result is that clip's own
            // reel, and it is named and titled as one: the compilation templates would call it a
            // "1 clip compilation", the mistake the highlights templates exist to avoid.
            if (joinAcrossClips && cuts.Count > 1)
            {
                ClipListing first = cuts[0].Listing;
                return new[] { await AssembleReelAsync(
                    cuts.SelectMany(c => c.Parts).ToList(),
                    cuts.Select(c => c.Listing).ToList(),
                    // A reel spanning several clips is a compilation of highlights, so it keeps
                    // the compilation's name and title. {count} is clips, {fights} the pieces cut.
                    kept => first.CustomName ?? ClipNaming.Expand(
                        settings.CompilationFileNameTemplate,
                        first.GameName, first.RecordedAt, highlight: null,
                        count: cuts.Count, fights: kept),
                    settings.YouTubeCompilationTitleTemplate,
                    settings, processed, uploading ? youtube : null, options,
                    l => SignatureOf(l, joined: true), ct)
                    .ConfigureAwait(false) };
            }

            var outcomes = new List<ClipOutcome>();
            foreach ((ClipListing listing, IReadOnlyList<StitchInput> parts) in cuts)
            {
                // A whole clip cut to its marked sections is still that clip, so it keeps the
                // clip's own name and title rather than becoming a "Highlights" reel.
                outcomes.Add(await AssembleReelAsync(
                        parts, new[] { listing },
                        kept => wholeClips ? listing.SuggestedName : HighlightsNameFor(listing, settings, kept),
                        wholeClips ? settings.YouTubeClipTitleTemplate : settings.YouTubeHighlightsTitleTemplate,
                        settings, processed, uploading ? youtube : null, options,
                        l => SignatureOf(l, joined: false), ct)
                    .ConfigureAwait(false));
            }

            return outcomes;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"  {ex.Message}");
            return new[] { new ClipOutcome { InputPath = ordered[0].Clip.Path, Error = ex.Message } };
        }
        finally
        {
            progress?.Report(new BatchProgress(ordered.Count, ordered.Count, string.Empty));
            TryDeleteDirectory(workspace);
        }
    }

    /// <summary>
    /// Turns the cut pieces into one finished file. One piece is adopted as it stands; more than
    /// one goes through the join, which verifies the result byte for byte.
    /// </summary>
    private async Task<ClipOutcome> AssembleReelAsync(
        IReadOnlyList<StitchInput> parts,
        IReadOnlyList<ClipListing> included,
        Func<int, string> name,
        string titleTemplate,
        AppSettings settings,
        ProcessedClipLog processed,
        IYouTubeUploader? youtube,
        RemuxOptions options,
        Func<ClipListing, string> signatureFor,
        CancellationToken ct)
    {
        try
        {
            ClipStitchResult reel = parts.Count == 1
                ? await _stitch.AdoptAsync(parts[0], settings.OutputFolder, name, options, ct)
                    .ConfigureAwait(false)
                : await _stitch.StitchAsync(parts, settings.OutputFolder, name, options, ct)
                    .ConfigureAwait(false);

            TimeSpan kept = reel.Parts[^1].StartsAt + reel.Parts[^1].Duration;
            _log.Success(
                $"  {Path.GetFileName(reel.OutputPath)} ({parts.Count(p => p.IsFight)} fight(s), "
                + $"{kept.TotalSeconds:0.#}s kept, video copied)");

            return await PublishAsync(
                    reel, included, titleTemplate, settings, processed, youtube,
                    cutToHighlights: true, signatureFor, ct,
                    // An intro or outro is a part of the reel but not a fight.
                    fights: parts.Count(p => p.IsFight))
                .ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error($"  {ex.Message}");
            return new ClipOutcome { InputPath = included[0].Clip.Path, Error = ex.Message };
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); }
        catch (IOException) { } catch (UnauthorizedAccessException) { }
    }
}