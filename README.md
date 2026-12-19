# Advanced Video Manager (AVM)

Windows video editing, conversion and media downloading. Developed by M.Akif Kızılcık.
AVM is licensed under GPL-3.0-or-later. See LICENSE and AVM-LICENSE-NOTICE.txt.

## Windows setup

Download [AVM-Setup-x64.exe](https://github.com/akifk27/advanced-video-manager/releases/latest/download/AVM-Setup-x64.exe)
for Windows x64. The installer includes the .NET Desktop Runtime. Installation
works offline. On a fresh installation, connect to the internet and select
**Check for Updates** (or **Updates available**) → **Update media tools**
before downloading or editing media. Existing media tools are preserved.

At startup AVM also checks GitHub Releases for yt-dlp/yt-dlp, denoland/deno
and GyanD/codexffmpeg (Windows x64 Essentials). Choose **Check for Updates**
and **Update media tools** to download available tools without reinstalling AVM.
AVM checks the size and GitHub SHA-256 digest, then tests each executable's
version before switching to it. FFmpeg and FFprobe switch together.
Updated tools live under %LOCALAPPDATA%\AVM\ToolUpdates and take priority
over previously installed tools. The original files remain in place.

## Updating from V0.1 or V0.1.1

Save any edits and finish downloads. Click the update button on the home page
and confirm the restart. If using a portable copy, run the installer manually.
The v1.0.1 tag and AVM-Setup-x64.exe filename support both legacy updaters.
V0.1 shipped with internal version 1.0.0. No manual uninstall is required.

## Build

Use the .NET 10 SDK and Inno Setup 6 on Windows.

    powershell -File installer/build.ps1 -Version 1.0.1

Use -Compiler to specify the local ISCC.exe path if needed. The standard build
excludes third-party media executables. Use -BundleTools only for a separate
offline build with the four executables in avmsoftware/Tools after checking
distribution rights and corresponding source requirements.

## Distribution

See avmsoftware/THIRD_PARTY_LICENSES for license texts, tool versions and
verification status. Publish the exact AVM source with the installer. Verify and
provide complete corresponding source for any redistributed GPL executables, and
complete the dependency notices, before public redistribution.
