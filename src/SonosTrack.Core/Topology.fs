namespace SonosTrack

open System.Net.Http
open System.Threading
open System.Xml.Linq

module Topology =
    let private attribute name (element: XElement) =
        element.Attribute(XName.Get name) |> Option.ofObj |> Option.bind (fun a -> XmlParsing.nonEmpty a.Value)

    let private identity name element = attribute name element |> Option.map Identity.normalize |> Option.filter ((<>) "")

    let private channels name element =
        attribute name element
        |> Option.map (fun value ->
            value.Split(';') |> Array.choose (fun entry ->
                match entry.Split(':', 2) with
                | [| id; channel |] when Identity.normalize id <> "" && channel.Trim() <> "" ->
                    Some(Identity.normalize id, channel.Trim())
                | _ -> None) |> Map.ofArray)
        |> Option.defaultValue Map.empty

    /// The inner ZoneGroupState is decoded by SOAP once, then parsed as XML.
    let parse xml =
        XmlParsing.parse xml
        |> Result.bind (fun document ->
            let root = document.Root
            if isNull root || (root.Name <> XName.Get "ZoneGroupState" && root.Name <> XName.Get "ZoneGroups") then
                Error(InvalidResponse "GetZoneGroupState: ZoneGroupState/ZoneGroups fehlt.")
            else
                let container = root.Element(XName.Get "ZoneGroups") |> Option.ofObj |> Option.defaultValue root
                let mutable invalid = false
                let groups =
                    container.Elements(XName.Get "ZoneGroup") |> Seq.choose (fun group ->
                        match attribute "ID" group, identity "Coordinator" group with
                        | Some id, Some coordinator ->
                            let elements = group.Elements(XName.Get "ZoneGroupMember") |> Seq.toList
                            let bonds =
                                elements |> List.collect (fun element ->
                                    // Only a visible primary establishes parentage. Invisible does not by itself mean satellite.
                                    match identity "UUID" element with
                                    | Some parent when attribute "Invisible" element <> Some "1" ->
                                        [ channels "ChannelMapSet" element; channels "HTSatChanMapSet" element ]
                                        |> List.collect (Map.toList >> List.choose (fun (child, channel) ->
                                            if child = parent then None else Some(child, (parent, Some channel))))
                                    | _ -> []) |> Map.ofList
                            let memberOf parent (element: XElement) =
                                match identity "UUID" element with
                                | None -> invalid <- true; None
                                | Some memberId ->
                                    let bond =
                                        match parent with
                                        | Some parentId ->
                                            let channel = Map.tryFind memberId bonds |> Option.bind (snd)
                                            Some(parentId, channel)
                                        | None -> Map.tryFind memberId bonds
                                    let role =
                                        if attribute "IsZoneBridge" element = Some "1" then NetworkOnly
                                        elif bond.IsSome then BondedComponent(snd bond.Value)
                                        elif attribute "Invisible" element = Some "1" then InvisiblePlayer
                                        else RegularPlayer
                                    Some { Id = memberId; RoomName = attribute "ZoneName" element
                                           Location = attribute "Location" element |> Option.bind (XmlParsing.httpUri None)
                                           ParentPlayerId = bond |> Option.map fst; Role = role }
                            let members =
                                elements |> List.collect (fun element ->
                                    let main = memberOf None element |> Option.toList
                                    let satellites =
                                        element.Elements(XName.Get "Satellite")
                                        |> Seq.choose (memberOf (identity "UUID" element)) |> Seq.toList
                                    main @ satellites)
                            if members.IsEmpty then invalid <- true
                            Some { Id = id; CoordinatorId = coordinator; Members = members }
                        | _ -> invalid <- true; None) |> Seq.toList
                let ids = groups |> List.collect (fun g -> g.Members |> List.map _.Id)
                if invalid || groups.IsEmpty || (ids |> List.distinct |> List.length) <> ids.Length
                   || (groups |> List.distinctBy _.Id |> List.length) <> groups.Length then
                    Error(InvalidResponse "GetZoneGroupState: leere, unvollstaendige oder widerspruechliche Gruppenzuordnung.")
                else Ok groups)

    let read (client: HttpClient) timeout (player: SonosPlayer) (ct: CancellationToken) = task {
        match player.ZoneGroupTopology with
        | None -> return Error(Unsupported "ZoneGroupTopology")
        | Some endpoint ->
            let! response = SoapClient.invoke client timeout endpoint "GetZoneGroupState" [] ct
            return response |> Result.bind (fun response ->
                match XmlParsing.value (XName.Get "ZoneGroupState") response with
                | Some xml -> parse xml
                | None -> Error(InvalidResponse "GetZoneGroupState: inneres XML fehlt."))
    }

    let members (groups: PlaybackGroup list) = groups |> List.collect _.Members

    /// Ignore XML ordering and transient attributes such as BootSeq; compare routing and component identity.
    let fingerprint (groups: PlaybackGroup list) =
        groups |> List.map (fun group ->
            group.Id, group.CoordinatorId,
            (group.Members |> List.map (fun m -> m.Id, m.ParentPlayerId, m.Role, m.Location |> Option.map string) |> List.sort))
        |> List.sort
