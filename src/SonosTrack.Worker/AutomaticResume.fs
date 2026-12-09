namespace SonosTrack.Worker

open System
open System.Collections.Generic
open System.Globalization
open System.IO
open System.Net
open System.Net.Http
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks
open SonosTrack
open SonosTrack.Capture
open SonosTrack.Storage
open SonosTrack.Tracking

type AlbumStartFrame = {
    QueueVersion: uint32
    QueueChange: EventField
    Source: EventField
    TrackUri: string
    Position: int
    State: string
}

type AlbumBaseline = {
    AlbumId: int64
    Group: PlaybackGroup
    Frame: AlbumStartFrame
    ObservedAt: DateTimeOffset
}

module AlbumStart =
    let maximumAge = TimeSpan.FromSeconds 12.

    let tryFrame (coordinator: string) (transport: Map<string, EventField>) (queue: Map<string, EventField>) =
        let value name = Map.tryFind name transport |> Option.map _.Value
        let local = "x-rincon-queue:" + coordinator + "#0"
        match value "AVTransportURI", Map.tryFind "EnqueuedTransportURI" transport, value "TransportState",
              value "CurrentTrack" |> Option.bind Metadata.positiveNumber, value "CurrentTrackURI", Map.tryFind "UpdateID" queue with
        | Some active, Some source, Some state, Some position, Some trackUri, Some version
            when active.Equals(local, StringComparison.OrdinalIgnoreCase) && source.Value.StartsWith("x-rincon-cpcontainer:", StringComparison.Ordinal)
                 && trackUri.StartsWith("x-sonos-http:", StringComparison.OrdinalIgnoreCase) ->
            match UInt32.TryParse(version.Value, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, id ->
                Some { QueueVersion = id; QueueChange = version; Source = source; TrackUri = trackUri; Position = position; State = state }
            | _ -> None
        | _ -> None

    let private groupKey group = Topology.fingerprint [group]

    let rejectionReason (now: DateTimeOffset) previous current =
        let before, after = previous.Frame, current.Frame
        let latest = max after.QueueChange.ChangedAt after.Source.ChangedAt
        if previous.AlbumId = current.AlbumId then Some "same_album"
        elif groupKey previous.Group <> groupKey current.Group then Some "group_changed"
        elif after.Position <> 1 then Some "not_first_track"
        elif after.State <> "PLAYING" then Some "not_playing"
        elif before.QueueVersion = after.QueueVersion then Some "queue_unchanged"
        elif before.Source.Value = after.Source.Value then Some "source_unchanged"
        elif after.QueueChange.Sequence = 0u || after.Source.Sequence = 0u then Some "initial_event"
        elif min after.QueueChange.ChangedAt after.Source.ChangedAt < previous.ObservedAt then Some "event_before_baseline"
        elif (after.QueueChange.ChangedAt - after.Source.ChangedAt).Duration() > TimeSpan.FromSeconds 2. then Some "events_out_of_sync"
        elif now < latest || now - latest > maximumAge then Some "event_outside_start_window"
        else None

    let stillSelected now (origin: AlbumBaseline) (latest: AlbumStartFrame) (snapshot: ResumeSnapshot) =
        let start = origin.Frame
        let age = now - max start.QueueChange.ChangedAt start.Source.ChangedAt
        age >= TimeSpan.Zero && age <= maximumAge &&
        latest.QueueChange = start.QueueChange && latest.Source = start.Source &&
        latest.TrackUri = start.TrackUri && latest.Position = 1 && latest.State = "PLAYING" &&
        snapshot.Queue.UpdateId = start.QueueVersion && snapshot.State = Playing &&
        snapshot.Track.TrackUri = Some start.TrackUri && snapshot.Track.QueuePosition = Some 1

type private RoomSubscriptions = {
    Transport: GenaSubscription
    Queue: GenaSubscription
    Address: Uri
    StartedAt: DateTimeOffset
}

/// Used by the capture loop only. Network callbacks own their event streams and never control playback.
type AutomaticResume(config: Configuration, clock: TimeProvider, log: OperationalLog) =
    let client = new HttpClient(new HttpClientHandler(UseProxy = false, AllowAutoRedirect = false), Timeout = Timeout.InfiniteTimeSpan)
    let subscriptions = Dictionary<string, RoomSubscriptions>()
    let baselines = Dictionary<string, AlbumBaseline>()
    let retries = Dictionary<string, DateTimeOffset>()
    let mutable listener: (IPAddress * SonosEventListener) option = None
    let mutable retryListener = DateTimeOffset.MinValue
    let options = { CommandTimeoutSeconds = config.SqliteTimeout }

    let frame id (room: RoomSubscriptions) =
        match room.Transport.Stream.Read(), room.Queue.Stream.Read() with
        | Some transport, Some queue -> AlbumStart.tryFrame id transport queue
        | _ -> None

    let drop (events: SonosEventListener) id = task {
        baselines.Remove id |> ignore
        match subscriptions.TryGetValue id with
        | true, room ->
            subscriptions.Remove id |> ignore
            do! Task.WhenAll(events.Unsubscribe room.Transport :> Task, events.Unsubscribe room.Queue :> Task)
        | _ -> ()
    }

    let disposeListener () = task {
        match listener with
        | Some (_, events) ->
            listener <- None
            let ids = subscriptions.Keys |> Seq.toArray
            do! ids |> Array.map (drop events >> fun task -> task :> Task) |> Task.WhenAll
            do! (events :> IAsyncDisposable).DisposeAsync().AsTask()
        | None -> ()
    }

    let ensureListener address ct = task {
        let changed = listener |> Option.exists (fun (previous, _) -> previous <> address)
        if changed then do! disposeListener ()
        if listener.IsNone && clock.GetUtcNow() >= retryListener then
            try
                let! events = SonosEventListener.Start(address, clock, ct)
                listener <- Some(address, events)
                retries.Clear()
                log.Information "auto_resume_listener_ready"
            with :? IOException | :? SocketException | :? InvalidOperationException | :? OperationCanceledException ->
                retryListener <- clock.GetUtcNow().AddSeconds 60.
                log.Warning "auto_resume_listener_failed"
        return listener |> Option.map snd
    }

    let join (events: SonosEventListener) (player: SonosPlayer) ct = task {
        let! urls = DeviceDescription.readEventServices client config.LanTimeout [SonosEvents.transport; SonosEvents.queue] player ct
        match Map.ofList urls with
        | urls when urls.Count = 2 ->
            let! transport = events.Subscribe(urls[SonosEvents.transport], "InstanceID", ct)
            let! queue = events.Subscribe(urls[SonosEvents.queue], "QueueID", ct)
            match transport, queue with
            | Some transport, Some queue ->
                subscriptions[player.Id] <- { Transport = transport; Queue = queue; Address = player.DescriptionUrl; StartedAt = clock.GetUtcNow() }
                log.ResumeSubscription(player.Id, "auto_resume_subscribed", true, true)
            | _ ->
                for subscription in List.choose id [transport; queue] do do! events.Unsubscribe subscription
                log.ResumeSubscription(player.Id, "auto_resume_subscription_failed", transport.IsSome, queue.IsSome)
        | _ -> log.ResumeSubscription(player.Id, "auto_resume_event_services_missing", false, false)
    }

    let isExpired now (room: RoomSubscriptions) =
        let stale (subscription: GenaSubscription) =
            not subscription.Stream.Healthy || subscription.ExpiresAt <= now + config.Poll ||
            (now - room.StartedAt > TimeSpan.FromSeconds 25. && subscription.Stream.Read().IsNone)
        stale room.Transport || stale room.Queue

    let identity (observation: PlaybackObservation) =
        observation.Identity |> Option.bind (fun identity ->
            let scope, album = ContentKey.parts (ContentIdentity.album identity)
            if scope = "deezer" && ContentIdentity.quality identity = VerifiedExternalId then Resume.parseId album else None)

    let tryGroup (player: SonosPlayer) (observation: PlaybackObservation) ct = task {
        let! groups = Topology.read client config.LanTimeout player ct
        return groups |> Result.toOption |> Option.bind (List.tryFind (fun group ->
            group.CoordinatorId = player.Id &&
            (group.Members |> List.filter (fun memberInfo -> memberInfo.Role = RegularPlayer) |> List.map _.Id |> Set.ofList) = observation.MemberIds))
    }

    let rec readFrame id room (track: TrackInfo) remaining (ct: CancellationToken) = task {
        let live = frame id room |> Option.filter (fun live ->
            live.State = "PLAYING" && track.TrackUri = Some live.TrackUri && track.QueuePosition = Some live.Position)
        if live.IsSome || remaining = 0 || ct.IsCancellationRequested then return live
        else
            try
                do! Task.Delay(TimeSpan.FromMilliseconds 250., clock, ct)
                return! readFrame id room track (remaining - 1) ct
            with :? OperationCanceledException -> return None
    }

    let inspect (session: Session) id (row: PlayerSnapshot) (observation: PlaybackObservation) (room: RoomSubscriptions) (ct: CancellationToken) = task {
        let previous = baselines.TryGetValue id
        let! current = task {
            match identity observation, row.Track with
            | Some album, Ok(Some track) when observation.Quality = Ready ->
                let changesAlbum = match previous with true, old -> old.AlbumId <> album | _ -> false
                let retries = if changesAlbum && track.QueuePosition = Some 1 then 4 else 0
                let! live = readFrame id room track retries ct
                if live.IsNone then log.ResumeDecision(id, "event_frame_unavailable")
                return live |> Option.map (fun frame -> album, frame)
            | None, _ ->
                log.ResumeDecision(id, "album_identity_unverified")
                return None
            | _ ->
                log.ResumeDecision(id, "playback_observation_not_ready")
                return None
        }
        match current with
        | None ->
            // A confirmed pause or a transition can still belong to a continuous group.
            if not (List.contains observation.State [Some Paused; Some Stopped; Some Transitioning]) then baselines.Remove id |> ignore
            return false
        | Some (album, live) ->
            let! group = tryGroup row.Player observation ct
            match group with
            | None ->
                log.ResumeDecision(id, "group_unconfirmed")
                baselines.Remove id |> ignore
                return false
            | Some group ->
                let now = clock.GetUtcNow()
                let current = { AlbumId = album; Group = group; Frame = live; ObservedAt = observation.ObservedAtUtc }
                match previous with
                | true, before when before.AlbumId = album && before.Frame.Source.Value <> live.Source.Value
                                    && now - live.Source.ChangedAt <= TimeSpan.FromSeconds 2. -> ()
                | _ -> baselines[id] <- current
                let rejection =
                    match previous with
                    | false, _ -> Some "baseline_missing"
                    | true, before ->
                        AlbumStart.rejectionReason now before current
                        |> Option.orElseWith (fun () -> if ct.IsCancellationRequested then Some "capture_cancelled" else None)
                match previous with
                | true, _ when rejection.IsNone ->
                    let startId = Guid.NewGuid()
                    let saved = Database.albumProgress options config.Database "deezer" (album.ToString(CultureInfo.InvariantCulture))
                    match session.ConsumeAlbumStart(startId, id, album, now, ct) with
                    | Ok true ->
                        match saved |> Result.map (Resume.targetFromSaved album) with
                        | Ok(Some target) ->
                            let guard snapshot =
                                frame id room |> Option.exists (fun latest -> AlbumStart.stillSelected (clock.GetUtcNow()) current latest snapshot)
                            let outcome = Resume.runAutomatic ignore clock config.LanTimeout row.Player group target guard ct
                            log.AutomaticResume(id, album, live.QueueVersion, outcome.Status, outcome.SeekAttempts,
                                                reason = outcome.Message, ?queuePosition = Option.ofNullable outcome.QueuePosition)
                            return outcome.SeekAttempts > 0
                        | Ok None -> log.AutomaticResume(id, album, live.QueueVersion, "no_progress", 0); return false
                        | Error _ -> log.AutomaticResume(id, album, live.QueueVersion, "progress_unavailable", 0); return false
                    | _ -> log.AutomaticResume(id, album, live.QueueVersion, "claim_failed", 0); return false
                | true, before when before.AlbumId <> album ->
                    log.AutomaticResume(id, album, live.QueueVersion, "unconfirmed_start", 0, ?reason = rejection)
                    return false
                | false, _ ->
                    log.AutomaticResume(id, album, live.QueueVersion, "baseline", 0)
                    return false
                | _ -> return false
    }

    member _.Invalidate() = baselines.Clear()

    member _.Process(address, session, (batch: CaptureBatch), ct: CancellationToken) = task {
        let! events = ensureListener address ct
        let moved = ResizeArray<string>()
        match events with
        | None -> ()
        | Some events ->
            for id in config.AutoResumePlayers do
                let now = clock.GetUtcNow()
                match Map.tryFind id batch.Coordinators with
                | None ->
                    log.ResumeDecision(id, "configured_coordinator_not_observed")
                    do! drop events id
                | Some row ->
                    match subscriptions.TryGetValue id with
                    | true, room when room.Address = row.Player.DescriptionUrl && not (isExpired now room) ->
                        match batch.Observations |> List.tryFind (fun observation -> observation.CoordinatorId = id) with
                        | Some observation ->
                            let! jumped = inspect session id row observation room ct
                            if jumped then moved.Add id
                        | None ->
                            log.ResumeDecision(id, "playback_observation_missing")
                            baselines.Remove id |> ignore
                    | _ ->
                        do! drop events id
                        if not ct.IsCancellationRequested && (retries.TryGetValue id |> function true, retry -> now >= retry | _ -> true) then
                            retries[id] <- now.AddSeconds 30.
                            do! join events row.Player ct
        // A pre-command observation does not describe the selected track after a possible seek.
        return { batch with Observations = batch.Observations |> List.filter (fun row -> not (moved.Contains row.CoordinatorId)) }
    }

    interface IDisposable with
        member _.Dispose() =
            try disposeListener().GetAwaiter().GetResult()
            finally client.Dispose()
