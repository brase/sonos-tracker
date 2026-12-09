namespace SonosTrack

open System
open System.Globalization
open System.Net.Http
open System.Xml.Linq

type QueueEntry = { Position: int; Resources: string list }
type LocalQueue = { UpdateId: uint32; Entries: QueueEntry list }

module Queue =
    let private pageSize = 100
    let private maxEntries = 10000
    let private didl = XNamespace.Get "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/"
    let private error = Error(InvalidResponse "Browse Q:0: Warteschlange unvollständig, mehrdeutig oder zu groß.")
    let private format (value: int) = value.ToString(CultureInfo.InvariantCulture)

    let private parsePage start (response: XElement) =
        let read name = XmlParsing.value (XName.Get name) response
        let number name =
            match UInt32.TryParse(read name |> Option.defaultValue "", NumberStyles.None, CultureInfo.InvariantCulture) with
            | true, value -> Some value
            | _ -> None
        match number "NumberReturned", number "TotalMatches", number "UpdateID" with
        | Some count, Some total, Some update when count <= uint32 pageSize && total <= uint32 maxEntries
                                                   && start + int count <= int total ->
            let items =
                match read "Result" with
                | None when count = 0u -> Some []
                | None -> None
                | Some xml ->
                    XmlParsing.parse xml |> Result.toOption |> Option.bind (fun document ->
                        let root = document.Root
                        if isNull root || root.Name <> didl + "DIDL-Lite" then None
                        else Some(root.Elements() |> Seq.toList))
            match items with
            | Some items when items.Length = int count && (count > 0u || start = int total) ->
                let entries =
                    items |> List.mapi (fun index item ->
                        let position = start + index + 1
                        let id = item.Attribute(XName.Get "id")
                        if item.Name <> didl + "item" || isNull id || id.Value <> "Q:0/" + format position then None
                        else
                            Some { Position = position
                                   Resources = item.Elements(didl + "res") |> Seq.choose (fun resource -> XmlParsing.nonEmpty resource.Value) |> Seq.toList })
                if entries |> List.exists Option.isNone then error
                else Ok(update, int total, List.choose id entries)
            | _ -> error
        | _ -> error

    let read (client: HttpClient) timeout endpoint ct =
        let rec pages start expected collected = task {
            let! response =
                SoapClient.invoke client timeout endpoint "Browse"
                    [ "ObjectID", "Q:0"; "BrowseFlag", "BrowseDirectChildren"; "Filter", "*"
                      "StartingIndex", format start; "RequestedCount", format pageSize; "SortCriteria", "" ] ct
            match response |> Result.bind (parsePage start) with
            | Error failed -> return Error failed
            | Ok(update, total, _) when expected |> Option.exists ((<>) (update, total)) -> return error
            | Ok(update, total, entries) ->
                let next = start + entries.Length
                let collected = entries :: collected
                if next = total then return Ok { UpdateId = update; Entries = List.rev collected |> List.concat }
                else return! pages next (Some(update, total)) collected
        }
        pages 0 None []
