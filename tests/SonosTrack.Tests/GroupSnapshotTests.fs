namespace SonosTrack.Tests

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open SonosTrack
open Xunit

module GroupSnapshotTests =
    let player id = { AvTransportTests.player with Id = id; RoomName = id; DescriptionUrl = Uri("http://192.0.2.1/" + id) }
    let memberOf id : TopologyMember =
        { Id = id; RoomName = Some id; Location = Some (player id).DescriptionUrl; ParentPlayerId = None; Role = RegularPlayer }
    let group id coordinator members : PlaybackGroup = { Id = id; CoordinatorId = coordinator; Members = List.map memberOf members }
    let inventory ids : Inventory =
        { ObservedAt = DateTimeOffset.Now; Warnings = []; DeadlineExceeded = false
          Devices = ids |> List.map (fun id -> { Discovered = { Location = (player id).DescriptionUrl; Usn = Some id }; Player = Ok(player id) }) }
    let load (device: DiscoveredDevice) _ = Task.FromResult(Ok(player device.Usn.Value))
    let playback (player: SonosPlayer) _ = Task.FromResult {
        Player = player; CoordinatorId = None; Grouping = DirectDiagnostic; ObservedAt = DateTimeOffset.Parse "2026-10-08T12:00:00Z"
        State = Ok Playing; Track = Ok(Some { Metadata.emptyTrack with Title = Some player.Id }); Warnings = [] }
    let run groups ids = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups)) load playback (inventory ids) CancellationToken.None
    let find id (result: GroupSnapshot) = result.Players |> List.find (fun s -> s.Player.Id = id)
    let render result =
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let code = Output.groups stdout stderr false result
        code, stdout.ToString(), stderr.ToString()

    [<Fact>]
    let ``one playback per coordinator is shared by every member`` () = task {
        let calls = ResizeArray<string>()
        let groups = [ group "g" "B" [ "A"; "B" ]; group "h" "C" [ "C" ] ]
        let read (p: SonosPlayer) ct = calls.Add p.Id; playback p ct
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups)) load read (inventory [ "A"; "B"; "C" ]) CancellationToken.None
        Assert.Equal<string list>([ "B"; "C" ], calls |> Seq.sort |> Seq.toList)
        Assert.Equal(3, result.Players.Length)
        Assert.Equal((find "B" result).Track, (find "A" result).Track)
        Assert.Equal((find "B" result).ObservedAt, (find "A" result).ObservedAt)
        Assert.Equal(Some "B", (find "A" result).CoordinatorId)
        let code, text, errors = render result
        Assert.Equal(0, code)
        Assert.Contains("Wiedergabe ueber B", text)
        Assert.DoesNotContain("nicht geprueft", text)
        Assert.Equal("", errors)
    }

    [<Fact>]
    let ``missing coordinator is discovered via topology and queried through its description`` () = task {
        let loaded = ResizeArray<string>()
        let fetch device ct = loaded.Add device.Usn.Value; load device ct
        let groups = [ group "g" "B" [ "A"; "B" ] ]
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups)) fetch playback (inventory [ "A" ]) CancellationToken.None
        Assert.Equal<string list>([ "B" ], List.ofSeq loaded)
        Assert.Equal(2, result.Players.Length)
        Assert.Equal(Some "B", (find "A" result).CoordinatorId)
        Assert.Equal(0, let code, _, _ = render result in code)
    }

    [<Fact>]
    let ``topology failure falls back to a peer and separated systems remain independent`` () = task {
        let calls = ResizeArray<string>()
        let topology (p: SonosPlayer) _ =
            calls.Add p.Id
            Task.FromResult (
                match p.Id with
                | "A" -> Error(NetworkError "offline")
                | "B" -> Ok [ group "same-id" "B" [ "A"; "B" ] ]
                | _ -> Ok [ group "same-id" "C" [ "C" ] ])
        let! result = Snapshot.groupsWith topology load playback (inventory [ "A"; "B"; "C" ]) CancellationToken.None
        Assert.Equal(Some "B", (find "A" result).CoordinatorId)
        Assert.Equal(Some "C", (find "C" result).CoordinatorId)
        Assert.Contains("C", calls)
        Assert.Equal(0, let code, _, _ = render result in code)
    }

    [<Fact>]
    let ``no topology never falls back to stale direct playback`` () = task {
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Error(NetworkError "offline"))) load
                          (fun _ _ -> failwith "must not query unconfirmed member") (inventory [ "A" ]) CancellationToken.None
        let code, _, errors = render result
        Assert.Equal(4, code)
        Assert.Contains("Gruppenzuordnung nicht verfuegbar", errors)
        Assert.Equal(None, (find "A" result).CoordinatorId)
    }

    [<Fact>]
    let ``failed coordinator leaves other groups usable and member identity visible`` () = task {
        let groups = [ group "g" "B" [ "A"; "B" ]; group "h" "C" [ "C" ] ]
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups))
                          (fun _ _ -> Task.FromResult(Error(NetworkError "description offline")))
                          (fun p ct -> if p.AvTransport.IsNone then Task.FromResult {
                                          Player = p; CoordinatorId = None; Grouping = DirectDiagnostic; ObservedAt = DateTimeOffset.Now
                                          State = Error(Unsupported "AVTransport"); Track = Error(Unsupported "AVTransport"); Warnings = [] }
                                       else playback p ct)
                          (inventory [ "A"; "C" ]) CancellationToken.None
        Assert.Equal(3, result.Players.Length)
        Assert.True(Result.isError (find "A" result).State)
        Assert.Equal(Ok Playing, (find "C" result).State)
        Assert.Equal(1, let code, _, _ = render result in code)
    }

    [<Fact>]
    let ``satellites stereo and bridges are not queried as independent players`` () = task {
        let groups = TopologyTests.fixture () |> TopologyTests.parse
        let calls = ResizeArray<string>()
        let read (p: SonosPlayer) ct = calls.Add p.Id; playback p ct
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups)) load read (inventory [ "RINCON_A" ]) CancellationToken.None
        Assert.Equal<string list>([ "RINCON_A"; "RINCON_D" ], calls |> Seq.sort |> Seq.toList)
        Assert.Equal(7, result.Players.Length)
        Assert.Equal(Some "RINCON_D", (find "RINCON_E" result).Player.ParentPlayerId)
        Assert.Equal(Ok None, (find "RINCON_G" result).Track)
        let code, text, _ = render result
        Assert.Equal(0, code)
        Assert.Contains("Netzwerkgeraet ohne Wiedergabefunktion", text)
        Assert.Contains("Hauptplayer:", text)
        Assert.Contains("Gebundene Komponente", text)
    }

    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    let ``group change refreshes once and repeated change cannot leak old playback`` unstable = task {
        let before = [ group "g" "A" [ "A"; "B" ] ]
        let after = [ group "g" "B" [ "A"; "B" ] ]
        let mutable reads = 0
        let calls = ResizeArray<string>()
        let topology _ _ =
            reads <- reads + 1
            Task.FromResult(Ok(if reads = 1 || (unstable && reads = 3) then before else after))
        let read (p: SonosPlayer) ct = calls.Add p.Id; playback p ct
        let! result = Snapshot.groupsWith topology load read (inventory [ "A"; "B" ]) CancellationToken.None
        Assert.Equal(3, reads)
        Assert.Equal<string list>([ "A"; "B" ], List.ofSeq calls)
        let code, _, _ = render result
        if unstable then
            Assert.Equal(4, code)
            Assert.All(result.Players, fun s -> Assert.True(Result.isError s.Track))
        else
            Assert.Equal(1, code)
            Assert.Equal(Some "B", (find "A" result).CoordinatorId)
            Assert.Equal(Some "B", (find "A" result).Track |> Result.toOption |> Option.flatten |> Option.bind _.Title)
    }

    [<Fact>]
    let ``deadline preserves completed group and marks remaining queries`` () = task {
        use cancel = new CancellationTokenSource()
        let groups = [ group "g" "A" [ "A" ]; group "h" "B" [ "B" ] ]
        let read (p: SonosPlayer) (ct: CancellationToken) = task {
            if p.Id = "A" then return! playback p ct
            else
                cancel.Cancel()
                do! Task.Delay(Timeout.Infinite, ct)
                return! playback p ct
        }
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups)) load read (inventory [ "A"; "B" ]) cancel.Token
        Assert.True result.DeadlineExceeded
        Assert.Equal(Ok Playing, (find "A" result).State)
        Assert.True(Result.isError (find "B" result).State)
        Assert.Equal(1, let code, _, _ = render result in code)
    }

    [<Fact>]
    let ``missing location remains a diagnostic and mismatching UDN is never used`` () = task {
        let groups = [ { group "g" "B" [ "A"; "B"; "C" ] with
                            Members = [ memberOf "A"; memberOf "B"; { memberOf "C" with Location = None } ] } ]
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups))
                          (fun _ _ -> Task.FromResult(Ok(player "WRONG"))) playback (inventory [ "A" ]) CancellationToken.None
        Assert.DoesNotContain(result.Players, fun s -> s.Player.Id = "WRONG")
        Assert.Contains(result.Unresolved, fun (id, _) -> id = "C")
        Assert.Contains(result.Unresolved, fun (id, _) -> id = "B")
    }

    [<Fact>]
    let ``topology not containing responding player is rejected`` () = task {
        let! result = run [ group "g" "B" [ "B" ] ] [ "A" ]
        Assert.Single result.Players |> ignore
        Assert.True(Result.isError result.Players.Head.State)
    }

    [<Fact>]
    let ``no discoveries and failed descriptions retain their exit codes`` () = task {
        let! empty = run [] []
        Assert.Equal(3, let code, _, _ = render empty in code)
        let broken = { inventory [ "A" ] with Devices = [ { (inventory [ "A" ]).Devices.Head with Player = Error(InvalidResponse "broken") } ] }
        let! failed = Snapshot.groupsWith (fun _ _ -> failwith "no topology") load playback broken CancellationToken.None
        Assert.Equal(4, let code, _, _ = render failed in code)
    }

    [<Fact>]
    let ``coordinator concurrency is bounded to four`` () = task {
        let ids = [ 1..9 ] |> List.map (sprintf "P%d")
        let groups = ids |> List.map (fun id -> group id id [ id ])
        let gate = obj()
        let mutable active, maximum = 0, 0
        let read p ct = task {
            lock gate (fun () -> active <- active + 1; maximum <- max maximum active)
            do! Task.Delay(30, ct)
            lock gate (fun () -> active <- active - 1)
            return! playback p ct
        }
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups)) load read (inventory ids) CancellationToken.None
        Assert.Equal(9, result.Players.Length)
        Assert.InRange(maximum, 2, 4)
    }

    [<Fact>]
    let ``expired deadline avoids network and retains all discovered identities`` () = task {
        use cancel = new CancellationTokenSource()
        cancel.Cancel()
        let! result = Snapshot.groupsWith (fun _ _ -> failwith "topology after deadline")
                          (fun _ _ -> failwith "description after deadline") (fun _ _ -> failwith "playback after deadline")
                          (inventory [ "A"; "B" ]) cancel.Token
        Assert.Equal(2, result.Players.Length)
        Assert.True result.DeadlineExceeded
        Assert.All(result.Players, fun s -> Assert.True(Result.isError s.State))
    }

    [<Fact>]
    let ``failed final topology check retains observed playback with warning`` () = task {
        let mutable count = 0
        let topology _ _ =
            count <- count + 1
            Task.FromResult(if count = 1 then Ok [ group "g" "A" [ "A" ] ] else Error(NetworkError "offline"))
        let! result = Snapshot.groupsWith topology load playback (inventory [ "A" ]) CancellationToken.None
        Assert.Equal(Ok Playing, result.Players.Head.State)
        Assert.NotEmpty(result.Players.Head.Warnings)
        Assert.Equal(1, let code, _, _ = render result in code)
    }

    [<Fact>]
    let ``removed member remains visible without old playback after regrouping`` () = task {
        let mutable count = 0
        let topology _ _ =
            count <- count + 1
            Task.FromResult(Ok [ if count = 1 then group "g" "A" [ "A"; "B" ] else group "g" "A" [ "A" ] ])
        let! result = Snapshot.groupsWith topology load playback (inventory [ "A"; "B" ]) CancellationToken.None
        Assert.Equal(2, result.Players.Length)
        Assert.Equal(Ok Playing, (find "A" result).State)
        Assert.True(Result.isError (find "B" result).Track)
    }

    [<Fact>]
    let ``topology name replaces friendly fallback and recovered description removes old diagnostic`` () = task {
        let groups = [ { group "g" "A" [ "A"; "B" ] with Members = [ { memberOf "A" with RoomName = Some "Room" }; memberOf "B" ] } ]
        let initial = inventory [ "A"; "B" ]
        let initial = { initial with Devices = [ { initial.Devices[0] with Player = Ok { player "A" with RoomNameOrigin = FriendlyName } };
                                                { initial.Devices[1] with Player = Error(NetworkError "old failure") } ] }
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups)) load playback initial CancellationToken.None
        Assert.Equal("Room", (find "A" result).Player.RoomName)
        Assert.Equal(TopologyName, (find "A" result).Player.RoomNameOrigin)
        let code, _, errors = render result
        Assert.Equal(0, code)
        Assert.DoesNotContain("old failure", errors)
    }

    [<Fact>]
    let ``coordinator from another group is never borrowed`` () = task {
        let! result = run [ group "g" "B" [ "A" ]; group "h" "B" [ "B" ] ] [ "A"; "B" ]
        Assert.True(Result.isError (find "A" result).Track)
        Assert.Equal(Ok Playing, (find "B" result).State)
    }

    [<Fact>]
    let ``regrouping only rereads changed groups and deadline preserves unaffected playback`` () = task {
        use cancel = new CancellationTokenSource()
        let mutable reads = 0
        let calls = ResizeArray<string>()
        let stable = group "h" "C" [ "C" ]
        let topology _ _ =
            reads <- reads + 1
            Task.FromResult(Ok [ group "g" (if reads = 1 then "A" else "B") [ "A"; "B" ]; stable ])
        let read (p: SonosPlayer) (ct: CancellationToken) = task {
            calls.Add p.Id
            if p.Id = "B" then cancel.Cancel()
            ct.ThrowIfCancellationRequested()
            return! playback p ct
        }
        let! result = Snapshot.groupsWith topology load read (inventory [ "A"; "B"; "C" ]) cancel.Token
        Assert.Equal(Ok Playing, (find "C" result).State)
        Assert.Empty (find "C" result).Warnings
        Assert.Equal(1, calls |> Seq.filter ((=) "C") |> Seq.length)
        Assert.True(Result.isError (find "A" result).Track)
        Assert.True result.DeadlineExceeded
    }

    [<Fact>]
    let ``LAN topology routes grouped player to coordinator exactly once`` () = task {
        let groups = TopologyTests.lanFixture () |> TopologyTests.parse
        let calls = ResizeArray<string>()
        let read (p: SonosPlayer) ct = calls.Add p.Id; playback p ct
        let! result = Snapshot.groupsWith (fun _ _ -> Task.FromResult(Ok groups)) load read
                          (inventory [ "RINCON_ANON04" ]) CancellationToken.None
        Assert.Equal<string list>([ "RINCON_ANON01"; "RINCON_ANON02"; "RINCON_ANON03" ], calls |> Seq.sort |> Seq.toList)
        Assert.Equal(4, result.Players.Length)
        Assert.Equal((find "RINCON_ANON01" result).Track, (find "RINCON_ANON04" result).Track)
        Assert.Equal(0, let code, _, _ = render result in code)
    }
