using System.Globalization;
using System.Text;
using Avalonia;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using SteamRecordingCompanion.Core.Configuration;

namespace SteamRecordingCompanion.Gui.Tests;

/// <summary>
/// A Steam recording folder on disk, written the way Steam writes one - clip.pb, a timeline, DASH
/// chunk files and a thumbnail - so the window reads it through the same code as a real one.
/// The chunks are one byte each: nothing here is ever played.
/// </summary>
public sealed class SampleLibrary : IDisposable
{
    public string Root { get; } = Path.Combine(Path.GetTempPath(), "sclip-gui-" + Guid.NewGuid().ToString("N"));
    public string Output => Path.Combine(Root, "out");
    public string Data => Path.Combine(Root, "data");

    /// <summary>A whole match: kills spread over rounds, one of them an ace.</summary>
    public sealed record Sample(
        string Map, int AppId, DateTimeOffset Start, int Seconds, (int Round, double At, int Kills)[] Fights, Color Tint);

    public SampleLibrary()
    {
        Directory.CreateDirectory(Path.Combine(Root, "clips"));
        Directory.CreateDirectory(Output);
        Directory.CreateDirectory(Data);
    }

    public static IReadOnlyList<Sample> Default()
    {
        var day = new DateTimeOffset(2026, 12, 5, 0, 0, 0, TimeSpan.Zero);
        return new[]
        {
            new Sample("Inferno", 730, day.AddHours(21).AddMinutes(44), 2292,
                new[] { (2, 210.0, 1), (4, 455, 2), (7, 860, 4), (9, 1130, 1), (13, 1610, 3), (18, 2180, 1) },
                Color.Parse("#7A5A3A")),
            new Sample("Nuke", 730, day.AddHours(20).AddMinutes(51), 2463,
                new[] { (3, 300.0, 2), (8, 1010, 1), (11, 1400, 5), (16, 2050, 2) },
                Color.Parse("#5E6E7C")),
            new Sample("Dust II", 730, day.AddDays(-1).AddHours(22).AddMinutes(10), 52,
                new[] { (14, 20.0, 5) },
                Color.Parse("#B08A50")),
            new Sample("Mirage", 730, day.AddDays(-6).AddHours(20), 2200,
                new[] { (5, 600.0, 3), (12, 1500, 1) },
                Color.Parse("#8A6A4A")),
            new Sample("Ancient", 730, day.AddDays(-7).AddHours(19).AddMinutes(40), 1998,
                new[] { (6, 700.0, 2) },
                Color.Parse("#4F6A55")),
        };
    }

    /// <summary>A short clip saved later in the Inferno session, the first of <see cref="Default"/>.</summary>
    public static (Sample Clip, Sample Session) SecondInInferno()
    {
        Sample inferno = Default()[0];
        return (new Sample("Inferno", 730, inferno.Start.AddSeconds(1600), 40,
            new[] { (13, 10.0, 3) }, Color.Parse("#8C5E3C")), inferno);
    }

    public AppState State(Action<AppSettings>? arrange = null, bool useYouTube = false)
    {
        var settings = new AppSettings
        {
            InputFolder = Root,
            OutputFolder = Output,
            IncludeLongClips = true,
            LaunchSelection = LaunchSelection.SinceLastSession,
            LastSessionEndedAt = new DateTimeOffset(2026, 12, 5, 12, 0, 0, TimeSpan.Zero),
            GameNames = new Dictionary<string, string> { ["730"] = "CS2" },
        };
        arrange?.Invoke(settings);

        return new AppState
        {
            Settings = settings,
            Processed = new ProcessedClipLog(Array.Empty<ProcessedClip>(), Path.Combine(Data, "processed.json")),
            Names = new ClipNames(),
            SettingsPath = Path.Combine(Data, "settings.json"),
            NamesPath = Path.Combine(Data, "names.json"),
            EditsPath = Path.Combine(Data, "edits.json"),
            UseYouTube = useYouTube,
        };
    }

    /// <summary>
    /// Writes a clip. With <paramref name="within"/>, the clip is a second one saved from that
    /// sample's recording session: same session, same timeline, later in it.
    /// </summary>
    public string Write(Sample sample, Sample? within = null)
    {
        Sample owner = within ?? sample;
        string stamp = sample.Start.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string ownerStamp = owner.Start.ToString("yyyyMMdd_HHmmss", CultureInfo.InvariantCulture);
        string clip = Path.Combine(Root, "clips", $"clip_{sample.AppId}_{stamp}");
        string session = $"bg_{owner.AppId}_{ownerStamp}";
        string timeline = $"timeline_{ownerStamp}";
        string video = Path.Combine(clip, "video", session);
        Directory.CreateDirectory(video);
        Directory.CreateDirectory(Path.Combine(clip, "timelines"));

        // The recording session began five minutes before the owner's clip.
        const int lead = 300;
        DateTimeOffset sessionStart = owner.Start.AddSeconds(-lead);
        long startMs = (long)(sample.Start - sessionStart).TotalMilliseconds;

        File.WriteAllBytes(Path.Combine(clip, "clip.pb"), Manifest(
            timeline, sample.AppId, sessionStart.ToUnixTimeSeconds(), sample.Seconds * 1000L, session,
            startMs: startMs));

        File.WriteAllBytes(Path.Combine(video, "init-stream0.m4s"), new byte[] { 1 });
        int chunks = (int)Math.Ceiling(sample.Seconds / 3.0) + 1;
        for (int i = 1; i <= chunks; i++)
            File.WriteAllBytes(Path.Combine(video, $"chunk-stream0-{i:00000}.m4s"), new byte[] { 2 });

        File.WriteAllText(Path.Combine(clip, "timelines", timeline + ".json"), Timeline(owner, lead));
        Thumbnail(sample.Tint, Path.Combine(clip, "thumbnail.jpg"));
        return clip;
    }

    private static string Timeline(Sample sample, int lead)
    {
        string Ms(double seconds) => ((long)((lead + seconds) * 1000)).ToString(CultureInfo.InvariantCulture);
        string map = sample.Map;

        var entries = new List<string>
        {
            // Warmup, then the match running past the end of the clip.
            $$"""{ "time": "{{Ms(sample.Seconds > 600 ? 60 : -120)}}", "type": "phase", "duration": "{{(sample.Seconds + 600) * 1000}}", "tags": [ { "name": "Competitive", "group": "Mode" }, { "name": "{{map}}", "group": "Map" } ] }""",
        };

        int maxRound = sample.Fights.Max(f => f.Round);
        for (int r = 1; r <= maxRound + 1; r++)
        {
            double at = sample.Fights.FirstOrDefault(f => f.Round == r) is { At: > 0 } f ? f.At - 20 : 60 + (r * (sample.Seconds - 60) / (maxRound + 2.0));
            entries.Add($$"""{ "time": "{{Ms(Math.Max(61, at))}}", "type": "event", "title": "Start of round {{r}}" }""");
        }

        foreach ((int _, double at, int kills) in sample.Fights)
        {
            for (int k = 0; k < kills; k++)
                entries.Add($$"""{ "time": "{{Ms(at + (k * 1.4))}}", "type": "event", "title": "You killed Bot{{k}}", "description": "with the AK-47", "icon": "cs2_gun_kill" }""");
        }

        return "{ \"entries\": [\n" + string.Join(",\n", entries) + "\n] }";
    }

    /// <summary>A stand-in for Steam's thumbnail: a 4:3 frame of the map's colours.</summary>
    private static void Thumbnail(Color tint, string path)
    {
        using var bitmap = new RenderTargetBitmap(new PixelSize(320, 240));
        using (DrawingContext ctx = bitmap.CreateDrawingContext())
        {
            var sky = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(0, 1, RelativeUnit.Relative),
                GradientStops = { new GradientStop(Color.Parse("#C9D6E2"), 0), new GradientStop(tint, 0.55), new GradientStop(Color.Parse("#1A1410"), 1) },
            };
            ctx.FillRectangle(sky, new Rect(0, 0, 320, 240));
            ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(160, 30, 24, 18)), new Rect(30, 90, 90, 110));
            ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(120, 20, 16, 12)), new Rect(200, 70, 120, 130));
            ctx.FillRectangle(new SolidColorBrush(Color.FromArgb(200, 40, 34, 30)), new Rect(140, 160, 34, 60));
        }

        // Saved as PNG under Steam's .jpg name: the decoder reads the bytes, not the extension.
        bitmap.Save(path);
    }

    // clip.pb, in the field layout ClipManifest reads.
    private static byte[] Manifest(string timeline, int appId, long epoch, long durationMs, string videoFolder, long startMs)
    {
        byte[] videoBlock = Concat(Str(1, videoFolder), Var(10, 0));
        byte[] session = Concat(Str(1, timeline), Var(2, appId), Var(3, epoch), Var(4, durationMs), Bytes(5, videoBlock));
        return Concat(Bytes(1, session), Var(2, startMs), Var(12, 1280), Var(13, 960));
    }

    private static byte[] Concat(params byte[][] parts) => parts.SelectMany(p => p).ToArray();

    private static byte[] Varint(ulong value)
    {
        var bytes = new List<byte>();
        do
        {
            byte b = (byte)(value & 0x7F);
            value >>= 7;
            if (value != 0) b |= 0x80;
            bytes.Add(b);
        } while (value != 0);
        return bytes.ToArray();
    }

    private static byte[] Var(int field, long value) => Concat(Varint((ulong)(field << 3)), Varint((ulong)value));

    private static byte[] Bytes(int field, byte[] value) =>
        Concat(Varint((ulong)((field << 3) | 2)), Varint((ulong)value.Length), value);

    private static byte[] Str(int field, string value) => Bytes(field, Encoding.UTF8.GetBytes(value));

    public void Dispose()
    {
        try { Directory.Delete(Root, recursive: true); } catch (IOException) { }
    }
}
