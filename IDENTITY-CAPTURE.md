# Track identity diagnostics

The `--identity-report` option collects pseudonymized evidence for comparing
track identifiers reported by Sonos. It marks the collected identifiers as
unverified candidates. The worker verifies Deezer catalog identities
separately.

## Capture a report

Run these commands from the directory containing `SonosTrack.slnx`.
Use the .NET SDK pinned in `global.json`.

```powershell
dotnet restore SonosTrack.slnx -m:1
dotnet build SonosTrack.slnx --no-restore -m:1
dotnet run --project src/SonosTrack --no-build -- --identity-report identity-captures --discovery-timeout 6
```

You can add `--interface` with the computer's local IPv4 address. The
command still prints the normal snapshot. Each run creates a new
`identity-*.json` file in the chosen directory. Direct queries with
`--player` are unavailable in this mode because group members may report
stale local track data.

## Compare captures

Use the same directory for all reports in a comparison. Control playback
as usual in the Sonos app. The diagnostic only reads playback.

1. Start a Deezer audiobook, capture a report, and note the current track.
2. Take another capture after each of the next two track changes.
3. Load a previously captured track from the same album and capture it again.
   Change the queue if possible to distinguish queue position from track identity.
4. Play the same track and album in another room and capture it again.
5. Capture a different album, ideally a different edition with a similar name.
6. Record the filenames and what you did for each capture.

Captures made during a pause or failure can help diagnose faults. Empty
`observations` means the tool collected no playback observations. A report
can still contain error categories and counters if the playback query failed.

## What the report stores

- HMAC-SHA256 fingerprints of DIDL `item-id`, `parentID`, the full
  `TrackURI`, album, title, artists, and player IDs.
- UTC timestamps, playback state, separate album track number and queue
  position, playback position and duration, and broad source type.
- One observation per coordinator with fingerprints of group members.
  Devices without playback capability are excluded.
- Error categories and warning counts. Raw errors and DIDL documents stay local.

Reports omit plaintext room names, IP addresses, titles, IDs, and stream
URLs. The normal terminal output still shows room names and titles.
Timestamps, durations, and relationships remain visible in the report.

The capture directory contains a random 32-byte key in `.capture.key`.
Keep it local when sharing JSON reports. The `sessionFingerprint` identifies
reports that can be compared. Each directory gets a separate key.
`.capture.lock` prevents concurrent writes and can remain after a run.

The tool stops if existing reports lack their key or if the key length is
invalid. Use a new directory to start a new series. The default capture
directory and key are covered by `.gitignore`. Add an ignore rule if you
use another location in the repository.

## Interpret the results

- Equal fingerprints indicate equal input values within a series. The
  tool leaves URIs unchanged and does not extract Deezer IDs.
- DIDL `item-id` and `parentID` are separate candidates. `parentID` can
  identify a container, and the value `0` is kept as reported.
- URI tokens and other temporary values can change while the track stays
  the same.
- Album titles can be shared by different editions. Several artists can
  belong to the same album.
- Queue position and album track number remain separate fields.
- `identityAssessment` remains `unverified-candidates`. Matching
  fingerprints alone cannot establish global uniqueness.
- Status and position are separate Sonos queries. Consider warnings and
  playback state when comparing reports.
- Fingerprints hide URI components. Inspect candidate ID formats locally
  before adding an extraction rule.

## Original diagnostic verification

The feature had 164 passing tests when introduced, including 13 tests for
parsing, fingerprints, session separation, raw data exclusion, group
deduplication, UTC timestamps, failures, persistence, and invalid arguments.
A CLI run with six seconds of discovery wrote a report and returned exit
code 3 because it found no players. That run verified report generation.
