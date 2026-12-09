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
    let private traceFailure trace operation = function
        | Ok _ -> ()
        | Error error ->
            let reason =
                match error with
                | ReadError.Timeout action -> $"Zeitlimit bei {action}."
                | NetworkError message | InvalidResponse message | Unsupported message | TopologyUnavailable message -> message
                | SoapFault(code, _) ->
                    match Int32.TryParse(code, NumberStyles.None, CultureInfo.InvariantCulture) with
                    | true, number -> $"UPnP-Fehler {number}."
                    | _ -> "UPnP-Fehler ohne numerischen Code."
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
        | [] -> Error "Der gespeicherte Deezer-Titel dieser Albumausgabe fehlt in der aktiven Warteschlange."
        | _ -> Error "Der gespeicherte Deezer-Titel ist in der Warteschlange mehrdeutig."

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
        | Ok () -> return { sent with Status = "resumed"; Message = "Gespeichertes Kapitel gewählt. Sonos hat Play bestätigt." }
        | Error(SoapFault(code, _)) ->
            return { sent with Status = "selected"; Message = $"Kapitel gewählt. Sonos hat Play abgewiesen (UPnP {code})." }
        | Error _ ->
            return { sent with Status = "uncertain"; Message = "Kapitel gewählt. Ausgang von Play unklar." }
    }

    let private completeSeek sources previous position sent (ct: CancellationToken) confirmed =
        match confirmed with
        | Ok current when current.Queue = previous.Queue && current.Services = previous.Services
                          && selected current = Some position ->
            if current.State = Playing then
                Task.FromResult { sent with Status = "resumed"; Message = "Gespeichertes Kapitel gewählt und Wiedergabe bestätigt." }
            elif (current.State = Paused || current.State = Stopped) && previous.State <> Playing && not ct.IsCancellationRequested then
                startPlayback sources sent ct
            else
                Task.FromResult { sent with Status = "selected"; Message = "Gespeichertes Kapitel gewählt. Die Wiedergabe ist derzeit inaktiv." }
        | _ ->
            Task.FromResult { sent with Status = "uncertain"; Message = "Sonos hat den Sprung angenommen. Die Zielauswahl konnte nicht bestätigt werden." }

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
                    trace "Sonos meldet noch einen Titelwechsel. Leseabfrage wird wiederholt."
                    return! confirm (remaining - 1)
                | Ok { State = Transitioning } -> return Error "Sonos wechselt noch den Titel."
                | _ -> return result
            with :? OperationCanceledException ->
                return Error "Zeitlimit oder Abbruch bei der Nachprüfung."
        }
        confirm 3

    let private executeGuarded trace (clock: TimeProvider) checkOnly coordinatorId (target: ResumeTarget) (sources: ResumeSources) guard ct = task {
        let outcome = { report target.AlbumId with CoordinatorId = coordinatorId; TrackId = Nullable target.TrackId }
        trace "Lese aktive Warteschlange und Wiedergabe."
        let! initial = sources.Read ct
        match initial |> Result.bind (fun snapshot -> targetPosition target snapshot |> Result.map (fun position -> snapshot, position)) with
        | Error message -> return { outcome with Message = message }
        | Ok (before, _) when not (guard before) ->
            return { outcome with Message = "Der erkannte Albumstart ist nicht mehr aktuell." }
        | Ok (before, position) ->
            trace $"Gespeicherte Track-ID {target.TrackId} gehört zu Queue-Position {position}."
            let outcome = { outcome with QueuePosition = Nullable position }
            if before.State = Transitioning || (selected before |> Option.isNone) then
                return { outcome with Message = "Der aktuelle Sonos-Titel lässt sich seiner Queue-Position nicht eindeutig zuordnen." }
            else
                trace "Prüfe Warteschlange, Wiedergabe und Gruppierung erneut."
                let! verified = sources.Read ct
                match verified with
                | Error message -> return { outcome with Message = message }
                | Ok after when not (guard after) ->
                    return { outcome with Message = "Der erkannte Albumstart ist nicht mehr aktuell." }
                | Ok after when after.Queue <> before.Queue || after.Services <> before.Services ->
                    return { outcome with Message = "Warteschlange oder Deezer-Dienst hat sich während der Prüfung geändert." }
                | Ok after when not (sameSelection clock before after) ->
                    return { outcome with Message = "Die aktuelle Wiedergabe hat sich während der Prüfung geändert." }
                | Ok _ when ct.IsCancellationRequested ->
                    return { outcome with Message = "Zeitlimit oder Abbruch vor dem Sprung." }
                | Ok _ when checkOnly ->
                    return { outcome with Status = "ready"; Message = "Deezer-Titel und Position in der aktiven Warteschlange bestätigt." }
                | Ok after when selected after = Some position ->
                    return { outcome with Status = "already_selected"; Message = "Das gespeicherte Kapitel ist bereits ausgewählt." }
                | Ok after ->
                    trace $"Sende Seek TRACK_NR {position}."
                    let! jumped = sources.Seek position ct
                    traceFailure trace "Seek" jumped
                    let sent = { outcome with SeekAttempts = 1 }
                    match jumped with
                    | Error(SoapFault(code, _)) ->
                        return { sent with Message = $"Sonos hat den Kapitelsprung abgewiesen (UPnP {code})." }
                    | Error _ ->
                        return { sent with Status = "uncertain"; Message = "Ausgang des Kapitelsprungs unklar. Der Auftrag ist beendet." }
                    | Ok () ->
                        trace "Seek bestätigt. Prüfe, welcher Titel danach ausgewählt ist."
                        let! confirmed = confirmSeek trace sources after position ct
                        match confirmed with
                        | Error message -> trace $"Nachprüfung: {message}"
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
        | _ -> Error "Sonos meldet derzeit keine stabil ausgewählte Wiedergabe."

    let private readSources trace client timeout (room: SonosPlayer) (coordinator: SonosPlayer) group avTransport contentDirectory =
        let read ct = task {
            let! queue = Queue.read client timeout contentDirectory ct
            traceFailure trace "Browse Q:0" queue
            let! media = AvTransport.readMediaUri client timeout avTransport ct
            traceFailure trace "GetMediaInfo" media
            queue |> Result.iter (fun value -> trace $"Warteschlange: {value.Entries.Length} Einträge, Update-ID {value.UpdateId}.")
            media |> Result.iter (fun uri -> trace $"Lokale Queue als aktive Quelle: {activeQueue coordinator.Id uri}.")
            match queue, media with
            | Error _, _ -> return Error "Die lokale Sonos-Warteschlange konnte nicht vollständig gelesen werden."
            | _, Error _ -> return Error "Die aktive Sonos-Quelle konnte nicht bestätigt werden."
            | Ok _, Ok uri when not (activeQueue coordinator.Id uri) ->
                return Error "Die lokale Sonos-Warteschlange ist nicht die aktive Quelle."
            | Ok queue, Ok _ ->
                let! services = MusicServices.read client timeout coordinator ct
                trace $"Vom Koordinator gemeldete Deezer-Dienstkennungen: {services.Count}."
                if services.IsEmpty then return Error "Der Gruppenkoordinator meldet keinen verifizierbaren Deezer-Dienst."
                else
                    let! playback = AvTransport.readPlayer client timeout coordinator ct
                    let timestamp = TimeProvider.System.GetTimestamp()
                    traceFailure trace "GetTransportInfo" playback.State
                    traceFailure trace "GetPositionInfo" playback.Track
                    let state =
                        match playback.State with
                        | Ok(UnknownState _) -> "unbekannt"
                        | Ok known -> string known
                        | Error _ -> "-"
                    playback.Track |> Result.iter (Option.iter (fun track ->
                        let show value = value |> Option.map string |> Option.defaultValue "-"
                        let id = Deezer.candidate services track |> show
                        trace $"Wiedergabe: Status={state}, Queue-Position={show track.QueuePosition}, Deezer-Track-ID={id}, Zeit={show track.Position}."))
                    let! topology = Topology.read client timeout coordinator ct
                    traceFailure trace "Gruppierung am Koordinator" topology
                    let! fromRoom =
                        if room.Id = coordinator.Id then Task.FromResult topology
                        else Topology.read client timeout room ct
                    if room.Id <> coordinator.Id then traceFailure trace "Gruppierung am gewählten Gerät" fromRoom
                    let confirms groups = groups |> Result.toOption |> Option.bind (groupFor room.Id) |> Option.exists (sameGroup group)
                    if not (confirms topology && confirms fromRoom) then
                        return Error "Gruppenzuordnung oder Koordinator hat sich geändert oder ist nicht mehr bestätigbar."
                    else
                        return snapshot queue services timestamp playback
        }
        // A fresh connection for each write also avoids retransmission on stale pooled connections.
        let seek position ct = task {
            use control = makeClient ()
            return! AvTransport.seekTrack control timeout avTransport position ct
        }
        let play ct = task {
            trace "Sende Play nach bestätigter Zielauswahl."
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
            traceFailure trace "Gerätebeschreibung des Koordinators" coordinator
            match coordinator with
            | Ok player when player.Id = group.CoordinatorId ->
                let! directory = DeviceDescription.readService client timeout "urn:schemas-upnp-org:service:ContentDirectory:1" player ct
                match player.AvTransport, directory with
                | Some transport, Some directory when transport.ControlUrl.Host = player.DescriptionUrl.Host && transport.ControlUrl.UserInfo = "" ->
                    return Ok(readSources trace client timeout room player group transport directory)
                | _ -> return Error "AVTransport oder ContentDirectory ist am Koordinator nicht verfügbar."
            | _ -> return Error "Der Sonos-Gruppenkoordinator konnte nicht bestätigt werden."
        | _ -> return Error "Die Gruppe meldet keinen eindeutig adressierbaren Koordinator."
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
            { outcome with Status = "busy"; Message = "Für diese Sonos-Gruppe läuft bereits ein Fortsetzen-Auftrag." }

    let run trace (config: Configuration) address (playerId: string) albumId checkOnly ct =
        let outcome = report albumId
        let album = albumId.ToString(CultureInfo.InvariantCulture)
        let options = { CommandTimeoutSeconds = config.SqliteTimeout }
        trace $"Lese den gespeicherten Stand für Deezer-Album-ID {albumId} aus SQLite."
        match Database.albumProgress options config.Database "deezer" album with
        | Error failure -> { outcome with Message = $"Der gespeicherte Fortschritt ist nicht lesbar ({failure})." }
        | Ok saved ->
            let trackId =
                saved |> Option.bind (fun event ->
                    if ContentIdentity.quality event.Identity <> VerifiedExternalId then None
                    else
                        let scope, track = event.Identity |> ContentIdentity.track |> ContentKey.parts
                        if scope = "deezer" then parseId track else None)
            match trackId with
            | None -> { outcome with Message = "Für diese Deezer-Album-ID liegt kein verifizierter Fortschritt vor." }
            | Some trackId ->
                saved |> Option.iter (fun event ->
                    trace $"Gespeichert: Deezer-Track-ID {trackId}, Ereignis {event.Sequence}, beobachtet um {event.ObservedAtUtc:O}.")
                use client = makeClient ()
                let findGroup = task {
                    trace $"Suche Sonos-Gerät {playerId}. SSDP-Suchfenster: {config.DiscoveryWindow.TotalSeconds}s."
                    let! inventory =
                        Snapshot.inventoryWith Discovery.discover (DeviceDescription.load client config.LanTimeout)
                            [address] config.DiscoveryWindow ct
                    let loaded = inventory.Devices |> List.sumBy (fun device -> if Result.isOk device.Player then 1 else 0)
                    trace $"SSDP: {inventory.Devices.Length} Geräteantworten, {loaded} Gerätebeschreibungen bestätigt."
                    match inventory.Devices |> List.tryPick (fun device ->
                        device.Player |> Result.toOption |> Option.filter (fun player -> player.Id = playerId)) with
                    | None -> return Error "Das angegebene Sonos-Gerät wurde im LAN nicht gefunden."
                    | Some room ->
                        let! topology = Topology.read client config.LanTimeout room ct
                        traceFailure trace "Gruppierung am gewählten Gerät" topology
                        match topology |> Result.toOption |> Option.bind (groupFor room.Id) with
                        | Some group -> return Ok(room, group)
                        | None -> return Error "Die Gruppenzuordnung des angegebenen Sonos-Geräts konnte nicht bestätigt werden."
                }
                let outcome = { outcome with TrackId = Nullable trackId }
                match findGroup.GetAwaiter().GetResult() with
                | Error message -> { outcome with Message = message }
                | Ok (room, group) ->
                    trace $"Koordinator der gewählten Gruppe: {group.CoordinatorId}."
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
                            { outcome with Status = "busy"; Message = "Für diese Sonos-Gruppe läuft bereits ein Fortsetzen-Auftrag." }
