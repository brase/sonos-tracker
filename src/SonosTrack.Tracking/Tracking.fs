namespace SonosTrack.Tracking

open System.Globalization
open SonosTrack

/// Pure state transitions. No clock, random IDs, database, network or playback controls.
module Tracking =
    let empty = { Streams = Map.empty; Progress = Map.empty; NextSequence = 1L; NextStreamSequence = 1L }

    let private overlaps (left: Set<string>) right = not (Set.intersect left right |> Set.isEmpty)

    /// Process one complete polling cycle. Never call separately for individual groups in that cycle:
    /// reassignment ambiguity and simultaneous changes require the complete set of observations.
    let applyBatch (state: TrackingState) (observations: PlaybackObservation list) =
        let diagnostics = ResizeArray<TrackingDiagnostic>()
        let eligible =
            observations
            |> List.groupBy _.CoordinatorId
            |> List.sortBy fst
            |> List.choose (fun (coordinator, rows) ->
                match rows with
                | [ row ] ->
                    match row.Quality, row.State, row.Identity with
                    | Ready, Some Playing, Some _ when Set.contains coordinator row.MemberIds -> Some row
                    | Skipped issues, _, _ -> diagnostics.Add(ObservationSkipped(coordinator, issues)); None
                    | _ -> diagnostics.Add(ObservationSkipped(coordinator, [ ConflictingGroupData ])); None
                | _ -> diagnostics.Add(DuplicateCoordinator coordinator); None)
        // Current groups sharing a physical player contradict one another, even on the first cycle.
        let conflicted =
            eligible |> List.collect (fun row -> row.MemberIds |> Set.toList |> List.map (fun id -> id, row.CoordinatorId))
            |> List.groupBy fst
            |> List.filter (fun (_, owners) -> owners.Length > 1)
            |> List.collect (snd >> List.map snd) |> Set.ofList
        let eligible =
            eligible |> List.filter (fun row ->
                if Set.contains row.CoordinatorId conflicted then
                    diagnostics.Add(ObservationSkipped(row.CoordinatorId, [ ConflictingGroupData ])); false
                else true)
        let candidates (row: PlaybackObservation) =
            state.Streams |> Map.toList |> List.choose (fun (id, stream) ->
                if id = row.CoordinatorId || overlaps stream.MemberIds row.MemberIds then Some stream else None)
        let planned = eligible |> List.map (fun row -> row, candidates row)
        let claims =
            planned |> List.collect (snd >> List.map _.CoordinatorId)
            |> List.countBy id |> Map.ofList
        // Reject a whole connected reassignment if any predecessor is newer than its observation.
        // Such a row must not remove a predecessor needed by another row in this batch.
        let initiallyStale =
            planned |> List.collect (fun (row, previous) ->
                if previous |> List.exists (fun old -> row.ObservedAtUtc < old.LastSeenUtc
                                                       || (row.ObservedAtUtc = old.LastSeenUtc &&
                                                           (row.CoordinatorId <> old.CoordinatorId ||
                                                            not (ContentIdentity.sameTrack row.Identity.Value old.LastIdentity)))) then
                    previous |> List.map _.CoordinatorId
                else []) |> Set.ofList
        let rec connectedStale blocked =
            let expanded =
                planned |> List.filter (fun (_, previous) -> previous |> List.exists (fun old -> Set.contains old.CoordinatorId blocked))
                |> List.collect (snd >> List.map _.CoordinatorId) |> Set.ofList |> Set.union blocked
            if expanded = blocked then blocked else connectedStale expanded
        let stalePredecessors = connectedStale initiallyStale
        let planned =
            planned |> List.filter (fun (row, previous) ->
                let stale = previous |> List.exists (fun old -> Set.contains old.CoordinatorId stalePredecessors)
                if stale then diagnostics.Add(StaleObservation row.CoordinatorId)
                not stale)
        let mutable streams = state.Streams
        for _, previous in planned do
            for old in previous do streams <- Map.remove old.CoordinatorId streams
        let mutable progress = state.Progress
        let mutable nextSequence = state.NextSequence
        let mutable nextStreamSequence = state.NextStreamSequence
        let events = ResizeArray<PlaybackEvent>()
        for row, previous in planned |> List.sortBy (fun (row, _) -> row.ObservedAtUtc, row.CoordinatorId) do
            let identity = row.Identity.Value
            let unique =
                match previous with
                | [ old ] when claims[old.CoordinatorId] = 1 -> Some old
                | _ -> None
            let ambiguous =
                match previous, unique with
                | [], _ -> false
                | _, Some old -> old.CoordinatorId <> row.CoordinatorId && not (ContentIdentity.sameTrack old.LastIdentity identity)
                | _ -> true
            let streamId =
                match unique |> Option.filter (fun _ -> not ambiguous) with
                | Some old -> old.StreamId
                | None ->
                    let id = "stream-" + nextStreamSequence.ToString(CultureInfo.InvariantCulture)
                    nextStreamSequence <- nextStreamSequence + 1L
                    id
            let continuity =
                if ambiguous then AmbiguousBaseline
                else unique |> Option.map _.Continuity |> Option.defaultValue Established
            streams <- Map.add row.CoordinatorId
                { StreamId = streamId; CoordinatorId = row.CoordinatorId; MemberIds = row.MemberIds
                  LastIdentity = identity; LastSeenUtc = row.ObservedAtUtc.ToUniversalTime(); Continuity = continuity } streams
            let reason =
                if ambiguous then
                    diagnostics.Add(AmbiguousStreamAssignment(row.CoordinatorId, previous |> List.map _.CoordinatorId))
                    None
                else
                    match unique with
                    | None -> Some InitialObservation
                    | Some old ->
                        if old.CoordinatorId <> row.CoordinatorId then diagnostics.Add(StreamReassigned(old.CoordinatorId, row.CoordinatorId))
                        if ContentIdentity.sameTrack old.LastIdentity identity then None else Some TrackChanged
            match reason with
            | None -> ()
            | Some reason ->
                let event =
                    { Sequence = nextSequence; StreamId = streamId; CoordinatorId = row.CoordinatorId
                      Identity = identity; ObservedAtUtc = row.ObservedAtUtc.ToUniversalTime()
                      Rooms = row.Rooms; Metadata = row.Metadata; Reason = reason }
                nextSequence <- nextSequence + 1L
                events.Add event
                streams <- Map.add row.CoordinatorId { streams[row.CoordinatorId] with Continuity = Established } streams
                let key = ContentIdentity.album identity
                let order (value: PlaybackEvent) = value.ObservedAtUtc, value.CoordinatorId
                if Map.tryFind key progress |> Option.forall (fun old -> order event > order old) then
                    progress <- Map.add key event progress
        { State = { Streams = streams; Progress = progress; NextSequence = nextSequence; NextStreamSequence = nextStreamSequence }
          Events = List.ofSeq events; Diagnostics = List.ofSeq diagnostics }
