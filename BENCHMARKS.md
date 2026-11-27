# Benchmarks

All numbers below were **measured** on the development machine on 2026-11-27. None are estimates.

**Machine**: Windows 11 Pro 10.0.26300, x64, 1200×780 window, 74 Hz display (13.5 ms frame interval). .NET SDK 10.0.302.

**Tools**:
- `tools/capture-window.ps1`: launches the exe, waits, captures the window, and reads `WorkingSet64`, `PrivateMemorySize64` and `TotalProcessorTime` from the OS.
- The app's own `perf` log lines in `%LOCALAPPDATA%\TeamsFast\logs`: `startup.first_render_ms` is the time from process start to WPF `ContentRendered`.
- The Debug-only `--dev-preview --bench-scroll` driver (`src/TeamsFast.App/Views/MainWindow.Bench.cs`).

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

Then read the `perf` lines in `%LOCALAPPDATA%\TeamsFast\logs\teamsfast-<date>.log`.
