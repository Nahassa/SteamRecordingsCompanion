using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Headless.XUnit;
using Avalonia.Styling;
using Avalonia.Threading;
using SteamRecordingCompanion.Core.Execution;
using Xunit;

namespace SteamRecordingCompanion.Gui.Tests;

/// <summary>
/// Renders each window to a PNG, so a layout change can be looked at before it ships. Writes
/// only when SCREENSHOT_DIR is set; otherwise these still run, as a check that every window
/// renders without throwing.
/// </summary>
public class Screenshots : IDisposable
{
    private readonly SampleLibrary _library = new();

    public Screenshots()
    {
        foreach (SampleLibrary.Sample sample in SampleLibrary.Default()) _library.Write(sample);
    }

    public void Dispose()
    {
        _library.Dispose();
        GC.SuppressFinalize(this);
    }

    private static void Settle()
    {
        for (int i = 0; i < 30; i++)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(10);
        }
        AvaloniaHeadlessPlatform.ForceRenderTimerTick();
        Dispatcher.UIThread.RunJobs();
    }

    private static void Save(Window window, string name)
    {
        Settle();
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        if (Environment.GetEnvironmentVariable("SCREENSHOT_DIR") is { Length: > 0 } dir)
        {
            Directory.CreateDirectory(dir);
            frame!.Save(Path.Combine(dir, name + ".png"));
        }
    }

    private MainWindow Main(ThemeVariant theme, Core.Configuration.LibraryView view = Core.Configuration.LibraryView.Grid)
    {
        Application.Current!.RequestedThemeVariant = theme;
        var window = new MainWindow(_library.State(s => { s.KillHighlightsOnly = true; s.LibraryView = view; })) { Width = 1280, Height = 780 };
        window.Show();
        Settle();

        // One whole clip among the reels, to show a mixed run.
        var rows = ((IEnumerable<ClipRow>)window.FindControl<ListBox>("Clips")!.ItemsSource!).ToList();
        rows.Single(r => r.Detail.StartsWith("Nuke", StringComparison.Ordinal)).Mode = ClipMode.Whole;
        rows.Single(r => r.Detail.StartsWith("Dust", StringComparison.Ordinal)).IsChecked = true;
        rows.Single(r => r.Detail.StartsWith("Dust", StringComparison.Ordinal)).Mode = ClipMode.Whole;
        window.FindControl<NumericUpDown>("Outro")!.Value = 6;
        return window;
    }

    [AvaloniaFact]
    public void Main_window_dark() => Save(Main(ThemeVariant.Dark), "main-dark");

    /// <summary>The list view: one row per clip, with its own Whole/Highlights switch.</summary>
    [AvaloniaFact]
    public void Main_window_list_dark() => Save(Main(ThemeVariant.Dark, Core.Configuration.LibraryView.List), "main-list-dark");

    [AvaloniaFact]
    public void Main_window_light() => Save(Main(ThemeVariant.Light), "main-light");

    /// <summary>An uploaded clip selected: the right panel links to its video.</summary>
    [AvaloniaFact]
    public void Main_window_uploaded_dark()
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        AppState state = _library.State();
        Core.Steam.ClipFolder dust = Core.Steam.ClipFolder.Discover(_library.Root)
            .Single(c => File.ReadAllText(c.TimelinePath!).Contains("\"Dust II\"", StringComparison.Ordinal));
        string output = Path.Combine(_library.Output, "Dust II.mp4");
        File.WriteAllText(output, "video");
        state.Processed.MarkRemuxed(dust.Manifest.Id, dust.FolderName, "CS2 - Dust II", output);
        state.Processed.MarkUploaded(dust.Manifest.Id, "dQw4w9WgXcQ");

        var window = new MainWindow(state) { Width = 1280, Height = 780 };
        window.Show();
        Settle();
        var list = window.FindControl<ListBox>("Clips")!;
        list.SelectedItem = ((IEnumerable<ClipRow>)list.ItemsSource!).Single(r => r.Detail.StartsWith("Dust", StringComparison.Ordinal));
        Save(window, "main-uploaded-dark");
    }

    /// <summary>A clip whose upload failed: the reason in the right panel, and Run offering the finished file.</summary>
    [AvaloniaFact]
    public void Main_window_upload_failed_dark()
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        AppState state = _library.State(s => s.EnableYouTubeUpload = true, useYouTube: true);
        Core.Steam.ClipFolder dust = Core.Steam.ClipFolder.Discover(_library.Root)
            .Single(c => File.ReadAllText(c.TimelinePath!).Contains("\"Dust II\"", StringComparison.Ordinal));
        string output = Path.Combine(_library.Output, "Dust II.mp4");
        File.WriteAllText(output, "video");
        state.Processed.MarkRemuxed(dust.Manifest.Id, dust.FolderName, "CS2 - Dust II", output,
            cutSignature: Core.Execution.CutSignature.Of(Core.Execution.CutKind.Remux, joined: false, state.Settings));
        state.Processed.MarkUploadFailed(dust.Manifest.Id, "The request cannot be completed because you have exceeded your quota.");

        var window = new MainWindow(state) { Width = 1280, Height = 780 };
        window.Show();
        Settle();
        var list = window.FindControl<ListBox>("Clips")!;
        var rows = ((IEnumerable<ClipRow>)list.ItemsSource!).ToList();
        ClipRow row = rows.Single(r => r.Detail.StartsWith("Dust", StringComparison.Ordinal));
        foreach (ClipRow r in rows) r.IsChecked = ReferenceEquals(r, row);
        row.Mode = Core.Execution.ClipMode.Whole;
        list.SelectedItem = row;
        Save(window, "main-upload-failed-dark");
    }

    /// <summary>A clean install: no folders set, so the list asks for the Steam recording folder.</summary>
    [AvaloniaFact]
    public void Main_window_first_run_dark()
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        var window = new MainWindow(_library.State(s => { s.InputFolder = string.Empty; s.OutputFolder = string.Empty; }))
        {
            Width = 1280, Height = 780,
        };
        window.Show();
        Save(window, "main-first-run-dark");
    }

    /// <summary>
    /// A match reel being edited: zoomed in on a fight, the fight dropped (dashed), and a section
    /// marked by hand after it, selected with its edge handles.
    /// </summary>
    [AvaloniaFact]
    public void Main_window_editing_dark()
    {
        MainWindow window = Main(ThemeVariant.Dark);
        var list = window.FindControl<ListBox>("Clips")!;
        var rows = ((IEnumerable<ClipRow>)list.ItemsSource!).ToList();
        list.SelectedItem = rows.Single(r => r.Detail.StartsWith("Inferno", StringComparison.Ordinal));
        Settle();
        window.FindControl<ScrollViewer>("InspectorScroll")!.ScrollToEnd();
        Settle();

        var timeline = window.FindControl<KillTimeline>("Timeline")!;
        var fight = timeline.Preview!.Runs.Where(r => r.Kind == Core.Steam.RunKind.Fight).Skip(1).First();
        timeline.ZoomTo(fight.Span.Start - 6, fight.Span.End + 30);
        Settle();

        Avalonia.Point Spot(double seconds)
        {
            var view = timeline.View;
            double x = (seconds - view.Start) * timeline.Bounds.Width / view.Length;
            return timeline.TranslatePoint(new Avalonia.Point(x, timeline.Bounds.Height / 2), window)!.Value;
        }

        // Drop the fight: it stays on the strip, dashed, to be clicked back.
        window.MouseDown(Spot(fight.Span.Start + 1.5), Avalonia.Input.MouseButton.Right);
        window.MouseUp(Spot(fight.Span.Start + 1.5), Avalonia.Input.MouseButton.Right);
        Settle();

        // Mark a section after it: a section just marked is left selected, handles showing.
        Avalonia.Point from = Spot(fight.Span.End + 7.5), to = Spot(fight.Span.End + 22.5);
        window.MouseDown(from, Avalonia.Input.MouseButton.Left);
        window.MouseMove(to);
        window.MouseUp(to, Avalonia.Input.MouseButton.Left);
        Settle();

        Save(window, "main-editing-dark");
    }

    /// <summary>An unedited two-minute clip, cut to its kills, with the per-clip choice showing.</summary>
    [AvaloniaFact]
    public void Main_window_short_reel_dark()
    {
        var day = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        _library.Write(new SampleLibrary.Sample("Overpass", 730, day.AddHours(23), 120,
            new[] { (1, 70.0, 1), (1, 95, 2) }, Avalonia.Media.Color.Parse("#556677")));

        MainWindow window = Main(ThemeVariant.Dark);
        var list = window.FindControl<ListBox>("Clips")!;
        var rows = ((IEnumerable<ClipRow>)list.ItemsSource!).ToList();
        list.SelectedItem = rows.Single(r => r.Detail.StartsWith("Overpass", StringComparison.Ordinal));
        Settle();
        window.FindControl<ScrollViewer>("InspectorScroll")?.ScrollToEnd();
        Save(window, "main-short-reel-dark");
    }

    /// <summary>The session view: one row per recording session, the Inferno one holding two clips.</summary>
    [AvaloniaFact]
    public void Main_window_sessions_dark()
    {
        (SampleLibrary.Sample clip, SampleLibrary.Sample session) = SampleLibrary.SecondInInferno();
        _library.Write(clip, within: session);
        Save(Main(ThemeVariant.Dark, Core.Configuration.LibraryView.Sessions), "main-sessions-dark");
    }

    [AvaloniaFact]
    public void Settings_naming_dark()
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        var window = new SettingsWindow(
            _library.State().Settings, null, SettingsPage.Naming) { Width = 900, Height = 760 };
        window.Show();
        Save(window, "settings-naming-dark");
    }

    [AvaloniaFact]
    public void Settings_library_light()
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Light;
        var window = new SettingsWindow(
            _library.State().Settings, null, SettingsPage.Library) { Width = 900, Height = 660 };
        window.Show();
        Save(window, "settings-library-light");
    }

    [AvaloniaFact]
    public void Narrow_main_window()
    {
        Application.Current!.RequestedThemeVariant = ThemeVariant.Dark;
        MainWindow window = Main(ThemeVariant.Dark);
        window.Width = 900;
        window.Height = 640;
        Save(window, "main-narrow-dark");
    }
}
