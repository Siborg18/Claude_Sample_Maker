# Sample Maker

A small Windows app that records whatever your PC is playing and saves it as a `.wav` sample. Built with Claude.

It captures the default output device using WASAPI loopback, so anything you can hear (a synth, a browser tab, a DAW) can be grabbed, trimmed and saved in a few clicks.

## Features

- **Record / Stop** with a running timer and a live waveform
- **Level meter** (green / yellow / red)
- **Auto-trim silence** at the start and end (about -60 dB threshold, on by default)
- **Select and trim**: drag on the waveform to select a section, then trim to it
- **Preview** the selection or the whole sample
- **Undo** up to 30 steps (Ctrl+Z)
- **Export formats**: 16-bit PCM, 24-bit PCM (default) or 32-bit float WAV, at the device's sample rate
- Stereo or mono, depending on the output device

## Requirements

- Windows
- .NET Framework 4.x (already installed on most Windows PCs)
- No external libraries. Audio capture uses Windows Core Audio through COM interop, and the UI is Windows Forms.

## Build and run

1. Double-click `Build.bat`, or run it from a command prompt in this folder.
   It compiles `SampleMaker.cs` with the `csc.exe` that ships with .NET Framework 4.
2. Run the resulting `SampleMaker.exe`.

## Where samples are saved

The first save goes to `Music\Sample Maker`. After that, the app remembers the last folder you used (stored in `%APPDATA%\SampleMaker\lastfolder.txt`).

## License

MIT
