namespace SonosTrack

open System
open System.Globalization
open System.Net.Http
open System.Threading
open System.Xml.Linq

module AvTransport =
    let private read name element = XmlParsing.value (XName.Get name) element

    let parseState response =
        match read "CurrentTransportState" response with
        | Some "PLAYING" -> Ok Playing
        | Some "PAUSED_PLAYBACK" -> Ok Paused
        | Some "STOPPED" -> Ok Stopped
        | Some "TRANSITIONING" -> Ok Transitioning
        | Some "NO_MEDIA_PRESENT" -> Ok NoMedia
        | Some raw -> Ok(UnknownState raw)
        | None -> Error(InvalidResponse "GetTransportInfo: CurrentTransportState fehlt.")

    let private parseTime (value: string) =
        let number (value: string) =
            match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, value -> Some value
            | _ -> None
        match value.Split(':') |> Array.map number with
        | [| Some hours; Some minutes; Some seconds |] when minutes < 60L && seconds < 60L ->
            // Decimal arithmetic also handles maliciously large hours without overflow.
            let totalSeconds = decimal hours * 3600M + decimal minutes * 60M + decimal seconds
            if totalSeconds <= decimal Int64.MaxValue / decimal TimeSpan.TicksPerSecond then
                Some(TimeSpan.FromTicks(int64 (totalSeconds * decimal TimeSpan.TicksPerSecond)))
            else None
        | _ -> None

    let parsePosition (response: XElement) =
        if isNull (response.Element(XName.Get "Track")) then
            Error(InvalidResponse "GetPositionInfo: Track fehlt.")
        else
            let queue = read "Track" response |> Option.bind Metadata.positiveNumber
            let uri = read "TrackURI" response
            let position = read "RelTime" response |> Option.bind parseTime
            let duration = read "TrackDuration" response |> Option.bind parseTime
            let metadata, warnings =
                match read "TrackMetaData" response |> Option.defaultValue "" |> Metadata.parse with
                | Ok value -> value, []
                | Error _ -> None, [ "TrackMetaData: ungueltiges DIDL-Lite; Metadaten unvollstaendig." ]
            let hasTime = [ position; duration ] |> List.exists (Option.exists (fun time -> time > TimeSpan.Zero))
            if metadata.IsNone && queue.IsNone && uri.IsNone && not hasTime && warnings.IsEmpty then Ok(None, [])
            else
                let track = { Option.defaultValue Metadata.emptyTrack metadata with
                                QueuePosition = queue; TrackUri = uri; Position = position; Duration = duration
                                Source = SourceResolver.resolve uri }
                Ok(Some track, warnings)

    let readPlayer (client: HttpClient) timeout (player: SonosPlayer) (ct: CancellationToken) = task {
        let observedAt = DateTimeOffset.Now
        match player.AvTransport with
        | None ->
            return { Player = player; CoordinatorId = None; Grouping = DirectDiagnostic; ObservedAt = observedAt
                     State = Error(Unsupported "AVTransport"); Track = Error(Unsupported "AVTransport"); Warnings = [] }
        | Some endpoint ->
            let invoke action = SoapClient.invoke client timeout endpoint action [ "InstanceID", "0" ] ct
            let! transport = invoke "GetTransportInfo"
            let state = transport |> Result.bind parseState
            let! position = invoke "GetPositionInfo"
            let track, warnings =
                match position |> Result.bind parsePosition with
                | Ok(track, warnings) -> Ok track, warnings
                | Error error -> Error error, []
            return { Player = player; CoordinatorId = None; Grouping = DirectDiagnostic; ObservedAt = observedAt
                     State = state; Track = track; Warnings = warnings }
    }

    let readMediaUri client timeout endpoint ct = task {
        let! result = SoapClient.invoke client timeout endpoint "GetMediaInfo" [ "InstanceID", "0" ] ct
        return result |> Result.bind (fun response ->
            match read "CurrentURI" response with
            | Some uri -> Ok uri
            | None -> Error(Unsupported "Keine aktive Transport-URI."))
    }

    let seekTrack client timeout endpoint (position: int) ct = task {
        let! result = SoapClient.invokeOnce client timeout endpoint "Seek"
                          [ "InstanceID", "0"; "Unit", "TRACK_NR"; "Target", position.ToString(CultureInfo.InvariantCulture) ] ct
        return Result.map ignore result
    }

    let play client timeout endpoint ct = task {
        let! result = SoapClient.invokeOnce client timeout endpoint "Play" [ "InstanceID", "0"; "Speed", "1" ] ct
        return Result.map ignore result
    }
