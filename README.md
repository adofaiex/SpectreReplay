# SpectreReplay

**English** | [简体中文](README_zh.md)

Replay recording, replay playback and video rendering for *A Dance of Fire and Ice* — it records automatically as you play, and both playback and rendering happen inside the game.

SpectreReplay supports UnityModManager and MelonLoader (mod id `com.spectre.replay`). While you play normally it records that run's keypresses and judgements; afterwards the recording can be played back inside the game exactly as it happened, or rendered to a video file with the audio track included. Nothing is re-simulated behind your back: playback and rendering both run on the game itself, so what you see is what the game produced.

> **On "do I have to play the level again?"** Recording it: **no** — keep the mod on and play normally, and the file is already there. Playback and rendering: **yes** — a replay starts when you restart its level, and a render walks the replay through the level again frame by frame to capture it. That is deliberate (see *Video render* below), not a limitation.

## Features

### Recording

- **Records automatically while you play.** Nothing to start, and no separate run of the level to capture it — the recorder is armed before you enter and collects from the first frame of the run.
- **Saves automatically.** A completed run is written to disk on its own; nothing to click.
- **Manual save.** A hotkey saves the current run mid-level, including the runs you abandon on purpose.
- **Cancel save.** Another hotkey drops the run being recorded — for warm-ups and retries you do not want in the folder.
- **Protection against junk and lost runs.** Runs can be skipped when the game played itself (auto) or when the run contains misses, and a run can still be saved when you fail a level instead of finishing it. Every skip announces its reason instead of dropping the run silently, and editor playtests are exempt from the auto-run rule.
- **Backups.** Optionally keep a second copy of every saved replay, so a bad file never costs you the recording. The copy is taken from the finished file rather than saved a second time, and it is skipped when the main save itself failed.
- **Keyboard sound (optional, off by default).** Microphone input is recorded as its own track for the run and re-triggered by the recorded keypresses on playback. It lives **inside** the replay file (16 kHz by default, or 8 kHz for roughly half the size), so a replay carries its keysounds to another machine without a stray wav sitting next to it.

### Playback

- **Replays play in-game.** The recording drives the real game: hit timings, floors and lifecycle are all restored frame by frame.
- **Load from file.** A file list shows every replay in the save directory; pick one and it is armed. Two container variants are produced: `.sprp` (encrypted, the default) and `.psprp` (unencrypted, for debugging).
- **Open the level directly.** A loaded replay knows which chart it came from, so the mod can open that level for you — editor charts and official levels alike — and land on the right floor once it is ready.
- **Unload.** Drop the armed replay without leaving the level.
- **Key injection.** Keys are injected into the game's input layer, so the game reacts to them exactly as it reacts to your keyboard. Both the synchronous input path and the asynchronous input path are supported; with async input enabled, timestamps come from the game's own input stamps instead of frame boundaries and are noticeably more accurate.
- **Key viewers follow the replay.** KeyViewer-family viewers, Quartz and CheryTools all light up with the replay's keys — including rain animations and per-key counters — without system-level key mirroring, and the game window does not have to be focused.
- **Search the list.** Once replays pile up, type instead of squinting: the list filters by file name as you type, case-insensitively, and Esc clears it. The cloud column has the same box, kept separate — a cloud replay you have not restored locally is never hidden by a local filter.
- **Per-replay keysounds.** Volume, mute and time offset can each be set for a single replay; they apply as you drag, and only *save to replay file* writes them into the file itself (in place, no copy). Anything left unset keeps following the global settings. A replay's keysounds can also be exported to a wav under `keybdsound` in the save folder.
- **Play straight from the cloud.** A cloud replay does not have to be downloaded first: Play streams it from the cloud bytes and writes nothing to disk. Clicking a name only expands its details (song, difficulty, judgement spread, per-hit errors) and never displaces the replay you are playing.
- **Results detail toggle.** The results screen normally hides the *maximum simultaneous keys* stat unless it exceeds 10; a switch makes every result show it.

### Steam Cloud backup

- **Replays ride along with Steam Cloud.** Keysounds are embedded in the replay file, so the cloud normally holds just the replay itself; only when the sound could not be embedded (replays from before this feature, or ones whose compressed payload overshot and fell back to a sidecar wav) does the matching wav travel alongside it. After switching machines or reinstalling, the first launch restores whatever is missing locally, matched by file name — an existing local file is never overwritten.
- **Syncing can be switched off.** Nothing is written to the cloud while it is off and local saves carry on; switching it back on uploads what you already have. *Upload all* does the same in one go, skipping files that are already in the cloud and unchanged.
- **The config is backed up separately.** The mod's `Configs.json` can be uploaded on its own and pulled back on another machine, restoring every setting. The current file is saved as `Configs.json.bak` first, and it takes two clicks to confirm.
- **Deleting only touches the cloud.** Only the cloud copy (and its keysound) goes; the local file stays. Near the quota the panel tells you to clean up old replays.
- **Steam only really sends files when the game closes**, so a replay you just recorded does not appear in the cloud straight away. That is why the panel says *written to the cloud* rather than *synced*.

### Video rendering

- **Renders the replay to a file.** The level is replayed frame by frame with every frame captured deliberately, then encoded together with its audio track.
- **Two frame sources.** *Game view* captures what the game shows, UI included, at window resolution. *Clean camera* renders the game's camera chain into an offscreen texture with no interface at all and at any resolution you like, including supersampling.
- **Encoder and quality presets.** H.264, H.265, or AV1 (MP4/MKV; MOV falls back to H.265 because its muxer rejects AV1); CPU (libx264/libx265/libsvtav1/libaom-av1) or hardware (NVENC/QSV/AMF), four speed/quality tiers, automatic fallback to software when no usable hardware encoder is found.
- **Rate control.** ABR (target bitrate), CRF (quality), CQP (constant quantizer) or CBR (constant bitrate), with an optional software preset (`ultrafast` … `placebo`). WebM stays on VP9.
- **Starting a render no longer stutters.** The encoder is spawned in the background while you confirm the settings and is ready when capture begins; the hardware-encoder probe also waits for ffmpeg to actually start before concluding, so a slow launch no longer falls back to CPU. A finished render consumes the replay and unloads it.
- **Four containers: mp4, mkv, webm, mov.** Codec and audio codec are chosen to match the container (webm, for instance, re-encodes to VP9 + Opus).
- **Format conversion.** Every video in the output directory can be batch-converted to another container, independent of the format the next render will use; files already in the target format are skipped.
- **Tail seconds.** Extra seconds recorded after the chart ends, so the ending animation is not cut off.
- **A/V offset.** At mux time the whole mixed audio track can be shifted by your calibration — it follows the in-game calibration by default, reproducing what the game looks and feels like on a real machine (where speaker-latency compensation hides the calibration lag that offline rendering would otherwise bake into the video), or set a manual 0–500 ms value.
- **JRP key rain follows the render clock.** In rendered video, the rain animation of JipperResourcePack's key viewer moves with song time instead of wall time, so drops fall at their real speed no matter how slow the capture runs.
- **Independent simulation and output FPS.** By default they match. Set simulation FPS separately to change the game/audio step rate; output frames are sampled or repeated by time, without cumulative duration drift.
- **Recover failed muxes after a restart.** Complete video and audio tracks are retained in `RenderTemp`. Use *Find recovery jobs* and *Retry mux* to finish without capturing again. Recovery keeps the original tracks and chooses a new filename when the output exists. Retained tracks occupy disk space until removed; back them up before manually cleaning `RenderTemp`.
- **Disk estimates and diagnostics.** Checks temporary and output space together, including shared drives, and checks a reserve during capture. CRF/CQP estimates cannot guarantee final size. Capture, encoder drain and mux durations are shown and can be copied with diagnostics.
- **Optional fixed random seed.** Fixes Unity randomness and automatic chart particle seeds during a render, then restores their state. Explicit particle seeds are respected; other mods or random sources can still differ.
- **Queue up to 32 renders of the same level.** Queue jobs before starting, each with its own frozen settings, start and range. Jobs restart the level in sequence. Failure or cancellation retains the current entry and pauses; a changed level or replay also pauses. Keep the original replay loaded until the queue finishes. The queue itself is held only for the current game session.
- **The full countdown is recorded.** Song scheduling is deferred until capture is ready, so the GET READY / 3-2-1 / GO lead-in — text included — starts in the video's first frame instead of being eaten by setup time.

### Effect removal

- **Strips chart effects before they run.** Filters and flashes, particles, decorations, camera moves, planet orbit, track animation and colour, hit and hold sounds, checkpoints, input events, frame-rate changes and repeat events can each be removed independently, so a chart can be watched clean or rendered on a machine that cannot keep up with it.
- **Applied at chart decode.** Events are dropped from the decoded level data in one place rather than by intercepting each event type at runtime, so nothing is left behind and patching stays out of it.
- **Does not touch the file on disk.** It edits the in-memory chart only. Saving from the editor is blocked while it is active, so previewing once does not write the stripped chart back over the original; overwriting is a separate switch that is off by default.
- **Keeps conditional decorations.** Unless you ask for *all* decorations to go, decorations referenced by conditional events are kept — otherwise those branches could never fire and the chart would look broken.
- **The whole toggle set can be saved as presets.** Snapshot the current strip toggles under a name and re-apply it any time: applying only touches the keys written in the preset file (missing keys keep their value) and never the master switch or the save override. Presets can be renamed, deleted (two-step confirm), uploaded to Steam Cloud and pulled back — pulling never overwrites a local file of the same name. Dropping a `.json` into the presets folder imports it.

### Audio

- **Exact capture from the mixdown bus.** The soundtrack, hit sounds and hold sounds are captured from the game's final mixing bus, not re-mixed by guesswork, and muxed into the rendered file as its audio track.

### Settings interface

- **Fully self-drawn controls.** Every control is drawn by the mod itself — rounded glass panels, nine-slice textures, animated dropdown menus, custom sliders, capsule switches and animated text fields — so it looks consistent regardless of the game's UI scaling.
- **Fullscreen or floating windowed mode with frosted glass.** Switch between fullscreen layout (with adjustable width/height percentages) and a movable, resizable floating window, both backed by a GPU-blurred game backdrop and a nine-slice soft drop shadow. The replay timeline overlay and toast notification cards share the same blurred glass and soft shadow treatment.
- **Collapsible tree sidebar & custom palette.** Navigate with an animated collapsible tree sidebar or a flat sidebar with sliding top sub-tabs, and customize all nine theme color roles (with HEX and RGBA controls) on the Appearance page.
- **Six pages & 14-language switcher** (Recording, Playback, Video Render, Effects, About, Appearance). By default the interface and notifications follow the game's language, or you can manually switch to any of the **14 supported languages** (Simplified/Traditional Chinese, English, Japanese, Korean, Spanish, Portuguese, French, German, Polish, Czech, Romanian, Russian, Vietnamese) under *Appearance → Language*.
- **Hover explanations.** Each option explains itself on hover with a rounded, animated tooltip that stays within the active viewport.
- **Toast duration and placement are adjustable.** Choose any screen corner or centre; the default is top-left. Long titles and details wrap and the card grows to fit them, so messages are not cut off. Duration lives on the About page (1–10 s, default 3 s). Every message the mod raises scales with it; the few that are worth reading twice (failure reasons often run to two lines) get 2 seconds on top, so they stretch with the setting instead of being pinned by a hard-coded number.

## How it works

### The patch layer

Everything the mod does to the game goes through patches, and patches are declared rather than registered by hand. Each patch method carries an attribute naming its target type and member, the injection point (prefix, postfix, transpiler, finalizer), a priority, the game-version window it applies to, and the feature key it belongs to. A host scans this at load time, resolves each target against the live game assembly, and mounts only what resolves and is in range.

The important part is how feature switches are implemented: **the feature predicate is evaluated when mounting, and a false predicate means the patch is never mounted at all.** It is not an early `return` inside the patch body, and it is not a flag checked on every call. That distinction is what makes the switches trustworthy:

- Flipping a switch takes effect immediately, in the same frame; nothing lingers from the previous state.
- A disabled feature has *no* patched IL in the game, so there is no residual overhead and no half-applied state to reason about.
- Unmounting restores the original method body exactly, which means toggling repeatedly cannot drift.

Version gating is part of the same mechanism. A patch that targets an API that only exists from build X onwards, or a signature that changed at build Y, carries its own version window; the host compares it against the loaded game build and skips patches outside it. Targets that fail to resolve are collected and reported in the settings page rather than swallowed, because a patch that silently fails to mount looks exactly like a feature that does not work.

### Recording

While you play, the recorder samples once per frame and encodes the run into a compact binary stream: for each frame, the key state and the judgement results — hit error, floor index, timestamps — plus the run metadata needed to reproduce the context (chart identity, difficulty, speed, and the per-hit context needed to recompute margins). The stream is then compressed (Brotli quality 6, in a small wrapper that records the algorithm and the original length) and encrypted before it is written to disk. Payloads under 512 bytes are stored raw, and so is anything that fails to compress smaller — the wrapper makes the choice per file, so the reader never has to guess.

The container begins with a magic value, a format version, and — from version 3 on — the key-derivation iteration count. A replay from a newer build is rejected cleanly instead of being half-parsed into something misleading.

#### Design note: the container format

Encryption here exists to keep casual edits out of the file, not to defend against someone determined to read it — the passphrase ships inside the DLL, and no amount of iteration count changes that. So the design targets the three things that *are* fixable:

- **Key derivation is salted and iterated** (PBKDF2-HMAC-SHA256, per-file random salt), which raises the cost of recovering the key from the assembly and defeats precomputed tables.
- **A fresh random IV per file.** The upstream design used a fixed IV derived from a constant string, which made encryption deterministic: two identical runs produced byte-identical files. That is a worse leak than a weak key, because it turns "I have two identical results" into an observable fact.
- **Encrypt-then-MAC.** HMAC-SHA256 covers magic, version, iteration count, salt, IV and ciphertext, and the MAC is verified *before* decryption — so a tampered file is rejected at the first step instead of being fed to CBC to produce garbage (or, one time in ~256, garbage that passes the padding check).

Version 3 writes the iteration count into the header so it can be tuned later without another format break; version 2 files pin the old 60 000 iterations, because that value is not stored in their header.

The compressor is versioned independently of the container: the wrapper's first byte names the algorithm (raw / gzip / Brotli), and a payload whose first byte is `0x1F` is treated as a bare gzip stream from the pre-wrapper layout. That older layout is still read, because replays written before Brotli was introduced carry it.

The read path accepts only this container. Two older layouts are **not readable** — replays saved by this mod before the 2026-10-18 encryption rewrite, and the older fixed-key format of the project this one derives from — because that compatibility fallback was removed deliberately: a decryption routine compiled into the DLL keeps the key right next to the lock.

Keeping the payload compact matters beyond file size: the recorder runs on the main thread during gameplay, so the per-frame cost is bounded and the file stays small enough to keep hundreds of runs.

### Cloud backup

Steam's cloud API only knows files: there is no query, no transaction, and no notion of "what is new locally", so syncing can only be a reconciliation of two file sets:

- The keysound is normally **embedded in the replay body**, so the cloud usually has a single file to move. Only when it could not be embedded (older replays, or ones whose compressed payload overshot and fell back to a sidecar wav) does that extra same-named wav matter; without it the replay still plays, just silently.
- Restoring matches by file name and **never overwrites a local file of the same name**. The cloud copy may be an older write from another machine and the local one may be the run you just recorded — only "local wins" is safe in both directions.
- Writing into the cloud folder is not the same as having uploaded: Steam sends the files when the game exits. That is why the UI says *written to the cloud* and not *synced*.
- The config is stored separately from replays, because otherwise "restore my settings" would turn into a full download.

### Playback

On load, the file is decrypted (MAC verified first), decompressed and decoded into a timeline of key events and hit contexts. During playback the mod replays that timeline against the game's own frame update: the recorded state overrides the live state each frame (planet angle, floor, auto flag, judgement state), and keys are injected into the input layer at the timestamps the recording says they happened. This is why a replay looks identical to the run rather than merely similar: the game's real hit detection runs on the injected input, so the visuals are produced by the same code that produced them the first time.

Two input paths are supported. The legacy path injects key events into the game's keyboard state; the asynchronous path feeds the game's async input queue, which is what the game uses for accurate hit timing when that option is on. Injecting through the queue rather than synthesising key state directly is what makes the timing match a human run instead of the frame boundary.

The keysound does not go through that timeline: it is an **optional segment at the tail of the replay file**, carrying its own segment-version ceiling. The reason for placing it there is that people who never record keysounds should pay nothing for the feature — a replay with no keysound does not write the segment at all, so its bytes are identical to those from the build before this feature existed. A segment header the reader does not recognise (wrong magic, or a version above its own) is skipped whole, leaving the timeline and audio it has already read intact. Each replay's volume, mute and offset overrides live in that same segment, so they travel with the file instead of sitting in the local config: copy the file to someone else and they hear it the way you tuned it.

### Video rendering

Rendering treats the replay as a film strip rather than a live session:

1. The game timeline advances by exactly one simulation step, independently of wall time. Simulation FPS follows output FPS unless configured separately.
2. Integer frame scheduling selects which simulation steps to capture and how many output frames each capture supplies. Equal rates capture once per step. A captured buffer stays owned until all its repeats have been written by the encoder's background thread.
3. Each step, audio is captured too, from the game's mixdown bus, and written as 32-bit float WAV.
4. At the end, the video track and the WAV are muxed into the requested container, with a codec pair that container actually accepts.

The deterministic clock pins the time source itself: `AudioSettings.dspTime` (and the unscaled time family) are detoured during capture so managed callers read base + simulation-steps/simulation-FPS. Song scheduling (`StartMusic`) is held back until capture is ready, and the countdown text gate is reset explicitly, because the render's auto-start otherwise skips the press-to-start flow that normally re-arms the countdown display.

#### Design note: audio capture buffers must match the frame

Unity's `AudioRenderer` consumes exactly as many samples from its capture ring buffer as the length of the array you hand it. It is tempting to allocate one generously sized buffer and reuse it every frame to avoid per-frame allocations — and that is a silent failure: if the array is longer than the samples available this frame, the read pointer is pushed past the write pointer, and from that moment on the capture reports zero available samples and the audio clock freezes. The output is a video whose remaining audio is silence, with no error anywhere.

So the buffer length has to be *exactly* this frame's sample count, per channel, times the channel count. The real frame size fluctuates between 128, 256 and 512 samples as the audio callback jitters, so the native buffer is reallocated when it changes; it lives in unmanaged memory, which makes that cheap. Reusing the buffers that only copy and flush the data — the managed `float[]` and `byte[]` — is fine, because their length carries no meaning for the renderer. The distinction between "buffer I hand to Unity" and "buffer I copy into" is the whole design.

### Audio track

The mixdown capture is started when the render job starts and stopped when it ends. Silence is not treated as failure immediately: the track restarts the capture a bounded number of times (the audio callback can miss its first frames during a scene transition) and only then declares the track dead, which surfaces as a specific error message instead of a silent video with no audio.

## Game version compatibility

Patches are gated on the game's build number (`Releases.releaseNumber`, read reflectively): the floor is **r141**, and **r150** (3.4.0 alpha) is the verified build.

Two APIs changed between 3.3.1 (the release branch, r147/r148) and 3.4.0 — `scrMisc.GetAdjustedAngleBoundaryInDeg` changed both its parameter and its return type, and `RDInput.GetMainHeldKeys` went from returning a fresh list to filling one passed in. Both are bridged at runtime by `Compat/GameCompat.cs`, so **one DLL serves both branches**.

On the compile side this has been checked against three separate `Assembly-CSharp.dll` builds (r147, r148, r150), each a full rebuild from a cleaned `bin`/`obj`. On the runtime side only r150 has been exercised in-game; 3.3.1 still needs a real run.

## Tech stack

- **C# / .NET Framework 4.8.1** for the shared core and loader adapters, matching the game's Mono and MelonLoader runtime.
- **Unity 6000.3.25f1**, game **3.3.1** (release branch) and **3.4.0** (alpha, build **r150**), **UnityModManager 0.33** and **MelonLoader**.
- **Harmony** for runtime method patching, including transpilers.
- **Self-drawn IMGUI** for the standalone settings window: rounded nine-slice background textures, a soft window drop shadow, custom sliders, toggles and text fields — no stock controls.
- **ffmpeg** as an external encoder, distributed with the mod: libx264/libx265/libsvtav1/libaom-av1 for CPU encoding, with hardware (NVENC/QSV/AMF) fallback when available.
- **Offline verification gate**: a `net10.0-windows` test harness that links the real replay codec and audio/format logic and asserts behaviour without launching the game, plus a mutation suite that reintroduces each previously fixed bug and checks that the assertions actually go red. An assertion that cannot fail is treated as a bug in the test.

## Build and install

Requirements: the .NET SDK **10.0 or newer** (the solution file `SpectreReplay.slnx` and the
`net10.0-windows` test harness both require SDK 10), and the managed assemblies of the installed game.

1. Place the game's managed assemblies (`Assembly-CSharp.dll`, `UnityEngine.*.dll`, `0Harmony.dll`, `UnityModManager.dll`, `MelonLoader.dll`, `Newtonsoft.Json.dll`, …) in a folder named `adofai-libs` next to this repository — that is where the project files expect them. Loader/game assemblies are referenced with `Private=false` and are not copied into the packages.
2. Build:

   ```sh
   dotnet build SpectreReplay.slnx -c Release
   ```

3. Choose one loader package and place its files in the matching mod directory.

   - For **UnityModManager**, copy `SpectreReplay.dll`, `SpectreReplay.Loader.UMM.dll`, and `info.json` from the matching `bin/Release` folders.
     The UMM folder is `Mods\SpectreReplay\` (or the folder selected in UMM).
   - For **MelonLoader**, extract the MelonLoader archive directly into the game's `Mods\` folder. Its two DLLs belong at the `Mods\` root so the default MelonLoader folder scan can find the entry. It discovers the adapter through assembly metadata and does not use `info.json`.
   - Add `ffmpeg.exe` for video rendering. It is looked up in the mod folder, then the game root, then `PATH`.

4. With UnityModManager, enable the mod in its mod list. With MelonLoader, the mod enables after the first scene loads. Press **F8** by default to open settings, or rebind it on the Record page. MelonLoader users can enable or disable the mod from its `SpectreReplay` preferences category.

With the default UMM install folder, both loaders store settings and replay data in `Mods/SpectreReplay`, so switching loaders keeps using the same data. If UMM is configured to use another folder, it stores data there. Install only one loader adapter at a time. When upgrading from the earlier MelonLoader archive layout, remove the old `SpectreReplay.dll` and `SpectreReplay.Loader.Melon.dll` from `Mods/SpectreReplay-melon/`, keep its data files, then install the new archive. On first launch, data files are moved into `Mods/SpectreReplay` when no file with that name exists there. Files that collide with existing data remain in the old folder. The old folder itself is kept.

`tools/deploy.ps1 -Loader UMM` deploys the UMM adapter. Use `-Loader MelonLoader` for the MelonLoader adapter. Both store data in `Mods/SpectreReplay`. MelonLoader's entry DLLs are deployed directly to `Mods/` to work with its default subfolder discovery behavior.

## License

SpectreReplay is free software, licensed under the **GNU General Public License, version 3**. See [LICENSE](LICENSE) for the full text.

This mod is a derivative work: the replay engine and the video-render pipeline were ported from the GPL-3.0 **Spectre** project. That origin, the derived parts, and the third-party components involved (ffmpeg, x264, Harmony, UnityModManager, Newtonsoft.Json) are documented in [NOTICE](NOTICE). Attribution there is a condition of the license, not a courtesy — keep it if you redistribute.

A Dance of Fire and Ice and its assets belong to their respective rights holders. SpectreReplay is an unofficial fan-made mod and is not affiliated with or endorsed by them.
