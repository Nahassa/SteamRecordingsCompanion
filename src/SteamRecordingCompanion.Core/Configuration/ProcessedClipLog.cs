using System.Text.Json;
using System.Text.Json.Serialization;

namespace SteamRecordingCompanion.Core.Configuration;

/// <summary>How far through the pipeline a clip has got.</summary>
public enum ClipState
{
    /// <summary>Never handled.</summary>
    New,

    /// <summary>Remuxed, but not on YouTube. The state an upload-only run works from.</summary>
    Remuxed,

    /// <summary>Remuxed and uploaded. Nothing left to do.</summary>
    Uploaded,
}

/// <summary>One clip the tool has already handled.</summary>
public sealed record ProcessedClip
{
    /// <summary>The clip's content identity. See ClipManifest.Id.</summary>
    public required string Id { get; init; }

    /// <summary>Folder it came from, recorded so the log is legible to a human reading it.</summary>
    public string ClipFolder { get; init; } = string.Empty;

    /// <summary>Title used, so a duplicate report can say what the clip was.</summary>
    public string Title { get; init; } = string.Empty;

    /// <summary>
    /// Where the remuxed file was written. This is what lets a later run upload a clip that was
    /// remuxed while upload was off, without remuxing it a second time.
    /// </summary>
    public string OutputPath { get; init; } = string.Empty;

    /// <summary>When the clip was recorded, so an upload-only run can still set the recording date.</summary>
    public DateTimeOffset? RecordedAt { get; init; }

    public DateTimeOffset? RemuxedAt { get; init; }
    public DateTimeOffset? UploadedAt { get; init; }

    /// <summary>
    /// Whether the output was cut down to the clip's fights rather than being the whole clip.
    /// Absent from logs written before the cut existed, which deserialise as false - honest
    /// enough, since those runs were whole clips.
    /// </summary>
    public bool CutToHighlights { get; init; }

    /// <summary>Set once the clip reached YouTube, so the log doubles as a record of what is up there.</summary>
    public string? YouTubeVideoId { get; init; }

    /// <summary>
    /// MD5 of the output's video stream, taken when it was written and verified. Proves later
    /// that the file on disk is still the one checked against the clip, before the clip is
    /// deleted. Absent from runs before it was recorded.
    /// </summary>
    public string? OutputVideoMd5 { get; init; }

    /// <summary>The clip folder's size, less clip.pb, when it was processed: a folder changed since is not deleted.</summary>
    public long? SourceBytes { get; init; }

    /// <summary>When the clip folder was moved to the Recycle Bin by this app.</summary>
    public DateTimeOffset? SourceDeletedAt { get; init; }

    /// <summary>
    /// The YouTube description worked out when the output was made, chapters included. An
    /// upload that failed is retried with exactly this, because the chapters come from the
    /// cut's parts, which exist only while the cut is being made. Absent from older entries.
    /// </summary>
    public string? Description { get; init; }

    /// <summary>
    /// What was asked for when the output was made: see <see cref="Execution.CutSignature"/>. A
    /// run that asks for the same again uploads the existing file instead of cutting it anew.
    /// </summary>
    public string? CutSignature { get; init; }

    /// <summary>Why the last upload of this output failed, until one succeeds.</summary>
    public string? UploadError { get; init; }

    public DateTimeOffset? UploadFailedAt { get; init; }

    public ClipState State =>
        UploadedAt is not null ? ClipState.Uploaded
        : RemuxedAt is not null ? ClipState.Remuxed
        : ClipState.New;
}

/// <summary>
/// Remembers which clips have already been processed, so Steam's own clip list can be left
/// alone. Without this the only way to avoid uploading the same highlight twice is to delete
/// clips inside Steam, which throws away the source to protect the destination.
///
/// Remux and upload are recorded separately on purpose. A clip that was remuxed while upload
/// was switched off is not "done" for a later run that does upload, and treating it as done
/// would silently skip a video the user does want on YouTube.
/// </summary>
public sealed class ProcessedClipLog
{
    private readonly Dictionary<string, ProcessedClip> _entries;

    /// <summary>
    /// Where this log came from, so <see cref="Save"/> puts it back there.
    ///
    /// Without this a log loaded from one file saved itself to the default one, which is fine in
    /// the app - it only ever uses the default - and wrong anywhere else.
    /// </summary>
    private readonly string? _path;

    public ProcessedClipLog() : this(Array.Empty<ProcessedClip>()) { }

    public ProcessedClipLog(IEnumerable<ProcessedClip> entries, string? path = null)
    {
        _path = path;

        _entries = entries
            .Where(e => !string.IsNullOrWhiteSpace(e.Id))
            .GroupBy(e => e.Id, StringComparer.Ordinal)
            .ToDictionary(g => g.Key, g => g.Last(), StringComparer.Ordinal);
    }

    public int Count => _entries.Count;

    public IReadOnlyCollection<ProcessedClip> Entries => _entries.Values;

    public ProcessedClip? Find(string id) =>
        _entries.TryGetValue(id, out ProcessedClip? entry) ? entry : null;

    /// <summary>
    /// Whether a clip can be skipped this run. When uploading, only a clip that actually
    /// reached YouTube counts; otherwise a successful remux is enough.
    /// </summary>
    public bool ShouldSkip(string id, bool uploadEnabled)
    {
        ProcessedClip? entry = Find(id);
        if (entry is null) return false;

        return uploadEnabled ? entry.UploadedAt is not null : entry.RemuxedAt is not null;
    }

    /// <summary>State for any clip, including ones never seen before.</summary>
    public ClipState StateOf(string id) => Find(id)?.State ?? ClipState.New;

    /// <summary>
    /// Clips remuxed but not yet uploaded, oldest first. This is what an upload-only run works
    /// from: the file already exists, so the remux does not have to happen again.
    /// </summary>
    public IReadOnlyList<ProcessedClip> PendingUpload() =>
        _entries.Values
            .Where(e => e.State == ClipState.Remuxed)
            .OrderBy(e => e.RemuxedAt ?? DateTimeOffset.MinValue)
            .ToList();

    public void MarkRemuxed(
        string id, string clipFolder, string title,
        string outputPath = "", DateTimeOffset? recordedAt = null, bool cutToHighlights = false,
        string? outputVideoMd5 = null, long? sourceBytes = null,
        string? description = null, string? cutSignature = null)
    {
        ProcessedClip existing = Find(id) ?? new ProcessedClip { Id = id };
        _entries[id] = existing with
        {
            ClipFolder = clipFolder,
            Title = title,
            OutputPath = outputPath,
            RecordedAt = recordedAt ?? existing.RecordedAt,
            RemuxedAt = DateTimeOffset.UtcNow,
            CutToHighlights = cutToHighlights,
            OutputVideoMd5 = outputVideoMd5,
            SourceBytes = sourceBytes,
            SourceDeletedAt = null,
            Description = description,
            CutSignature = cutSignature,
            UploadError = null,
            UploadFailedAt = null,
        };
    }

    /// <summary>Records why an upload failed. The output stays recorded as made, waiting for a retry.</summary>
    public void MarkUploadFailed(string id, string reason)
    {
        if (Find(id) is { } existing)
            _entries[id] = existing with { UploadError = reason, UploadFailedAt = DateTimeOffset.UtcNow };
    }

    /// <summary>Every entry written to the same output: one for a single clip, several for a join.</summary>
    public IReadOnlyList<ProcessedClip> SharingOutput(string outputPath) =>
        outputPath.Length == 0
            ? Array.Empty<ProcessedClip>()
            : _entries.Values
                .Where(e => string.Equals(e.OutputPath, outputPath, StringComparison.OrdinalIgnoreCase))
                .OrderBy(e => e.RecordedAt ?? DateTimeOffset.MinValue)
                .ToList();

    /// <summary>
    /// Follows an output that was moved - into "uploaded" after an upload - so the log keeps
    /// pointing at the file. Every clip joined into it moves with it.
    /// </summary>
    public void MoveOutput(string from, string to)
    {
        foreach (ProcessedClip entry in _entries.Values.ToList())
        {
            if (string.Equals(entry.OutputPath, from, StringComparison.OrdinalIgnoreCase))
                _entries[entry.Id] = entry with { OutputPath = to };
        }
    }

    public void MarkSourceDeleted(string id)
    {
        if (Find(id) is { } existing) _entries[id] = existing with { SourceDeletedAt = DateTimeOffset.UtcNow };
    }

    public void MarkUploaded(string id, string? youTubeVideoId)
    {
        ProcessedClip existing = Find(id) ?? new ProcessedClip { Id = id };
        _entries[id] = existing with
        {
            UploadedAt = DateTimeOffset.UtcNow,
            YouTubeVideoId = youTubeVideoId,
            UploadError = null,
            UploadFailedAt = null,
        };
    }

    /// <summary>Drops an entry so the clip is processed again. Returns false if it was not present.</summary>
    public bool Forget(string id) => _entries.Remove(id);

    public void Clear() => _entries.Clear();

    private static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    /// <summary>
    /// Loads the log, falling back to an empty one. Never throws: a log that cannot be read is
    /// a reason to redo work, not to refuse to run.
    /// </summary>
    public static ProcessedClipLog Load(string? path = null, Action<string>? onError = null)
    {
        path ??= AppPaths.ProcessedClipsFile;

        try
        {
            if (!File.Exists(path)) return new ProcessedClipLog(Array.Empty<ProcessedClip>(), path);

            List<ProcessedClip>? entries =
                JsonSerializer.Deserialize<List<ProcessedClip>>(File.ReadAllText(path), Options);
            return new ProcessedClipLog(entries ?? new List<ProcessedClip>(), path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException)
        {
            onError?.Invoke($"Could not read the processed-clip log ({ex.Message}); starting empty.");
            return new ProcessedClipLog();
        }
    }

    /// <summary>
    /// Writes the log through a temporary file and renames over the original. A crash midway
    /// through a direct write would leave truncated JSON, and a log that fails to parse means
    /// every clip already uploaded looks new again.
    /// </summary>
    public void Save(string? path = null, Action<string>? onError = null)
    {
        path ??= _path ?? AppPaths.ProcessedClipsFile;

        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path) ?? AppPaths.DataDirectory);

            string temporary = path + ".tmp";
            List<ProcessedClip> ordered = _entries.Values
                .OrderBy(e => e.RemuxedAt ?? e.UploadedAt ?? DateTimeOffset.MinValue)
                .ToList();

            File.WriteAllText(temporary, JsonSerializer.Serialize(ordered, Options));
            File.Move(temporary, path, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            onError?.Invoke($"Could not save the processed-clip log: {ex.Message}");
        }
    }
}
