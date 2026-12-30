using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using SteamRecordingCompanion.Core.Configuration;
using SteamRecordingCompanion.Core.Steam;

namespace SteamRecordingCompanion.Core.Execution;

/// <summary>How an output was made from its clip, which decides what a matching request is.</summary>
public enum CutKind
{
    /// <summary>The whole clip remuxed on its own.</summary>
    Remux,

    /// <summary>Whole clips joined, without cutting any.</summary>
    Join,

    /// <summary>A whole clip cut by chunks to sections marked by hand, alone or joined.</summary>
    WholeCut,

    /// <summary>A reel of the clip's fights, alone or joined.</summary>
    Reel,
}

/// <summary>
/// A fingerprint of what was asked for when an output was made: the kind of cut, whether it was
/// joined, and every option and edit that decides which chunks end up in the file.
///
/// Recorded beside the output. When a later run asks for the same thing for a clip whose upload
/// failed, the existing file is uploaded instead of cut again; anything different - a new Min
/// kills, a section marked since, a switch from Whole to Highlights - cuts afresh, because the
/// file on disk is no longer what was asked for. Names and titles are not part of it: renaming
/// a clip changes what it is called on YouTube, not what is in the file.
/// </summary>
public static class CutSignature
{
    public static string Of(
        CutKind kind, bool joined, AppSettings settings,
        HighlightWindowOptions? options = null, ClipEdit? edit = null)
    {
        var text = new StringBuilder();
        void Add(string key, object? value) =>
            text.Append(key).Append('=').Append(Convert.ToString(value, CultureInfo.InvariantCulture)).Append(';');

        Add("kind", kind);
        Add("joined", joined);
        Add("aspect", settings.TargetDisplayAspect);
        Add("faststart", settings.FastStart);

        if (kind is CutKind.Remux or CutKind.Join)
        {
            Add("crop", settings.RespectSteamCrop);
        }

        if (kind is CutKind.Reel or CutKind.WholeCut && options is not null)
        {
            Add("lead", options.Lead.Ticks);
            Add("tail", options.Tail.Ticks);
            Add("minkills", options.MinimumKillsPerRound);
            Add("deaths", options.StopBeforeDeaths);
            Add("intro", options.Intro.Ticks);
            Add("outro", options.Outro.Ticks);
            Add("warmup", options.IncludeWarmup);
            Add("rounds", options.KeepRoundsWhole);
        }

        if (kind is CutKind.Reel or CutKind.WholeCut && edit is not null)
        {
            Add("quiet", edit.CutQuietStretches);
            Add("added", Spans(edit.Added));
            Add("removed", Spans(edit.Removed));
        }

        return Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(text.ToString())))[..16];
    }

    private static string Spans(IReadOnlyList<ChunkSpan>? spans) =>
        spans is null ? string.Empty : string.Join(",", spans.Select(s => $"{s.First}-{s.Last}"));
}
