namespace SonosTrack.LiveProbe

open System
open System.IO
open System.Net
open System.Text.Json
open System.Threading
open SonosTrack
open SonosTrack.Capture
open SonosTrack.Tracking
open SonosTrack.Storage

module Program =
    let private unwrap = function Ok value -> value | Error _ -> invalidOp "Operation failed."

    let private writeSummary db =
        let progress = Database.listProgress db |> unwrap
        let state = Database.readState db |> unwrap
        let rows = progress |> List.map (fun saved ->
            let metadata = saved.Event.Metadata
            let provider, albumId = saved.Event.Identity |> ContentIdentity.album |> ContentKey.parts
            {| album = metadata |> Option.bind _.Album |> Option.defaultValue ""
               provider = provider; albumId = albumId
               title = metadata |> Option.bind _.Title |> Option.defaultValue ""
               rooms = saved.Event.Rooms
               observedAtUtc = saved.Event.ObservedAtUtc
               sequence = saved.Event.Sequence
               identityQuality = sprintf "%A" (ContentIdentity.quality saved.Event.Identity)
               historyCount = (Database.history db saved.AlbumId 1000 |> unwrap).Length |})
        Console.WriteLine(JsonSerializer.Serialize({| albums = rows; nextSequence = state.NextSequence |}, JsonSerializerOptions(WriteIndented = true)))

    let private capture db cachePath address cycles interval (ct: CancellationToken) = task {
        if cycles < 1 || cycles > 10000 || interval < 1 || interval > 3600 then invalidArg "cycles" "Invalid limits."
        if not (Discovery.availableInterfaces() |> List.contains address) then invalidArg "interface" "Not an active interface."
        use session = Session.openLive Database.defaultOptions db cachePath TimeProvider.System None |> unwrap
        let mutable degraded = false
        for cycle in 1 .. cycles do
            ct.ThrowIfCancellationRequested()
            use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
            deadline.CancelAfter(TimeSpan.FromSeconds 30.)
            let timeout = TimeSpan.FromSeconds 3.
            let! inventory = session.Discover [ address ] (TimeSpan.FromSeconds 6.) timeout deadline.Token
            let! batch = session.Collect inventory timeout deadline.Token ct
            let result = session.Apply(batch.Observations, ct) |> unwrap
            let unresolved, lookupFailures, missingPlayback = batch.UnresolvedIdentity, batch.LookupFailures, batch.PlaybackIncomplete
            if unresolved > 0 || lookupFailures > 0 || missingPlayback then degraded <- true
            let events = result.Events |> List.map (fun event ->
                {| rooms = event.Rooms; album = event.Metadata |> Option.bind _.Album; title = event.Metadata |> Option.bind _.Title
                   observedAtUtc = event.ObservedAtUtc; sequence = event.Sequence; reason = sprintf "%A" event.Reason |})
            let report = {| cycle = cycle; capturedAtUtc = batch.CapturedAtUtc
                            eligibleStreams = batch.EligibleStreams; catalogRequests = batch.CatalogRequests; lookupFailures = lookupFailures
                            unresolvedIdentity = unresolved; playbackIncomplete = missingPlayback
                            deviceErrors = batch.DeviceErrors; warningCount = batch.WarningCount
                            newEvents = events; nextSequence = result.State.NextSequence |}
            let json = JsonSerializer.Serialize report
            let logPath = db + ".cycles.jsonl"
            File.AppendAllText(logPath, json + Environment.NewLine)
            Console.WriteLine json
            if cycle < cycles then do! System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(float interval), ct)
        return if degraded then 1 else 0
    }

    [<EntryPoint>]
    let main args =
        use cancelled = new CancellationTokenSource()
        let handler = ConsoleCancelEventHandler(fun _ event -> event.Cancel <- true; cancelled.Cancel())
        Console.CancelKeyPress.AddHandler handler
        try
            try
                match args with
                | [| "show"; db |] -> writeSummary db; 0
                | [| "capture"; db; cache; ip |] -> capture db cache (IPAddress.Parse ip) 1 5 cancelled.Token |> fun job -> job.GetAwaiter().GetResult()
                | [| "capture"; db; cache; ip; cycles; interval |] -> capture db cache (IPAddress.Parse ip) (Int32.Parse cycles) (Int32.Parse interval) cancelled.Token |> fun job -> job.GetAwaiter().GetResult()
                | _ ->
                    Console.Error.WriteLine "sonos-live capture DB CACHE IPv4 [CYCLES INTERVAL_SECONDS] | show DB"
                    2
            with
            | :? OperationCanceledException -> 130
            | _ -> Console.Error.WriteLine "Live probe failed; no sensitive payload emitted."; 4
        finally Console.CancelKeyPress.RemoveHandler handler
