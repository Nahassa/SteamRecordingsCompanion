using System.Globalization;
using System.Text.Json;

namespace SteamRecordingCompanion.Core.Timelines;

/// <summary>One entry from Steam's session timeline.</summary>
public sealed record TimelineEntry
{
    public required TimeSpan Time { get; init; }
    public required string Type { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string Icon { get; init; } = string.Empty;
    public TimeSpan Duration { get; init; }

    /// <summary>Steam's own view of how clippable this is: 3 for a multi-kill, 2 for a kill, 1 otherwise.</summary>
    public int PossibleClip { get; init; }

    /// <summary>
    /// The number on a "gamemode" entry. Measured: 1 while playing, 3 on leaving to the menu and
    /// 4 while loading. A phase Steam closes ends exactly on a 3.
    /// </summary>
    public int Mode { get; init; }

    /// <summary>Tags on a phase entry, keyed by group: "Map" -> "Nuke", "Mode" -> "Competitive".</summary>
    public IReadOnlyDictionary<string, string> Tags { get; init; } = new Dictionary<string, string>();

    public TimeSpan End => Time + Duration;
}

/// <summary>
/// A recording session's timeline, as Steam writes it beside the clips.
///
/// Times are offsets from the start of the session, which is what a clip's
/// <c>ClipManifest.StartInSession</c> indexes into. One timeline covers the whole session -
/// ninety minutes and several maps is normal - so it is only useful alongside a clip window.
/// </summary>
/// <summary>A stretch of a match being played. An open end means it ran to the end of the session.</summary>
public readonly record struct MatchSpan(TimeSpan Start, TimeSpan? End)
{
    public bool Contains(TimeSpan moment) => moment >= Start && (End is not { } end || moment <= end);
}

/// <summary>Where a round begins, and which round it is.</summary>
public readonly record struct RoundStart(TimeSpan At, int Number);

public sealed class SessionTimeline
{
    public IReadOnlyList<TimelineEntry> Entries { get; }

    public SessionTimeline(IReadOnlyList<TimelineEntry> entries)
    {
        Entries = entries.OrderBy(e => e.Time).ToList();
    }

    /// <summary>Where the last entry ends: how much of the session this timeline has seen.</summary>
    public TimeSpan End => Entries.Count == 0 ? TimeSpan.Zero : Entries.Max(e => e.End);

    /// <summary>Entries beginning inside the window.</summary>
    public IEnumerable<TimelineEntry> EntriesIn(TimeSpan start, TimeSpan end) =>
        Entries.Where(e => e.Time >= start && e.Time <= end);

    /// <summary>
    /// The value of a phase tag in force at a moment, e.g. "Map" or "Mode". Phases carry a
    /// duration, but a clip can sit after the last phase Steam wrote, so the most recent phase
    /// at or before the moment is used rather than requiring containment.
    /// </summary>
    public string? TagAt(TimeSpan moment, string group)
    {
        TimelineEntry? phase = Entries
            .Where(e => e.Type == "phase" && e.Time <= moment && e.Tags.ContainsKey(group))
            .LastOrDefault();

        return phase is null ? null : phase.Tags[group];
    }

    public string? MapAt(TimeSpan moment) => TagAt(moment, "Map");

    public string? ModeAt(TimeSpan moment) => TagAt(moment, "Mode");

    /// <summary>
    /// A tag describing a span: the one in force at its start, or else the first phase to begin
    /// inside it.
    ///
    /// The fallback matters for a clip of a whole map. Such a clip starts in warmup, before
    /// Steam opens the match's phase - on the Mirage sample the phase begins at 4:03 and the
    /// warmup kill is at 3:44 - so asking only about the first moment found no map at all.
    /// </summary>
    public string? TagDuring(TimeSpan start, TimeSpan end, string group) =>
        TagAt(start, group)
        ?? Entries
            .Where(e => e.Type == "phase" && e.Time > start && e.Time <= end && e.Tags.ContainsKey(group))
            .Select(e => e.Tags[group])
            .FirstOrDefault();

    public string? MapDuring(TimeSpan start, TimeSpan end) => TagDuring(start, end, "Map");

    public string? ModeDuring(TimeSpan start, TimeSpan end) => TagDuring(start, end, "Mode");

    /// <summary>
    /// Whether a moment falls inside a match, rather than in warmup or between matches.
    ///
    /// Steam opens a phase entry - tagged with the mode and map, with a duration - when a match
    /// begins, and nothing for warmup. A timeline with no phases at all says nothing either way,
    /// so every moment counts as in the match: a game that does not write phases must not lose
    /// all of its kills. A phase with no duration is still running and is treated as open-ended.
    /// </summary>
    public bool InMatch(TimeSpan moment)
    {
        IReadOnlyList<MatchSpan> spans = MatchSpans();
        return spans.Count == 0 || spans.Any(m => m.Contains(moment));
    }

    /// <summary>
    /// Where matches are on, oldest first: Steam's phases, plus play resumed after one closed.
    ///
    /// Steam closes a phase when you leave to the menu and does not open another when you
    /// reconnect to the same match. Measured on a Mirage session: the phase opened at 51:39 and
    /// closed 4:30 later with a gamemode 3, the game loaded back in, Steam wrote "Start of round
    /// 4" a second time and then rounds 5 to 23 with no phase at all. Reading the phase alone
    /// called those nineteen rounds warmup and dropped every kill in them.
    ///
    /// So a round that starts outside every phase, once some phase has opened, begins a resumed
    /// stretch. It runs until the game next leaves play (a gamemode other than 1) or the next
    /// phase opens, whichever is first. Warmup before a match has no rounds, so it stays out;
    /// a round left over from an earlier match started before its phase closed, so it does too.
    /// </summary>
    public IReadOnlyList<MatchSpan> MatchSpans()
    {
        var phases = Entries.Where(e => e.Type == "phase").ToList();
        var spans = phases
            .Select(e => new MatchSpan(e.Time, e.Duration > TimeSpan.Zero ? e.End : null))
            .ToList();
        if (phases.Count == 0) return spans;

        foreach (RoundStart round in RoundStarts())
        {
            if (round.At < phases[0].Time || spans.Any(m => m.Contains(round.At))) continue;

            TimeSpan? end = Entries
                .Where(e => e.Time > round.At &&
                            ((e.Type == "gamemode" && e.Mode != 1) || e.Type == "phase"))
                .Select(e => (TimeSpan?)e.Time)
                .FirstOrDefault();

            spans.Add(new MatchSpan(round.At, end));
        }

        spans.Sort((a, b) => a.Start.CompareTo(b.Start));
        return spans;
    }

    private const string RoundPrefix = "Start of round ";

    /// <summary>
    /// Where each round begins, oldest first.
    ///
    /// Needed because a clip is often longer than a round: the competitive rounds measured here
    /// run 97-106 seconds against a 120 second recording buffer, so a clip left at the full
    /// buffer usually spans a boundary. Cutting across one drags the round-end screen and the
    /// next round's buy time into the output.
    ///
    /// Deathmatch has no real rounds - one measured session reports five of them holding 117 and
    /// 302 kills - so callers must not assume this divides a session into comparable pieces.
    /// </summary>
    public IReadOnlyList<RoundStart> RoundStarts()
    {
        var starts = new List<RoundStart>();

        foreach (TimelineEntry entry in Entries)
        {
            if (entry.Type != "event") continue;
            if (!entry.Title.StartsWith(RoundPrefix, StringComparison.Ordinal)) continue;

            if (int.TryParse(
                    entry.Title[RoundPrefix.Length..], NumberStyles.Integer,
                    CultureInfo.InvariantCulture, out int number))
            {
                starts.Add(new RoundStart(entry.Time, number));
            }
        }

        starts.Sort((a, b) => a.At.CompareTo(b.At));
        return starts;
    }

    /// <summary>The round number in force at a moment, from the most recent "Start of round N".</summary>
    public int? RoundAt(TimeSpan moment)
    {
        int? number = null;

        foreach (RoundStart start in RoundStarts())
        {
            if (start.At > moment) break;
            number = start.Number;
        }

        return number;
    }

    public static SessionTimeline Parse(string json)
    {
        var entries = new List<TimelineEntry>();

        using JsonDocument document = JsonDocument.Parse(json);
        if (!document.RootElement.TryGetProperty("entries", out JsonElement entriesElement))
        {
            return new SessionTimeline(entries);
        }

        // Steam sometimes writes "entries" as an object keyed by index rather than an array;
        // TimelineFixer repairs that on disk, but reading has to tolerate both so a timeline
        // that has not been through the fixer still works.
        IEnumerable<JsonElement> items = entriesElement.ValueKind switch
        {
            JsonValueKind.Array => entriesElement.EnumerateArray(),
            JsonValueKind.Object => OrderedByNumericKey(entriesElement),
            _ => Enumerable.Empty<JsonElement>(),
        };

        foreach (JsonElement item in items)
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            entries.Add(ReadEntry(item));
        }

        return new SessionTimeline(entries);
    }

    public static SessionTimeline Load(string path) => Parse(File.ReadAllText(path));

    private static IEnumerable<JsonElement> OrderedByNumericKey(JsonElement obj)
    {
        // Keys are indices, so an ordinal sort yields 0, 1, 10, 11, 2 and scrambles the session.
        return obj.EnumerateObject()
            .OrderBy(p => long.TryParse(p.Name, NumberStyles.Integer, CultureInfo.InvariantCulture, out long n)
                ? n
                : long.MaxValue)
            .ThenBy(p => p.Name, StringComparer.Ordinal)
            .Select(p => p.Value);
    }

    private static TimelineEntry ReadEntry(JsonElement item)
    {
        var tags = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (item.TryGetProperty("tags", out JsonElement tagsElement) &&
            tagsElement.ValueKind == JsonValueKind.Array)
        {
            foreach (JsonElement tag in tagsElement.EnumerateArray())
            {
                string? group = ReadString(tag, "group");
                string? name = ReadString(tag, "name");
                if (!string.IsNullOrEmpty(group) && name is not null) tags[group] = name;
            }
        }

        return new TimelineEntry
        {
            Time = TimeSpan.FromMilliseconds(ReadLong(item, "time")),
            Duration = TimeSpan.FromMilliseconds(ReadLong(item, "duration")),
            Type = ReadString(item, "type") ?? string.Empty,
            Title = ReadString(item, "title") ?? string.Empty,
            Description = ReadString(item, "description") ?? string.Empty,
            Icon = ReadString(item, "icon") ?? string.Empty,
            PossibleClip = (int)ReadLong(item, "possible_clip"),
            Mode = (int)ReadLong(item, "mode"),
            Tags = tags,
        };
    }

    private static string? ReadString(JsonElement element, string name) =>
        element.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;

    /// <summary>
    /// Reads a number that Steam writes as a JSON string in some fields and a bare number in
    /// others: "time" and "duration" are quoted, "possible_clip" and "priority" are not.
    /// </summary>
    private static long ReadLong(JsonElement element, string name)
    {
        if (!element.TryGetProperty(name, out JsonElement value)) return 0;

        return value.ValueKind switch
        {
            JsonValueKind.Number => value.TryGetInt64(out long n) ? n : 0,
            JsonValueKind.String => long.TryParse(
                value.GetString(), NumberStyles.Integer, CultureInfo.InvariantCulture, out long s) ? s : 0,
            _ => 0,
        };
    }
}
