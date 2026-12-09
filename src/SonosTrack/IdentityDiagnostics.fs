namespace SonosTrack

open System
open System.IO
open System.Security.Cryptography
open System.Text
open System.Text.Json

/// M1 evidence capture, deliberately NOT a provider-specific identity resolver.
/// Serialize an allowlist, never raw snapshots, faults, URLs or DIDL.
module IdentityDiagnostics =
    type TrackEvidence = {
        ItemIdFingerprint: string
        ParentIdFingerprint: string
        UriFingerprint: string
        AlbumFingerprint: string
        TitleFingerprint: string
        ArtistFingerprints: string array
        AlbumTrackNumber: Nullable<int>
        QueuePosition: Nullable<int>
        PositionSeconds: Nullable<float>
        DurationSeconds: Nullable<float>
        SourceKind: string
    }

    type Observation = {
        ObservedAtUtc: DateTimeOffset
        CoordinatorFingerprint: string
        MemberFingerprints: string array
        State: string
        StateError: string
        TrackResult: string
        TrackError: string
        WarningCount: int
        Track: TrackEvidence
    }

    type Report = {
        SchemaVersion: int
        SessionFingerprint: string
        IdentityAssessment: string
        CapturedAtUtc: DateTimeOffset
        DeadlineExceeded: bool
        WarningCount: int
        UnresolvedCount: int
        DeviceErrorCount: int
        Observations: Observation array
    }

    let private nullable value = value |> Option.map Nullable |> Option.defaultValue (Nullable())

    // Error payloads can echo credentials/identifiers. Only serialize the category.
    let private errorCode = function
        | ReadError.Timeout _ -> "timeout"
        | NetworkError _ -> "network"
        | SoapFault _ -> "soap"
        | InvalidResponse _ -> "invalid-response"
        | Unsupported _ -> "unsupported"
        | TopologyUnavailable _ -> "topology-unavailable"

    let private stateCode = function
        | Playing -> "PLAYING"
        | Paused -> "PAUSED_PLAYBACK"
        | Stopped -> "STOPPED"
        | Transitioning -> "TRANSITIONING"
        | NoMedia -> "NO_MEDIA_PRESENT"
        | UnknownState _ -> "UNKNOWN"

    let create (key: byte array) (snapshot: GroupSnapshot) =
        if isNull key || key.Length <> 32 then invalidArg (nameof key) "Expected a 32-byte capture key."
        let fingerprint domain (value: string) =
            HMACSHA256.HashData(key, Encoding.UTF8.GetBytes(domain + "\000" + value))
            |> Convert.ToHexString
        let optional domain = Option.map (fingerprint domain) >> Option.defaultValue null
        let trackEvidence (track: TrackInfo) = {
            // Shared domain preserves equal identifier values across different fields.
            ItemIdFingerprint = optional "identifier" track.DidlItemId
            ParentIdFingerprint = optional "identifier" track.DidlParentId
            UriFingerprint = optional "identifier" track.TrackUri
            AlbumFingerprint = optional "album" track.Album
            TitleFingerprint = optional "title" track.Title
            ArtistFingerprints = track.Artists |> List.map (fingerprint "artist") |> List.toArray
            AlbumTrackNumber = nullable track.AlbumTrackNumber
            QueuePosition = nullable track.QueuePosition
            PositionSeconds = track.Position |> Option.map _.TotalSeconds |> nullable
            DurationSeconds = track.Duration |> Option.map _.TotalSeconds |> nullable
            SourceKind =
                match SourceResolver.normalizeKind track.Source.Kind with
                | "Streaming" | "Radio" | "TV" | "Line-in" | "Local library" as kind -> kind
                | _ -> "Unknown"
        }
        let observations =
            snapshot.Players
            |> List.filter (fun p -> p.Player.Role <> NetworkOnly)
            |> List.groupBy (fun p -> p.CoordinatorId |> Option.defaultValue p.Player.Id)
            |> List.sortBy fst
            |> List.map (fun (id, members) ->
                let representative =
                    members |> List.tryFind (fun p -> p.Player.Id = id)
                    |> Option.defaultWith (fun () -> members |> List.sortBy (fun p -> p.Player.Id) |> List.head)
                { ObservedAtUtc = representative.ObservedAt.ToUniversalTime()
                  CoordinatorFingerprint = optional "player" representative.CoordinatorId
                  MemberFingerprints = members |> List.map (fun p -> fingerprint "player" p.Player.Id) |> List.distinct |> List.sort |> List.toArray
                  State = representative.State |> Result.map stateCode |> Result.defaultValue "UNAVAILABLE"
                  StateError = match representative.State with Error e -> errorCode e | _ -> null
                  TrackResult = match representative.Track with Ok(Some _) -> "present" | Ok None -> "empty" | Error _ -> "error"
                  TrackError = match representative.Track with Error e -> errorCode e | _ -> null
                  WarningCount = members |> List.collect _.Warnings |> List.distinct |> List.length
                  Track = representative.Track |> Result.toOption |> Option.flatten |> Option.map trackEvidence |> Option.defaultValue Unchecked.defaultof<TrackEvidence> })
            |> List.toArray
        { SchemaVersion = 1
          SessionFingerprint = fingerprint "session" "sonos-track-identity-v1"
          IdentityAssessment = "unverified-candidates"
          CapturedAtUtc = snapshot.Inventory.ObservedAt.ToUniversalTime()
          DeadlineExceeded = snapshot.DeadlineExceeded
          WarningCount = snapshot.Warnings.Length + snapshot.Inventory.Warnings.Length
          UnresolvedCount = snapshot.Unresolved.Length
          DeviceErrorCount = snapshot.Inventory.Devices |> List.filter (fun d -> Result.isError d.Player) |> List.length
          Observations = observations }

    let serialize report =
        JsonSerializer.Serialize<Report>(report, JsonSerializerOptions(WriteIndented = true, PropertyNamingPolicy = JsonNamingPolicy.CamelCase))

    /// One directory is one comparison session. Never silently replace an invalid/lost key.
    let save directory snapshot =
        let fullDirectory = Path.GetFullPath directory
        Directory.CreateDirectory fullDirectory |> ignore
        use sessionLock = new FileStream(Path.Combine(fullDirectory, ".capture.lock"), FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None)
        let keyPath = Path.Combine(fullDirectory, ".capture.key")
        let key =
            if File.Exists keyPath then File.ReadAllBytes keyPath
            else
                if Directory.EnumerateFiles(fullDirectory, "identity-*.json") |> Seq.isEmpty |> not then
                    invalidOp "Capture key missing for existing reports; use a new directory."
                let bytes = RandomNumberGenerator.GetBytes 32
                use file = new FileStream(keyPath, FileMode.CreateNew, FileAccess.Write, FileShare.None)
                file.Write bytes
                file.Flush(true)
                bytes
        let json = create key snapshot |> serialize
        let filename = "identity-" + DateTimeOffset.UtcNow.ToString("yyyyMMddTHHmmssfffZ") + "-" + Guid.NewGuid().ToString("N") + ".json"
        let path = Path.Combine(fullDirectory, filename)
        // Do not overwrite existing files; failed writes must not leave a partial capture.
        use file = new FileStream(path, FileMode.CreateNew, FileAccess.Write, FileShare.None)
        try
            let bytes = Encoding.UTF8.GetBytes json
            file.Write bytes
            file.Flush(true)
            path
        with _ ->
            file.Dispose()
            File.Delete path
            reraise ()
