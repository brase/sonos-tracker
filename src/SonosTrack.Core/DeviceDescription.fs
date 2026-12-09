namespace SonosTrack

open System
open System.Net.Http
open System.Threading

module DeviceDescription =
    let private deviceNs = System.Xml.Linq.XNamespace.Get "urn:schemas-upnp-org:device-1-0"

    let parse (location: Uri) xml =
        XmlParsing.parse xml
        |> Result.bind (fun document ->
            let root = document.Root
            if isNull root || root.Name <> deviceNs + "root" then
                Error(InvalidResponse "Device Description: Missing the UPnP namespace or root element.")
            else
                let device = root.Element(deviceNs + "device") |> Option.ofObj
                match device with
                | None -> Error(InvalidResponse "Device description: Missing the device element.")
                | Some device ->
                    let read name = XmlParsing.value (deviceNs + name) device
                    match read "UDN", read "deviceType" with
                    | Some udn, Some kind when kind = Discovery.searchTarget && Identity.normalize udn <> "" ->
                        let id = Identity.normalize udn
                        let room, origin =
                            match read "roomName", read "friendlyName" with
                            | Some room, _ -> room, RoomName
                            | _, Some friendly -> friendly, FriendlyName
                            | _ -> id, DeviceId
                        let baseUri =
                            match XmlParsing.value (deviceNs + "URLBase") root with
                            | None -> Some location
                            | Some value -> XmlParsing.httpUri None value
                        match baseUri with
                        | None -> Error(InvalidResponse "Device Description: Invalid URLBase.")
                        | Some baseUri ->
                            let service name =
                                device.Descendants(deviceNs + "service")
                                |> Seq.tryPick (fun element ->
                                    match XmlParsing.value (deviceNs + "serviceType") element,
                                          XmlParsing.value (deviceNs + "controlURL") element with
                                    | Some kind, Some url when kind.StartsWith("urn:schemas-upnp-org:service:" + name + ":", StringComparison.Ordinal) ->
                                        XmlParsing.httpUri (Some baseUri) url
                                        |> Option.map (fun uri -> { ServiceType = kind; ControlUrl = uri })
                                    | _ -> None)
                            Ok { Id = id; RoomName = room; RoomNameOrigin = origin
                                 DescriptionUrl = location; AvTransport = service "AVTransport"
                                 ZoneGroupTopology = service "ZoneGroupTopology"; ParentPlayerId = None
                                 Role = RegularPlayer }
                    | _ -> Error(InvalidResponse "Device Description: Missing a Sonos ZonePlayer or a valid UDN."))

    let load (client: HttpClient) (timeout: TimeSpan) (device: DiscoveredDevice) (ct: CancellationToken) =
        let rec attempt remaining = task {
            use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
            deadline.CancelAfter timeout
            let! result, retryable = task {
                try
                    use! response = client.GetAsync(device.Location, deadline.Token)
                    if not response.IsSuccessStatusCode then
                        let status = int response.StatusCode
                        return Error(NetworkError(sprintf "Device Description: HTTP %d." status)),
                               (status = 408 || status = 429 || status = 502 || status = 503 || status = 504)
                    else
                        let! xml = response.Content.ReadAsStringAsync deadline.Token
                        return parse device.Location xml, false
                with
                | :? OperationCanceledException -> return Error(ReadError.Timeout "Device Description"), true
                | :? HttpRequestException -> return Error(NetworkError "Device Description: HTTP connection failed."), true
            }
            if retryable && remaining > 0 && not ct.IsCancellationRequested then return! attempt (remaining - 1)
            else return result
        }
        attempt 1

    let private readServiceUrls (client: HttpClient) (timeout: TimeSpan) (requests: (string * string) list) (player: SonosPlayer) (ct: CancellationToken) = task {
        try
            use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
            deadline.CancelAfter timeout
            let! xml = client.GetStringAsync(player.DescriptionUrl, deadline.Token)
            let services =
                XmlParsing.parse xml
                |> Result.map (fun document -> document.Descendants(deviceNs + "service") |> Seq.toList)
                |> Result.defaultValue []
            return requests |> List.choose (fun (serviceType, tag) ->
                services |> List.tryPick (fun service ->
                    if XmlParsing.value (deviceNs + "serviceType") service = Some serviceType then
                        XmlParsing.value (deviceNs + tag) service
                        |> Option.bind (XmlParsing.httpUri (Some player.DescriptionUrl))
                        |> Option.filter (fun url -> url.Host = player.DescriptionUrl.Host && url.UserInfo = "")
                        |> Option.map (fun url -> serviceType, url)
                    else None))
        with
        | :? HttpRequestException | :? OperationCanceledException -> return []
    }

    let readService client timeout serviceType player ct = task {
        let! urls = readServiceUrls client timeout [serviceType, "controlURL"] player ct
        return urls |> List.tryHead |> Option.map (fun (kind, url) -> { ServiceType = kind; ControlUrl = url })
    }

    let readEventServices client timeout serviceTypes player ct =
        readServiceUrls client timeout (serviceTypes |> List.map (fun kind -> kind, "eventSubURL")) player ct
