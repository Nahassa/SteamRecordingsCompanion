using System.Text.Json;
using System.Text.Json.Serialization;
using SteamRecordingCompanion.Core.Probing;

namespace SteamRecordingCompanion.Core.Configuration;

/// <summary>
/// Persisted settings. Small by design: with the pipeline reduced to a lossless remux there
/// are no encoder, resolution or colour options left to configure.
/// </summary>
public sealed class AppSettings
{
    public string InputFolder { get; set; } = string.Empty;
    public string OutputFolder { get; set; } = string.Empty;

    /// <summary>Display aspect the output should present at, as "N:D". 16:9 gives the stretched look.</summary>
    public string TargetDisplayAspect { get; set; } = "16:9";

    public bool FastStart { get; set; } = true;

    /// <summary>
    /// Clips shorter than this many seconds are included; a clip of exactly this length is not.
    /// Steam writes an untouched clip at exactly the recording buffer length, so anything
    /// shorter is one the user actually cropped. The buffer is a Steam setting rather than a
    /// fixed value, hence configurable here; the comparison is strict, so leaving this at the
    /// buffer length excludes untouched clips without needing a tolerance.
    /// </summary>
    public int MaxClipSeconds { get; set; } = 120;

    /// <summary>
    /// Also list clips at or above <see cref="MaxClipSeconds"/>, instead of only those below it.
    ///
    /// Off, the threshold behaves as it always has. On, the clips left at the full recording
    /// buffer come back into the list - which is what the kill-highlights cut is for, since an
    /// untouched clip is mostly the footage that cut throws away.
    /// </summary>
    public bool IncludeLongClips { get; set; }

    /// <summary>
    /// Footage kept before the first kill of a fight, in seconds, when cutting a clip down to its
    /// kills. Snaps outward to Steam's three-second chunks, which is the finest a copy can cut.
    /// </summary>
    public int HighlightLeadSeconds { get; set; } = 3;

    /// <summary>Footage kept after the last kill of a fight, in seconds. Snaps outward as well.</summary>
    public int HighlightTailSeconds { get; set; } = 3;

    /// <summary>
    /// What "Min kills/round" starts at on the main window. A default rather than a remembered
    /// value: the box can be changed for one run without changing what the next launch offers.
    /// </summary>
    public int HighlightMinKillsPerRound { get; set; } = 1;

    /// <summary>
    /// Seconds from the start of the clip kept as an intro, ahead of the first fight. 0 is off.
    /// The default for the main window's Intro box.
    /// </summary>
    public int HighlightIntroSeconds { get; set; }

    /// <summary>
    /// Seconds from the end of the clip kept as an outro, after the last fight. 0 is off. The
    /// default for the main window's Outro box.
    /// </summary>
    public int HighlightOutroSeconds { get; set; }

    /// <summary>
    /// Keeps kills from warmup, before the match has begun. Off by default: on a clip of a whole
    /// map they are the first thing in it, and they made every reel open on warmup footage.
    /// </summary>
    public bool HighlightIncludeWarmup { get; set; }

    /// <summary>Whether the main window shows clips as a grid of tiles or as a list.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LibraryView LibraryView { get; set; } = LibraryView.Grid;

    /// <summary>Settings → Library → "Open clips in": a fixed view, or the last one used.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public StartupView StartupView { get; set; } = StartupView.LastUsed;

    /// <summary>The view the main window opens in, from <see cref="StartupView"/> and the last one used.</summary>
    public LibraryView OpeningView() => StartupView switch
    {
        StartupView.Grid => LibraryView.Grid,
        StartupView.List => LibraryView.List,
        StartupView.Sessions => LibraryView.Sessions,
        _ => LibraryView,
    };

    /// <summary>"Kill highlights only" on the main window, remembered between sessions.</summary>
    public bool KillHighlightsOnly { get; set; }

    /// <summary>
    /// Clips left at exactly the recording buffer length - never trimmed in Steam - start cut
    /// down to their kills instead of in the remembered mode. Clips trimmed in Steam start whole:
    /// someone already chose what to keep.
    /// </summary>
    public bool UneditedClipsStartAsKills { get; set; } = true;

    /// <summary>"Stop before deaths" on the main window, remembered between sessions.</summary>
    public bool StopBeforeDeaths { get; set; }

    /// <summary>Which clips start out ticked when the list is read.</summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public LaunchSelection LaunchSelection { get; set; } = LaunchSelection.SinceLastSession;

    /// <summary>
    /// When the app was last closed, so "since last session" knows where the last one ended.
    /// Null until the app has been closed once.
    /// </summary>
    public DateTimeOffset? LastSessionEndedAt { get; set; }

    /// <summary>
    /// Cut the output down to the range cropped in Steam. Steam's crop point usually falls
    /// mid-GOP, so the cut lands on the nearest earlier keyframe: still a verbatim packet copy,
    /// never a re-encode, but up to a segment shorter than an exact frame cut would be.
    /// Turn off to keep the whole of every DASH segment the clip touches, which leaves the
    /// output a byte-for-byte copy of the complete source stream.
    /// </summary>
    public bool RespectSteamCrop { get; set; } = true;

    /// <summary>
    /// Skip clips already handled, so Steam's clip list can be left alone instead of deleting
    /// clips there to avoid uploading the same highlight twice.
    /// </summary>
    public bool SkipAlreadyProcessed { get; set; } = true;

    /// <summary>
    /// Name for the file written from a Steam clip folder. Reading those folders replaces the
    /// export step, so the clip arrives with no name of its own. The time is part of the default
    /// because two double kills in one evening would otherwise collide, and it is the clip's own
    /// recorded moment rather than the run's, so reprocessing renames nothing.
    /// </summary>
    public string ClipFileNameTemplate { get; set; } = Highlights.ClipNaming.DefaultTemplate;

    /// <summary>
    /// YouTube title for a clip whose highlight is known. Deliberately carries no timestamp: the
    /// moment is sent as the video's recording date, where YouTube can use it, instead of being
    /// spent on title characters.
    /// </summary>
    public string YouTubeClipTitleTemplate { get; set; } = Youtube.TitleTemplate.DefaultClipTitle;

    /// <summary>
    /// Name for a compilation file. Its {count} counts the clips joined, and it carries no
    /// {map}, {round} or {highlight}: a video spanning several clips has no single one of those,
    /// and a default should not lean on the sanitiser to sweep up the gap.
    /// </summary>
    public string CompilationFileNameTemplate { get; set; } =
        Highlights.ClipNaming.DefaultCompilationTemplate;

    /// <summary>YouTube title for a compilation. Used for a highlights reel joined across clips too.</summary>
    public string YouTubeCompilationTitleTemplate { get; set; } =
        Youtube.TitleTemplate.DefaultCompilationTitle;

    /// <summary>
    /// Name for a reel cut down to one clip's fights. {clip_name} is that clip's own file name,
    /// so the default tracks the clip file name template rather than restating it.
    /// </summary>
    public string HighlightsFileNameTemplate { get; set; } =
        Highlights.ClipNaming.DefaultHighlightsTemplate;

    /// <summary>
    /// YouTube title for a reel cut down to one clip's fights. Before this existed every reel
    /// went out titled "1 clip compilation", which is the compilation title counting a single
    /// clip.
    /// </summary>
    public string YouTubeHighlightsTitleTemplate { get; set; } =
        Youtube.TitleTemplate.DefaultHighlightsTitle;

    /// <summary>
    /// Game names by Steam app id, e.g. "730" -> "Counter-Strike 2". A clip folder identifies its
    /// game only by id, so without an entry an unrecognised game is named "App 440". Only
    /// Counter-Strike 2 is built in, and anything set here wins over that.
    /// </summary>
    public Dictionary<string, string> GameNames { get; set; } = new();

    /// <summary>
    /// Where the window was last, and how the clip list and preview were divided. All zero means
    /// nothing has been saved yet, so the built-in layout is used.
    ///
    /// The position is only honoured when it still lands on an attached screen: a window restored
    /// onto a monitor that has since been unplugged is a window that cannot be got back.
    /// </summary>
    public int WindowWidth { get; set; }

    public int WindowHeight { get; set; }
    public int WindowLeft { get; set; }
    public int WindowTop { get; set; }
    public bool WindowMaximized { get; set; }

    /// <summary>Where the splitter between the clip list and the preview sat.</summary>
    public int SplitterDistance { get; set; }

    public bool EnableYouTubeUpload { get; set; }
    public string YouTubeDescriptionTemplate { get; set; } = "Recorded {recording_date}";
    public string YouTubeTags { get; set; } = "gaming,gameplay";
    public string YouTubePrivacyStatus { get; set; } = "private";
    public string YouTubeCategoryId { get; set; } = "20";
    public bool YouTubeMadeForKids { get; set; }
    public bool YouTubeAgeRestricted { get; set; }
    /// <summary>
    /// The old form of <see cref="YouTubeTitleTimestamp"/>, kept only so a settings file written
    /// before the change still loads. Translated once on load and then cleared; nothing reads it.
    /// </summary>
    public bool YouTubeRemoveDateFromFilename { get; set; }

    /// <summary>
    /// What happens to a timestamp a title inherited from the file it was built from. See
    /// <see cref="Youtube.TitleTimestamp"/>.
    ///
    /// Worth having separately from the templates because a file name has to carry the time - it
    /// is what stops two clips from one evening colliding - while a title does not, and a title
    /// built from {filename} or {clip} cannot drop it by editing the template.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public Youtube.TitleTimestamp YouTubeTitleTimestamp { get; set; } = Youtube.TitleTimestamp.Keep;

    public string YouTubeRemoveTextPatterns { get; set; } = string.Empty;

    /// <summary>
    /// Scale the video up before uploading, to clear a YouTube ladder rung this footage falls just
    /// short of. See <see cref="Configuration.YouTubeUpscale"/> for the measurements.
    ///
    /// Off by default, and off is the only setting that uploads the untouched stream. The file kept
    /// on disk is the lossless one either way: the scaled copy is a temporary, uploaded and deleted.
    /// </summary>
    [JsonConverter(typeof(JsonStringEnumConverter))]
    public YouTubeUpscale YouTubeUpscale { get; set; } = YouTubeUpscale.Off;

    /// <summary>
    /// Use the GPU's encoder for that scaling when it can actually do it.
    ///
    /// Only honoured after a real trial encode of the exact option set succeeds; a machine without
    /// the hardware, or an FFmpeg without the flags, falls back to software and says so in the log.
    /// Worth very little in quality - the whole encoder field measured 0.19 dB apart - so this is a
    /// speed setting wearing a quality setting's clothes.
    /// </summary>
    public bool UseHardwareEncoder { get; set; }

    [JsonIgnore]
    public AspectRatio ParsedTargetAspect =>
        AspectRatio.TryParse(TargetDisplayAspect) ?? AspectRatio.Widescreen;

    [JsonIgnore]
    public string[] ParsedTags =>
        YouTubeTags.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    /// <summary>
    /// Brings a settings file written before a setting changed shape up to date.
    ///
    /// The timestamp handling used to be a bool. Changing that property's type outright would have
    /// made every existing file fail to parse, and <see cref="Load"/> answers a parse failure with
    /// defaults - so one changed field would have quietly reset every other setting the user had
    /// ever chosen. The old property stays, is translated once, and is cleared.
    ///
    /// Idempotent: a file that is loaded but never saved translates to the same value next time.
    /// </summary>
    private void CarryLegacySettingsForward()
    {
        if (YouTubeRemoveDateFromFilename && YouTubeTitleTimestamp == Youtube.TitleTimestamp.Keep)
            YouTubeTitleTimestamp = Youtube.TitleTimestamp.None;

        YouTubeRemoveDateFromFilename = false;

        // A template still at the old default was never chosen; it is simply what shipped. Moving
        // it to the new default is what makes the change reach anyone at all, while a template
        // that was edited is left exactly as it was.
        if (HighlightsFileNameTemplate == Highlights.ClipNaming.LegacyHighlightsTemplate)
            HighlightsFileNameTemplate = Highlights.ClipNaming.DefaultHighlightsTemplate;

        if (YouTubeHighlightsTitleTemplate == Youtube.TitleTemplate.LegacyHighlightsTitle)
            YouTubeHighlightsTitleTemplate = Youtube.TitleTemplate.DefaultHighlightsTitle;
    }

    private static readonly JsonSerializerOptions Options = new() { WriteIndented = true };

    /// <summary>Loads settings, falling back to defaults. Never throws; reports trouble through <paramref name="onError"/>.</summary>
    public static AppSettings Load(string? path = null, Action<string>? onError = null)
    {
        path ??= AppPaths.SettingsFile;
        try
        {
            if (!File.Exists(path)) return new AppSettings();

            AppSettings settings =
                JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(path)) ?? new AppSettings();

            settings.CarryLegacySettingsForward();
            return settings;
        }
        catch (Exception ex)
        {
            onError?.Invoke($"Could not read settings ({ex.Message}); using defaults.");
            return new AppSettings();
        }
    }

    public void Save(string? path = null, Action<string>? onError = null)
    {
        path ??= AppPaths.SettingsFile;
        try
        {
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            File.WriteAllText(path, JsonSerializer.Serialize(this, Options));
        }
        catch (Exception ex)
        {
            onError?.Invoke($"Could not save settings: {ex.Message}");
        }
    }
}
