namespace SonosTrack

open System
open System.Collections.Concurrent
open System.Collections.Generic
open System.Net
open System.Net.NetworkInformation
open System.Net.Sockets
open System.Text
open System.Threading
open System.Threading.Tasks

module Discovery =
    let searchTarget = "urn:schemas-upnp-org:device:ZonePlayer:1"

    let searchPacket =
        Encoding.ASCII.GetBytes(
            "M-SEARCH * HTTP/1.1\r\nHOST: 239.255.255.250:1900\r\nMAN: \"ssdp:discover\"\r\nMX: 2\r\nST: "
            + searchTarget + "\r\n\r\n")

    let parseResponse (packet: string) =
        let lines = packet.Replace("\r\n", "\n").Split('\n')
        let status = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries)
        if status.Length < 2 || status[0] <> "HTTP/1.1" || status[1] <> "200" then None
        else
            let headers = Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
            let mutable valid = true
            for line in lines |> Array.skip 1 |> Array.takeWhile (String.IsNullOrWhiteSpace >> not) do
                let separator = line.IndexOf(':')
                if separator <= 0 then valid <- false
                else
                    let key, value = line[..separator - 1].Trim(), line[separator + 1..].Trim()
                    if not (headers.TryAdd(key, value)) && headers[key] <> value then valid <- false
            let get key =
                match headers.TryGetValue key with
                | true, value -> XmlParsing.nonEmpty value
                | _ -> None
            let matchesTarget =
                get "ST" |> Option.exists (fun value -> value.Equals(searchTarget, StringComparison.OrdinalIgnoreCase))
            if not valid || not matchesTarget then None
            else
                get "LOCATION"
                |> Option.bind (XmlParsing.httpUri None)
                |> Option.map (fun uri -> { Location = uri; Usn = get "USN" })

    let deduplicate devices =
        let locations = HashSet<string>(StringComparer.Ordinal)
        let identities = HashSet<string>(StringComparer.OrdinalIgnoreCase)
        devices
        |> Seq.filter (fun device ->
            let freshLocation = locations.Add device.Location.AbsoluteUri
            let freshIdentity = device.Usn |> Option.map identities.Add |> Option.defaultValue true
            freshLocation && freshIdentity)
        |> Seq.toList

    let availableInterfaces () =
        NetworkInterface.GetAllNetworkInterfaces()
        |> Array.filter (fun nic ->
            nic.OperationalStatus = OperationalStatus.Up && nic.SupportsMulticast
            && nic.NetworkInterfaceType <> NetworkInterfaceType.Loopback)
        |> Array.collect (fun nic ->
            nic.GetIPProperties().UnicastAddresses
            |> Seq.map _.Address
            |> Seq.filter (fun ip -> ip.AddressFamily = AddressFamily.InterNetwork && not (IPAddress.IsLoopback ip))
            |> Seq.toArray)
        |> Array.distinct
        |> Array.toList

    // The same transport sends multicast requests and receives unicast replies.
    type Transport = {
        Send: byte array -> CancellationToken -> Task
        Receive: CancellationToken -> Task<string>
        Close: unit -> unit
    }

    let udpTransport (address: IPAddress) =
        let udp = new UdpClient(AddressFamily.InterNetwork)
        try
            udp.Client.Bind(IPEndPoint(address, 0))
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastInterface, address.GetAddressBytes())
            udp.Client.SetSocketOption(SocketOptionLevel.IP, SocketOptionName.MulticastTimeToLive, 4)
            let target = IPEndPoint(IPAddress.Parse "239.255.255.250", 1900)
            { Send = fun bytes ct -> task {
                  let! _ = udp.SendAsync(ReadOnlyMemory<byte>(bytes), target, ct)
                  return ()
              }
              Receive = fun ct -> task {
                  let! response = udp.ReceiveAsync ct
                  return Encoding.UTF8.GetString response.Buffer
              }
              Close = fun () -> udp.Dispose() }
        with _ ->
            udp.Dispose()
            reraise()

    let discoverWith createTransport (addresses: IPAddress list) (window: TimeSpan) (ct: CancellationToken) = task {
        let found = ConcurrentQueue<DiscoveredDevice>()
        let warnings = ConcurrentQueue<string>()
        use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
        deadline.CancelAfter(min window (TimeSpan.FromSeconds 30.0))
        let search address = task {
            try
                let transport = createTransport address
                try
                    let sender = task {
                        try
                            do! transport.Send searchPacket deadline.Token
                            do! Task.Delay(min (TimeSpan.FromTicks(window.Ticks / 2L)) (TimeSpan.FromSeconds 30.0), deadline.Token)
                            do! transport.Send searchPacket deadline.Token
                        with
                        | :? OperationCanceledException -> ()
                        | :? SocketException as ex ->
                            warnings.Enqueue(sprintf "SSDP senden auf %O: %A" address ex.SocketErrorCode)
                    }
                    try
                        while not deadline.IsCancellationRequested do
                            let! packet = transport.Receive deadline.Token
                            parseResponse packet |> Option.iter found.Enqueue
                    with
                    | :? OperationCanceledException -> ()
                    | :? SocketException as ex ->
                        warnings.Enqueue(sprintf "SSDP empfangen auf %O: %A" address ex.SocketErrorCode)
                    do! sender
                finally
                    transport.Close()
            with :? SocketException as ex ->
                warnings.Enqueue(sprintf "SSDP-Interface %O: %A" address ex.SocketErrorCode)
        }
        do! addresses |> List.map search |> Task.WhenAll :> Task
        return { Devices = found |> deduplicate; Warnings = List.ofSeq warnings }
    }

    let discover addresses window ct = discoverWith udpTransport addresses window ct
