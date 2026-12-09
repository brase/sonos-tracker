namespace SonosTrack.Worker

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open SonosTrack.Capture
open SonosTrack.Storage
open SonosTrack.Tracking

module Schedule =
    /// Keep the grid anchored, including when work overshoots one or more slots.
    let next (interval: TimeSpan) (now: TimeSpan) =
        TimeSpan.FromTicks((now.Ticks / interval.Ticks + 1L) * interval.Ticks)

    let interrupted (planned: TimeSpan) (monotonic: TimeSpan) (wall: TimeSpan) =
        max monotonic wall >= planned + TimeSpan.FromSeconds 5.

module StorageRetry =
    let run (clock: TimeProvider) budget onRetry busy operation = task {
        use deadline = new CancellationTokenSource(budget, clock)
        let mutable result = operation deadline.Token
        let waits = [ TimeSpan.FromSeconds 1.; TimeSpan.FromSeconds 2. ]
        for wait in waits do
            if busy result && not deadline.IsCancellationRequested then
                onRetry ()
                try
                    do! Task.Delay(wait, clock, deadline.Token)
                    result <- operation deadline.Token
                with :? OperationCanceledException when deadline.IsCancellationRequested -> ()
        return result
    }

exception WorkerFailure of exitCode: int * code: string

type private Reporter(config: Configuration, clock: TimeProvider, log: OperationalLog) =
    let mutable status = Status.initial (clock.GetUtcNow())
    let mutable lastHeartbeat = clock.GetTimestamp()
    let mutable statusFaulted = false

    member _.Current = status
    member _.Update update = status <- update status

    member _.Transition state error =
        if status.State <> state || status.LastError <> error then
            match error with
            | Some code -> log.Warning code
            | None when status.LastError.IsSome -> log.Information "capture_recovered"
            | None -> log.Information state
        status <- { status with State = state; LastError = error }

    member _.Publish() =
        status <- { status with HeartbeatUtc = clock.GetUtcNow() }
        if clock.GetElapsedTime(lastHeartbeat) >= config.Heartbeat then
            status <- Status.measure config status
            log.Heartbeat status
            lastHeartbeat <- clock.GetTimestamp()
        status <- { status with LogFailures = log.Failures }
        let output =
            if log.Faulted && status.LastError.IsNone then { status with LastError = Some "log_io" }
            else status
        try
            Status.write config.Status output
            if statusFaulted then log.Information "status_recovered"
            statusFaulted <- false
        with :? IOException | :? UnauthorizedAccessException ->
            if not statusFaulted then
                Console.Error.WriteLine("status_io")
                log.Warning "status_io"
            statusFaulted <- true
            status <- { status with StatusFailures = status.StatusFailures + 1L }

module Worker =
    let private failure exitCode code = raise (WorkerFailure(exitCode, code))

    let private storageFailure = function
        | WriterAlreadyRunning -> failure 3 "database_writer_active"
        | DatabaseBusy -> failure 4 "database_busy"
        | InvalidDatabase -> failure 4 "database_invalid"
        | UnsupportedSchema _ -> failure 4 "database_schema"
        | Cancelled -> failure 4 "storage_budget_exceeded"
        | IoFailure -> failure 4 "database_io"
        | _ -> failure 4 "database_failure"

    let private captureFailure = function
        | Storage error -> storageFailure error
        | CacheLocked -> failure 3 "cache_writer_active"
        | CacheInvalid -> failure 4 "catalog_invalid"
        | CacheIo -> failure 4 "catalog_io"

    let private lease path =
        try new FileStream(path, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
        with :? IOException as error when List.contains (error.HResult &&& 0xffff) [ 11; 32; 33 ] ->
            failure 3 "worker_output_in_use"

    let private prepareDirectories config =
        let writable directory =
            Directory.CreateDirectory directory |> ignore
            let probe = Path.Combine(directory, ".sonos-worker-" + Guid.NewGuid().ToString("N"))
            use stream = new FileStream(probe, FileMode.CreateNew, FileAccess.Write, FileShare.None, 4096, FileOptions.DeleteOnClose)
            stream.WriteByte 0uy
        [ Path.GetDirectoryName config.Database; Path.GetDirectoryName config.Catalog
          Path.GetDirectoryName config.Status; config.LogDirectory ]
        |> List.distinct |> List.iter writable

    let private store (clock: TimeProvider) (config: Configuration) (report: Reporter) (log: OperationalLog)
                      (session: Session) (batch: CaptureBatch) = task {
        report.Update(fun status -> { status with PendingBatch = true })
        report.Publish()
        let retry () =
            report.Update(fun status -> { status with StorageRetries = status.StorageRetries + 1L })
            report.Transition "degraded" (Some "database_retry")
            report.Publish()
        // The acquired batch gets a separate budget. A stop request never invalidates a successful commit.
        let! result = StorageRetry.run clock config.StorageBudget retry ((=) (Error DatabaseBusy))
                          (fun token -> session.Apply(batch.Observations, token))
        match result with
        | Error error -> return storageFailure error
        | Ok saved ->
            report.Update(fun status -> { status with PendingBatch = false; LastCommitUtc = Some(clock.GetUtcNow())
                                                      Events = status.Events + int64 saved.Events.Length })
            for event in saved.Events do log.Event event
    }

    let private loop (clock: TimeProvider) (config: Configuration) getAdapter (report: Reporter) (log: OperationalLog)
                     (session: Session) (stop: CancellationToken) = task {
        use automatic = new AutomaticResume(config, clock, log)
        let epoch = clock.GetTimestamp()
        let elapsed () = clock.GetElapsedTime epoch
        let utc () = clock.GetUtcNow()
        let mutable inventory = None
        let mutable ip = None
        let mutable discoveryDue = TimeSpan.Zero
        let mutable lanBackoff = TimeSpan.Zero
        let mutable previousPoll = None
        let gap () =
            discoveryDue <- TimeSpan.Zero
            automatic.Invalidate()
            report.Update(fun status -> { status with LastCaptureGapUtc = Some(utc ()) })
            log.Warning "capture_gap"

        let waitUntil target = task {
            let mutable remaining = target - elapsed ()
            while remaining > TimeSpan.Zero do
                let delay = min remaining config.Heartbeat
                let beginAt, beginUtc = elapsed (), utc ()
                do! Task.Delay(delay, clock, stop)
                if Schedule.interrupted delay (elapsed () - beginAt) (utc () - beginUtc) then
                    gap ()
                    remaining <- TimeSpan.Zero
                else remaining <- target - elapsed ()
                if remaining > TimeSpan.Zero then report.Publish()
        }

        while not stop.IsCancellationRequested do
            let started, startedAt = elapsed (), utc ()
            report.Update(fun status ->
                let interval = previousPoll |> Option.map (fun timestamp -> (started - timestamp).TotalSeconds)
                { status with LastCaptureStartedUtc = Some startedAt; NextRetryUtc = None
                              MinPollIntervalSeconds = interval |> Option.map (fun seconds -> min seconds (defaultArg status.MinPollIntervalSeconds seconds))
                                                                |> Option.orElse status.MinPollIntervalSeconds
                              MaxPollIntervalSeconds = interval |> Option.map (fun seconds -> max seconds (defaultArg status.MaxPollIntervalSeconds seconds))
                                                                |> Option.orElse status.MaxPollIntervalSeconds })
            previousPoll <- Some started
            let current = getAdapter ()
            let! availability = task {
                match current with
                | Error code ->
                    if ip.IsSome then gap ()
                    ip <- None
                    return Error code
                | Ok address ->
                    if ip <> Some address then
                        discoveryDue <- TimeSpan.Zero
                        automatic.Invalidate()
                    ip <- Some address
                    use timeout = new CancellationTokenSource(config.CaptureBudget, clock)
                    use deadline = CancellationTokenSource.CreateLinkedTokenSource(stop, timeout.Token)
                    let! fresh = task {
                        if discoveryDue <= started then
                            report.Update(fun status -> { status with LastDiscoveryUtc = Some startedAt; Discoveries = status.Discoveries + 1L })
                            discoveryDue <- started + config.Discovery
                            let! discovered = session.Discover [ address ] config.DiscoveryWindow config.LanTimeout deadline.Token
                            let merged = Inventory.merge inventory discovered
                            inventory <- Some merged
                            return { merged with ObservedAt = utc () }
                        else
                            return Inventory.forPoll (utc ()) inventory.Value
                    }
                    let! batch = session.Collect fresh config.LanTimeout deadline.Token stop
                    if config.AutoResumePlayers.IsEmpty then return Ok batch
                    else
                        let! processed = automatic.Process(address, session, batch, deadline.Token)
                        return Ok processed
            }
            match availability with
            | Ok batch ->
                report.Update(fun status ->
                    { status with LastCaptureCompletedUtc = Some(utc ()); CompletedCycles = status.CompletedCycles + 1L
                                  ReachableGroups = batch.ReachableGroups
                                  CatalogRequests = status.CatalogRequests + int64 batch.CatalogRequests
                                  CatalogFailures = status.CatalogFailures + int64 batch.LookupFailures
                                  CatalogDeferred = status.CatalogDeferred + int64 batch.CatalogDeferred
                                  CatalogRetryUtc = batch.CatalogWait |> Option.map (fun wait -> utc () + wait)
                                  PlaybackIncompleteCycles = status.PlaybackIncompleteCycles + (if batch.PlaybackIncomplete then 1L else 0L)
                                  LastPollUtc = if batch.ReachableGroups > 0 then Some(utc ()) else status.LastPollUtc })
                log.Poll batch
                if batch.ReachableGroups > 0 then
                    lanBackoff <- TimeSpan.Zero
                    let hasReady = batch.Observations |> List.exists (fun row -> row.Quality = Ready)
                    if hasReady then do! store clock config report log session batch
                    if batch.PlaybackIncomplete then report.Transition "degraded" (Some "playback_incomplete")
                    elif batch.CatalogWait.IsSome then report.Transition "degraded" (Some "catalog_backoff")
                    elif batch.UnresolvedIdentity > 0 then report.Transition "degraded" (Some "identity_unresolved")
                    elif hasReady then report.Transition "running" None
                    else report.Transition "idle" None
                else
                    let noPlayers = inventory |> Option.forall (fun known -> known.Devices |> List.forall (fun item -> Result.isError item.Player))
                    let code = if noPlayers then "no_players" else "lan_unreachable"
                    if not noPlayers then discoveryDue <- TimeSpan.Zero
                    lanBackoff <- Backoff.increase config.Backoff.InitialDelay config.Backoff.MaxDelay lanBackoff
                    report.Transition "waiting" (Some code)
            | Error code ->
                report.Update(fun status -> { status with ReachableGroups = 0 })
                lanBackoff <- Backoff.increase config.Backoff.InitialDelay config.Backoff.MaxDelay lanBackoff
                report.Transition "waiting" (Some code)

            let finished = elapsed ()
            let target = max (Schedule.next config.Poll finished) (finished + lanBackoff)
            if lanBackoff > TimeSpan.Zero then
                report.Update(fun status ->
                    { status with LanFailures = status.LanFailures + 1L; NextRetryUtc = Some(utc () + (target - finished)) })
            let duration = finished - started
            if Schedule.interrupted (min duration (config.CaptureBudget + config.StorageBudget)) duration (utc () - startedAt) then gap ()
            report.Publish()
            do! waitUntil target
    }

    let run (clock: TimeProvider) config getAdapter openSession (stop: CancellationToken) = task {
        try
            prepareDirectories config
            use statusLease = lease (config.Status + ".writer.lock")
            use logLease = lease (Path.Combine(config.LogDirectory, ".writer.lock"))
            use log = new OperationalLog(config, clock)
            let report = Reporter(config, clock, log)
            let fail exitCode code =
                Console.Error.WriteLine(code: string)
                report.Transition "failed" (Some code)
                Status.write config.Status report.Current
                exitCode
            try
                report.Publish()
                log.Information "worker_start"
                let! opened =
                    StorageRetry.run clock config.StorageBudget
                        (fun () ->
                            report.Update(fun status -> { status with StorageRetries = status.StorageRetries + 1L })
                            report.Transition "starting" (Some "database_retry")
                            report.Publish())
                        (function Error(Storage DatabaseBusy) -> true | _ -> false)
                        (fun token ->
                            stop.ThrowIfCancellationRequested()
                            token.ThrowIfCancellationRequested()
                            openSession ())
                match opened with
                | Error error -> captureFailure error
                | Ok session ->
                    let stopped () =
                        report.Transition "stopping" None
                        report.Publish()
                    do! task {
                        use session: Session = session
                        try do! loop clock config getAdapter report log session stop
                        with :? OperationCanceledException when stop.IsCancellationRequested -> ()
                        stopped ()
                    }
                    report.Transition "stopped" None
                    report.Update(Status.measure config)
                    report.Publish()
                return 0
            with
            | WorkerFailure(code, label) -> return fail code label
            | CatalogWriteFailure -> return fail 4 "catalog_io"
            | :? OperationCanceledException when stop.IsCancellationRequested ->
                report.Transition "stopped" None
                report.Publish()
                return 0
            | :? IOException | :? UnauthorizedAccessException -> return fail 4 "worker_io"
            | _ -> return fail 5 "worker_unexpected"
        with
        | WorkerFailure(code, label) -> Console.Error.WriteLine label; return code
        | :? IOException | :? UnauthorizedAccessException -> Console.Error.WriteLine "worker_io"; return 4
        | _ -> Console.Error.WriteLine "worker_unexpected"; return 5
    }
