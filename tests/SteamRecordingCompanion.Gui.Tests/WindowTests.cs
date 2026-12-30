using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using SteamRecordingCompanion.Core.Steam;
using SteamRecordingCompanion.Core.Highlights;
using Avalonia.Input;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using SteamRecordingCompanion.Core.Execution;
using Xunit;

namespace SteamRecordingCompanion.Gui.Tests;

public class WindowTests : IDisposable
{
    private readonly SampleLibrary _library = new();

    public WindowTests()
    {
        foreach (SampleLibrary.Sample sample in SampleLibrary.Default()) _library.Write(sample);
    }

    public void Dispose()
    {
        _library.Dispose();
        GC.SuppressFinalize(this);
    }

    private static T Find<T>(Window window, string name) where T : Control =>
        window.FindControl<T>(name) ?? throw new InvalidOperationException($"No control named {name}.");

    private static List<ClipRow> Rows(MainWindow window) =>
        ((IEnumerable<ClipRow>)Find<ListBox>(window, "Clips").ItemsSource!).ToList();

    /// <summary>Lets queued work - thumbnails decoded off the UI thread - land, then lays out.</summary>
    private static void Settle(Window window)
    {
        for (int i = 0; i < 20; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private MainWindow Open(Action<Core.Configuration.AppSettings>? arrange = null)
    {
        var window = new MainWindow(_library.State(arrange)) { Width = 1280, Height = 780 };
        window.Show();
        Settle(window);
        return window;
    }

    [AvaloniaFact]
    public void An_uploaded_clip_shows_its_youtube_link_and_a_new_one_does_not()
    {
        var state = _library.State();
        ClipFolder dust = ClipFolder.Discover(_library.Root)
            .Single(c => File.ReadAllText(c.TimelinePath!).Contains("\"Dust II\"", StringComparison.Ordinal));
        string output = Path.Combine(_library.Output, "Dust II.mp4");
        File.WriteAllText(output, "video");
        state.Processed.MarkRemuxed(dust.Manifest.Id, dust.FolderName, "CS2 - Dust II", output);
        state.Processed.MarkUploaded(dust.Manifest.Id, "dQw4w9WgXcQ");

        var window = new MainWindow(state) { Width = 1280, Height = 780 };
        window.Show();
        Settle(window);
        ListBox list = Find<ListBox>(window, "Clips");

        list.SelectedItem = Rows(window).Single(r => r.Detail.StartsWith("Dust", StringComparison.Ordinal));
        Settle(window);
        Assert.True(Find<StackPanel>(window, "YouTubePanel").IsVisible);
        Assert.Equal("https://www.youtube.com/watch?v=dQw4w9WgXcQ", Find<SelectableTextBlock>(window, "YouTubeLink").Text);

        list.SelectedItem = Rows(window).Single(r => r.Detail.StartsWith("Nuke", StringComparison.Ordinal));
        Settle(window);
        Assert.False(Find<StackPanel>(window, "YouTubePanel").IsVisible);
    }

    [AvaloniaFact]
    public void The_grid_is_the_default_and_the_choice_of_view_is_remembered()
    {
        var state = _library.State();
        var window = new MainWindow(state) { Width = 1280, Height = 780 };
        window.Show();
        Settle(window);
        ListBox list = Find<ListBox>(window, "Clips");
        Assert.True(Find<RadioButton>(window, "ViewGrid").IsChecked);
        Assert.Contains("grid", list.Classes);
        Assert.Equal(5, list.GetRealizedContainers().Count());
        // Tiles carry no per-clip mode switch; that is in the right panel.
        Assert.DoesNotContain(list.GetVisualDescendants().OfType<RadioButton>(), r => (string?)r.Content == "Highlights");

        Find<RadioButton>(window, "ViewList").IsChecked = true;
        Settle(window);
        Assert.Contains("clips", list.Classes);
        Assert.Equal(Core.Configuration.LibraryView.List, state.Settings.LibraryView);
        Assert.Contains(list.GetVisualDescendants().OfType<RadioButton>(), r => (string?)r.Content == "Highlights");
    }

    [AvaloniaFact]
    public void A_run_reads_each_clips_options_up_front_so_later_clips_can_ask_from_a_worker_thread()
    {
        MainWindow window = Open();
        Find<NumericUpDown>(window, "Intro").Value = 9;
        Find<NumericUpDown>(window, "MinKills").Value = 2;
        List<ClipRow> rows = Rows(window);
        Func<Core.Execution.ClipListing, Core.Steam.HighlightWindowOptions> optionsFor = window.OptionsSnapshot(rows);
        var expected = rows.Select(r => optionsFor(r.Listing!)).ToList();

        // Changed after the run started: the run keeps what it was started with.
        Find<NumericUpDown>(window, "Intro").Value = 30;

        // The run asks from wherever its last await resumed. Reading the boxes there is what
        // failed every clip after the first with "Call from invalid thread".
        var asked = Task.Run(() => rows.Select(r => optionsFor(r.Listing!)).ToList()).GetAwaiter().GetResult();

        Assert.Equal(expected, asked);
        // A clip trimmed in Steam is cut without an intro; the whole-match clips keep the 9 s.
        Assert.Contains(asked, o => o.Intro == TimeSpan.FromSeconds(9));
        Assert.DoesNotContain(asked, o => o.Intro == TimeSpan.FromSeconds(30));
    }

    [AvaloniaFact]
    public void A_clip_whose_upload_failed_says_why_and_run_offers_to_upload_its_finished_file()
    {
        var state = _library.State(s => s.EnableYouTubeUpload = true, useYouTube: true);
        Core.Steam.ClipFolder dust = Core.Steam.ClipFolder.Discover(_library.Root)
            .Single(c => File.ReadAllText(c.TimelinePath!).Contains("\"Dust II\"", StringComparison.Ordinal));
        string output = Path.Combine(_library.Output, "Dust II.mp4");
        File.WriteAllText(output, "video");
        state.Processed.MarkRemuxed(dust.Manifest.Id, dust.FolderName, "CS2 - Dust II", output,
            cutSignature: Core.Execution.CutSignature.Of(Core.Execution.CutKind.Remux, joined: false, state.Settings));
        state.Processed.MarkUploadFailed(dust.Manifest.Id, "The request cannot be completed because you have exceeded your quota.");

        var window = new MainWindow(state) { Width = 1280, Height = 780 };
        window.Show();
        Settle(window);

        ClipRow row = Rows(window).Single(r => r.Detail.StartsWith("Dust", StringComparison.Ordinal));
        Assert.True(row.ShowPending);
        Assert.Contains("exceeded your quota", row.PendingTip, StringComparison.Ordinal);
        Assert.Equal("Upload pending videos (1)", Find<MenuItem>(window, "UploadPendingItem").Header);

        Find<ListBox>(window, "Clips").SelectedItem = row;
        Settle(window);
        Assert.Contains("Upload failed: The request cannot be completed", Find<TextBlock>(window, "ClipInfo").Text, StringComparison.Ordinal);

        // Only that clip ticked, as a whole clip: its finished file is what Run would make, so it goes up as it is.
        foreach (ClipRow r in Rows(window)) r.IsChecked = ReferenceEquals(r, row);
        row.Mode = Core.Execution.ClipMode.Whole;
        Settle(window);
        Button go = Find<Button>(window, "Go");
        Assert.Equal("Upload 1 finished video", go.Content);

        // Asked for as a reel, it would be a different file, so it is cut.
        row.Mode = Core.Execution.ClipMode.Highlights;
        Settle(window);
        Assert.Equal("Make 1 reel", go.Content);

        // With upload off there is nothing to send.
        row.Mode = Core.Execution.ClipMode.Whole;
        Find<ToggleSwitch>(window, "Upload").IsChecked = false;
        Settle(window);
        Assert.Equal("Remux 1 clip", go.Content);
    }

    [AvaloniaFact]
    public void The_session_view_puts_clips_from_one_session_in_one_row_and_a_click_selects_a_clip()
    {
        (SampleLibrary.Sample clip, SampleLibrary.Sample session) = SampleLibrary.SecondInInferno();
        _library.Write(clip, within: session);
        MainWindow window = Open(s => s.LibraryView = Core.Configuration.LibraryView.Sessions);

        Assert.True(Find<RadioButton>(window, "ViewSessions").IsChecked);
        Assert.False(Find<ListBox>(window, "Clips").IsVisible);
        Assert.True(Find<ScrollViewer>(window, "SessionScroll").IsVisible);

        var sessions = ((IEnumerable<SessionRow>)Find<ItemsControl>(window, "SessionList").ItemsSource!).ToList();
        Assert.Equal(5, sessions.Count);
        SessionRow inferno = sessions[0];
        Assert.Equal(2, inferno.Clips.Count);
        Assert.Equal("Inferno", Assert.Single(inferno.Matches).Map);
        // Recorded order within the session; and the very rows the other views show.
        Assert.True(inferno.Clips[0].RecordedAt < inferno.Clips[1].RecordedAt);
        Assert.All(sessions.SelectMany(s => s.Clips), r => Assert.Contains(r, Rows(window)));

        // Click the first Inferno tile: the right panel follows, and the tile is marked selected.
        Border tile = Find<ItemsControl>(window, "SessionList").GetVisualDescendants().OfType<Border>()
            .First(b => b.Classes.Contains("tile") && ReferenceEquals(b.DataContext, inferno.Clips[0]));
        Point centre = tile.TranslatePoint(new Point(tile.Bounds.Width / 2, tile.Bounds.Height / 2), window)!.Value;
        window.MouseDown(centre, MouseButton.Left);
        window.MouseUp(centre, MouseButton.Left);
        Settle(window);
        Assert.Same(inferno.Clips[0], Find<ListBox>(window, "Clips").SelectedItem);
        Assert.True(inferno.Clips[0].IsSelected);
        Assert.False(inferno.Clips[1].IsSelected);
        Assert.Contains("selected", tile.Classes);

        // Ticks are shared: untick here, and the grid has it unticked too.
        CheckBox tick = tile.GetVisualDescendants().OfType<CheckBox>().Single();
        tick.IsChecked = false;
        Find<RadioButton>(window, "ViewGrid").IsChecked = true;
        Settle(window);
        Assert.False(inferno.Clips[0].IsChecked);
        Assert.True(Find<ListBox>(window, "Clips").IsVisible);
        Assert.False(Find<ScrollViewer>(window, "SessionScroll").IsVisible);
    }

    [AvaloniaFact]
    public void The_status_filter_applies_to_the_session_view()
    {
        var state = _library.State(s => s.LibraryView = Core.Configuration.LibraryView.Sessions);
        Core.Steam.ClipFolder dust = Core.Steam.ClipFolder.Discover(_library.Root)
            .Single(c => File.ReadAllText(c.TimelinePath!).Contains("\"Dust II\"", StringComparison.Ordinal));
        string output = Path.Combine(_library.Output, "Dust II.mp4");
        File.WriteAllText(output, "video");
        state.Processed.MarkRemuxed(dust.Manifest.Id, dust.FolderName, "CS2 - Dust II", output);
        var window = new MainWindow(state) { Width = 1280, Height = 780 };
        window.Show();
        Settle(window);

        ComboBox status = Find<ComboBox>(window, "StatusFilter");
        status.SelectedItem = status.Items.Cast<object>().Single(i => i.ToString()!.StartsWith("Remuxed", StringComparison.Ordinal));
        Settle(window);

        var sessions = ((IEnumerable<SessionRow>)Find<ItemsControl>(window, "SessionList").ItemsSource!).ToList();
        SessionRow only = Assert.Single(sessions);
        Assert.Equal("Dust II", Assert.Single(only.Matches).Map);
    }

    [AvaloniaFact]
    public void Ticking_a_tile_ticks_the_clip_and_clicking_it_selects_it()
    {
        MainWindow window = Open();
        ListBox list = Find<ListBox>(window, "Clips");
        CheckBox tick = list.ContainerFromIndex(3)!.GetVisualDescendants().OfType<CheckBox>().Single();
        bool before = Rows(window)[3].IsChecked;
        tick.IsChecked = !before;
        Assert.Equal(!before, Rows(window)[3].IsChecked);

        list.SelectedIndex = 4;
        Settle(window);
        Assert.Same(Rows(window)[4], list.SelectedItem);
    }

    [AvaloniaTheory]
    [InlineData(760, 3)]
    [InlineData(1500, 6)]
    [InlineData(300, 1)]
    public void Tiles_fill_the_width_in_whole_columns_at_16_9(double width, int columns)
    {
        (double w, double h) = MainWindow.TileSize(width);
        Assert.Equal(columns, (int)((width - 24) / w));
        Assert.InRange((w - 8) / (h - 8), 16.0 / 9 - 0.02, 16.0 / 9 + 0.02);
    }

    [AvaloniaFact]
    public void The_status_filter_counts_and_filters_and_one_game_needs_no_game_filter()
    {
        MainWindow window = Open();
        ComboBox status = Find<ComboBox>(window, "StatusFilter");
        Assert.False(Find<ComboBox>(window, "GameFilter").IsVisible);
        Assert.Equal("All  ·  5", status.SelectedItem!.ToString());
        Assert.Contains(status.Items.Cast<object>(), i => i.ToString() == "New  ·  5");
    }

    [AvaloniaFact]
    public void A_clean_install_asks_for_the_steam_recording_folder_instead_of_reporting_an_error()
    {
        // Nothing is guessed: both folders start empty and the app reads nothing until they are set.
        MainWindow window = Open(s => { s.InputFolder = string.Empty; s.OutputFolder = string.Empty; });

        Assert.Empty(Rows(window));
        Assert.True(Find<StackPanel>(window, "EmptyState").IsVisible);
        Assert.True(Find<Button>(window, "EmptySettings").IsVisible);
        Assert.Contains("Steam recording folder", Find<TextBlock>(window, "EmptyText").Text);
        Assert.Equal("not set  →  not set", Find<TextBlock>(window, "FolderText").Text);
    }

    [AvaloniaFact]
    public void A_blank_folder_is_not_set()
    {
        Assert.Equal(MainWindow.LibraryState.NotSet, MainWindow.LibraryStateOf(""));
        Assert.Equal(MainWindow.LibraryState.NotSet, MainWindow.LibraryStateOf("   "));
    }

    [AvaloniaFact]
    public void Folders_that_are_missing_empty_or_hold_clips_are_told_apart()
    {
        Assert.Equal(MainWindow.LibraryState.Missing, MainWindow.LibraryStateOf(Path.Combine(_library.Root, "nowhere")));
        Assert.Equal(MainWindow.LibraryState.NoClips, MainWindow.LibraryStateOf(_library.Output));
        Assert.Equal(MainWindow.LibraryState.Ready, MainWindow.LibraryStateOf(_library.Root));
    }

    [AvaloniaFact]
    public void With_clips_listed_the_empty_state_is_hidden()
    {
        MainWindow window = Open();
        Assert.False(Find<StackPanel>(window, "EmptyState").IsVisible);
    }

    [AvaloniaFact]
    public void Lists_every_clip_newest_first_and_ticks_those_since_last_session()
    {
        MainWindow window = Open();
        List<ClipRow> rows = Rows(window);

        Assert.Equal(5, rows.Count);
        Assert.StartsWith("CS2 - 2026-12-05", rows[0].Name);

        // Last session ended at noon on the 5th: the two evening matches are new since.
        Assert.Equal(2, rows.Count(r => r.IsChecked));
    }

    [AvaloniaFact]
    public void One_run_can_hold_a_reel_and_a_whole_clip()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = true);
        List<ClipRow> rows = Rows(window);
        Button go = Find<Button>(window, "Go");

        Assert.Equal("Make 2 reels", go.Content);

        rows.Single(r => r.Detail.StartsWith("Nuke", StringComparison.Ordinal)).Mode = ClipMode.Whole;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Make 1 reel, remux 1 clip", go.Content);
        Assert.True(Find<TextBlock>(window, "MixedNote").IsVisible);
        Assert.True(Find<StackPanel>(window, "CuttingOptions").IsVisible);
    }

    [AvaloniaFact]
    public void A_row_set_to_highlights_shows_the_reel_name_and_a_whole_row_the_clip_name()
    {
        MainWindow window = Open();
        ClipRow inferno = Rows(window).Single(r => r.Detail.StartsWith("Inferno", StringComparison.Ordinal));

        inferno.Mode = ClipMode.Highlights;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal("CS2 - 2026-12-05 21-44-00 - Inferno - Highlights", inferno.Name);

        inferno.Mode = ClipMode.Whole;
        Dispatcher.UIThread.RunJobs();
        Assert.DoesNotContain("Highlights", inferno.Name, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void The_cutting_options_hide_when_nothing_ticked_is_cut()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = false);

        Assert.False(Find<StackPanel>(window, "CuttingOptions").IsVisible);
        Assert.Equal("Remux 2 clips", Find<Button>(window, "Go").Content);
    }

    [AvaloniaFact]
    public void The_switch_in_the_run_panel_sets_every_ticked_clip()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = false);
        RadioButton highlights = Find<RadioButton>(window, "ModeHighlights");

        highlights.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.All(Rows(window).Where(r => r.IsChecked), r => Assert.Equal(ClipMode.Highlights, r.Mode));
        Assert.All(Rows(window).Where(r => !r.IsChecked), r => Assert.Equal(ClipMode.Whole, r.Mode));
    }

    [AvaloniaFact]
    public void The_switch_beside_the_preview_sets_only_the_selected_clip()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = false);
        List<ClipRow> rows = Rows(window);
        ListBox list = Find<ListBox>(window, "Clips");
        list.SelectedItem = rows[0];
        Settle(window);

        Find<RadioButton>(window, "InspectHighlights").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(ClipMode.Highlights, rows[0].Mode);
        Assert.All(rows.Skip(1), r => Assert.Equal(ClipMode.Whole, r.Mode));
        Assert.Equal("Make 1 reel, remux 1 clip", Find<Button>(window, "Go").Content);
    }

    [AvaloniaFact]
    public void Each_row_has_its_own_whole_and_highlights_switch()
    {
        // The list view: the grid keeps tiles clean and leaves the switch to the right panel.
        MainWindow window = Open(s => { s.KillHighlightsOnly = false; s.LibraryView = Core.Configuration.LibraryView.List; });
        List<ClipRow> rows = Rows(window);
        ListBox list = Find<ListBox>(window, "Clips");

        // The second row's "Highlights" half, as drawn.
        Control item = list.ContainerFromIndex(1)!;
        RadioButton reel = item.GetVisualDescendants().OfType<RadioButton>().Single(r => (string?)r.Content == "Highlights");
        RadioButton whole = item.GetVisualDescendants().OfType<RadioButton>().Single(r => (string?)r.Content == "Whole");
        Assert.True(whole.IsChecked);

        reel.IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(ClipMode.Highlights, rows[1].Mode);
        Assert.False(whole.IsChecked);
        Assert.Equal(ClipMode.Whole, rows[0].Mode);

        whole.IsChecked = true;
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(ClipMode.Whole, rows[1].Mode);
    }

    [AvaloniaFact]
    public void An_unedited_clip_starts_as_kills_and_a_trimmed_one_whole()
    {
        var day = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        _library.Write(new SampleLibrary.Sample("Overpass", 730, day.AddHours(23), 120,
            new[] { (1, 70.0, 1), (1, 95, 2) }, Avalonia.Media.Color.Parse("#556677")));

        MainWindow window = Open(s => s.KillHighlightsOnly = false);
        List<ClipRow> rows = Rows(window);

        Assert.Equal(ClipMode.Highlights, rows.Single(r => r.Detail.StartsWith("Overpass", StringComparison.Ordinal)).Mode);
        Assert.Equal(ClipMode.Whole, rows.Single(r => r.Detail.StartsWith("Dust II", StringComparison.Ordinal)).Mode);
        Assert.Equal(ClipMode.Whole, rows.Single(r => r.Detail.StartsWith("Inferno", StringComparison.Ordinal)).Mode);
    }

    [AvaloniaFact]
    public void A_short_reel_keeps_its_round_whole_until_told_to_cut_the_quiet_stretches()
    {
        var day = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        _library.Write(new SampleLibrary.Sample("Overpass", 730, day.AddHours(23), 120,
            new[] { (1, 70.0, 1), (1, 95, 2) }, Avalonia.Media.Color.Parse("#556677")));

        MainWindow window = Open();
        ClipRow row = Rows(window).Single(r => r.Detail.StartsWith("Overpass", StringComparison.Ordinal));
        Find<ListBox>(window, "Clips").SelectedItem = row;
        Settle(window);

        KillTimeline timeline = Find<KillTimeline>(window, "Timeline");
        CheckBox cutQuiet = Find<CheckBox>(window, "CutQuiet");
        Assert.True(cutQuiet.IsVisible);
        Assert.False(cutQuiet.IsChecked);
        Assert.Single(timeline.Preview!.Runs);

        cutQuiet.IsChecked = true;
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(2, timeline.Preview!.Runs.Count);
        Assert.True(_library.State().Edits.Count == 0, "a fresh state reads nothing until loaded");
        Assert.True(Core.Configuration.ClipEdits.Load(Path.Combine(_library.Data, "edits.json"))
            .For(row.Listing!.Clip.Manifest.Id).CutQuietStretches);
    }

    /// <summary>Selects a clip and returns its timeline, scrolled into view and laid out.</summary>
    private static KillTimeline Edit(MainWindow window, string map)
    {
        ClipRow row = Rows(window).Single(r => r.Detail.StartsWith(map, StringComparison.Ordinal));
        Find<ListBox>(window, "Clips").SelectedItem = row;
        Settle(window);
        Find<ScrollViewer>(window, "InspectorScroll").ScrollToEnd();
        Settle(window);
        return Find<KillTimeline>(window, "Timeline");
    }

    /// <summary>Where on the window the middle of a chunk of the timeline is.</summary>
    private static Point At(MainWindow window, KillTimeline timeline, int chunk)
    {
        double seconds = (chunk - 0.5) * HighlightPreview.ChunkSeconds;
        return XOf(window, timeline, seconds);
    }

    /// <summary>Where on the window a moment of the footage is, through the timeline's zoom.</summary>
    private static Point XOf(MainWindow window, KillTimeline timeline, double seconds)
    {
        PreviewSpan view = timeline.View;
        double x = (seconds - view.Start) * timeline.Bounds.Width / view.Length;
        return timeline.TranslatePoint(new Point(x, timeline.Bounds.Height / 2), window)!.Value;
    }

    private static void Drag(MainWindow window, Point from, Point to)
    {
        window.MouseDown(from, MouseButton.Left);
        window.MouseMove(new Point((from.X + to.X) / 2, from.Y));
        window.MouseMove(to);
        window.MouseUp(to, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(MainWindow window, Point at, MouseButton button = MouseButton.Left)
    {
        window.MouseDown(at, button);
        window.MouseUp(at, button);
        Dispatcher.UIThread.RunJobs();
    }

    private Core.Configuration.ClipEdit SavedEdit(ClipRow row) =>
        Core.Configuration.ClipEdits.Load(Path.Combine(_library.Data, "edits.json")).For(row.Listing!.Clip.Manifest.Id);

    [AvaloniaFact]
    public void Dragging_across_a_whole_clip_keeps_only_that_section_snapped_to_chunks()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = false);
        KillTimeline timeline = Edit(window, "Dust II");
        ClipRow row = Rows(window).Single(r => r.Detail.StartsWith("Dust II", StringComparison.Ordinal));
        Assert.Equal(ClipMode.Whole, row.Mode);

        Drag(window, At(window, timeline, 3), At(window, timeline, 6));

        PreviewRun run = Assert.Single(timeline.Preview!.Runs);
        Assert.Equal((3, 6), (run.FirstChunk, run.LastChunk));
        Assert.Equal((6.0, 18.0), (run.Span.Start, run.Span.End));
        Assert.True(row.IsEdited);
        Assert.True(Find<Button>(window, "ResetSections").IsVisible);
        Assert.Equal(new[] { new Core.Configuration.ChunkSpan(3, 6) }, SavedEdit(row).Added);
        Assert.Contains("joined into one file", Find<TextBlock>(window, "KeptText").Text);
    }

    [AvaloniaFact]
    public void A_section_just_marked_is_selected_and_can_be_played_or_saved_as_a_clip()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = false);
        KillTimeline timeline = Edit(window, "Dust II");
        Button play = Find<Button>(window, "PlaySection");
        Button save = Find<Button>(window, "SaveClip");
        Assert.False(play.IsEnabled);
        Assert.False(save.IsEnabled);

        Drag(window, At(window, timeline, 3), At(window, timeline, 6));

        Assert.NotNull(timeline.Selected);
        Assert.Equal((3, 6), (timeline.Selected!.FirstChunk, timeline.Selected.LastChunk));
        Assert.True(play.IsEnabled);
        Assert.True(save.IsEnabled);
        Assert.Contains("0:12", Find<TextBlock>(window, "PlayText").Text);

        window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
        Dispatcher.UIThread.RunJobs();
        Assert.False(play.IsEnabled);
        Assert.False(save.IsEnabled);
    }

    [AvaloniaFact]
    public void The_frame_strip_follows_the_timeline_zoom_and_asks_for_each_chunk_once()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = true);
        var asked = new List<int>();
        FrameStrip frames = Find<FrameStrip>(window, "Frames");
        Edit(window, "Dust II");   // Inferno may be selected on opening, its frames already asked for
        frames.Source = (_, chunk) => { asked.Add(chunk); return Task.FromResult<Avalonia.Media.Imaging.Bitmap?>(null); };
        KillTimeline timeline = Edit(window, "Inferno");

        IReadOnlyList<int> whole = frames.SlotChunks;
        Assert.True(whole.Count >= 4, $"only {whole.Count} slots");
        Assert.Equal(whole.OrderBy(c => c), whole);
        Assert.True(whole[0] <= timeline.Preview!.ChunkCount / whole.Count, "the first slot sits near the start of the clip");
        Assert.True(whole[^1] > timeline.Preview!.ChunkCount * 0.9, "the last slot sits near the end of the clip");

        timeline.ZoomTo(60, 90);
        Dispatcher.UIThread.RunJobs();
        IReadOnlyList<int> zoomed = frames.SlotChunks;
        PreviewSpan view = timeline.View;
        Assert.InRange(view.Length, 30, 45);
        Assert.All(zoomed, c => Assert.InRange(c, timeline.Preview.ChunkAt(view.Start), timeline.Preview.ChunkAt(view.End)));
        Assert.Equal(zoomed.Count, zoomed.Distinct().Count());

        timeline.Fit();
        Dispatcher.UIThread.RunJobs();
        Assert.Equal(asked.Count, asked.Distinct().Count());
        Assert.True(whole.Concat(zoomed).All(asked.Contains), $"asked {string.Join(",", asked)}");
    }

    [AvaloniaFact]
    public void A_piece_clicked_then_deleted_is_dropped_and_reset_brings_back_the_automatic_cut()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = true);
        KillTimeline timeline = Edit(window, "Inferno");
        ClipRow row = Rows(window).Single(r => r.Detail.StartsWith("Inferno", StringComparison.Ordinal));
        int before = timeline.Preview!.Runs.Count;
        PreviewRun first = timeline.Preview.Runs.First(r => r.Kind == RunKind.Fight);
        timeline.ZoomTo(first.Span.Start, first.Span.End);

        Click(window, At(window, timeline, first.FirstChunk));
        Assert.Same(first, timeline.Selected);
        window.KeyPress(Key.Delete, RawInputModifiers.None, PhysicalKey.Delete, null);
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(before - 1, timeline.Preview!.Runs.Count);
        Assert.DoesNotContain(timeline.Preview.Runs, r => r.FirstChunk == first.FirstChunk);
        Assert.True(row.IsEdited);

        Find<Button>(window, "ResetSections").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();

        Assert.Equal(before, timeline.Preview!.Runs.Count);
        Assert.False(row.IsEdited);
        Assert.False(SavedEdit(row).HasSections);
    }

    [AvaloniaFact]
    public void A_fight_right_clicked_away_comes_back_when_its_dashed_outline_is_clicked()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = true);
        KillTimeline timeline = Edit(window, "Inferno");
        PreviewRun fight = timeline.Preview!.Runs.First(r => r.Kind == RunKind.Fight);
        timeline.ZoomTo(fight.Span.Start, fight.Span.End);
        Point on = At(window, timeline, fight.FirstChunk);

        Click(window, on, MouseButton.Right);
        Assert.DoesNotContain(timeline.Preview!.Runs, r => r.FirstChunk == fight.FirstChunk);

        Click(window, on);
        Assert.Contains(timeline.Preview!.Runs, r => r.FirstChunk == fight.FirstChunk && r.LastChunk == fight.LastChunk);
    }

    [AvaloniaFact]
    public void The_wheel_zooms_around_the_pointer_and_zero_fits_the_clip()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = true);
        KillTimeline timeline = Edit(window, "Inferno");
        Assert.False(timeline.IsZoomed);

        Point middle = XOf(window, timeline, 1200);
        for (int i = 0; i < 6; i++) window.MouseWheel(middle, new Vector(0, 1));
        Dispatcher.UIThread.RunJobs();

        Assert.True(timeline.IsZoomed);
        Assert.InRange(1200, timeline.View.Start, timeline.View.End);
        Assert.True(timeline.View.Length < 300);
        Button showAll = Find<Button>(window, "ShowAll");
        Assert.True(showAll.IsVisible);

        showAll.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.False(timeline.IsZoomed);
        Assert.False(showAll.IsVisible);

        // 0 fits too, once the timeline has focus - and only then, so a 0 typed elsewhere is just a 0.
        timeline.ZoomTo(1200, 1230);
        timeline.Focus();
        window.KeyPress(Key.D0, RawInputModifiers.None, PhysicalKey.Digit0, "0");
        Dispatcher.UIThread.RunJobs();
        Assert.False(timeline.IsZoomed);
    }

    [AvaloniaFact]
    public void Dragging_a_selected_pieces_edge_outward_keeps_the_chunks_it_grew_over()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = true);
        KillTimeline timeline = Edit(window, "Inferno");
        PreviewRun fight = timeline.Preview!.Runs.First(r => r.Kind == RunKind.Fight);
        timeline.ZoomTo(fight.Span.Start, fight.Span.End + 12);

        Click(window, At(window, timeline, fight.FirstChunk));
        Assert.NotNull(timeline.Selected);

        // Grab the right edge exactly and pull it two chunks later.
        Point edge = XOf(window, timeline, fight.Span.End);
        Drag(window, edge, At(window, timeline, fight.LastChunk + 2));

        Assert.Contains(timeline.Preview!.Runs, r => r.FirstChunk == fight.FirstChunk && r.LastChunk == fight.LastChunk + 2);
    }

    [AvaloniaFact]
    public void Selecting_a_clip_shows_what_it_becomes_and_what_is_kept()
    {
        MainWindow window = Open(s => s.KillHighlightsOnly = true);
        ListBox clips = Find<ListBox>(window, "Clips");
        clips.SelectedItem = Rows(window).Single(r => r.Detail.StartsWith("Inferno", StringComparison.Ordinal));
        Settle(window);

        Assert.Equal("CS2 - 2026-12-05 21-44-00 - Inferno - Highlights.mp4", Find<SelectableTextBlock>(window, "FileText").Text);
        Assert.Equal("CS2 - 2026-12-05 - Inferno highlights", Find<SelectableTextBlock>(window, "TitleText").Text);
        Assert.Contains("Keeps 6 of 6 fight", Find<TextBlock>(window, "KeptText").Text, StringComparison.Ordinal);

        // Min kills 3 keeps only the rounds with three or more.
        Find<NumericUpDown>(window, "MinKills").Value = 3;
        Dispatcher.UIThread.RunJobs();
        Assert.Contains("Keeps 2 of 6 fight", Find<TextBlock>(window, "KeptText").Text, StringComparison.Ordinal);
    }

    [AvaloniaFact]
    public void Renaming_in_the_inspector_names_the_file_and_title_alike()
    {
        MainWindow window = Open();
        TextBox name = Find<TextBox>(window, "NameBox");
        name.Text = "Inferno, the good one";
        name.RaiseEvent(new Avalonia.Input.KeyEventArgs { RoutedEvent = Avalonia.Input.InputElement.KeyDownEvent, Key = Avalonia.Input.Key.Enter });
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("Inferno, the good one.mp4", Find<SelectableTextBlock>(window, "FileText").Text);
        Assert.Equal("Inferno, the good one", Find<SelectableTextBlock>(window, "TitleText").Text);
        Assert.True(Find<Button>(window, "ResetName").IsVisible);
    }

    [AvaloniaFact]
    public void Filters_count_their_clips_and_select_menu_respects_them()
    {
        MainWindow window = Open();

        // Select "Nothing", then "Everything shown".
        Find<MenuItem>(window, "SelectNone").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.All(Rows(window), r => Assert.False(r.IsChecked));
        Find<MenuItem>(window, "SelectAll").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.All(Rows(window), r => Assert.True(r.IsChecked));
        Find<MenuItem>(window, "SelectInvert").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(MenuItem.ClickEvent));
        Assert.All(Rows(window), r => Assert.False(r.IsChecked));
        Assert.Equal("Nothing ticked", Find<Button>(window, "Go").Content);
    }

    [AvaloniaFact]
    public void Settings_naming_examples_follow_the_boxes()
    {
        var settings = new Core.Configuration.AppSettings { GameNames = new Dictionary<string, string> { ["730"] = "CS2" } };
        var window = new SettingsWindow(settings, null, SettingsPage.Naming);
        window.Show();

        TextBox title = Find<TextBox>(window, "HighlightsTitle");
        title.Text = "{game} on {map}";
        Dispatcher.UIThread.RunJobs();

        Assert.Equal("CS2 on Inferno", Find<TextBlock>(window, "HighlightsTitleExample").Text);
        Assert.True(Find<StackPanel>(window, "NamingPage").IsVisible);
        Assert.False(Find<StackPanel>(window, "LibraryPage").IsVisible);
    }

    [AvaloniaFact]
    public void A_fixed_startup_view_wins_over_the_last_one_used_and_the_toggle_still_records()
    {
        var state = _library.State(s =>
        {
            s.StartupView = Core.Configuration.StartupView.List;
            s.LibraryView = Core.Configuration.LibraryView.Grid;
        });
        var window = new MainWindow(state) { Width = 1280, Height = 780 };
        window.Show();
        Settle(window);
        Assert.True(Find<RadioButton>(window, "ViewList").IsChecked);
        Assert.Contains("clips", Find<ListBox>(window, "Clips").Classes);
        // Opening in the fixed view does not count as using it.
        Assert.Equal(Core.Configuration.LibraryView.Grid, state.Settings.LibraryView);

        Find<RadioButton>(window, "ViewGrid").IsChecked = true;
        Settle(window);
        Assert.Equal(Core.Configuration.LibraryView.Grid, state.Settings.LibraryView);
        Assert.Equal(Core.Configuration.StartupView.List, state.Settings.StartupView);
    }

    [AvaloniaFact]
    public void Settings_saves_the_startup_view()
    {
        var settings = new Core.Configuration.AppSettings();
        var window = new SettingsWindow(settings, null, SettingsPage.Library);
        window.Show();
        ComboBox box = Find<ComboBox>(window, "StartupViewBox");
        Assert.Equal(SettingsWindow.LastUsedViewLabel, box.SelectedItem);

        box.SelectedItem = SettingsWindow.GridViewLabel;
        Find<Button>(window, "OkButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(Core.Configuration.StartupView.Grid, settings.StartupView);
    }

    [AvaloniaFact]
    public void Settings_cancel_changes_nothing_and_save_writes_through()
    {
        var settings = new Core.Configuration.AppSettings();
        string before = settings.YouTubeHighlightsTitleTemplate;

        var cancelled = new SettingsWindow(settings, null, SettingsPage.Naming);
        cancelled.Show();
        Find<TextBox>(cancelled, "HighlightsTitle").Text = "changed";
        Find<Button>(cancelled, "CancelButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal(before, settings.YouTubeHighlightsTitleTemplate);

        var saved = new SettingsWindow(settings, null, SettingsPage.Naming);
        saved.Show();
        Find<TextBox>(saved, "HighlightsTitle").Text = "changed";
        Find<Button>(saved, "OkButton").RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
        Assert.Equal("changed", settings.YouTubeHighlightsTitleTemplate);
    }

    [AvaloniaFact]
    public void Closing_the_log_hides_it_rather_than_losing_it()
    {
        MainWindow main = Open();
        var log = new LogWindow();
        log.Show(main);
        log.Append(Core.Execution.LogLevel.Info, "kept");

        log.Close();
        Dispatcher.UIThread.RunJobs();

        Assert.False(log.IsVisible);
        Assert.Single((System.Collections.IEnumerable)Find<ListBox>(log, "Lines").ItemsSource! is var items ? items.Cast<object>() : Array.Empty<object>());
    }
}
