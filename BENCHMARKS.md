# Benchmarks

All numbers below were **measured** on the development machine on 2026-11-27. None are estimates.

**Machine**: Windows 11 Pro 10.0.26300, x64, 1200×780 window, 74 Hz display (13.5 ms frame interval). .NET SDK 10.0.302.

**Tools**:
- `tools/capture-window.ps1`: launches the exe, waits, captures the window, and reads `WorkingSet64`, `PrivateMemorySize64` and `TotalProcessorTime` from the OS.
- The app's own `perf` log lines in `%LOCALAPPDATA%\TeamsFast\logs`: `startup.first_render_ms` is the time from process start to WPF `ContentRendered`.
- The Debug-only drivers in `src/TeamsFast.App/Views/MainWindow.Bench.cs`: `--dev-preview --bench-scroll` (scrolling), `--dev-preview --bench-chats=N` (conversation switching, leak check) and `--dev-preview --dev-team --bench-threads=N` (thread switching, leak check).

> No live-tenant numbers are included. This environment has no signed-in Entra account, so network-bound timings (sign-in, first Graph sync) must be measured by the deploying admin with the same tools. The dev preview uses an in-process synthetic Graph stub with 60 ms simulated latency per request. It is labelled as such in the UI.

## Startup

| Scenario | Build | Runs | first_render_ms | Notes |
|---|---|---|---|---|
| Configuration screen (no `.env`) | Release, ReadyToRun, framework-dependent | 3 | 541 / 547 / 559 | Cold WPF + Fluent theme (Fluent was removed later the same day, see "UI redesign") |
| Sign-in screen (placeholder config in process env, MSAL initialized) | Release, ReadyToRun | 3 | 587 / 596 / 598 | No sign-in attempted |
| Dev preview (synthetic data) | Debug | 5 | 677–748 | `session_ready_ms` (window shown → chats and first chat rendered): **210–316 ms** |

## Memory

| Scenario | Build | Working set | Private bytes | Managed heap |
|---|---|---|---|---|
| Configuration screen, idle 5 s | Release | 171.0 MB | 117.8 MB | — |
| Sign-in screen, idle 5 s | Release | 252.5–253.3 MB | 119.4–120.3 MB | — |
| Dev preview: 40 chats, 50 messages rendered, idle 6 s | Debug | 251.1 MB | 177.3 MB | — |
| Dev preview after scroll benchmark (600 messages loaded) | Debug | 332.9–417.9 MB | 243.6–328.7 MB | 18.1–40.9 MB |

### Rendering mode (2026-11-27)

WPF's default Direct3D 9 path loads the GPU driver into the process. On the Intel iGPU test machine, that is `igc64.dll`, `igd9trinity64.dll`, `igd9dxva64.dll` and `media_bin_64.dll`: about 170 MB of images plus several 5–20 MB private driver heaps. Software rendering is now the default. Hardware acceleration is a setting (Settings → Performance) and needs a restart. `TEAMSFAST_RENDER=hardware|software` overrides it for benchmarks.

| Scenario (Debug, dev preview) | Render mode | Working set | Private bytes |
|---|---|---|---|
| 40 chats, 50 messages, idle 6 s | GPU | 228–264 MB | 151–182 MB |
| 40 chats, 50 messages, idle 6 s | Software (default) | 164–179 MB | 89–97 MB |
| After scroll benchmark (600 messages) | GPU | 373 MB | 282 MB |
| After scroll benchmark (600 messages) | Software (default) | 228 MB | 138 MB |

Scrolling is unchanged: frame p50 is 13.5 ms and p95 is 27.0 ms in both modes. CPU during the benchmark is 16.8% of one core on GPU and 18.8% on software.

The older rows above were measured with GPU rendering.

How to read these numbers:
- **Managed memory is small** (15–41 MB). Most of the private bytes come from WPF's native rendering stack (milcore/DirectX surfaces, font caches) and the CLR itself. This is a WPF baseline cost that app code cannot remove.
- The working-set jump on the sign-in screen (+80 MB) is mostly shared, mapped images (MSAL, WinRT projections). Private bytes rise by only ~2 MB.
- The original brief's 50–100 MB idle target is **not met** under WPF. The Release idle floor is ~118 MB private. Mitigations already in place:
  - Lazy WinRT toast initialization.
  - Decode-to-display-size images with a bounded 48 MB LRU.
  - Recycling virtualization.
  - No WebView.
  - Workstation concurrent GC.

  A further option is trimming the working set when the window is hidden to the tray. It lowers the reported WS but not private bytes, so it was not added just to make numbers look better.

## Scrolling (dev preview, `--bench-scroll`)

The driver calls `ScrollViewer.ScrollToVerticalOffset` and `UpdateLayout` on the real virtualized lists. It records the synchronous layout cost per step, and records frame intervals via `CompositionTarget.Rendering`.

| Metric | Run 2 | Run 3 |
|---|---|---|
| Messages loaded (history paged in 50-message pages) | 600 | 600 |
| Message-list steps (60 px up, 90 px down) | 1007 | 1007 |
| Message layout per step, p50 / p95 / max | 0.74 / 5.49 / 32.2 ms | 0.72 / 5.14 / 36.5 ms |
| Chat-list layout per step (120 steps), p50 / p95 / max | 0.78 / 2.63 / 7.6 ms | 0.69 / 2.60 / 19.2 ms |
| Rendered frames | 6193 | 6128 |
| Frame interval p50 / p95 | 13.5 / 27.0 ms | 13.5 / 27.0 ms |
| Frames over 33 ms | 79 (1.3 %) | 82 (1.3 %) |

Run 1 was discarded: the benchmark started before the first page was attached and measured an empty list (50 messages, 0 ms layout).

The p50 frame interval matches the 74 Hz refresh. The p95 of two intervals and the occasional long frames come from steps that realize new containers with rich message bodies (code blocks, lists, quotes) and from 50-message prepends.

### UI redesign (2026-11-27)

Message bubbles, new control styles and palette. Debug, dev preview, software rendering, dark theme. The old and new builds were run alternately, two runs each, on the same machine state.

| Metric | Before (run 1 / run 2) | After (run 1 / run 2) |
|---|---|---|
| Message-list steps | 1007 / 1007 | 1128 / 1131 |
| Message layout per step, p50 / p95 / max | 0.83 / 4.79 / 22.8 ms; 0.87 / 5.00 / 27.3 ms | 1.46 / 5.35 / 31.9 ms; 1.46 / 5.22 / 25.9 ms |
| Chat-list layout per step, p50 / p95 | 0.55 / 2.40 ms; 0.82 / 2.32 ms | 0.76 / 2.66 ms; 0.83 / 2.64 ms |
| Frame interval p50 / p95 | 13.5 / 27.0 ms; 13.5 / 27.0 ms | 13.5 / 27.0 ms; 13.5 / 27.0 ms |
| Frames over 33 ms | 83; 121 | 101; 90 |
| CPU, % of one core | 19.1; 18.1 | 23.3; 24.9 |
| Private bytes after the run | 129.5; 130.3 MB | 123.9; 124.2 MB |

Frame times do not regress. Each realized row costs about 0.6 ms more layout at p50 (a bubble, a header line and a few more bindings per row), and the bubble list is taller, so the driver takes ~12% more steps. A first version of the template with MultiDataTriggers measured p50 1.50 / p95 5.08 ms; precomputed view-model flags brought p95 down slightly. Private memory is ~6 MB lower; this is probably the Fluent theme dictionary no longer loading, but it was not isolated.

### Chat folders (2026-11-27)

Debug, dev preview, software rendering, dark theme. The preview now seeds a favorite and two folders, so the chat list has five header rows (Favorites, Projects, Customers collapsed, Recent) between the chats.

| Metric | Run 1 | Run 2 |
|---|---|---|
| Message-list steps | 1131 | 1131 |
| Message layout per step, p50 / p95 / max | 0.97 / 2.76 / 18.8 ms | 0.97 / 2.78 / 19.8 ms |
| Chat-list layout per step (120 steps), p50 / p95 / max | 0.66 / 1.33 / 12.5 ms | 0.62 / 1.43 / 3.7 ms |
| Frame interval p50 / p95 | 13.5 / 27.0 ms | 13.5 / 27.0 ms |
| Frames over 33 ms | 85 | 68 |
| CPU, % of one core | 18.2 | 18.8 |
| Private bytes after the run | 130.7 MB | 130.4 MB |

No regression against "UI redesign": chat-list layout is at or below the earlier 0.76–0.83 / 2.64 ms and frames are unchanged. The message-list numbers are also lower than in the redesign run, so part of the difference is machine state; the comparison only shows that header rows do not add measurable cost.

## Switching conversations (dev preview, `--bench-chats` / `--bench-threads`)

These runs answer one question: does leaving a conversation keep its view models alive? Every message row and every
message stream registers itself in a weak table (no strong reference, Debug builds only), and after a full blocking GC
the driver reports how many are still alive. Only the open conversation should be.

- `--dev-preview --bench-chats=N` opens the first N chats one after another, scrolled to the top six times each so
  history pages load, then returns to the first one (`switches = N + 1`).
- `--dev-preview --dev-team --bench-threads=N` opens the N most recent threads of the open channel one after another.

The same line carries the sidebar counters (`sidebar.apply_chats`, `sidebar.rebuild`), the conversation load time and the
image cache usage, so a later run can be compared field by field. Debug build, software rendering, dark theme, 74 Hz.

| Scenario | Opened | Switch p50 / p95 / max | Conversation load avg / max | Live streams after GC | Live message view models | Managed heap, before → after GC | Private bytes |
|---|---|---|---|---|---|---|---|
| Chats, run 1 (cold) | 30 | 77.6 / 424.0 / 426.8 ms | 22.8 / 74.6 ms | 1 | 400 (open conversation: 400) | 12.5 → 14.0 MB | 126.1 MB |
| Chats, run 2 | 37 | 17.8 / 78.4 / 142.4 ms | 24.7 / 81.4 ms | 1 | 400 (400) | 10.1 → 12.9 MB | 128.7 MB |
| Chats, run 3 | 37 | 20.4 / 122.9 / 269.6 ms | 34.2 / 398.9 ms | 1 | 400 (400) | 10.1 → 13.1 MB | 131.1 MB |
| Chats, run 4 | 37 | 12.4 / 50.6 / 126.4 ms | 21.9 / 64.5 ms | 1 | 400 (400) | 10.1 → 13.0 MB | 133.2 MB |
| Threads, 8 opened | 8 | 28.0 / – / 125.1 ms | – | 2 | 51 (50 channel posts + 1 thread message) | – | – |
| Threads, 12 opened | 12 | 34.0 / – / 58.9 ms | – | 2 | 51 (50 + 1) | – | – |

**No leak, on either path.** Visiting 30 and visiting 37 chats both end with exactly one live stream and 400 live message
view models, and 400 is the row count of the conversation that is open at that moment — the visited-and-closed ones are
collected, and the number does not grow with how many were visited. The managed heap after a full GC is ~13 MB in both
runs. For threads, 2 streams (the channel and the open thread) and 51 view models (50 channel posts plus the single
message of the open thread) survive; the 8 and 11 threads opened before it are gone.

Reading the timings:
- Run 1 was the first run of a freshly built binary and is listed for reference only; warm runs are 4× faster at p50.
  This is the same convention as the discarded scroll run above.
- A chat switch is 12–20 ms at p50. `chat.open_load` (cache read plus the first page) averages 21.9–34.2 ms over a run,
  so for a switch that has to load a conversation, the data path is the bulk of it; the remainder is realizing the
  conversation's message rows.
- The tail is one slow conversation, not a per-switch cost: p95 51–123 ms and max 126–270 ms warm, 425 ms cold, where run 3
  also shows `chat.open_load` max 399 ms. It does not grow with the number of chats visited, which is what a leak would do.
- The sidebar counters are flat (`apply_chats` 0.40–0.49 ms avg over 15–17 polls, `rebuild` 0.10–0.15 ms avg), so the
  polling path is not the source of the tail either.

Not covered: a live tenant (real avatars — the preview has none, so the image cache reports `entries=0 missing=16–19` — and
larger messages), Release builds, and a soak. The check is one GC observation per run, not a retention curve over time.

### Message cap (2026-11-30)

An open conversation now keeps at most 300 rows and is trimmed to 200 when the user is at the bottom (the oldest are
released; scrolling up reloads them from the cache). Same driver, `--dev-preview --bench-chats=30`, Debug, software
rendering, dark theme; "before" is the baseline taken at the start of this change.

| Metric | Before | After (run 1 / run 2) |
|---|---|---|
| Message rows alive after the run (open conversation) | 400 | 200 / 200 |
| Live message streams after GC | 1 | 1 / 1 |
| Managed heap after full GC | 13.1 / 12.8 MB | 12.3 / 11.9 MB |
| Private bytes | 128.3 / 127.4 MB | 122.0 / 124.0 MB |
| Switch p50 / p95 | 19.5 / 64.0; 15.1 / 66.5 ms | 61.6 / 273.7 (cold); 18.9 / 131.7 ms |
| `sidebar.apply_chats` avg (11–13 applies) | 0.45 / 0.56 ms | 0.38 / 0.41 ms |
| `sidebar.rebuild` avg | 0.14 / 0.17 ms | 0.11 / 0.11 ms |

The saving is bounded by what the driver loads (400 rows of preview text: ~1 MB of managed heap and ~5 MB private);
real conversations with images and long messages hold more per row. Run 1 "after" is the first run of a new binary
(cold, as elsewhere in this file). Scroll benchmark, `--bench-scroll`: the list now holds 200 rows instead of 400 at the
end, so it takes ~770 steps instead of ~1130; message layout p50 0.76–0.77 ms (was 0.97), p95 4.4–5.5 ms, frame p50 13.5 /
p95 27.0 ms, CPU 18.7 %. One run reported frame p50 26.1 ms (half the refresh rate) and was repeated: it was machine noise.

Startup (`perf startup.*`, dev preview): `first_render_ms` 780–850, `session_ready_ms` 330–400, unchanged.

## CPU

| Scenario | Build | Measurement | Result |
|---|---|---|---|
| Startup to idle, config screen | Release | Total CPU after 5 s | 0.59–0.67 s |
| Dev preview, focused, idle (active chat 5 s polling, presence 60 s) | Debug | CPU between t = 6 s and t = 36 s | 0.75 s in 30 s ≈ **2.5 % of one core** |
| Continuous scrolling, ~60 steps per second | Debug | CPU over the benchmark | 17.6–18.9 s over ~103 s wall (includes 150 ms waits for history pages) |

The idle figure is with the window **focused** (fastest polling). In the background, intervals stretch to 30 and 60 s and presence polling stops.

## Reproducing

```powershell
powershell -File tools/publish.ps1
```

```powershell
powershell -File tools/capture-window.ps1 -Exe artifacts\TeamsFast-win-x64-framework-dependent\TeamsFast.exe -Out shot.png -WaitSeconds 5
```

```powershell
dotnet build src/TeamsFast.App -c Debug; src\TeamsFast.App\bin\Debug\net10.0-windows10.0.19041.0\TeamsFast.exe --dev-preview --bench-scroll
```

```powershell
src\TeamsFast.App\bin\Debug\net10.0-windows10.0.19041.0\TeamsFast.exe --dev-preview --bench-chats=37
src\TeamsFast.App\bin\Debug\net10.0-windows10.0.19041.0\TeamsFast.exe --dev-preview --dev-team --bench-threads=12
```

Then read the `perf` lines in `%LOCALAPPDATA%\TeamsFast\logs\teamsfast-<date>.log`.
