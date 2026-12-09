namespace SonosTrack

open System
open System.Collections.Generic
open System.Threading
open System.Threading.Tasks

module Snapshot =
    let inventoryWith
        (discover: _ -> _ -> CancellationToken -> Task<DiscoveryResult>)
        (load: DiscoveredDevice -> CancellationToken -> Task<Result<SonosPlayer, ReadError>>)
        addresses window (ct: CancellationToken) = task {
        let observedAt = DateTimeOffset.Now
        let! discovery = discover addresses window ct
        use concurrency = new SemaphoreSlim(4)
        let read device = task {
            try
                do! concurrency.WaitAsync ct
                try
                    let! player = load device ct
                    return { Discovered = device; Player = player }
                finally
                    concurrency.Release() |> ignore
            with :? OperationCanceledException ->
                return { Discovered = device; Player = Error(ReadError.Timeout "Gesamtlaufzeit") }
        }
        let! results = discovery.Devices |> List.map read |> Task.WhenAll
        let ids = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        let devices =
            results
            |> Array.filter (fun result ->
                match result.Player with
                | Ok player -> ids.Add player.Id
                | Error _ -> true)
            |> Array.toList
        return { ObservedAt = observedAt; Devices = devices; Warnings = discovery.Warnings
                 DeadlineExceeded = ct.IsCancellationRequested }
    }

    let private failed player coordinator error =
        { Player = player; CoordinatorId = coordinator; Grouping = GroupingUnavailable; ObservedAt = DateTimeOffset.Now
          State = Error error; Track = Error error; Warnings = [] }

    /// Network boundaries are injected so routing, retries and partial failures can be tested without speakers.
    let groupsWith
        (readTopology: SonosPlayer -> CancellationToken -> Task<Result<PlaybackGroup list, ReadError>>)
        (load: DiscoveredDevice -> CancellationToken -> Task<Result<SonosPlayer, ReadError>>)
        (readPlayback: SonosPlayer -> CancellationToken -> Task<PlayerSnapshot>)
        (inventory: Inventory) (ct: CancellationToken) = task {
        let players = Dictionary<string, SonosPlayer>()
        let descriptionErrors = Dictionary<string, ReadError>()
        let topologyErrors = Dictionary<string, ReadError>()
        let unresolved = Dictionary<string, ReadError>()
        let snapshots = Dictionary<string, PlayerSnapshot>()
        let systems = ResizeArray<PlaybackGroup list>()
        for device in inventory.Devices do
            match device.Player with
            | Ok player -> players[player.Id] <- player
            | Error _ -> ()

        let ids groups = Topology.members groups |> List.map _.Id |> Set.ofList
        let topology player = task {
            try
                if ct.IsCancellationRequested then return Error(ReadError.Timeout "Gesamtlaufzeit")
                else
                    let! result = readTopology player ct
                    return result |> Result.bind (fun groups ->
                        if Set.contains player.Id (ids groups) then Ok groups
                        else Error(InvalidResponse "GetZoneGroupState: antwortendes Geraet fehlt in der Topologie."))
            with :? OperationCanceledException -> return Error(ReadError.Timeout "Gesamtlaufzeit")
        }
        // One successful response covers its own system only. Failed sources may be covered by a later peer.
        let candidates = players.Values |> Seq.sortBy (fun p -> p.AvTransport.IsNone, p.Id) |> Seq.toList
        for player in candidates do
            let assigned = systems |> Seq.exists (fun groups -> Set.contains player.Id (ids groups))
            if not assigned then
                let! result = topology player
                match result with
                | Ok groups when systems |> Seq.forall (fun old -> Set.intersect (ids old) (ids groups) |> Set.isEmpty) ->
                    systems.Add groups
                | Ok _ -> topologyErrors[player.Id] <- TopologyUnavailable "Widerspruechliche Gruppenzuordnung zwischen Topologieantworten."
                | Error error -> topologyErrors[player.Id] <- error

        let materialize groups = task {
            use concurrency = new SemaphoreSlim(4)
            let missing = Topology.members groups |> List.filter (fun m ->
                match players.TryGetValue m.Id with
                | false, _ -> true
                | true, p -> m.Location |> Option.exists ((<>) p.DescriptionUrl))
            let loadMember (memberInfo: TopologyMember) = task {
                match memberInfo.Location with
                | None -> return memberInfo, Error(InvalidResponse "Topologie: gueltige Location fehlt.")
                | Some location ->
                    try
                        do! concurrency.WaitAsync ct
                        try
                            let! result = load { Location = location; Usn = Some memberInfo.Id } ct
                            return memberInfo, result |> Result.bind (fun player ->
                                if player.Id = memberInfo.Id then Ok player
                                else Error(InvalidResponse "Device Description: UDN stimmt nicht mit der Topologie ueberein."))
                        finally
                            concurrency.Release() |> ignore
                    with :? OperationCanceledException -> return memberInfo, Error(ReadError.Timeout "Gesamtlaufzeit")
            }
            let! loaded = missing |> List.map loadMember |> Task.WhenAll
            for memberInfo, result in loaded do
                match result, memberInfo.Location with
                | Ok player, _ ->
                    players[player.Id] <- player
                    unresolved.Remove player.Id |> ignore
                    descriptionErrors.Remove player.Id |> ignore
                | Error error, Some location ->
                    // Preserve the known identity even if its description cannot be fetched; never invent service endpoints.
                    players[memberInfo.Id] <-
                        { Id = memberInfo.Id; RoomName = memberInfo.RoomName |> Option.defaultValue memberInfo.Id
                          RoomNameOrigin = if memberInfo.RoomName.IsSome then TopologyName else DeviceId
                          DescriptionUrl = location; AvTransport = None; ZoneGroupTopology = None
                          ParentPlayerId = memberInfo.ParentPlayerId; Role = memberInfo.Role }
                    descriptionErrors[memberInfo.Id] <- error
                | Error error, None -> unresolved[memberInfo.Id] <- error
            for memberInfo in Topology.members groups do
                match players.TryGetValue memberInfo.Id with
                | true, player ->
                    let room, origin =
                        match player.RoomNameOrigin, memberInfo.RoomName with
                        | RoomName, _ -> player.RoomName, RoomName
                        | _, Some name -> name, TopologyName
                        | _ -> player.RoomName, player.RoomNameOrigin
                    players[player.Id] <- { player with RoomName = room; RoomNameOrigin = origin
                                                        ParentPlayerId = memberInfo.ParentPlayerId; Role = memberInfo.Role }
                | _ -> ()
        }

        let readGroups groups = task {
            use concurrency = new SemaphoreSlim(4)
            let validCoordinator group =
                group.Members |> List.exists (fun m -> m.Id = group.CoordinatorId && m.Role = RegularPlayer)
            let coordinators =
                groups |> List.filter (fun g -> g.Members |> List.exists (fun m -> m.Role <> NetworkOnly))
                |> List.filter validCoordinator
                |> List.map _.CoordinatorId |> List.distinct
            let read id = task {
                match players.TryGetValue id with
                | false, _ -> return id, None
                | true, player ->
                    // A coordinator must belong to this system, never borrow one from another household.
                    if not (Set.contains id (ids groups)) || player.Role <> RegularPlayer then return id, None
                    else
                        try
                            do! concurrency.WaitAsync ct
                            try
                                let! result = readPlayback player ct
                                return id, Some result
                            finally
                                concurrency.Release() |> ignore
                        with :? OperationCanceledException ->
                            return id, Some(failed player (Some id) (ReadError.Timeout "Gesamtlaufzeit"))
            }
            let! results = coordinators |> List.map read |> Task.WhenAll
            let byCoordinator = results |> Map.ofArray
            for group in groups do
                for memberInfo in group.Members do
                    match players.TryGetValue memberInfo.Id with
                    | false, _ -> ()
                    | true, player ->
                        let result =
                            if memberInfo.Role = NetworkOnly then
                                { Player = player; CoordinatorId = None; Grouping = NotApplicable; ObservedAt = DateTimeOffset.Now
                                  State = Ok(UnknownState "NICHT ANWENDBAR"); Track = Ok None; Warnings = [] }
                            else
                                let playback =
                                    if validCoordinator group then Map.tryFind group.CoordinatorId byCoordinator |> Option.flatten
                                    else None
                                match playback with
                                | Some result -> { result with Player = player; CoordinatorId = Some group.CoordinatorId; Grouping = GroupingUnconfirmed }
                                | None -> failed player (Some group.CoordinatorId)
                                                    (TopologyUnavailable("Koordinator " + group.CoordinatorId + " nicht verfuegbar."))
                        snapshots[player.Id] <- result
        }

        // Materialization and playback are separate so every discovered coordinator has a resolved endpoint first.
        for groups in systems do do! materialize groups
        for groups in systems do do! readGroups groups

        let verify groups = task {
            let candidates =
                Topology.members groups
                |> List.choose (fun m ->
                    match players.TryGetValue m.Id with
                    | true, p when p.ZoneGroupTopology.IsSome && p.ParentPlayerId.IsNone && p.Role <> InvisiblePlayer -> Some p
                    | _ -> None)
                |> List.sortBy (fun p -> p.Role = NetworkOnly, p.Id)
            let mutable result = Error(TopologyUnavailable "Keine erreichbare Topologiequelle zur Nachpruefung.")
            for player in candidates do
                if Result.isError result && not ct.IsCancellationRequested then
                    let! next = topology player
                    result <- next
            return result
        }
        let markWarning groups message =
            for memberInfo in Topology.members groups do
                match snapshots.TryGetValue memberInfo.Id with
                | true, result -> snapshots[memberInfo.Id] <- { result with Warnings = result.Warnings @ [ message ] }
                | _ -> ()
        let invalidate groups message =
            for memberInfo in Topology.members groups do
                match players.TryGetValue memberInfo.Id with
                | true, player when player.Role <> NetworkOnly ->
                    snapshots[player.Id] <- failed player None (TopologyUnavailable message)
                | _ -> ()
        let confirm groups =
            for memberInfo in Topology.members groups do
                match snapshots.TryGetValue memberInfo.Id with
                | true, result when result.Grouping = GroupingUnconfirmed ->
                    snapshots[memberInfo.Id] <- { result with Grouping = GroupingConfirmed }
                | _ -> ()
        let changedGroups previous current =
            current |> List.filter (fun group ->
                previous |> List.exists (fun old -> Topology.fingerprint [ old ] = Topology.fingerprint [ group ]) |> not)
        for index in 0 .. systems.Count - 1 do
            if not ct.IsCancellationRequested then
                let previous = systems[index]
                let! checkedGroups = verify previous
                match checkedGroups with
                | Error _ -> markWarning previous "Gruppenzuordnung konnte nach der Wiedergabeabfrage nicht bestaetigt werden."
                | Ok current when Topology.fingerprint previous = Topology.fingerprint current -> confirm previous
                | Ok current ->
                    let otherIds = systems |> Seq.mapi (fun i g -> if i = index then Set.empty else ids g) |> Set.unionMany
                    if not (Set.isEmpty(Set.intersect otherIds (ids current))) then
                        invalidate previous "Widerspruechliche Gruppenzuordnung bei der Nachpruefung."
                    else
                        systems[index] <- current
                        // Old playback must not survive a detected regrouping, even if the deadline expires during retry.
                        let changed = changedGroups previous current
                        // This check has already confirmed unaffected groups after their playback reads.
                        // A later retry/deadline for another group must not downgrade that evidence.
                        confirm (current |> List.filter (fun group -> not (List.contains group changed)))
                        invalidate (changedGroups current previous) "Gruppenzuordnung geaendert; keine bestaetigte aktuelle Wiedergabe."
                        do! materialize current
                        do! readGroups changed
                        markWarning changed "Gruppenzuordnung waehrend der Erfassung geaendert; einmal erneut abgefragt."
                        if not ct.IsCancellationRequested then
                            let! finalGroups = verify current
                            match finalGroups with
                            | Ok stable when Topology.fingerprint stable = Topology.fingerprint current -> confirm current
                            | Ok unstable ->
                                if Set.isEmpty(Set.intersect otherIds (ids unstable)) then
                                    do! materialize unstable
                                    invalidate (changedGroups current unstable @ changedGroups unstable current)
                                        "Gruppenzuordnung erneut geaendert; Momentaufnahme unvollstaendig."
                                else invalidate current "Widerspruechliche Gruppenzuordnung bei der erneuten Nachpruefung."
                            | Error _ -> markWarning current "Erneute Gruppenzuordnung konnte nicht bestaetigt werden."

        for player in players.Values do
            if not (snapshots.ContainsKey player.Id) then
                let detail =
                    match topologyErrors.TryGetValue player.Id with
                    | true, Unsupported _ -> " ZoneGroupTopology nicht unterstuetzt."
                    | true, ReadError.Timeout _ -> " Zeitlimit ueberschritten."
                    | _ -> ""
                snapshots[player.Id] <- failed player None (TopologyUnavailable("Gruppenzuordnung nicht verfuegbar." + detail))
                match topologyErrors.TryGetValue player.Id with
                | true, error -> unresolved[player.Id] <- error
                | _ -> ()
            match descriptionErrors.TryGetValue player.Id with
            | true, _ ->
                let result = snapshots[player.Id]
                snapshots[player.Id] <- { result with Warnings = result.Warnings @ [ "Device Description nicht verfuegbar; Identitaet aus der Topologie." ] }
            | _ -> ()
        for KeyValue(id, error) in descriptionErrors do unresolved[id] <- error
        return { Inventory = inventory; Players = snapshots.Values |> Seq.sortBy (fun s -> s.Player.RoomName, s.Player.Id) |> Seq.toList
                 Unresolved = unresolved |> Seq.map (fun pair -> pair.Key, pair.Value) |> Seq.toList
                 Warnings = []; DeadlineExceeded = inventory.DeadlineExceeded || ct.IsCancellationRequested }
    }
