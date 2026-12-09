// Run from sonos-track after building: dotnet fsi tools/CaptureTopology.fsx <local IPv4> <output.xml>
// Reads SSDP, descriptions and GetZoneGroupState only. Raw responses are never written to disk.
#r "../src/SonosTrack.Core/bin/Debug/net10.0/SonosTrack.Core.dll"

open System
open System.Collections.Generic
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Xml.Linq
open SonosTrack

let arguments = fsi.CommandLineArgs |> Array.skip 1
if arguments.Length <> 2 then failwith "Expected local IPv4 and destination fixture path."
let address = IPAddress.Parse arguments[0]
if not (Discovery.availableInterfaces () |> List.contains address) then failwith "Not an active local multicast IPv4 interface."
if File.Exists arguments[1] then failwith "Destination already exists; choose a new fixture path."

let sanitizeTopology groups (document: XDocument) =
    let ids = Topology.members groups |> List.map _.Id |> List.sort
    let mapping = ids |> List.mapi (fun i id -> id, i + 1) |> Map.ofList
    let index id = Map.find (Identity.normalize id) mapping
    let alias id = sprintf "RINCON_ANON%02d" (index id)
    let groupIds = Dictionary<string, string>()
    let allowed = set [ "ZoneGroupState"; "ZoneGroups"; "ZoneGroup"; "ZoneGroupMember"; "Satellite" ]
    let rec sanitize (source: XElement) : XElement =
        let target = XElement(XName.Get source.Name.LocalName)
        for attribute in source.Attributes() do
            let name, value = attribute.Name.LocalName, attribute.Value
            let replacement =
                match name with
                | "UUID" | "Coordinator" -> Some(alias value)
                | "ID" when source.Name.LocalName = "ZoneGroup" ->
                    if not (groupIds.ContainsKey value) then groupIds[value] <- sprintf "group-%d" (groupIds.Count + 1)
                    Some groupIds[value]
                | "ZoneName" -> Some(sprintf "Raum %d" (index (source.Attribute(XName.Get "UUID").Value)))
                | "Location" ->
                    let number = index (source.Attribute(XName.Get "UUID").Value)
                    Some(sprintf "http://192.0.2.%d:%d/xml/device_description.xml" number (Uri(value).Port))
                | "Invisible" | "IsZoneBridge" when value = "0" || value = "1" -> Some value
                | "ChannelMapSet" | "HTSatChanMapSet" ->
                    value.Split(';') |> Array.map (fun entry ->
                        let parts = entry.Split(':', 2)
                        if parts.Length <> 2 || not (System.Text.RegularExpressions.Regex.IsMatch(parts[1], "^[A-Z,]+$")) then
                            failwith "Unexpected channel map; fixture not saved."
                        alias parts[0] + ":" + parts[1]) |> String.concat ";" |> Some
                | _ -> None
            replacement |> Option.iter (fun text -> target.Add(XAttribute(XName.Get name, text)))
        for child in source.Elements() do
            if Set.contains child.Name.LocalName allowed then target.Add(sanitize child)
        target
    sanitize document.Root

let capture () = task {
    use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 30.0)
    use handler = new HttpClientHandler(UseProxy = false)
    use client = new HttpClient(handler, Timeout = Timeout.InfiniteTimeSpan)
    let timeout = TimeSpan.FromSeconds 3.0
    let! inventory = Snapshot.inventoryWith Discovery.discover (DeviceDescription.load client timeout)
                        [ address ] (TimeSpan.FromSeconds 6.0) deadline.Token
    let players = inventory.Devices |> List.choose (fun d -> d.Player |> Result.toOption)
    let mutable captured = false
    for player in players |> List.sortBy _.Id do
        if not captured then
            match player.ZoneGroupTopology with
            | None -> ()
            | Some endpoint ->
                let! result = SoapClient.invoke client timeout endpoint "GetZoneGroupState" [] deadline.Token
                match result |> Result.toOption |> Option.bind (XmlParsing.value (XName.Get "ZoneGroupState")) with
                | None -> ()
                | Some xml ->
                    match Topology.parse xml, XmlParsing.parse xml with
                    | Ok groups, Ok document ->
                        let sanitized = sanitizeTopology groups document
                        match Topology.parse (sanitized.ToString()) with
                        | Error _ -> failwith "Sanitized topology failed validation; fixture not saved."
                        | Ok safeGroups ->
                            File.WriteAllText(arguments[1], sanitized.ToString())
                            printfn "Saved anonymized topology: %d groups, %d members." safeGroups.Length (Topology.members safeGroups).Length
                            captured <- true
                    | _ -> ()
    if not captured then failwith "No valid topology response received."
}

capture().GetAwaiter().GetResult()
