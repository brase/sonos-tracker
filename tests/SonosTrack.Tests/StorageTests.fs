namespace SonosTrack.Tests

open System
open System.IO
open System.Threading
open Microsoft.Data.Sqlite
open SonosTrack
open SonosTrack.Tracking
open SonosTrack.Storage
open Xunit

module StorageTests =
    let unwrap = function Ok value -> value | Error error -> failwithf "Unexpected error: %A" error
    type TestDatabase() =
        let temporaryRoot = Path.GetFullPath(Path.GetTempPath()).TrimEnd(Path.DirectorySeparatorChar) + string Path.DirectorySeparatorChar
        let directory = Path.GetFullPath(Path.Combine(temporaryRoot, "sonos-storage-" + Guid.NewGuid().ToString("N")))
        do Directory.CreateDirectory directory |> ignore
        member _.Path = Path.Combine(directory, "tracking.sqlite")
        member _.Backup = Path.Combine(directory, "backup.sqlite")
        interface IDisposable with
            member _.Dispose() =
                if not (directory.StartsWith(temporaryRoot, StringComparison.OrdinalIgnoreCase)) then failwith "unsafe temporary path"
                Directory.Delete(directory, true)
    let openWriter path = Database.openWriter Database.defaultOptions path |> unwrap
    let apply (writer: Writer) observations = writer.Apply(observations, CancellationToken.None) |> unwrap
    let single = TrackingTests.single
    let scalar path sql =
        use connection = new SqliteConnection(SqliteConnectionStringBuilder(DataSource = path, Pooling = false).ToString())
        connection.Open()
        use command = connection.CreateCommand()
        command.CommandText <- sql
        command.ExecuteScalar()
    let execute path sql = scalar path sql |> ignore

    [<Fact>]
    let ``new database initializes versioned relational schema and empty state`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        Assert.Equal(Tracking.empty, Database.readState db.Path |> unwrap)
        Assert.Equal(1L, scalar db.Path "PRAGMA user_version" |> Convert.ToInt64)
        Assert.Equal("wal", scalar db.Path "PRAGMA journal_mode" |> string)
        Assert.Empty(Database.listProgress db.Path |> unwrap)

    [<Theory>]
    [<InlineData("Unbekannt", "Unknown")>]
    [<InlineData("Lokale Bibliothek", "Local library")>]
    let legacySourceKindsAreReadInEnglish legacyKind expectedKind =
        use db = new TestDatabase()
        let observation =
            { single "1" 0 with
                Metadata = Some {
                    Album = Some "Example album"; Title = Some "Example track"; Artists = []
                    AlbumTrackNumber = None; QueuePosition = Some 1
                    Source = { Kind = legacyKind; ServiceName = None } } }
        do
            use writer = openWriter db.Path
            apply writer [ observation ] |> ignore
        let saved = Database.listProgress db.Path |> unwrap |> List.exactlyOne
        let kind = saved.Event.Metadata |> Option.map (fun metadata -> metadata.Source.Kind)
        Assert.Equal(Some expectedKind, kind)

    [<Fact>]
    let ``chapter changes survive closing and reopening including backward jumps`` () =
        use db = new TestDatabase()
        let expected =
            use writer = openWriter db.Path
            apply writer [ single "1" 0 ] |> ignore
            apply writer [ single "2" 5 ] |> ignore
            (apply writer [ single "1" 10 ]).State
        Assert.Equal(expected, Database.readState db.Path |> unwrap)
        use reopened = openWriter db.Path
        Assert.Empty (apply reopened [ single "1" 20 ]).Events
        let saved = Database.listProgress db.Path |> unwrap |> List.exactlyOne
        let history = Database.history db.Path saved.AlbumId 50 |> unwrap
        Assert.Equal<int64 list>([ 3L; 2L; 1L ], history |> List.map _.Sequence)
        Assert.Equal(3L, scalar db.Path "SELECT COUNT(*) FROM PlaybackEvents" |> Convert.ToInt64)

    [<Fact>]
    let ``repeated batch is idempotent and polls do not append history`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        let batch = [ single "1" 0; TrackingTests.observation "B" [ "B" ] "book" "7" 0 ]
        let first = apply writer batch
        let replay = apply writer batch
        Assert.Equal(first.State, replay.State)
        Assert.Empty replay.Events
        for seconds in 1..30 do
            apply writer [ single "1" (float seconds); TrackingTests.observation "B" [ "B" ] "book" "7" (float seconds) ] |> ignore
        Assert.Equal(2L, scalar db.Path "SELECT COUNT(*) FROM PlaybackEvents" |> Convert.ToInt64)
        Assert.Equal(2L, scalar db.Path "SELECT COUNT(*) FROM StreamState" |> Convert.ToInt64)
        Assert.Equal(0L, scalar db.Path "SELECT COUNT(*) FROM AssignmentDiagnostics" |> Convert.ToInt64)

    [<Fact>]
    let ``another album and concurrent streams preserve independent progress`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        apply writer [ single "1" 0; TrackingTests.observation "B" [ "B" ] "book" "7" 1 ] |> ignore
        apply writer [ single "2" 5; TrackingTests.observation "B" [ "B" ] "book" "7" 6 ] |> ignore
        apply writer [ TrackingTests.observation "A" [ "A" ] "other" "4" 10 ] |> ignore
        let saved = Database.listProgress db.Path |> unwrap
        Assert.Equal(2, saved.Length)
        Assert.Contains(saved, fun row -> row.Event.Identity = ObservationTests.identity "book" "2")

    [<Fact>]
    let ``coordinator handover and ambiguous baseline roundtrip with durable diagnostics`` () =
        use db = new TestDatabase()
        let expected =
            use writer = openWriter db.Path
            apply writer [ TrackingTests.observation "A" [ "A"; "B" ] "book" "1" 0 ] |> ignore
            let transferred = apply writer [ TrackingTests.observation "B" [ "A"; "B" ] "book" "1" 5 ]
            Assert.Empty transferred.Events
            let ambiguous = apply writer [ TrackingTests.observation "A" [ "A"; "B" ] "book" "2" 10 ]
            Assert.Empty ambiguous.Events
            ambiguous.State
        Assert.Equal(expected, Database.readState db.Path |> unwrap)
        Assert.Equal(AmbiguousBaseline, expected.Streams["A"].Continuity)
        Assert.Equal(2, (Database.assignmentDiagnostics db.Path 50 |> unwrap).Length)
        use reopened = openWriter db.Path
        Assert.Empty (apply reopened [ TrackingTests.observation "A" [ "A"; "B" ] "book" "2" 10 ]).Events
        Assert.Equal(2, (Database.assignmentDiagnostics db.Path 50 |> unwrap).Length)

    [<Fact>]
    let ``failure after event insert rolls back catalog event progress streams and counters`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        let before = (apply writer [ single "1" 0 ]).State
        execute db.Path "CREATE TRIGGER fail_stream BEFORE UPDATE ON StreamState BEGIN SELECT RAISE(ABORT,'synthetic failure'); END"
        let failed = writer.Apply([ single "2" 5 ], CancellationToken.None)
        Assert.True(Result.isError failed)
        Assert.Equal(before, Database.readState db.Path |> unwrap)
        Assert.Equal(1L, scalar db.Path "SELECT COUNT(*) FROM PlaybackEvents" |> Convert.ToInt64)
        Assert.Equal(1L, scalar db.Path "SELECT COUNT(*) FROM Tracks" |> Convert.ToInt64)
        execute db.Path "DROP TRIGGER fail_stream"
        let retried = apply writer [ single "2" 5 ]
        Assert.Equal(2L, (Assert.Single retried.Events).Sequence)
        Assert.Empty (apply writer [ single "2" 5 ]).Events

    [<Fact>]
    let ``only one cooperating writer can open while readers remain available`` () =
        use db = new TestDatabase()
        do
            use writer = openWriter db.Path
            match Database.openWriter Database.defaultOptions db.Path with
            | Error WriterAlreadyRunning -> ()
            | Ok other -> (other :> IDisposable).Dispose(); failwith "second writer opened"
            | Error error -> failwithf "unexpected %A" error
            Assert.Equal(Tracking.empty, Database.readState db.Path |> unwrap)
        use reopened = openWriter db.Path
        apply reopened [ single "1" 0 ] |> ignore

    [<Fact>]
    let ``external write lock returns bounded busy without accepting an in-memory change`` () =
        use db = new TestDatabase()
        use writer = Database.openWriter { CommandTimeoutSeconds = 1 } db.Path |> unwrap
        let before = (apply writer [ single "1" 0 ]).State
        use blocker = new SqliteConnection(SqliteConnectionStringBuilder(DataSource = db.Path, Pooling = false).ToString())
        blocker.Open()
        use transaction = blocker.BeginTransaction(deferred = false)
        let watch = Diagnostics.Stopwatch.StartNew()
        Assert.Equal(Error DatabaseBusy, writer.Apply([ single "2" 5 ], CancellationToken.None))
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds 5.0)
        Assert.Equal(before, Database.readState db.Path |> unwrap)
        transaction.Rollback()
        Assert.Single (apply writer [ single "2" 5 ]).Events |> ignore

    [<Fact>]
    let ``cancelled write leaves the durable state unchanged`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        use cancel = new CancellationTokenSource()
        cancel.Cancel()
        Assert.Equal(Error Cancelled, writer.Apply([ single "1" 0 ], cancel.Token))
        Assert.Equal(Tracking.empty, Database.readState db.Path |> unwrap)

    [<Fact>]
    let ``reading missing database never creates one and empty differs from invalid`` () =
        use db = new TestDatabase()
        Assert.Equal(Error DatabaseMissing, Database.listProgress db.Path)
        Assert.False(File.Exists db.Path)
        File.WriteAllText(db.Path, "unrelated private data")
        Assert.Equal(Error InvalidDatabase, Database.readState db.Path)
        Assert.Equal("unrelated private data", File.ReadAllText db.Path)

    [<Fact>]
    let ``newer schema and foreign databases are refused without migration or overwrite`` () =
        use db = new TestDatabase()
        do use writer = openWriter db.Path
           ()
        execute db.Path "PRAGMA user_version=99"
        Assert.Equal(Error(UnsupportedSchema 99L), Database.readState db.Path)
        match Database.openWriter Database.defaultOptions db.Path with
        | Error(UnsupportedSchema 99L) -> ()
        | Ok writer -> (writer :> IDisposable).Dispose(); failwith "unexpected migration"
        | Error error -> failwithf "%A" error
        Assert.Equal(99L, scalar db.Path "PRAGMA user_version" |> Convert.ToInt64)
        execute db.Backup "CREATE TABLE foreign_data(value TEXT)"
        match Database.openWriter Database.defaultOptions db.Backup with
        | Error InvalidDatabase -> ()
        | Ok writer -> (writer :> IDisposable).Dispose(); failwith "foreign file accepted"
        | Error error -> failwithf "%A" error

    [<Fact>]
    let ``online backup restores complete state and does not overwrite existing files`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        let expected = (apply writer [ single "1" 0 ]).State
        Database.backup db.Path db.Backup |> unwrap
        apply writer [ single "2" 5 ] |> ignore
        Assert.Equal(expected, Database.readState db.Backup |> unwrap)
        Assert.Equal(Error DestinationExists, Database.backup db.Path db.Backup)
        use restored = openWriter db.Backup
        Assert.Empty (apply restored [ single "1" 20 ]).Events
        Assert.Equal("ok", scalar db.Backup "PRAGMA integrity_check" |> string)

    [<Fact>]
    let ``metadata source quality UTC and nullable chapter number roundtrip without URI candidates`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        let row =
            { ObservationTests.row "A" "A" with
                Track = Ok(Some { ObservationTests.track with QueuePosition = Some 20; Artists = [ "one"; "two" ] }) }
        let result = writer.ApplySnapshot(ObservationTests.resolve, ObservationTests.snapshot [ row ], CancellationToken.None) |> unwrap
        let saved = Database.listProgress db.Path |> unwrap |> List.exactlyOne
        Assert.Equal(result.Events.Head, saved.Event)
        Assert.True saved.Event.Metadata.Value.AlbumTrackNumber.IsNone
        Assert.Equal(Some 20, saved.Event.Metadata.Value.QueuePosition)
        Assert.Equal(TimeSpan.Zero, saved.Event.ObservedAtUtc.Offset)
        Assert.DoesNotContain("candidate-not-an-identity", File.ReadAllText db.Path)
        Assert.DoesNotContain("token=secret", File.ReadAllText db.Path)

    [<Fact>]
    let ``snapshot pipeline persists nothing when identities remain unverified`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        let snapshot = ObservationTests.snapshot [ ObservationTests.row "A" "A" ]
        let result = writer.ApplySnapshot(Observation.unresolved, snapshot, CancellationToken.None) |> unwrap
        Assert.Empty result.Events
        Assert.Empty(Database.listProgress db.Path |> unwrap)

    [<Fact>]
    let ``history limits and local file path constraints are validated`` () =
        use db = new TestDatabase()
        Assert.Equal(Error InvalidInput, Database.history db.Path 1L 0)
        Assert.Equal(Error InvalidInput, Database.history db.Path 1L 1001)
        Assert.Equal(Error InvalidPath, Database.readState @"\\nas\share\tracking.db")
        Assert.Equal(Error InvalidPath, Database.readState ":memory:")

    [<Fact>]
    let ``reader keeps an old snapshot while writer and online backup see new committed WAL data`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        apply writer [ single "1" 0 ] |> ignore
        use readerConnection = new SqliteConnection(SqliteConnectionStringBuilder(DataSource = db.Path, Mode = SqliteOpenMode.ReadOnly, Pooling = false).ToString())
        readerConnection.Open()
        use readerTransaction = readerConnection.BeginTransaction(deferred = true)
        use count = readerConnection.CreateCommand()
        count.Transaction <- readerTransaction
        count.CommandText <- "SELECT COUNT(*) FROM PlaybackEvents"
        Assert.Equal(1L, count.ExecuteScalar() |> Convert.ToInt64)
        let expected = (apply writer [ single "2" 5 ]).State
        Assert.Equal(1L, count.ExecuteScalar() |> Convert.ToInt64)
        Assert.True(File.Exists(db.Path + "-wal"))
        Database.backup db.Path db.Backup |> unwrap
        Assert.Equal(expected, Database.readState db.Backup |> unwrap)
        Assert.Equal(expected, Database.readState db.Path |> unwrap)

    [<Fact>]
    let ``historical metadata and identity provenance remain attached to each event`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        let make track seconds quality evidence =
            { single track seconds with
                Identity = Some(ContentIdentity.create "catalog" "book" track quality evidence |> unwrap)
                Metadata = Some { Album = Some "Book"; Title = Some("Chapter " + track); Artists = [ "narrator" ]
                                  AlbumTrackNumber = Some(Int32.Parse track); QueuePosition = None
                                  Source = { Kind = "Streaming"; ServiceName = Some "Test catalog" } } }
        apply writer [ make "1" 0.0 UniqueMetadataFallback "unique-index" ] |> ignore
        apply writer [ make "2" 5.0 VerifiedExternalId "verified-rule" ] |> ignore
        let saved = Database.listProgress db.Path |> unwrap |> List.exactlyOne
        let events = Database.history db.Path saved.AlbumId 50 |> unwrap
        Assert.Equal(UniqueMetadataFallback, ContentIdentity.quality events[1].Identity)
        Assert.Equal("unique-index", ContentIdentity.evidence events[1].Identity)
        Assert.Equal(Some "Chapter 1", events[1].Metadata.Value.Title)
        Assert.Equal(Some 2, saved.Event.Metadata.Value.AlbumTrackNumber)

    let private probePath () =
        let config = if AppContext.BaseDirectory.Contains(string Path.DirectorySeparatorChar + "Release" + string Path.DirectorySeparatorChar) then "Release" else "Debug"
        let repo = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."))
        Path.Combine(repo, "tools", "StorageProbe", "bin", config, "net10.0", "storage-probe.dll")
    let private startProbe arguments =
        let info = Diagnostics.ProcessStartInfo("dotnet", RedirectStandardOutput = true, RedirectStandardError = true, RedirectStandardInput = true, UseShellExecute = false, CreateNoWindow = true)
        info.ArgumentList.Add(probePath ())
        for argument in arguments do info.ArgumentList.Add argument
        Diagnostics.Process.Start info
    let private runProbe arguments =
        use child = startProbe arguments
        let stdout = child.StandardOutput.ReadToEndAsync()
        let stderr = child.StandardError.ReadToEndAsync()
        if not (child.WaitForExit 15000) then child.Kill(true); failwith "probe timeout"
        let output, errors = stdout.GetAwaiter().GetResult(), stderr.GetAwaiter().GetResult()
        Assert.True(child.ExitCode = 0, output + errors)
        output

    [<Fact>]
    let ``separate processes restore state without reemitting unchanged tracks`` () =
        use db = new TestDatabase()
        Assert.Contains("events=3", runProbe [ "seed"; db.Path ])
        Assert.Contains("new-events=0", runProbe [ "resume"; db.Path ])
        Assert.Equal(3L, scalar db.Path "SELECT COUNT(*) FROM PlaybackEvents" |> Convert.ToInt64)

    [<Fact>]
    let ``writer lease excludes another process and recovers after forced termination`` () =
        use db = new TestDatabase()
        use child = startProbe [ "hold"; db.Path ]
        try
            let ready = child.StandardOutput.ReadLineAsync()
            Assert.True(ready.Wait 15000, "probe did not become ready")
            Assert.Equal("ready", ready.Result)
            match Database.openWriter Database.defaultOptions db.Path with
            | Error WriterAlreadyRunning -> ()
            | Ok writer -> (writer :> IDisposable).Dispose(); failwith "cross-process lease missing"
            | Error error -> failwithf "%A" error
            child.Kill(true)
            Assert.True(child.WaitForExit 15000)
            use writer = openWriter db.Path
            apply writer [ single "1" 0 ] |> ignore
        finally
            if not child.HasExited then child.Kill(true); child.WaitForExit()

    [<Fact>]
    let ``malformed persisted metadata refuses writes instead of accepting a fresh empty state`` () =
        use db = new TestDatabase()
        use writer = openWriter db.Path
        apply writer [ single "1" 0 ] |> ignore
        execute db.Path "UPDATE PlaybackEvents SET MetadataJson='[]'"
        Assert.Equal(Error InvalidDatabase, Database.readState db.Path)
        Assert.Equal(Error InvalidDatabase, writer.Apply([ single "2" 5 ], CancellationToken.None))
        Assert.Equal(1L, scalar db.Path "SELECT COUNT(*) FROM PlaybackEvents" |> Convert.ToInt64)
