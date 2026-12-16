# Visor

A lightweight Rainmeter-style app for Windows 10/11: a **functional notch** at the top of the screen
plus **desktop widgets**. It lives in the system tray, can start with Windows, and when idle uses
about 0.1% CPU and ~15 MB of memory.

<p align="center">
  <img src="docs/screenshots/desktop.png" width="100%" alt="Visor: notch, desktop widgets and the ASCII live wallpaper">
</p>

## Features

**Notch** (top-center of the primary monitor)
- Collapsed: time, CPU load, battery (or RAM on desktops).
- Hover to open it: a large clock with date, CPU / memory / battery bars, and quick actions:
  - media: previous / play-pause / next (works with Spotify, YouTube in a browser, any player);
  - volume: mute / down / up;
  - screenshot, calculator, File Explorer, Task Manager, Windows Settings, Visor menu.
- Click the stats to open Task Manager; click the clock to open notifications and calendar.
- Hides itself during fullscreen games, video and presentations (can be turned off).
- **Stays out of your way.** Every few seconds, and right after you switch apps, Visor asks UI Automation
  (the accessibility API screen readers use) what lies under the notch. If it's a button, tab, link,
  text field, menu item or text, the notch slides along the top edge to the nearest clear spot and
  comes back to the center once that clears.
- **Tucks away when there's no room.** If every spot along the top is taken (a browser with a full row
  of tabs, for example), the notch shrinks to a tiny black marker at the top center. The marker is
  click-through, so the tabs under it keep working. To open the notch anyway, rest the cursor on the
  very top edge above the marker for a moment; it opens, and tucks away again when you move off.
  It comes back by itself once there's free space.
- **Last background app.** A small bubble beside the notch shows the icon of the app you were in
  just before the current one. Hover it to see the window title, click to switch to it (it works like a
  one-tap Alt+Tab), right-click to hide it until you switch apps again.

**Jarvis, the voice assistant**

Press **Ctrl+Alt+J** (or the microphone button in the open notch, or the tray menu) and speak. The notch
grows into a wide island with a Siri-style orb that swirls with your voice, and an animated rainbow glow
runs around the screen edges while Jarvis listens, thinks and talks. Click the island or press the
hotkey again to stop. Or just say "Jarvis" (wake word, tray menu > Jarvis).

- **Instant, offline commands** (no internet, no cost): "what time is it", "what's the date",
  "volume up/down", "mute", "next track", "pause", "take a screenshot", "lock the computer",
  "how much battery", "CPU usage", "memory usage", "open calculator / notepad / settings / task manager",
  "search for ...".
- **Open anything by name:** "open steam", "open downloads", "open my project folder", "open the report
  file", "open drive D", "open this PC", "open the recycle bin". Jarvis indexes in the background (low
  priority, refreshed every 15 minutes) every installed app including Store apps (`shell:AppsFolder`),
  folders in your profile (4 levels) and on each drive (2 levels), and files on the Desktop, in Documents
  and Downloads (3 levels). Matching is fuzzy, so misheard names ("spatifi") still work; add "folder",
  "file" or "app" to say which kind you mean.
- **Your own voice commands** (tray menu > Jarvis > Voice commands): give a command one or more English
  trigger phrases and a list of steps run in order: open a file, folder, URL (spotify:, steam://) or
  an app by name; run an .exe with arguments (started in its own folder, as games expect); media keys;
  key combos like ctrl+alt+t; wait; say something. Example: "open genshin" opens the game, waits, opens
  Spotify and presses play. Your phrases are added to Whisper's vocabulary, so game names are recognized.
  Each step row has a "..." button to pick the exact file; an Open step with a file runs that file itself
  (an exe starts, a picture or video opens in its default app).
- **Files run, not their folders:** "open ..." indexes programs (Program Files, AppData\Programs, each drive)
  plus pictures, videos and music, prefers a matching file over a folder, and when it lands on a program's
  install folder it starts the program's main exe. Say "... folder" to get the folder instead.
- **Name & voice** (tray menu > Jarvis > Name & voice): rename the assistant ("Friday") and that name
  becomes the wake word and how it introduces itself. Voices: offline neural voices from Piper
  (`%AppData%\Visor\piper`, voices in `%AppData%\Visor\voices`; British male "Alan" is the default, more
  can be downloaded from the dialog, about 60 MB each) or any installed Windows voice, with a speed slider
  and a Test button.
- **Cloned voices** ("Cloned: …" in the same list): XTTS-v2 runs locally from `..\VoiceClone` (Python venv,
  PyTorch CUDA, model in `VoiceClone\models`; CPML licence, non-commercial use only). "Clone from file…"
  turns any audio or video with 10-30 s of clean speech into `VoiceClone\voices\<name>.wav` (needs ffmpeg).
  When a cloned voice is selected Visor starts `xtts_server.py` hidden on 127.0.0.1:5005 and stops it on
  exit. The model takes about a minute to load, and the Piper voice speaks until it's ready. After that a
  sentence takes about 2 s on a GTX 1650. The server uses ~1.8 GB of video memory and gives it back
  after 3 idle minutes (the next sentence then takes 2-4 s longer).
- **Everything else goes to the built-in model by default: free, offline, no extra program.** Visor runs
  Qwen2.5-0.5B-Instruct (`qwen2.5-0.5b-instruct-q4_k_m.gguf`, 469 MB in `%AppData%\Visor\models`) itself,
  through llama.cpp ([LLamaSharp](https://github.com/SciSharp/LLamaSharp)), on 4 CPU threads; the GPU
  isn't used. The model loads (about 1 s) the moment you begin speaking and is freed 3 minutes after the
  last answer. The first word comes about 1.3 s after a question, then about 45 tokens per second
  (i5-11400H). It's a small model: fine for short facts and chat, weak at reasoning. Any other chat
  GGUF file works: put it in the models folder and set `LocalModel` in `config.json`.
- **Or Claude** (tray menu > Jarvis > Answer with Claude): `claude-opus-5-5`, low effort for speed. The answer streams in
  and Jarvis starts speaking after the first sentence. Follow-up questions within five minutes keep the
  context. If a safety classifier declines a request, a server-side fallback model answers instead
  (`fallbacks: default`).
- **Claude API key** (only for the Claude option): tray menu > Jarvis > Set Claude API key. It's encrypted with Windows DPAPI for your
  account. Without one, Visor uses `ANTHROPIC_API_KEY` or an `ant auth login` profile if you have one,
  and otherwise local commands still work.
- **Speech recognition is Whisper** (whisper.cpp, model `ggml-small.en.bin`, 465 MB in
  `%AppData%\Visor\models`), fully offline. In tests it got 7 of 8 clean phrases word for word, against
  4 of 8 for base.en, and still transcribes a short request in about 0.5 s on the CPU. The model loads when
  you start talking and is freed after 3 idle minutes. The always-on wake word check uses the lighter
  `ggml-base.en.bin` (141 MB), and only a phrase that starts with the name and carries a command is read
  again with small.en. Without small.en, base.en does everything. `WhisperModel` in `config.json` picks a
  model file by name. A repeated phrase ("open it. open it.") is collapsed, and decoding is capped by the
  clip's length so a looping transcript can't keep the CPU busy.
- **Tune recognition with your own voice**: tray menu > Jarvis > Keep my last 30 requests as audio. Each
  request is saved in `%AppData%\Visor\recordings` as a WAV with a .txt of what Whisper heard.
  Quiet speech is picked up from about 0.006 RMS (laptop mics), and every recording is automatically
  amplified (up to 24x) before Whisper hears it. The wake word also accepts accented variants such as
  "Charvis" or "Darvis".
  Short phrases are transcribed in about 0.3 s: the audio window is fitted to the phrase instead of
  Whisper's fixed 30 s. Without the model file, Visor falls back to the Windows (SAPI) recognizer.
- **Wake word "Jarvis"** (tray menu > Jarvis). The mic stays open, but Whisper only runs on short phrases
  (under 8 s, followed by a pause) that a cheap loudness check picks out, so a quiet room costs about
  0.1% CPU. Say "Jarvis" (or "Hey/OK Jarvis") and wait, or say it in one breath: "Jarvis, open the
  browser". Other speech, including similar names, is ignored. While Jarvis is on screen the wake
  listener ignores the mic so it can't hear itself.
- **Conversation mode** (on by default; panel tile or tray menu > Jarvis): after an answer from the model,
  Jarvis listens for about 6 more seconds, so you can reply without saying the name. Silence ends the
  conversation quietly; "bye", "that's all" or "never mind" ends it with a goodbye and clears what the
  model remembers. The built-in model keeps the last 8 exchanges for 10 minutes. Commands such as
  "open ..." end the conversation.
- **Voice volume and speed**: sliders in the quick-settings panel (left click on the tray icon). Volume
  changes are heard at once, even mid-sentence (Piper and cloned voices); the speaker icon mutes.
  Saved as `VoiceVolume` / `VoiceSpeed` in `config.json`.
- Answers are spoken with the Windows "David" voice. Nothing is loaded until you first talk to Jarvis.

**ASCII live wallpaper** (tray menu > Live wallpaper)

3D figures drawn with terminal characters (`" .:-=+*#%@"`) on black, live behind the desktop icons.

- Figures: Fusilli (two spinning corkscrew pastas), Cubes (two wireframe cubes), Big Cube, DNA (a double
  helix travelling endlessly along the screen diagonal), Black Hole ("Gargantua": a near edge-on disk with
  fake gravitational lensing that lifts the far side over the shadow and mirrors a thin arc under it,
  Keplerian shearing texture, Doppler beaming, infalling clumps, a pulsing photon ring, lensed twinkling
  stars, a colour gradient from deep tint to near white, and bloom). Its own settings: disk tilt,
  lensing, Doppler strength, star density, bloom.
- Settings (with a live preview): figure, rotation speed, FPS (30/45/60/90/120), line thickness (not for
  Fusilli, which is a solid surface), character colour (white/green/amber), grid columns (default 96;
  rows follow from the screen and the font's cell shape). Stored in `config.json` under `Wallpaper`.
- Pauses itself when the desktop can't be seen (a fullscreen app or game, a window covering the monitor,
  the locked screen, the display switched off) and drops to 30 FPS on battery.
- One render surface per monitor, positioned in physical pixels (per-monitor DPI).
- Cost at 60 FPS on 1920x1080 (i5-11400H): 0.25-0.6% of total CPU (3-7% of one core), 0 bytes
  allocated per frame, about 0.3-1.2 ms per frame. Quitting Visor removes the window and re-applies
  the original wallpaper.

<p align="center">
  <img src="docs/screenshots/wallpaper-settings.png" width="85%" alt="Live wallpaper settings with a preview">
</p>

**Lock screen** (tray menu > Live wallpaper > Use as lock screen picture): Windows doesn't let apps run on
the lock screen, so Visor renders a full-resolution ASCII frame of your wallpaper scene and sets it as the
lock screen picture, refreshed every 30 minutes, after each unlock and when settings change. Turning it off
puts your previous picture back.

**Starts at sign-in:** "Start with Windows" uses a per-user Task Scheduler logon task (no admin), which
starts Visor right away instead of waiting for Windows' startup-app delay; published builds are
precompiled (ReadyToRun). The tray and notch are ready in about 0.5 s (about 1.2 s from a cold disk).

**Desktop widgets** (translucent glass panels that always stay below your windows)

| Widget | Shows |
|---|---|
| Clock | time, seconds, date |
| CPU and memory | load and one-minute history graphs |
| Calendar | current month with today highlighted (double-click opens Calendar) |
| Network | download/upload speed with a graph |
| Drives | free space per drive (double-click opens This PC) |
| Note | sticky note (double-click to edit) |

- Drag with the left mouse button; positions are remembered.
- Right-click a widget to lock all widgets, remove it, or edit a note.

**Tray icon, left click**: the quick-settings panel: talk button, tiles for notch, wallpaper, wake word,
widget lock, autostart and audio keeping, voice volume and speed sliders, where answers come from
(built-in / Claude / OpenJarvis), shortcuts, and live CPU/RAM. Esc or a click elsewhere closes it.

<p align="center">
  <img src="docs/screenshots/quick-panel.png" width="320" alt="Quick-settings panel">
</p>

**Tray icon, right click** (or the gear in the panel): the full menu: Jarvis (talk, wake word, API key), add widget, lock widgets, show notch, move notch away from
buttons and text, hide notch when there's no free space, show last background app, hide notch in fullscreen apps, **start with Windows**,
open settings folder, quit.

## OpenJarvis backend (optional agent)

Tray menu > Jarvis > **Answer with OpenJarvis** sends free-form questions to
[OpenJarvis](https://github.com/open-jarvis/OpenJarvis) (Python, Apache-2.0), running locally as an agent
that can act on the PC. Visor's own commands ("open ...", time, volume, your voice commands) are still
handled instantly by Visor first. Only the rest goes to the agent. The interface, voice and every action
on Windows stay in C#.

How it fits together:

- `jarvis/` is the OpenJarvis git submodule, **unmodified**. Its remote is called `upstream`.
- `Assistant/OpenJarvis/JarvisHost.cs` runs `jarvis serve` hidden on `127.0.0.1:8000` when the first
  question comes (or with Visor, if "Start the backend with Visor" is on).
  - It reuses a backend that is already running, waits for `GET /health`, and restarts it after a crash
    (up to 3 times in 5 minutes).
  - The process sits in a job object, so it stops whenever Visor stops, even if Visor is killed.
  - Log: `%AppData%\Visor\logs\openjarvis.log`.
- Visor writes the backend's settings to `%AppData%\Visor\openjarvis\config.toml` on every start
  (`OPENJARVIS_HOME`):
  - localhost only;
  - telemetry and analytics off;
  - the assistant's name and spoken-style system prompt;
  - tools `think`, `calculator` and Visor's own tools.
  Cloud API keys are removed from the backend's environment, so it stays local.
- `Assistant/OpenJarvis/JarvisClient.cs` streams `POST /v1/chat/completions` (server-sent events) and
  keeps the conversation for five minutes.
- `Assistant/OpenJarvis/VisorMcpServer.cs` gives the agent Visor's actions as MCP tools. It listens on
  `127.0.0.1:8765/mcp` with a token that changes every start. The tools:
  - `visor_open`: apps, games, folders, files, sites;
  - `visor_media`: play/pause, tracks, mute, volume;
  - `visor_command`: your voice commands, by name;
  - `visor_status`: time, battery, CPU, RAM;
  - `visor_wallpaper`: on/off, scene.
  Calls are logged to `logs\visor-tools.log`.
- Settings are in tray menu > Jarvis > OpenJarvis settings: folder, uv, engine, model, agent, ports and
  autostart. They are saved in `config.json` under `OpenJarvis`.

Speed and load (GTX 1650, `qwen2.5:3b`):
- The backend starts in about 12 s and uses a few hundred MB of RAM while it runs.
- Answers that need a tool take 1-3 s once the model is loaded; the first question after loading took
  about 50 s.
- With a tool-using agent the answer arrives in one piece when the agent is done, so speaking starts
  later than with the built-in brain.
- Tool calling needs at least a 3B model; `llama3.2:1b` is not reliable for it.

### Set it up on a new PC

1. Run a model server for it, e.g. [Ollama](https://ollama.com) with `ollama pull qwen2.5:3b`
   (OpenJarvis needs one; the built-in brain doesn't).
2. Install [uv](https://docs.astral.sh/uv/), e.g. `winget install astral-sh.uv` or `pip install uv`.
   It downloads a suitable Python (3.10-3.13) by itself if needed.
3. Get the source with the submodule:
   `git clone --recurse-submodules <your Visor repo>`, or `git submodule update --init` in an existing clone.
4. Install the backend: `cd jarvis` then `uv sync --extra server`. This creates `jarvis\.venv`.
   To keep everything on another drive, set `UV_CACHE_DIR` and `UV_PYTHON_INSTALL_DIR` first.
5. Build and run Visor, then choose tray menu > Jarvis > Answer with OpenJarvis. "Check" in OpenJarvis
   settings confirms the install. If something is missing, Visor says what to run.

Updating OpenJarvis: `cd jarvis`, `git fetch upstream`, `git checkout <tag or upstream/main>`,
`uv sync --extra server`, then commit the new submodule pointer in Visor.

Your own fork: fork https://github.com/open-jarvis/OpenJarvis on GitHub, then in `jarvis`:
`git remote add origin https://github.com/<you>/OpenJarvis.git`. Point the submodule at it with
`git submodule set-url jarvis https://github.com/<you>/OpenJarvis.git`. Keep `upstream` for updates.
Licence: OpenJarvis is Apache-2.0. Its licence ships as `licenses\OpenJarvis-LICENSE.txt`. See
`THIRD-PARTY-NOTICES.md` and tray menu > About Visor. If you change files in `jarvis/`, mark each
changed file as modified and list it in the notices.

## Build and run

Requires the [.NET 8 Desktop Runtime](https://dotnet.microsoft.com/download/dotnet/8.0) (or SDK).

```powershell
.\build.ps1                 # -> dist\ (Visor.exe + libraries, ~18 MB, uses the installed .NET)
.\build.ps1 -SelfContained  # -> dist\ that runs without installing .NET (bigger)
```

Keep the whole `dist` folder together: Whisper's native libraries live in `dist\runtimes\win-x64\`.

For development: `dotnet run -c Release`.

"Start with Windows" writes the current exe path to
`HKCU\Software\Microsoft\Windows\CurrentVersion\Run`. If you move the exe, toggle it again.

Settings live in `%AppData%\Visor\config.json`; errors are logged to `error.log` next to it.

## Why it's light and smooth

- C# + WinForms + plain Win32. No WPF, Electron or browser engine.
- Every window is a layered window drawn into a **persistent DIB section**: GDI+ writes straight into
  the buffer that `UpdateLayeredWindow` presents, so a frame allocates nothing and copies nothing.
- The notch window never resizes. It is allocated at full size and only the shape inside animates;
  fully transparent pixels are click-through.
- Animations are **vsync-paced**: a background thread waits on `DwmFlush` (the compositor's frame)
  and the UI thread draws one frame per refresh, so it runs at your display's rate (60/120/144 Hz).
  The notch opens on a slightly underdamped spring and closes critically damped; button highlights fade.
  When nothing moves, the frame thread sleeps completely.
- System metrics (CPU, RAM, battery, network, drives, fullscreen state) are sampled on a background
  thread once a second, so slow calls never stall the UI. Network and drive sampling only run while
  their widgets exist.
- One UI tick per second, aligned to the wall clock. Each widget redraws only when what it shows has
  changed (the calendar once a day, drives every 30 s, a note only after editing).
- Dragging a widget doesn't touch the Z-order on every move.
- Jarvis costs nothing until used. While it's on screen, the orb animates at 60 fps and the edge
  glow redraws 20 times a second; between redraws only the strips' window opacity follows your voice.
- UI Automation probes run on their own thread, so a slow or frozen app can't stall the notch.
  They only run while the notch is closed and the cursor is away from it, and they sample a
  small grid of points instead of walking the whole UI tree.
- Background/server GC are disabled, and the working set is trimmed after start and every 10 minutes.

Measured on a 144 Hz laptop: frame interval 7.0 ms (p95 7.2 ms), draw time 0.55 ms per frame.

## Project layout

```
Program.cs          entry point, single instance, error log
TrayApp.cs          tray, menu, shared tick, widget create/remove
NotchWindow.cs      notch: geometry, springs, placement, side bubble, buttons
UiaProbe.cs         background UI Automation check of what the notch would cover
RecentApps.cs       foreground hook, last background app, its icon and title
Win.cs              window/UIA interop
Wallpaper/          ASCII live wallpaper: AsciiRenderer (UI-free), Scenes (IAsciiScene x5),
                    GlyphAtlas, WallpaperSurface, DesktopHost (WorkerW / 24H2), AsciiWallpaper,
                    WallpaperSettingsForm
Assistant/          Jarvis: flow and states, Whisper + SAPI voice engine, local commands, built-in
                    model (LocalBrain, LLamaSharp), Claude client (streaming), key dialog, hotkey, orb and edge glow
Assistant/OpenJarvis/  OpenJarvis backend: JarvisHost (process), JarvisClient (chat API),
                    VisorMcpServer (tools for the agent), OpenJarvisSettingsForm
jarvis/             OpenJarvis (git submodule, unmodified, Apache-2.0)
THIRD-PARTY-NOTICES.md  licences of included and bundled software
LayeredWindow.cs    per-pixel-alpha window base + FrameClock (vsync driver)
Widgets/            DesktopWidget (drag, Z-order, menu, redraw keys) + 6 widgets
SystemStats.cs      background sampler: CPU / RAM / battery / network / drives
Config.cs           JSON config and autostart
Theme.cs            colours, fonts, drawing primitives, app icon
Native.cs           P/Invoke
```

To add a widget: subclass `DesktopWidget`, implement `Draw` and `StateKey`, then register it in
`TrayApp.WidgetTypes` and `TrayApp.Create`.

## Debugging

- `$env:VISOR_DEBUG="1"`: the notch stays open and widgets sit above all windows (for screenshots).
- `$env:VISOR_JARVIS_ASK="question"` (+ `$env:VISOR_SILENT="1"`): asks Jarvis a typed question on start
  (several turns separated by `|` make a scripted conversation),
  without the microphone (and without speaking).
- `$env:VISOR_WALLPAPER_STATS="1"`: logs wallpaper fps, frame cost and per-frame allocations to
  `%AppData%\Visor\wallpaper.log`.
- `$env:VISOR_JARVIS_DEMO="1"`: shows a silent "speaking" Jarvis scene for visual checks.
- `$env:VISOR_OPEN_PANEL="1"`: opens the quick-settings panel on start (for screenshots).
- `$env:VISOR_BRAINLOG="1"`: logs built-in model load time, answers, first-word time and tokens/s to
  `%AppData%\Visor\logs\brain.log`.
- `$env:VISOR_WAKELOG="1"`: logs mic levels and every phrase the wake listener checks to
  `%AppData%\Visor\wake.log` (useful if "Jarvis" doesn't trigger).
- `$env:VISOR_PROBELOG="1"`: logs every UI Automation probe (points, control types, hits) to
  `%AppData%\Visor\probe.log`.
- `$env:VISOR_BENCH="1"`: the notch opens and closes by itself for ~11 s and writes frame pacing and
  draw time to `%AppData%\Visor\bench.txt`.

## Known limitations

- `Win + D` (Show desktop) temporarily hides the widgets; they return with the next window.
- The notch is on the primary monitor only.
