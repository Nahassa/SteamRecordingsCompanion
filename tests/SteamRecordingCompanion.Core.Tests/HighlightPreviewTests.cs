using SteamRecordingCompanion.Core.Execution;
using SteamRecordingCompanion.Core.Highlights;
using SteamRecordingCompanion.Core.Steam;
using SteamRecordingCompanion.Core.Timelines;
using Xunit;

namespace SteamRecordingCompanion.Core.Tests;

public class HighlightPreviewTests
{
    // Thirty seconds of footage starting 60s into the session: ten chunks.
    private static readonly ClipManifest Manifest = new()
    {
        TimelineFile = "timeline_1",
        SessionStart = new DateTimeOffset(2026, 12, 5, 20, 0, 0, TimeSpan.Zero),
        StartInSession = TimeSpan.FromSeconds(60),
        Duration = TimeSpan.FromSeconds(30),
    };

    private static SessionTimeline Timeline(params string[] extra) => SessionTimeline.Parse($$"""
        { "entries": [
          { "time": "50000", "type": "phase", "duration": "3600000",
            "tags": [ { "name": "Inferno", "group": "Map" } ] },
          { "time": "66000", "type": "event", "title": "You killed A", "description": "with the AK-47", "icon": "cs2_gun_kill" },
          { "time": "81000", "type": "event", "title": "You killed B", "description": "with the AK-47", "icon": "cs2_gun_kill" }
          {{string.Concat(extra.Select(e => "," + e))}}
        ] }
        """);

    [Fact]
    public void Shows_each_fight_and_keeps_the_chunks_around_it()
    {
        HighlightPreview preview = HighlightPreview.Build(Timeline(), Manifest, 10, new HighlightWindowOptions());

        Assert.Equal(30, preview.Length);
        Assert.Equal(2, preview.Fights.Count);
        Assert.All(preview.Fights, f => Assert.True(f.Kept));
        Assert.Equal(6, preview.Fights[0].Span.Start);
        Assert.Equal(21, preview.Fights[1].Span.Start);

        // Every kept run is whole chunks, and each fight sits inside one.
        Assert.All(preview.Runs, r => Assert.Equal(0, r.Span.Start % HighlightPreview.ChunkSeconds));
        Assert.All(preview.Fights, f => Assert.Contains(preview.Runs,
            r => r.Span.Start <= f.Span.Start && r.Span.End >= f.Span.End));
        Assert.True(preview.KeptSeconds < preview.Length);
    }

    [Fact]
    public void A_match_running_past_the_clip_is_clamped_to_it()
    {
        HighlightPreview preview = HighlightPreview.Build(Timeline(), Manifest, 10, new HighlightWindowOptions());

        PreviewSpan match = Assert.Single(preview.Matches);
        Assert.Equal(0, match.Start);
        Assert.Equal(30, match.End);
    }

    [Fact]
    public void Fights_in_a_round_short_of_the_minimum_are_shown_but_not_kept()
    {
        HighlightPreview preview = HighlightPreview.Build(
            Timeline(), Manifest, 10, new HighlightWindowOptions { MinimumKillsPerRound = 3 });

        Assert.Equal(2, preview.Fights.Count);
        Assert.All(preview.Fights, f => Assert.False(f.Kept));
        Assert.Empty(preview.Runs);
        Assert.Equal(0, preview.KeptFights);
    }

    [Fact]
    public void An_intro_and_outro_appear_as_their_own_runs()
    {
        HighlightPreview preview = HighlightPreview.Build(
            Timeline(), Manifest, 10,
            new HighlightWindowOptions { Intro = TimeSpan.FromSeconds(3), Outro = TimeSpan.FromSeconds(3) });

        Assert.Equal(RunKind.Intro, preview.Runs[0].Kind);
        Assert.Equal(0, preview.Runs[0].Span.Start);
        Assert.Equal(RunKind.Outro, preview.Runs[^1].Kind);
        Assert.Equal(30, preview.Runs[^1].Span.End);
    }

    [Fact]
    public void Warmup_kills_are_left_out_unless_asked_for()
    {
        // A kill at 62s, before a match that starts at 70s.
        SessionTimeline timeline = SessionTimeline.Parse("""
            { "entries": [
              { "time": "70000", "type": "phase", "duration": "3600000" },
              { "time": "62000", "type": "event", "title": "You killed A", "icon": "cs2_gun_kill" },
              { "time": "81000", "type": "event", "title": "You killed B", "icon": "cs2_gun_kill" }
            ] }
            """);

        Assert.Single(HighlightPreview.Build(timeline, Manifest, 10, new HighlightWindowOptions()).Fights);
        Assert.Equal(2, HighlightPreview.Build(
            timeline, Manifest, 10, new HighlightWindowOptions { IncludeWarmup = true }).Fights.Count);
    }
}

public class MixedRunDescribeTests
{
    [Theory]
    [InlineData(0, 0, false, "Nothing ticked")]
    [InlineData(1, 0, false, "Make 1 reel")]
    [InlineData(2, 0, false, "Make 2 reels")]
    [InlineData(2, 0, true, "Join 2 clips into one reel")]
    [InlineData(1, 0, true, "Make 1 reel")]
    [InlineData(0, 1, false, "Remux 1 clip")]
    [InlineData(0, 3, true, "Join 3 clips into one video")]
    [InlineData(0, 1, true, "Remux 1 clip")]
    [InlineData(2, 1, false, "Make 2 reels, remux 1 clip")]
    [InlineData(2, 3, true, "Join 2 clips into one reel, join 3 clips into one video")]
    public void Says_what_the_run_will_do(int highlights, int whole, bool join, string expected) =>
        Assert.Equal(expected, MixedRun.Describe(highlights, whole, join));

    [Theory]
    [InlineData(0, 0, 1, "Upload 1 finished video")]
    [InlineData(0, 0, 2, "Upload 2 finished videos")]
    [InlineData(1, 0, 1, "Upload 1 finished video, make 1 reel")]
    [InlineData(1, 2, 1, "Upload 1 finished video, make 1 reel, remux 2 clips")]
    public void Says_when_finished_files_go_up_as_they_are(int highlights, int whole, int finished, string expected) =>
        Assert.Equal(expected, MixedRun.Describe(highlights, whole, join: false, finished));
}
