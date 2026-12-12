<#
.SYNOPSIS
    Makes small test videos (10 seconds, 320x180) that cover the cases ReelPrep's tasks handle. Never touches real media.

.PARAMETER Out
    Folder to create them in (default: test-data\media in the repository; wiped first).
#>
param([string]$Out = (Join-Path $PSScriptRoot '..\test-data\media'))

$ErrorActionPreference = 'Stop'

function Find-Tool($name, [string[]]$extra) {
    $c = Get-Command $name -ErrorAction SilentlyContinue
    if ($c) { return $c.Source }
    foreach ($p in $extra) { if (Test-Path $p) { return $p } }
    throw "$name not found"
}
$ffmpeg = Find-Tool ffmpeg @("$env:LOCALAPPDATA\Microsoft\WinGet\Links\ffmpeg.exe")
$mkvmerge = Find-Tool mkvmerge @("$env:ProgramFiles\MKVToolNix\mkvmerge.exe")

$Out = [IO.Path]::GetFullPath($Out)
if (Test-Path $Out) {
    Get-ChildItem $Out -Recurse -Force | ForEach-Object { $_.Attributes = 'Normal' }
    Remove-Item $Out -Recurse -Force
}
New-Item -ItemType Directory $Out | Out-Null
$src = Join-Path $Out '_sources'
New-Item -ItemType Directory $src | Out-Null
(Get-Item $src).Attributes = 'Hidden,Directory'

# Subtitle sources
@"
1
00:00:01,000 --> 00:00:03,000
Hello there.

2
00:00:04,000 --> 00:00:06,000
General Kenobi.
"@ | Set-Content (Join-Path $src 'en.srt') -Encoding utf8
@"
1
00:00:02,000 --> 00:00:03,000
[Foreign words]
"@ | Set-Content (Join-Path $src 'forced.srt') -Encoding utf8
@"
1
00:00:01,000 --> 00:00:03,000
Bonjour.
"@ | Set-Content (Join-Path $src 'fr.srt') -Encoding utf8
@"
[Script Info]
ScriptType: v4.00+
PlayResX: 320
PlayResY: 180

[V4+ Styles]
Format: Name, Fontname, Fontsize, PrimaryColour, SecondaryColour, OutlineColour, BackColour, Bold, Italic, Underline, StrikeOut, ScaleX, ScaleY, Spacing, Angle, BorderStyle, Outline, Shadow, Alignment, MarginL, MarginR, MarginV, Encoding
Style: Default,Arial,20,&H00FFFFFF,&H000000FF,&H00000000,&H00000000,0,0,0,0,100,100,0,0,1,1,0,2,10,10,10,1

[Events]
Format: Layer, Start, End, Style, Name, MarginL, MarginR, MarginV, Effect, Text
Dialogue: 0,0:00:01.00,0:00:03.00,Default,,0,0,0,,{\b1}Styled{\b0} line
"@ | Set-Content (Join-Path $src 'en.ass') -Encoding utf8

$font = "$env:WINDIR\Fonts\consola.ttf"
if (-not (Test-Path $font)) { $font = "$env:WINDIR\Fonts\arial.ttf" }

$video = @('-f', 'lavfi', '-i', 'testsrc2=size=320x180:rate=24:duration=10')
function Tone($freq, $layout) { @('-f', 'lavfi', '-i', "sine=frequency=${freq}:duration=10:sample_rate=48000,aformat=channel_layouts=$layout") }

function FF([string[]]$a) {
    & $ffmpeg -hide_banner -loglevel error -y @a
    if ($LASTEXITCODE -ne 0) { throw "ffmpeg failed: $($a -join ' ')" }
}

Write-Host "Making test media in $Out"

# 1. Several languages, release-style labels, tags, an English forced subtitle, ASS with an embedded font.
FF (@() + $video + (Tone 440 '5.1') + (Tone 550 'stereo') + (Tone 660 'stereo') + @(
    '-i', "$src\en.srt", '-i', "$src\forced.srt", '-i', "$src\fr.srt", '-i', "$src\en.ass",
    '-map', '0:v', '-map', '1:a', '-map', '2:a', '-map', '3:a', '-map', '4', '-map', '5', '-map', '6', '-map', '7',
    '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a:0', 'ac3', '-b:a:0', '448k', '-c:a:1', 'aac', '-c:a:2', 'aac', '-c:s:0', 'srt', '-c:s:1', 'srt', '-c:s:2', 'srt', '-c:s:3', 'ass',
    '-metadata', 'title=Movie.2020.1080p.BluRay.x264-GROUP', '-metadata', 'comment=Encoded by GROUP',
    '-metadata:s:v:0', 'title=x264 @ GROUP', '-metadata:s:v:0', 'language=jpn',
    '-metadata:s:a:0', 'language=eng', '-metadata:s:a:0', 'title=English DD 5.1 - GROUP',
    '-metadata:s:a:1', 'language=jpn', '-metadata:s:a:1', 'title=Japanese',
    '-metadata:s:a:2', 'language=ben', '-metadata:s:a:2', 'title=Bengali',
    '-metadata:s:s:0', 'language=eng', '-metadata:s:s:0', 'title=English Full',
    '-metadata:s:s:1', 'language=eng', '-metadata:s:s:1', 'title=Forced', '-disposition:s:1', 'forced',
    '-metadata:s:s:2', 'language=fre', '-metadata:s:s:2', 'title=French',
    '-metadata:s:s:3', 'language=eng', '-metadata:s:s:3', 'title=Styled Signs',
    '-attach', $font, '-metadata:s:t:0', 'mimetype=application/x-truetype-font',
    "$Out\Multi Language (2020).mkv"))

# 2. No English anywhere: keep all audio, drop all subtitles.
FF (@() + $video + (Tone 440 'stereo') + (Tone 550 '5.1') + @('-i', "$src\fr.srt",
    '-map', '0:v', '-map', '1:a', '-map', '2:a', '-map', '3',
    '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a:0', 'aac', '-c:a:1', 'ac3', '-c:s', 'srt',
    '-metadata:s:a:0', 'language=jpn', '-metadata:s:a:1', 'language=fre', '-metadata:s:s:0', 'language=ger',
    "$Out\No English (2019).mkv"))

# 3. Only labels, title and tags need fixing: edited in place, no rewrite.
FF (@() + $video + (Tone 440 'stereo') + @('-i', "$src\en.srt",
    '-map', '0:v', '-map', '1:a', '-map', '2', '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a', 'aac', '-c:s', 'srt',
    '-metadata', 'title=Labels.Only.WEB-DL', '-metadata:s:a:0', 'language=eng', '-metadata:s:a:0', 'title=AAC 2.0 - SomeGroup',
    '-metadata:s:s:0', 'language=eng', '-metadata:s:s:0', 'title=eng',
    "$src\labels.mkv"))
& $mkvmerge -q -o "$Out\Labels Only (2021).mkv" "$src\labels.mkv"

# 4. Already clean: nothing to do.
& $mkvmerge -q -o "$Out\Already Clean (2018).mkv" --title 'Already Clean (2018)' --no-global-tags --no-track-tags --disable-track-statistics-tags `
    --track-name 0:Video --language 0:und --track-name 1:Audio --track-name '2:English Subtitles' --language 2:eng "$src\labels.mkv"

# 5. MP4 with two audio languages and a text subtitle: rewritten to MKV.
FF (@() + $video + (Tone 440 'stereo') + (Tone 550 'stereo') + @('-i', "$src\en.srt",
    '-map', '0:v', '-map', '1:a', '-map', '2:a', '-map', '3', '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a', 'aac', '-c:s', 'mov_text',
    '-metadata:s:a:0', 'language=eng', '-metadata:s:a:1', 'language=spa', '-metadata:s:s:0', 'language=eng',
    "$Out\Phone Clip (2022).mp4"))

# 6. Surround mix for the audio converter: 7.1 FLAC, AC3 5.1 at 640k (already fine), AAC stereo 128k (already fine), DTS 5.1.
New-Item -ItemType Directory "$Out\Surround" | Out-Null
FF (@() + $video + (Tone 330 '7.1') + (Tone 440 '5.1') + (Tone 550 'stereo') + (Tone 660 '5.1') + @(
    '-map', '0:v', '-map', '1:a', '-map', '2:a', '-map', '3:a', '-map', '4:a',
    '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a:0', 'flac', '-c:a:1', 'ac3', '-b:a:1', '640k', '-c:a:2', 'aac', '-b:a:2', '128k',
    '-c:a:3', 'dca', '-strict', '-2', '-b:a:3', '768k',
    '-metadata:s:a:0', 'language=eng', '-metadata:s:a:0', 'title=FLAC 7.1',
    '-metadata:s:a:1', 'language=eng', '-metadata:s:a:2', 'language=eng', '-metadata:s:a:2', 'title=Commentary',
    '-metadata:s:a:3', 'language=eng', '-metadata:s:a:3', 'title=DTS 5.1',
    "$Out\Surround\Surround Mix (2017).mkv"))

# 7. Read-only file that needs a label fix.
Copy-Item "$Out\Labels Only (2021).mkv" "$Out\Surround\Read Only (2016).mkv"
Set-ItemProperty "$Out\Surround\Read Only (2016).mkv" -Name IsReadOnly -Value $true

# 8. AVI (cleaner rewrites it to MKV) and WMV (not something mkvmerge can read).
FF (@() + $video + (Tone 440 'stereo') + @('-map', '0:v', '-map', '1:a', '-c:v', 'mpeg4', '-c:a', 'libmp3lame', "$Out\Old Rip (2005).avi"))
FF (@() + $video + (Tone 440 'stereo') + @('-map', '0:v', '-map', '1:a', '-c:v', 'wmv2', '-c:a', 'wmav2', "$Out\Windows Media (2004).wmv"))

# 9. An MP4 whose MKV name is already taken.
New-Item -ItemType Directory "$Out\Clash" | Out-Null
Copy-Item "$Out\Phone Clip (2022).mp4" "$Out\Clash\Clash (2020).mp4"
Copy-Item "$Out\Already Clean (2018).mkv" "$Out\Clash\Clash (2020).mkv"

# 10. A track named after a language-like word but tagged und, and a stereo AC3 at 192k.
FF (@() + $video + (Tone 440 'stereo') + (Tone 550 'stereo') + @(
    '-map', '0:v', '-map', '1:a', '-map', '2:a', '-c:v', 'libx264', '-preset', 'ultrafast', '-c:a:0', 'ac3', '-b:a:0', '192k', '-c:a:1', 'aac',
    '-metadata:s:a:0', 'language=und', '-metadata:s:a:0', 'title=English Stereo',
    '-metadata:s:a:1', 'language=und', '-metadata:s:a:1', 'title=Paramount Presents',
    "$Out\Surround\Name Traps (2015).mkv"))

# Leftovers from the old scripts: must be skipped by the scan.
New-Item -ItemType Directory "$Out\Processed_LightCleaned" | Out-Null
Copy-Item "$Out\Already Clean (2018).mkv" "$Out\Processed_LightCleaned\Should Be Skipped.mkv"

Get-ChildItem $Out -Recurse -File | Where-Object FullName -notlike "*\_sources\*" |
    Select-Object @{ n = 'File'; e = { $_.FullName.Substring($Out.Length + 1) } }, @{ n = 'KB'; e = { [math]::Round($_.Length / 1KB) } } |
    Format-Table -AutoSize
