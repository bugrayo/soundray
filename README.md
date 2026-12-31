<p align="center">
  <img src="Assets/soundray.png" width="150" alt="SoundRay logo" />
</p>

<h1 align="center">SOUNDRAY</h1>

<p align="center">
  <b>One search. Every source. Your music.</b><br/>
  A clean, fast Windows desktop music client that brings Spotify, Apple Music, YouTube Music and your local library together.
</p>

<p align="center">
  <a href="LICENSE"><img src="https://img.shields.io/badge/License-Apache%202.0-blue.svg" alt="License: Apache 2.0" /></a>
  <img src="https://img.shields.io/badge/version-0.1.1--Beta-orange.svg" alt="Version 0.1.1 Beta" />
  <img src="https://img.shields.io/badge/platform-Windows%2010%2F11%20x64-0078D6?logo=windows&logoColor=white" alt="Platform: Windows x64" />
  <img src="https://img.shields.io/badge/.NET-9.0-512BD4?logo=dotnet&logoColor=white" alt=".NET 9" />
  <img src="https://img.shields.io/badge/UI-WPF-6C3FB5" alt="WPF" />
</p>

<p align="center">
  <a href="https://github.com/bugrayo/soundray/releases/latest"><img src="https://img.shields.io/github/downloads/bugrayo/soundray/total?color=brightgreen&label=downloads" alt="Downloads" /></a>
  <a href="https://github.com/bugrayo/soundray/releases/latest"><img src="https://img.shields.io/github/v/release/bugrayo/soundray?include_prereleases&label=release&color=yellow" alt="Latest release" /></a>
  <img src="https://img.shields.io/github/last-commit/bugrayo/soundray?color=informational" alt="Last commit" />
  <img src="https://img.shields.io/github/languages/top/bugrayo/soundray?color=blueviolet" alt="Top language" />
</p>

---

**SoundRay**, birden çok müzik kaynağını tek bir sade masaüstü arayüzünde birleştiren Windows müzik istemcisidir. C# / WPF (.NET 9) ile yazılmıştır; oynatma için LibVLC kullanır.

**SoundRay** is a Windows desktop music client built with C# / WPF (.NET 9) and LibVLC. It merges multiple music sources into one clean interface: unified search, album & artist pages, playlists, a full library, offline downloads and an Apple-Music-style Now Playing screen.

## FEATURES

- **Unified search with type chips** — Search across all enabled services from one pill box; pick **Songs / Albums / Artists / Playlists**. Results are merged without source labels and cached per query, so switching types is instant.
- **Albums & artists** — Album pages with cover, year, track list and **Play / Shuffle / Download**; artist pages with top tracks and an albums tab; drill down from artist albums and go back.
- **Playlists** — Discover YouTube Music, Apple Music and Spotify playlists, paste playlist links, add any playlist to **My Library**; create, rename, delete and edit Spotify playlists.
- **Library** — My Playlists, Favorites, Recently Played, Downloads and Local Music tabs, with instant navigation and background IndexedDB-free JSON persistence in `%LocalAppData%\SoundRay`.
- **Accounts** — Spotify (browser OAuth), Apple Music (`media-user-token`) and YouTube Music (cookies) sign-in through in-app WebView2 windows with automatic token/cookie capture; advanced manual fallback included.
- **Playback** — LibVLC engine: instant play/pause, next/previous, shuffle, repeat, seekbar, volume/mute. Spotify and Apple Music tracks play in-app from a matched source (YouTube Music first, then SoundCloud). If no playable stream can be found, playback never hands off to an external app or browser — SoundRay shows an in-app error toast instead ("Open in source" stays an explicit menu action).
- **Now Playing** — Soft blurred album-cover backdrop, synchronized lyrics rendered straight over the backdrop with smooth 60+ fps slide/scale/fade transitions (no boxed panel), a pulsing note indicator during instrumental intros, stream quality indicator (e.g. `AAC · 256 kbps`) and the up-next queue.
- **Downloads** — Download any track (automatic fallback to a downloadable source, 3 attempts, explicit failure toast). One-press bulk download for albums, artists and playlists with skip-already-downloaded/queued summaries. Downloaded tracks show a **Downloaded** badge everywhere and play offline. Optional MP3 conversion (off by default).
- **Statistics** — Weekly listening chart, source breakdown and most-played tracks.
- **Services** — Per-service toggles (default on: Spotify, Apple Music, YouTube Music, Local Music; optional: SoundCloud, Internet Archive, Radio Browser).
- **Themes, personalization & languages** — Default **Night** palette (white / gray / black) plus Lavender, Sage, Ocean, Rose, Amber, Crimson and Emerald. Personalization options in Settings → General: start page, lyric text size (small / medium / large), backdrop motion toggle and reduce motion. UI languages: **Türkçe, English (full), Deutsch, Français, Español**; defaults to English unless the system language is Turkish, and every screen (player bar, toasts, menus, stats, services) follows the selected language.

## SCREENSHOTS

<table>
  <tr>
    <td align="center"><img src="docs/screenshots/home.png" alt="Home" /><br/><sub><b>Home</b> — recently played, favorites and downloads</sub></td>
    <td align="center"><img src="docs/screenshots/search.png" alt="Search" /><br/><sub><b>Search</b> — merged songs with downloaded badges</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="docs/screenshots/albums.png" alt="Album search" /><br/><sub><b>Albums</b> — merged album results</sub></td>
    <td align="center"><img src="docs/screenshots/album-detail.png" alt="Album detail" /><br/><sub><b>Album detail</b> — Play / Shuffle / Download</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="docs/screenshots/artists.png" alt="Artist search" /><br/><sub><b>Artists</b> — merged artist results</sub></td>
    <td align="center"><img src="docs/screenshots/artist-detail.png" alt="Artist detail" /><br/><sub><b>Artist detail</b> — top tracks and albums</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="docs/screenshots/library.png" alt="Library" /><br/><sub><b>Library</b> — playlists, favorites, recents, downloads, local music</sub></td>
    <td align="center"><img src="docs/screenshots/playlists.png" alt="Playlists" /><br/><sub><b>Playlists</b> — provider sections, link import, search</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="docs/screenshots/settings.png" alt="Settings" /><br/><sub><b>Settings</b> — palettes, language and personalization</sub></td>
    <td align="center"><img src="docs/screenshots/about.png" alt="About" /><br/><sub><b>About</b> — version, license and third-party components</sub></td>
  </tr>
  <tr>
    <td align="center"><img src="docs/screenshots/statistics.png" alt="Statistics" /><br/><sub><b>Statistics</b> — weekly chart, source split, most played</sub></td>
    <td align="center"><img src="docs/screenshots/now-playing.png" alt="Now Playing" /><br/><sub><b>Now Playing</b> — lyrics over the blurred backdrop</sub></td>
  </tr>
</table>

## INSTALLATION

1. Download **`SoundRay-Setup-0.1.1-Beta.exe`** from the [latest release](https://github.com/bugrayo/soundray/releases/latest).
2. Run the installer (Inno Setup; Turkish, English, German, French and Spanish setup languages).
3. Launch **SoundRay** from the Start menu.

- The installer is **self-contained**: the .NET 9 runtime is bundled, so no .NET installation is required.
- **Microsoft Edge WebView2 Runtime** is required for the in-app Apple Music / YouTube Music sign-in windows (usually preinstalled on Windows 10/11).
- Requirements: Windows 10/11 x64.

## BUILDING FROM SOURCE

Requirements: .NET 9 SDK, Windows 10/11 x64. For the installer: Inno Setup 6 (`ISCC.exe`).

```powershell
# Debug build
dotnet build
.\bin\Debug\net9.0-windows\SoundRay.exe

# Self-contained publish (used by setup.iss)
dotnet publish -c Release -r win-x64 --self-contained true -p:DebugType=none -p:DebugSymbols=false -o .\publish

# Installer (setup.iss in project root; output: .\dist\SoundRay-Setup-0.1.1-Beta.exe)
ISCC.exe setup.iss
```

App data is stored in `%LocalAppData%\SoundRay` (`settings.json`, `library.json`, `stats.json`, artwork cache, WebView sign-in sessions, `startup.log`). Settings, library and cookies from the legacy `Tını` data folder are copied automatically on first launch.

## KEYBOARD SHORTCUTS

| Key | Action |
| --- | --- |
| `Space` | Play / Pause |
| `Esc` | Close Now Playing overlay |
| `Ctrl+F` | Focus search |
| Media keys | Play / Pause, Next, Previous |

## LANGUAGES

| Language | Coverage | Selection |
| --- | --- | --- |
| Türkçe (`tr`) | Full UI | Auto (system) / Settings → General → Language |
| English (`en`) | Full UI | Default when system language is not Turkish |
| Deutsch (`de`) | Core UI (rest falls back to English) | Manual / matching system language |
| Français (`fr`) | Core UI (rest falls back to English) | Manual / matching system language |
| Español (`es`) | Core UI (rest falls back to English) | Manual / matching system language |

Translations live in `Assets/lang.json` (embedded resource); missing keys fall back **selected language → English → Turkish source text**. The language can be changed live from **Settings → General → Language** without restarting.

## ARCHITECTURE

| Path | Responsibility |
| --- | --- |
| `Views/`, `Controls/`, `Themes/` | WPF views, `TrackList`, `CardStrip`, Material 3 dark colour & control dictionaries |
| `ViewModels/` | MVVM layer: search & catalog, library, playlists, player, downloads, services, stats, settings |
| `Services/` | `AudioPlayer` (LibVLC), `LibraryService`, `DownloadManager`, `ArtworkService`, `LyricsService`, `ThemeService`, `Loc` (localization) and `Services/Platforms/` source clients |
| `Tools/yt-dlp.exe` | YouTube stream & download resolver (Unlicense) |
| `Assets/` | Logo (`soundray.png`, `soundray.ico`) and translations (`lang.json`) |
| `setup.iss` | Inno Setup installer script |

## PERFORMANCE NOTES

- Page views are created on first visit and kept alive for instant navigation.
- Library changes refresh summaries incrementally; the selected playlist is only re-cloned when it actually changes.
- Downloaded-track matching uses a pre-normalized snapshot with a 2-second cache.
- Covers are decoded at display size (`ImageLoader.DecodeWidth`) with an in-memory + on-disk LRU cache.
- Track lists use UI virtualization (`VirtualizationMode=Recycling`).

> Note: Native AOT and trimming are not supported because WPF uses XAML/BAML and reflection. Audio playback is already native (LibVLC).

## THIRD-PARTY & LEGAL

- Third-party components: LibVLC / LibVLCSharp (LGPL-2.1+), yt-dlp (Unlicense), YoutubeExplode (MIT), TagLibSharp (LGPL-2.1), Microsoft Edge WebView2 (Microsoft license) and .NET / WPF (MIT). See [`THIRD_PARTY_NOTICES.md`](THIRD_PARTY_NOTICES.md).
- LibVLC is distributed as separate DLLs and a `libvlc\win-x64` folder — never statically embedded.
- This repository contains **no copyrighted audio or cover files**. Content shown inside the app and external sources such as YouTube, Spotify and Apple Music are subject to their own terms of use.
- SoundRay is not affiliated with Spotify, Apple Music or YouTube Music; all brand names are trademarks of their respective owners.

## LICENSE

Licensed under the [Apache License 2.0](LICENSE) — © 2026 [bugrayo](https://github.com/bugrayo)
