namespace SonosTrack

open System
open System.Net.Http
open System.Threading

module Program =
    [<EntryPoint>]
    let main args =
        use interrupted = new CancellationTokenSource()
        let handler = ConsoleCancelEventHandler(fun _ event ->
            event.Cancel <- true
            interrupted.Cancel())
        Console.CancelKeyPress.AddHandler handler
        try
            try
                let run (options: Cli.Options) (addresses: System.Net.IPAddress list) (ct: CancellationToken) = task {
                    use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
                    deadline.CancelAfter(TimeSpan.FromSeconds 30.0)
                    use handler = new HttpClientHandler(UseProxy = false)
                    use client = new HttpClient(handler, Timeout = System.Threading.Timeout.InfiniteTimeSpan)
                    if options.Verbose then
                        for address in addresses do Console.Error.WriteLine("SSDP interface: {0}", address)
                    let! result =
                        Snapshot.inventoryWith Discovery.discover (DeviceDescription.load client (TimeSpan.FromSeconds 3.0))
                            addresses options.DiscoveryTimeout deadline.Token
                    if interrupted.IsCancellationRequested then return 130
                    else
                        match options.PlayerId with
                        | None ->
                            let! playback = Snapshot.groupsWith
                                                (Topology.read client (TimeSpan.FromSeconds 3.0))
                                                (DeviceDescription.load client (TimeSpan.FromSeconds 3.0))
                                                (AvTransport.readPlayer client (TimeSpan.FromSeconds 3.0)) result deadline.Token
                            if interrupted.IsCancellationRequested then return 130
                            else
                                let code = Output.groups Console.Out Console.Error options.Verbose playback
                                match options.IdentityReportDirectory with
                                | None -> return code
                                | Some directory ->
                                    try
                                        IdentityDiagnostics.save directory playback |> ignore
                                        Console.Error.WriteLine("Saved the pseudonymized identity report. The identifiers are unverified.")
                                        return code
                                    with ex ->
                                        Console.Error.WriteLine("Could not save the identity report ({0}).", ex.GetType().Name)
                                        return 4
                        | Some id ->
                            let inventoryCode = Output.inventory System.IO.TextWriter.Null Console.Error options.Verbose result
                            let selected =
                                result.Devices |> List.tryPick (fun device ->
                                    match device.Player with
                                    | Ok player when player.Id = id -> Some player
                                    | _ -> None)
                            match selected with
                            | None ->
                                Console.Error.WriteLine("The requested player was not found. Use a device ID from the playback snapshot.")
                                return 4
                            | Some selected ->
                                let! playback = AvTransport.readPlayer client (TimeSpan.FromSeconds 3.0) selected deadline.Token
                                if interrupted.IsCancellationRequested then return 130
                                else
                                    let code = Output.player Console.Out Console.Error playback
                                    if deadline.IsCancellationRequested && not result.DeadlineExceeded then
                                        Console.Error.WriteLine("The 30-second query deadline expired. Results are incomplete.")
                                    if code = 0 && (inventoryCode <> 0 || deadline.IsCancellationRequested) then return 1
                                    else return code
                }
                Cli.executeWith Discovery.availableInterfaces run Console.Out Console.Error args interrupted.Token
                |> fun operation -> operation.GetAwaiter().GetResult()
            with
            | :? OperationCanceledException when interrupted.IsCancellationRequested -> 130
            | ex ->
                Console.Error.WriteLine("An unexpected error ended the query ({0}).", ex.GetType().Name)
                4
        finally
            Console.CancelKeyPress.RemoveHandler handler
