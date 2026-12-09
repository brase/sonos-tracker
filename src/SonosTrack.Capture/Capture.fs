namespace SonosTrack.Capture

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open SonosTrack
open SonosTrack.Identity
open SonosTrack.Storage
open SonosTrack.Tracking

type CaptureBatch = {
    Observations: PlaybackObservation list
    Coordinators: Map<string, PlayerSnapshot>
    CapturedAtUtc: DateTimeOffset
    ReachableGroups: int
    EligibleStreams: int
    CatalogRequests: int
    LookupFailures: int
    CatalogDeferred: int
    CatalogWait: TimeSpan option
    UnresolvedIdentity: int
    PlaybackIncomplete: bool
    DeviceErrors: int
    WarningCount: int
}

type CaptureError =
    | Storage of StorageError
    | CacheLocked
    | CacheInvalid
    | CacheIo

exception CatalogWriteFailure

module Inventory =
    let forPoll observedAt (inventory: SonosTrack.Inventory) =
        { inventory with ObservedAt = observedAt; DeadlineExceeded = false; Warnings = []
                         Devices = inventory.Devices |> List.filter (fun device -> Result.isOk device.Player) }

    let merge (previous: SonosTrack.Inventory option) (fresh: SonosTrack.Inventory) =
        let known inventory = inventory.Devices |> List.choose (fun device ->
            device.Player |> Result.toOption |> Option.map (fun player -> Identity.normalize player.Id, device))
        let merged = (previous |> Option.map known |> Option.defaultValue []) @ known fresh |> Map.ofList
        let failed = fresh.Devices |> List.filter (fun device -> Result.isError device.Player)
        { fresh with Devices = (merged |> Map.values |> Seq.toList) @ failed }

type CatalogPolicy = {
    InitialDelay: TimeSpan
    MaxDelay: TimeSpan
    CandidateDelay: TimeSpan
}

module Backoff =
    let increase initial maximum previous =
        if previous = TimeSpan.Zero then initial else min maximum (previous + previous)

type private CatalogLookup =
    | Accepted
    | Deferred
    | Rejected

/// Keeps the global outage window separate from individual candidate failures.
type CatalogRetry(clock: TimeProvider, policy: CatalogPolicy option) =
    let rejected = Dictionary<int64, int64>()
    let mutable globalAttempt = clock.GetTimestamp()
    let mutable globalDelay = TimeSpan.Zero
    let mutable backoff = TimeSpan.Zero

    let reject trackId =
        if rejected.Count >= 4096 then
            let oldest = rejected |> Seq.minBy _.Value
            rejected.Remove oldest.Key |> ignore
        rejected[trackId] <- clock.GetTimestamp()

    member _.Remaining =
        let remaining = globalDelay - clock.GetElapsedTime(globalAttempt)
        if remaining > TimeSpan.Zero then Some remaining else None

    member this.IsDeferred(trackId) =
        this.Remaining.IsSome ||
        match policy, rejected.TryGetValue trackId with
        | Some config, (true, timestamp) when clock.GetElapsedTime(timestamp) < config.CandidateDelay -> true
        | _, (true, _) -> rejected.Remove trackId |> ignore; false
        | _ -> false

    member _.Succeeded() =
        backoff <- TimeSpan.Zero
        globalDelay <- TimeSpan.Zero

    member this.Failed(trackId, error) =
        let transient =
            match error with
            | Unavailable -> Some None
            | HttpFailure(status, retry) when status = 429 || status = 408 || status >= 500 -> Some retry
            | _ -> None
        match policy, transient with
        | Some config, Some server ->
            backoff <- Backoff.increase config.InitialDelay config.MaxDelay backoff
            globalDelay <- max backoff (defaultArg server TimeSpan.Zero)
            globalAttempt <- clock.GetTimestamp()
        | Some _, None when error <> LookupCancelled ->
            this.Succeeded()
            reject trackId
        | _ -> ()

type CaptureSources = {
    Discover: IPAddress list -> TimeSpan -> CancellationToken -> Task<DiscoveryResult>
    Describe: TimeSpan -> DiscoveredDevice -> CancellationToken -> Task<Result<SonosPlayer, ReadError>>
    ReadTopology: TimeSpan -> SonosPlayer -> CancellationToken -> Task<Result<PlaybackGroup list, ReadError>>
    ReadPlayback: TimeSpan -> SonosPlayer -> CancellationToken -> Task<PlayerSnapshot>
    ReadServices: TimeSpan -> SonosPlayer -> CancellationToken -> Task<Set<string>>
    FetchTrack: int64 -> CancellationToken -> Task<Result<CatalogTrack, CatalogError>>
}

type Session internal
    (writer: Writer, cacheLease: FileStream, cache: Dictionary<int64, CatalogTrack>, cachePath: string,
     clock: TimeProvider, policy: CatalogPolicy option, sources: CaptureSources, clients: IDisposable list) =
    let retry = CatalogRetry(clock, policy)

    let findTrack id =
        match cache.TryGetValue id with
        | true, record -> Some record
        | _ -> None

    let saveTrack (record: CatalogTrack) =
        try
            let otherTracks = cache.Values |> Seq.filter (fun previous -> previous.TrackId <> record.TrackId)
            CatalogCache.write cachePath (Seq.append otherTracks (Seq.singleton record))
            cache[record.TrackId] <- record
        with :? IOException | :? UnauthorizedAccessException -> raise CatalogWriteFailure

    let missingPlayback observation =
        match observation.Quality with
        | Ready -> false
        | Skipped issues ->
            issues |> List.exists (function
                | NotPlaying | ExcludedSource | UnresolvedIdentity _ -> false
                | MissingTrack | TrackUnavailable when
                    List.contains observation.State [ Some Stopped; Some Paused; Some NoMedia ] -> false
                | _ -> true)

    member _.Discover addresses window timeout ct =
        Snapshot.inventoryWith sources.Discover (sources.Describe timeout) addresses window ct

    member _.Apply(observations, ct) = writer.Apply(observations, ct)
    member _.ConsumeAlbumStart(startId, coordinator, album, observedAt, ct) =
        writer.ConsumeAlbumStart(startId, coordinator, album, observedAt, ct)

    member _.Collect inventory timeout (deadline: CancellationToken) (stop: CancellationToken) = task {
        stop.ThrowIfCancellationRequested()
        let! snapshot = Snapshot.groupsWith (sources.ReadTopology timeout) (sources.Describe timeout)
                            (sources.ReadPlayback timeout) inventory deadline
        let observations = Observation.fromSnapshot Observation.unresolved snapshot
        let eligible =
            observations
            |> List.filter (fun item -> item.Quality = Skipped [ UnresolvedIdentity MissingIdentity ])
            |> List.map _.CoordinatorId |> Set.ofList
        let coordinators = snapshot.Players |> List.filter (fun row -> eligible.Contains(Identity.normalize row.Player.Id))
        let mutable requests, failures, deferred = 0, 0, 0
        let bindings = Dictionary<string, Set<string>>()
        for row in coordinators do
            stop.ThrowIfCancellationRequested()
            let id = Identity.normalize row.Player.Id
            if not (bindings.ContainsKey id) && not deadline.IsCancellationRequested then
                let! serviceIds = sources.ReadServices timeout row.Player deadline
                bindings.Add(id, serviceIds)
                match row.Track with
                | Ok(Some track) ->
                    match Deezer.candidate serviceIds track with
                    | Some trackId ->
                        let previous = findTrack trackId
                        let! outcome = task {
                            if previous |> Option.exists (Deezer.needsEpisodeMetadata track >> not) then return Accepted
                            elif deadline.IsCancellationRequested || retry.IsDeferred trackId then return Deferred
                            else
                                requests <- requests + 1
                                let! fetched = sources.FetchTrack trackId deadline
                                match fetched with
                                | Ok record ->
                                    retry.Succeeded()
                                    let matchesCached = previous |> Option.forall (fun entry ->
                                        entry.AlbumId = record.AlbumId && entry.Album = record.Album && entry.Title = record.Title)
                                    let identity = Deezer.resolve serviceIds (fun _ -> Some record) track
                                    if matchesCached && Result.isOk identity then
                                        saveTrack record
                                        return Accepted
                                    else
                                        retry.Failed(trackId, InvalidCatalogResponse)
                                        return Rejected
                                | Error error ->
                                    stop.ThrowIfCancellationRequested()
                                    retry.Failed(trackId, error)
                                    return Rejected
                        }
                        match outcome with
                        | Accepted -> ()
                        | Deferred -> deferred <- deferred + 1
                        | Rejected -> failures <- failures + 1
                    | _ -> ()
                | _ -> ()
        stop.ThrowIfCancellationRequested()
        let resolved = observations |> List.map (fun item ->
            match bindings.TryGetValue item.CoordinatorId with
            | true, serviceIds ->
                let rows = snapshot.Players |> List.filter (fun row ->
                    row.CoordinatorId |> Option.exists (fun id -> Identity.normalize id = item.CoordinatorId))
                Observation.fromSnapshot (Deezer.resolve serviceIds findTrack) { snapshot with Players = rows }
                |> List.exactlyOne
            | _ -> item)
        let unresolved = resolved |> List.filter (fun item ->
            match item.Quality with
            | Skipped issues -> issues |> List.exists (function UnresolvedIdentity _ -> true | _ -> false)
            | _ -> false)
        let deviceErrors = inventory.Devices |> List.filter (fun device -> Result.isError device.Player) |> List.length
        let reachable = observations |> List.filter (missingPlayback >> not) |> List.length
        return {
            Observations = resolved; CapturedAtUtc = inventory.ObservedAt.ToUniversalTime()
            Coordinators = snapshot.Players |> List.choose (fun row ->
                if row.Grouping = GroupingConfirmed && row.CoordinatorId = Some row.Player.Id && row.Player.Role = RegularPlayer then
                    Some(row.Player.Id, row)
                else None) |> Map.ofList
            ReachableGroups = reachable; EligibleStreams = eligible.Count; CatalogRequests = requests
            LookupFailures = failures; CatalogDeferred = deferred; CatalogWait = retry.Remaining
            UnresolvedIdentity = unresolved.Length; DeviceErrors = deviceErrors
            WarningCount = snapshot.Warnings.Length + inventory.Warnings.Length
            PlaybackIncomplete = reachable = 0 || snapshot.DeadlineExceeded || not snapshot.Unresolved.IsEmpty
                                 || deviceErrors > 0 || reachable <> observations.Length
        }
    }

    interface IDisposable with
        member _.Dispose() =
            for client in clients do client.Dispose()
            (writer :> IDisposable).Dispose()
            cacheLease.Dispose()

module Session =
    let private openWith options db cachePath clock policy createSources =
        let path = cachePath + ".writer.lock"
        let lease =
            try Ok(new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
            with
            | :? IOException as error when List.contains (error.HResult &&& 0xffff) [ 11; 32; 33 ] -> Error CacheLocked
            | :? IOException | :? UnauthorizedAccessException -> Error CacheIo
        lease |> Result.bind (fun cacheLease ->
            let mutable transferred = false
            try
                try
                    let cache = CatalogCache.load cachePath
                    match Database.openWriter options db with
                    | Error error -> Error(Storage error)
                    | Ok writer ->
                        try
                            match Database.readState db with
                            | Error error ->
                                (writer :> IDisposable).Dispose()
                                Error(Storage error)
                            | Ok _ ->
                                let sources, clients = createSources()
                                let session = new Session(writer, cacheLease, cache, cachePath, clock, policy, sources, clients)
                                transferred <- true
                                Ok session
                        with _ -> (writer :> IDisposable).Dispose(); reraise()
                with
                | :? JsonException | :? InvalidOperationException -> Error CacheInvalid
                | :? IOException | :? UnauthorizedAccessException -> Error CacheIo
            finally
                if not transferred then cacheLease.Dispose())

    let openUsing options db cachePath clock policy sources =
        openWith options db cachePath clock policy (fun () -> sources, [])

    let openLive options db cachePath clock policy =
        openWith options db cachePath clock policy (fun () ->
            let makeClient () =
                new HttpClient(new HttpClientHandler(UseProxy = false, AllowAutoRedirect = false),
                               Timeout = Timeout.InfiniteTimeSpan)
            let lan = makeClient()
            let catalog = makeClient()
            { Discover = Discovery.discover; Describe = DeviceDescription.load lan
              ReadTopology = Topology.read lan; ReadPlayback = AvTransport.readPlayer lan
              ReadServices = MusicServices.read lan; FetchTrack = Deezer.fetchTrackWith clock catalog },
            [ lan; catalog ])
