namespace SonosTrack.Capture

open System
open System.Collections.Generic
open System.IO
open System.Net.Http
open System.Text.Json
open System.Threading
open System.Xml.Linq
open SonosTrack
open SonosTrack.Identity

type CacheFile = { SchemaVersion: int; Tracks: CatalogTrack array }

module CatalogCache =
    let load path =
        let records = Dictionary<int64, CatalogTrack>()
        try
            use stream = File.OpenRead path
            let saved = JsonSerializer.Deserialize<CacheFile>(stream)
            if isNull (box saved) || saved.SchemaVersion <> 1 || isNull saved.Tracks then invalidOp "Invalid catalog cache."
            for record in saved.Tracks do
                if isNull (box record) || not (Deezer.validRecord record) || records.ContainsKey record.TrackId then
                    invalidOp "Invalid catalog cache."
                records.Add(record.TrackId, record)
        with :? FileNotFoundException -> ()
        records

    let write path (records: CatalogTrack seq) =
        let temporary = path + ".partial-" + Guid.NewGuid().ToString("N")
        let data = { SchemaVersion = 1; Tracks = records |> Seq.sortBy _.TrackId |> Seq.toArray }
        try
            use file = new FileStream(temporary, FileMode.CreateNew, FileAccess.Write, FileShare.None)
            JsonSerializer.Serialize(file, data, JsonSerializerOptions(WriteIndented = true))
            file.Flush true
            file.Dispose()
            File.Move(temporary, path, true)
        finally
            if File.Exists temporary then File.Delete temporary

    let save path (records: Dictionary<int64, CatalogTrack>) = write path records.Values

module MusicServices =
    let private endpoint (description: Uri) xml =
        let value name (element: XElement) =
            element.Elements() |> Seq.tryFind (fun item -> item.Name.LocalName = name) |> Option.map _.Value
        let serviceType = "urn:schemas-upnp-org:service:MusicServices:1"
        XmlParsing.parse xml
        |> Result.toOption
        |> Option.bind (fun document ->
            document.Descendants()
            |> Seq.tryFind (fun item -> item.Name.LocalName = "service" && value "serviceType" item = Some serviceType))
        |> Option.bind (value "controlURL")
        |> Option.bind (fun control ->
            let url = Uri(description, control)
            // A device description cannot redirect the request to another host.
            if url.Host = description.Host && url.UserInfo = "" && (url.Scheme = "http" || url.Scheme = "https") then
                Some { ServiceType = serviceType; ControlUrl = url }
            else None)

    let read (client: HttpClient) (timeout: TimeSpan) (player: SonosPlayer) (ct: CancellationToken) = task {
        try
            use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
            deadline.CancelAfter timeout
            let! xml = client.GetStringAsync(player.DescriptionUrl, deadline.Token)
            match endpoint player.DescriptionUrl xml with
            | None -> return Set.empty
            | Some control ->
                let! response = SoapClient.invoke client timeout control "ListAvailableServices" [] ct
                return response |> Result.map Deezer.serviceIds |> Result.defaultValue Set.empty
        with
        | :? HttpRequestException | :? OperationCanceledException | :? UriFormatException -> return Set.empty
    }
