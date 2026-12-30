using System.Globalization;
using SteamRecordingCompanion.Core.Configuration;
using SteamRecordingCompanion.Core.Steam;
using SteamRecordingCompanion.Core.Youtube;

namespace SteamRecordingCompanion.Core.Execution;

/// <summary>What one ticked clip is turned into.</summary>
public enum ClipMode
{
    /// <summary>The whole clip, remuxed as recorded.</summary>
    Whole,

    /// <summary>Only the chunks around the kills, as a reel.</summary>
    Highlights,
}

/// <summary>
/// One run that can hold both kinds of clip at once: some cut to highlights, the rest remuxed
/// whole. Each clip carries its own mode, so a whole-map clip can become a reel while a short
/// clip of one moment is kept as it is, in the same press of the button.
///
/// "Join" applies within each kind rather than across them. A reel and an untouched clip are
/// different things, named by different templates, so they are never glued into one video.
/// </summary>
public static class MixedRun
{
    /// <summary>
    /// What the button says it will do, from how many clips of each kind are ticked. Written out
    /// so the button cannot promise one thing and do another: "Make 2 reels, remux 1 clip".
    /// </summary>
    public static string Describe(int highlights, int whole, bool join, int finished = 0)
    {
        if (highlights + whole + finished == 0) return "Nothing ticked";

        var parts = new List<string>(3);

        if (finished > 0)
            parts.Add($"Upload {Count(finished, "finished video")}");

        if (highlights > 0)
        {
            string reels = join && highlights > 1
                ? $"Join {Count(highlights, "clip")} into one reel"
                : $"Make {Count(highlights, "reel")}";
            parts.Add(parts.Count == 0 ? reels : char.ToLowerInvariant(reels[0]) + reels[1..]);
        }

        if (whole > 0)
        {
            string text = join && whole > 1
                ? $"Join {Count(whole, "clip")} into one video"
                : $"Remux {Count(whole, "clip")}";
            parts.Add(parts.Count == 0 ? text : char.ToLowerInvariant(text[0]) + text[1..]);
        }

        return string.Join(", ", parts);
    }

    private static string Count(int n, string noun) =>
        n.ToString(CultureInfo.InvariantCulture) + " " + (n == 1 ? noun : noun + "s");

    /// <summary>
    /// The ticked clips whose finished file can be uploaded as it is: their upload failed or never
    /// happened, and what is asked for now is what that file was made from.
    ///
    /// The request is worked out the way <see cref="RunAsync"/> would route it - reel, whole clip
    /// cut by hand, join, or plain remux, joined or not - and compared with the signature recorded
    /// when the file was made. A joined file is reused only when exactly the clips in it are
    /// ticked again, joined; one clip of it, or the same clips plus another, is a different video.
    /// Only meaningful when the run uploads.
    /// </summary>
    public static IReadOnlyList<PendingUpload> Reusable(
        IReadOnlyList<ClipListing> highlights,
        IReadOnlyList<ClipListing> whole,
        bool join,
        AppSettings settings,
        ProcessedClipLog processed,
        HighlightWindowOptions windowOptions,
        Func<ClipListing, HighlightWindowOptions>? optionsFor = null,
        Func<ClipListing, ClipEdit>? editFor = null)
    {
        // Each ticked clip's expected signature, and the clips it would be joined with.
        var expected = new Dictionary<string, (string Signature, IReadOnlyList<ClipListing> Bucket)>(StringComparer.Ordinal);
        HighlightWindowOptions Options(ClipListing l) => optionsFor?.Invoke(l) ?? windowOptions;

        void Expect(IReadOnlyList<ClipListing> bucket, CutKind kind, bool cut)
        {
            bool joined = join && bucket.Count > 1;
            foreach (ClipListing l in bucket)
            {
                string signature = cut
                    ? CutSignature.Of(kind, joined, settings, Options(l), editFor?.Invoke(l))
                    : CutSignature.Of(kind, joined, settings);
                expected[l.Clip.Manifest.Id] = (signature, joined ? bucket : new[] { l });
            }
        }

        Expect(highlights, CutKind.Reel, cut: true);
        List<ClipListing> byHand = whole.Where(l => editFor?.Invoke(l).HasSections == true).ToList();
        List<ClipListing> cutWhole = byHand.Count > 0 && join ? whole.ToList() : byHand;
        Expect(cutWhole, CutKind.WholeCut, cut: true);
        List<ClipListing> plain = whole.Except(cutWhole).ToList();
        Expect(plain, join && plain.Count > 1 ? CutKind.Join : CutKind.Remux, cut: false);

        var reusable = new List<PendingUpload>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach ((string id, (string _, IReadOnlyList<ClipListing> bucket)) in expected)
        {
            if (PendingUpload.For(processed, id) is not { } pending || !seen.Add(pending.OutputPath)) continue;

            bool sameClips = pending.Entries.Select(e => e.Id).ToHashSet(StringComparer.Ordinal)
                .SetEquals(bucket.Select(l => l.Clip.Manifest.Id));
            bool sameCut = pending.Entries.All(e =>
                e.CutSignature is { Length: > 0 } made
                && expected.TryGetValue(e.Id, out var wanted)
                && wanted.Signature == made);

            if (sameClips && sameCut) reusable.Add(pending);
        }

        return reusable;
    }

    /// <summary>
    /// Runs the reels first, then the whole clips. Reels first because they are the slow part
    /// and the part most likely to be wanted: a run cancelled halfway has done that much.
    /// </summary>
    public static async Task<IReadOnlyList<ClipOutcome>> RunAsync(
        ClipBatchService batch,
        IReadOnlyList<ClipListing> highlights,
        IReadOnlyList<ClipListing> whole,
        bool join,
        AppSettings settings,
        ProcessedClipLog processed,
        HighlightWindowOptions windowOptions,
        IYouTubeUploader? youtube = null,
        IProgress<BatchProgress>? progress = null,
        CancellationToken ct = default,
        Func<ClipListing, HighlightWindowOptions>? optionsFor = null,
        Func<ClipListing, ClipEdit>? editFor = null)
    {
        var outcomes = new List<ClipOutcome>();

        // A clip whose finished file is still what is asked for is uploaded as it is, not cut
        // again. A file that turns out missing or changed is handed back and cut afresh below.
        if (settings.EnableYouTubeUpload && youtube is { IsAuthenticated: true })
        {
            IReadOnlyList<PendingUpload> reusable = Reusable(
                highlights, whole, join, settings, processed, windowOptions, optionsFor, editFor);

            if (reusable.Count > 0)
            {
                (IReadOnlyList<ClipOutcome> uploaded, IReadOnlyList<PendingUpload> refused) = await batch
                    .UploadExistingAsync(
                        reusable, settings, processed, youtube,
                        highlights.Concat(whole).ToDictionary(l => l.Clip.Manifest.Id, StringComparer.Ordinal),
                        progress, ct)
                    .ConfigureAwait(false);
                outcomes.AddRange(uploaded);

                var done = reusable.Except(refused)
                    .SelectMany(p => p.Entries.Select(e => e.Id))
                    .ToHashSet(StringComparer.Ordinal);
                highlights = highlights.Where(l => !done.Contains(l.Clip.Manifest.Id)).ToList();
                whole = whole.Where(l => !done.Contains(l.Clip.Manifest.Id)).ToList();
            }
        }

        if (highlights.Count > 0)
        {
            outcomes.AddRange(await batch
                .RunHighlightsAsync(highlights, settings, processed, windowOptions, join, youtube, progress, ct, optionsFor, editFor)
                .ConfigureAwait(false));
        }

        // Whole clips with sections marked by hand are cut by chunks, as reels are. Joined with
        // plain whole clips, every one of them goes that way, so the join is one video; a plain
        // clip cut by chunks keeps all of its chunks, which is up to three seconds more either
        // side than Steam's own trim.
        bool Edited(ClipListing l) => editFor?.Invoke(l).HasSections == true;
        List<ClipListing> byHand = whole.Where(Edited).ToList();

        if (byHand.Count > 0)
        {
            List<ClipListing> cut = join ? whole.ToList() : byHand;
            outcomes.AddRange(await batch
                .RunHighlightsAsync(cut, settings, processed, windowOptions, join, youtube, progress, ct,
                    optionsFor, editFor, wholeClips: true)
                .ConfigureAwait(false));
            whole = whole.Except(cut).ToList();
        }

        if (whole.Count > 0)
        {
            // Joining one clip is just remuxing it, and the stitch path would refuse it.
            outcomes.AddRange(join && whole.Count > 1
                ? await batch.RunStitchAsync(whole, settings, processed, youtube, progress, ct).ConfigureAwait(false)
                : await batch.RunAsync(whole, settings, processed, youtube, progress, ct).ConfigureAwait(false));
        }

        return outcomes;
    }
}
