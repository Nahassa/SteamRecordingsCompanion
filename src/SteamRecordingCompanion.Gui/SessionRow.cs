using System.Globalization;
using SteamRecordingCompanion.Core.Sessions;

namespace SteamRecordingCompanion.Gui;

/// <summary>One recording session as the session view draws it: when, what was played, and its clips.</summary>
public sealed class SessionRow
{
    public required RecordingSession Session { get; init; }

    /// <summary>The session's clips as the other views' rows, so ticks and selection are shared.</summary>
    public required IReadOnlyList<ClipRow> Clips { get; init; }

    public string Day => Session.Start.ToLocalTime().ToString("ddd d MMM", CultureInfo.CurrentCulture);

    public string Time => Session.Start.ToLocalTime().ToString("t", CultureInfo.CurrentCulture);

    /// <summary>Game and how long the session ran, as far as the timeline has seen it.</summary>
    public string Detail => $"{Session.GameName}  ·  {SessionClock(Session.Length)}";

    /// <summary>
    /// Kills and deaths across the session's matches, or across all of it when it has none.
    /// Left out with a single match, whose own line already says the same.
    /// </summary>
    public string Totals =>
        Session.Matches.Count == 1 || Session.Kills + Session.Deaths == 0
            ? string.Empty
            : $"{Session.Kills} K  /  {Session.Deaths} D";

    public IReadOnlyList<MatchLine> Matches => Session.Matches.Select(m => new MatchLine(m)).ToList();

    public bool HasMatches => Session.Matches.Count > 0;

    public string ClipCount => Clips.Count == 1 ? "1 clip" : $"{Clips.Count} clips";

    internal static string SessionClock(TimeSpan length) =>
        length.TotalHours >= 1
            ? $"{(int)length.TotalHours}:{length.Minutes:00}:{length.Seconds:00}"
            : $"{length.Minutes}:{length.Seconds:00}";
}

/// <summary>One match in a session row.</summary>
public sealed class MatchLine(MatchSummary match)
{
    public string Map => match.Map ?? "Unknown map";

    public string Detail
    {
        get
        {
            var parts = new List<string>();
            if (match.Mode is { Length: > 0 } mode) parts.Add(mode);
            if (match.Rounds > 0) parts.Add(match.Rounds == 1 ? "1 round" : $"{match.Rounds} rounds");
            parts.Add(SessionRow.SessionClock(match.Length));
            return string.Join("  ·  ", parts);
        }
    }

    public string KillsDeaths => $"{match.Kills} K  /  {match.Deaths} D";
}
