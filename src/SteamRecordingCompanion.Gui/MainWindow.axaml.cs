using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Globalization;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Templates;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using SteamRecordingCompanion.Core.Configuration;
using SteamRecordingCompanion.Core.Execution;
using SteamRecordingCompanion.Core.Highlights;
using SteamRecordingCompanion.Core.Planning;
using SteamRecordingCompanion.Core.Probing;
using SteamRecordingCompanion.Core.Steam;
using SteamRecordingCompanion.Core.Thumbnails;
using SteamRecordingCompanion.Core.Timelines;
using SteamRecordingCompanion.Core.Youtube;
using SteamRecordingCompanion.Core.Sessions;

namespace SteamRecordingCompanion.Gui;

/// <summary>Which rows the list shows. One at a time, each counted.</summary>
internal enum ClipFilter { All, New, Remuxed, Highlights, Uploaded, Pending, Missing }

public sealed partial class MainWindow : Window
{
    private readonly AppState _state;
    private AppSettings Settings => _state.Settings;

    private readonly ProcessRunner _runner = new();
    private readonly MediaProbe _probe;
    private readonly ChunkFrames _chunkFrames;
    private readonly ClipSaver _saver;
    private readonly ClipRemuxService _remux;

    /// <summary>Where cleanup sends clips. Settable so the tests can stand in a bin of their own.</summary>
    public IRecycleBin Bin { get; set; } = new RecycleBin();

    /// <summary>What cleanup proves outputs with. Settable for the tests, like <see cref="Bin"/>.</summary>
    public IVideoStreamHasher? CleanupHasher { get; set; }
    private readonly ClipHighlightService _highlights;

    /// <summary>Two FFmpeg frame grabs at a time: enough to fill a strip quickly without swamping a run.</summary>
    private readonly SemaphoreSlim _frameGate = new(2);

    /// <summary>Where "Play selected piece" writes; emptied when the window closes.</summary>
    private static readonly string PlayFolder = Path.Combine(Path.GetTempPath(), "SteamRecordingCompanion-play");
    private readonly ClipBatchService _clipBatch;
    private readonly YouTubeClient _youtube = new();
    private readonly LogWindow _log = new();

    /// <summary>Every row read from disk, including those a filter is hiding.</summary>
    private readonly List<ClipRow> _all = new();

    /// <summary>The rows on show, which is what the list binds to.</summary>
    private readonly ObservableCollection<ClipRow> _shown = new();

    private ClipFilter _filter = ClipFilter.All;
    private string? _game;
    private IDataTemplate? _rowTemplate;
    private ITemplate<Panel?>? _rowPanel;
    private WrapPanel? _tilePanel;

    /// <summary>
    /// When the app was closed last time, read once at startup. The setting is overwritten on
    /// close, so a reload later in this session must not measure from it.
    /// </summary>
    private readonly DateTimeOffset? _previousSessionEnd;

    /// <summary>What a newly listed clip becomes, from the last time the run panel switch was used.</summary>
    private ClipMode _defaultMode;

    private CancellationTokenSource? _cancellation;
    private bool _busy;

    /// <summary>Set while code changes controls, so their change events do not write back.</summary>
    private bool _syncing;

    /// <summary>Guards against a slow preview of one clip landing after another was selected.</summary>

    // Required by the XAML loader's designer; the app always passes its state.
    public MainWindow() : this(AppState.Load()) { }

    public MainWindow(AppState state)
    {
        _state = state;
        _previousSessionEnd = Settings.LastSessionEndedAt;
        _defaultMode = Settings.KillHighlightsOnly ? ClipMode.Highlights : ClipMode.Whole;

        InitializeComponent();

        _probe = new MediaProbe(_runner);
        _chunkFrames = new ChunkFrames(_runner);
        _saver = new ClipSaver(_chunkFrames);

        IPipelineLog log = new DelegatePipelineLog(
            (level, message) => Dispatcher.UIThread.Post(() => Log(level, message)));
        _highlights = new ClipHighlightService(_runner, _probe, new VideoStreamHasher(_runner), log);

        var stitch = new ClipStitchService(_runner, _probe, log);

        // Capability is probed once per session and cached, so a machine without the hardware
        // pays for one trial encode of nothing rather than one per upload.
        var upscale = new ClipUpscaleService(_runner, _probe, new EncoderCapability(_runner, log), log);

        _remux = new ClipRemuxService(_runner, _probe, new VideoStreamHasher(_runner), log);
        _clipBatch = new ClipBatchService(
            _remux,
            stitch,
            _highlights,
            log,
            upscale,
            fingerprints: new VideoStreamHasher(_runner));

        foreach (string warning in _state.LoadWarnings) Log(LogLevel.Warning, warning);

        Wire();
        RestoreGeometry();
        Restore();

        if (_state.UseYouTube) _ = TryRestoreYouTubeAsync();
    }

    // ---------------------------------------------------------------- wiring

    private void Wire()
    {
        Clips.ItemsSource = _shown;
        Clips.SelectionChanged += (_, _) =>
        {
            foreach (ClipRow row in _all) row.IsSelected = ReferenceEquals(row, Clips.SelectedItem);
            ShowSelected();
        };
        // A tile in the session view selects its clip, as clicking one in the grid does.
        SessionList.AddHandler(InputElement.TappedEvent, (_, e) =>
        {
            if ((e.Source as StyledElement)?.DataContext is ClipRow row) Clips.SelectedItem = row;
        }, handledEventsToo: true);


        FolderChip.Click += async (_, _) => await OpenSettingsAsync(SettingsPage.Library);
        SettingsButton.Click += async (_, _) => await OpenSettingsAsync(SettingsPage.Library);
        EmptySettings.Click += async (_, _) => await OpenSettingsAsync(SettingsPage.Library);
        OpenYouTube.Click += async (_, _) => await OpenYouTubeAsync();
        CopyYouTube.Click += async (_, _) => await CopyYouTubeAsync();
        LogButton.Click += (_, _) => ShowLog();
        ReloadItem.Click += (_, _) => Reload(keepSelection: true);
        FixTimelinesItem.Click += async (_, _) => await FixTimelinesAsync();
        CleanupItem.Click += async (_, _) => await OpenCleanupAsync();
        CleanupButton.Click += async (_, _) => await OpenCleanupAsync();
        UploadPendingItem.Click += async (_, _) => await UploadPendingAsync();

        _rowTemplate = Clips.ItemTemplate;
        _rowPanel = Clips.ItemsPanel;
        ViewGrid.IsCheckedChanged += (_, _) => { if (ViewGrid.IsChecked == true) SetView(LibraryView.Grid); };
        ViewList.IsCheckedChanged += (_, _) => { if (ViewList.IsChecked == true) SetView(LibraryView.List); };
        ViewSessions.IsCheckedChanged += (_, _) => { if (ViewSessions.IsChecked == true) SetView(LibraryView.Sessions); };
        Clips.SizeChanged += (_, _) => SizeTiles();
        StatusFilter.SelectionChanged += (_, _) =>
        {
            if (_syncing || StatusFilter.SelectedItem is not FilterItem item || item.Filter == _filter) return;
            _filter = item.Filter;
            ApplyFilter();
        };
        GameFilter.SelectionChanged += (_, _) =>
        {
            if (_syncing || GameFilter.SelectedItem is not GameItem item || item.Game == _game) return;
            _game = item.Game;
            ApplyFilter();
        };

        SelectNone.Click += (_, _) => SelectWhere(_ => false);
        SelectToday.Click += (_, _) => SelectWhere(row => Rule(LaunchSelection.RecordedToday, row));
        SelectSinceLast.Click += (_, _) => SelectWhere(row => Rule(LaunchSelection.SinceLastSession, row));
        SelectAll.Click += (_, _) => SelectWhere(_ => true);
        SelectInvert.Click += (_, _) => SelectWhere(row => !row.IsChecked);

        // Click rather than IsChecked: the switch is also set from code, to show what the ticked
        // clips are, and that must not turn around and change them.
        ModeWhole.Click += (_, _) => SetModeOfTicked(ClipMode.Whole);
        ModeHighlights.Click += (_, _) => SetModeOfTicked(ClipMode.Highlights);
        InspectWhole.Click += (_, _) => SetModeOfSelected(ClipMode.Whole);
        InspectHighlights.Click += (_, _) => SetModeOfSelected(ClipMode.Highlights);

        Join.IsCheckedChanged += (_, _) => { UpdateRunPanel(); ShowSelected(); };

        Upload.IsCheckedChanged += (_, _) =>
        {
            if (_syncing) return;
            Settings.EnableYouTubeUpload = Upload.IsChecked == true;
            Persist();
            UpdateRunPanel();
            ShowSelected();
        };

        foreach (NumericUpDown box in new[] { MinKills, Intro, Outro })
            box.ValueChanged += (_, _) => { if (!_syncing) { RefreshTimeline(); UpdateRunPanel(); } };
        StopBeforeDeaths.IsCheckedChanged += (_, _) => { if (!_syncing) { RefreshTimeline(); UpdateRunPanel(); } };
        CutQuiet.IsCheckedChanged += (_, _) => { if (!_syncing) SetCutQuiet(CutQuiet.IsChecked == true); };
        Timeline.SectionEdited += (_, e) => EditSections(e.Span, e.Action);
        ResetSections.Click += (_, _) => ResetSectionsOfSelected();
        ShowAll.Click += (_, _) => Timeline.Fit();
        Timeline.ViewChanged += (_, _) =>
        {
            ShowAll.IsVisible = Timeline.IsZoomed;
            Frames.Show(_framesClip, Timeline.Preview, Timeline.View);
        };
        Timeline.SelectionChanged += (_, _) => UpdatePlay();
        PlaySection.Click += async (_, _) => await PlaySelectedAsync();
        SaveClip.Click += async (_, _) => await SaveSelectedAsClipAsync();
        Frames.Source = FrameAsync;

        Go.Click += async (_, _) =>
        {
            if (_busy) _cancellation?.Cancel();
            else await RunAsync();
        };

        NameBox.KeyDown += (_, e) =>
        {
            if (e.Key == Key.Enter) { CommitName(); e.Handled = true; }
            else if (e.Key == Key.Escape) { ShowSelected(); e.Handled = true; }
        };
        NameBox.LostFocus += (_, _) => CommitName();
        ResetName.Click += (_, _) =>
        {
            if (SelectedRow() is { IsSteamClip: true } row) Rename(row, null);
        };

        KeyBindings.Add(new KeyBinding { Gesture = new KeyGesture(Key.F5), Command = new Command(() => Reload(keepSelection: true)) });
        KeyBindings.Add(new KeyBinding
        {
            Gesture = new KeyGesture(Key.F2),
            Command = new Command(() =>
            {
                if (!NameBox.IsEffectivelyVisible) return;
                NameBox.Focus();
                NameBox.SelectAll();
            }),
        });

        Closing += (_, _) =>
        {
            SaveGeometry();
            RememberRunChoices();

            // Read back at the next launch by "since last session". Taken at close, so a clip
            // recorded while the app sat open is treated as seen.
            Settings.LastSessionEndedAt = DateTimeOffset.Now;
            Persist();
            _log.CloseForGood();
            try { if (Directory.Exists(PlayFolder)) Directory.Delete(PlayFolder, recursive: true); }
            catch (IOException) { } catch (UnauthorizedAccessException) { }
        };
    }

    private static string GameOf(ClipRow row) => row.Listing?.GameName ?? string.Empty;

    private sealed record FilterItem(ClipFilter Filter, string Label, int Count)
    {
        public override string ToString() => $"{Label}  ·  {Count.ToString(CultureInfo.InvariantCulture)}";
    }

    private sealed record GameItem(string? Game, string Label)
    {
        public override string ToString() => Label;
    }

    private static string FilterLabel(ClipFilter filter) => filter switch
    {
        ClipFilter.New => "New",
        ClipFilter.Remuxed => "Remuxed",
        ClipFilter.Highlights => "Reels made",
        ClipFilter.Uploaded => "Uploaded",
        ClipFilter.Pending => "Pending upload",
        ClipFilter.Missing => "Output missing",
        _ => "All",
    };

    private static bool Passes(ClipFilter filter, ClipRow row)
    {
        ClipStatus status = row.Status;
        return filter switch
        {
            ClipFilter.New => status.Untouched,
            ClipFilter.Remuxed => status.Remuxed,
            ClipFilter.Highlights => status.CutToHighlights,
            ClipFilter.Uploaded => status.Uploaded,
            ClipFilter.Pending => status.PendingUpload,
            ClipFilter.Missing => status.OutputMissing,
            _ => true,
        };
    }

    // ---------------------------------------------------------------- state

    private void Restore()
    {
        // The toggle still records the last view used; "Open clips in" may override it here.
        LibraryView opening = Settings.OpeningView();
        _syncing = true;
        try
        {
            Upload.IsChecked = Settings.EnableYouTubeUpload;
            StopBeforeDeaths.IsChecked = Settings.StopBeforeDeaths;
            ViewGrid.IsChecked = opening == LibraryView.Grid;
            ViewList.IsChecked = opening == LibraryView.List;
            ViewSessions.IsChecked = opening == LibraryView.Sessions;
            ApplyCuttingDefaults();
        }
        finally
        {
            _syncing = false;
        }

        UpdateFolderText();
        SetView(opening, remember: false);
        Reload(keepSelection: false);
    }

    // ---------------------------------------------------------------- grid and list

    /// <summary>
    /// Shows the clips as a grid of tiles, as Steam's own Recordings view does, as the list, or
    /// by session. The grid and the list are the same ListBox; the session view draws the same
    /// rows and leaves the ListBox, hidden, holding the selection, so every handler stays as it is.
    /// </summary>
    private void SetView(LibraryView view, bool remember = true)
    {
        _view = view;
        bool sessions = view == LibraryView.Sessions;
        bool grid = view == LibraryView.Grid;
        Clips.IsVisible = !sessions;
        UpdateSessionsVisibility();
        if (sessions) BuildSessions();

        Clips.Classes.Set("grid", grid);
        Clips.Classes.Set("clips", !grid);
        if (grid)
        {
            Clips.ItemTemplate = (IDataTemplate)Resources["TileTemplate"]!;
            Clips.ItemsPanel = new FuncTemplate<Panel?>(() => _tilePanel = new WrapPanel
            {
                Orientation = Avalonia.Layout.Orientation.Horizontal,
                Margin = new Thickness(TileGutter, TileGutter, 0, TileGutter),
            });
        }
        else
        {
            Clips.ItemTemplate = _rowTemplate;
            Clips.ItemsPanel = _rowPanel!;
            _tilePanel = null;
        }
        ScrollViewer.SetHorizontalScrollBarVisibility(Clips, Avalonia.Controls.Primitives.ScrollBarVisibility.Disabled);
        SizeTiles();

        if (!remember || _syncing) return;
        Settings.LibraryView = view;
        Persist();
    }

    private LibraryView _view = LibraryView.Grid;

    /// <summary>Timelines read for the session view, by path; dropped on every reload.</summary>
    private readonly Dictionary<string, SessionTimeline?> _timelines = new(StringComparer.OrdinalIgnoreCase);

    private readonly ObservableCollection<SessionRow> _sessions = new();

    private void UpdateSessionsVisibility() =>
        SessionScroll.IsVisible = _view == LibraryView.Sessions && _shown.Count > 0;

    /// <summary>The clips on show, grouped by the session they were recorded in.</summary>
    private void BuildSessions()
    {
        SessionList.ItemsSource ??= _sessions;
        _sessions.Clear();
        if (_view != LibraryView.Sessions) return;

        var rows = _shown.Where(r => r.Listing is not null).ToDictionary(r => r.Listing!, r => r);
        foreach (RecordingSession session in RecordingSession.Group(rows.Keys, LoadTimeline))
        {
            _sessions.Add(new SessionRow { Session = session, Clips = session.Clips.Select(c => rows[c]).ToList() });
        }
    }

    private SessionTimeline? LoadTimeline(string path)
    {
        if (_timelines.TryGetValue(path, out SessionTimeline? known)) return known;
        SessionTimeline? timeline = null;
        try
        {
            timeline = SessionTimeline.Load(path);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            Log(LogLevel.Warning, $"Timeline unreadable for the session view: {path} ({ex.Message})");
        }
        return _timelines[path] = timeline;
    }

    private const double TileGutter = 6;
    private const double TileMinWidth = 230;

    /// <summary>
    /// Fills the width with whole tiles: as many columns as fit at the minimum width, each then
    /// widened to share what is left, and every tile 16:9 - the shape the clip is exported at.
    /// </summary>
    private void SizeTiles()
    {
        if (_tilePanel is null) return;
        (double width, double height) = TileSize(Clips.Bounds.Width);
        _tilePanel.ItemWidth = width;
        _tilePanel.ItemHeight = height;
    }

    internal static (double Width, double Height) TileSize(double available)
    {
        // The scrollbar overlays rather than takes space, but leave it room so tiles are not under it.
        double usable = Math.Max(TileMinWidth, available - 2 * TileGutter - 12);
        int columns = Math.Max(1, (int)(usable / TileMinWidth));
        double width = Math.Floor(usable / columns);
        return (width, Math.Round((width - 8) * 9 / 16 + 8));
    }

    /// <summary>
    /// Puts the numeric boxes back to the defaults chosen in Settings. Numbers are defaults
    /// rather than remembered, so a one-off change does not become the next launch's.
    /// </summary>
    private void ApplyCuttingDefaults()
    {
        bool was = _syncing;
        _syncing = true;
        MinKills.Value = Math.Clamp(Settings.HighlightMinKillsPerRound, 1, 5);
        Intro.Value = Math.Clamp(Settings.HighlightIntroSeconds, 0, 120);
        Outro.Value = Math.Clamp(Settings.HighlightOutroSeconds, 0, 120);
        _syncing = was;
    }

    /// <summary>The mode and "stop before deaths" are remembered between sessions.</summary>
    private void RememberRunChoices()
    {
        Settings.KillHighlightsOnly = _defaultMode == ClipMode.Highlights;
        Settings.StopBeforeDeaths = StopBeforeDeaths.IsChecked == true;
    }

    private void Persist() => _state.SaveSettings(m => Log(LogLevel.Warning, m));

    private void UpdateFolderText()
    {
        static string Short(string path)
        {
            if (string.IsNullOrWhiteSpace(path)) return "not set";
            // The last two folders say which one it is; the rest is in the tooltip.
            string[] parts = path.TrimEnd('\\', '/').Split('\\', '/', StringSplitOptions.RemoveEmptyEntries);
            return parts.Length <= 2 ? path : string.Join(Path.DirectorySeparatorChar, "…", parts[^2], parts[^1]);
        }

        FolderText.Text = $"{Short(Settings.InputFolder)}  →  {Short(Settings.OutputFolder)}";
        ToolTip.SetTip(FolderChip,
            $"Steam recordings: {Or(Settings.InputFolder)}\nFinished videos: {Or(Settings.OutputFolder)}\n\nClick to change them in Settings.");

        static string Or(string path) => string.IsNullOrWhiteSpace(path) ? "not set" : path;
    }

    private void RestoreGeometry()
    {
        if (Settings.WindowWidth > 0) Width = Math.Max(MinWidth, Settings.WindowWidth);
        if (Settings.WindowHeight > 0) Height = Math.Max(MinHeight, Settings.WindowHeight);

        // A saved position is only honoured while it still lands on an attached screen:
        // restoring onto a monitor since unplugged leaves a window that cannot be reached.
        var saved = new PixelPoint(Settings.WindowLeft, Settings.WindowTop);
        bool onScreen = (Settings.WindowLeft != 0 || Settings.WindowTop != 0)
            && Screens.All.Any(s => s.WorkingArea.Contains(saved + new PixelPoint(40, 20)));

        if (onScreen)
        {
            WindowStartupLocation = WindowStartupLocation.Manual;
            Position = saved;
        }
        else
        {
            WindowStartupLocation = WindowStartupLocation.CenterScreen;
        }

        if (Settings.WindowMaximized) WindowState = WindowState.Maximized;

        if (Settings.SplitterDistance > 200)
        {
            Split.ColumnDefinitions[0].Width = new GridLength(Settings.SplitterDistance);
            Split.ColumnDefinitions[2].Width = new GridLength(1, GridUnitType.Star);
        }
    }

    private void SaveGeometry()
    {
        Settings.WindowMaximized = WindowState == WindowState.Maximized;
        if (WindowState == WindowState.Normal)
        {
            Settings.WindowWidth = (int)Width;
            Settings.WindowHeight = (int)Height;
            Settings.WindowLeft = Position.X;
            Settings.WindowTop = Position.Y;
        }

        Settings.SplitterDistance = (int)Split.ColumnDefinitions[0].ActualWidth;
    }

    // ---------------------------------------------------------------- the list

    private static string KeyOf(ClipRow row) => row.Listing?.Clip.Manifest.Id ?? row.Path;

    /// <summary>
    /// Reads the clips again. With <paramref name="keepSelection"/>, rows that were already on the
    /// list keep their tick and mode - except that a clip which has since been processed is
    /// unticked, as it would be on a fresh load. A row that appears because of the change takes
    /// what a fresh load gives it.
    /// </summary>
    private void Reload(bool keepSelection)
    {
        var before = keepSelection
            ? _all.ToDictionary(KeyOf, r => (r.IsChecked, r.Mode), StringComparer.Ordinal)
            : new Dictionary<string, (bool, ClipMode)>();
        string? selected = SelectedRow() is { } s ? KeyOf(s) : null;

        foreach (ClipRow row in _all) row.PropertyChanged -= OnRowChanged;
        _all.Clear();
        _timelines.Clear();

        _library = LibraryStateOf(Settings.InputFolder);
        switch (_library)
        {
            case LibraryState.NotSet:
                SetStatus("Choose your Steam recording folder in Settings.");
                break;
            case LibraryState.Missing:
                SetStatus("Steam recording folder not found.");
                break;
            case LibraryState.NoClips:
                SetStatus("No Steam clips found in this folder.");
                Log(LogLevel.Warning,
                    $"No clip_* folders under '{Settings.InputFolder}'. Choose your Steam recording "
                    + "folder (the one holding a 'clips' subfolder), or 'clips' itself.");
                break;
            default:
                LoadSteamClips();
                break;
        }

        foreach (ClipRow row in _all)
        {
            if (before.TryGetValue(KeyOf(row), out (bool Checked, ClipMode Mode) was))
            {
                row.IsChecked = was.Checked && !row.IsProcessed;
                row.Mode = was.Mode;
            }

            row.Name = NameOf(row);
            row.PropertyChanged += OnRowChanged;
        }

        ApplyFilter(selected);
        LoadThumbnails();
    }

    /// <summary>Why the list is empty before any clip is read, so the empty list can say what to do.</summary>
    internal enum LibraryState { NotSet, Missing, NoClips, Ready }

    private LibraryState _library = LibraryState.NotSet;

    internal static LibraryState LibraryStateOf(string folder) =>
        string.IsNullOrWhiteSpace(folder) ? LibraryState.NotSet
        : !Directory.Exists(folder) ? LibraryState.Missing
        : ClipFolder.ResolveClipsRoot(folder) is null ? LibraryState.NoClips
        : LibraryState.Ready;

    private void LoadSteamClips()
    {
        var log = new DelegatePipelineLog(Log);

        IReadOnlyList<ClipListing> clips = ClipBatchService.FindClips(Settings, _state.Processed, _state.Names, log);
        DateTimeOffset now = DateTimeOffset.Now;

        foreach (ClipListing clip in clips)
        {
            var row = new ClipRow
            {
                Path = clip.Clip.Path,
                Listing = clip,
                RecordedAt = clip.RecordedAt,
                LengthText = Clock(clip.Clip.Manifest.Duration.TotalSeconds),
                Length = ClipCut.Classify(clip.Clip.Manifest, Buffer),
            };
            row.Mode = ClipCut.StartingMode(row.Length, Settings.UneditedClipsStartAsKills, _defaultMode);
            row.IsEdited = _state.Edits.For(clip.Clip.Manifest.Id).HasSections;
            row.Detail = DetailOf(clip);
            row.IsChecked = LaunchSelectionRule.ShouldTick(
                Settings.LaunchSelection, clip.State == ClipState.New, clip.RecordedAt, now, _previousSessionEnd);
            _all.Add(row);
        }

        int done = clips.Count(c => c.State != ClipState.New);
        SetStatus(done == 0
            ? $"{clips.Count} clip(s) found."
            : $"{clips.Count} clip(s) found, {done} already done.");
    }

    private static string DetailOf(ClipListing listing)
    {
        var parts = new List<string>();
        if (listing.Highlight is { } h)
        {
            if (h.Map is { Length: > 0 } map) parts.Add(map);
            if (h.Mode is { Length: > 0 } mode) parts.Add(mode);
            parts.Add(h.Describe());
        }
        else if (listing.Clip.TimelinePath is null)
        {
            parts.Add("No timeline");
        }

        parts.Add(listing.RecordedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture));
        return string.Join("  ·  ", parts);
    }

    private static string Clock(double seconds)
    {
        var t = TimeSpan.FromSeconds(Math.Max(0, seconds));
        return t.TotalHours >= 1
            ? t.ToString(@"h\:mm\:ss", CultureInfo.InvariantCulture)
            : t.ToString(@"m\:ss", CultureInfo.InvariantCulture);
    }

    /// <summary>
    /// The name a row shows: the name its output will be given in its current mode. A reel's
    /// name, not the clip's, when the row is set to highlights - showing the clip's made every
    /// reel look misnamed, and renaming it to correct that overrode the templates for good.
    /// </summary>
    private string NameOf(ClipRow row) => row.Listing switch
    {
        null => Path.GetFileName(row.Path),
        { } listing when row.Mode == ClipMode.Highlights => ClipBatchService.HighlightsNameFor(listing, Settings),
        { } listing => listing.SuggestedName,
    };

    /// <summary>Steam's own thumbnails, decoded small and off the UI thread.</summary>
    private void LoadThumbnails()
    {
        foreach (ClipRow row in _all.Where(r => r.Listing?.Clip.ThumbnailPath is not null).ToList())
        {
            string path = row.Listing!.Clip.ThumbnailPath!;
            _ = Task.Run(() =>
            {
                try
                {
                    // Read the bytes rather than holding Steam's own file open.
                    using var stream = new MemoryStream(File.ReadAllBytes(path));
                    // Wide enough for a grid tile; the list's thumbnail scales it down.
                    return Bitmap.DecodeToWidth(stream, 400);
                }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
                {
                    return null;
                }
            }).ContinueWith(t =>
            {
                if (t.IsCompletedSuccessfully && t.Result is { } bitmap) Dispatcher.UIThread.Post(() => row.Thumbnail = bitmap);
            }, TaskScheduler.Default);
        }
    }

    private void ApplyFilter(string? keepSelected = null)
    {
        keepSelected ??= SelectedRow() is { } s ? KeyOf(s) : null;

        // Games first: the status counts are of the game being shown.
        List<string> games = _all.Select(GameOf).Where(g => g.Length > 0).Distinct(StringComparer.Ordinal)
            .OrderBy(g => g, StringComparer.CurrentCulture).ToList();
        if (_game is not null && !games.Contains(_game, StringComparer.Ordinal)) _game = null;
        List<ClipRow> ofGame = _all.Where(r => _game is null || GameOf(r) == _game).ToList();

        var statuses = Enum.GetValues<ClipFilter>()
            .Select(f => new FilterItem(f, FilterLabel(f), ofGame.Count(r => Passes(f, r))))
            // An empty filter is noise; the one that is on stays, so it can be turned off.
            .Where(i => i.Filter == ClipFilter.All || i.Count > 0 || i.Filter == _filter)
            .ToList();

        bool was = _syncing;
        _syncing = true;
        try
        {
            var gameItems = new List<GameItem> { new(null, "All games") };
            gameItems.AddRange(games.Select(g => new GameItem(g, g)));
            GameFilter.ItemsSource = gameItems;
            GameFilter.SelectedItem = gameItems.First(i => i.Game == _game);
            // One game is the usual case, and a choice of one is noise.
            GameFilter.IsVisible = games.Count > 1;

            StatusFilter.ItemsSource = statuses;
            StatusFilter.SelectedItem = statuses.First(i => i.Filter == _filter);
        }
        finally
        {
            _syncing = was;
        }

        _shown.Clear();
        foreach (ClipRow row in ofGame.Where(r => Passes(_filter, r))) _shown.Add(row);
        BuildSessions();
        UpdateSessionsVisibility();

        Clips.SelectedItem = _shown.FirstOrDefault(r => KeyOf(r) == keepSelected) ?? _shown.FirstOrDefault();

        EmptyState.IsVisible = _shown.Count == 0;
        EmptySettings.IsVisible = _all.Count == 0 && _library != LibraryState.Ready;
        EmptyText.Text = _all.Count > 0 ? "No clips match this filter." : _library switch
        {
            LibraryState.NotSet => "Choose your Steam recording folder in Settings, and the clips Steam has saved are listed here.",
            LibraryState.Missing => $"The Steam recording folder was not found:\n{Settings.InputFolder}",
            LibraryState.NoClips => "There are no Steam clips in this folder. Choose the folder that holds 'clips', or 'clips' itself.",
            _ => "No clips yet. Clips you save in Steam are listed here.",
        };

        if (_all.Count > 0 && _shown.Count != _all.Count)
            SetStatus($"{_shown.Count} of {_all.Count} clip(s) shown.");

        UpdateRunPanel();
        ShowSelected();
    }

    private bool Rule(LaunchSelection mode, ClipRow row) =>
        LaunchSelectionRule.ShouldTick(mode, !row.IsProcessed, row.RecordedAt, DateTimeOffset.Now, _previousSessionEnd);

    /// <summary>Ticks the rows on show by a rule, leaving anything a filter is hiding alone.</summary>
    private void SelectWhere(Func<ClipRow, bool> tick)
    {
        foreach (ClipRow row in _shown.ToList()) row.IsChecked = tick(row);
        UpdateRunPanel();
    }

    private void OnRowChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is not ClipRow row) return;

        if (e.PropertyName == nameof(ClipRow.Mode))
        {
            row.Name = NameOf(row);
            UpdateRunPanel();
            if (ReferenceEquals(row, SelectedRow())) ShowSelected();
        }
        else if (e.PropertyName == nameof(ClipRow.IsChecked))
        {
            UpdateRunPanel();
        }
    }

    private ClipRow? SelectedRow() => Clips.SelectedItem as ClipRow;

    private List<ClipRow> Ticked() => _shown.Where(r => r.IsChecked).ToList();

    // ---------------------------------------------------------------- run panel

    private void SetModeOfSelected(ClipMode mode)
    {
        if (SelectedRow() is { IsSteamClip: true } row) row.Mode = mode;
    }

    private void SetModeOfTicked(ClipMode mode)
    {
        _defaultMode = mode;
        foreach (ClipRow row in Ticked().Where(r => r.IsSteamClip)) row.Mode = mode;
        UpdateRunPanel();
    }

    /// <summary>
    /// Keeps the run panel honest about what the button will do: the switch shows the ticked
    /// clips' mode (or "Mixed"), the cutting options appear only when something will be cut, and
    /// the button spells out the run.
    /// </summary>
    private void UpdateRunPanel()
    {
        List<ClipRow> ticked = Ticked();
        int reels = ticked.Count(r => r.Mode == ClipMode.Highlights);
        int whole = ticked.Count - reels;

        // Clips whose finished file goes up as it is are not cut again, so the button says so.
        int finished = 0;
        if (!_busy && UploadWillRun())
        {
            IReadOnlyList<PendingUpload> reusable = Reusable(ticked, OptionsFor);
            var reused = reusable.SelectMany(p => p.Entries.Select(e => e.Id)).ToHashSet(StringComparer.Ordinal);
            finished = reusable.Count;
            reels = ticked.Count(r => r.Mode == ClipMode.Highlights && !reused.Contains(KeyOf(r)));
            whole = ticked.Count(r => r.Mode == ClipMode.Whole && !reused.Contains(KeyOf(r)));
        }

        int pending = PendingUpload.All(_state.Processed).Count;
        UploadPendingItem.Header = pending == 0 ? "Upload pending videos" : $"Upload pending videos ({pending})";
        UploadPendingItem.IsEnabled = pending > 0 && !_busy;

        _syncing = true;
        try
        {
            ModeHighlights.IsEnabled = !_busy;
            ModeWhole.IsEnabled = !_busy;

            ClipMode? shown = ticked.Count == 0 ? _defaultMode
                : reels == 0 ? ClipMode.Whole
                : whole == 0 ? ClipMode.Highlights
                : null;

            ModeWhole.IsChecked = shown == ClipMode.Whole;
            ModeHighlights.IsChecked = shown == ClipMode.Highlights;
            MixedNote.IsVisible = shown is null;
            MixedNote.Text = $"Mixed: {reels} reel{(reels == 1 ? "" : "s")}, {whole} whole";
        }
        finally
        {
            _syncing = false;
        }

        CuttingOptions.IsVisible = reels > 0 || (ticked.Count == 0 && _defaultMode == ClipMode.Highlights);
        MatchOptions.IsVisible = reels == 0 || ticked.Any(r => r.Mode == ClipMode.Highlights && !ClipCut.IsShort(r.Length));

        SelectText.Text = ticked.Count == 0 ? "Select" : $"Select  ·  {ticked.Count} ticked";

        if (_busy)
        {
            Go.Content = "Cancel";
            Go.IsEnabled = true;
        }
        else
        {
            Go.Content = MixedRun.Describe(reels, whole, Join.IsChecked == true, finished);
            Go.IsEnabled = ticked.Count > 0;
        }
    }

    /// <summary>Whether pressing Run now would upload: switched on, and YouTube usable.</summary>
    private bool UploadWillRun() => Settings.EnableYouTubeUpload && _state.UseYouTube;

    /// <summary>The ticked clips whose finished file Run would upload as it is, worked out as Run will.</summary>
    private IReadOnlyList<PendingUpload> Reusable(List<ClipRow> ticked, Func<ClipListing, HighlightWindowOptions> optionsFor) =>
        MixedRun.Reusable(
            ticked.Where(r => r.Mode == ClipMode.Highlights && r.Listing is not null).Select(r => r.Listing!).ToList(),
            ticked.Where(r => r.Mode == ClipMode.Whole && r.Listing is not null).Select(r => r.Listing!).ToList(),
            Join.IsChecked == true, Settings, _state.Processed, WindowOptions(), optionsFor, EditOf);

    /// <summary>
    /// Uploads every finished file whose upload failed or never happened, whatever is ticked or
    /// shown, without cutting anything. A file that is missing or has changed since it was made
    /// is left alone and named in the log; running its clip cuts it afresh.
    /// </summary>
    private async Task UploadPendingAsync()
    {
        IReadOnlyList<PendingUpload> pending = PendingUpload.All(_state.Processed);
        if (pending.Count == 0 || _busy) return;

        if (!_state.UseYouTube)
        {
            await Dialog.ShowAsync(this, "YouTube is not set up", "Uploading needs the YouTube sign-in set up in Settings.");
            return;
        }

        if (!_youtube.IsAuthenticated)
        {
            UploadResult auth = await _youtube.AuthenticateAsync();
            if (!auth.Success)
            {
                await Dialog.ShowAsync(this, "YouTube sign-in failed", auth.Error ?? "Sign-in did not complete.");
                return;
            }
        }

        _cancellation = new CancellationTokenSource();
        SetBusy(true);
        ResetProgress(pending.Count);
        ShowLog();
        Log(LogLevel.Info, $"Uploading {pending.Count} finished video(s) whose upload is still owed.");

        try
        {
            var listings = _all.Where(r => r.Listing is not null)
                .ToDictionary(r => KeyOf(r), r => r.Listing!, StringComparer.Ordinal);
            (IReadOnlyList<ClipOutcome> outcomes, IReadOnlyList<PendingUpload> refused) = await _clipBatch
                .UploadExistingAsync(pending, Settings, _state.Processed, _youtube, listings,
                    new Progress<BatchProgress>(ShowProgress), _cancellation.Token);

            int failed = outcomes.Count(o => !o.Succeeded);
            Reload(keepSelection: true);
            SetStatus(failed + refused.Count == 0
                ? $"Uploaded {outcomes.Count} finished video(s)."
                : $"Uploaded {outcomes.Count - failed}; {failed + refused.Count} not uploaded. The log has the details.");
        }
        catch (OperationCanceledException)
        {
            Log(LogLevel.Warning, "Cancelled.");
            SetStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, ex.Message);
            SetStatus("Failed. The log has the details.");
        }
        finally
        {
            SetBusy(false);
            _cancellation.Dispose();
            _cancellation = null;
        }
    }

    /// <summary>Steam's recording buffer: an untouched clip is exactly this long.</summary>
    private TimeSpan Buffer => TimeSpan.FromSeconds(Math.Max(1, Settings.MaxClipSeconds));

    /// <summary>How this one clip is cut: the run panel's options, adjusted for its length and its own choices.</summary>
    /// <summary>
    /// Every ticked clip's cut options, worked out now and handed to the run as a lookup.
    ///
    /// The run asks for them clip by clip, and after its first await it is no longer on the UI
    /// thread. Asking <see cref="OptionsFor"/> there read the Min kills, Intro and Outro boxes
    /// from a worker thread: the first clip of every run was cut and each one after it failed
    /// with "Call from invalid thread".
    /// </summary>
    internal Func<ClipListing, HighlightWindowOptions> OptionsSnapshot(IEnumerable<ClipRow> rows)
    {
        Dispatcher.UIThread.VerifyAccess();
        var options = new Dictionary<string, HighlightWindowOptions>(StringComparer.Ordinal);
        foreach (ClipListing listing in rows.Select(r => r.Listing).OfType<ClipListing>())
            options[listing.Clip.Manifest.Id] = OptionsFor(listing);
        HighlightWindowOptions fallback = WindowOptions();
        return listing => options.TryGetValue(listing.Clip.Manifest.Id, out HighlightWindowOptions? o) ? o : fallback;
    }

    private HighlightWindowOptions OptionsFor(ClipListing listing) =>
        ClipCut.For(listing.Clip.Manifest, Buffer, WindowOptions(),
            _state.Edits.For(listing.Clip.Manifest.Id).CutQuietStretches);

    /// <summary>The clip the frame strip is showing, by its video folder.</summary>
    private string _framesClip = string.Empty;

    private async Task<Bitmap?> FrameAsync(string videoFolder, int chunk)
    {
        await _frameGate.WaitAsync();
        try
        {
            byte[]? jpg = await Task.Run(() => _chunkFrames.ExtractAsync(videoFolder, chunk, 160, 90));
            if (jpg is null) return null;
            using var stream = new MemoryStream(jpg);
            return new Bitmap(stream);
        }
        finally
        {
            _frameGate.Release();
        }
    }

    private void UpdatePlay()
    {
        PlaySection.IsEnabled = Timeline.Selected is not null && !_busy;
        SaveClip.IsEnabled = PlaySection.IsEnabled && !_saving;
        PlayText.Text = Timeline.Selected is { } piece
            ? $"Play selected piece ({Clock(piece.Span.Length)})"
            : "Select a piece to play it";
    }

    /// <summary>
    /// Writes the selected piece out exactly as the run would cut it - the same chunks, the same
    /// copy, the same check - and hands it to whatever plays .mp4 files here.
    /// </summary>
    private async Task PlaySelectedAsync()
    {
        if (SelectedRow() is not { Listing: { } listing } || Timeline.Selected is not { } piece) return;

        PlaySection.IsEnabled = false;
        PlayText.Text = "Preparing...";
        try
        {
            string name = $"{ClipNaming.Sanitise(listing.Clip.FolderName)}-{piece.FirstChunk}-{piece.LastChunk}.mp4";
            string path = Path.Combine(PlayFolder, name);

            if (!File.Exists(path))
            {
                var options = new RemuxOptions { TargetDisplayAspect = Settings.ParsedTargetAspect, FastStart = true };
                await _highlights.CutSectionAsync(listing.Clip, new ChunkSpan(piece.FirstChunk, piece.LastChunk), path, options);
            }

            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(path) { UseShellExecute = true });
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                                   or System.ComponentModel.Win32Exception or IntegrityCheckException)
        {
            Log(LogLevel.Error, $"Could not play the piece: {ex.Message}");
            await Dialog.ShowAsync(this, "Could not play the piece", ex.Message);
        }
        finally
        {
            UpdatePlay();
        }
    }

    /// <summary>
    /// Opens the list of processed clips to delete. Every clip folder in the input folder is
    /// considered, whatever the list's filters show, because a clip filtered out of view is
    /// still taking the space.
    /// </summary>
    public CleanupWindow? OpenCleanup()
    {
        if (!Directory.Exists(Settings.InputFolder))
            return null;

        var log = new DelegatePipelineLog((level, message) => Dispatcher.UIThread.Post(() => Log(level, message)));
        IReadOnlyList<CleanupCandidate> plan = ClipCleanup.Plan(ClipFolder.Discover(Settings.InputFolder), _state.Processed);
        var cleanup = new ClipCleanup(CleanupHasher ?? new VideoStreamHasher(_runner), Bin, _remux, log);
        return new CleanupWindow(plan, cleanup, _state.Processed, Bin.IsAvailable);
    }

    private async Task OpenCleanupAsync()
    {
        if (OpenCleanup() is not { } window)
        {
            await Dialog.ShowAsync(this, "Delete processed clips", "This works on Steam's own clips: switch to Steam clips, with an input folder that exists.");
            return;
        }

        Log(LogLevel.Info, "Deleting processed clips:");
        await window.ShowDialog(this);
        if (window.Moved > 0) Reload(keepSelection: true);
    }

    private bool _saving;

    /// <summary>
    /// Saves the selected piece as a clip of its own beside the original, in Steam's layout, and
    /// lists it. Steam may be running: it only ever reads clip folders, and the new one appears
    /// under its final name only once it is complete.
    /// </summary>
    private async Task SaveSelectedAsClipAsync()
    {
        if (SelectedRow() is not { Listing: { } listing } || Timeline.Selected is not { } piece) return;

        _saving = true;
        UpdatePlay();
        SaveClipText.Text = "Saving...";
        try
        {
            var span = new ChunkSpan(piece.FirstChunk, piece.LastChunk);
            ClipFolder made = await Task.Run(() => _saver.SaveAsync(listing.Clip, span, DateTimeOffset.Now));

            Log(LogLevel.Info,
                $"Saved {Clock(piece.Span.Length)} of {listing.Clip.FolderName} (chunks {span.First}-{span.Last}) as a new clip, "
                + $"{made.FolderName}: \"{made.Manifest.SuggestedName}\". Every chunk was checked against the original.");
            SetStatus($"Saved as a new clip: {made.Manifest.SuggestedName}");
            Reload(keepSelection: true);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or UnauthorizedAccessException
                                   or ArgumentException)
        {
            Log(LogLevel.Error, $"Could not save the piece as a new clip: {ex.Message}");
            await Dialog.ShowAsync(this, "Could not save the piece as a clip", ex.Message);
        }
        finally
        {
            _saving = false;
            SaveClipText.Text = "Save as new clip";
            UpdatePlay();
        }
    }

    private ClipEdit EditOf(ClipListing listing) => _state.Edits.For(listing.Clip.Manifest.Id);

    /// <summary>Applies a gesture from the timeline to the selected clip, saves it, and redraws.</summary>
    private void EditSections(ChunkSpan span, SectionAction action)
    {
        if (SelectedRow() is not { Listing: { } listing } row) return;

        ClipEdit edit = EditOf(listing);
        edit = action switch
        {
            SectionAction.Keep => ClipSections.Mark(edit, span, keep: true),
            SectionAction.Drop => ClipSections.Mark(edit, span, keep: false),
            _ => ClipSections.Clear(edit, span),
        };

        StoreEdit(row, listing, edit);
    }

    private void ResetSectionsOfSelected()
    {
        if (SelectedRow() is not { Listing: { } listing } row) return;
        StoreEdit(row, listing, EditOf(listing).WithoutSections());
    }

    private void StoreEdit(ClipRow row, ClipListing listing, ClipEdit edit)
    {
        _state.Edits.Set(listing.Clip.Manifest.Id, edit);
        _state.SaveEdits(m => Log(LogLevel.Warning, m));
        row.IsEdited = edit.HasSections;
        RefreshTimeline();
        UpdateRunPanel();
    }

    private void SetCutQuiet(bool cut)
    {
        if (SelectedRow() is not { Listing: { } listing }) return;

        string id = listing.Clip.Manifest.Id;
        bool byDefault = ClipCut.CutsQuietByDefault(ClipCut.Classify(listing.Clip.Manifest, Buffer));

        // Stored only when it differs from the default, so a later change of default still reaches it.
        _state.Edits.Set(id, _state.Edits.For(id) with { CutQuietStretches = cut == byDefault ? null : cut });
        _state.SaveEdits(m => Log(LogLevel.Warning, m));
        RefreshTimeline();
    }

    private HighlightWindowOptions WindowOptions() => new()
    {
        Lead = TimeSpan.FromSeconds(Math.Max(0, Settings.HighlightLeadSeconds)),
        Tail = TimeSpan.FromSeconds(Math.Max(0, Settings.HighlightTailSeconds)),
        MinimumKillsPerRound = (int)(MinKills.Value ?? 1),
        StopBeforeDeaths = StopBeforeDeaths.IsChecked == true,
        Intro = TimeSpan.FromSeconds((double)(Intro.Value ?? 0)),
        Outro = TimeSpan.FromSeconds((double)(Outro.Value ?? 0)),
        IncludeWarmup = Settings.HighlightIncludeWarmup,
    };

    // ---------------------------------------------------------------- inspector

    private void ShowSelected()
    {
        ClipRow? row = SelectedRow();

        PreviewImage.Source = null;
        PreviewBadge.IsVisible = false;
        AspectRatio target = Settings.ParsedTargetAspect;
        PreviewFrame.Width = 900.0 * target.Numerator / target.Denominator;
        PreviewFrame.IsVisible = row is not null;

        if (row is null)
        {
            ClipInfo.Text = _all.Count == 0 ? string.Empty : "Select a clip to see what it becomes.";
            OutputCard.IsVisible = false;
            KeptCard.IsVisible = false;
            return;
        }

        OutputCard.IsVisible = true;

        if (row.Listing is { } listing)
            ShowSteamClip(row, listing, target);
    }

    private void ShowSteamClip(ClipRow row, ClipListing listing, AspectRatio target)
    {
        ClipManifest manifest = listing.Clip.Manifest;
        var lines = new List<string>();

        string frame = manifest.Width > 0 && manifest.Height > 0
            ? $"{manifest.Width}x{manifest.Height}, "
            : "";
        lines.Add($"{frame}{Clock(manifest.Duration.TotalSeconds)}. Tagged {target}; the video is copied, never re-encoded.");

        if (listing.Highlight is { } h)
        {
            var context = new List<string>();
            if (h.Round is { } round) context.Add($"round {round}");
            if (h.PlantedBomb) context.Add("you planted");
            if (h.DefusedBomb) context.Add("you defused");
            lines.Add(context.Count > 0 ? $"Best moment: {h.Describe()}, {string.Join(", ", context)}." : $"Best moment: {h.Describe()}.");
        }

        if (listing.Status.PendingUpload)
        {
            lines.Add(listing.Status.UploadError is { Length: > 0 } error
                ? $"Upload failed: {error} The finished file is kept; Run with Upload on sends it as it is."
                : "Made, not uploaded yet. Run with Upload on sends the finished file as it is.");
        }

        ClipInfo.Text = string.Join(Environment.NewLine, lines);

        PreviewBadge.IsVisible = true;
        PreviewBadgeText.Text = listing.Highlight?.Map is { Length: > 0 } map
            ? $"{map}  ·  {Clock(manifest.Duration.TotalSeconds)}"
            : Clock(manifest.Duration.TotalSeconds);

        if (listing.Clip.ThumbnailPath is { } thumbnail)
        {
            try
            {
                using var stream = new MemoryStream(File.ReadAllBytes(thumbnail));
                PreviewImage.Source = new Bitmap(stream);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or InvalidOperationException)
            {
                Log(LogLevel.Warning, $"{listing.SuggestedName}: thumbnail unreadable ({ex.Message}).");
            }
        }

        bool reel = row.Mode == ClipMode.Highlights;
        OutputHeading.Text = "This clip becomes";
        InspectMode.IsVisible = row.IsSteamClip;
        InspectMode.IsEnabled = !_busy;
        InspectWhole.IsChecked = !reel;
        InspectHighlights.IsChecked = reel;

        NameBox.IsVisible = true;
        NameBox.Text = row.Name;
        ResetName.IsVisible = row.IsRenamed;

        string file = row.Name + ".mp4";
        FileText.Text = file;

        TitleKey.IsVisible = TitleText.IsVisible = true;
        TitleKey.Text = Settings.EnableYouTubeUpload ? "YouTube title" : "YouTube title (upload is off)";
        TitleText.Text = reel
            ? ClipBatchService.HighlightsTitleFor(listing, Settings, file)
            : ClipBatchService.ClipTitleFor(listing, Settings, file);

        ShowYouTubeLink(listing.Status.YouTubeUrl);

        int others = Ticked().Count(r => r.Mode == row.Mode && !ReferenceEquals(r, row));
        JoinNote.IsVisible = Join.IsChecked == true && row.IsChecked && others > 0;
        JoinNote.Text = $"Joined with {others} other ticked {(reel ? "reel" : "clip")}{(others == 1 ? "" : "s")} into one video, "
            + "named by the Compilation templates in Settings › Naming.";

        RefreshTimeline();
    }

    // ---------------------------------------------------------------- YouTube link

    private void ShowYouTubeLink(string? url)
    {
        YouTubePanel.IsVisible = url is not null;
        YouTubeLink.Text = url ?? string.Empty;
        CopyYouTubeText.Text = "Copy link";
    }

    private async Task OpenYouTubeAsync()
    {
        if (YouTubeLink.Text is not { Length: > 0 } url || GetTopLevel(this)?.Launcher is not { } launcher) return;
        if (!await launcher.LaunchUriAsync(new Uri(url)))
            Log(LogLevel.Warning, $"Could not open {url} in the browser.");
    }

    private async Task CopyYouTubeAsync()
    {
        if (YouTubeLink.Text is not { Length: > 0 } url || Clipboard is not { } clipboard) return;
        await clipboard.SetTextAsync(url);
        CopyYouTubeText.Text = "Copied";
    }

    /// <summary>Redraws what a reel of the selected clip keeps, from the boxes as they stand.</summary>
    private void RefreshTimeline()
    {
        if (SelectedRow() is not { Listing: { } listing } row)
        {
            KeptCard.IsVisible = false;
            return;
        }

        KeptCard.IsVisible = true;
        HighlightWindowOptions options = OptionsFor(listing);
        ClipEdit edit = EditOf(listing);
        HighlightPreview? preview = HighlightPreview.For(listing.Clip, options, row.Mode, edit);
        bool cutting = row.Mode == ClipMode.Highlights;

        // Before the timeline: setting its preview moves its view, and the strip follows the
        // view for whichever clip it believes it is showing.
        _framesClip = listing.Clip.VideoPath;
        Timeline.Preview = preview;
        Timeline.Cutting = true;
        Timeline.ShowsAutomatic = cutting;
        Timeline.Editable = !_busy;
        ResetSections.IsVisible = edit.HasSections;
        EditHint.IsVisible = preview is not null;
        Frames.IsVisible = preview is not null;
        Frames.Show(_framesClip, preview, Timeline.View);
        UpdatePlay();

        _syncing = true;
        try
        {
            CutQuiet.IsVisible = cutting && preview is { Fights.Count: > 0 };
            CutQuiet.IsChecked = !options.KeepRoundsWhole;
            CutQuiet.IsEnabled = !_busy;
        }
        finally
        {
            _syncing = false;
        }

        string shortNote = ClipCut.IsShort(row.Length) ? " A short clip: every kill counts, with no intro or outro." : "";

        if (preview is null)
        {
            KeptText.Text = "This clip has no timeline, so its kills cannot be found. A reel of it would be empty.";
        }
        else if (edit.HasSections)
        {
            int pieces = preview.Runs.Count;
            KeptText.Text = pieces == 0
                ? "Keeps nothing: every section has been dropped. Reset to automatic to start again."
                : $"Edited by hand: {pieces} piece(s), about {Clock(preview.KeptSeconds)} of {Clock(preview.Length)}, "
                  + $"holding {preview.KeptFights} of {preview.Fights.Count} fight(s)"
                  + (cutting ? "." : ", joined into one file named as this clip.");
        }
        else if (!cutting)
        {
            KeptText.Text = $"{preview.Fights.Count} fight(s). Set to whole clip, so all {Clock(preview.Length)} is kept, "
                + "to Steam's own trim. Mark sections to keep only those.";
        }
        else if (preview.Fights.Count == 0)
        {
            KeptText.Text = "No kills recorded in this clip. Mark sections by hand to keep anything.";
        }
        else
        {
            KeptText.Text = preview.KeptFights == 0
                ? $"Keeps nothing: no round reaches {options.MinimumKillsPerRound} kills. {preview.Fights.Count} fight(s) in the clip."
                : $"Keeps {preview.KeptFights} of {preview.Fights.Count} fight(s), about {Clock(preview.KeptSeconds)} of {Clock(preview.Length)}. "
                  + "An estimate: the cut lands on Steam's keyframes." + shortNote;
        }
    }

    // ---------------------------------------------------------------- renaming

    private void CommitName()
    {
        if (SelectedRow() is not { IsSteamClip: true } row) return;
        string typed = NameBox.Text ?? string.Empty;
        if (typed == row.Name) return;
        Rename(row, typed);
    }

    /// <summary>
    /// Gives a clip a name of its own, or clears it back to the generated one when blank. The
    /// name is used for the file and for the YouTube title alike, in either mode.
    /// </summary>
    private void Rename(ClipRow row, string? typed)
    {
        if (row.Listing is not { } listing) return;

        string? stored = _state.Names.Set(listing.Clip.Manifest.Id, typed);
        _state.SaveNames(m => Log(LogLevel.Warning, m));

        string generated = ClipNaming.Expand(
            Settings.ClipFileNameTemplate, listing.GameName, listing.RecordedAt, listing.Highlight);

        row.Listing = listing with { CustomName = stored, SuggestedName = stored ?? generated };
        row.Name = NameOf(row);
        ShowSelected();
    }

    // ---------------------------------------------------------------- the run

    private async Task RunAsync()
    {
        List<ClipRow> ticked = Ticked();
        if (ticked.Count == 0) return;

        bool join = Join.IsChecked == true;

        if (string.IsNullOrWhiteSpace(Settings.OutputFolder))
        {
            await Dialog.ShowAsync(this, "Finished videos folder required", "Choose where finished videos go first, in Settings: the folder button at the top right.");
            return;
        }

        Persist();

        if (Settings.EnableYouTubeUpload && _state.UseYouTube && !_youtube.IsAuthenticated)
        {
            UploadResult auth = await _youtube.AuthenticateAsync();
            if (!auth.Success)
            {
                await Dialog.ShowAsync(this, "YouTube sign-in failed", auth.Error ?? "Sign-in did not complete.");
                return;
            }
        }

        _cancellation = new CancellationTokenSource();
        SetBusy(true);
        ResetProgress(ticked.Count);
        ShowLog();

        var progress = new Progress<BatchProgress>(ShowProgress);
        YouTubeClient? youtube = _state.UseYouTube ? _youtube : null;
        // Read now, on the UI thread: the run asks per clip from wherever it has got to.
        Func<ClipListing, HighlightWindowOptions> optionsFor = OptionsSnapshot(ticked);

        try
        {
            IReadOnlyList<ClipOutcome> outcomes;

            outcomes = await MixedRun.RunAsync(
                _clipBatch,
                ticked.Where(r => r.Mode == ClipMode.Highlights).Select(r => r.Listing!).ToList(),
                ticked.Where(r => r.Mode == ClipMode.Whole).Select(r => r.Listing!).ToList(),
                join, Settings, _state.Processed, WindowOptions(), youtube, progress, _cancellation.Token,
                optionsFor, EditOf);

            int failed = outcomes.Count(o => !o.Succeeded);
            Reload(keepSelection: true);
            SetStatus(failed == 0 ? "Finished." : $"Finished with {failed} failure(s). The log has the details.");
        }
        catch (OperationCanceledException)
        {
            Log(LogLevel.Warning, "Cancelled.");
            SetStatus("Cancelled.");
        }
        catch (Exception ex)
        {
            Log(LogLevel.Error, ex.Message);
            SetStatus("Failed. The log has the details.");
        }
        finally
        {
            SetBusy(false);
            _cancellation.Dispose();
            _cancellation = null;
        }
    }

    private void SetBusy(bool busy)
    {
        _busy = busy;
        ListPane.IsEnabled = !busy;
        RunOptions.IsEnabled = !busy;
        Upload.IsEnabled = !busy;
        FolderChip.IsEnabled = SettingsButton.IsEnabled = MoreButton.IsEnabled = !busy;
        NameBox.IsEnabled = ResetName.IsEnabled = ResetSections.IsEnabled = !busy;
        Timeline.Editable = CutQuiet.IsEnabled = !busy;
        Go.Classes.Set("stop", busy);
        Cursor = busy ? new Cursor(StandardCursorType.AppStarting) : Cursor.Default;
        UpdateRunPanel();
    }

    private void ResetProgress(int clips)
    {
        RunProgress.IsIndeterminate = false;
        RunProgress.Maximum = 1;
        RunProgress.Value = 0;
        ClipCount.Text = clips > 0 ? $"0/{clips} clips" : string.Empty;
    }

    /// <summary>
    /// The bar for the clip in hand, the count for which clip that is. Work that cannot be
    /// measured - a remux, an upload, an encode - runs indeterminate rather than sitting at zero.
    /// </summary>
    private void ShowProgress(BatchProgress p)
    {
        if (p.ItemIsMeasured)
        {
            RunProgress.IsIndeterminate = false;
            RunProgress.Maximum = p.StepTotal;
            RunProgress.Value = Math.Clamp(p.StepCompleted, 0, p.StepTotal);
        }
        else if (p.CurrentFile.Length > 0)
        {
            RunProgress.IsIndeterminate = true;
        }
        else
        {
            RunProgress.IsIndeterminate = false;
            RunProgress.Maximum = 1;
            RunProgress.Value = 1;
        }

        ClipCount.Text = p.Counted();
        SetStatus(p.Describe());
    }

    // ---------------------------------------------------------------- other

    private async Task OpenSettingsAsync(SettingsPage page)
    {
        (int MinKills, int Intro, int Outro) defaults = (
            Settings.HighlightMinKillsPerRound, Settings.HighlightIntroSeconds, Settings.HighlightOutroSeconds);

        var dialog = new SettingsWindow(Settings, SelectedRow()?.Listing, page);
        if (!await dialog.ShowDialog<bool>(this)) return;

        Persist();

        // A default changed in Settings is taken up at once - only when it changed, so pressing
        // OK for something else does not throw away a value typed for this run.
        if (defaults != (Settings.HighlightMinKillsPerRound, Settings.HighlightIntroSeconds, Settings.HighlightOutroSeconds))
            ApplyCuttingDefaults();

        _syncing = true;
        Upload.IsChecked = Settings.EnableYouTubeUpload;
        _syncing = false;

        UpdateFolderText();

        // Rebuild rather than refresh: each row caches its game name and generated name, so
        // leaving the rows alone makes a settings change look ignored until a restart.
        Reload(keepSelection: true);
    }

    private async Task FixTimelinesAsync()
    {
        if (!Directory.Exists(Settings.InputFolder))
        {
            await Dialog.ShowAsync(this, "Steam recording folder required", "Choose your Steam recording folder in Settings first.");
            return;
        }

        ShowLog();
        TimelineFixResult result = TimelineFixer.FixAll(Settings.InputFolder, new DelegatePipelineLog(Log));
        SetStatus($"Timelines: {result.Fixed} fixed, {result.AlreadyValid} already valid, {result.Errors} error(s).");
    }

    private async Task TryRestoreYouTubeAsync()
    {
        if (!YouTubeClient.HasCredentialsFile) return;
        if (await _youtube.TryRestoreAsync()) Log(LogLevel.Info, "YouTube session restored.");
    }

    private void ShowLog()
    {
        if (!_log.IsVisible) _log.Show(this);
        else _log.Activate();
    }

    private void Log(LogLevel level, string message) => _log.Append(level, message);

    private void SetStatus(string text) => Status.Text = text;

    /// <summary>A command for key bindings, without bringing in an MVVM library for two keys.</summary>
    private sealed class Command : System.Windows.Input.ICommand
    {
        private readonly Action _run;
        public Command(Action run) => _run = run;
        public event EventHandler? CanExecuteChanged { add { } remove { } }
        public bool CanExecute(object? parameter) => true;
        public void Execute(object? parameter) => _run();
    }
}
