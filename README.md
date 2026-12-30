# ReelPrep

**Get a video library ready for Plex: make every file play without transcoding, shrink the ones that are bigger than
they need to be, keep the audio and subtitles you want, and tidy the rest. On your PC, a USB disk or a NAS share. No
cloud, no account.**

ReelPrep reads every video in a folder, shows you exactly what it would change in each file and each track, and only
then does it. It's careful with your files: a new file is written in a working folder of its own, checked against the plan,
and only then put in the original's place. When a file only needs new labels, it isn't copied at all.

![ReelPrep after Analyze: every file and track with what will happen to it](docs/images/1-cleaner-analyzed.png)

> Tested with automated tests that run the real tools on generated test videos. Even so, try it on a copy of a few
> files first.

## What it does

The start screen has a box per feature: **Plex Direct Play** for library folders, **Compress** for big new files,
**Compare** for choosing between versions of the same film, and **Library Check** for finding what's worth compressing.

![The start screen](docs/images/8-home.png)

- **Compress** (any video file)
  - Turns Blu-rays, 4K and other big files into small ones Plex plays directly: H.265 10-bit at up to 1080p, AAC
    sound with as many speakers as the original (up to 7.1), MKV. HDR becomes normal colour. Smaller pictures are never enlarged.
  - **Tests quality first** (optional): short samples from all over the film are encoded and compared with the original
    picture by picture (VMAF, a measure of how people see quality, from 0 to 100). It searches for the smallest setting
    that keeps the quality, and shows the score, how much is lost, and the size to expect before anything is converted.
  - Presets **Small**, **Medium**, **High** and **Ultra** aim for a score; **Custom** takes a bitrate, and can suggest one.
  - **Bitrate limit**: the most a preset may use, for example 3,000 kb/s. For old, grainy series, where the last points of
    score cost a lot of bitrate. Clean videos stay below it anyway.
  - **Compare 30 sec** makes a clip and shows original and compressed on either side of a line you move.
  - **Speed** (NVIDIA cards): Fast (p4), Medium (p5, about 2% smaller, nearly twice as long) or Slow (p7, about 5% smaller, a little over twice as long). Same quality. A film is always converted in one piece.
  - **Checks every new file against the original** before replacing it: every moment of picture and sound over the whole
    length, the places a player can jump to, and that sound and picture lie side by side in the file. If anything is off, the original stays.
  - **Every video gets its own test**, so each episode of a season gets the setting that fits it. To save that time, test
    only the first in each folder: the others then use its setting.
  - Shows how long the whole list still takes and when it ends, from the pace of the videos already done.
  - Works in the background: the other features can be used meanwhile. Files it still has to do are left out of a
    Plex Direct Play run, and the other way round.
  - Keeps cover pictures, chapters and the file's dates.
  - **A finished file is never lost.** If the original is in use (someone is watching it) or the NAS drops out, the new
    file waits safely in `.reelprep\finished` and takes its place once it can, also after a restart. Plex Direct Play
    does the same.
  - **Knows its own work:** each new file says `ReelPrep (Lavf63.16.100: Medium, Fast p4)` in its "writing
    application" field (**Tool name** in Windows; Lavf is the ffmpeg that made it), and cleaning tags leaves that in. Drop a whole series again and those are left out; you're
    asked about them at the end. Library Check leaves them alone too. The line is in the video itself, so this works
    without the reports, and on another PC.
  - Uses the NVIDIA graphics card (NVENC) when there is one, and recommends the processor (x265) when there isn't.
  - Keeps the audio and subtitles in your languages, one main track each plus commentaries; a film with none of your
    languages keeps its own. The new file is checked and read through before it takes the original's place. Originals are kept until you delete them, or deleted
    straight away: your choice. Files that would hardly get smaller are skipped.

  ![Compress: the size, quality and what is lost for each file](docs/images/9-compress.png)

- **Compare** (2 to 4 versions of the same film)
  - Ranks them: the best gets 100, the others the share of its picture they keep (VMAF), with the size, sound, and
    whether Plex plays each directly. Marks the **best quality** and the **best value**: the smallest file within 3
    points of the best.
  - Mark one as the original (your own disc copy), or let ReelPrep work out which is best from the fine detail each
    one really has. A small picture blown up and sharpened doesn't fool it. Two that are too close to call are said to be.
  - Finds the same scenes in each version, so they may start at a different time, have black bars or another size.
    Different cuts, colours or HDR are pointed out, because they make a score less fair.
  - **Side by side** shows the moments where they differ most, with a line you move.
  - Only reads the files. Deleting one is a separate button that asks first.

  ![Compare: versions of one film, ranked](docs/images/10-compare.png)

- **Library Check** (a folder of films or series)
  - Says which videos are bigger than they need to be: **Much too big**, **Too big**, **A bit big** or **Good size**. It goes by
    the video bitrate for the picture size and format, so short and long episodes are judged alike. Every season is rated
    on its own, and a series says how many of its seasons that is about. Files that are already small stay on Good size, because compressing them again would only cost quality.
  - Shows series, seasons and episodes as they are in your folders, with totals. Order by rating, name, size, saving or bitrate.
  - The first look is an estimate. **Test the selected** measures it: every film, and 3 episodes per season (all of
    them when those 3 differ a lot).
  - **Add to Compress** and **Send to Direct Play**, on a video, a season or a whole series. They wait there, also after
    a restart, and nothing starts by itself.
  - Only reads the files. The report is kept on your PC, and checking again reads only new or changed videos.

  ![Library Check: what's worth compressing](docs/images/11-library-check.png)

- **Plex Direct Play** (any video file)
  - The goal: every file plays in Plex without the server transcoding it (handy when Plex runs on a NAS).
  - One run does everything that's ticked: **Video**, **Audio**, **Subtitles** and **Cleaner**. Untick what you don't
    want; to only clean a folder, leave just Cleaner ticked.
  - Then checks each file as it will be after those steps and lists the ones Plex would still transcode under
    **Won't direct play**, with the reason: old video (MPEG-2, VC-1, XviD/DivX, WMV), 10-bit H.264, AV1, video bigger
    than 4K, AVI and other containers, audio left unconverted, and picture subtitles (PGS, VobSub) that turn on by
    themselves (default or forced), which Plex burns into the video. Styled ASS subtitles can be flagged too (off by
    default).
  - **Picture subtitles** (PGS, VobSub) only cost a transcode while they're on. By default ReelPrep keeps them but
    clears their "default" mark, a quick header edit, so players don't turn them on by themselves. It can instead
    remove them where a text subtitle in the same language is there, or remove them all (both write the file again).
  - **Loose subtitle files**, beside a video or in its `Subs` folder: ReelPrep keeps one in each of your languages
    (plus a forced one) and removes other languages, duplicates and formats Plex can't show as text. The kept one goes
    inside the video when that is written again anyway; otherwise it moves beside the video under a name Plex
    recognises, which takes a moment. You can also have them always put inside, or left alone. It reads each file to
    check its language and that it fits the video's length; doubtful ones are left alone and listed under
    **Subtitles to check**. It can't tell a subtitle that is a few seconds out of step. Removed files are kept with
    the originals. Compress puts them inside its new files too, and Library Check counts them.
  - The options come in four rows, **Video**, **Audio**, **Subtitles** and **Cleaner**, each with an on/off tick and a
    one-line summary; click a row to open its options. Ticking a step on or off plans the analyzed folder again from
    what was already read, without reading the files again.
  - **Converts video Plex can't play** (on by default): XviD/DivX, MPEG-2, VC-1, WMV, 10-bit H.264, AV1 and other old
    formats are re-encoded to H.264 (or H.265, a setting) with the NVIDIA encoder, NVENC, or the CPU's when there's
    no NVIDIA card. The bitrate matches the original video's, so files keep about their size, and the picture its
    quality (H.264 does more with the same bitrate than the old formats). Audio and subtitles are copied in the same
    pass, interlaced video is deinterlaced, AVI and other old containers become MKV, and the result is checked before
    it replaces the original.

  ![Plex Direct Play after Analyze: what each file needs, before anything is changed](docs/images/7-plex-direct-play.png)

- **Cleaner** (any video file)
  - Keeps the audio in the languages you pick and the subtitles in the languages you pick (English by default; tick
    several, e.g. English and Hindi), and removes the rest. Files with none of your audio languages keep all their
    audio. Optionally keeps the original-language audio as well, for dubbed films.
  - Names tracks plainly (`Audio`, or `English` and `Hindi` when several languages are kept; `English Subtitles`,
    `English Subtitles (Forced)`, `(SDH)`), sets the file title from the file name, and removes leftover tags
    (release notes, encoder names, statistics).
  - **What to clean:** five ticks, all on by default: remove other audio, remove other subtitles, track names,
    title, tags. Untick one to leave that part alone. When nothing is left to remove, a file that only needs new labels is a
    quick header edit instead of a full rewrite (useful for anime folders where you want to keep every subtitle).
  - Never re-encodes anything. Subtitle formats and embedded fonts are kept; chapters too.
  - **Header-only when possible:** if only names, titles or tags change, the file is edited in place (mkvpropedit):
    a few kilobytes written, nothing copied. Handy on a NAS. A new file is written only when tracks are removed or
    the file isn't MKV yet.
  - **MP4 and M4V stay MP4.** Every Plex player plays them, so they are never turned into MKV. They are written again
    (by ffmpeg, nothing re-encoded) only when tracks are removed; an MP4 that would only get new labels, title or
    tags is left as it is, since that would mean copying the whole file. Other formats (AVI, TS, WebM…) become MKV.
  - Files that are already clean are left alone.
- **Audio** (MKV, MP4, M4V)
  - **Smart Plex** (default): AAC, AC3, E-AC3 and MP3 are kept as they are, at any channels or bitrate: every Plex
    player plays them directly. Everything else (Opus, Vorbis, DTS, TrueHD, FLAC, PCM…) is converted: stereo → AAC
    256k, 5.1 → AC3 640k, 7.1 → AAC 448k (it stays 7.1). Or all AAC stereo, all AC3, or your own bitrate.
  - Tracks that are already right are copied, not encoded again; files with nothing to convert are skipped.
  - Video, subtitles, chapters and fonts are copied untouched. Stale titles like "DTS 5.1" on a converted track are
    cleared ("Commentary" is kept).

### Several steps on each file

- **Analyze shows every step** under each file: step 1 planned on the file as it is, step 2 on what step 1 will leave.
  Track choices can be changed per step. When the run gets to a step, it is planned again on the real result of the
  step before.
- **Your original is replaced once, at the end.** The steps work one after the other on a copy in ReelPrep's working folder;
  only when the last step's result has passed its check does it replace the original (which is kept, if that's your
  choice: the true original, not an in-between file). If a step fails, the original stays exactly as it was.
- Files one step has nothing to do for still go through the others.

![Each file shows its steps](docs/images/6-chain-analyzed.png)

## How it keeps your files safe

- **Nothing changes until you press Run.** Analyze only reads. You can untick files, or click a track's action to
  keep a track that would be removed (or the other way round).
- **Checked before it's trusted.** Every new file is read back and compared with the plan: the same tracks in the
  same order, codecs, channels, names, languages, flags, attachments, chapters and length. Optionally (on by default
  for local and USB drives) the whole new file is decoded end to end as well.
- **Swapped in one file at a time,** as soon as it's checked, so a stopped or crashed run leaves every file either
  as it was or finished. Unfinished new files are hidden and cleaned up at the next Analyze; a swap that was cut
  short is completed or undone from a small journal.
- **Never half-made files among your videos.** New files are made in ReelPrep's own `.reelprep` folder and moved into
  place with a rename, so a media server watching the folder only sees finished ones. That folder is inside the one
  you're working on; for a NAS, **Tools → Settings → On network drives, keep working files at the top of the share**
  puts it outside your library folders altogether (`\\NAS\Media\.reelprep`, with the library's own folders inside).
- **Your choice per run for the originals:** keep them in `.reelprep\originals` (Plex ignores
  it, and you can put any back), or delete them right away. Once you've checked the new files in Plex, **Delete this
  run's originals** (next to the run's summary) deletes the ones that run kept, for good. Anything left is deleted
  after 14 days, or emptied in one go from Kept originals. There's no Recycle Bin on a network share, so deleting
  is permanent either way.
- **Created and modified dates are kept,** unless you tick **Give changed files a new date** in Settings. Read-only
  files stay read-only.
- **A report for every run** (`%LOCALAPPDATA%\ReelPrep\runs`): a CSV of what happened to each file, the exact tool
  commands and their output.

## What you need

- Windows 10 or 11 (x64 or ARM64).
- [MKVToolNix](https://mkvtoolnix.download) for the cleaner and [FFmpeg](https://www.gyan.dev/ffmpeg/builds/)
  for video and audio. ReelPrep finds them where they are installed, or installs them for you with winget
  (**Tools → External tools → Install**). Both are free; they run as separate programs.

## Install

Download the zip from Releases, unzip, run `ReelPrep.exe`. That's it (it runs portable), or choose
**Tools → Install ReelPrep on this PC** for Start menu and desktop shortcuts and an entry in Settings → Apps to
uninstall it. No admin rights needed. `ReelPrep.exe --install` and `--uninstall` do the same from a script.

## Using it

1. **Choose a folder**: a drive, a USB disk, or a NAS share (found on the network, or type `\\server\share`). Or drag a folder from Explorer onto the window. To work on only some videos, drag just those (or use File → **Choose videos…**): they are analyzed straight away. **Clear the list** empties the screen; your files aren't touched. Folders you used before are under **File → Recent folders**, where you can also clear the list.
2. Tick what should happen to each file and press **Analyze** (F5). The summary says how many files need a rewrite, how many only a header
   edit, how many have audio to convert, and how much will be written.
   ReelPrep saves what it found on this PC (`%LOCALAPPDATA%\ReelPrep\cache`, never on the NAS), so analyzing again only reads
   new or changed files, and a folder's analysis comes back by itself when you reopen ReelPrep, tick a step or pick the
   folder again. A file not seen for about 6 months is forgotten; File → **Forget saved analyses and analyze afresh**
   starts over.
3. Look through the tree, change anything you like, and press **Run** (F7). Each file shows its own progress; **Stop**
   (Esc) throws away only the file being written. The list follows the file being worked on and keeps it in the
   middle; scroll or click in the list yourself and it stops following for 30 seconds.

![Running: overall progress, data written, and each file's progress in the tree](docs/images/4-running.png)

## Building

See [BUILDING.md](BUILDING.md).

## Licence

MIT. See [LICENSE](LICENSE). MKVToolNix and FFmpeg have their own licences (GPL) and aren't included.
