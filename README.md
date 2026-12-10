# RaGUI

**Robocopy auto GUI**: a modern Windows front end for **robocopy** that tunes itself. Pick your folders, see exactly what will be copied, replaced and deleted, then watch it run.

<p align="center">
  <img src="docs/screenshots/setup.png" width="49%" alt="Setup: source folders on the left, target on the right, operation below">
  <img src="docs/screenshots/preview.png" width="49%" alt="Preview: every file that will be copied, updated or deleted, before anything changes">
</p>

## What it does

- **Preview first.** See every file that will be copied, updated or deleted before anything changes.
- **Auto-tuned.** Detects NVMe, SSD, hard drive, USB or network on each side and picks threads and buffering to match. Between local drives it can run a short speed test first; on network shares it never writes test files.
- **Real progress.** Percentage, speed and time left, even for multi-threaded copies. Pause and resume.
- **Safe defaults.** Two retries per locked file instead of robocopy's one million.
- **Plain results.** Exit codes and errors explained, with a list of the files that had problems.
- **Full control.** Robocopy's options with search, the exact command, export to `.bat` or `.ps1`.
- **Portable.** One exe. No installer, no administrator rights.

## Use at your own risk

RaGUI does not copy files itself. It builds a command line and runs `robocopy.exe`, the copy tool that Microsoft ships with every Windows. The copying, moving and deleting is done by robocopy. There is one exception: moving a folder to a new place on the same drive is done as an instant rename, without robocopy.

The preview, the tuning and the progress display are RaGUI's own code, and that code can have bugs. Please keep in mind:

- **Move** deletes files from the source after copying them. **Mirror** deletes files from the target that are not in the source. Deleted files do not go to the Recycle Bin.
- Read the preview before you start, and keep a backup of anything you can't afford to lose.
- Try RaGUI on unimportant data first.

RaGUI is provided as is, without warranty of any kind; see the [licence](LICENSE). It is an independent project, not affiliated with or endorsed by Microsoft.

## Requirements

- Windows 10 version 1803 (April 2018) or newer, or any Windows 11. The same `RaGUI.exe` runs on both.
- .NET Framework 4.7.2 or newer, which those Windows versions already include. There is nothing to install.

RaGUI is developed and tested on Windows 10 version 22H2 (64-bit). Other versions in that range should work; please open an issue if one doesn't.

## Install

1. Download `RaGUI.exe` from the Releases page.
2. Put it in any folder and run it.

The file is not code-signed yet, so Windows SmartScreen may show "Windows protected your PC". Choose **More info**, then **Run anyway**. To check that your download is the file that was published, compare its hash with the `RaGUI.exe.sha256` file on the release:

```powershell
Get-FileHash RaGUI.exe -Algorithm SHA256
```

## What RaGUI stores

Everything stays on your computer. RaGUI sends nothing anywhere.

| File | Where | Contents |
|---|---|---|
| `RaGUI.json` | Next to `RaGUI.exe`, or in `%LOCALAPPDATA%\RaGUI` if that folder is read-only | Settings, recently used folders, benchmark results per pair of drives |
| `RaGUI-logs\` | Same place | The robocopy logs of the last 50 runs. They list every file path that was copied |
| `RaGUI-crash.txt` | Same place | Error details, written only if RaGUI crashes |
| `RaGUI speed test … (safe to delete)` | Briefly, in the copy's target folder, only between local drives | Copies of a sample of your files while the optional speed test runs. Deleted right after; if that fails, RaGUI tells you where the folder is |

To remove RaGUI, delete the exe and these files.

## Windows languages

Robocopy's output is translated by Windows. RaGUI reads the log by its structure, not by its words, so it should work in any display language. It is developed on German Windows, and the automated tests also run on English Windows. If something looks wrong in your language, please open an issue.

## Build from source

You need Windows and the .NET SDK, version 7 or newer.

```powershell
dotnet build RaGUI.sln -c Release
```

```powershell
dotnet test RaGUI.sln
```

A Release build also copies the finished `RaGUI.exe` to the repository root. The tests run the real `robocopy.exe` on throwaway folders under `%TEMP%\ragui-tests` and touch nothing else.

## Contributing

Bug reports, ideas and pull requests are welcome.

## Licence

[MIT](LICENSE). RaGUI includes third-party components; see [THIRD-PARTY-NOTICES.md](THIRD-PARTY-NOTICES.md).
