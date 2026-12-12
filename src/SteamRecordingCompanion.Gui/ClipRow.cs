using System.ComponentModel;
using System.Runtime.CompilerServices;
using Avalonia.Media.Imaging;
using SteamRecordingCompanion.Core.Configuration;
using SteamRecordingCompanion.Core.Execution;
using SteamRecordingCompanion.Core.Probing;

namespace SteamRecordingCompanion.Gui;

/// <summary>
/// One clip in the list. The tick, the mode and the name live here rather than on the list's
/// items, so a row hidden by a filter and brought back keeps all three.
/// </summary>
public sealed class ClipRow : INotifyPropertyChanged
{
    public required string Path { get; init; }

    /// <summary>
    /// Set when the row came from one of Steam's clip folders rather than an exported file.
    /// Settable because renaming a clip replaces it.
    /// </summary>
    public ClipListing? Listing
    {
        get => _listing;
        set { _listing = value; Raise(); Raise(nameof(IsRenamed)); }
    }

    /// <summary>Probed lazily, the first time an exported file is selected.</summary>
    public SourceMedia? Media { get; set; }

    public bool IsSteamClip => Listing is not null;

    public bool IsRenamed => Listing?.IsRenamed == true;

    public ClipStatus Status => Listing?.Status ?? ClipStatus.New;

    /// <summary>Already remuxed or uploaded, so the row is dimmed and never ticked for you.</summary>
    public bool IsProcessed => Listing is not null && Listing.State != ClipState.New;

    public double RowOpacity => IsProcessed ? 0.55 : 1.0;

    public bool ShowNew => Status.Untouched && !IsProcessed;
    public bool ShowRemuxed => Status.Remuxed && !Status.CutToHighlights;
    public bool ShowReel => Status.CutToHighlights;
    public bool ShowUploaded => Status.Uploaded;
    public bool ShowPending => Status.PendingUpload;

    /// <summary>What the Pending upload badge says on hover: why, when the last attempt failed.</summary>
    public string PendingTip => Status.UploadError is { Length: > 0 } error
        ? $"Upload failed: {error}\nRun uploads the finished file; nothing is cut again."
        : "Made, not uploaded yet. Run with Upload on uploads the finished file.";
    public bool ShowMissing => Status.OutputMissing;

    /// <summary>Sections marked or dropped by hand, so the row says its output is not the automatic one.</summary>
    public bool IsEdited
    {
        get => _edited;
        set { if (_edited == value) return; _edited = value; Raise(); }
    }

    private bool _edited;

    /// <summary>Recorded, for exported files the file's write time.</summary>
    public required DateTimeOffset RecordedAt { get; init; }

    /// <summary>
    /// The clip the right panel shows. The ListBox knows this for the grid and the list; the
    /// session view draws its own tiles and needs it on the row.
    /// </summary>
    public bool IsSelected
    {
        get => _selected;
        set { if (_selected == value) return; _selected = value; Raise(); }
    }

    private bool _selected;

    public bool IsChecked
    {
        get => _checked;
        set { if (_checked == value) return; _checked = value; Raise(); }
    }

    /// <summary>
    /// What this clip becomes. Per clip, so one run can cut a whole-map clip into a reel and
    /// remux a short clip of one moment as it is. Exported files are always whole: the kill
    /// times come from a Steam clip's timeline, which an export does not carry.
    /// </summary>
    public ClipMode Mode
    {
        get => IsSteamClip ? _mode : ClipMode.Whole;
        set
        {
            if (_mode == value) return;
            _mode = value;
            Raise();
            Raise(nameof(IsHighlights));
            Raise(nameof(IsWhole));
            Raise(nameof(ModeText));
        }
    }

    /// <summary>
    /// The two halves of the row's switch bind to these. Only switching one on changes the mode:
    /// the radio group switching the other half off must not undo it.
    /// </summary>
    public bool IsHighlights
    {
        get => Mode == ClipMode.Highlights;
        set { if (value) Mode = ClipMode.Highlights; }
    }

    public bool IsWhole
    {
        get => Mode == ClipMode.Whole;
        set { if (value) Mode = ClipMode.Whole; }
    }

    public string ModeText => Mode == ClipMode.Highlights ? "Highlights" : "Whole clip";

    /// <summary>Trimmed in Steam, unedited, or a whole match. Decides how a reel of it is cut.</summary>
    public SteamRecordingCompanion.Core.Highlights.ClipLength Length { get; init; }

    /// <summary>The name the output will be given, which is also what a rename edits.</summary>
    public string Name
    {
        get => _name;
        set { if (_name == value) return; _name = value; Raise(); }
    }

    /// <summary>The line under the name: map, mode, what happened, when and how long.</summary>
    public string Detail
    {
        get => _detail;
        set { if (_detail == value) return; _detail = value; Raise(); }
    }

    public string LengthText { get; init; } = string.Empty;

    public Bitmap? Thumbnail
    {
        get => _thumbnail;
        set { _thumbnail = value; Raise(); }
    }

    /// <summary>Re-reads everything derived from the listing after it was replaced.</summary>
    public void RefreshStatus()
    {
        foreach (string name in new[]
                 {
                     nameof(Status), nameof(IsProcessed), nameof(RowOpacity), nameof(ShowNew),
                     nameof(ShowRemuxed), nameof(ShowReel), nameof(ShowUploaded),
                     nameof(ShowPending), nameof(PendingTip), nameof(ShowMissing),
                 })
        {
            Raise(name);
        }
    }

    public event PropertyChangedEventHandler? PropertyChanged;

    private void Raise([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));

    private ClipListing? _listing;
    private bool _checked;
    private ClipMode _mode;
    private string _name = string.Empty;
    private string _detail = string.Empty;
    private Bitmap? _thumbnail;
}
