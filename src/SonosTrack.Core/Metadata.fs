namespace SonosTrack

open System
open System.Globalization
open System.Xml.Linq

module Metadata =
    let private didl = XNamespace.Get "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/"
    let private dc = XNamespace.Get "http://purl.org/dc/elements/1.1/"
    let private upnp = XNamespace.Get "urn:schemas-upnp-org:metadata-1-0/upnp/"

    let positiveNumber (value: string) =
        match Int32.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, number when number > 0 -> Some number
        | _ -> None

    let emptyTrack = {
        Album = None; AlbumTrackNumber = None; QueuePosition = None; Title = None; Artists = []
        Source = SourceResolver.unknown; TrackUri = None; Position = None; Duration = None
        DidlItemId = None; DidlParentId = None
    }

    /// The SOAP XML reader has already unescaped TrackMetaData once.
    let parse xml =
        match XmlParsing.nonEmpty xml with
        | None -> Ok None
        | Some xml ->
            XmlParsing.parse xml
            |> Result.bind (fun document ->
                let root = document.Root
                if isNull root || root.Name <> didl + "DIDL-Lite" then
                    Error(InvalidResponse "TrackMetaData: Missing the DIDL-Lite namespace or root element.")
                else
                    let items = root.Elements(didl + "item") |> Seq.toList
                    match items with
                    | [] when not (root.HasElements) -> Ok None
                    | [ item ] ->
                        let attribute name =
                            item.Attribute(XName.Get name)
                            |> Option.ofObj
                            |> Option.bind (fun attribute -> XmlParsing.nonEmpty attribute.Value)
                        let values name = item.Elements(name) |> Seq.choose (fun e -> XmlParsing.nonEmpty e.Value) |> Seq.distinct |> Seq.toList
                        let artists =
                            match values (upnp + "artist") with
                            | [] -> values (dc + "creator")
                            | artists -> artists
                        Ok(Some { emptyTrack with
                                    Title = XmlParsing.value (dc + "title") item
                                    DidlItemId = attribute "id"
                                    DidlParentId = attribute "parentID"
                                    Album = XmlParsing.value (upnp + "album") item
                                    AlbumTrackNumber = XmlParsing.value (upnp + "originalTrackNumber") item |> Option.bind positiveNumber
                                    Artists = artists })
                    | _ -> Error(InvalidResponse "TrackMetaData: Expected exactly one DIDL-Lite item."))
