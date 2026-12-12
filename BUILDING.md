# Building ReelPrep

You need the [.NET 10 SDK](https://dotnet.microsoft.com/download). The tests also need MKVToolNix and FFmpeg:

```powershell
winget install --id MoritzBunkus.MKVToolNix --exact
winget install --id Gyan.FFmpeg --exact
```

## The release build

```powershell
powershell -ExecutionPolicy Bypass -File .\build.ps1
```

Runs the tests, then makes `dist\ReelPrep-<version>-win-x64\ReelPrep.exe` (one self-contained file), a zip and
`SHA256SUMS.txt`. `-SkipTests` skips the tests; `-Runtime win-arm64` builds for ARM.

## Day to day

```powershell
dotnet build ReelPrep.slnx
dotnet test tests/ReelPrep.Tests
dotnet run --project src/ReelPrep.App
```

## Projects

| Folder | What it is |
| --- | --- |
| `src/ReelPrep.Core` | Everything that touches files: scanning, probing (mkvmerge -J, ffprobe), the tasks' plans and checks, the runner, the safe swap and its journal, kept originals, reports. No UI. |
| `src/ReelPrep.App` | The Avalonia app. |
| `tests/ReelPrep.Tests` | xUnit tests. They make small test videos with `tools/make-test-media.ps1` and run the real tools on copies. |
| `tools/ReelPrep.Screens` | Renders the app's windows to PNGs headlessly, on a copy of the test videos. `--icon <dir>` draws the icon. |
| `tools/make-test-media.ps1` | Makes the test videos (into `test-data\media` by default): every case the tasks handle. |

## Screenshots

```powershell
powershell -ExecutionPolicy Bypass -File tools\make-test-media.ps1
dotnet run --project tools/ReelPrep.Screens -- test-data\screens test-data\media
```

## Data

Settings, window layout, the probe cache and run reports live in `%LOCALAPPDATA%\ReelPrep`. Set `REELPREP_DATA` to
use another folder (the tests do; a copy started with its own data folder runs as a separate instance).

Next to the videos, ReelPrep uses one hidden folder, `.reelprep` (with a `.plexignore`): the swap journal and kept
originals.
