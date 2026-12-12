using Avalonia.Controls;
using Avalonia.Platform.Storage;
using SteamRecordingCompanion.Core.Configuration;
using SteamRecordingCompanion.Core.Execution;
using SteamRecordingCompanion.Core.Highlights;
using SteamRecordingCompanion.Core.Steam;
using SteamRecordingCompanion.Core.Youtube;

namespace SteamRecordingCompanion.Gui;

/// <summary>The settings pages, in the order the work meets them.</summary>
public enum SettingsPage { Library, Highlights, Naming, YouTube, Upscale, Output }

/// <summary>
/// Options. Nothing is written until Save, so Cancel really does leave everything as it was.
/// </summary>
public sealed partial class SettingsWindow : Window
{
    private readonly AppSettings _settings;

    /// <summary>The clip the Naming examples describe: the one selected in the main window, if any.</summary>
    private readonly ClipListing? _sample;

    /// <summary>Where a clicked placeholder goes: the template box last typed in.</summary>
    private TextBox? _lastTemplate;

    private static readonly string[] PlaceholderNames =
    {
        "{game}", "{recording_date}", "{recording_time}", "{map}", "{mode}", "{round}",
        "{highlight}", "{highlight_full}", "{weapon}", "{kills}", "{fights}", "{count}", "{clip_name}",
    };

    private const string OffLabel = "Off (upload as recorded)";
    private const string SinceLastSessionLabel = "Recorded since last session";
    private const string TodayLabel = "Recorded today";
    private const string NothingLabel = "Nothing";
    private const string KeepLabel = "Keep as the template builds it";
    private const string DateOnlyLabel = "Date only (drop the time)";
    private const string NoneLabel = "Remove date and time";

    // Required by the XAML loader's designer.
    public SettingsWindow() : this(new AppSettings(), null, SettingsPage.Library) { }

    public SettingsWindow(AppSettings settings, ClipListing? sample, SettingsPage page)
    {
        _settings = settings;
        _sample = sample;

        InitializeComponent();

        Aspect.ItemsSource = WithCurrent(new[] { "16:9", "4:3", "21:9" }, settings.TargetDisplayAspect);
        Privacy.ItemsSource = new[] { "private", "unlisted", "public" };
        Upscale.ItemsSource = new[] { OffLabel, "1080p", "1440p" };
        TimestampBox.ItemsSource = new[] { KeepLabel, DateOnlyLabel, NoneLabel };
        LaunchBox.ItemsSource = new[] { SinceLastSessionLabel, TodayLabel, NothingLabel };
        StartupViewBox.ItemsSource = new[] { LastUsedViewLabel, GridViewLabel, ListViewLabel, SessionsViewLabel };
        CredentialsNote.Text = $"Credentials and sign-in tokens live in {AppPaths.DataDirectory}";

        Nav.SelectionChanged += (_, _) => ShowPage((SettingsPage)Math.Max(0, Nav.SelectedIndex));
        Nav.SelectedIndex = (int)page;
        ShowPage(page);

        foreach (string name in PlaceholderNames)
        {
            var chip = new Button
            {
                // A TextBlock, not a string: a button reads "_" in a string as an access key,
                // which turned {recording_date} into {recordingdate}.
                Content = new TextBlock { Text = name },
                Classes = { "quiet" },
                FontFamily = (Avalonia.Media.FontFamily)this.FindResource("Mono")!,
                FontSize = 11,
                Padding = new Avalonia.Thickness(7, 2),
                Margin = new Avalonia.Thickness(0, 0, 4, 4),
            };
            chip.Click += (_, _) => Insert(name);
            Placeholders.Children.Add(chip);
        }

        foreach (TextBox box in Templates())
        {
            box.GotFocus += (_, _) => _lastTemplate = box;
            box.TextChanged += (_, _) => UpdateExamples();
        }
        GameNames.TextChanged += (_, _) => UpdateExamples();

        BrowseInput.Click += async (_, _) => await BrowseAsync(InputFolder, "Folder holding your Steam recordings");
        BrowseOutput.Click += async (_, _) => await BrowseAsync(OutputFolder, "Where finished videos are written");

        OkButton.Click += (_, _) => { Apply(); Close(true); };
        CancelButton.Click += (_, _) => Close(false);

        ApplyToUi();
        UpdateExamples();
    }

    private TextBox[] Templates() => new[]
    {
        ClipFileName, ClipTitle, HighlightsFileName, HighlightsTitle, CompilationFileName, CompilationTitle,
    };

    private void ShowPage(SettingsPage page)
    {
        LibraryPage.IsVisible = page == SettingsPage.Library;
        HighlightsPage.IsVisible = page == SettingsPage.Highlights;
        NamingPage.IsVisible = page == SettingsPage.Naming;
        YouTubePage.IsVisible = page == SettingsPage.YouTube;
        UpscalePage.IsVisible = page == SettingsPage.Upscale;
        OutputPage.IsVisible = page == SettingsPage.Output;
        Scroller.Offset = default;
    }

    private static string[] WithCurrent(string[] items, string current) =>
        items.Contains(current) || string.IsNullOrWhiteSpace(current) ? items : items.Append(current).ToArray();

    private void Insert(string placeholder)
    {
        TextBox box = _lastTemplate ?? HighlightsTitle;
        string text = box.Text ?? string.Empty;
        int at = Math.Clamp(box.CaretIndex, 0, text.Length);
        box.Text = text.Insert(at, placeholder);
        box.Focus();
        box.CaretIndex = at + placeholder.Length;
    }

    private async Task BrowseAsync(TextBox target, string title)
    {
        IStorageFolder? start = Directory.Exists(target.Text)
            ? await StorageProvider.TryGetFolderFromPathAsync(target.Text!)
            : null;

        IReadOnlyList<IStorageFolder> picked = await StorageProvider.OpenFolderPickerAsync(new FolderPickerOpenOptions
        {
            Title = title,
            AllowMultiple = false,
            SuggestedStartLocation = start,
        });

        if (picked.Count > 0 && picked[0].TryGetLocalPath() is { } path) target.Text = path;
    }

    /// <summary>
    /// The example under every Naming box, built from the clip selected in the main window - or,
    /// with none, a made-up Inferno quad kill - by the same expansion a run uses.
    /// </summary>
    private void UpdateExamples()
    {
        string game;
        DateTimeOffset recorded;
        Highlight? highlight;

        if (_sample is { } sample)
        {
            game = sample.GameName;
            recorded = sample.RecordedAt;
            highlight = sample.Highlight;
            ExampleSource.Text = "Examples use the clip selected in the main window. A clip you renamed keeps its own name whatever these say.";
        }
        else
        {
            game = SteamApps.ParseOverrides(GameNames.Text ?? string.Empty).TryGetValue("730", out string? name) ? name : "CS2";
            recorded = DateTimeOffset.Now.Date.AddHours(21).AddMinutes(44);
            highlight = new Highlight { KillCount = 4, Weapon = "AK-47", Map = "Inferno", Mode = "Competitive", Round = 7 };
            ExampleSource.Text = "Examples use a made-up Inferno quad kill. Select a clip in the main window first to see your own.";
        }

        TitleTimestamp timestamp = TimestampFor(TimestampBox.SelectedItem as string);
        string remove = RemovePatterns.Text ?? string.Empty;

        string clipFile = ClipNaming.Expand(
            Or(ClipFileName, ClipNaming.DefaultTemplate), game, recorded, highlight) + ".mp4";
        ClipFileExample.Text = clipFile;
        ClipTitleExample.Text = TitleTemplate.Expand(
            Or(ClipTitle, TitleTemplate.DefaultClipTitle), clipFile, timestamp, remove,
            highlight: highlight, recordedAt: recorded, game: game);

        string reelFile = ClipNaming.Expand(
            Or(HighlightsFileName, ClipNaming.DefaultHighlightsTemplate), game, recorded, highlight,
            count: 1, clipName: Path.GetFileNameWithoutExtension(clipFile), fights: 4) + ".mp4";
        HighlightsFileExample.Text = reelFile;
        HighlightsTitleExample.Text = TitleTemplate.Expand(
            Or(HighlightsTitle, TitleTemplate.DefaultHighlightsTitle), reelFile, timestamp, remove,
            highlight: highlight, recordedAt: recorded, game: game, count: 1, fights: 4);

        string joinedFile = ClipNaming.Expand(
            Or(CompilationFileName, ClipNaming.DefaultCompilationTemplate), game, recorded, null,
            count: 3, fights: 7) + ".mp4";
        CompilationFileExample.Text = joinedFile;
        CompilationTitleExample.Text = TitleTemplate.Expand(
            Or(CompilationTitle, TitleTemplate.DefaultCompilationTitle), joinedFile, timestamp, remove,
            highlight: null, recordedAt: recorded, game: game, count: 3, fights: 7);
    }

    /// <summary>What a template box holds, or the built-in default when it has been emptied.</summary>
    private static string Or(TextBox box, string fallback) =>
        string.IsNullOrWhiteSpace(box.Text) ? fallback : box.Text;

    internal const string LastUsedViewLabel = "The view used last";
    internal const string GridViewLabel = "Grid";
    internal const string ListViewLabel = "List";
    internal const string SessionsViewLabel = "Sessions";

    private static string LabelFor(StartupView view) => view switch
    {
        StartupView.Grid => GridViewLabel,
        StartupView.List => ListViewLabel,
        StartupView.Sessions => SessionsViewLabel,
        _ => LastUsedViewLabel,
    };

    private static StartupView StartupViewFor(string? label) => label switch
    {
        GridViewLabel => StartupView.Grid,
        ListViewLabel => StartupView.List,
        SessionsViewLabel => StartupView.Sessions,
        _ => StartupView.LastUsed,
    };

    private static string LabelFor(Core.Configuration.LaunchSelection selection) => selection switch
    {
        Core.Configuration.LaunchSelection.RecordedToday => TodayLabel,
        Core.Configuration.LaunchSelection.None => NothingLabel,
        _ => SinceLastSessionLabel,
    };

    private static Core.Configuration.LaunchSelection SelectionFor(string? label) => label switch
    {
        TodayLabel => Core.Configuration.LaunchSelection.RecordedToday,
        NothingLabel => Core.Configuration.LaunchSelection.None,
        _ => Core.Configuration.LaunchSelection.SinceLastSession,
    };

    private static string LabelFor(TitleTimestamp timestamp) => timestamp switch
    {
        Core.Youtube.TitleTimestamp.DateOnly => DateOnlyLabel,
        Core.Youtube.TitleTimestamp.None => NoneLabel,
        _ => KeepLabel,
    };

    private static TitleTimestamp TimestampFor(string? label) => label switch
    {
        DateOnlyLabel => Core.Youtube.TitleTimestamp.DateOnly,
        NoneLabel => Core.Youtube.TitleTimestamp.None,
        _ => Core.Youtube.TitleTimestamp.Keep,
    };

    /// <summary>
    /// The enum's names cannot be shown as they are - a member may not begin with a digit - and
    /// the persisted value is the name, so the two are mapped rather than parsed from the text.
    /// </summary>
    private static string LabelFor(YouTubeUpscale upscale) => upscale switch
    {
        YouTubeUpscale.To1080p => "1080p",
        YouTubeUpscale.To1440p => "1440p",
        _ => OffLabel,
    };

    private static YouTubeUpscale UpscaleFor(string? label) => label switch
    {
        "1080p" => YouTubeUpscale.To1080p,
        "1440p" => YouTubeUpscale.To1440p,
        _ => YouTubeUpscale.Off,
    };

    private void ApplyToUi()
    {
        InputFolder.Text = _settings.InputFolder;
        OutputFolder.Text = _settings.OutputFolder;
        LaunchBox.SelectedItem = LabelFor(_settings.LaunchSelection);
        StartupViewBox.SelectedItem = LabelFor(_settings.StartupView);
        MaxClipSeconds.Value = Math.Clamp(_settings.MaxClipSeconds, 1, 3600);
        IncludeLong.IsChecked = _settings.IncludeLongClips;
        RespectCrop.IsChecked = _settings.RespectSteamCrop;
        SkipProcessed.IsChecked = _settings.SkipAlreadyProcessed;

        Lead.Value = Math.Clamp(_settings.HighlightLeadSeconds, 0, 60);
        Tail.Value = Math.Clamp(_settings.HighlightTailSeconds, 0, 60);
        MinKills.Value = Math.Clamp(_settings.HighlightMinKillsPerRound, 1, 5);
        Intro.Value = Math.Clamp(_settings.HighlightIntroSeconds, 0, 120);
        Outro.Value = Math.Clamp(_settings.HighlightOutroSeconds, 0, 120);
        IncludeWarmup.IsChecked = _settings.HighlightIncludeWarmup;
        UneditedAsKills.IsChecked = _settings.UneditedClipsStartAsKills;

        ClipFileName.Text = _settings.ClipFileNameTemplate;
        ClipTitle.Text = _settings.YouTubeClipTitleTemplate;
        HighlightsFileName.Text = _settings.HighlightsFileNameTemplate;
        HighlightsTitle.Text = _settings.YouTubeHighlightsTitleTemplate;
        CompilationFileName.Text = _settings.CompilationFileNameTemplate;
        CompilationTitle.Text = _settings.YouTubeCompilationTitleTemplate;
        GameNames.Text = SteamApps.FormatOverrides(_settings.GameNames);

        Description.Text = _settings.YouTubeDescriptionTemplate;
        Tags.Text = _settings.YouTubeTags;
        Privacy.SelectedItem = _settings.YouTubePrivacyStatus;
        if (Privacy.SelectedIndex < 0) Privacy.SelectedIndex = 0;
        CategoryId.Text = _settings.YouTubeCategoryId;
        MadeForKids.IsChecked = _settings.YouTubeMadeForKids;
        AgeRestricted.IsChecked = _settings.YouTubeAgeRestricted;
        TimestampBox.SelectedItem = LabelFor(_settings.YouTubeTitleTimestamp);
        RemovePatterns.Text = _settings.YouTubeRemoveTextPatterns;

        Upscale.SelectedItem = LabelFor(_settings.YouTubeUpscale);
        UseHardware.IsChecked = _settings.UseHardwareEncoder;

        Aspect.SelectedItem = _settings.TargetDisplayAspect;
        if (Aspect.SelectedIndex < 0) Aspect.SelectedIndex = 0;
        FastStart.IsChecked = _settings.FastStart;

        TimestampBox.SelectionChanged += (_, _) => UpdateExamples();
        RemovePatterns.TextChanged += (_, _) => UpdateExamples();
    }

    private void Apply()
    {
        _settings.InputFolder = (InputFolder.Text ?? string.Empty).Trim();
        _settings.OutputFolder = (OutputFolder.Text ?? string.Empty).Trim();
        _settings.LaunchSelection = SelectionFor(LaunchBox.SelectedItem as string);
        _settings.StartupView = StartupViewFor(StartupViewBox.SelectedItem as string);
        _settings.MaxClipSeconds = (int)(MaxClipSeconds.Value ?? 120);
        _settings.IncludeLongClips = IncludeLong.IsChecked == true;
        _settings.RespectSteamCrop = RespectCrop.IsChecked == true;
        _settings.SkipAlreadyProcessed = SkipProcessed.IsChecked == true;

        _settings.HighlightLeadSeconds = (int)(Lead.Value ?? 3);
        _settings.HighlightTailSeconds = (int)(Tail.Value ?? 3);
        _settings.HighlightMinKillsPerRound = (int)(MinKills.Value ?? 1);
        _settings.HighlightIntroSeconds = (int)(Intro.Value ?? 0);
        _settings.HighlightOutroSeconds = (int)(Outro.Value ?? 0);
        _settings.HighlightIncludeWarmup = IncludeWarmup.IsChecked == true;
        _settings.UneditedClipsStartAsKills = UneditedAsKills.IsChecked == true;

        // A blank box means "give me the default back", not "name every file Clip".
        _settings.ClipFileNameTemplate = Or(ClipFileName, ClipNaming.DefaultTemplate);
        _settings.YouTubeClipTitleTemplate = Or(ClipTitle, TitleTemplate.DefaultClipTitle);
        _settings.HighlightsFileNameTemplate = Or(HighlightsFileName, ClipNaming.DefaultHighlightsTemplate);
        _settings.YouTubeHighlightsTitleTemplate = Or(HighlightsTitle, TitleTemplate.DefaultHighlightsTitle);
        _settings.CompilationFileNameTemplate = Or(CompilationFileName, ClipNaming.DefaultCompilationTemplate);
        _settings.YouTubeCompilationTitleTemplate = Or(CompilationTitle, TitleTemplate.DefaultCompilationTitle);
        _settings.GameNames = SteamApps.ParseOverrides(GameNames.Text ?? string.Empty);

        _settings.YouTubeDescriptionTemplate = Description.Text ?? string.Empty;
        _settings.YouTubeTags = Tags.Text ?? string.Empty;
        _settings.YouTubePrivacyStatus = Privacy.SelectedItem as string ?? "private";
        _settings.YouTubeCategoryId = string.IsNullOrWhiteSpace(CategoryId.Text) ? "20" : CategoryId.Text.Trim();
        _settings.YouTubeMadeForKids = MadeForKids.IsChecked == true;
        _settings.YouTubeAgeRestricted = AgeRestricted.IsChecked == true;
        _settings.YouTubeTitleTimestamp = TimestampFor(TimestampBox.SelectedItem as string);
        _settings.YouTubeRemoveTextPatterns = RemovePatterns.Text ?? string.Empty;

        _settings.YouTubeUpscale = UpscaleFor(Upscale.SelectedItem as string);
        _settings.UseHardwareEncoder = UseHardware.IsChecked == true;

        _settings.TargetDisplayAspect = Aspect.SelectedItem as string ?? "16:9";
        _settings.FastStart = FastStart.IsChecked == true;
    }
}
