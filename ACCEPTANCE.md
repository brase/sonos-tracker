# Verification

## Automated tests

The 301 Release tests cover group resolution, Deezer identity, SQLite
progress, chapter changes, process restart, missing UPnP events, and the
permanent record of a handled album start.

```powershell
dotnet test SonosTrack.slnx -c Release
```

## Sonos LAN

The worker was tested on Windows with a real Sonos group coordinator and a
Deezer queue.

- The read-only check matched a saved track to its current queue position.
- A manual resume request skipped to the saved chapter once.
- When switching to another Deezer album, the opt-in worker skipped to its
  previously confirmed chapter once.
- After a manual skip back, the selected chapter stayed selected for three
  polls and was saved in SQLite. The skip count stayed at one.

Automatic resume requires a confirmed album change. Restarting an album
that is already playing and deployment to other operating systems were
outside the scope of this LAN test.
