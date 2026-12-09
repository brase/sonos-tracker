namespace SonosTrack.Worker

open System
open System.Diagnostics
open System.IO
open System.Text.Json
open Serilog
open Serilog.Core
open Serilog.Debugging
open Serilog.Events
open Serilog.Formatting.Json
open SonosTrack.Capture
open SonosTrack.Tracking

[<CLIMutable>]
type WorkerStatus = {
    SchemaVersion: int
    RunId: Guid
    Pid: int
    ProcessStartedAtUtc: DateTimeOffset
    StartedAtUtc: DateTimeOffset
    HeartbeatUtc: DateTimeOffset
    State: string
    LastCaptureStartedUtc: DateTimeOffset option
    LastCaptureCompletedUtc: DateTimeOffset option
    LastCaptureGapUtc: DateTimeOffset option
    LastPollUtc: DateTimeOffset option
    LastCommitUtc: DateTimeOffset option
    LastDiscoveryUtc: DateTimeOffset option
    Discoveries: int64
    MinPollIntervalSeconds: float option
    MaxPollIntervalSeconds: float option
    ReachableGroups: int
    CompletedCycles: int64
    Events: int64
    LanFailures: int64
    PlaybackIncompleteCycles: int64
    CatalogRequests: int64
    CatalogFailures: int64
    CatalogDeferred: int64
    StorageRetries: int64
    LogFailures: int64
    StatusFailures: int64
    WorkingSetBytes: int64 option
    PrivateMemoryBytes: int64 option
    Handles: int option
    DatabaseBytes: int64 option
    CatalogBytes: int64 option
    LogBytes: int64 option
    PendingBatch: bool
    LastError: string option
    NextRetryUtc: DateTimeOffset option
    CatalogRetryUtc: DateTimeOffset option
}

module Status =
    let initial now =
        use workerProcess = Process.GetCurrentProcess()
        { SchemaVersion = 1; RunId = Guid.NewGuid(); Pid = Environment.ProcessId
          ProcessStartedAtUtc = DateTimeOffset(workerProcess.StartTime.ToUniversalTime())
          StartedAtUtc = now; HeartbeatUtc = now; State = "starting"
          LastCaptureStartedUtc = None; LastCaptureCompletedUtc = None; LastCaptureGapUtc = None
          LastPollUtc = None; LastCommitUtc = None; LastDiscoveryUtc = None; Discoveries = 0L
          MinPollIntervalSeconds = None; MaxPollIntervalSeconds = None
          ReachableGroups = 0; CompletedCycles = 0L; Events = 0L; LanFailures = 0L
          PlaybackIncompleteCycles = 0L; CatalogRequests = 0L; CatalogFailures = 0L; CatalogDeferred = 0L
          StorageRetries = 0L; LogFailures = 0L; StatusFailures = 0L
          WorkingSetBytes = None; PrivateMemoryBytes = None; Handles = None
          DatabaseBytes = None; CatalogBytes = None; LogBytes = None
          PendingBatch = false; LastError = None; NextRetryUtc = None; CatalogRetryUtc = None }

    let write path status =
        let temporary = path + ".partial-" + Guid.NewGuid().ToString("N")
        try
            do
                use file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                JsonSerializer.Serialize(file, status, Configuration.json)
                file.Flush()
            File.Move(temporary, path, true)
        finally
            if File.Exists temporary then File.Delete temporary

    let stale (now: DateTimeOffset) (config: Configuration) (status: WorkerStatus) =
        let maximumAge = config.Heartbeat + config.CaptureBudget + config.StorageBudget + config.Shutdown
        let age = now - status.HeartbeatUtc
        age > maximumAge || age < -maximumAge

    let measure (config: Configuration) (status: WorkerStatus) =
        let tryMeasure read =
            try Some(read ())
            with
            | :? IOException | :? UnauthorizedAccessException | :? ComponentModel.Win32Exception
            | :? InvalidOperationException | :? NotSupportedException -> None
        let fileBytes path =
            try FileInfo(path).Length
            with :? FileNotFoundException | :? DirectoryNotFoundException -> 0L
        use workerProcess = Process.GetCurrentProcess()
        { status with
            WorkingSetBytes = tryMeasure (fun () -> workerProcess.WorkingSet64)
            PrivateMemoryBytes = tryMeasure (fun () -> workerProcess.PrivateMemorySize64)
            Handles = tryMeasure (fun () -> workerProcess.HandleCount)
            DatabaseBytes = tryMeasure (fun () -> fileBytes config.Database + fileBytes (config.Database + "-wal"))
            CatalogBytes = tryMeasure (fun () -> fileBytes config.Catalog)
            LogBytes = tryMeasure (fun () -> Directory.EnumerateFiles(config.LogDirectory, "worker*.jsonl") |> Seq.sumBy fileBytes) }

    let private processExists (status: WorkerStatus) =
        try
            use workerProcess = Process.GetProcessById status.Pid
            let started = DateTimeOffset(workerProcess.StartTime.ToUniversalTime())
            not workerProcess.HasExited && abs ((started - status.ProcessStartedAtUtc).TotalSeconds) < 1.
        with :? ArgumentException | :? InvalidOperationException | :? ComponentModel.Win32Exception -> false

    let show (clock: TimeProvider) (config: Configuration) =
        try
            use file = new FileStream(config.Status, FileMode.Open, FileAccess.Read, FileShare.Read ||| FileShare.Delete)
            let status = JsonSerializer.Deserialize<WorkerStatus>(file, Configuration.json)
            if isNull (box status) || status.SchemaVersion <> 1 || status.RunId = Guid.Empty || status.Pid < 1 then
                Error "The status file is invalid."
            else
                let staleHeartbeat = stale (clock.GetUtcNow()) config status
                let active = not staleHeartbeat && status.State <> "stopped" && status.State <> "failed" && processExists status
                let options = JsonSerializerOptions(Configuration.json, WriteIndented = true)
                Ok (JsonSerializer.Serialize({| processActive = active; staleHeartbeat = staleHeartbeat; worker = status |}, options))
        with
        | :? FileNotFoundException | :? DirectoryNotFoundException -> Error "No status file has been written yet."
        | :? IOException | :? UnauthorizedAccessException | :? JsonException -> Error "The status file is unreadable."

type private ConsoleJsonSink(output: TextWriter) =
    let formatter = JsonFormatter()

    interface ILogEventSink with
        member _.Emit logEvent =
            use line = new StringWriter()
            formatter.Format(logEvent, line)
            output.Write(line.ToString())

/// SelfLog may include I/O exception details. Report only a fixed code to the operator.
type OperationalLog(config: Configuration, clock: TimeProvider, ?console: TextWriter) =
    let minimum = if config.Debug then LogEventLevel.Debug else LogEventLevel.Information
    let consoleLogger =
        if config.LogToConsole then
            let sink = ConsoleJsonSink(defaultArg console Console.Out)
            Some(LoggerConfiguration().MinimumLevel.Is(minimum).WriteTo.Sink(sink).CreateLogger())
        else None

    let mutable logger: Logger option = None
    let mutable sinkFailed = false
    let mutable mutedAt: int64 option = None
    let mutable failures = 0L
    let mutable faulted = false

    let close () =
        let old = logger
        logger <- None
        try old |> Option.iter _.Dispose()
        with :? IOException | :? UnauthorizedAccessException -> sinkFailed <- true

    let create () =
        LoggerConfiguration().MinimumLevel.Is(minimum).WriteTo.File(
            JsonFormatter(), Path.Combine(config.LogDirectory, "worker.jsonl"),
            fileSizeLimitBytes = Nullable config.LogSizeBytes, rollOnFileSizeLimit = true,
            retainedFileCountLimit = Nullable config.LogFiles).CreateLogger()

    let writeFile action =
        if mutedAt |> Option.forall (fun timestamp -> clock.GetElapsedTime(timestamp) >= config.Heartbeat) then
            sinkFailed <- false
            try
                if logger.IsNone then logger <- Some(create ())
                action (logger.Value :> ILogger)
            with :? IOException | :? UnauthorizedAccessException -> sinkFailed <- true
            if sinkFailed then
                failures <- failures + 1L
                if not faulted then Console.Error.WriteLine("log_io")
                faulted <- true
                mutedAt <- Some(clock.GetTimestamp())
                close ()
            elif faulted then
                Console.Error.WriteLine("log_recovered")
                faulted <- false
                mutedAt <- None

    let write action =
        consoleLogger |> Option.iter (fun log -> action (log :> ILogger))
        // A failing or muted file sink must not hide the console diagnostics.
        writeFile action

    let display (text: string) =
        // Keep individual structured entries bounded even with unusually long display names.
        if String.IsNullOrEmpty text then "" else text.Substring(0, min 128 text.Length)

    do SelfLog.Enable(fun _ -> sinkFailed <- true)

    member _.Failures = failures
    member _.Faulted = faulted

    member _.Information(code: string) = write (fun log -> log.Information("{Code}", code))
    member _.Warning(code: string) = write (fun log -> log.Warning("{Code}", code))

    member _.Transition(previous: string, current: string, code: string option) =
        let level = if code.IsSome then LogEventLevel.Warning else LogEventLevel.Information
        write (fun log -> log.Write(level, "worker_state {PreviousState} {State} {Code}",
                                    previous, current, Option.toObj code))

    member _.Started() =
        write (fun log -> log.Information("worker_start {PollSeconds} {DiscoverySeconds} {AutoResumePlayers} {Debug}",
                                          config.Poll.TotalSeconds, config.Discovery.TotalSeconds, config.AutoResumePlayers.Count, config.Debug))

    member _.Discovery(inventory: SonosTrack.Inventory) =
        if config.Debug then
            let verified = inventory.Devices |> List.sumBy (fun device -> if Result.isOk device.Player then 1 else 0)
            write (fun log -> log.Debug("discovery {DeviceResponses} {VerifiedDevices} {Warnings} {DeadlineExceeded}",
                                        inventory.Devices.Length, verified, inventory.Warnings.Length, inventory.DeadlineExceeded))

    member _.ResumeSubscription(coordinator: string, code: string, transportSubscribed: bool, queueSubscribed: bool) =
        let level = if transportSubscribed && queueSubscribed then LogEventLevel.Information else LogEventLevel.Warning
        write (fun log -> log.Write(level, "{Code} {Coordinator} {TransportSubscribed} {QueueSubscribed}",
                                    code, coordinator, transportSubscribed, queueSubscribed))

    member _.ResumeDecision(coordinator: string, reason: string) =
        if config.Debug then
            write (fun log -> log.Debug("auto_resume_check {Coordinator} {Reason}", coordinator, reason))

    member _.AutomaticResume(coordinator: string, album: int64, version: uint32, status: string, seekAttempts: int,
                             ?reason: string, ?queuePosition: int) =
        write (fun log -> log.Information(
            "auto_resume {Coordinator} {AlbumId} {QueueVersion} {Status} {SeekAttempts} {Reason} {QueuePosition}",
            coordinator, album, version, status, seekAttempts, Option.toObj reason, Option.toNullable queuePosition))

    member _.Poll(batch: CaptureBatch, elapsed: TimeSpan) =
        if config.Debug then
            write (fun log -> log.Debug(
                "poll {ReachableGroups} {PlaybackIncomplete} {UnresolvedIdentity} {CatalogRequests} {CatalogFailures} {CatalogDeferred} {DeviceErrors} {CaptureMilliseconds}",
                batch.ReachableGroups, batch.PlaybackIncomplete, batch.UnresolvedIdentity, batch.CatalogRequests,
                batch.LookupFailures, batch.CatalogDeferred, batch.DeviceErrors, int64 elapsed.TotalMilliseconds))

    member _.Event(event: PlaybackEvent) =
        let album = event.Metadata |> Option.bind _.Album |> Option.defaultValue "" |> display
        let title = event.Metadata |> Option.bind _.Title |> Option.defaultValue "" |> display
        let rooms = event.Rooms |> Seq.truncate 4 |> Seq.map display |> Seq.toArray
        // Keep listening history in the local rotating log.
        writeFile (fun log -> log.Information("track_committed {Sequence} {ObservedAtUtc} {Album} {Title} {Rooms}",
                                          event.Sequence, event.ObservedAtUtc, album, title, rooms))

    member _.Heartbeat(status: WorkerStatus) =
        write (fun log -> log.Information(
            "heartbeat {@Status}", status))

    interface IDisposable with
        member _.Dispose() =
            close ()
            SelfLog.Disable()
            consoleLogger |> Option.iter _.Dispose()
