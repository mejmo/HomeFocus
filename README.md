<p align="center">
  <picture>
    <source media="(prefers-color-scheme: dark)" srcset="docs/images/logo-dark.png">
    <img src="docs/images/logo-light.png" alt="HomeFocus" width="440">
  </picture>
</p>

<p align="center">
  <a href="https://github.com/mejmo/HomeFocus/actions/workflows/ci.yml"><img src="https://github.com/mejmo/HomeFocus/actions/workflows/ci.yml/badge.svg" alt="CI"></a>
  <a href="https://github.com/mejmo/HomeFocus/actions/workflows/release.yml"><img src="https://github.com/mejmo/HomeFocus/actions/workflows/release.yml/badge.svg" alt="Release"></a>
  <img src="https://img.shields.io/badge/Windows-10%20%7C%2011-0078D6?logo=windows&amp;logoColor=white" alt="Windows 10 | 11">
  <img src="https://img.shields.io/badge/.NET-9-512BD4?logo=dotnet&amp;logoColor=white" alt=".NET 9">
  <img src="https://img.shields.io/badge/self--hosted-100%25%20local-16A34A" alt="self-hosted, 100 % local">
  <img src="https://img.shields.io/badge/cloud-none-16A34A" alt="no cloud">
  <a href="LICENSE"><img src="https://img.shields.io/badge/license-Apache%202.0-blue" alt="License: Apache 2.0"></a>
</p>

<p align="center"><b>Stay in focus while you work from home.</b><br>
HomeFocus quietly tracks where your time goes on your Windows PC, so you can see when work turns into scrolling.</p>

![HomeFocus – weekly overview by category and app ranking](docs/images/app-overview.png)

![HomeFocus – today: day timeline, top apps and websites, categories](docs/images/app-today.png)

## Highlights

- **No cloud**: all data stays on your computer.
- **Local AI categories**: a local [Ollama](https://ollama.com) model sorts apps and websites based on your job title.
- **Chrome extension**: tracks time per website.
- **Phone sync**: pair an Android phone with a QR code and see PC and phone time together (the Android app is coming soon).

## Why HomeFocus

Working from home blurs the line between work and everything else. HomeFocus shows you, honestly and without judgement, how your day really went: how much was deep work, how much was chat, and when the breaks got long.

It is **fully self-hosted**. Everything runs and stays on your own computer, and **nothing is ever sent to the cloud**: no account, no telemetry, no server. Apart from the local connection on `127.0.0.1` for the optional browser extension and, only when you turn on phone sync, an encrypted endpoint on your home network for your paired phones, the only network request is the update check, which asks GitHub for the latest release and sends none of your data (you can turn it off in Settings). Your history lives in a single local file you own.

## Features

- **Automatic tracking** of the active app, once a second, with idle detection (adjustable), pause and sleep handling
- **Dashboard**: day timeline, top apps, categories, weekly and monthly overview, CSV export
- **Categories & rules**: apps are sorted by process name (`devenv.exe`, `steam*.exe`); your own rules also apply to past history
- **Websites**: the HomeFocus browser extension (Chrome, Edge and other Chromium browsers) reports the domain of your active tab, so browser time is split per website. It talks only to the app on `127.0.0.1`; private windows are never reported.
- **Phones**: pair an Android phone with a QR code in Settings. The phone sends its app usage to your PC over your home Wi-Fi, encrypted twice (TLS pinned to your PC, plus a key agreed while pairing). Reports show all devices, only the PC or only the phone; time on both at once counts once. Phone sync is off until you turn it on, and the PC answers only devices on your private network.
- **Tray icon**: today at a glance, pause, starts quietly with Windows
- **Bedtime sleep**: puts the PC to sleep at a set time, with a one-minute warning to postpone or skip
- **Updates**: checks GitHub for a new release and installs it in one click
- Light and dark theme following Windows; English and Slovak UI

Data: `%LOCALAPPDATA%\HomeFocus\data.db` (SQLite).

## Install

Download `HomeFocus-Setup-x.y.z.exe` from [Releases](../../releases). The installer is signed, needs no admin rights and installs to `%LOCALAPPDATA%\Programs\HomeFocus`; .NET is bundled. HomeFocus then starts with Windows straight into the tray. Uninstalling keeps your data in `%LOCALAPPDATA%\HomeFocus`.

## Development

Requires the .NET 9 SDK on Windows 10 or later.

```powershell
dotnet build
dotnet test
dotnet run --project src/HomeFocus.App
```

In Debug builds `HOMEFOCUS_DB` points the app at another database; `HOMEFOCUS_LANG=en|sk` forces the UI language. Debug builds never write the autostart entry.

| Folder | Contents |
|---|---|
| `src/HomeFocus.Core` | database, rules, tracking (Win32), reports, phone sync (`Sync/`) |
| `src/HomeFocus.App` | WPF UI: `Themes/` (custom styles), `Views/`, `ViewModels/`, `Controls/` (charts), `Localization/` |
| `tests/HomeFocus.Tests` | xUnit tests for the core |
| `extension/` | browser extension (Manifest V3). Load it unpacked from `chrome://extensions` for development |
| `installer/` | Inno Setup installer |
| `docs/protocol.md` | phone sync protocol, with test vectors in `docs/protocol-vectors.json` |

## License

HomeFocus is licensed under the [Apache License 2.0](LICENSE).
