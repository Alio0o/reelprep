# ReelPrep

**Tidy a video library for Plex: keep the audio and subtitles you want, clean up names and tags, and convert audio
Plex has to transcode. On your PC, a USB disk or a NAS share. No cloud, no account.**

ReelPrep reads every video in a folder, shows you exactly what it would change in each file and each track, and only
then does it. It's careful with your files: a new file is written next to the original, checked against the plan,
and only then put in its place. When a file only needs new labels, it isn't copied at all.

![ReelPrep after Analyze: every file and track with what will happen to it](docs/images/1-cleaner-analyzed.png)

> **Status: early (0.1).** Tested with automated tests that run the real tools on generated test videos. Try it on a
> copy of a few files first.

## Tasks

- **Light cleaner** (any video file)
  - Keeps the audio and subtitles in your language (English by default) and removes the rest. Files with no audio
    in your language keep all their audio. Optionally keeps the original-language audio as well, for dubbed films.
  - Names tracks plainly (`Audio`, `English Subtitles`, `English Subtitles (Forced)`, `(SDH)`), sets the file title
    from the file name, and removes leftover tags (release notes, encoder names, statistics).
  - Never re-encodes anything. Subtitle formats and embedded fonts are kept; chapters too.
  - **Header-only when possible:** if only names, titles or tags change, the file is edited in place (mkvpropedit):
    a few kilobytes written, nothing copied. Handy on a NAS. A new file is written only when tracks are removed or
    the file isn't MKV yet.
  - Files that are already clean are left alone.
- **Audio converter** (MKV, MP4, M4V)
  - **Smart Plex** (default): stereo → AAC 256k, surround → AC3 640k (7.1 is mixed to 5.1). Or all AAC stereo, all
    AC3, or your own bitrate.
  - Tracks that are already right are copied, not encoded again; files with nothing to convert are skipped.
  - Video, subtitles, chapters and fonts are copied untouched. Stale titles like "DTS 5.1" on a converted track are
    cleared ("Commentary" is kept).

### Several tasks in one go

Tick more than one task in the sidebar and each file goes through all of them, in the order listed (move a task up
or down with its arrows). For example the audio converter, then the light cleaner on the converted file.

- **Analyze shows every step** under each file: step 1 planned on the file as it is, step 2 on what step 1 will leave,
  and so on. Track choices can be changed per step. When the run gets to a step, it is planned again on the real
  result of the step before.
- **Your original is replaced once, at the end.** The steps work one after the other on a copy in `.reelprep\work`;
  only when the last step's result has passed its check does it replace the original (which is kept, if that's your
  choice: the true original, not an in-between file). If a step fails, the original stays exactly as it was. When
  every step is a header-only edit, they simply edit the file in place, one after the other.
- If a task skips a file's format that an earlier step changes (the audio converter skips AVI; the light cleaner turns
  AVI into MKV), the file's notes say so, and putting that task later does both.

![Two tasks in one go: each file shows its steps, the second planned on the result of the first](docs/images/6-chain-analyzed.png)

## How it keeps your files safe

- **Nothing changes until you press Run.** Analyze only reads. You can untick files, or click a track's action to
  keep a track that would be removed (or the other way round).
- **Checked before it's trusted.** Every new file is read back and compared with the plan: the same tracks in the
  same order, codecs, channels, names, languages, flags, attachments, chapters and length. Optionally (on by default
  for local and USB drives) the whole new file is decoded end to end as well.
- **Swapped in one file at a time,** as soon as it's checked, so a stopped or crashed run leaves every file either
  as it was or finished. Unfinished new files are hidden and cleaned up at the next Analyze; a swap that was cut
  short is completed or undone from a small journal.
- **Your choice per run for the originals:** keep them in `.reelprep\originals` next to your videos (Plex ignores
  it; deleted after 14 days or when you empty them in one go, and you can put any back), or delete them right away.
- **Modified dates are kept,** so Plex doesn't see an old film as newly added. Read-only files stay read-only.
- **A report for every run** (`%LOCALAPPDATA%\ReelPrep\runs`): a CSV of what happened to each file, the exact tool
  commands and their output.

## What you need

- Windows 10 or 11 (x64 or ARM64).
- [MKVToolNix](https://mkvtoolnix.download) for the light cleaner and [FFmpeg](https://www.gyan.dev/ffmpeg/builds/)
  for the audio converter. ReelPrep finds them where they are installed, or installs them for you with winget
  (**Tools → External tools → Install**). Both are free; they run as separate programs.

## Install

Download the zip from Releases, unzip, run `ReelPrep.exe`. That's it (it runs portable), or choose
**Tools → Install ReelPrep on this PC** for Start menu and desktop shortcuts and an entry in Settings → Apps to
uninstall it. No admin rights needed. `ReelPrep.exe --install` and `--uninstall` do the same from a script.

## Using it

1. **Choose a folder**: a drive, a USB disk, or a NAS share (found on the network, or type `\\server\share`).
2. Pick a task and press **Analyze** (F5). The summary says how many files need a rewrite, how many only a header
   edit, how many have audio to convert, and how much will be written.
3. Look through the tree, change anything you like, and press **Run** (F7). Each file shows its own progress; **Stop**
   (Esc) throws away only the file being written.

![Running: overall progress, data written, and each file's progress in the tree](docs/images/4-running.png)

## Building

See [BUILDING.md](BUILDING.md).

## Licence

MIT. See [LICENSE](LICENSE). MKVToolNix and FFmpeg have their own licences (GPL) and aren't included.
