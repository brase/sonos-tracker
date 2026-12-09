namespace SonosTrack.Storage

open System
open System.IO
open System.Text.Json
open System.Threading
open Microsoft.Data.Sqlite
open SonosTrack
open SonosTrack.Tracking

module internal Access =
    let protect work =
        try Ok(work ()) with
        | StorageException error -> Error error
        | :? OperationCanceledException -> Error Cancelled
        | :? SqliteException as error when error.SqliteErrorCode = 5 || error.SqliteErrorCode = 6 -> Error DatabaseBusy
        | :? SqliteException as error when error.SqliteErrorCode = 11 || error.SqliteErrorCode = 26 -> Error InvalidDatabase
        | :? SqliteException as error -> Error(DatabaseFailure(error.SqliteErrorCode, error.SqliteExtendedErrorCode))
        | :? JsonException | :? FormatException | :? OverflowException -> Error InvalidDatabase
        | :? IOException | :? UnauthorizedAccessException -> Error IoFailure

    let path (value: string) =
        if String.IsNullOrWhiteSpace value || value = ":memory:" || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
           || value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal) then
            raise (StorageException InvalidPath)
        try Path.GetFullPath value
        with :? ArgumentException | :? NotSupportedException -> raise (StorageException InvalidPath)

    let connect (options: StorageOptions) path mode =
        if options.CommandTimeoutSeconds < 1 || options.CommandTimeoutSeconds > 30 then raise (StorageException InvalidInput)
        let builder = SqliteConnectionStringBuilder()
        builder.DataSource <- path
        builder.Mode <- mode
        builder.Cache <- SqliteCacheMode.Private
        builder.Pooling <- false
        builder.ForeignKeys <- Nullable true
        builder.DefaultTimeout <- options.CommandTimeoutSeconds
        let connection = new SqliteConnection(builder.ToString())
        try
            connection.Open()
            if mode <> SqliteOpenMode.ReadOnly then Sql.execute connection None "PRAGMA synchronous=FULL" []
            connection
        with _ -> connection.Dispose(); reraise ()

    let read options value work =
        protect (fun () ->
            let fullPath = path value
            if not (File.Exists fullPath) then raise (StorageException DatabaseMissing)
            use connection = connect options fullPath SqliteOpenMode.ReadOnly
            use transaction = connection.BeginTransaction(deferred = true)
            Sql.validate connection (Some transaction)
            work connection (Some transaction))

/// Owns the cooperating-writer lease, not an in-memory copy of uncommitted tracking state.
type Writer internal (path: string, options: StorageOptions, lease: FileStream) =
    let gate = obj()
    let mutable disposed = false

    member _.ConsumeAlbumStart(startId: Guid, coordinator: string, album: int64, observedAt: DateTimeOffset, ct: CancellationToken) =
        lock gate (fun () -> Access.protect (fun () ->
            if disposed || startId = Guid.Empty || String.IsNullOrWhiteSpace coordinator || album <= 0L then
                raise (StorageException InvalidInput)
            ct.ThrowIfCancellationRequested()
            use connection = Access.connect options path SqliteOpenMode.ReadWrite
            use transaction = connection.BeginTransaction(deferred = false)
            let tx = Some transaction
            Sql.validate connection tx
            // Additive table, so earlier tracker versions can still read existing progress.
            Sql.execute connection tx """
                CREATE TABLE IF NOT EXISTS AutoResumeStarts (
                    StartId TEXT PRIMARY KEY NOT NULL, CoordinatorId TEXT NOT NULL,
                    DeezerAlbumId INTEGER NOT NULL CHECK(DeezerAlbumId > 0), ObservedAtUtc TEXT NOT NULL)""" []
            let insert = "INSERT INTO AutoResumeStarts VALUES($start,$coordinator,$album,$observed) ON CONFLICT(StartId) DO NOTHING"
            let parameters =
                [ "$start", box (startId.ToString("N")); "$coordinator", box coordinator
                  "$album", box album; "$observed", box (Codec.timestamp observedAt) ]
            use command = Sql.command connection tx insert parameters
            let consumed = command.ExecuteNonQuery() = 1
            ct.ThrowIfCancellationRequested()
            transaction.Commit()
            consumed))

    member _.Apply(observations: PlaybackObservation list, ct: CancellationToken) : Result<TrackingResult, StorageError> =
        lock gate (fun () -> Access.protect (fun () ->
            if disposed then raise (StorageException InvalidInput)
            ct.ThrowIfCancellationRequested()
            use connection = Access.connect options path SqliteOpenMode.ReadWrite
            use transaction = connection.BeginTransaction(deferred = false)
            let transaction = Some transaction
            Sql.validate connection transaction
            let before = Sql.loadState connection transaction
            let result = Tracking.applyBatch before observations
            Sql.save connection transaction before result ct.ThrowIfCancellationRequested
            ct.ThrowIfCancellationRequested()
            transaction.Value.Commit()
            result))

    /// Vertical boundary: grouped Sonos snapshot -> verified resolver -> pure tracking -> durable commit.
    member this.ApplySnapshot(resolve: TrackInfo -> Result<ContentIdentity, IdentityIssue>, snapshot: GroupSnapshot, ct: CancellationToken) =
        this.Apply(Observation.fromSnapshot resolve snapshot, ct)

    interface IDisposable with
        member _.Dispose() = lock gate (fun () -> if not disposed then disposed <- true; lease.Dispose())

module Database =
    let defaultOptions = { CommandTimeoutSeconds = 2 }

    let openWriter options value : Result<Writer, StorageError> =
        Access.protect (fun () ->
            let fullPath = Access.path value
            if options.CommandTimeoutSeconds < 1 || options.CommandTimeoutSeconds > 30 then raise (StorageException InvalidInput)
            if not (Directory.Exists(Path.GetDirectoryName fullPath)) then raise (StorageException IoFailure)
            let lease =
                try new FileStream(fullPath + ".writer.lock", FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
                with :? IOException as error when List.contains (error.HResult &&& 0xffff) [ 11; 32; 33 ] ->
                    raise (StorageException WriterAlreadyRunning)
            try
                use connection = Access.connect options fullPath SqliteOpenMode.ReadWriteCreate
                Sql.initialize connection
                new Writer(fullPath, options, lease)
            with _ -> lease.Dispose(); reraise ())

    let readState path = Access.read defaultOptions path Sql.loadState
    let listProgress path = Access.read defaultOptions path Sql.progress

    let albumProgress options path (scope: string) (externalAlbumId: string) : Result<PlaybackEvent option, StorageError> =
        Access.read options path (fun connection transaction ->
            Sql.query connection transaction
                ("SELECT " + Sql.eventColumns + Sql.eventJoins +
                 "JOIN Progress p ON p.EventSequence=e.Sequence AND p.AlbumId=e.AlbumId WHERE a.Scope=$scope AND a.ExternalId=$album")
                [ "$scope", box scope; "$album", box externalAlbumId ] Sql.event
            |> List.tryHead)

    let history path albumId limit =
        if albumId <= 0L || limit < 1 || limit > 1000 then Error InvalidInput
        else Access.read defaultOptions path (fun connection transaction ->
            Sql.query connection transaction ("SELECT " + Sql.eventColumns + Sql.eventJoins + "WHERE e.AlbumId=$album ORDER BY e.Sequence DESC LIMIT $limit")
                [ "$album", box albumId; "$limit", box limit ] Sql.event)

    let assignmentDiagnostics path limit =
        if limit < 1 || limit > 1000 then Error InvalidInput
        else Access.read defaultOptions path (fun connection transaction ->
            Sql.query connection transaction "SELECT Id,CoordinatorId,ObservedAtUtc,Code,DetailsJson FROM AssignmentDiagnostics ORDER BY Id DESC LIMIT $limit"
                [ "$limit", box limit ] (fun reader ->
                    { Id = reader.GetInt64 0; CoordinatorId = reader.GetString 1
                      ObservedAtUtc = reader.GetString 2 |> Codec.parseTimestamp; Code = reader.GetString 3
                      PreviousCoordinators = reader.GetString 4 |> Codec.parseStrings }))

    /// Standalone consistent backup, installed under its final name only after validation.
    let backup source destination =
        Access.protect (fun () ->
            let sourcePath, targetPath = Access.path source, Access.path destination
            if not (File.Exists sourcePath) then raise (StorageException DatabaseMissing)
            if File.Exists targetPath || Directory.Exists targetPath then raise (StorageException DestinationExists)
            let temporary = targetPath + ".partial-" + Guid.NewGuid().ToString("N")
            try
                do
                    use reservation = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                    ()
                do
                    use original = Access.connect defaultOptions sourcePath SqliteOpenMode.ReadOnly
                    Sql.validate original None
                    use copy = Access.connect defaultOptions temporary SqliteOpenMode.ReadWrite
                    original.BackupDatabase copy
                    Sql.validate copy None
                    let integrity = Sql.scalar copy None "PRAGMA integrity_check" [] |> string
                    if integrity <> "ok" then raise (StorageException InvalidDatabase)
                    Sql.scalar copy None "PRAGMA journal_mode=DELETE" [] |> ignore
                try File.Move(temporary, targetPath, false)
                with :? IOException when File.Exists targetPath -> raise (StorageException DestinationExists)
            finally
                if File.Exists temporary then File.Delete temporary)
