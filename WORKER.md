# Running Sonos Tracker continuously

The worker reads playback on the Sonos LAN and commits verified track
changes to SQLite atomically. Its status file records the most recent
successful group query and SQLite commit separately.

## Build a Windows release

Run these commands from the repository root with the SDK pinned in
`global.json`.

```powershell
dotnet restore SonosTrack.slnx --configfile NuGet.Config -m:1
dotnet test SonosTrack.slnx -c Release --no-restore -m:1 /nodeReuse:false
dotnet publish src/SonosTrack.Worker/SonosTrack.Worker.fsproj --no-restore -c Release -o artifacts/worker-publish -m:1
dotnet publish tools/LiveProbe/LiveProbe.fsproj --no-restore -c Release -o artifacts/live-publish -m:1
```

The Windows worker requires the ASP.NET Core 10 runtime. Keep the executable
and its companion files together. For another platform, publish the worker
for the target operating system and architecture.

## Run with Docker on Linux

Build the image from the repository root. The build uses the .NET 10 SDK
supplied by the builder image. The final image runs the worker as the
non-root `app` user by default.

```sh
docker build -t sonos-worker:local .
mkdir -p data
if [ ! -e data/worker.json ]; then
  cp worker.example.json data/worker.json
fi
docker run --rm --network host sonos-worker:local interfaces
```

Use host networking on Linux for SSDP discovery and for the optional event
listener to bind to the LAN interface. Docker Desktop host networking
provides TCP and UDP access at the transport layer only.
[Docker host networking](https://docs.docker.com/engine/network/drivers/host/)

Copy the ID of the adapter connected to the Sonos LAN into
`data/worker.json`. Mount the directory at `/data` to keep the configuration,
SQLite database, cache, status, and logs when the container is replaced.
The example uses your Linux UID and GID so it can write to a bind-mounted
directory you own.

```sh
docker run -d --name sonos-worker --network host --stop-timeout 25 \
  --user "$(id -u):$(id -g)" \
  --mount "type=bind,source=$PWD/data,target=/data" \
  sonos-worker:local
docker exec sonos-worker dotnet /app/sonos-worker.dll status --config /data/worker.json
```

Watch live diagnostics with `docker logs --tail 100 --follow sonos-worker`.
For a TrueNAS app, open **Apps → Installed**, select the app, and use
**View Logs** for the worker under **Workloads**. The bind-mounted
`data/logs/` directory also keeps the rotating logs across container restarts.
Choose a Docker stop timeout longer than `shutdownSeconds` if you raise
that setting. Stop the container with `docker stop sonos-worker`.

## Start the worker

```powershell
$release = Resolve-Path ./artifacts/worker-publish
$worker = Join-Path $release sonos-worker.exe
$data = Join-Path $env:LOCALAPPDATA SonosTracker
$config = Join-Path $data worker.json
& $worker interfaces
New-Item -ItemType Directory -Path $data -Force
if (-not (Test-Path $config)) { Copy-Item ./worker.example.json $config }
```

In `worker.json`, set `adapterId` to the adapter that can reach the Sonos LAN.
Then validate the configuration and run the worker.

```powershell
& $worker validate --config $config
& $worker run --config $config
```

Relative paths are resolved against the configuration file. With a single
IPv4 address on the adapter, the worker follows DHCP changes. If the
adapter has multiple IPv4 addresses, set `adapterIpv4` to the address
connected to the Sonos LAN, such as `"192.0.2.10"`. The worker waits for
that address if it becomes unavailable. On startup, it creates its data
directories and checks write access.

The example configuration uses defaults. You can override `pollSeconds`,
`discoverySeconds`, `discoveryWindowSeconds`, `lanTimeoutSeconds`,
`captureBudgetSeconds`, `backoffInitialSeconds`, `backoffMaxSeconds`,
`candidateDelaySeconds`, `sqliteTimeoutSeconds`, `storageBudgetSeconds`,
`shutdownSeconds`, `heartbeatSeconds`, `logSizeBytes`, `logFiles`,
`logLevel`, and `logToConsole`. Restart the worker for configuration changes
to take effect.

## Diagnose the worker

The worker writes JSON lines to stdout and to rotating `worker*.jsonl`
files in `logDirectory`. The file log retains up to five files of about
10 MiB each by default. Docker controls retention of the stdout stream.
Set `"logToConsole": false` to keep operational events in the file log.

At the default `Information` level, look for `worker_start`,
`worker_state`, the periodic `heartbeat`, and `auto_resume` events.
Resume results include the coordinator device ID, Deezer album ID, queue
version, outcome, and seek count. For a verified target they also include
its queue position when known. An unconfirmed album start includes the
first condition that failed, such as `queue_unchanged`.

Set `"logLevel": "Debug"` to add discovery counts, poll timing, and per-room
resume checks such as `event_frame_unavailable` or
`configured_coordinator_not_observed`. Switch back to `Information` after
capturing the issue. Track titles and room names from committed playback
events appear only in the file log. Review device and album IDs before
sharing logs.

## Check status and stop the worker

Use the same paths in a second terminal.

```powershell
& $worker status --config $config
dotnet ./artifacts/live-publish/sonos-live.dll show (Join-Path $data tracking.sqlite)
```

`processActive` checks the process ID, start time, and heartbeat.
`lastPollUtc` includes successful queries of paused or stopped groups.
`lastCommitUtc` records a confirmed SQLite commit. `events` counts new
playback events in this run. `pendingBatch` indicates a commit in progress.
The status command is read-only.

Press Ctrl+C in the worker's terminal to stop it cleanly. A completed
capture batch can use its own storage budget to finish committing. On the
next start, the worker reads the saved state. A second writer for the same
database or catalog is rejected.

| Exit code | Meaning |
| --- | --- |
| 0 | Command succeeded or worker stopped cleanly |
| 2 | Invalid arguments or configuration |
| 3 | Another writer is active, or the status or log path is in use |
| 4 | Storage error or status file unavailable |
| 5 | Unexpected fatal error |

## Resume a Deezer audiobook

Use the Sonos app to load the album into the room's queue. Get the room's
device ID from `sonos-track` and the external `albumId` from
`sonos-live show`. The album must have verified saved progress.

```powershell
& $worker resume-check --config $config --player $playerId --album $albumId
& $worker resume --config $config --player $playerId --album $albumId
```

`resume-check` verifies the target without changing playback. `resume` reads
the saved progress at the start of the command, checks the active local
queue, and attempts at most one skip. Later tracks stay in the queue.
If the target is already selected, it keeps its current playback position.
After a confirmed skip from paused or stopped playback, the worker can send
one `Play` command. During active playback, the skip is sufficient.

With `--debug`, the worker prints diagnostics to stderr and keeps the final
JSON result on stdout. The diagnostics include the saved track ID, the active
source, the queue position, the playback state, and any command sent.

```powershell
& $worker resume-check --config $config --player $playerId --album $albumId --debug
& $worker resume --config $config --player $playerId --album $albumId --debug 2>&1 |
    Tee-Object -FilePath ./resume-debug.txt
```

The JSON result includes the outcome, explanation, queue position,
`seekAttempts`, and `playAttempts`. A competing request for the same group
coordinator returns exit code 3. Exit code 4 indicates a failed check, a
rejected request, or a selected chapter with inactive playback. Exit code 6
indicates an uncertain outcome. Sonos may have carried out the skip. The
worker sends each playback command at most once per request.

## Resume automatically when switching albums

Enter the desired device IDs in `autoResumePlayers` and restart the worker.
An empty list disables automatic resume. Replace the example ID with the
one reported by `sonos-track`.

```json
"autoResumePlayers": ["RINCON_EXAMPLE01400"]
```

Play a verified Deezer album in the Sonos app until the worker has recorded
a baseline for the room. When another Deezer album starts, the worker
correlates the new album source with the new queue version and checks that
playback started on the first track. The configured device must be the
confirmed group coordinator.

The worker reads the earlier saved progress before committing the new
album's first observation. It records the album start in SQLite before
attempting a skip. It then tracks the playback Sonos reports, including
manual chapter changes. An album already playing, pause, and play remain
ordinary capture events.

The worker listens for local Sonos events on the configured IPv4 adapter.
In `logs/worker.jsonl`, `auto_resume_subscribed` confirms the subscription
and `auto_resume` with status `baseline` confirms the starting state.
Later `auto_resume` entries show the album ID, queue version, outcome, and
number of skip attempts.
