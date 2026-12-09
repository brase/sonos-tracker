namespace SonosTrack.Tests

open System
open System.IO
open System.Net
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Data.Sqlite
open Xunit
open SonosTrack
open SonosTrack.Capture
open SonosTrack.Identity
open SonosTrack.Storage
open SonosTrack.Tracking
open SonosTrack.Worker

module WorkerTests =
    let private unwrap result = StorageTests.unwrap result
    let private seconds = Configuration.seconds
    let private start = DateTimeOffset(2026, 12, 8, 18, 0, 0, TimeSpan.Zero)
    let private policy = { InitialDelay = seconds 5; MaxDelay = seconds 60; CandidateDelay = seconds 300 }

    type private TestClock() =
        inherit TimeProvider()
        let mutable period = TimeSpan.Zero
        member _.Advance amount = period <- period + amount
        override _.TimestampFrequency = TimeSpan.TicksPerSecond
        override _.GetTimestamp() = period.Ticks
        override _.GetUtcNow() = start + period

    let private settings directory =
        let config = Path.Combine(directory, "worker.json")
        File.WriteAllText(config, """
        {"database":"nested/tracking.sqlite","catalog":"catalog.json","status":"status.json",
         "logDirectory":"logs","adapterId":"test","logSizeBytes":1024,"logFiles":3}
        """)
        config

    let private workdir (db: StorageTests.TestDatabase) = Path.GetDirectoryName db.Path

    [<Fact>]
    let configurationResolvesPathsWithoutWritingRuntimeFiles () =
        use temp = new StorageTests.TestDatabase()
        let directory = workdir temp
        let path = settings directory
        let config = Configuration.load path |> unwrap
        Assert.Equal(Path.Combine(directory, "nested", "tracking.sqlite"), config.Database)
        Assert.Equal(seconds 5, config.Poll)
        Assert.True config.LogToConsole
        Assert.False config.Debug
        Assert.Equal<string>([|path|], Directory.GetFileSystemEntries directory)
        Assert.Equal(Ok(Error "adapter_unavailable"),
                     Configuration.validateAdapter config [|{ Id = "test"; Name = "LAN"; Active = false; Addresses = [||] }|])
        let addresses = [|IPAddress.Parse "192.0.2.1"; IPAddress.Parse "192.0.2.2"|]
        Assert.True(Configuration.validateAdapter config [|{ Id = "test"; Name = "LAN"; Active = true; Addresses = addresses }|] |> Result.isError)

    [<Fact>]
    let configurationSelectsAnExplicitAddressOnTheChosenAdapter () =
        use temp = new StorageTests.TestDatabase()
        let path = settings (workdir temp)
        let json = File.ReadAllText path
        File.WriteAllText(path, json.Replace("\"adapterId\":\"test\"", "\"adapterId\":\"test\",\"adapterIpv4\":\"192.0.2.2\""))
        let config = Configuration.load path |> unwrap
        let first = IPAddress.Parse "192.0.2.1"
        let preferred = IPAddress.Parse "192.0.2.2"
        let adapter = { Id = "test"; Name = "LAN"; Active = true; Addresses = [|first; preferred|] }
        Assert.Equal(Some preferred, config.AdapterIpv4)
        Assert.Equal(Ok(Ok preferred), Configuration.validateAdapter config [|adapter|])
        let unavailable = { adapter with Addresses = [|first|] }
        Assert.Equal(Ok(Error "adapter_address_unavailable"), Configuration.validateAdapter config [|unavailable|])

    [<Theory>]
    [<InlineData("catalog.json", "catalog.json", "")>]
    [<InlineData("tracking.sqlite", "tracking.sqlite-wal", "")>]
    [<InlineData("db", "catalog.json", ",\"captureBudgetSeconds\":1")>]
    [<InlineData("db", "catalog.json", ",\"unknown\":1")>]
    [<InlineData("db", "catalog.json", ",\"adapterIpv4\":\"::1\"")>]
    [<InlineData("db", "catalog.json", ",\"adapterIpv4\":\"192.0.2\"")>]
    let configurationRejectsConflictsAndInvalidLimits database catalog extra =
        use temp = new StorageTests.TestDatabase()
        let path = Path.Combine(workdir temp, "worker.json")
        File.WriteAllText(path, sprintf """{"database":"%s","catalog":"%s","status":"status.json","logDirectory":"logs","adapterId":"test"%s}""" database catalog extra)
        Assert.True(Configuration.load path |> Result.isError)

    [<Fact>]
    let pollGridSkipsOverrunSlotsAndRecognizesSuspendedWait () =
        Assert.Equal(seconds 5, Schedule.next (seconds 5) (seconds 4))
        Assert.Equal(seconds 10, Schedule.next (seconds 5) (seconds 5))
        Assert.Equal(seconds 20, Schedule.next (seconds 5) (seconds 17))
        Assert.False(Schedule.interrupted (seconds 5) (seconds 6) (seconds 6))
        Assert.True(Schedule.interrupted (seconds 5) (seconds 68) (seconds 68))
        Assert.True(Schedule.interrupted (seconds 5) (seconds 5) (seconds 68))

    [<Fact>]
    let deezerBackoffIsSharedAndCandidateFailuresExpireIndependently () =
        let clock = TestClock()
        let retry = CatalogRetry(clock, Some policy)
        retry.Failed(21L, HttpFailure(429, Some(seconds 120)))
        Assert.Equal(Some(seconds 120), retry.Remaining)
        Assert.True(retry.IsDeferred 22L)
        clock.Advance(seconds 120)
        Assert.False(retry.IsDeferred 22L)
        retry.Failed(22L, Unavailable)
        Assert.Equal(Some(seconds 10), retry.Remaining)
        clock.Advance(seconds 10)
        retry.Failed(22L, HttpFailure(404, None))
        Assert.True(retry.IsDeferred 22L)
        Assert.False(retry.IsDeferred 21L)
        clock.Advance(seconds 300)
        Assert.False(retry.IsDeferred 22L)
        retry.Failed(21L, Unavailable)
        Assert.Equal(Some(seconds 5), retry.Remaining)

    let private player id address =
        let url = Uri("http://" + address + ":1400/description.xml")
        { Id = id; RoomName = id; RoomNameOrigin = RoomName; DescriptionUrl = url
          AvTransport = None; ZoneGroupTopology = Some { ServiceType = "test"; ControlUrl = url }
          ParentPlayerId = None; Role = RegularPlayer }

    let private device (speaker: SonosPlayer) =
        { Location = speaker.DescriptionUrl; Usn = Some speaker.Id }

    let private inventory speakers =
        { ObservedAt = start; DeadlineExceeded = false; Warnings = []
          Devices = speakers |> List.map (fun speaker -> { Discovered = device speaker; Player = Ok speaker }) }

    [<Fact>]
    let partialDiscoveryPreservesSpeakersAndExpiresOldErrors () =
        let first = player "uuid:RINCON_1" "192.0.2.1"
        let second = player "RINCON_2" "192.0.2.2"
        let replacement = player "rincon_1" "192.0.2.3"
        let partial = inventory [replacement]
        let merged = Inventory.merge (Some(inventory [ first; second ]))
                         { partial with DeadlineExceeded = true; Warnings = ["old"] }
        let current = Inventory.forPoll (start.AddMinutes 1.) merged
        Assert.Equal<SonosPlayer list>([replacement; second], current.Devices |> List.map (_.Player >> unwrap))
        Assert.False current.DeadlineExceeded
        Assert.Empty current.Warnings
        Assert.Equal(start.AddMinutes 1., current.ObservedAt)

    let private captureSources (clock: TimeProvider) (speakers: SonosPlayer list) currentTrack playback offline lookup =
        let topology = speakers |> List.map (fun p ->
            { Id = "group_" + p.Id; CoordinatorId = p.Id
              Members = [{ Id = p.Id; RoomName = Some p.RoomName; Location = Some p.DescriptionUrl
                           ParentPlayerId = None; Role = RegularPlayer }] })
        { Discover = fun _ _ _ -> Task.FromResult({ Devices = List.map device speakers; Warnings = [] }: DiscoveryResult)
          Describe = fun _ endpoint _ ->
              speakers |> List.find (fun p -> p.DescriptionUrl = endpoint.Location) |> Ok |> Task.FromResult
          ReadTopology = fun _ _ _ -> Task.FromResult(Ok topology)
          ReadPlayback = fun _ p _ ->
              let id = currentTrack p.Id
              let track =
                  { Album = Some "Hörspiel"; AlbumTrackNumber = None; QueuePosition = None; Title = Some("Kapitel " + string id)
                    Artists = ["Interpret"]; Source = { Kind = "Streaming"; ServiceName = None }
                    TrackUri = Some(sprintf "x-sonos-http:tr-flac:%d.mp3?sid=2&private=example-secret" id)
                    DidlItemId = None; DidlParentId = None; Position = None; Duration = None }
              let state = playback p.Id
              let response =
                  { Player = p; CoordinatorId = None; Grouping = GroupingUnconfirmed
                    ObservedAt = clock.GetUtcNow(); Warnings = []
                    State = Ok state; Track = if state = Stopped || state = Paused then Ok None else Ok(Some track) }
              let error = NetworkError "example-secret"
              Task.FromResult(if offline p.Id then { response with State = Error error; Track = Error error } else response)
          ReadServices = fun _ _ _ -> Task.FromResult(Set.singleton "2")
          FetchTrack = fun id _ -> Task.FromResult(lookup id) }

    let private catalog (id: int64) =
        Ok { TrackId = id; AlbumId = id / 100L; Title = "Kapitel " + string id; ShortTitle = None; TitleVersion = None
             Album = "Hörspiel"; Artists = [|"Interpret"|] }

    [<Fact>]
    let knownTracksSurviveCatalogOutageAndPartialLanFailure () = task {
        use temp = new StorageTests.TestDatabase()
        let clock = TestClock()
        let a, b = player "A" "192.0.2.1", player "B" "192.0.2.2"
        let mutable unavailable = false
        let mutable paused = false
        let mutable calls = []
        let mutable trackA = 101L
        let lookup id =
            calls <- id :: calls
            if unavailable then Error(HttpFailure(503, Some(seconds 120))) else catalog id
        let sources = captureSources clock [a; b] (function "A" -> trackA | _ -> 201L)
                          (function "B" when paused -> Paused | _ -> Playing) (fun room -> room = "B" && not paused) lookup
        let cache = Path.Combine(workdir temp, "catalog.json")
        use session = Session.openUsing Database.defaultOptions temp.Path cache clock (Some policy) sources |> unwrap
        let collect () = session.Collect (inventory [a; b]) (seconds 3) CancellationToken.None CancellationToken.None
        let! seeded = collect ()
        Assert.True seeded.PlaybackIncomplete
        Assert.Equal(1, seeded.ReachableGroups)
        Assert.Single((session.Apply(seeded.Observations, CancellationToken.None) |> unwrap).Events) |> ignore
        unavailable <- true
        trackA <- 102L
        paused <- true
        clock.Advance(seconds 5)
        let! failed = collect ()
        Assert.Equal(2, failed.ReachableGroups)
        Assert.False failed.PlaybackIncomplete
        Assert.Equal(Some(seconds 120), failed.CatalogWait)
        trackA <- 101L
        clock.Advance(seconds 5)
        let! verified = collect ()
        Assert.Equal(0, verified.CatalogRequests)
        Assert.Single(verified.Observations |> List.filter (fun row -> row.Quality = Ready)) |> ignore
        Assert.Empty((session.Apply(verified.Observations, CancellationToken.None) |> unwrap).Events)
        Assert.Equal<int64 list>([102L; 101L], calls)
    }

    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    let workerKeepsPollingFreshTopologyAndCommitsBeforeStopping (adapterDrops: bool) = task {
        use temp = new StorageTests.TestDatabase()
        let clock = TimeProvider.System
        let config = settings (workdir temp) |> Configuration.load |> unwrap
        let config = { config with Poll = seconds 1; Discovery = seconds 300; Backoff = policy; Heartbeat = seconds 1 }
        use stop = new CancellationTokenSource(seconds 20)
        let a = player "A" "192.0.2.1"
        let mutable discoveries = 0
        let mutable topologyReads = 0
        let mutable attempts = 0
        let sources = captureSources clock [a] (fun _ -> 101L) (fun _ -> Playing) (fun _ -> false) catalog
        let sources =
            { sources with
                Discover = fun addresses window ct ->
                    discoveries <- discoveries + 1
                    sources.Discover addresses window ct
                ReadTopology = fun timeout speaker ct ->
                    topologyReads <- topologyReads + 1
                    sources.ReadTopology timeout speaker ct }
        let readAdapter () =
            attempts <- attempts + 1
            if adapterDrops && attempts = 2 then Error "adapter_unavailable"
            else Ok IPAddress.Loopback
        let openSession () = Session.openUsing Database.defaultOptions config.Database config.Catalog clock (Some policy) sources
        let worker = Worker.run clock config readAdapter openSession stop.Token
        let cyclesCommitted () =
            try
                use stream = new FileStream(config.Status, FileMode.Open, FileAccess.Read, FileShare.Read ||| FileShare.Delete)
                let state = JsonSerializer.Deserialize<WorkerStatus>(stream, Configuration.json)
                state.CompletedCycles >= 2L && not state.PendingBatch
            with :? IOException -> false
        while not (cyclesCommitted ()) do
            do! Task.Delay(50, stop.Token)
        stop.Cancel()
        let! exitCode = worker
        Assert.Equal(0, exitCode)
        Assert.Equal((if adapterDrops then 2 else 1), discoveries)
        Assert.True(topologyReads >= 4)
        let status = JsonSerializer.Deserialize<WorkerStatus>(File.ReadAllText config.Status, Configuration.json)
        Assert.Equal("stopped", status.State)
        Assert.Equal(1L, status.Events)
        Assert.Equal((if adapterDrops then 1L else 0L), status.LanFailures)
        Assert.True(status.WorkingSetBytes |> Option.exists (fun bytes -> bytes > 0L))
        Assert.Equal(0L, status.LogFailures)
        let logs = Directory.GetFiles(config.LogDirectory, "*.jsonl") |> Array.map File.ReadAllText |> String.concat ""
        Assert.DoesNotContain("example-secret", logs)
        Assert.DoesNotContain("x-sonos-http", logs)
        Assert.Single(Database.listProgress config.Database |> unwrap) |> ignore
    }

    [<Theory>]
    [<InlineData(true)>]
    [<InlineData(false)>]
    let realSqliteContentionRetriesOriginalBatch releaseLock = task {
        use db = new StorageTests.TestDatabase()
        use writer = Database.openWriter { CommandTimeoutSeconds = 1 } db.Path |> unwrap
        use blocker = new SqliteConnection(SqliteConnectionStringBuilder(DataSource = db.Path, Pooling = false).ToString())
        blocker.Open()
        use transaction = blocker.BeginTransaction(deferred = false)
        let mutable retries = 0
        let batch = [StorageTests.single "1" 5.]
        let retry () =
            retries <- retries + 1
            if releaseLock then transaction.Rollback()
        let! result = StorageRetry.run TimeProvider.System (seconds 12) retry
                          ((=) (Error DatabaseBusy)) (fun ct -> writer.Apply(batch, ct))
        if releaseLock then
            Assert.Equal(1, retries)
            let first = Assert.Single((unwrap result).Events)
            Assert.Equal(batch.Head.ObservedAtUtc, first.ObservedAtUtc)
            Assert.Empty((writer.Apply(batch, CancellationToken.None) |> unwrap).Events)
        else
            Assert.Equal(Error DatabaseBusy, result)
            Assert.Equal(2, retries)
            transaction.Rollback()
            Assert.Empty(Database.listProgress db.Path |> unwrap)
    }

    [<Fact>]
    let stopDuringSqliteContentionPreservesPendingBatch () = task {
        use temp = new StorageTests.TestDatabase()
        let config = settings (workdir temp) |> Configuration.load |> unwrap
        let config = { config with SqliteTimeout = 1 }
        let clock = TimeProvider.System
        use stop = new CancellationTokenSource(seconds 20)
        use blocker = new SqliteConnection(SqliteConnectionStringBuilder(DataSource = config.Database, Pooling = false).ToString())
        let mutable transaction = None
        let speaker = player "A" "192.0.2.1"
        let lookup id =
            blocker.Open()
            transaction <- Some(blocker.BeginTransaction(deferred = false))
            catalog id
        let sources = captureSources clock [speaker] (fun _ -> 101L) (fun _ -> Playing) (fun _ -> false) lookup
        let openSession () =
            Session.openUsing { CommandTimeoutSeconds = config.SqliteTimeout } config.Database config.Catalog clock (Some policy) sources
        let worker = Worker.run clock config (fun () -> Ok IPAddress.Loopback) openSession stop.Token
        let beforeStop = JsonSerializer.Deserialize<WorkerStatus>(File.ReadAllText config.Status, Configuration.json)
        Assert.True beforeStop.PendingBatch
        let shutdown = Diagnostics.Stopwatch.StartNew()
        stop.Cancel()
        transaction.Value.Rollback()
        let! exitCode = worker
        transaction.Value.Dispose()
        Assert.Equal(0, exitCode)
        Assert.True(shutdown.Elapsed < config.Shutdown)
        let status = JsonSerializer.Deserialize<WorkerStatus>(File.ReadAllText config.Status, Configuration.json)
        Assert.False status.PendingBatch
        Assert.Equal(1L, status.StorageRetries)
        Assert.Single(Database.listProgress config.Database |> unwrap) |> ignore
    }

    [<Fact>]
    let cacheWriteFailureDoesNotPublishAnInMemoryEntry () = task {
        use temp = new StorageTests.TestDatabase()
        let clock = TimeProvider.System
        let speaker = player "A" "192.0.2.1"
        let mutable requests = 0
        let cache = Path.Combine(workdir temp, "catalog.json")
        let lookup id =
            requests <- requests + 1
            catalog id
        let sources = captureSources clock [speaker] (fun _ -> 101L) (fun _ -> Playing) (fun _ -> false) lookup
        use session = Session.openUsing Database.defaultOptions temp.Path cache clock (Some policy) sources |> unwrap
        let collect () = session.Collect (inventory [speaker]) (seconds 3) CancellationToken.None CancellationToken.None
        Directory.CreateDirectory cache |> ignore
        let! _ = Assert.ThrowsAsync<CatalogWriteFailure>(fun () -> collect () :> Task)
        Directory.Delete cache
        Assert.Empty(Database.listProgress temp.Path |> unwrap)
        let! batch = collect ()
        Assert.Equal(2, requests)
        Assert.Single((session.Apply(batch.Observations, CancellationToken.None) |> unwrap).Events) |> ignore
        Assert.Single(CatalogCache.load cache) |> ignore
    }

    [<Fact>]
    let episodeCatalogRefreshPersistsMetadataWithoutReplayingAnExistingTrack () = task {
        use temp = new StorageTests.TestDatabase()
        let clock = TestClock()
        let speaker = player "A" "192.0.2.1"
        let cache = Path.Combine(workdir temp, "catalog.json")
        let sonosTitle, fullTitle, album = "Kapitel 101", "Kapitel 101 Folge 241", "Folge 241: Hörspiel"
        // A v1 cache written before the API fields were supported.
        File.WriteAllText(cache, """{"SchemaVersion":1,"Tracks":[{"TrackId":101,"AlbumId":1,"Title":"Kapitel 101 Folge 241","Album":"Folge 241: Hörspiel","Artists":["Interpret"]}]}""")
        let entry = (CatalogCache.load cache)[101L]
        Assert.Equal(None, entry.ShortTitle)
        Assert.Equal(None, entry.TitleVersion)
        let updated = { entry with ShortTitle = Some sonosTitle; TitleVersion = Some "Folge 241" }
        let mutable response = { updated with AlbumId = 2L }
        let mutable calls = 0
        let mutable playbackTitle = fullTitle
        let lookup _ =
            calls <- calls + 1
            Ok response
        let fake = captureSources clock [speaker] (fun _ -> 101L) (fun _ -> Playing) (fun _ -> false) lookup
        let readPlayback timeout player ct = task {
            let! snapshot = fake.ReadPlayback timeout player ct
            let track = snapshot.Track |> unwrap |> Option.get
            return { snapshot with Track = Ok(Some { track with Title = Some playbackTitle; Album = Some album }) }
        }
        let sources = { fake with ReadPlayback = readPlayback }
        let collect (session: Session) = session.Collect (inventory [speaker]) (seconds 3) CancellationToken.None CancellationToken.None
        let openSession () = Session.openUsing Database.defaultOptions temp.Path cache clock (Some policy) sources |> unwrap
        do! task {
            use session = openSession ()
            let! before = collect session
            Assert.Single((session.Apply(before.Observations, CancellationToken.None) |> unwrap).Events) |> ignore
            Assert.Equal(0, calls)
            playbackTitle <- sonosTitle
            clock.Advance(seconds 5)
            let! conflict = collect session
            Assert.Equal(1, conflict.LookupFailures)
            Assert.Equal(entry, (CatalogCache.load cache)[101L])
            response <- updated
            clock.Advance(seconds 300)
            let! after = collect session
            Assert.Equal(1, after.CatalogRequests)
            Assert.Equal(0, after.UnresolvedIdentity)
            Assert.Empty((session.Apply(after.Observations, CancellationToken.None) |> unwrap).Events)
            Assert.Equal(updated, (CatalogCache.load cache)[101L])
        }
        use reopened = openSession ()
        clock.Advance(seconds 5)
        let! final = collect reopened
        Assert.Equal(0, final.CatalogRequests)
        Assert.Equal(2, calls)
        Assert.Empty((reopened.Apply(final.Observations, CancellationToken.None) |> unwrap).Events)
    }

    [<Fact>]
    let statusDistinguishesPollAndCommitAndRejectsStaleHeartbeat () =
        use temp = new StorageTests.TestDatabase()
        let config = settings (workdir temp) |> Configuration.load |> unwrap
        let clock = TestClock()
        Status.write config.Status { Status.initial start with State = "running"; LastPollUtc = Some start }
        clock.Advance(seconds 300)
        use document = JsonDocument.Parse(Status.show clock config |> unwrap)
        let root = document.RootElement
        Assert.False(root.GetProperty("processActive").GetBoolean())
        Assert.True(root.GetProperty("staleHeartbeat").GetBoolean())
        Assert.Equal(JsonValueKind.String, root.GetProperty("worker").GetProperty("lastPollUtc").ValueKind)
        Assert.Equal(JsonValueKind.Null, root.GetProperty("worker").GetProperty("lastCommitUtc").ValueKind)

    [<Theory>]
    [<InlineData(false)>]
    [<InlineData(true)>]
    let consoleEmitsStructuredDiagnosticsWithoutListeningHistory debug =
        use temp = new StorageTests.TestDatabase()
        let config = settings (workdir temp) |> Configuration.load |> unwrap
        Directory.CreateDirectory config.LogDirectory |> ignore
        use output = new StringWriter()
        use writer = StorageTests.openWriter temp.Path
        let saved = StorageTests.apply writer [StorageTests.single "1" 0.]
        do
            use log = new OperationalLog({ config with Debug = debug }, TimeProvider.System, console = output)
            log.Started()
            log.ResumeDecision("RINCON_TEST", "event_frame_unavailable")
            log.AutomaticResume("RINCON_TEST", 42L, 7u, "unconfirmed_start", 0, reason = "queue_unchanged")
            log.Event(Assert.Single saved.Events)
        let entries = output.ToString().Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries)
        Assert.Equal((if debug then 3 else 2), entries.Length)
        use outcome = JsonDocument.Parse entries[entries.Length - 1]
        let decision = outcome.RootElement.GetProperty("Properties")
        Assert.Equal("RINCON_TEST", decision.GetProperty("Coordinator").GetString())
        Assert.Equal("queue_unchanged", decision.GetProperty("Reason").GetString())
        Assert.DoesNotContain("track_committed", output.ToString())
        let files = Directory.GetFiles(config.LogDirectory, "*.jsonl") |> Array.map File.ReadAllText |> String.concat ""
        Assert.Contains("track_committed", files)

    [<Fact>]
    let rotationRetainsBoundedParseableJsonFiles () =
        use temp = new StorageTests.TestDatabase()
        let config = settings (workdir temp) |> Configuration.load |> unwrap
        Directory.CreateDirectory config.LogDirectory |> ignore
        use output = new StringWriter()
        do
            use log = new OperationalLog({ config with LogToConsole = false }, TimeProvider.System, console = output)
            for _ in 1..100 do log.Information (String('x', 250))
            Assert.False log.Faulted
        Assert.Equal("", output.ToString())
        let files = Directory.GetFiles(config.LogDirectory, "*.jsonl")
        Assert.Equal(3, files.Length)
        for path in files do
            Assert.InRange(FileInfo(path).Length, 1L, 1600L)
            for line in File.ReadLines path do
                use parsed = JsonDocument.Parse line
                Assert.Equal("Information", parsed.RootElement.GetProperty("Level").GetString())

    [<Fact>]
    let logFailurePreservesCommittedEvents () =
        use temp = new StorageTests.TestDatabase()
        let config = settings (workdir temp) |> Configuration.load |> unwrap
        Directory.CreateDirectory(Path.Combine(config.LogDirectory, "worker.jsonl")) |> ignore
        use output = new StringWriter()
        use log = new OperationalLog(config, TimeProvider.System, console = output)
        use writer = StorageTests.openWriter temp.Path
        let saved = StorageTests.apply writer [StorageTests.single "1" 0.]
        log.Event(Assert.Single saved.Events)
        Assert.True log.Faulted
        Assert.Equal(1L, log.Failures)
        log.Warning "test_file_sink_muted"
        Assert.Contains("test_file_sink_muted", output.ToString())
        Assert.Equal(1L, log.Failures)
        Assert.Empty((StorageTests.apply writer [StorageTests.single "1" 5.]).Events)
        Assert.Single(Database.listProgress temp.Path |> unwrap) |> ignore
