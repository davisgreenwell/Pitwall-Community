# Pitwall

**Telemetry analysis for iRacing** — by Green Delta Systems

[Download the installer](https://github.com/davisgreenwell/Pitwall-Community/releases/latest/download/Pitwall-Setup.exe) · [Support](https://greendeltasystems.com/support)

Pitwall runs locally without a license key, activation, or periodic online checks.

Pitwall captures live telemetry from iRacing, logs every lap, and gives you tools to understand where you're fast, where you're slow, and what to fix.

## What's new in 1.1.0

- **Try Demo** opens an isolated window with a simulated stint. The fastest and slowest clean laps open in Compare. The simulator is disabled in that window. Each demo uses a fresh folder under the Windows temporary directory.
- **Compare** ranks up to three independent time losses for the focused lap against REF. It divides the reference trace around local speed minima, falling back to equal sections when there are no distinct corners. Click a result to zoom and highlight the map. Negative brake and full-throttle shifts mean earlier input. Dashes mean the event could not be measured. Treat the results as observations, not driving instructions.
- **Practice** by selecting a loss or Ctrl-dragging on delta. Save a named section and goal for that track layout. Press Play, cycle through 0.5×, 1×, 2× and Overview, loop a section, or step through the reference recording. Overview takes about ten seconds.
- **Stints** follows the selected Browser session. Review clean runs, a five-lap rolling median, variability, pace change, estimated fuel range and air and track temperatures when available. Filter within 3 °C of the selected session or include imported recordings. Compare Stint loads the best lap and the lap closest to the mean.
- **Live** shows observed capture rate, skipped ticks, largest gap and pending saves. A separate writer drains completed laps in order. At capacity the app explicitly pauses. Keep Pitwall open to retry failed writes. Hover over Browser timing labels for lap quality. Automatic personal records are local to the current driver, car and layout. Star a complete imported lap to target it.
- **Browser → Import .IBT** reads a finalized local iRacing recording. Review the track and driver before importing. Only finished laps are stored. Missing incident or surface history prevents a clean classification. Matching file contents are detected by SHA-256. Recorded sessions are separate from personal bests. New shares omit identity, date and labels by default. Settings controls this behavior.
- **Settings → Library** checks for missing and unreadable laps and counts unreferenced files. Back Up saves a verified folder snapshot with recordings, annotations, goals and maps. Restore a Copy previews the library and creates a new copy before switching. Keep the old library until verified. Browser can undo the latest deletion within five minutes or until another deletion. Backups exclude deleted recordings, settings and logs.
- **Compatibility**. Existing databases gain new tables and an optional details column. Older lap times without provenance show Unknown. Theoretical best requires known, matching sector layouts. Timing differences over 2% or 0.5 seconds, whichever is greater, disqualify a shared recording from live reference use.

## Features

### Live Telemetry
- Up to 60 Hz capture from iRacing shared memory through Pitwall's custom managed reader
- Starts recording automatically when iRacing connects (can be turned off in Settings)
- **Live delta** against your personal best, session best, or a marked reference lap, with a predicted lap time
- Real-time speed, RPM, gear, throttle/brake/steering, and current/last/best lap times
- Automatic lap splitting with official timing when available and labeled estimates otherwise
- Lap status: valid, off-track, incident, spin, out-lap, in-lap, or partial (started mid-lap, reset, or towed)
- A new session starts whenever the track, car, or session (practice/qualify/race) changes

### Session Browser
- All sessions stored in SQLite (track, car, driver, iRating, date), searchable by track, car, or session type
- Every lap with time, sector times (your best sector in each position in purple), and status
- Best lap, **theoretical best** (stitched from your fastest sectors), and lap-time consistency
- Mark a ★ reference lap per car/track, rename laps, share or delete laps, delete sessions
- Double-click any lap to load it into the Compare view

### Lap Comparison
- **Track map** — drawn from your own lap (iRacing's live data has no GPS, so the path is rebuilt from speed and yaw rate) or from an imported KML; colored by speed, time gained/lost, throttle, brake, or consistency
- **Graphs by distance or time** — speed, throttle, brake, steering, gear, delta, and consistency, in your units
- **Delta graph** — cumulative time delta vs. the reference lap. Positive = you're slower. The slope tells you where you're losing (or gaining) time.
- **Delta sync** — Ctrl+click the delta graph to zero it from a point, or Ctrl+drag to compare one section. If you messed up turn 1, sync from after turn 1 to see how the rest of the lap compares.
- **Consistency** — speed spread at each track position across the loaded laps. Peaks are corners you don't know yet.
- Comparisons require the same track layout and matching position coverage. Complete laps share a common track-position grid; partial laps are compared only when their recorded coverage matches.
- **Coach notes** — right-click a graph to pin a note ("brake 5m later here"); notes show on every graph and the map
- Click **REF** on any loaded lap to make it the reference; Shift+drag a graph to slide the focused lap

### Quality of Life
- **CSV export** — full telemetry data or comparison data for analysis in Excel, Python, MATLAB, etc.
- **Lap sharing** — export a lap as a `.pwtshare` file (zipped metadata + telemetry blob) and import laps from friends or teammates
- **Settings** — units (match iRacing, metric, imperial), auto-recording, live delta reference, data folder location, and colors: every track map ramp, the live delta, and the Compare lap line colors (with a colorblind-friendly preset)

## Architecture

```
Pitwall.sln
├── Pitwall.Core          Domain models, analysis math, CSV export
│   ├── Models/           TelemetrySample, Session, Lap, TrackMap, Annotation
│   ├── Capture/          LapTracker (lap splitting, timing, validity), LapTiming
│   ├── Analysis/         LapResampler, DeltaAnalyzer, LiveDelta, TheoreticalBest, ConsistencyAnalyzer
│   ├── TrackMaps/        KML import, DeadReckoning, TrackMapBuilder
│   └── Export/           CsvExporter
├── Pitwall.Sdk           Custom managed iRacing shared memory reader
│   ├── Native/           Header structs, constants
│   ├── IrsdkClient       MemoryMappedFile reader with variable cache
│   └── SessionInfoParser Extracts track/car/driver from YAML
├── Pitwall.Telemetry     Background capture service
│   └── TelemetryCaptureService   60Hz polling, lap detection, blob persistence
├── Pitwall.Storage       SQLite + binary blob persistence
│   ├── PitwallDataRoot   Schema bootstrap, connection management
│   ├── Repositories      Session, Lap, Annotation CRUD
│   ├── Blobs/            Versioned gzipped binary lap format (.pwtb)
│   └── LapShareService   Import/export .pwtshare files
├── Pitwall.App           WPF UI (.NET 10, MVVM)
│   ├── Themes/           Dark theme with racing accent colors
│   ├── ViewModels/       Main, Live, SessionBrowser, LapCompare, Settings
│   ├── Views/            XAML views with ScottPlot charts
│   └── Infrastructure/   Settings, units, converters, dark title bar
└── tests/Pitwall.Tests   xUnit tests (lap timing against simulated laps, maps, storage)
```

## Dependencies

Pitwall uses third-party components under their respective licenses. The table below lists key packages; transitive dependencies, native libraries, and the bundled .NET runtime also have applicable license and notice requirements. Customer distributions must include the required third-party license texts and notices.

| Package | License | Purpose |
|---------|---------|---------|
| CommunityToolkit.Mvvm | MIT | MVVM base classes, source generators |
| Microsoft.Data.Sqlite | MIT | SQLite access |
| ScottPlot.WPF | MIT | High-performance 2D plotting |
| SQLitePCLRaw packages | Apache-2.0 | SQLite provider and native library packaging |
| SkiaSharp / HarfBuzzSharp | MIT package licenses; native component notices also apply | Chart rendering and text shaping |
| OpenTK.redist.glfw | zlib-style | Native GLFW windowing library |

The full texts ship as `legal\THIRD-PARTY-NOTICES.txt`, generated from the exact package versions the build resolves. After changing dependencies or the .NET version, build once and regenerate it:

```bash
python -I legal\make_notices.py src\Pitwall.App\obj\project.assets.json %USERPROFILE%\.nuget\packages legal\THIRD-PARTY-NOTICES.txt
```

A test fails if a bundled package is missing from the notices.

## Data Storage

By default everything lives in `%LOCALAPPDATA%\GreenDelta\Pitwall\` (the data folder can be moved in Settings):

- `pitwall.db` — SQLite database (sessions, laps, annotations)
- `laps/` — binary telemetry blobs (`.pwtb`, gzipped, ~50KB per lap)
- `TrackMaps/` — imported KML track maps
- `settings.json` — app settings (always in the default folder)
- `logs/` — diagnostic logs, one file per day, kept 14 days (app events and errors, never telemetry)

Unexpected errors are logged and shown in a dialog instead of closing the app. Settings → Support previews a basic system summary. Full diagnostics optionally add settings and logs, which may contain paths and past session summaries.

## Building

```bash
build.bat
```

Publishes a self-contained single-file `build\Pitwall\Pitwall.exe` that runs on any Windows x64 PC without .NET installed. The customer installer is built separately with `installer\build-installer.bat` (see `installer\README.md`). For development:

```bash
dotnet build Pitwall.sln
dotnet test tests\Pitwall.Tests
```

For testing and screenshots, `demo.bat` opens the built exe on a separate folder of simulated sessions (`%LOCALAPPDATA%\GreenDelta\Pitwall-Demo`): three fictional tracks, three cars, practice/qualifying/race sessions with out-laps, in-laps, off-tracks, incidents and a spin, reference laps, coach notes, and a teammate's `.pwtshare` in its `Share` folder to try importing. `demo.bat regen` rebuilds it. The generator (`tools\Pitwall.DemoData`) runs simulated telemetry through the real lap tracker and never writes to the real data folder.

Requires a current stable .NET 10 SDK and Windows (WPF). `global.json` selects a stable .NET 10 SDK. Set `PITWALL_DATA_ROOT` to point the app at a different data folder, e.g. a copy of real data for testing; settings are then kept in that folder too.

Before publishing a customer release, update the .NET 10 SDK, run `dotnet test tests\Pitwall.Tests` and `dotnet list src\Pitwall.App\Pitwall.App.csproj package --vulnerable --include-transitive`, then rebuild the self-contained executable. Runtime and native dependency patches require a new customer build.

## iRacing Integration

Pitwall is a standalone Green Delta Systems product. Its `Pitwall.Sdk` project contains a custom managed reader for the iRacing shared-memory protocol and a focused session-info parser. It reads the simulator's shared memory directly in read-only mode and does not depend on a third-party iRacing SDK wrapper.

Memory-map names, telemetry type values, and binary structure layouts match iRacing's protocol so the reader can interpret the simulator's data.

The local IBT reader follows the [recording layout](https://svappslab.com/iRacing/IRacingTelemetrySDK/irsdk-data-format/). The [telemetry field reference](https://github.com/vipoo/iRacingSDK.Net/blob/master/DataFeed/GeneratedTelemetry.cs) documents the optional fuel and temperature channels. No external SDK code or runtime dependency is required.

## Licensing and privacy

Free and source available under the [Green Delta Systems Free Redistribution License](LICENSE). You may use, modify and redistribute Pitwall. Copies, including modified versions, must be free of charge, with matching source under the same terms. Keep all notices, document your changes and use a distinct installer identity for a fork.

Both Debug and Release builds open directly to the main window. Upgrading preserves existing sessions and settings. You can leave the old activation file in place for use with earlier versions.

The privacy policy and third-party notices in `legal/` are available in Settings → About and ship alongside the executable.

## Releasing

1. Update `SOURCE.txt` with the matching source URL. Bump `<Version>` in `src\Pitwall.App\Pitwall.App.csproj` and `AppVersion` in `installer\Pitwall.iss`.
2. Run `installer\build-installer.bat`, then install over the previous version and verify that Pitwall opens without a key and that laps and settings survive.
3. Publish the source with its version tag and attach `installer\output\Pitwall-Setup.exe` to the matching GitHub release. Update the download version on the website.

Pitwall is not affiliated with, endorsed by, or sponsored by iRacing.com Motorsport Simulations, LLC. iRacing is a trademark of iRacing.com Motorsport Simulations, LLC.

Third-party components retain their respective licenses and notices.
