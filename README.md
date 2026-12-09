# Sonos Tracker

Sonos Tracker reads grouped Sonos playback on your local network. It saves
album progress and track changes for verified Deezer titles in SQLite.
When you switch to another album, the tracker can resume it from the last
confirmed chapter.

| Command | Purpose |
| --- | --- |
| `sonos-track` | Show a snapshot of all reachable Sonos rooms |
| `sonos-worker` | Track playback continuously, report status, and resume manually or automatically |
| `sonos-live` | Read saved progress with `show` or run a limited capture |

## Build and run from source

This F# project uses .NET 10. The SDK version is pinned in
[`global.json`](global.json). The published worker requires the ASP.NET Core
10 runtime. The computer and the Sonos devices must be reachable on the same
local network.

```powershell
dotnet restore SonosTrack.slnx --configfile NuGet.Config
dotnet test SonosTrack.slnx -c Release --no-restore
dotnet run --project src/SonosTrack -c Release --no-restore -- --verbose
```

The snapshot command discovers devices over SSDP and reads playback over
local HTTP. It shows the room name, device ID, playback state, and track.

## Track playback continuously

For containers, see [Running the worker with Docker](WORKER.md#run-with-docker-on-linux).

Copy [`worker.example.json`](worker.example.json) to `worker.json` in a
local data directory. Find the LAN adapter ID with `sonos-worker interfaces`
and enter it in `worker.json`. The worker writes the SQLite database,
catalog cache, status file, and logs to the configured paths.

```powershell
New-Item -ItemType Directory -Path ./data -Force | Out-Null
if (-not (Test-Path ./data/worker.json)) { Copy-Item ./worker.example.json ./data/worker.json }
dotnet run --project src/SonosTrack.Worker -c Release -- interfaces
```

After setting the adapter ID, start the worker in the foreground. Press
Ctrl+C to stop it cleanly.

```powershell
dotnet run --project src/SonosTrack.Worker -c Release -- run --config ./data/worker.json
```

Read the saved progress from a second terminal.

```powershell
dotnet run --project tools/LiveProbe -c Release -- show ./data/tracking.sqlite
```

Requests to Deezer use public numeric track IDs. The worker caches catalog
metadata locally after it verifies a match.

## Resume an audiobook

Load the album into the intended room's queue using the Sonos app.
`sonos-live show` gives you the Deezer album ID and `sonos-track` gives you
the Sonos device ID.

```powershell
$playerId = 'RINCON_EXAMPLE01400'
$albumId = '123456'
dotnet run --project src/SonosTrack.Worker -c Release -- resume-check --config ./data/worker.json --player $playerId --album $albumId --debug
```

Replace both example IDs. `resume-check` verifies the saved track and its queue
position. Use `resume` to skip to the saved chapter once.

To resume automatically when you switch to another Deezer album, add the
appropriate Sonos device IDs to `autoResumePlayers`. Manual chapter changes,
pause, and play continue as usual. The [worker guide](WORKER.md) covers
configuration, status, and troubleshooting.

## Verification and diagnostics

- [Windows and Sonos LAN verification](ACCEPTANCE.md)
- [Local track identity diagnostics](IDENTITY-CAPTURE.md)
