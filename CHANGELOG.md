# Changelog

All notable ElyCast changes are documented here. This project follows
[Keep a Changelog](https://keepachangelog.com/en/1.1.0/) and
[Semantic Versioning](https://semver.org/).

## [Unreleased]

## [1.5.3] - 2026-11-29

### Added

- **Export resources** slider in the clip export card: *Light* lowers ElyCast's priority so the computer stays smooth for other applications, *Balanced* keeps the previous behaviour, and *Full power* raises the priority and switches NVENC to its fastest settings for the same picture (measured on a 4K Anime4K export with an RTX 3060 Ti: 1.25x faster, same file size, VMAF within 0.07 point). The choice is remembered.

### Fixed

- Software AV1 exports (used by GPUs without an AV1 hardware encoder, such as RTX 30 and older) no longer show small grey squares flashing for a frame or two. The SVT-AV1 encoder bundled with libmpv corrupts 64x64 blocks at its faster presets; ElyCast now uses preset 6, which is clean and produces slightly smaller files.

## [1.5.2] - 2026-11-28

### Added

- **Before/after comparison** in the player: the split-screen button of the OSD shows the source as a basic player displays it on the left of a draggable divider, and the picture with every active ElyCast enhancement on the right: upscaling shaders and image effects, ELYCOLOR, deband, RTX VSR and ELYFLOW frame generation (the "before" side keeps the real frames). Works on every mpv engine (ELYCORE, RTX SDK, mpv GPU) and follows the divider live, paused or playing.
- **Before/after clip export**: the export card can split the clip at the middle (source left, ElyCast right) with two zoom insets of the same area to show the gain in sharpness. The zoomed area is picked automatically on the most detailed part of the current picture or by a click on the preview; magnification ×2, ×3 or ×4.
- Exported clips carry a discreet ElyCast logo watermark (with a margin and a light shadow), placed in the corner of your choice. It is part of every export and cannot be turned off.
- Image effects that stack on any upscaling method, on screen and in exported clips: sharp colours (KrigBilateral chroma), darker lines, thinner lines, adaptive sharpening, vibrance and anime deband (Settings > Upscaling).
- **ELYCOLOR Anime Ultra** and **ELYCOLOR Anime Eco+** profiles. Measured on an RTX 4050 Laptop with a 1080p anime in fullscreen: Anime Eco+ costs about the same as Anime4K Fast alone (9.6 W), Anime Ultra about 1 W more.
- Every mpv shader now ships with ElyCast (with its license notices); nothing is downloaded on first use anymore.
- **Clip export**: the player's scissors button exports a range of a film, episode or local video (for example 18:00 to 21:00) as an MP4 (AV1 by default, HEVC or H.264) with every active ElyCast enhancement and, optionally, the chosen subtitle track baked in: the upscaling shader chain (Anime4K, FSRCNNX, NVIDIA Image Scaling, FSR, CAS), ELYCOLOR and ELYSOUND+. On live channels it records the stream from the current moment, then exports the recording the same way. Clips are saved to `Videos\ElyCast`; AV1 and HEVC are 10-bit and about half and two thirds the size of H.264 at the same measured quality; NVENC, AMF or Quick Sync is used when available, a software encoder otherwise.
- `scripts/install.ps1` installs or updates a per-user ElyCast from source (shortcuts, Apps & features entry, out-of-repo NVIDIA and libmpv binaries) and `uninstall.ps1` removes it.

### Removed

- **ELYSMART** (synthetic benchmark, scores, health notifications, runtime monitor and decorative auto-optimizer). It measured nothing the player actually depends on and kept a background sampler running. The first-run wizard now recommends the video engine instantly from the detected hardware and your content choices.

### Changed

- Accent-tinted surfaces (side panels, video stage, dialogs, the now-playing subtitle and the list counter) now follow the chosen accent colour instead of staying violet.
- The French interface now says "Direct" for live channels.

### Fixed

- Seek bar clicks and drags now seek to the intended position reliably.
- RTX VSR playback now selects the NVIDIA adapter correctly on hybrid laptops, and shader upscaling follows the output size.
- Clip export can no longer break because `watermark.png` is missing from an installation: the logo is embedded in `ElyCast.dll` and written to the per-user cache before each export.
- `scripts/install.ps1` no longer deletes the development build (`bin`, `artifacts\Release`) of the checkout, and never after a failed install. Pass `-RemoveBuildOutput` to opt in after a successful install.
- The CI release components now include the bundled `shaders\` folder with its license notices.
- Changing the interface language no longer reconnects the auto-connect profile or reopens the local library in the middle of playback.
- English sessions no longer show French messages for VLC playback errors, the onboarding installation status, the accent label, and the RTX VSR test.
- A saved password that cannot be decrypted (for example, a profile copied from another Windows account) is now reported instead of silently emptied.
- ElyCast no longer fails to start when its console output is redirected.

### Internal

- `MainWindow` (12 partial files, about 6,000 lines and 128 shared fields) became a thin view composing feature controllers under `Shell/`, with WPF-free services under `Services/Playback`, `Services/Library` and `Services/Pipeline`, a data-bound `PlayerViewModel` (CommunityToolkit.Mvvm) and a dependency-injection composition root. Playback behaviour and the mpv, ELYCORE and VLC backends are unchanged.
- New xUnit suite (65 tests) for the playback queue, track preferences, HUD text, media library, pipeline catalogs and playback generations, plus source guards for French coverage, literal colours and undefined XAML resources. CI runs it.
- Silent catch-all blocks were replaced with typed handling or logging; the remaining `async void` handlers go through a single logged helper; WPF binding errors are written to the ElyCast log.

## [1.3.1] - 2026-09-10

### Added

- Instant English and French interface switching, persisted in the protected application state.
- Language selection in the first-run wizard and in Settings > Interface.
- Accent-insensitive multiword search across titles, artists, albums, and categories, with Ctrl+F focusing the relevant search field.
- Automatic recovery from the last valid encrypted state or profile backup.

### Removed

- **ELYSMART** (synthetic benchmark, scores, health notifications, runtime monitor and decorative auto-optimizer). It measured nothing the player actually depends on and kept a background sampler running. The first-run wizard now recommends the video engine instantly from the detected hardware and your content choices.

### Changed

- English is now the default application, repository, documentation, and release-note language.
- Static and dynamic UI text, diagnostics, installers, backend messages, and native renderer messages now use the shared localization catalog.
- Em dashes were removed from tracked text and public release notes.
- Folder and drag-and-drop imports now run through one cancellable background discovery path and preserve navigation changes made while scanning.
- Settings descriptions focus on user choices, and the developer boot-delay control and planned-feature list have been removed from the interface.
- Switching playback backends preserves the current position and paused state.

### Fixed

- Xtream authentication is validated explicitly, numeric identifiers are accepted, duplicate categories no longer abort loading, and credentials are encoded safely in playback URLs.
- Authenticated accounts without live channels can still open their movie and series catalogues.
- M3U playlists now support bare entries, relative local or remote paths, quoted commas, and stable favourites after playlist reordering.
- Invalid EPG rows no longer discard valid programme entries.
- Local imports skip inaccessible folders and directory links instead of freezing or failing before feedback can be shown.
- Removing local media also clears stale resume entries, playlists, queues, favourites, and playback context.
- Albums with the same name but different artists remain separate.
- The Next action now honours manually queued tracks and skips missing files.
- Late catalogue, track, backend, and playback callbacks can no longer update a newer session.
- Corrupt saved data is preserved when neither the primary file nor its backup can be read, preventing silent replacement with defaults.

### Internal

- Added a 33-check production-code regression suite for M3U, Xtream, search, local discovery, identity, normalization, DPAPI migration, backup recovery, and corruption handling.
- Backend callbacks are marshalled asynchronously to WPF with backend identity and playback-generation checks.

## [1.3.0-canary] - 2026-07-12

### Added

- **File import**: Music and Video now offer multi-file selection with media-specific filters in addition to folder import.
- **Drag and drop**: files and folders can be dropped directly into the local list. Mixed audio and video drops are routed to the correct library by extension. Unsupported files are ignored with feedback instead of causing an error.

### Internal

- Folder and file import now share the parallel import engine in `LocalLibraryService.BuildItems` and `ImportFilesAsync`.

## [1.3.0] - 2026-07-12

### Added

- **AudioCore+**: a native D3D11 audio visualizer scene through ELYCORE, including the background, separable Gaussian blur, dimmer, zoom, pan, parallax, bars, particles, and shader-rasterized shockwaves.
- The classic WPF renderer and AudioCore+ now share one canonical simulation, including positions, quantized colors, pen widths, and settings.

### Removed

- **ELYSMART** (synthetic benchmark, scores, health notifications, runtime monitor and decorative auto-optimizer). It measured nothing the player actually depends on and kept a background sampler running. The first-run wizard now recommends the video engine instantly from the detected hardware and your content choices.

### Changed

- AudioCore+ visualizer cadence is decoupled from display refresh and can target 30 to 360 FPS.
- Native rendering snapshots managed state under a short lock, then performs GPU work without holding that lock.
- FRUC and RTX VSR are bypassed automatically while the audio scene is active.

### Fixed

- Background parallax no longer resets abruptly. Pointer position uses `GetCursorPos` and `PointFromScreen`, and the offset is smoothed over time.
- Background framing no longer applies the internal margin that caused excess zoom and shifted pan behavior.
- The debug console now degrades safely when console allocation fails instead of aborting startup.

### Internal

- `SystemMediaTransport` now uses RAII, the rule of five, and `unique_ptr` instead of explicit `new` and `delete`.
- Renderer atomic operations now use sequential consistency.

## [1.2.0]

### Added

- Redesigned local Music area with album, artist, genre, and playlist groups, artwork, details, contextual playback, queueing, shuffle, and repeat.
- Metadata editor that writes title, artist, album, genre, track number, disc number, and artwork directly to files.
- AudioCore+ foundations, including native renderer selection, ELYCORE gating, and FRUC bypass for audio.

### Removed

- **ELYSMART** (synthetic benchmark, scores, health notifications, runtime monitor and decorative auto-optimizer). It measured nothing the player actually depends on and kept a background sampler running. The first-run wizard now recommends the video engine instantly from the detected hardware and your content choices.

### Changed

- Audio import now enriches metadata in the background and merges results by path into the live list.
- Artist grouping recognizes semicolon-separated collaborators.

## [1.1]

### Added

- **ELYSMART** hardware detection, benchmark, explainable recommendations, bounded history, diagnostics, and player health monitoring.
- First-run onboarding for user preferences, detection, benchmark, backend selection, dependency installation, and compatibility tests.
- Redesigned audio player with a real-time FFT visualizer, particles, artwork palettes, animated backgrounds, VSync, and targets up to 360 FPS.
- Separate local audio and video libraries, plus Windows media controls for local audio only.
- Application identity with `ElyCast.exe`, icon, AppUserModelID, and Shell shortcut.

[1.3.0]: https://github.com/kudasaixc/elycast/releases/tag/v1.3.0
[1.3.1]: https://github.com/kudasaixc/elycast/releases/tag/v1.3.1
[1.5.2]: https://github.com/kudasaixc/elycast/releases/tag/v1.5.2
[1.5.3]: https://github.com/kudasaixc/elycast/releases/tag/v1.5.3
[1.2.0]: https://github.com/kudasaixc/elycast/releases/tag/v1.2.0
[1.1]: https://github.com/kudasaixc/elycast/releases/tag/v1.1
