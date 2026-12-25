# XivMediaPlayer.Harness

A console harness that (1) watches FFXIV plugin diagnostic reports, condenses them into
the most common errors with the help of the `opencode` agent, and (2) verifies video
playback headlessly — without launching FFXIV — so playback fixes can be tested
autonomously.

## Build

```powershell
dotnet build Harness/XivMediaPlayer.Harness/XivMediaPlayer.Harness.csproj -c Debug
```

## Commands

### `analyze` — one-shot digest

Parses `*.log` files from the diagnostic report directory (written by
`XivMediaPlayer.Server`'s DiagnosticsController), normalizes each error line into a
stable fingerprint (timestamps/GUIDs/URLs/paths/numbers stripped), ranks fingerprints by
occurrence, and writes a digest (markdown + JSON) to `Harness/artifacts/`.

```powershell
dotnet run --project Harness/XivMediaPlayer.Harness -- analyze
dotnet run --project Harness/XivMediaPlayer.Harness -- analyze --days 7 --top 10 --no-agent
```

After building the digest the harness consults the opencode agent
(`opencode run --auto --format json`) to condense fingerprints into actionable issues
(id, severity, hypothesis, suggested fix, fingerprint keys). Issues are merged into
`Harness/artifacts/state.json`. If the agent is unavailable or returns unparseable
output, a heuristic category-grouping fallback is used instead.

After a successful run, reports that have been reviewed are moved out of the watch
directory (see `archive` below).

### `archive` — move reviewed logs

Reports tracked as processed in `state.json` are moved from the watch directory into
an archive directory — automatically after each `analyze`/`watch` run when
`logs.archiveReviewed` is true (the default), or on demand:

```powershell
dotnet run --project Harness/XivMediaPlayer.Harness -- archive --dry-run
dotnet run --project Harness/XivMediaPlayer.Harness -- archive
```

Default archive directory: `<logs directory>\reviewed` (override with
`logs.archiveDirectory`). Files that changed since they were reviewed are left in
place so they get re-analyzed. Cumulative fingerprint counts live in `state.json`,
so archiving does not lose history.

### `watch` — continuous mode

Polls the report directory (debounced), re-analyzes when new reports arrive, consults
the agent on a cadence, and optionally launches fix cycles:

```powershell
dotnet run --project Harness/XivMediaPlayer.Harness -- watch
```

Auto-fix is controlled by the `autoFix` section of `harness.json`
(`enabled`, `minSeverity`, `maxAttemptsPerIssue`, `baseRef`, `verify`).

### `fix` — agent fix cycle

For the top open issue (or `--issue <id>`):

1. Creates an isolated git worktree + branch `harness/fix-<issue>` from `baseRef`.
2. Runs an opencode agent inside the worktree with the issue context. The agent must
   reproduce the issue headlessly *before* fixing it, then re-run the reproduction to
   confirm the fix and only commit once it passes (red-green). It may write new
   headless tests to do so, but existing verification (selftest assertions, playback
   criteria) must not be weakened.
3. Captures the diff (`diff.patch`, `changed-files.txt`) under
   `Harness/artifacts/fixes/<issue>/attempt-NNN/`.
4. Verifies: builds affected projects, then runs `selftest` (headless playback).
5. When the fix is verified (agent OK + build OK + playtest OK), merges the fix branch into the
   **`Log-Investigated-Issues`** integration branch (created from `baseRef` on first use,
   managed in `.worktrees/integration-Log-Investigated-Issues`). Conflicts abort the merge
   and leave the fix branch intact.

**Review flow:** `main` is never touched automatically. Review the accumulated fixes
on the `Log-Investigated-Issues` branch (`git log main..Log-Investigated-Issues`, or browse
`.worktrees/integration-Log-Investigated-Issues`) and merge into `main` yourself when satisfied.

```powershell
dotnet run --project Harness/XivMediaPlayer.Harness -- fix --top 1
dotnet run --project Harness/XivMediaPlayer.Harness -- fix --issue vlc-mrl-open-failure --no-verify
```

### `playtest` — headless playback verification

Drives `MediaPlayerCore.MediaManager`/`MediaObject` directly: VLC decodes the source and
pushes frames into the `LastFrame` buffer via callbacks; the sandbox samples first-frame
latency, frame progression, resolution, and surfaced errors. No FFXIV, no Dalamud, no
window, no audio device required (use `--spatial-audio` to exercise WASAPI output).

```powershell
# Local file
dotnet run --project Harness/XivMediaPlayer.Harness -- playtest C:\Videos\test.mp4

# Remote stream / HLS
dotnet run --project Harness/XivMediaPlayer.Harness -- playtest https://example.com/stream.m3u8 --live

# With HTTP headers (e.g. YouTube-style requests)
dotnet run --project Harness/XivMediaPlayer.Harness -- playtest https://example.com/video.mp4 --header "User-Agent: Mozilla/5.0"
```

Exit codes: `0` = passed, `1` = failed, `2` = usage/config error.

### `selftest` — built-in regression

Runs three scenarios and writes a JSON report:

1. **local-video** — downloads (or reuses) a sample MP4 and asserts first frame + frame progression.
2. **bad-source** — a missing file must never produce frames (error-surface sanity).
3. **remote-stream** — optional HLS check (skipped when offline).

```powershell
dotnet run --project Harness/XivMediaPlayer.Harness -- selftest --json artifacts\selftest.json
```

## Configuration

`Harness/harness.json` (defaults are baked in; the file is optional):

| Section | Keys |
|---|---|
| `logs` | `directory`, `searchPattern`, `pollSeconds`, `debounceMs`, `processExistingOnStart`, `archiveReviewed`, `archiveDirectory` |
| `analysis` | `windowDays`, `topErrorCount`, `minCountForIssue`, `maxPromptBytes` |
| `opencode` | `binary`, `model`, `agent`, `autoApprove`, `archiveSessions`, timeouts, `consultIntervalMinutes` |
| `autoFix` | `enabled`, `minSeverity`, `maxAttemptsPerIssue`, `useWorktree`, `baseRef`, `verify`, `integrationBranch` |
| `playtest` | `stagingDirectory`, `vlcPath`, `ffmpegPath`, timeouts, `sampleVideoUrls`, `sampleVideoFile`, `sampleHlsUrl` |

## VLC / ffmpeg staging

`MediaObject.Play()` initializes libVLC from `<libVLCPath>\libvlc\win-x64`, where
`libVLCPath` is the plugin's Dependencies directory. The harness mirrors that layout in
`%LOCALAPPDATA%\XivMediaPlayerHarness`:

- Looks for a libVLC runtime in (in order): configured `playtest.vlcPath`, the plugin
  Dependencies dir, the NuGet cache (`videolan.libvlc.windows/*/build/x64`), and the
  build output; copies it into the staging dir once.
- `ffmpeg.exe` is picked up from `playtest.ffmpegPath`, the staging dir, the plugin
  Dependencies dir, or PATH (optional; only needed for ffmpeg-based playback paths).

## Artifacts & state

Everything runtime-generated lives under `Harness/artifacts/` (gitignored):

- `digest-<stamp>.md/.json`, `digest-latest.md/.json` — error digests
- `agent/summarize-*.txt` — raw agent transcripts
- `state.json` — processed reports, fingerprint stats, issues + fix attempts, playtest history
- `fixes/<issue>/attempt-NNN/` — prompt, agent output, diff, build log, playtest JSON
- `logs/harness-<date>.log` — harness log

## Privacy

Report samples are redacted before being written to artifacts or sent to the agent:
cookies, tokens, bearer/authorization headers, stream-proxy session ids (`sid=`),
encoded target URLs (`target=`), and long base64 blobs are scrubbed; OwnerIds are
truncated to their first 8 characters.
