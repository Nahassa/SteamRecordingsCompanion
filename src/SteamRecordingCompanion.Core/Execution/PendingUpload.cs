using SteamRecordingCompanion.Core.Configuration;

namespace SteamRecordingCompanion.Core.Execution;

/// <summary>
/// A finished output whose upload is still owed, with every clip it holds: one for a clip on its
/// own, several for a join. A join is uploaded once and marks all of them.
/// </summary>
public sealed record PendingUpload(string OutputPath, IReadOnlyList<ProcessedClip> Entries)
{
    public ProcessedClip First => Entries[0];

    /// <summary>The earliest recording in it, which is when its footage begins.</summary>
    public DateTimeOffset? RecordedAt => Entries.Min(e => e.RecordedAt);

    /// <summary>
    /// Every output in the log that was made and not uploaded, oldest first. An output counts
    /// only when every clip recorded against it is waiting: a join that one clip has since been
    /// re-cut out of is no longer the file those clips point to.
    /// </summary>
    public static IReadOnlyList<PendingUpload> All(ProcessedClipLog processed) =>
        processed.PendingUpload()
            .Where(e => e.OutputPath.Length > 0)
            .Select(e => e.OutputPath)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(path => new PendingUpload(path, processed.SharingOutput(path)))
            .Where(p => p.Entries.Count > 0 && p.Entries.All(e => e.State == ClipState.Remuxed))
            .ToList();

    /// <summary>The pending output a clip belongs to, or null when it has none.</summary>
    public static PendingUpload? For(ProcessedClipLog processed, string id) =>
        processed.Find(id) is { State: ClipState.Remuxed, OutputPath.Length: > 0 } entry
            ? All(processed).FirstOrDefault(p =>
                string.Equals(p.OutputPath, entry.OutputPath, StringComparison.OrdinalIgnoreCase))
            : null;
}
