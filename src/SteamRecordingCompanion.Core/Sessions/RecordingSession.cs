using SteamRecordingCompanion.Core.Execution;
using SteamRecordingCompanion.Core.Highlights;
using SteamRecordingCompanion.Core.Timelines;

namespace SteamRecordingCompanion.Core.Sessions;

/// <summary>One match inside a recording session, as the session view summarises it.</summary>
public sealed record MatchSummary
{
    public required TimeSpan Start { get; init; }
    public required TimeSpan End { get; init; }
    public string? Map { get; init; }
    public string? Mode { get; init; }

    /// <summary>The highest round number Steam wrote during the match; 0 when it wrote none.</summary>
    public int Rounds { get; init; }

    public int Kills { get; init; }
    public int Deaths { get; init; }

    public TimeSpan Length => End - Start;
}

/// <summary>
/// One Steam recording session - everything recorded between starting a game and closing it -
/// with the clips saved from it and what the timeline says happened.
///
/// Steam's background recording is one continuous buffer per session and does not divide it
/// into matches, so neither does this: a session is one row, and its matches are a summary
/// read from the timeline's phases and rounds.
/// </summary>
public sealed record RecordingSession
{
    /// <summary>Identifies the session: the timeline file Steam named for it.</summary>
    public required string Key { get; init; }

    public required int AppId { get; init; }
    public required string GameName { get; init; }
    public required DateTimeOffset Start { get; init; }

    /// <summary>How much of the session is known: to the end of the timeline or the last clip.</summary>
    public required TimeSpan Length { get; init; }

    public required IReadOnlyList<MatchSummary> Matches { get; init; }

    /// <summary>The clips saved from this session, in the order they were recorded.</summary>
    public required IReadOnlyList<ClipListing> Clips { get; init; }

    /// <summary>Kills across the session: in its matches, or everywhere when it has none.</summary>
    public int Kills { get; init; }

    public int Deaths { get; init; }

    /// <summary>
    /// Groups clips by the session they came from, newest session first.
    ///
    /// Every clip carries a copy of its session's timeline as it stood when the clip was saved,
    /// so a later clip's copy holds more. The longest copy is the one read.
    /// </summary>
    public static IReadOnlyList<RecordingSession> Group(
        IEnumerable<ClipListing> clips, Func<string, SessionTimeline?>? load = null)
    {
        load ??= TryLoad;

        return clips
            .GroupBy(KeyOf, StringComparer.OrdinalIgnoreCase)
            .Select(group => Build(group.Key, group.ToList(), load))
            .OrderByDescending(s => s.Start)
            .ToList();
    }

    /// <summary>The session a clip belongs to.</summary>
    public static string KeyOf(ClipListing listing) =>
        listing.Clip.Manifest.TimelineFile is { Length: > 0 } file
            ? file
            : $"{listing.Clip.Manifest.AppId}@{listing.Clip.Manifest.SessionStart.ToUnixTimeSeconds()}";

    private static RecordingSession Build(string key, List<ClipListing> clips, Func<string, SessionTimeline?> load)
    {
        clips.Sort((a, b) => a.Clip.Manifest.StartInSession.CompareTo(b.Clip.Manifest.StartInSession));
        ClipListing first = clips[0];

        SessionTimeline? timeline = clips
            .Select(c => c.Clip.TimelinePath)
            .Where(p => p is not null)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(p => load(p!))
            .Where(t => t is not null)
            .OrderByDescending(t => t!.Entries.Count)
            .FirstOrDefault();

        TimeSpan lastClip = clips.Max(c => c.Clip.Manifest.EndInSession);
        IReadOnlyList<MatchSummary> matches = timeline is null ? Array.Empty<MatchSummary>() : MatchesIn(timeline);

        int kills = 0, deaths = 0;
        if (matches.Count > 0)
        {
            kills = matches.Sum(m => m.Kills);
            deaths = matches.Sum(m => m.Deaths);
        }
        else if (timeline is not null)
        {
            kills = HighlightSelector.KillCount(timeline, TimeSpan.Zero, TimeSpan.MaxValue);
            deaths = HighlightSelector.Deaths(timeline, TimeSpan.Zero, TimeSpan.MaxValue).Count;
        }

        return new RecordingSession
        {
            Key = key,
            AppId = first.Clip.Manifest.AppId,
            GameName = first.GameName,
            Start = first.Clip.Manifest.SessionStart,
            Length = timeline is null || timeline.End < lastClip ? lastClip : timeline.End,
            Matches = matches,
            Clips = clips,
            Kills = kills,
            Deaths = deaths,
        };
    }

    /// <summary>How close two pieces on the same map must be to count as a restart of one match.</summary>
    public static readonly TimeSpan RestartGap = TimeSpan.FromSeconds(10);

    /// <summary>
    /// The matches in a session, oldest first.
    ///
    /// Built from <see cref="SessionTimeline.MatchSpans"/>, which can break one match into
    /// pieces: Steam reopens a phase after a restart in round 1, and opens none at all when the
    /// player leaves and rejoins. A piece on the same map and mode joins the match before it
    /// when it starts where the last one ended (a restart) or no round 1 starts inside it (a
    /// rejoin). A round 1 after a gap is a new match on the same map.
    /// </summary>
    public static IReadOnlyList<MatchSummary> MatchesIn(SessionTimeline timeline)
    {
        IReadOnlyList<MatchSpan> spans = timeline.MatchSpans();
        if (spans.Count == 0) return Array.Empty<MatchSummary>();

        IReadOnlyList<RoundStart> rounds = timeline.RoundStarts();
        TimeSpan sessionEnd = timeline.End;
        var pieces = new List<(TimeSpan Start, TimeSpan End, string? Map, string? Mode)>();

        foreach (MatchSpan span in spans)
        {
            TimeSpan end = span.End ?? sessionEnd;
            if (end < span.Start) end = span.Start;
            string? map = timeline.MapDuring(span.Start, end);
            string? mode = timeline.ModeDuring(span.Start, end);

            if (pieces.Count > 0)
            {
                var last = pieces[^1];
                RoundStart? firstRound = rounds.Where(r => r.At >= span.Start && r.At <= end)
                    .Select(r => (RoundStart?)r).FirstOrDefault();
                bool sameGame = string.Equals(last.Map, map, StringComparison.OrdinalIgnoreCase)
                    && string.Equals(last.Mode, mode, StringComparison.OrdinalIgnoreCase);

                // Contiguous is the restart after warmup: measured on Inferno, a 65 second phase
                // holding round 1 closed at 4:44.013 and the real match opened on the same
                // millisecond, at round 1 again.
                bool contiguous = span.Start - last.End <= RestartGap;
                if (sameGame && (contiguous || firstRound is not { Number: 1 }))
                {
                    pieces[^1] = (last.Start, end > last.End ? end : last.End, last.Map, last.Mode);
                    continue;
                }
            }

            pieces.Add((span.Start, end, map, mode));
        }

        return pieces
            .Select(p => new MatchSummary
            {
                Start = p.Start,
                End = p.End,
                Map = p.Map,
                Mode = p.Mode,
                Rounds = rounds.Where(r => r.At >= p.Start && r.At <= p.End).Select(r => r.Number).DefaultIfEmpty(0).Max(),
                Kills = HighlightSelector.KillCount(timeline, p.Start, p.End),
                Deaths = HighlightSelector.Deaths(timeline, p.Start, p.End).Count,
            })
            .ToList();
    }

    private static SessionTimeline? TryLoad(string path)
    {
        try
        {
            return SessionTimeline.Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            return null;
        }
    }
}
