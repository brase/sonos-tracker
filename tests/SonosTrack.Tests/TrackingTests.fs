namespace SonosTrack.Tests

open System
open SonosTrack
open SonosTrack.Tracking
open Xunit

module TrackingTests =
    let identity = ObservationTests.identity
    let observation coordinator members album track seconds : PlaybackObservation =
        { CoordinatorId = coordinator; MemberIds = Set.ofList members; Rooms = members
          ObservedAtUtc = DateTimeOffset.Parse("2026-11-03T20:00:00Z").AddSeconds seconds
          State = Some Playing; Identity = Some(identity album track); Metadata = None; Quality = Ready }
    let single track seconds = observation "A" [ "A" ] "book" track seconds
    let step state row = Tracking.applyBatch state [ row ]
    let progress album (state: TrackingState) = state.Progress[ContentIdentity.album (identity album "unused")]

    [<Fact>]
    let ``A1 A2 A1 tracks the latest observed chapter including backwards jumps`` () =
        let first = step Tracking.empty (single "1" 0)
        let second = step first.State (single "2" 5)
        let third = step second.State (single "1" 10)
        Assert.Equal<int64 list>([ 1L; 2L; 3L ], [ first; second; third ] |> List.collect _.Events |> List.map _.Sequence)
        Assert.Equal(TrackChanged, third.Events.Head.Reason)
        Assert.Equal(identity "book" "1", (progress "book" third.State).Identity)

    [<Fact>]
    let ``another album never overwrites the previous book`` () =
        let first = step Tracking.empty (single "4" 0)
        let second = step first.State (observation "A" [ "A" ] "other-book" "1" 5)
        Assert.Equal(2, second.State.Progress.Count)
        Assert.Equal(identity "book" "4", (progress "book" second.State).Identity)

    [<Fact>]
    let ``unchanged polls update LastSeen without poll history or moving progress timestamp`` () =
        let first = step Tracking.empty (single "1" 0)
        let repeated = step first.State (single "1" 20)
        Assert.Empty repeated.Events
        Assert.Equal(2L, repeated.State.NextSequence)
        Assert.Equal((single "1" 20).ObservedAtUtc, repeated.State.Streams["A"].LastSeenUtc)
        Assert.Equal<Map<ContentKey, PlaybackEvent>>(first.State.Progress, repeated.State.Progress)

    [<Fact>]
    let ``pause and read errors preserve progress and returning same track invents no event`` () =
        let first = step Tracking.empty (single "1" 0)
        let paused = { single "2" 5 with Quality = Skipped [ NotPlaying ]; State = Some Paused }
        let pausedResult = step first.State paused
        let failed = { single "2" 10 with Quality = Skipped [ TrackUnavailable ]; Identity = None }
        let failedResult = step pausedResult.State failed
        let resumed = step failedResult.State (single "1" 20)
        Assert.Equal<Map<ContentKey, PlaybackEvent>>(first.State.Progress, resumed.State.Progress)
        Assert.Empty pausedResult.Events
        Assert.Empty failedResult.Events
        Assert.Empty resumed.Events

    [<Fact>]
    let ``restored stream and progress state suppress unchanged observations after restart`` () =
        let beforeRestart = step Tracking.empty (single "2" 0)
        let restored = { Streams = beforeRestart.State.Streams; Progress = beforeRestart.State.Progress
                         NextSequence = beforeRestart.State.NextSequence; NextStreamSequence = beforeRestart.State.NextStreamSequence }
        let afterRestart = step restored (single "2" 60)
        Assert.Empty afterRestart.Events
        Assert.Equal<Map<ContentKey, PlaybackEvent>>(restored.Progress, afterRestart.State.Progress)

    [<Fact>]
    let ``retrying the same complete batch is idempotent`` () =
        let batch = [ single "1" 0; observation "B" [ "B" ] "book" "7" 0 ]
        let first = Tracking.applyBatch Tracking.empty batch
        let replay = Tracking.applyBatch first.State batch
        Assert.Empty replay.Events
        Assert.Equal(first.State, replay.State)

    [<Fact>]
    let ``concurrent unchanged stream cannot reset progress on every poll`` () =
        let b track seconds = observation "B" [ "B" ] "book" track seconds
        let first = Tracking.applyBatch Tracking.empty [ single "1" 0; b "7" 1 ]
        let aChanged = Tracking.applyBatch first.State [ single "2" 5; b "7" 6 ]
        let repeated = Tracking.applyBatch aChanged.State [ single "2" 10; b "7" 11 ]
        Assert.Equal(identity "book" "2", (progress "book" repeated.State).Identity)
        Assert.Single aChanged.Events |> ignore
        Assert.Empty repeated.Events
        let bChanged = Tracking.applyBatch repeated.State [ single "2" 15; b "6" 16 ]
        Assert.Equal(identity "book" "6", (progress "book" bChanged.State).Identity)

    [<Fact>]
    let ``simultaneous changes use UTC then ordinal coordinator order regardless of input order`` () =
        let batch = [ single "1" 0; observation "B" [ "B" ] "book" "7" 0 ]
        let forward = Tracking.applyBatch Tracking.empty batch
        let reverse = Tracking.applyBatch Tracking.empty (List.rev batch)
        Assert.Equal(forward, reverse)
        Assert.Equal("B", (progress "book" forward.State).CoordinatorId)
        Assert.Equal<string list>([ "A"; "B" ], forward.Events |> List.map _.CoordinatorId)

    [<Fact>]
    let ``delayed new stream can add evidence without regressing newer global progress`` () =
        let newer = step Tracking.empty (single "4" 100)
        let late = step newer.State (observation "B" [ "B" ] "book" "1" 50)
        Assert.Single late.Events |> ignore
        Assert.Equal(identity "book" "4", (progress "book" late.State).Identity)

    [<Fact>]
    let ``unambiguous coordinator handover preserves stream identity without false track change`` () =
        let first = step Tracking.empty (observation "A" [ "A"; "B" ] "book" "1" 0)
        let moved = step first.State (observation "B" [ "A"; "B" ] "book" "1" 5)
        Assert.Empty moved.Events
        Assert.False(moved.State.Streams.ContainsKey "A")
        Assert.Equal(first.State.Streams["A"].StreamId, moved.State.Streams["B"].StreamId)
        Assert.Contains(StreamReassigned("A", "B"), moved.Diagnostics)
        let next = step moved.State (observation "B" [ "A"; "B" ] "book" "2" 10)
        Assert.Equal(first.State.Streams["A"].StreamId, next.Events.Head.StreamId)

    [<Fact>]
    let ``handover with different content creates a diagnosed baseline then waits for a new change`` () =
        let first = step Tracking.empty (observation "A" [ "A"; "B" ] "book" "1" 0)
        let moved = step first.State (observation "B" [ "A"; "B" ] "book" "2" 5)
        Assert.Empty moved.Events
        Assert.Equal<Map<ContentKey, PlaybackEvent>>(first.State.Progress, moved.State.Progress)
        Assert.Contains(AmbiguousStreamAssignment("B", [ "A" ]), moved.Diagnostics)
        Assert.Equal(AmbiguousBaseline, moved.State.Streams["B"].Continuity)
        let unchanged = step moved.State (observation "B" [ "A"; "B" ] "book" "2" 10)
        Assert.Empty unchanged.Events
        let next = step unchanged.State (observation "B" [ "A"; "B" ] "book" "3" 15)
        Assert.Single next.Events |> ignore
        Assert.Equal(Established, next.State.Streams["B"].Continuity)

    [<Fact>]
    let ``merging two old streams is ambiguous even if one coordinator and track stay the same`` () =
        let first = Tracking.applyBatch Tracking.empty [ single "1" 0; observation "B" [ "B" ] "book" "2" 1 ]
        let merged = step first.State (observation "A" [ "A"; "B" ] "book" "1" 5)
        Assert.Empty merged.Events
        Assert.Equal(1, merged.State.Streams.Count)
        Assert.Contains(AmbiguousStreamAssignment("A", [ "A"; "B" ]), merged.Diagnostics)
        Assert.Equal<Map<ContentKey, PlaybackEvent>>(first.State.Progress, merged.State.Progress)

    [<Fact>]
    let ``splitting one old stream cannot assign its continuity to two new streams`` () =
        let first = step Tracking.empty (observation "A" [ "A"; "B" ] "book" "1" 0)
        let split = Tracking.applyBatch first.State [ single "1" 5; observation "B" [ "B" ] "book" "1" 5 ]
        Assert.Empty split.Events
        Assert.Equal(2, split.State.Streams.Count)
        Assert.Equal(2, split.Diagnostics.Length)
        let repeat = Tracking.applyBatch split.State [ single "1" 10; observation "B" [ "B" ] "book" "1" 10 ]
        Assert.Empty repeat.Events
        Assert.Empty repeat.Diagnostics

    [<Fact>]
    let ``new independent room counts as an initial observation`` () =
        let first = step Tracking.empty (single "1" 0)
        let newRoom = step first.State (observation "B" [ "B" ] "book" "1" 5)
        Assert.Equal(InitialObservation, (Assert.Single newRoom.Events).Reason)

    [<Fact>]
    let ``missing cycles and completely missed chapters do not manufacture history`` () =
        let first = step Tracking.empty (single "1" 0)
        let absent = Tracking.applyBatch first.State []
        Assert.Equal(first.State, absent.State)
        let later = step absent.State (single "3" 60)
        Assert.Single later.Events |> ignore
        Assert.Equal(identity "book" "3", later.Events.Head.Identity)

    [<Fact>]
    let ``duplicate coordinator input is diagnosed instead of creating contradictory events`` () =
        let result = Tracking.applyBatch Tracking.empty [ single "1" 0; single "2" 0 ]
        Assert.Empty result.Events
        Assert.Empty result.State.Streams
        Assert.Contains(DuplicateCoordinator "A", result.Diagnostics)

    [<Fact>]
    let ``stale observations and conflicting same-time retries never rewind stream state`` () =
        let first = step Tracking.empty (single "3" 20)
        for row in [ single "1" 10; single "2" 20 ] do
            let stale = step first.State row
            Assert.Equal(first.State, stale.State)
            Assert.Empty stale.Events
            Assert.Contains(StaleObservation "A", stale.Diagnostics)

    [<Fact>]
    let ``identity quality and provenance survive into events`` () =
        let weak = ContentIdentity.create "explicit-metadata-index" "unique-book" "unique-track" UniqueMetadataFallback "manually-reviewed-unique-index"
                   |> Result.toOption |> Option.get
        let result = step Tracking.empty { single "1" 0 with Identity = Some weak }
        let stored = (Assert.Single result.Events).Identity
        Assert.Equal(UniqueMetadataFallback, ContentIdentity.quality stored)
        Assert.Equal("manually-reviewed-unique-index", ContentIdentity.evidence stored)

    [<Fact>]
    let ``event timestamps are UTC without reading the system clock`` () =
        let row = { single "1" 0 with ObservedAtUtc = DateTimeOffset.Parse "2026-11-03T21:00:00+01:00" }
        let result = step Tracking.empty row
        Assert.Equal(TimeSpan.Zero, result.Events.Head.ObservedAtUtc.Offset)
        Assert.Equal(TimeSpan.Zero, result.State.Streams["A"].LastSeenUtc.Offset)

    [<Fact>]
    let ``contradictory groups sharing a player cannot create initial progress`` () =
        let batch = [ observation "A" [ "A"; "X" ] "book" "1" 0
                      observation "B" [ "B"; "X" ] "book" "2" 0
                      observation "C" [ "C" ] "other" "3" 0 ]
        let result = Tracking.applyBatch Tracking.empty batch
        Assert.Equal("C", (Assert.Single result.Events).CoordinatorId)
        Assert.Equal(2, result.Diagnostics.Length)

    [<Fact>]
    let ``stale reassignment rejects the entire connected component but preserves independent streams`` () =
        let initial =
            [ observation "A" [ "A"; "W" ] "book" "1" 100
              observation "B" [ "B"; "X" ] "book" "2" 0
              observation "C" [ "C"; "Y" ] "book" "3" 0 ]
            |> Tracking.applyBatch Tracking.empty
        let batch =
            [ observation "A" [ "A"; "B" ] "book" "4" 50
              observation "X" [ "X"; "C" ] "book" "5" 50
              observation "Y" [ "Y" ] "book" "6" 50
              observation "D" [ "D" ] "other" "1" 50 ]
        let result = Tracking.applyBatch initial.State batch
        Assert.Equal("D", (Assert.Single result.Events).CoordinatorId)
        for id in [ "A"; "B"; "C" ] do Assert.Equal(initial.State.Streams[id], result.State.Streams[id])
        Assert.Equal(3, result.Diagnostics.Length)

    [<Fact>]
    let ``weak display changes do not override stable scoped identity`` () =
        let first = step Tracking.empty (single "1" 0)
        let identityWithMoreEvidence =
            ContentIdentity.create "test-catalog" "book" "1" VerifiedExternalId "verified-rule-v2"
            |> Result.toOption |> Option.get
        let repeated = step first.State { single "1" 5 with Identity = Some identityWithMoreEvidence }
        Assert.Empty repeated.Events
        Assert.Equal(identityWithMoreEvidence, repeated.State.Streams["A"].LastIdentity)

    [<Fact>]
    let ``adding an untracked member to a stable group does not create a track change`` () =
        let first = step Tracking.empty (single "1" 0)
        let grouped = step first.State (observation "A" [ "A"; "B" ] "book" "1" 5)
        Assert.Empty grouped.Events
        Assert.Empty grouped.Diagnostics
        Assert.Equal<Set<string>>(Set.ofList [ "A"; "B" ], grouped.State.Streams["A"].MemberIds)

    [<Fact>]
    let ``former coordinator starting independently receives a distinct stream identity`` () =
        let first = step Tracking.empty (observation "A" [ "A"; "B" ] "book" "1" 0)
        let transferred = step first.State (observation "B" [ "B" ] "book" "1" 5)
        let independent = Tracking.applyBatch transferred.State [ single "2" 10; observation "B" [ "B" ] "book" "1" 10 ]
        Assert.NotEqual<string>(independent.State.Streams["A"].StreamId, independent.State.Streams["B"].StreamId)
        Assert.Equal(first.State.Streams["A"].StreamId, independent.State.Streams["B"].StreamId)
        Assert.Equal(InitialObservation, (Assert.Single independent.Events).Reason)
