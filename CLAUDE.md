# Working on this project

Notes for whoever picks this up next, including Claude. Everything here was learned by
getting it wrong at least once.

## Start from `main`

**Branch from `main`, and do not assume a named branch is current.** A session once arrived
with `claude/lossless-remux-repo-setup-3626im` configured as its development branch; it was
thirteen commits stale, built cleanly, and produced an application missing half its settings.
A day went into hunting a regression that did not exist.

If a branch is handed to you by configuration, check it against `main` before trusting it:

```bash
git fetch origin
git log --oneline origin/main..HEAD   # what you have that main does not
git log --oneline HEAD..origin/main   # what main has that you do not
```

The second command returning anything means the branch is behind. Rebase or start again.

## Build and test

```bash
dotnet build                                   # all four projects, 0 warnings expected
dotnet test tests/SteamRecordingCompanion.Core.Tests  # 575 tests
dotnet test tests/SteamRecordingCompanion.Gui.Tests   # 54 headless window tests
SCREENSHOT_DIR=/some/dir dotnet test tests/SteamRecordingCompanion.Gui.Tests --filter Screenshots
```

`TreatWarningsAsErrors` is on for Core. A warning is a build failure, not a suggestion.

The GUI is **Avalonia**, not WinForms, and it **renders on Linux**. The GUI tests open the real
windows on Avalonia's headless platform, drawn with Skia and the bundled Inter font, so what they
capture is what ships. Look at the screenshots after any layout or theming change, and send them
when handing the change over. CI uploads them as an artifact on every run.

What headless cannot show: native window chrome, Windows' own focus and z-order behaviour (the log
window hands focus back to the main window on close for exactly that reason), DPI scaling on a real
monitor, and the folder picker. Say so rather than implying those were checked.

Two Avalonia traps already hit here. A `Button` whose content is a plain string reads `_` as an
access key, so `{recording_date}` rendered as `{recordingdate}`: use a `TextBlock` as content. And
an `x:Name` that matches a `Window` member or a type in scope (`Title`, `TitleTimestamp`) breaks
the generated field, so name controls `ExportTitle`, `TimestampBox` and so on.

## The invariant: the file kept on disk is bit-identical to the recording

This is the whole point of the tool, and almost every design decision follows from it.

- Steam's DASH segments are byte-concatenated and muxed with `-c copy`. Never re-encode to
  fix geometry, aspect or colour — tag it instead.
- **Three seconds is the finest cut available.** Steam writes one keyframe per DASH chunk, so
  windows snap outward to chunk boundaries. Do not "improve" this with `-ss`: on the sample,
  `-ss 6 -t 3` wrote 360 packets for a 180-frame window and hid the excess behind an edit
  list, which the concat demuxer then discards.
- The **one** exception is the YouTube upscale. It re-encodes a *temporary* that is uploaded
  and deleted; `UploadPayload` keeps the upload path, the archive path and the temporary as
  three separate values precisely so they cannot be confused. `ArchivePath` is always the
  lossless file. `ArchiveInvariantTests` reads the bytes back off disk to prove it.

## The buffer length is a setting, never a constant

Steam's recording buffer is a setting in Steam (120 seconds by default), so it is a setting here:
`AppSettings.MaxClipSeconds`, shown as *List clips shorter than* under Settings → Library. Every
rule that depends on it - which clips are listed, `ClipCut.Classify` deciding trimmed, unedited or
match, and so the starting mode and how a short clip is cut - takes the buffer as a parameter read
from that setting. Write "the buffer length", not 120, and never hard-code it outside tests.

## A real clip folder, and what it showed

`tests/SteamRecordingCompanion.Core.Tests/Fixtures/clip_730_20261204_170544/` is a real clip trimmed in
Steam to 52.839s: `clip.pb`, `session.mpd`, the timeline (other players renamed Bot1-Bot5) and the
two init segments. No video; tests write one-byte stand-ins for the chunks. Measured on it:

- Steam never cuts inside a chunk. It keeps every 3-second chunk the clip touches, renumbered from
  1, and records the exact start and length beside them. Chunk 1 began 2.158s before the clip.
- `session.mpd` `Period@start` is the clip start in the video clock: clip.pb start (229143 ms)
  minus the video offset (25941 ms), exactly. `mediaPresentationDuration` is the clip length.
- clip.pb holds the length twice: session block field 4 and, inside it, video block field 3.
  Top-level field 2 is the start, field 4 the app id again. Top-level field 6 is the byte size of everything in the folder except clip.pb.
  Field 7 is Steam's name in local time; the folder name is the save time in UTC.
- Top-level field 3 is session epoch plus clip start, in whole seconds, on some clips and not on
  others (trimmed clips mostly differ). Unexplained, so a new clip shifts it by however far the
  start moved and leaves the relationship as it was.
- The timeline in a clip is the whole session up to the moment of saving, not just the clip.
- Steam's 3-second grid is offset by hundredths (chunk 1 at 201.044s), so locate chunks from
  their `tfdt`, not from arithmetic.

A second fixture, `clip_730_20261207_211904/`, is a 37-minute Mirage clip of a match left and
rejoined in round 4. Steam closed the phase on leaving (it ends exactly on a `gamemode` 3) and
opened none on return, so "inside a phase" is not "in the match": `SessionTimeline.MatchSpans`
also counts rounds that start after a phase closed. Measured gamemode values: 1 playing, 3 menu,
4 loading.

The same session shows the other way Steam splits a match: Inferno opened a 65-second phase holding
round 1, closed it at 4:44.013 and opened the real match on the same millisecond, at round 1 again.
`RecordingSession.MatchesIn` joins a piece to the match before it on the same map and mode when it
starts where that one ended, or when no round 1 starts inside it; a round 1 after a gap is a new
match. On this session that gives Inferno 23 rounds 11/15 and Mirage 23 rounds 15/15, kills/deaths.

`NewClip` and `ClipSaver` write a clip in this layout. `ProtobufMessage` edits clip.pb in place,
so fields not understood survive; the tests rewrite every real clip.pb and session.mpd with their
own values and require the same bytes back. Keep it that way: a writer that rebuilt the file from
known fields would silently drop the rest.

## Verify before trusting, and before destroying

Exit code 0 has never been evidence here.

- Copy paths verify by video payload md5 against the source.
- The re-encode path cannot, so it checks duration, frame count, display aspect, colour range,
  primaries, transfer, space, bit depth, audio codec and channels, stream count, and an SSIM
  floor. The floor is calibrated against measurements, documented on `MinimumSsim`.
- Count frames by decoding (`-count_frames`, `nb_read_frames`), never from `nb_frames`. A clip
  cropped in Steam is trimmed with `-ss` and `-c copy`, which hides the pre-roll behind an edit
  list: `nb_frames` still counts those frames and no decoder outputs them. That rejected every
  upscale of a cropped clip, 2966 frames against 3039, while highlights (whole chunks, no edit
  list) passed.
- When FFmpeg warns that a result may be incorrect, treat the result as unmeasurable. Parsing
  past such a warning is what made two working encoders look broken.

- Deleting a Steam clip (`ClipCleanup`) needs proof that its output is still the file it was
  checked against: the output's video stream md5 and the folder's `ContentBytes`, recorded at
  processing time, are compared again just before each clip goes to the Recycle Bin. Only the
  bin, never an outright delete. Steam clip outputs are no longer moved
  on upload (the log is the record); if anything ever moves one, call
  `ProcessedClipLog.MoveOutput`. `LocateOutput` finds files older versions moved into `uploaded`.

- Retrying a failed upload (`ClipBatchService.UploadExistingAsync`) needs the same proof the other
  way round: the finished file's video md5 must still be `OutputVideoMd5`, or it is refused and
  the clip cut again. Run reuses a file only when `CutSignature` - kind of cut, join, every cut
  option and edit - matches what is asked now; a joined file only for exactly its clips. Every
  path uploads through `UploadOutputAsync`, which records `UploadError` on failure, so a retry
  sends the title and description (chapters included) recorded at cut time.

## Architecture

The app was called Steam Clip Remuxer until December 2026. `AppPaths.Resolve` copies the old
`%APPDATA%\SteamClipRemuxer` folder to the new one on first run; never drop that, or users lose
their processed log and YouTube sign-in.

`SteamRecordingCompanion.Core` has **no UI reference and must never gain one** — the pipeline takes a
request object and reports through `IProgress<T>` and `IPipelineLog`. This is enforced by the
project structure, and it is what makes the UI replaceable.

FFmpeg commands are built as `IReadOnlyList<string>`, one token per element, by `static` pure
methods so they are covered by tests rather than discovered during a run. Never concatenate a
command string.

House rules for encoder flags, colour, scaling and capability probing live in the sibling repo:
`SteamRecordingUtility/.claude/skills/video-encoding-policy/`. Read it before touching any
FFmpeg argument builder. Its `references/anti-patterns.md` is a list of defects this codebase
has actually shipped.

## Releases

CI (`.github/workflows/ci.yml`) tests on Linux, builds the solution on Windows, and packages
self-contained single-file executables. Packaging runs only on a release, a push to `main`, or
a manual `workflow_dispatch` — building it on every commit once left a gigabyte of artifacts.

To cut one: push a tag, publish a GitHub release from it, and CI attaches the exe. A
`workflow_dispatch` run produces the same binary as a build artifact instead, with a shorter
retention, which is the way to try a branch without releasing it.

## Things the container cannot do

No Windows, no NVIDIA GPU, no VMAF in the FFmpeg build. So the GUI is seen here only as headless
screenshots, never in a real Windows session; the NVENC path cannot run here; and quality is
measured with SSIM and PSNR rather than VMAF. State these plainly when reporting work rather than letting "tests pass" imply more than it does.

What has been confirmed on real hardware, on an RTX 5080, is worth not re-litigating. Both
upscale paths produce a correct 1080p file from 1280x960 source:

| | SSIM | time | footage |
| --- | --- | --- | --- |
| `libx265` | 0.9832 | 121s | 75s reel |
| `hevc_nvenc` | 0.9851 | 35s | 63s reel |

NVENC passed the capability probe with the full option set, including `-b_ref_mode middle` and
`-tune hq`, and tagged `pc` correctly rather than the `tv` it is notorious for — so the colour
range guard did not fire. zscale accepted `yuvj420p` directly, so the swscale fallback is still
untested. The archived file was verified on disk afterwards as `1280x960 yuvj420p pc`: the
upload is a temporary, the recording is untouched.

Different clips, so do not read those two SSIM figures against each other. What is real is that
NVENC is roughly three times faster at equivalent quality.
