namespace SonosTrack.Storage

open System
open Microsoft.Data.Sqlite
open SonosTrack.Tracking

module internal Sql =
    let applicationId = 1398033201L // STK1
    let schemaVersion = 1L

    let command (connection: SqliteConnection) (transaction: SqliteTransaction option) sql (parameters: (string * obj) list) =
        let result = connection.CreateCommand()
        result.CommandText <- sql
        result.Transaction <- transaction |> Option.toObj
        for key, value in parameters do result.Parameters.AddWithValue(key, value) |> ignore
        result
    let execute connection transaction sql parameters =
        use cmd = command connection transaction sql parameters
        cmd.ExecuteNonQuery() |> ignore
    let scalar connection transaction sql parameters =
        use cmd = command connection transaction sql parameters
        cmd.ExecuteScalar()
    let query connection transaction sql parameters map =
        use cmd = command connection transaction sql parameters
        use reader = cmd.ExecuteReader()
        let rows = ResizeArray<_>()
        while reader.Read() do rows.Add(map reader)
        List.ofSeq rows

    let schema = """
CREATE TABLE SchemaVersion (Version INTEGER PRIMARY KEY CHECK(Version > 0));
INSERT INTO SchemaVersion VALUES(1);
CREATE TABLE StoreState (
    Singleton INTEGER PRIMARY KEY CHECK(Singleton = 1),
    NextSequence INTEGER NOT NULL CHECK(NextSequence > 0),
    NextStreamSequence INTEGER NOT NULL CHECK(NextStreamSequence > 0));
INSERT INTO StoreState VALUES(1, 1, 1);
CREATE TABLE Albums (
    Id INTEGER PRIMARY KEY, Scope TEXT NOT NULL, ExternalId TEXT NOT NULL,
    Name TEXT, IdentityQuality TEXT NOT NULL, Evidence TEXT NOT NULL,
    UNIQUE(Scope, ExternalId));
CREATE TABLE Tracks (
    Id INTEGER PRIMARY KEY, AlbumId INTEGER NOT NULL REFERENCES Albums(Id),
    ExternalId TEXT NOT NULL, Name TEXT, AlbumTrackNumber INTEGER, ArtistsJson TEXT,
    UNIQUE(AlbumId, ExternalId), UNIQUE(Id, AlbumId));
CREATE TABLE PlaybackEvents (
    Sequence INTEGER PRIMARY KEY CHECK(Sequence > 0), AlbumId INTEGER NOT NULL REFERENCES Albums(Id),
    TrackId INTEGER NOT NULL, StreamId TEXT NOT NULL, CoordinatorId TEXT NOT NULL,
    ObservedAtUtc TEXT NOT NULL, IdentityQuality TEXT NOT NULL, Evidence TEXT NOT NULL,
    RoomsJson TEXT NOT NULL, MetadataJson TEXT, Reason TEXT NOT NULL CHECK(Reason IN ('initial','track-changed')),
    FOREIGN KEY(TrackId, AlbumId) REFERENCES Tracks(Id, AlbumId), UNIQUE(Sequence, AlbumId));
CREATE INDEX IX_Events_Album_Sequence ON PlaybackEvents(AlbumId, Sequence DESC);
CREATE TABLE Progress (
    AlbumId INTEGER PRIMARY KEY REFERENCES Albums(Id), EventSequence INTEGER NOT NULL,
    FOREIGN KEY(EventSequence, AlbumId) REFERENCES PlaybackEvents(Sequence, AlbumId));
CREATE TABLE StreamState (
    CoordinatorId TEXT PRIMARY KEY, StreamId TEXT NOT NULL UNIQUE,
    AlbumId INTEGER NOT NULL REFERENCES Albums(Id), TrackId INTEGER NOT NULL,
    IdentityQuality TEXT NOT NULL, Evidence TEXT NOT NULL, MemberIdsJson TEXT NOT NULL,
    LastSeenUtc TEXT NOT NULL, Continuity TEXT NOT NULL CHECK(Continuity IN ('established','ambiguous-baseline')),
    FOREIGN KEY(TrackId, AlbumId) REFERENCES Tracks(Id, AlbumId));
CREATE TABLE AssignmentDiagnostics (
    Id INTEGER PRIMARY KEY, CoordinatorId TEXT NOT NULL, ObservedAtUtc TEXT NOT NULL,
    Code TEXT NOT NULL CHECK(Code IN ('ambiguous-assignment','reassigned')), DetailsJson TEXT NOT NULL,
    UNIQUE(CoordinatorId, ObservedAtUtc, Code, DetailsJson));
PRAGMA application_id = 1398033201;
PRAGMA user_version = 1;
"""

    let validate connection transaction =
        let app = scalar connection transaction "PRAGMA application_id" [] |> Convert.ToInt64
        if app <> applicationId then raise (StorageException InvalidDatabase)
        let version = scalar connection transaction "PRAGMA user_version" [] |> Convert.ToInt64
        if version <> schemaVersion then raise (StorageException(UnsupportedSchema version))
        let recorded = scalar connection transaction "SELECT MAX(Version) FROM SchemaVersion" []
        if recorded = DBNull.Value || Convert.ToInt64 recorded <> version then Codec.invalid ()

    let initialize connection =
        let app = scalar connection None "PRAGMA application_id" [] |> Convert.ToInt64
        let version = scalar connection None "PRAGMA user_version" [] |> Convert.ToInt64
        let tables = scalar connection None "SELECT COUNT(*) FROM sqlite_schema WHERE name NOT LIKE 'sqlite_%'" [] |> Convert.ToInt64
        let fresh = app = 0L && version = 0L && tables = 0L
        if not fresh then validate connection None
        let journal = scalar connection None "PRAGMA journal_mode=WAL" [] |> string
        if not (String.Equals(journal, "wal", StringComparison.OrdinalIgnoreCase)) then Codec.invalid ()
        execute connection None "PRAGMA synchronous=FULL" []
        use transaction = connection.BeginTransaction(deferred = false)
        if fresh then execute connection (Some transaction) schema []
        validate connection (Some transaction)
        transaction.Commit()

    let eventColumns = "e.Sequence,e.StreamId,e.CoordinatorId,e.ObservedAtUtc,e.RoomsJson,e.MetadataJson,e.Reason,a.Scope,a.ExternalId,t.ExternalId,e.IdentityQuality,e.Evidence,e.AlbumId,e.TrackId"
    let eventJoins = " FROM PlaybackEvents e JOIN Albums a ON a.Id=e.AlbumId JOIN Tracks t ON t.Id=e.TrackId AND t.AlbumId=e.AlbumId "
    let event (reader: SqliteDataReader) : PlaybackEvent =
        { Sequence = reader.GetInt64 0; StreamId = reader.GetString 1; CoordinatorId = reader.GetString 2
          ObservedAtUtc = reader.GetString 3 |> Codec.parseTimestamp
          Rooms = reader.GetString 4 |> Codec.parseStrings; Metadata = reader.GetValue 5 |> Codec.parseMetadata
          Reason = reader.GetString 6 |> Codec.parseReason
          Identity = Codec.identity (reader.GetString 7) (reader.GetString 8) (reader.GetString 9) (reader.GetString 10) (reader.GetString 11) }
    let progress connection transaction =
        query connection transaction ("SELECT " + eventColumns + eventJoins + "JOIN Progress p ON p.EventSequence=e.Sequence AND p.AlbumId=e.AlbumId ORDER BY a.Id") []
            (fun reader -> { AlbumId = reader.GetInt64 12; TrackId = reader.GetInt64 13; Event = event reader })
    let loadState connection transaction : TrackingState =
        let counters = query connection transaction "SELECT NextSequence,NextStreamSequence FROM StoreState WHERE Singleton=1" []
                           (fun reader -> reader.GetInt64 0, reader.GetInt64 1)
        let nextSequence, nextStream = match counters with [ row ] -> row | _ -> Codec.invalid ()
        let maximum = scalar connection transaction "SELECT COALESCE(MAX(Sequence),0) FROM PlaybackEvents" [] |> Convert.ToInt64
        if nextSequence <= maximum || nextStream <= 0L then Codec.invalid ()
        let streams =
            query connection transaction """SELECT s.CoordinatorId,s.StreamId,s.MemberIdsJson,s.LastSeenUtc,s.Continuity,
                a.Scope,a.ExternalId,t.ExternalId,s.IdentityQuality,s.Evidence
                FROM StreamState s JOIN Albums a ON a.Id=s.AlbumId JOIN Tracks t ON t.Id=s.TrackId AND t.AlbumId=s.AlbumId""" []
                (fun reader ->
                    let stream =
                        { CoordinatorId = reader.GetString 0; StreamId = reader.GetString 1
                          MemberIds = reader.GetString 2 |> Codec.parseStrings |> Set.ofList
                          LastSeenUtc = reader.GetString 3 |> Codec.parseTimestamp
                          Continuity = reader.GetString 4 |> Codec.parseContinuity
                          LastIdentity = Codec.identity (reader.GetString 5) (reader.GetString 6) (reader.GetString 7) (reader.GetString 8) (reader.GetString 9) }
                    stream.CoordinatorId, stream)
            |> Map.ofList
        { Streams = streams; Progress = progress connection transaction |> List.map (fun row -> ContentIdentity.album row.Event.Identity, row.Event) |> Map.ofList
          NextSequence = nextSequence; NextStreamSequence = nextStream }

    let ensureContent connection transaction identity (metadata: TrackMetadata option) =
        let scope, album = ContentIdentity.album identity |> ContentKey.parts
        let _, track = ContentIdentity.track identity |> ContentKey.parts
        let text value : obj = value |> Option.map box |> Option.defaultValue DBNull.Value
        let albumId =
            scalar connection transaction """INSERT INTO Albums(Scope,ExternalId,Name,IdentityQuality,Evidence) VALUES($scope,$album,$name,$quality,$evidence)
                ON CONFLICT(Scope,ExternalId) DO UPDATE SET Name=COALESCE(excluded.Name,Albums.Name),IdentityQuality=excluded.IdentityQuality,Evidence=excluded.Evidence RETURNING Id"""
                [ "$scope", box scope; "$album", box album; "$name", metadata |> Option.bind _.Album |> text
                  "$quality", identity |> ContentIdentity.quality |> Codec.quality |> box; "$evidence", identity |> ContentIdentity.evidence |> box ] |> Convert.ToInt64
        let trackId =
            scalar connection transaction """INSERT INTO Tracks(AlbumId,ExternalId,Name,AlbumTrackNumber,ArtistsJson) VALUES($album,$track,$name,$number,$artists)
                ON CONFLICT(AlbumId,ExternalId) DO UPDATE SET Name=COALESCE(excluded.Name,Tracks.Name),AlbumTrackNumber=COALESCE(excluded.AlbumTrackNumber,Tracks.AlbumTrackNumber),ArtistsJson=COALESCE(excluded.ArtistsJson,Tracks.ArtistsJson) RETURNING Id"""
                [ "$album", box albumId; "$track", box track; "$name", metadata |> Option.bind _.Title |> text
                  "$number", metadata |> Option.bind _.AlbumTrackNumber |> Option.map box |> Option.defaultValue DBNull.Value
                  "$artists", metadata |> Option.map (_.Artists >> Codec.strings) |> text ] |> Convert.ToInt64
        albumId, trackId

    let save connection transaction (before: TrackingState) (result: TrackingResult) checkCancelled =
        for event in result.Events do
            checkCancelled ()
            let album, track = ensureContent connection transaction event.Identity event.Metadata
            execute connection transaction """INSERT INTO PlaybackEvents(Sequence,AlbumId,TrackId,StreamId,CoordinatorId,ObservedAtUtc,IdentityQuality,Evidence,RoomsJson,MetadataJson,Reason)
                VALUES($sequence,$album,$track,$stream,$coordinator,$time,$quality,$evidence,$rooms,$metadata,$reason)"""
                [ "$sequence", box event.Sequence; "$album", box album; "$track", box track; "$stream", box event.StreamId
                  "$coordinator", box event.CoordinatorId; "$time", Codec.timestamp event.ObservedAtUtc |> box
                  "$quality", ContentIdentity.quality event.Identity |> Codec.quality |> box; "$evidence", ContentIdentity.evidence event.Identity |> box
                  "$rooms", Codec.strings event.Rooms |> box; "$metadata", Codec.metadata event.Metadata; "$reason", Codec.reason event.Reason |> box ]
        // Remove old coordinator keys first so a preserved StreamId can move without violating uniqueness.
        for KeyValue(id, _) in before.Streams do
            if not (Map.containsKey id result.State.Streams) || before.Streams[id].StreamId <> result.State.Streams[id].StreamId then
                execute connection transaction "DELETE FROM StreamState WHERE CoordinatorId=$id" [ "$id", box id ]
        for KeyValue(id, stream) in result.State.Streams do
            checkCancelled ()
            if Map.tryFind id before.Streams <> Some stream then
                let album, track = ensureContent connection transaction stream.LastIdentity None
                execute connection transaction """INSERT INTO StreamState(CoordinatorId,StreamId,AlbumId,TrackId,IdentityQuality,Evidence,MemberIdsJson,LastSeenUtc,Continuity)
                    VALUES($id,$stream,$album,$track,$quality,$evidence,$members,$time,$continuity)
                    ON CONFLICT(CoordinatorId) DO UPDATE SET StreamId=excluded.StreamId,AlbumId=excluded.AlbumId,TrackId=excluded.TrackId,
                    IdentityQuality=excluded.IdentityQuality,Evidence=excluded.Evidence,MemberIdsJson=excluded.MemberIdsJson,LastSeenUtc=excluded.LastSeenUtc,Continuity=excluded.Continuity"""
                    [ "$id", box id; "$stream", box stream.StreamId; "$album", box album; "$track", box track
                      "$quality", ContentIdentity.quality stream.LastIdentity |> Codec.quality |> box; "$evidence", ContentIdentity.evidence stream.LastIdentity |> box
                      "$members", stream.MemberIds |> Set.toList |> Codec.strings |> box; "$time", Codec.timestamp stream.LastSeenUtc |> box
                      "$continuity", Codec.continuity stream.Continuity |> box ]
        for KeyValue(key, event) in result.State.Progress do
            if Map.tryFind key before.Progress <> Some event then
                let scope, album = ContentKey.parts key
                execute connection transaction """INSERT INTO Progress(AlbumId,EventSequence) SELECT Id,$sequence FROM Albums WHERE Scope=$scope AND ExternalId=$album
                    ON CONFLICT(AlbumId) DO UPDATE SET EventSequence=excluded.EventSequence"""
                    [ "$sequence", box event.Sequence; "$scope", box scope; "$album", box album ]
        for diagnostic in result.Diagnostics do
            let assignment =
                match diagnostic with
                | AmbiguousStreamAssignment(id, previous) -> Some(id, "ambiguous-assignment", previous)
                | StreamReassigned(previous, id) -> Some(id, "reassigned", [ previous ])
                | _ -> None
            match assignment with
            | Some(id, code, previous) ->
                execute connection transaction """INSERT INTO AssignmentDiagnostics(CoordinatorId,ObservedAtUtc,Code,DetailsJson) VALUES($id,$time,$code,$details)
                    ON CONFLICT(CoordinatorId,ObservedAtUtc,Code,DetailsJson) DO NOTHING"""
                    [ "$id", box id; "$time", Codec.timestamp result.State.Streams[id].LastSeenUtc |> box
                      "$code", box code; "$details", Codec.strings previous |> box ]
            | None -> ()
        if result.State.NextSequence <> before.NextSequence || result.State.NextStreamSequence <> before.NextStreamSequence then
            execute connection transaction "UPDATE StoreState SET NextSequence=$event,NextStreamSequence=$stream WHERE Singleton=1"
                [ "$event", box result.State.NextSequence; "$stream", box result.State.NextStreamSequence ]
