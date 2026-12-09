namespace SonosTrack.Storage

open System
open System.Globalization
open System.Text.Json
open SonosTrack
open SonosTrack.Tracking

module internal Codec =
    let invalid () = raise (StorageException InvalidDatabase)
    let quality = function VerifiedExternalId -> "verified-external" | ExplicitAssignment -> "explicit" | UniqueMetadataFallback -> "unique-metadata"
    let parseQuality = function "verified-external" -> VerifiedExternalId | "explicit" -> ExplicitAssignment | "unique-metadata" -> UniqueMetadataFallback | _ -> invalid ()
    let reason = function InitialObservation -> "initial" | TrackChanged -> "track-changed"
    let parseReason = function "initial" -> InitialObservation | "track-changed" -> TrackChanged | _ -> invalid ()
    let continuity = function Established -> "established" | AmbiguousBaseline -> "ambiguous-baseline"
    let parseContinuity = function "established" -> Established | "ambiguous-baseline" -> AmbiguousBaseline | _ -> invalid ()
    let timestamp (value: DateTimeOffset) = value.ToUniversalTime().ToString("O", CultureInfo.InvariantCulture)
    let parseTimestamp value =
        match DateTimeOffset.TryParseExact(value, "O", CultureInfo.InvariantCulture, DateTimeStyles.None) with
        | true, value when value.Offset = TimeSpan.Zero -> value
        | _ -> invalid ()
    let strings (values: string list) = JsonSerializer.Serialize(List.toArray values)
    let parseStrings json =
        let values = JsonSerializer.Deserialize<string array>(json: string)
        if isNull values || values |> Array.exists isNull then invalid ()
        Array.toList values
    let identity scope album track quality evidence =
        ContentIdentity.create scope album track (parseQuality quality) evidence |> Result.defaultWith (fun _ -> invalid ())

    let metadata (value: TrackMetadata option) : obj =
        match value with
        | None -> DBNull.Value
        | Some value ->
            let optional value = value |> Option.map box |> Option.defaultValue null
            let fields = dict [
                "Album", optional value.Album; "Title", optional value.Title; "Artists", box (List.toArray value.Artists)
                "AlbumTrackNumber", optional value.AlbumTrackNumber; "QueuePosition", optional value.QueuePosition
                "SourceKind", box value.Source.Kind; "ServiceName", optional value.Source.ServiceName
            ]
            box (JsonSerializer.Serialize fields)
    let parseMetadata (value: obj) : TrackMetadata option =
        if value = DBNull.Value then None
        else
            use document = JsonDocument.Parse(string value)
            if document.RootElement.ValueKind <> JsonValueKind.Object then invalid ()
            let field name =
                match document.RootElement.TryGetProperty(name: string) with
                | true, property -> property
                | _ -> invalid ()
            let text name =
                let property = field name
                match property.ValueKind with
                | JsonValueKind.Null -> None
                | JsonValueKind.String -> Some(property.GetString())
                | _ -> invalid ()
            let number name =
                let property = field name
                if property.ValueKind = JsonValueKind.Null then None
                elif property.ValueKind = JsonValueKind.Number then Some(property.GetInt32())
                else invalid ()
            let artists = field "Artists"
            if artists.ValueKind <> JsonValueKind.Array then invalid ()
            Some { Album = text "Album"; Title = text "Title"
                   Artists = artists.EnumerateArray() |> Seq.map (fun item ->
                       if item.ValueKind <> JsonValueKind.String then invalid ()
                       item.GetString()) |> Seq.toList
                   AlbumTrackNumber = number "AlbumTrackNumber"; QueuePosition = number "QueuePosition"
                   Source = { Kind = text "SourceKind" |> Option.defaultWith invalid |> SourceResolver.normalizeKind; ServiceName = text "ServiceName" } }
