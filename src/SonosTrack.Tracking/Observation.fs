namespace SonosTrack.Tracking

open SonosTrack

module Observation =
    /// Only a real resolver backed by M1 evidence or explicit assignments may supply identities.
    /// The default deliberately skips every unverified candidate.
    let unresolved (_: TrackInfo) = Error MissingIdentity

    let private metadata (track: TrackInfo) : TrackMetadata =
        { Album = track.Album; Title = track.Title; Artists = track.Artists
          AlbumTrackNumber = track.AlbumTrackNumber; QueuePosition = track.QueuePosition
          Source = track.Source }

    let private normalizeId value = Identity.normalize value

    /// One observation per coordinator. Bound components and network-only devices cannot create streams.
    let fromSnapshot (resolve: TrackInfo -> Result<ContentIdentity, IdentityIssue>) (snapshot: GroupSnapshot) =
        snapshot.Players
        |> List.filter (fun row -> row.Player.Role = RegularPlayer)
        |> List.groupBy (fun row -> row.CoordinatorId |> Option.defaultValue row.Player.Id |> normalizeId)
        |> List.sortBy fst
        |> List.map (fun (coordinator, members) ->
            let representative =
                members |> List.tryFind (fun row -> normalizeId row.Player.Id = coordinator)
                |> Option.defaultWith (fun () -> members |> List.sortBy (fun row -> normalizeId row.Player.Id) |> List.head)
            let issues = [
                if members |> List.exists (fun row -> row.Grouping = DirectDiagnostic) then DirectRead
                if members |> List.exists (fun row -> row.Grouping <> GroupingConfirmed) then UnconfirmedGrouping
                if representative.CoordinatorId.IsNone || normalizeId representative.Player.Id <> coordinator then MissingCoordinator
                if members |> List.exists (fun row -> row.State <> representative.State || row.Track <> representative.Track
                                                     || row.ObservedAt <> representative.ObservedAt) then ConflictingGroupData
                if members |> List.map (fun row -> normalizeId row.Player.Id) |> List.distinct |> List.length <> members.Length then
                    ConflictingGroupData
                match representative.State with
                | Error _ -> StateUnavailable
                | Ok Playing -> ()
                | _ -> NotPlaying
                match representative.Track with
                | Error _ -> TrackUnavailable
                | Ok None -> MissingTrack
                | Ok(Some track) when List.contains track.Source.Kind [ "Radio"; "TV"; "Line-in" ] -> ExcludedSource
                | _ -> ()
            ]
            let track = representative.Track |> Result.toOption |> Option.flatten
            // Do not invoke a resolver for invalid topology, pauses or excluded inputs.
            let identity, issues =
                match issues, track with
                | [], Some track ->
                    match resolve track with
                    | Ok identity -> Some identity, []
                    | Error issue -> None, [ UnresolvedIdentity issue ]
                | _ -> None, issues
            { CoordinatorId = coordinator
              MemberIds = members |> List.map (fun row -> normalizeId row.Player.Id) |> Set.ofList
              Rooms = members |> List.map _.Player.RoomName |> List.distinct |> List.sort
              ObservedAtUtc = representative.ObservedAt.ToUniversalTime()
              State = representative.State |> Result.toOption
              Identity = identity; Metadata = track |> Option.map metadata
              Quality = if issues.IsEmpty then Ready else Skipped(List.distinct issues) })
