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
                        for address in addresses do Console.Error.WriteLine("SSDP-Interface: {0}", address)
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
                                        Console.Error.WriteLine("Pseudonymisierte Identitaetsaufnahme gespeichert; Kennungen noch nicht als stabil verifiziert.")
                                        return code
                                    with ex ->
                                        Console.Error.WriteLine("Identitaetsaufnahme konnte nicht gespeichert werden ({0}).", ex.GetType().Name)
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
                                Console.Error.WriteLine("Angeforderter Player nicht gefunden; Geraete-ID aus der Momentaufnahme verwenden.")
                                return 4
                            | Some selected ->
                                let! playback = AvTransport.readPlayer client (TimeSpan.FromSeconds 3.0) selected deadline.Token
                                if interrupted.IsCancellationRequested then return 130
                                else
                                    let code = Output.player Console.Out Console.Error playback
                                    if deadline.IsCancellationRequested && not result.DeadlineExceeded then
                                        Console.Error.WriteLine("Gesamtlaufzeit von 30 Sekunden ueberschritten; Ergebnis unvollstaendig.")
                                    if code = 0 && (inventoryCode <> 0 || deadline.IsCancellationRequested) then return 1
                                    else return code
                }
                Cli.executeWith Discovery.availableInterfaces run Console.Out Console.Error args interrupted.Token
                |> fun operation -> operation.GetAwaiter().GetResult()
            with
            | :? OperationCanceledException when interrupted.IsCancellationRequested -> 130
            | ex ->
                Console.Error.WriteLine("Unerwarteter Fehler ({0}); Abfrage abgebrochen.", ex.GetType().Name)
                4
        finally
            Console.CancelKeyPress.RemoveHandler handler
