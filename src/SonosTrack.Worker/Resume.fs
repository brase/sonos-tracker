namespace SonosTrack.Worker

open System
open System.Globalization
open System.Net.Http
open System.Security.Cryptography
open System.Text
open System.Threading
open System.Threading.Tasks
open SonosTrack
open SonosTrack.Capture
open SonosTrack.Identity
open SonosTrack.Storage
open SonosTrack.Tracking

type ResumeTarget = { AlbumId: int64; TrackId: int64 }

type ResumeSnapshot = {
    Queue: LocalQueue
    Services: Set<string>
    State: PlaybackState
    Track: TrackInfo
    Timestamp: int64
}

type ResumeSources = {
    Read: CancellationToken -> Task<Result<ResumeSnapshot, string>>
    Seek: int -> CancellationToken -> Task<Result<unit, ReadError>>
    Play: CancellationToken -> Task<Result<unit, ReadError>>
}

type ResumeReport = {
    Status: string
    Message: string
    CoordinatorId: string
    AlbumId: int64
    TrackId: Nullable<int64>
    QueuePosition: Nullable<int>
    SeekAttempts: int
    PlayAttempts: int
}

module Resume =
    let private soapCode (code: string) =
        match Int32.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, number -> number.ToString(CultureInfo.InvariantCulture)
        | _ -> "unknown"

    let private traceFailure trace operation = function
        | Ok _ -> ()
        | Error error ->
            let reason =
                match error with
                | ReadError.Timeout action -> $"Timed out waiting for {action}."
                | NetworkError message | InvalidResponse message | Unsupported message | TopologyUnavailable message -> message
                | SoapFault(code, _) ->
                    match Int32.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture) with
                    | true, number -> $"UPnP error {number}."
                    | _ -> "UPnP error without a numeric code."
            trace $"{operation}: {reason}"

    let parseId (value: string) =
        match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, id when id > 0L && id.ToString(CultureInfo.InvariantCulture) = value -> Some id
        | _ -> None

    let private report albumId =
        { Status = "rejected"; Message = ""; CoordinatorId = null; AlbumId = albumId
          TrackId = Nullable(); QueuePosition = Nullable(); SeekAttempts = 0; PlayAttempts = 0 }

    let private candidate services uri =
        Deezer.candidate services
            { Metadata.emptyTrack with TrackUri = Some uri; Source = SourceResolver.resolve (Some uri) }

    let private targetPosition (target: ResumeTarget) snapshot =
        let matches =
            snapshot.Queue.Entries |> List.choose (fun entry ->
                let ids = entry.Resources |> List.choose (candidate snapshot.Services) |> Set.ofList
                if ids.Contains target.TrackId then Some(entry.Position, ids.Count) else None)
        match matches with
        | [position, 1] -> Ok position
        | [] -> Error "The saved Deezer track for this album edition is missing from the active queue."
        | _ -> Error "The saved Deezer track could not be matched to a unique queue entry."

    let private selected snapshot =
        match snapshot.Track.QueuePosition, snapshot.Track.TrackUri with
        | Some position, Some uri ->
            let currentId = Deezer.candidate snapshot.Services snapshot.Track
            snapshot.Queue.Entries
            |> List.tryFind (fun entry ->
                entry.Position = position &&
                (entry.Resources |> List.exists (fun resource ->
                    match currentId with
                    | Some id -> candidate snapshot.Services resource = Some id
                    | None -> resource = uri)))
            |> Option.map _.Position
        | _ -> None

    let private sameSelection (clock: TimeProvider) before after =
        let trackKey (track: TrackInfo) = track.QueuePosition, track.TrackUri, track.DidlItemId
        before.State = after.State && trackKey before.Track = trackKey after.Track &&
        match before.Track.Position, after.Track.Position with
        | Some oldPosition, Some newPosition when before.State = Playing ->
            let elapsed = clock.GetElapsedTime(before.Timestamp, after.Timestamp)
            newPosition >= oldPosition && newPosition - oldPosition <= elapsed + TimeSpan.FromSeconds 2.
        | Some oldPosition, Some newPosition -> oldPosition = newPosition
        | _ -> false

    let private startPlayback (sources: ResumeSources) sent ct = task {
        let! started = sources.Play ct
        let sent = { sent with PlayAttempts = 1 }
        match started with
        | Ok () -> return { sent with Status = "resumed"; Message = "Selected the saved chapter. Sonos acknowledged Play." }
        | Error(SoapFault(code, _)) ->
            return { sent with Status = "selected"; Message = $"Selected the chapter. Sonos rejected Play (UPnP {soapCode code})." }
        | Error _ ->
            return { sent with Status = "uncertain"; Message = "Selected the chapter. The result of Play is uncertain." }
    }

    let private completeSeek sources previous position sent (ct: CancellationToken) confirmed =
        match confirmed with
        | Ok current when current.Queue = previous.Queue && current.Services = previous.Services
                          && selected current = Some position ->
            if current.State = Playing then
                Task.FromResult { sent with Status = "resumed"; Message = "Selected the saved chapter and confirmed playback." }
            elif (current.State = Paused || current.State = Stopped) && previous.State <> Playing && not ct.IsCancellationRequested then
                startPlayback sources sent ct
            else
                Task.FromResult { sent with Status = "selected"; Message = "Selected the saved chapter. Playback is inactive." }
        | _ ->
            Task.FromResult { sent with Status = "uncertain"; Message = "Sonos accepted the skip. The target selection could not be confirmed." }

    let private confirmSeek trace (sources: ResumeSources) previous position (ct: CancellationToken) =
        let rec confirm remaining = task {
            try
                // Acknowledgement can arrive before AVTransport exposes the new chapter.
                do! Task.Delay(TimeSpan.FromMilliseconds 350., ct)
                let! result = sources.Read ct
                match result with
                | Ok current when current.State = Transitioning && remaining > 0
                                  && current.Queue = previous.Queue && current.Services = previous.Services
                                  && (selected current |> Option.forall (fun index -> index = position || selected previous = Some index)) ->
                    trace "Sonos is still changing tracks. Checking again."
                    return! confirm (remaining - 1)
                | Ok { State = Transitioning } -> return Error "Sonos is still changing tracks."
                | _ -> return result
            with :? OperationCanceledException ->
                return Error "The follow-up check timed out or was canceled."
        }
        confirm 3

    let private executeGuarded trace (clock: TimeProvider) checkOnly coordinatorId (target: ResumeTarget) (sources: ResumeSources) guard ct = task {
        let outcome = { report target.AlbumId with CoordinatorId = coordinatorId; TrackId = Nullable target.TrackId }
        trace "Reading the active queue and playback state."
        let! initial = sources.Read ct
        match initial |> Result.bind (fun snapshot -> targetPosition target snapshot |> Result.map (fun position -> snapshot, position)) with
        | Error message -> return { outcome with Message = message }
        | Ok (before, _) when not (guard before) ->
            return { outcome with Message = "The detected album start is no longer current." }
        | Ok (before, position) ->
            trace $"Saved track ID {target.TrackId} matches queue position {position}."
            let outcome = { outcome with QueuePosition = Nullable position }
            if before.State = Transitioning || (selected before |> Option.isNone) then
                return { outcome with Message = "The current Sonos track could not be matched to its queue position." }
            else
                trace "Rechecking the queue, playback, and group membership."
                let! verified = sources.Read ct
                match verified with
                | Error message -> return { outcome with Message = message }
                | Ok after when not (guard after) ->
                    return { outcome with Message = "The detected album start is no longer current." }
                | Ok after when after.Queue <> before.Queue || after.Services <> before.Services ->
                    return { outcome with Message = "The queue or Deezer service changed during verification." }
                | Ok after when not (sameSelection clock before after) ->
                    return { outcome with Message = "Playback changed during verification." }
                | Ok _ when ct.IsCancellationRequested ->
                    return { outcome with Message = "The request timed out or was canceled before the skip." }
                | Ok _ when checkOnly ->
                    return { outcome with Status = "ready"; Message = "Verified the Deezer track and its position in the active queue." }
                | Ok after when selected after = Some position ->
                    return { outcome with Status = "already_selected"; Message = "The saved chapter is already selected." }
                | Ok after ->
                    trace $"Sending Seek TRACK_NR {position}."
                    let! jumped = sources.Seek position ct
                    traceFailure trace "Seek" jumped
                    let sent = { outcome with SeekAttempts = 1 }
                    match jumped with
                    | Error(SoapFault(code, _)) ->
                        return { sent with Message = $"Sonos rejected the chapter skip (UPnP {soapCode code})." }
                    | Error _ ->
                        return { sent with Status = "uncertain"; Message = "The result of the chapter skip is uncertain. The request has ended." }
                    | Ok () ->
                        trace "Sonos acknowledged Seek. Checking which track is selected."
                        let! confirmed = confirmSeek trace sources after position ct
                        match confirmed with
                        | Error message -> trace $"Follow-up check: {message}"
                        | Ok _ -> ()
                        return! completeSeek sources after position sent ct confirmed
    }

    let execute trace clock checkOnly coordinatorId target sources ct =
        executeGuarded trace clock checkOnly coordinatorId target sources (fun _ -> true) ct

    let private groupFor playerId (groups: PlaybackGroup list) =
        groups |> List.tryFind (fun group -> group.Members |> List.exists (fun memberInfo ->
            memberInfo.Id = playerId && memberInfo.Role = RegularPlayer))

    let private sameGroup expected actual =
        Topology.fingerprint [expected] = Topology.fingerprint [actual]

    let private activeQueue playerId (uri: string) =
        uri.Equals("x-rincon-queue:" + playerId + "#0", StringComparison.OrdinalIgnoreCase)

    let private makeClient () =
        new HttpClient(new HttpClientHandler(UseProxy = false, AllowAutoRedirect = false), Timeout = Timeout.InfiniteTimeSpan)

    let private snapshot queue services timestamp (playback: PlayerSnapshot) =
        let result state track =
            Ok { Queue = queue; Services = services; State = state; Track = track; Timestamp = timestamp }
        match playback.State, playback.Track with
        | Ok ((Playing | Paused | Stopped) as state), Ok (Some track) -> result state track
        | Ok Transitioning, track ->
            let selectedTrack = track |> Result.toOption |> Option.flatten |> Option.defaultValue Metadata.emptyTrack
            result Transitioning selectedTrack
        | _ -> Error "Sonos is not reporting a stable playback selection."

    let private readSources trace client timeout (room: SonosPlayer) (coordinator: SonosPlayer) group avTransport contentDirectory =
        let read ct = task {
            let! queue = Queue.read client timeout contentDirectory ct
            traceFailure trace "Browse Q:0" queue
            let! media = AvTransport.readMediaUri client timeout avTransport ct
            traceFailure trace "GetMediaInfo" media
            queue |> Result.iter (fun value -> trace $"Queue: {value.Entries.Length} entries, update ID {value.UpdateId}.")
            media |> Result.iter (fun uri -> trace $"Local queue is the active source: {activeQueue coordinator.Id uri}.")
            match queue, media with
            | Error _, _ -> return Error "The local Sonos queue could not be read in full."
            | _, Error _ -> return Error "The active Sonos source could not be confirmed."
            | Ok _, Ok uri when not (activeQueue coordinator.Id uri) ->
                return Error "The local Sonos queue is inactive."
            | Ok queue, Ok _ ->
                let! services = MusicServices.read client timeout coordinator ct
                trace $"Deezer service IDs advertised by the coordinator: {services.Count}."
                if services.IsEmpty then return Error "The group coordinator does not advertise a verifiable Deezer service."
                else
                    let! playback = AvTransport.readPlayer client timeout coordinator ct
                    let timestamp = TimeProvider.System.GetTimestamp()
                    traceFailure trace "GetTransportInfo" playback.State
                    traceFailure trace "GetPositionInfo" playback.Track
                    let state =
                        match playback.State with
                        | Ok(UnknownState _) -> "unknown"
                        | Ok known -> string known
                        | Error _ -> "-"
                    playback.Track |> Result.iter (Option.iter (fun track ->
                        let show value = value |> Option.map string |> Option.defaultValue "-"
                        let id = Deezer.candidate services track |> show
                        trace $"Playback: state={state}, queue position={show track.QueuePosition}, Deezer track ID={id}, position={show track.Position}."))
                    let! topology = Topology.read client timeout coordinator ct
                    traceFailure trace "Group membership from the coordinator" topology
                    let! fromRoom =
                        if room.Id = coordinator.Id then Task.FromResult topology
                        else Topology.read client timeout room ct
                    if room.Id <> coordinator.Id then traceFailure trace "Group membership from the selected device" fromRoom
                    let confirms groups = groups |> Result.toOption |> Option.bind (groupFor room.Id) |> Option.exists (sameGroup group)
                    if not (confirms topology && confirms fromRoom) then
                        return Error "Group membership or the coordinator changed or could no longer be confirmed."
                    else
                        return snapshot queue services timestamp playback
        }
        // A fresh connection for each write also avoids retransmission on stale pooled connections.
        let seek position ct = task {
            use control = makeClient ()
            return! AvTransport.seekTrack control timeout avTransport position ct
        }
        let play ct = task {
            trace "Sending Play after confirming the target track."
            use control = makeClient ()
            let! result = AvTransport.play control timeout avTransport ct
            traceFailure trace "Play" result
            return result
        }
        { Read = read; Seek = seek; Play = play }

    let private prepare trace client timeout room group ct = task {
        match group.Members |> List.tryFind (fun memberInfo ->
            memberInfo.Id = group.CoordinatorId && memberInfo.Role = RegularPlayer) with
        | Some { Location = Some location } ->
            let! coordinator = DeviceDescription.load client timeout { Location = location; Usn = Some group.CoordinatorId } ct
            traceFailure trace "Coordinator device description" coordinator
            match coordinator with
            | Ok player when player.Id = group.CoordinatorId ->
                let! directory = DeviceDescription.readService client timeout "urn:schemas-upnp-org:service:ContentDirectory:1" player ct
                match player.AvTransport, directory with
                | Some transport, Some directory when transport.ControlUrl.Host = player.DescriptionUrl.Host && transport.ControlUrl.UserInfo = "" ->
                    return Ok(readSources trace client timeout room player group transport directory)
                | _ -> return Error "AVTransport or ContentDirectory is unavailable on the coordinator."
            | _ -> return Error "The Sonos group coordinator could not be confirmed."
        | _ -> return Error "The group did not report a unique, addressable coordinator."
    }

    let private withGroupLock coordinatorId run busy =
        let name = "SonosTrack.Resume." + Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(coordinatorId: string)))
        use mutex = new Mutex(false, if OperatingSystem.IsWindows() then "Global\\" + name else name)
        let entered =
            try mutex.WaitOne(0)
            with :? AbandonedMutexException -> true
        if not entered then busy
        else
            try run ()
            finally mutex.ReleaseMutex()

    let targetFromSaved albumId (saved: PlaybackEvent option) =
        saved |> Option.bind (fun event ->
            if ContentIdentity.quality event.Identity <> VerifiedExternalId then None
            else
                let scope, track = event.Identity |> ContentIdentity.track |> ContentKey.parts
                if scope <> "deezer" then None
                else parseId track |> Option.map (fun trackId -> { AlbumId = albumId; TrackId = trackId }))

    let runAutomatic trace clock timeout (room: SonosPlayer) (group: PlaybackGroup) (target: ResumeTarget) guard ct =
        let outcome = { report target.AlbumId with CoordinatorId = group.CoordinatorId; TrackId = Nullable target.TrackId }
        let work () = task {
            use client = makeClient ()
            let! sources = prepare trace client timeout room group ct
            match sources with
            | Error message -> return { outcome with Message = message }
            | Ok sources -> return! executeGuarded trace clock false group.CoordinatorId target sources guard ct
        }
        withGroupLock group.CoordinatorId (fun () -> work().GetAwaiter().GetResult())
            { outcome with Status = "busy"; Message = "A resume request is already in progress for this Sonos group." }

    let run trace (config: Configuration) address (playerId: string) albumId checkOnly ct =
        let outcome = report albumId
        let album = albumId.ToString(CultureInfo.InvariantCulture)
        let options = { CommandTimeoutSeconds = config.SqliteTimeout }
        trace $"Reading saved progress from SQLite for Deezer album ID {albumId}."
        match Database.albumProgress options config.Database "deezer" album with
        | Error failure -> { outcome with Message = $"Saved progress is unreadable ({failure})." }
        | Ok saved ->
            let trackId =
                saved |> Option.bind (fun event ->
                    if ContentIdentity.quality event.Identity <> VerifiedExternalId then None
                    else
                        let scope, track = event.Identity |> ContentIdentity.track |> ContentKey.parts
                        if scope = "deezer" then parseId track else None)
            match trackId with
            | None -> { outcome with Message = "There is no verified progress for this Deezer album ID." }
            | Some trackId ->
                saved |> Option.iter (fun event ->
                    trace $"Saved Deezer track ID {trackId}, event {event.Sequence}, observed at {event.ObservedAtUtc:O}.")
                use client = makeClient ()
                let findGroup = task {
                    trace $"Discovering Sonos device {playerId}. SSDP discovery window: {config.DiscoveryWindow.TotalSeconds}s."
                    let! inventory =
                        Snapshot.inventoryWith Discovery.discover (DeviceDescription.load client config.LanTimeout)
                            [address] config.DiscoveryWindow ct
                    let loaded = inventory.Devices |> List.sumBy (fun device -> if Result.isOk device.Player then 1 else 0)
                    trace $"SSDP: {inventory.Devices.Length} device responses, {loaded} device descriptions verified."
                    match inventory.Devices |> List.tryPick (fun device ->
                        device.Player |> Result.toOption |> Option.filter (fun player -> player.Id = playerId)) with
                    | None -> return Error "The specified Sonos device was not found on the LAN."
                    | Some room ->
                        let! topology = Topology.read client config.LanTimeout room ct
                        traceFailure trace "Group membership from the selected device" topology
                        match topology |> Result.toOption |> Option.bind (groupFor room.Id) with
                        | Some group -> return Ok(room, group)
                        | None -> return Error "Group membership for the specified Sonos device could not be confirmed."
                }
                let outcome = { outcome with TrackId = Nullable trackId }
                match findGroup.GetAwaiter().GetResult() with
                | Error message -> { outcome with Message = message }
                | Ok (room, group) ->
                    trace $"Selected group coordinator: {group.CoordinatorId}."
                    let outcome = { outcome with CoordinatorId = group.CoordinatorId }
                    let work () = task {
                        let! sources = prepare trace client config.LanTimeout room group ct
                        match sources with
                        | Error message -> return { outcome with Message = message }
                        | Ok sources -> return! execute trace TimeProvider.System checkOnly group.CoordinatorId { AlbumId = albumId; TrackId = trackId } sources ct
                    }
                    if checkOnly then work().GetAwaiter().GetResult()
                    else
                        withGroupLock group.CoordinatorId (fun () -> work().GetAwaiter().GetResult())
                            { outcome with Status = "busy"; Message = "A resume request is already in progress for this Sonos group." }
