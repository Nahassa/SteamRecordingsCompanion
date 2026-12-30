# Steam Recording Companion

A companion to Steam's game recording. It reads the clips Steam saves, cuts them down to the
kills automatically or to pieces you mark by hand, saves pieces as new Steam clips, turns them
into finished video files **without re-encoding**, uploads them to YouTube, and clears out the
Steam clips it has already handled. Steam's own Export Clip step is not needed.

It started as a stretch fixer, and still is one: if you play stretched — a 4:3 resolution scaled to fill a 16:9 monitor via the NVIDIA
Control Panel's "Full-screen" scaling — Steam records the game's native 4:3 framebuffer.
The stretch happens at display scanout, after capture, so it is missing from the file.
This tool puts it back.

## Why it is lossless

The stretch is an *aspect* change, not a pixel change. Tagging the container is enough:

```
ffmpeg -i in.mp4 -c copy -aspect 16:9 -tag:v hvc1 out.mp4
```

The encoded video is copied byte-for-byte. On a real 9-second clip that takes **0.034s**,
and the video payload hash is identical before and after. Every remux is verified this way:
if the video stream changed, the output is discarded rather than kept.

Re-encoding was measured for comparison, against a lossless reference:

| x265 preset slow | VMAF | size |
|---|---|---|
| CRF 16 | 80.0 | 7,959 KB |
| CRF 18 | 79.7 | 6,090 KB |
| CRF 20 | 79.3 | 4,602 KB |
| **stream copy** | **100** | *same as source* |

CRF 16 spends more bits than the source to gain 0.3 VMAF. Re-compressing already-compressed
high-motion footage is a losing trade at any bitrate, so this tool has no encoder at all.

What that buys you, beyond quality: audio keeps its original bitrate instead of being
silently re-encoded, every audio track survives, and full colour range (Steam records `pc`
range) and variable frame timing are preserved exactly.

## Requirements

- Windows x64, .NET 10
- `ffmpeg` and `ffprobe` on PATH

## Where clips come from

The app reads Steam's own clip folders under `<recording folder>/clips`: the clip goes straight
from what Steam recorded to a finished file, with no export in between. Each folder carries a
`clip.pb` locating it in the session timeline, which is what makes a real title possible - map,
mode, round and kills, rather than whatever a file name says.

Files already exported with Steam's Export Clip button are not read. Nothing links an export
back to the recording it came from, so there is nothing to cut or name it by. The last release that still
handled them stays on the releases page.

Set **Steam recordings** in Settings → Library to the folder Steam records into (Steam → Settings → Game Recording), or to its `clips` subfolder; either works. Set **Finished videos** to where the results should go, outside Steam's folders. Both start empty, and the app reads nothing until they are set: it does not go looking for Steam on its own.

Clips still at the full recording buffer are skipped, because an untouched clip spans whole
rounds and has no single moment worth uploading. **Include clips shorter than** is that cut:
only clips shorter than it are processed, and a clip of exactly that length is left out. Steam
writes an untouched clip at *exactly* the buffer length, so setting this to the buffer length
configured in Steam excludes them with no tolerance needed. **Also list clips at or above the
threshold** brings them back when you want them, which is what the kill-highlights cut below is
for.

Clips already handled are listed greyed out rather than hidden, so Steam's clip list can be
left alone instead of deleting clips there to avoid uploading the same highlight twice.

## GUI

The window runs top to bottom in the order you work: tick clips in
the list, check on the right what each will become, then press the one button at the bottom.

![Main window](docs/screenshots/main-dark.png)

**Header.** The folder button shows
`input → output`; click it to change either. Next to it are the log, Settings, and a ⋯ menu with
*Reload clips* (F5) and *Fix timelines*.

**Grid, list and sessions.** Clips open as a grid of 16:9 tiles, as in Steam's Recordings view: Steam's
thumbnail stretched to fill the tile, the clip's length over a pair of scissors in the corner, and
status badges (*Edited*, *Remuxed*, *Reel*, *Uploaded*, *Pending upload*, *Output missing*) on the
image. The tile carries no name; click it and the panel on the right shows the name, details and
what the clip will become. The checkbox appears on hover and stays on a ticked tile. Processed
clips are dimmed rather than hidden.

The toggle at the left of the toolbar switches to the list, one row per clip with its output name,
map, mode, best moment, recording time, status and its own *Whole*/*Highlights* switch.

![List view](docs/screenshots/main-list-dark.png)

Its third button shows **sessions**: one row per Steam recording session, from starting the game
to closing it. The row gives the day, start time, game and how long the session ran, then a line
per match read from Steam's timeline (map, mode, rounds, length, and your kills and deaths), and
the clips saved from that session as tiles in the order they were recorded. Steam's recording is
one continuous buffer per session and is not split into matches, so neither is this view: the
matches are a summary, the clips are what you saved. A match Steam restarted after warmup, or one
you left and rejoined, counts once. Tiles here are the same clips as in the grid, so ticking or
selecting one is shared, and the status and game filters apply.

![Session view](docs/screenshots/main-sessions-dark.png)

Settings → Library → **Open clips in** sets the view the app starts in: *The view used last* (the
default), *Grid*, *List* or *Sessions*. The toggle switches views at any time either way.

**Toolbar.** A status dropdown (*All*, *New*, *Remuxed*, *Reels made*, *Uploaded*, *Pending upload*,
*Output missing*) filters the clips and says how many each holds; statuses no clip has are left
out. A game dropdown joins it once the folder holds clips from more than one game. The bin button
opens *Delete processed clips*.

**Select** offers *Nothing*, *Recorded today*, *Recorded since last session*, *Everything shown*
and *Invert*, applied to the rows on show. Which clips start ticked is set under Settings → Library
→ **Tick on launch**:

| | |
|---|---|
| **Recorded since last session** (default) | unprocessed clips recorded after the app was last closed |
| **Recorded today** | unprocessed clips from today's local date |
| **Nothing** | every clip is ticked by hand |

A clip already remuxed or uploaded is never ticked for you.

**Each Steam clip has its own mode**: the *Whole | Highlights* switch at the end of its row, and
the same switch under *This clip becomes* beside the preview for the selected clip. One run can
cut a whole-map clip into a reel and remux a short clip of a single moment as it is. The *All
ticked: Whole clip | Kill highlights* switch at the bottom sets every ticked clip at once, shows
*Mixed* when they differ, and is remembered as the mode new matches start in.

What a clip starts as depends on its length against Steam's recording buffer, which is a Steam
setting and so a setting here too: *List clips shorter than* under Settings → Library, 120 seconds
by default. A clip **exactly** that long was never trimmed in Steam, so it is mostly
footage around the moment: it starts as **Highlights**. A clip **shorter** than the buffer was
trimmed in Steam, so someone already chose what to keep: it starts **Whole**. A clip **longer**
than the buffer is a match, and starts in the remembered mode. Untick *Start unedited clips as
kill highlights* under Settings → Highlights to have unedited clips follow the remembered mode too.

**Right panel.** The preview shows the clip at its display aspect. *This clip becomes* gives
the file name and YouTube title for the clip's current mode, from the same code the run uses. Edit
the **Name** box (F2 jumps there) to name a clip yourself; that name is used for the file and the
title alike, survives restarts, and **Reset** puts the generated one back. Once a clip is
uploaded, *On YouTube* shows the link to its video with **Open** (in your browser) and **Copy link**;
every clip in a compilation links to the same video. The link is built from the video id kept in
the processed log, so it also appears for clips uploaded earlier, as long as an id was recorded. *What gets kept* draws
the clip as a strip: the match along the bottom, each fight as a tick, and the stretches a reel
keeps shaded. It redraws as you change min kills, intro and outro, so you see what a reel will hold
before running it. It is an estimate that assumes Steam's three-second chunks; the cut itself reads
the real keyframes.

**Run panel.** The highlight options appear only when a ticked clip will be cut. **Upload**
switches YouTube uploading on or off. The button says what it will do: *Make 2 reels, remux 1
clip*. While a run is going it becomes **Cancel**.

The window's size and position, and the divider between list and preview, are remembered. The
window follows Windows' light or dark setting.

Set a game's name under Settings → Naming → Game names, as `730 = CS2`, one per line. A clip folder
identifies its game only by app id, so without an entry an unrecognised game is called "App 440".

Finished files stay where they are written; the processed log records which were uploaded, and the
clip list shows it.
Steam's own clip folders are only ever read; nothing is written back into them.

### Stitching clips together

Turn on **Join into one video** and the ticked clips become a single compilation instead of one
file each. Reels and whole clips are joined separately: a run with both makes one joined reel and
one joined video. Each clip is remuxed into a part first. Clips are ordered oldest first, and the description gets a timestamp per clip —
which YouTube shows as chapters when there are at least three and each runs 10 seconds or more.

The join is still lossless. The DASH chunks cannot simply be concatenated across clips — each
clip's init segment carries its own decoder configuration — so FFmpeg's concat demuxer does it
with `-c copy`, and the result is checked byte for byte: the compilation's video payload must
equal the parts' payloads concatenated, or the output is discarded. Parts that do not match the
first clip's codec, size, pixel format, pixel aspect, colour or audio track count are left out
rather than re-encoded to fit, and the log says which and why.

Every clip that goes into a compilation is recorded as remuxed, and as uploaded once the
compilation reaches YouTube, so it greys out and will not be swept into a second one. To upload
one of them on its own afterwards, remove its entry from the processed-clip log.

The switch is deliberately not saved: it resets each time the app starts.

### Kill highlights

Set a clip to **Highlights** and it is cut down to the fights in it, dropping everything between
them. The kill times come out of the clip's timeline.

**A short clip is one moment, so it is cut as one.** A clip no longer than the buffer (the same Library setting) counts every
kill and has no intro or outro, whatever the run panel says; those boxes are for whole matches and
hide when only short clips are being cut. By default it keeps each round in one piece, from the
first kill to the last, so an ace with a quiet stretch in it plays as one moment. Tick **Cut the
quiet stretches between kills** under the timeline to drop that time instead. That choice is per
clip, saved with the clip, and also works the other way round: a match reel cuts the quiet
stretches by default, and unticking it keeps each of its rounds whole.

In the run panel: **Stop before deaths** ends a run before you get killed rather than carrying past it,
and **Min kills/round** keeps only rounds where that many of your kills are inside the clip.
**Intro** keeps that many seconds from the very start of the clip ahead of the first fight, and
**Outro** keeps that many from the very end after the last one, which is the final scoreboard on a
whole-map clip. 0 turns either off, and neither repeats chunks a fight already shows. The mode new clips
start in and Stop before deaths are remembered between sessions. The three numbers start at the defaults set under
Settings → Highlights, so a change made for one run does not carry over. How much footage to keep
either side of a kill also lives there, at 3 seconds each by default.

Kills made in warmup, before Steam opens the match's phase, are left out unless **Include kills
from warmup** is ticked in Settings. On a clip of a whole map the warmup kill is the first fight,
so every reel used to open on a few seconds of warmup. That looked like an intro, but it was never
meant to be one. A fight that ended before the clip's footage begins is also dropped now, rather
than being clamped onto the first chunk.

Leaving a match and rejoining it does not lose the rest of it. Steam closes the match's phase when
you drop to the menu and opens no new one when you come back, so on one measured Mirage session
rounds 4 to 23 had no phase at all and every kill in them was taken for warmup. Rounds that start
after a phase has closed now count as the match, until the game next leaves play.

**Three seconds is the finest cut, and that is not a setting.** Steam writes its recording as
3-second DASH chunks with one keyframe at the start of each — measured at 4125.010, 4128.010 and
4131.011 on the sample clip, one I-frame per 180-frame GOP. A chunk can be kept or dropped whole as
a byte copy; cutting inside one would mean re-encoding. So each window snaps outward to chunk
boundaries.

Rounds are respected, because a clip is usually longer than a round: the competitive rounds
measured here run 97–106 seconds against a 120-second buffer, so a clip left at the full buffer
almost always spans a boundary. A run is clamped at the round it belongs to, and two runs either
side of a boundary are never merged — otherwise the round-end screen and the next round's buy time
end up in the middle of the reel.

Chapters name the round, and a round gets **one** line however many pieces it was cut into. A round
holding a double kill and a triple kill far enough apart to be cut separately used to publish two
timestamps for one round; it now reads `0:00  Round 19 - Ace`, because five kills in a round is what
Counter-Strike calls an ace. The weapon is kept only when every kill in the round used it. YouTube's
three-chapter minimum is judged on the lines actually printed, not on the pieces behind them.

Because this only ever sees the chunks inside the clip, it condenses a clip you saved; it cannot
mine a whole session. It also only knows what Steam wrote down — no video is analysed, so a kill
Steam did not log is a kill this does not find. In deathmatch there are no real rounds (one measured
session reports five "rounds" holding 117 and 302 kills), so the per-round threshold passes
everything there.

Untouched clips are where this pays off most, and they are exactly what the duration threshold
hides — so Settings has **Also list clips at or above the threshold** to bring them back.

### Picking the pieces by hand

The strip under **What gets kept** is editable, on a whole clip as much as on a reel. What it shows
is exactly what the run will cut.

- **Drag across it** to keep a section. On a reel the section is added to the automatic cut; on a
  whole clip, marking any section means only the marked sections are kept, and they are **joined
  into one file**.
- **Click a piece** to select it, then press **Delete** (or right-click it) to drop it. A dropped
  automatic piece stays on the strip with a dashed outline; click it to bring it back.
- **Drag a selected piece's edges** to move them.
- **Scroll** to zoom around the pointer, **Shift+scroll** to pan, **0** or **Show all** to fit the
  whole clip again. A 38-minute match is 765 chunks; zoomed in, each one is drawn.
- **Reset to automatic** forgets the hand edits for that clip.

Everything snaps to Steam's 3-second chunks, for the reason given above. Edits are saved per clip
in `clip_edits.json` beside the settings, as chunk numbers, so they survive a restart and change
nothing in the clip folder. An edited clip carries an **Edited** tag in the list.

Under the timeline, a row of frames follows the zoom. Each is the first frame of the chunk under
it, so it is the frame a cut there opens on. They are read from the chunks with FFmpeg as they come
into view, a tenth of a second or so each, and kept while the clip stays selected. **Play selected
piece** writes that piece out the same way a run would (the same chunks, the same copy, the same
hash check) to a temporary folder and opens it in your default player. The folder is emptied when
the app closes.

### Saving a piece as a new clip

**Save as new clip** under the timeline turns the selected piece into a clip of its own, in the
same folder and the same layout Steam uses, so Steam lists it beside the others and this app picks
it up like any clip you saved in Steam. It is what Steam itself does when you trim: the chunks the
piece covers are copied byte for byte, renumbered from 1, and only `clip.pb` and `session.mpd` are
rewritten with the new start and length. Nothing is encoded or muxed, and the original clip is only
read. The new clip is named the way Steam names clips, for the moment you press the button: the
folder `clip_730_<UTC time>`, the clip "Counter-Strike 2 - <local date and time>".

The folder is built under a hidden name and only takes its real name once every chunk has been
read back and matched against the original and the new `clip.pb` reads back as intended, so Steam
can stay open: it never sees a half-written clip. Whether Steam shows the new clip straight away or
only after a restart has not been tried yet.

### Deleting processed clips

**More → Delete processed clips...** lists the Steam clips this app has already turned into files
and moves the ones you choose to the Recycle Bin. Nothing is deleted outright; where there is no
Recycle Bin (anything but Windows) the button is off.

- **Kept whole**: the file holds all of the clip. Ticked to start with.
- **Cut down**: the file holds only part of it - a kill reel, or pieces marked by hand - so
  deleting the clip loses the rest of the footage. Never ticked unless you tick it.
- **Kept**: cannot be deleted from here, with the reason: the file has moved or gone, the clip
  folder has changed since it was processed, or it was processed before fingerprints were kept.

When a clip is processed, the video stream of the file it became is hashed and the hash kept in
the processed log beside the clip folder's size. Before a clip is moved to the bin its file is
hashed again, and only the same hash lets it go, so a replaced, re-encoded or damaged file keeps
its clip. Clips processed before this existed have no hash: one remuxed whole on its own is
checked the long way, by comparing the file with the clip's own video; a reel or a joined file
cannot be checked, and stays until it is processed again. Files that older versions moved into
`uploaded` after an upload are found there.

### Naming

Settings → **Naming** has three groups: *Whole clip*, *Highlights reel* and *Compilation*, each
holding its file name and YouTube title together. Under every box is an example built from the clip
selected in the main window, and clicking a placeholder puts it in the box you were last typing in.

![Naming settings](docs/screenshots/settings-naming-dark.png)

A highlights reel is named for its match, because the usual source is a clip of a whole map:

| | Default |
|---|---|
| title | `{game} - {recording_date} - {map} highlights` → *CS2 - 2026-09-19 - Inferno highlights* |
| file | `{game} - {recording_date} {recording_time} - {map} - Highlights` |

For a clip set to Highlights, the list and the right panel show the reel's file name and YouTube
title, from the same code the run uses, so what you see is what you get. A name you type in the
Name box beats every template for both the file and the title; Reset puts the template back.
"Join into one video" with only one clip that kept fights is named as that clip's reel, not as a
one-clip compilation.

The file name keeps the time because an output with the same name is overwritten. These replaced
`{game} - {highlight_full}` and `{clip_name} - Highlights`, which named the reel's single best fight
("Quad kill") and had to be renamed by hand on every upload. A settings file still holding either
old default is moved to the new one on load. A template you edited is left alone.

| Placeholder | Means |
| --- | --- |
| `{game}` | the game, honouring the app-id overrides below |
| `{recording_date}` `{recording_time}` | when the clip was recorded, not when the batch ran |
| `{highlight}` `{highlight_full}` `{weapon}` `{kills}` | the clip's largest fight, ties broken by the earliest |
| `{map}` `{mode}` `{round}` | where and when, from the timeline; a clip that starts in warmup takes the map of the match that follows |
| `{count}` | clips joined |
| `{fights}` | fights kept — a reel from three clips can hold seven |
| `{clip_name}` | the clip's own file name, so a reel follows the clip file name box |

`{highlight}`, `{weapon}`, `{map}` and `{round}` describe one clip, so they come out empty on anything
spanning several; the name closes up around them rather than leaving a `" - - "` behind. Renaming a
clip in the list still beats every box.

One of these was a bug rather than a preference: a reel cut from a single clip went to YouTube titled
*"Counter-Strike 2 - 1 clip compilation"*, because every joined output was titled through the
compilation template and a one-clip reel expanded `{count}` to 1. Reels have their own title now.

The cut selects chunks rather than asking FFmpeg to seek, and the difference is not cosmetic. On
the sample, `-ss 6 -t 3` wrote 360 packets for a 180-frame window and hid the excess behind an edit
list; the concat demuxer discards edit lists, so that skipped footage reappears in the reel with
colliding timestamps. Selecting chunk 3 writes 180 packets and shows 180 frames. Cutting a real
clip to two fights and joining them gives 360 packets, 360 frames, monotonic timestamps, and a
video payload md5 of `bbfeb9cb94f6236423a78e01992eed3d` — identical to the two chunks' payloads
concatenated.

## YouTube

Templates accept `{game}`, `{clip}`, `{recording_date}`, `{recording_time}`, `{filename}`,
`{filename_ext}`, `{date}`, `{time}`, `{datetime}`, `{year}`, `{month}`, `{day}`.

Reading Steam's clip folders adds `{highlight}`, `{highlight_full}`, `{weapon}`, `{map}`,
`{mode}`, `{round}` and `{kills}`, so `{game} - {highlight_full}` gives
*"Counter-Strike 2 - Double kill with the AK-47"*. No player name ever reaches a title:
Steam writes them into every event description, and they are dropped when the highlight is
worked out rather than filtered afterwards.

Steam's own multi-kill labels are not trusted, because measurement showed them wrong in both
directions — a triple reported as two separate events, and, in deathmatch, 45 of 74 labelled
multi-kills naming the same victim twice. Kills are recounted from the individual events.

The clip's recorded moment is sent as the video's **recording date**, so the default title
carries no timestamp at all rather than spending characters on one.

**Timestamp in titles** handles the case where one arrives anyway — a title built from the file
name inherits whatever the file name carries, and a file name has to carry the time, because that
is what stops two double kills from one evening colliding. Three choices:

| | `CS2 - 2026-10-20 19-22-36 - Dust2 multikills` becomes |
| --- | --- |
| Keep as the template builds it | unchanged |
| Date only (drop the time) | `CS2 - 2026-10-20 - Dust2 multikills` |
| Remove date and time | `CS2 - Dust2 multikills` |

It only ever touches the title, never the file on disk. **Date only** is the one to reach for when
the time differs in every title — which it does, so the literal *Also remove text* box cannot help.
A scoreline survives it (`Ace 13-9 comeback` has two groups, not three), and so does a date that
was never followed by a time.

**When an upload fails** (quota, sign-in, a dropped connection, a cancelled run), the finished
file stays in the Finished videos folder, the clip shows *Pending upload*, and the reason is in
the right panel and on the badge's tooltip. Nothing has to be cut again:

- **Run** with Upload on uploads the finished file as it is when what is ticked would make that
  same file: the same mode, cut options, sections and join. The button then says *Upload 1
  finished video*. Ask for something different, a new Min kills or a reel instead of the whole
  clip, and it is cut afresh. A joined video goes up again only with exactly its clips ticked,
  joined.
- **⋯ → Upload pending videos** sends every finished file still waiting, whatever is ticked or
  shown.

Either way the file is checked first: its video stream is hashed and compared with the
fingerprint recorded when it was made. A file that is missing or has changed is not uploaded;
running its clip cuts it again. Title and description are the ones worked out when the file was
made, chapter list included, unless the clip has been renamed since. Files made before this
version have no recorded description, so they go up without the chapter list.

One case it cannot catch: if the app closes after YouTube has accepted a video but before the log
is saved, the clip still reads as pending, and a retry uploads a second copy. Check your channel
when a run was cut off mid-upload.

A clip folder names its game only by Steam app id. Counter-Strike 2 is built in; anything
else is named under **Game names** in settings, as `app id = name` lines.

### Why YouTube shows 720p

A stretched clip is 1280x960 stored with a 4:3 sample aspect, which displays as 1707x960.
YouTube normalises to its own ladder — 144, 240, 360, 480, 720, 1080 — and 960 is not on it.
It will not upscale, so 720p is the tallest rendition it can build.

960p cannot be forced, and uploading unstretched 4:3 does not help either: still 960 tall, still
720p, and pillarboxed. Reaching 1080 means resampling, and resampling means re-encoding — the one
thing this tool otherwise never does. So it is off by default and, when switched on, it applies to
the upload only.

### Upscaling for the upload

**Upscale for YouTube** in Settings takes `Off`, `1080p` or `1440p`. It was measured before it was
built:

| | SSIM | PSNR |
| --- | --- | --- |
| 720p rung, as YouTube builds it today | 0.8986 | 34.23 dB |
| 1080p rung after upscaling | 0.9312 | **36.60 dB** |
| 720p rung at the 1080p bitrate (control) | — | +0.78 dB |
| 1440p rung after upscaling | 0.9510 | 38.53 dB |

So +2.37 dB, of which only 0.78 dB is the extra bitrate — the rest is the rung. The Lanczos
resample itself measured 47.2 dB round-trip, near-transparent, which is why the resample is the
point and the encoder is not: the whole encoder field, SVT-AV1 through x264, spanned **0.19 dB
across a 30x range of encode times**. Hence one software default (`libx265 -preset fast -crf 18`,
10-bit) and one optional GPU path (`hevc_nvenc`, HEVC Main10 as well, so a 5080 and a 3080 emit the
same format and differ only in speed).

**The file kept on disk is still the lossless one.** The scaled copy is written to a scratch folder,
uploaded, and deleted; only the verbatim remux is kept as the output. That is enforced in code
by keeping the upload path, the archive path and the temporary as three separate values, and it is
covered by a test that reads the bytes back off disk.

Before anything is uploaded the scaled copy is checked against the original: duration within 0.5s,
frame count equal, display aspect equal, colour range, primaries, transfer and space each equal, bit
depth not reduced, audio codec and channel count untouched, stream count unchanged, and a
similarity floor. Anything off and the original is uploaded instead — a failed upscale costs the
upscale, never the upload.

Two hazards are handled explicitly. Steam records full range (`color_range=pc`), and `zscale` spells
that `full` while the output tag spells it `pc`; mixing the two vocabularies is how full-range
footage comes out tagged limited, crushing every black. And NVENC has a long history of writing `tv`
regardless of what it was handed — so a hardware result whose range does not match is rejected and
re-encoded in software rather than accepted. **That is the explicit colour-range comparison doing the
work, not the similarity check**: measured, full range written as limited scores 0.9772 against a
correct encode's 0.9815, because SSIM's luminance term is built to be invariant to exactly that kind
of shift. The GPU option is tested by actually encoding with the exact flag set, not by grepping
`ffmpeg -encoders`, which returns true on machines with no NVIDIA card in them.

#### What the similarity check is, and what it took to get right

It compares the encoded output against the picture it was asked to produce — the source, resampled
by the same filter, at the target resolution — pairing frames by index. The floor is **0.95**,
calibrated by measurement rather than chosen:

| measured on the sample clip | SSIM |
| --- | --- |
| CRF 18, the setting actually shipped | 0.9815 |
| a nearest-neighbour resample | 0.9521 |
| CRF 28 (4.7 Mb/s) | 0.9342 |
| a 2 Mb/s hard cap — the `-b:v 0` hazard | 0.8909 |
| CRF 35 (1.6 Mb/s) | 0.8766 |

It is a backstop against gross mis-encoding — an encoder that ignored `-cq` and starved the
bitrate — and not a colour or geometry check; those are the explicit comparisons above.

The first version of this check got all three parts wrong and rejected every correct encode, which
is worth recording so none of it is undone. It paired frames with `setpts=PTS-STARTPTS`, and since
the scaled MP4 carries timebase 1/15360 against the source's 1/1000000, `framesync` lined up frames
that were not the same frame — 0.885 instead of 0.975, with FFmpeg printing *"results may be
incorrect"* on every run into a parser that read past it. It compared at the *source* resolution,
scaling the output back down, which averages away the artifacts worth finding: a correct encode
scored 0.9753 there and a deliberately broken nearest-neighbour resample scored 0.9752. And the 0.98
floor came from a bare-resample figure with no encoder in it, leaving a hundredth of room for the
entire encode. FFmpeg's warning now invalidates the measurement instead of being ignored.

Upscaling applies to Steam clips uploaded through the GUI — single clips, compilations and
highlights reels alike.

OAuth setup is in [docs/YOUTUBE_SETUP.md](docs/YOUTUBE_SETUP.md). Credentials, tokens and
settings live in `%APPDATA%\SteamRecordingCompanion`. The app was called Steam Clip Remuxer
before; the first time it runs under the new name it copies everything from
`%APPDATA%\SteamClipRemuxer` across - settings, the processed log, names, edits and the YouTube
sign-in - and leaves the old folder where it was.

## Layout

```
src/SteamRecordingCompanion.Core/    net10.0, no UI reference - the whole pipeline
src/SteamRecordingCompanion.Gui/     Avalonia window
tests/                       Core: 575 tests; GUI: 54 headless tests. No ffmpeg or GPU needed
```

`Core/Steam/` reads what Steam writes beside a clip: `clip.pb` through a small protobuf
reader, since Valve publishes no schema, and the DASH segments. `session.mpd` cannot be given
to FFmpeg directly — its `Period@start` is measured from the start of the recording session
while `mediaPresentationDuration` is only the clip's length, so the demuxer computes a
nonsense period and stops after one segment. The segments are concatenated instead, which is
a byte copy.

Core targets `net10.0` and has no UI reference, so the window is replaceable: it was WinForms
until it was ported to Avalonia, and the pipeline did not change. The GUI targets plain `net10.0`
too, because Avalonia draws its own controls and therefore renders on Linux. Commands are built as argument *lists* and
passed to `ProcessStartInfo.ArgumentList`, so plans can be asserted on directly and paths
containing quotes or spaces need no escaping.

Encoder policy, and the defects this rewrite exists to remove, are documented in
`.claude/skills/video-encoding-policy/`.

## Building

```
dotnet test tests/SteamRecordingCompanion.Core.Tests    # runs anywhere
dotnet test tests/SteamRecordingCompanion.Gui.Tests     # headless, runs anywhere
SCREENSHOT_DIR=shots dotnet test tests/SteamRecordingCompanion.Gui.Tests --filter Screenshots
dotnet build SteamRecordingCompanion.sln
```
