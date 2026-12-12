using SteamRecordingCompanion.Core.Configuration;
using SteamRecordingCompanion.Core.Execution;
using SteamRecordingCompanion.Core.Sessions;
using SteamRecordingCompanion.Core.Steam;
using SteamRecordingCompanion.Core.Timelines;
using Xunit;

namespace SteamRecordingCompanion.Core.Tests;

public sealed class SessionTests
{
    private static string Fixture(string clip) =>
        Directory.GetFiles(Path.Combine(AppContext.BaseDirectory, "Fixtures", clip, "timelines"))[0];

    private static TimeSpan At(int minutes, int seconds, int ms) => new(0, 0, minutes, seconds, ms);

    [Fact]
    public void The_rejoined_mirage_session_holds_two_matches_with_their_rounds_kills_and_deaths()
    {
        SessionTimeline timeline = SessionTimeline.Load(Fixture("clip_730_20261207_211904"));

        IReadOnlyList<MatchSummary> matches = RecordingSession.MatchesIn(timeline);

        // Inferno: a 65 second phase, then the real match opening on the same millisecond at
        // round 1 again - one match restarted after warmup, not two.
        Assert.Equal(2, matches.Count);
        MatchSummary inferno = matches[0];
        Assert.Equal(("Inferno", "Competitive"), (inferno.Map, inferno.Mode));
        Assert.Equal(At(3, 38, 342), inferno.Start);
        Assert.Equal(At(44, 7, 37), inferno.End);
        Assert.Equal((23, 11, 15), (inferno.Rounds, inferno.Kills, inferno.Deaths));

        // Mirage: left in round 4 and rejoined with no new phase, still one match to the end.
        MatchSummary mirage = matches[1];
        Assert.Equal("Mirage", mirage.Map);
        Assert.Equal(At(51, 38, 931), mirage.Start);
        Assert.Equal(timeline.End, mirage.End);
        Assert.Equal((23, 15, 15), (mirage.Rounds, mirage.Kills, mirage.Deaths));
    }

    [Fact]
    public void A_second_match_on_the_same_map_after_a_gap_is_a_new_match()
    {
        static TimelineEntry Phase(int minute, int length) => new()
        {
            Time = TimeSpan.FromMinutes(minute), Duration = TimeSpan.FromMinutes(length), Type = "phase",
            Tags = new Dictionary<string, string> { ["Map"] = "Nuke", ["Mode"] = "Premier" },
        };
        static TimelineEntry Round(int minute, int number) => new()
        {
            Time = TimeSpan.FromMinutes(minute), Type = "event", Title = $"Start of round {number}",
        };

        var timeline = new SessionTimeline(new[]
        {
            Phase(1, 30), Round(2, 1), Round(20, 12),
            Phase(40, 30), Round(41, 1), Round(50, 6),
        });

        IReadOnlyList<MatchSummary> matches = RecordingSession.MatchesIn(timeline);

        Assert.Equal(new[] { 12, 6 }, matches.Select(m => m.Rounds));
    }

    [Fact]
    public void A_session_without_phases_has_no_matches_but_still_counts_its_kills()
    {
        SessionTimeline timeline = SessionTimeline.Load(Fixture("clip_730_20261204_170544"));

        Assert.Empty(RecordingSession.MatchesIn(timeline));

        RecordingSession session = Assert.Single(RecordingSession.Group(
            new[] { Listing("clip_730_20261204_170544", TimeSpan.FromSeconds(200), "a") },
            _ => timeline));
        Assert.Equal(5, session.Kills);
        Assert.Empty(session.Matches);
    }

    [Fact]
    public void Clips_group_by_session_newest_session_first_clips_in_recorded_order_from_the_longest_timeline()
    {
        ClipListing early = Listing("clip_730_20261207_211904", TimeSpan.FromMinutes(10), "early");
        ClipListing late = Listing("clip_730_20261207_211904", TimeSpan.FromMinutes(40), "late");
        ClipListing older = Listing("clip_730_20261204_170544", TimeSpan.FromMinutes(1), "older");

        var full = SessionTimeline.Load(Fixture("clip_730_20261207_211904"));
        var partial = new SessionTimeline(full.Entries.Where(e => e.Time < TimeSpan.FromMinutes(20)).ToList());
        var dec4 = SessionTimeline.Load(Fixture("clip_730_20261204_170544"));
        SessionTimeline? Load(string path) =>
            path.EndsWith("early", StringComparison.Ordinal) ? partial
            : path.EndsWith("late", StringComparison.Ordinal) ? full
            : dec4;

        IReadOnlyList<RecordingSession> sessions = RecordingSession.Group(new[] { late, older, early }, Load);

        Assert.Equal(2, sessions.Count);
        RecordingSession newest = sessions[0];
        Assert.Equal(new[] { "early", "late" }, newest.Clips.Select(c => c.SuggestedName));
        Assert.Equal(2, newest.Matches.Count);
        Assert.Equal(full.End, newest.Length);
        Assert.Equal(26, newest.Kills);
        Assert.Same(older, Assert.Single(sessions[1].Clips));
        Assert.True(newest.Start > sessions[1].Start);
    }

    /// <summary>A listing of a real clip.pb, moved to another point in its session.</summary>
    private static ClipListing Listing(string clip, TimeSpan start, string name)
    {
        string folder = Path.Combine(AppContext.BaseDirectory, "Fixtures", clip);
        ClipManifest manifest = ClipManifest.Load(Path.Combine(folder, "clip.pb"))! with { StartInSession = start };
        return new ClipListing
        {
            Clip = new ClipFolder
            {
                Path = folder,
                Manifest = manifest,
                TimelinePath = Path.Combine(folder, "timelines", name),
                VideoPath = folder,
            },
            State = ClipState.New,
            SuggestedName = name,
            GameName = "CS2",
        };
    }
}
