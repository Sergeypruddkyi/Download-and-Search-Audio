# Download and Search Audio

![Download and Search Audio — main window](Assets/Download%20and%20serch%20audio.png)

A portable Windows x64 application for downloading YouTube audio, searching a music collection, and trimming local audio. The current version is **v1.1.0**.

## Features

- **Download Audio** saves the best available YouTube audio as MP3 or in its original format. The app checks the save folder for a matching title before downloading.
- **Check for yt-dlp Update** shows the installed version and checks the official nightly channel. You can approve an available update from the app.
- **Music Search** finds audio by full or partial filename in a selected folder and its optional subfolders. Results support audio preview.
- **Audio Trimmer** shows the waveform of an audio file, lets you preview the selected range, and saves it as a new WAV or MP3.

## Installation

Run `dist/DownloadSearchAudio/DownloadSearchAudio.exe`. Keep `yt.exe`, `deno.exe`, `ffmpeg.exe`, and `ffprobe.exe` next to it. The published build includes the .NET runtime.

## First-run behavior

- `settings.ini` is auto-created on first launch if missing
- Last save folder and search folder are remembered between runs
- Cookie jar (`data\cookies\cookies.txt`) is created after browser export

## Build and test

Use the .NET 10 SDK to publish the Windows x64 application. Run the offline tests from PowerShell.

```powershell
dotnet publish src/DownloadSearchAudio.csproj -c Release -r win-x64 --self-contained true
.\src\Run-DuplicateCheckTests.ps1
```

The publish command writes the application EXE to `dist/DownloadSearchAudio/`.
