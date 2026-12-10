# RaGUI

**Robocopy auto GUI**: a modern Windows front end for **robocopy** that tunes itself. Pick your folders, see exactly what will be copied, replaced and deleted, then watch it run.

![The preview lists every file that will be copied, updated or deleted before anything changes](docs/screenshots/preview.png)

## What it does

- **Shows a preview first.** Every job starts with a list of the files that would be copied, updated or deleted. Nothing changes until you confirm. Deletions are called out in red, and large ones ask you to type DELETE.
- **Tunes itself for your drives.** RaGUI detects whether each side is an NVMe drive, SSD, hard drive, USB drive or network share and picks the thread count and buffering to match. For big jobs it can benchmark a sample of the real files and remember the winner for that pair of drives.
- **Shows real progress.** Overall percentage, current and average speed, and time left, also for multi-threaded copies where robocopy itself shows none. You can pause and resume.
- **Uses sane defaults.** Two retries per locked file instead of robocopy's one million, and links and junctions are skipped so a copy can't loop forever.
- **Explains the result.** Robocopy's exit codes and errors are translated into plain language, with a list of the files that had problems.
- **Notices unfinished copies.** If a copy was cancelled, the next preview flags the files that were only half written.
- **Leaves you in control.** A dual-pane view gives access to robocopy's options with search, shows the exact command, loads a command from the clipboard and exports `.bat` or `.ps1` scripts.
- **Is one portable file.** No installer, no administrator rights, nothing in the registry.

![Setup screen: source folders on the left, target on the right, operation below](docs/screenshots/setup.png)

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
