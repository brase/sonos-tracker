namespace SonosTrack.Tests

open System
open System.Threading
open System.Threading.Tasks
open SonosTrack
open SonosTrack.Tracking
open Xunit

module ObservationTests =
    let identity album track =
        ContentIdentity.create "test-catalog" album track ExplicitAssignment "synthetic-test-mapping"
        |> Result.defaultWith (fun error -> failwithf "%A" error)

    let track =
        { Metadata.emptyTrack with Album = Some "Book"; Title = Some "Chapter"
                                   Source = { Kind = "Streaming"; ServiceName = None }
                                   DidlItemId = Some "candidate-not-an-identity"
                                   DidlParentId = Some "container-not-an-album"
                                   TrackUri = Some "x-sonos-http:private?token=secret" }

    let row id coordinator : PlayerSnapshot =
        { Player = GroupSnapshotTests.player id; CoordinatorId = Some coordinator; Grouping = GroupingConfirmed
          ObservedAt = DateTimeOffset.Parse "2026-11-03T21:00:00+01:00"
          State = Ok Playing; Track = Ok(Some track); Warnings = [] }

    let snapshot rows : GroupSnapshot =
        { Inventory = GroupSnapshotTests.inventory []; Players = rows; Unresolved = []; Warnings = []; DeadlineExceeded = false }

    let resolve (_: TrackInfo) = Ok(identity "book" "chapter")
    let normalize rows = snapshot rows |> Observation.fromSnapshot resolve
    let only rows = normalize rows |> List.exactlyOne

    [<Fact>]
    let ``group is deduplicated and bonded components and network devices cannot create streams`` () =
        let a, b = row "A" "A", row "B" "A"
        let bonded = { row "SATELLITE" "A" with Player = { a.Player with Id = "SATELLITE"; Role = BondedComponent None } }
        let bridge = { row "BRIDGE" "BRIDGE" with Player = { a.Player with Id = "BRIDGE"; Role = NetworkOnly } }
        let invisible = { row "HIDDEN" "HIDDEN" with Player = { a.Player with Id = "HIDDEN"; Role = InvisiblePlayer } }
        let observation = only [ b; bonded; bridge; invisible; a ]
        Assert.Equal(Ready, observation.Quality)
        Assert.Equal<Set<string>>(Set.ofList [ "A"; "B" ], observation.MemberIds)
        Assert.Equal(TimeSpan.Zero, observation.ObservedAtUtc.Offset)
        let result = Tracking.applyBatch Tracking.empty [ observation ]
        Assert.Single result.Events |> ignore

    [<Fact>]
    let ``direct diagnostic with coordinator-looking data is excluded before resolver`` () =
        let direct = { row "A" "A" with Grouping = DirectDiagnostic }
        let normalized = snapshot [ direct ] |> Observation.fromSnapshot (fun _ -> failwith "must not resolve") |> List.exactlyOne
        Assert.Equal(Skipped [ DirectRead; UnconfirmedGrouping ], normalized.Quality)
        Assert.Empty (Tracking.applyBatch Tracking.empty [ normalized ]).Events

    [<Fact>]
    let ``unconfirmed grouping cannot produce progress while unrelated warnings are allowed`` () =
        let unconfirmed = only [ { row "A" "A" with Grouping = GroupingUnconfirmed } ]
        Assert.Equal(Skipped [ UnconfirmedGrouping ], unconfirmed.Quality)
        let warning = only [ { row "A" "A" with Warnings = [ "description unavailable for another member" ] } ]
        Assert.Equal(Ready, warning.Quality)

    [<Fact>]
    let ``missing coordinator and inconsistent shared data are diagnosed`` () =
        Assert.Contains(MissingCoordinator, match (only [ row "B" "A" ]).Quality with Skipped xs -> xs | _ -> [])
        let b = { row "B" "A" with Track = Ok(Some { track with Title = Some "different" }) }
        Assert.Equal(Skipped [ ConflictingGroupData ], (only [ row "A" "A"; b ]).Quality)

    [<Fact>]
    let ``unverified candidates never become identities by default`` () =
        let observation = snapshot [ row "A" "A" ] |> Observation.fromSnapshot Observation.unresolved |> List.exactlyOne
        Assert.Equal(Skipped [ UnresolvedIdentity MissingIdentity ], observation.Quality)
        Assert.True observation.Identity.IsNone

    [<Fact>]
    let ``identity failures are retained as typed diagnostics`` () =
        for issue in [ MissingIdentity; AmbiguousIdentity; ConflictingIdentity; InvalidIdentity ] do
            let observation = snapshot [ row "A" "A" ] |> Observation.fromSnapshot (fun _ -> Error issue) |> List.exactlyOne
            Assert.Equal(Skipped [ UnresolvedIdentity issue ], observation.Quality)

    [<Theory>]
    [<InlineData("Radio")>]
    [<InlineData("TV")>]
    [<InlineData("Line-in")>]
    let ``non-album sources are excluded`` kind =
        let current = { row "A" "A" with Track = Ok(Some { track with Source = { Kind = kind; ServiceName = None } }) }
        let observation = snapshot [ current ] |> Observation.fromSnapshot (fun _ -> failwith "excluded source") |> List.exactlyOne
        Assert.Equal(Skipped [ ExcludedSource ], observation.Quality)

    [<Fact>]
    let ``pause stop transitions errors and empty data cannot generate progress`` () =
        let rows = [
            for state in [ Paused; Stopped; Transitioning; NoMedia; UnknownState "unexpected" ] do
                { row "A" "A" with State = Ok state }
            { row "A" "A" with State = Error(NetworkError "sensitive") }
            { row "A" "A" with Track = Error(InvalidResponse "sensitive") }
            { row "A" "A" with Track = Ok None }
        ]
        for current in rows do
            let observation = snapshot [ current ] |> Observation.fromSnapshot (fun _ -> failwith "invalid observation") |> List.exactlyOne
            Assert.NotEqual(Ready, observation.Quality)
            Assert.Empty (Tracking.applyBatch Tracking.empty [ observation ]).Events

    [<Fact>]
    let ``queue position is diagnostic and does not become a chapter or track identity`` () =
        let current queue = { row "A" "A" with Track = Ok(Some { track with QueuePosition = Some queue }) }
        let first = Tracking.applyBatch Tracking.empty (normalize [ current 1 ])
        let second = Tracking.applyBatch first.State (normalize [ { current 20 with ObservedAt = (row "A" "A").ObservedAt.AddSeconds 5 } ])
        Assert.Empty second.Events
        Assert.True (only [ current 20 ]).Metadata.Value.AlbumTrackNumber.IsNone
        Assert.Equal(Some 20, (only [ current 20 ]).Metadata.Value.QueuePosition)

    [<Fact>]
    let ``identifiers normalize across UUID casing`` () =
        let observation = only [ row "uuid:a" "A"; row "b" "uuid:a" ]
        Assert.Equal(Ready, observation.Quality)
        Assert.Equal("A", observation.CoordinatorId)
        Assert.Equal<Set<string>>(Set.ofList [ "A"; "B" ], observation.MemberIds)

    [<Fact>]
    let ``partial cycle failure does not discard a confirmed group`` () =
        let valid = row "A" "A"
        let invalid = { row "B" "B" with Grouping = GroupingUnavailable; Track = Error(NetworkError "offline") }
        let result = { snapshot [ valid; invalid ] with DeadlineExceeded = true; Warnings = [ "cycle incomplete" ] }
                     |> Observation.fromSnapshot resolve |> Tracking.applyBatch Tracking.empty
        Assert.Equal("A", (Assert.Single result.Events).CoordinatorId)

    [<Fact>]
    let ``real snapshot boundary marks failed verification as unconfirmed`` () = task {
        let mutable calls = 0
        let topology _ _ =
            calls <- calls + 1
            Task.FromResult(if calls = 1 then Ok [ GroupSnapshotTests.group "g" "A" [ "A" ] ] else Error(NetworkError "offline"))
        let! result = Snapshot.groupsWith topology GroupSnapshotTests.load GroupSnapshotTests.playback
                          (GroupSnapshotTests.inventory [ "A" ]) CancellationToken.None
        Assert.Equal(GroupingUnconfirmed, result.Players.Head.Grouping)
        Assert.Equal(Skipped [ UnconfirmedGrouping ], (Observation.fromSnapshot resolve result).Head.Quality)
    }

    [<Fact>]
    let ``verified regrouping is usable despite informational retry warning`` () = task {
        let mutable calls = 0
        let topology _ _ =
            calls <- calls + 1
            Task.FromResult(Ok [ GroupSnapshotTests.group "g" (if calls = 1 then "A" else "B") [ "A"; "B" ] ])
        let! result = Snapshot.groupsWith topology GroupSnapshotTests.load GroupSnapshotTests.playback
                          (GroupSnapshotTests.inventory [ "A"; "B" ]) CancellationToken.None
        Assert.All(result.Players, fun row -> Assert.Equal(GroupingConfirmed, row.Grouping))
        Assert.NotEmpty result.Players.Head.Warnings
        Assert.Equal(Ready, (Observation.fromSnapshot resolve result).Head.Quality)
    }

    [<Fact>]
    let ``blank identity is refused and scopes distinguish catalogs and editions`` () =
        Assert.Equal(Error InvalidIdentity, ContentIdentity.create "test" " " "track" ExplicitAssignment "rule")
        let a = identity "edition-1" "1"
        let b = identity "edition-2" "1"
        let other = ContentIdentity.create "other-catalog" "edition-1" "1" ExplicitAssignment "rule" |> Result.toOption |> Option.get
        Assert.False(ContentIdentity.sameTrack a b)
        Assert.False(ContentIdentity.sameTrack a other)

    [<Fact>]
    let ``confirmed unaffected group remains usable when another regrouping retry times out`` () = task {
        use cancel = new CancellationTokenSource()
        let mutable reads = 0
        let stable = GroupSnapshotTests.group "h" "C" [ "C" ]
        let topology _ _ =
            reads <- reads + 1
            Task.FromResult(Ok [ GroupSnapshotTests.group "g" (if reads = 1 then "A" else "B") [ "A"; "B" ]; stable ])
        let playback (player: SonosPlayer) (ct: CancellationToken) = task {
            if player.Id = "B" then cancel.Cancel()
            ct.ThrowIfCancellationRequested()
            return! GroupSnapshotTests.playback player ct
        }
        let! result = Snapshot.groupsWith topology GroupSnapshotTests.load playback
                          (GroupSnapshotTests.inventory [ "A"; "B"; "C" ]) cancel.Token
        let observations = Observation.fromSnapshot resolve result
        Assert.Equal(GroupingConfirmed, (GroupSnapshotTests.find "C" result).Grouping)
        let events = (Tracking.applyBatch Tracking.empty observations).Events
        Assert.Equal("C", (Assert.Single events).CoordinatorId)
    }

    [<Fact>]
    let ``changing track artists or missing display album does not split a verified identity`` () =
        let first = Tracking.applyBatch Tracking.empty (normalize [ row "A" "A" ])
        let changed =
            { row "A" "A" with
                ObservedAt = (row "A" "A").ObservedAt.AddSeconds 5
                Track = Ok(Some { track with Album = None; Artists = [ "other-narrator" ] }) }
        let second = Tracking.applyBatch first.State (normalize [ changed ])
        Assert.Empty second.Events
        Assert.Equal(1, second.State.Progress.Count)
