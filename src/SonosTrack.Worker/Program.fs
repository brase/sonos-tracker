namespace SonosTrack.Worker

open System
open System.Diagnostics
open System.IO
open System.Net.NetworkInformation
open System.Text.Json
open System.Threading
open System.Threading.Tasks
open Microsoft.Extensions.DependencyInjection
open Microsoft.Extensions.Hosting
open Microsoft.Extensions.Logging
open SonosTrack
open SonosTrack.Capture
open SonosTrack.Storage

type CaptureService(lifetime: IHostApplicationLifetime, config: Configuration, completed: TaskCompletionSource<int>) =
    inherit BackgroundService()

    override _.ExecuteAsync(stoppingToken) = task {
        let clock = TimeProvider.System
        let getAdapter () =
            try Adapters.list () |> Adapters.find config.AdapterId |> Adapters.address
            with :? NetworkInformationException -> Error "adapter_unavailable"
        let openSession () =
            Session.openLive { CommandTimeoutSeconds = config.SqliteTimeout }
                config.Database config.Catalog clock (Some config.Backoff)
        use stop = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, lifetime.ApplicationStopping)
        let! exitCode = Worker.run clock config getAdapter openSession stop.Token
        completed.TrySetResult exitCode |> ignore
        lifetime.StopApplication()
    }

module Program =
    let private run config = task {
        let builder = Host.CreateApplicationBuilder(HostApplicationBuilderSettings(DisableDefaults = true))
        builder.Services.AddOptions<HostOptions>().Configure(fun options -> options.ShutdownTimeout <- config.Shutdown) |> ignore
        builder.Logging.ClearProviders() |> ignore
        let completed = TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously)
        builder.Services.AddSingleton(config) |> ignore
        builder.Services.AddSingleton(completed) |> ignore
        builder.Services.AddHostedService<CaptureService>() |> ignore
        use host = builder.Build()
        do! host.StartAsync()
        do! host.WaitForShutdownAsync()
        if completed.Task.IsCompletedSuccessfully then return completed.Task.Result
        else
            Console.Error.WriteLine "shutdown_budget_exceeded"
            return 4
    }

    let private interfaces () =
        let adapters =
            Adapters.list ()
            |> Array.filter (fun adapter -> not (Array.isEmpty adapter.Addresses))
            |> Array.map (fun adapter ->
                {| id = adapter.Id; name = adapter.Name; active = adapter.Active
                   ipv4 = adapter.Addresses |> Array.map string |})
        Console.WriteLine(JsonSerializer.Serialize(adapters, JsonSerializerOptions(WriteIndented = true)))
        0

    let private invalid (message: string) =
        Console.Error.WriteLine message
        2

    let private help () =
        Console.WriteLine "sonos-worker interfaces | (validate | run | status) --config DATEI"
        Console.WriteLine "sonos-worker (resume | resume-check) --config DATEI --player GERÄTE-ID --album DEEZER-ALBUM-ID [--debug]"

    let private resume checkOnly path (player: string) album debug =
        let timer = Stopwatch.StartNew()
        let trace message =
            if debug then
                try Console.Error.WriteLine($"[resume +{timer.Elapsed.TotalSeconds:F2}s] {message}")
                with :? IOException | :? ObjectDisposedException -> ()
        match Configuration.load path, Resume.parseId album with
        | Error message, _ -> invalid message
        | _, None -> invalid "Eine positive Deezer-Album-ID wird benötigt."
        | Ok _, Some _ when String.IsNullOrWhiteSpace player || Identity.normalize player = "" ->
            invalid "Eine Sonos-Geräte-ID wird benötigt."
        | Ok config, Some albumId ->
            match Configuration.validateAdapter config (Adapters.list ()) with
            | Error message -> invalid message
            | Ok (Error _) -> Console.Error.WriteLine "Der gewählte LAN-Adapter ist zurzeit nicht verfügbar."; 4
            | Ok (Ok address) ->
                let mode = if checkOnly then "rein lesend" else "Fortsetzen"
                trace $"Modus: {mode}. LAN-Adapter bereit. Zeitbudget: {config.CaptureBudget.TotalSeconds}s."
                use stop = new CancellationTokenSource(config.CaptureBudget)
                let cancel = ConsoleCancelEventHandler(fun _ args -> args.Cancel <- true; stop.Cancel())
                Console.CancelKeyPress.AddHandler cancel
                try
                    let result = Resume.run trace config address (Identity.normalize player) albumId checkOnly stop.Token
                    trace $"Ergebnis: {result.Status}. Seek-Versuche: {result.SeekAttempts}. Play-Versuche: {result.PlayAttempts}. {result.Message}"
                    Console.WriteLine(JsonSerializer.Serialize(result, Configuration.json))
                    match result.Status with
                    | "resumed" | "ready" | "already_selected" -> 0
                    | "busy" -> 3
                    | "uncertain" -> 6
                    | _ -> 4
                finally Console.CancelKeyPress.RemoveHandler cancel

    [<EntryPoint>]
    let main args =
        try
            match args with
            | [| "interfaces" |] -> interfaces ()
            | [| "--help" |] | [| "-h" |] -> help (); 0
            | [| ("resume" | "resume-check") as command; "--config"; path; "--player"; player; "--album"; album |] ->
                resume (command = "resume-check") path player album false
            | [| ("resume" | "resume-check") as command; "--config"; path; "--player"; player; "--album"; album; "--debug" |] ->
                resume (command = "resume-check") path player album true
            | [| ("validate" | "run" | "status") as command; "--config"; path |] ->
                match Configuration.load path with
                | Error message -> invalid message
                | Ok config when command = "status" ->
                    match Status.show TimeProvider.System config with
                    | Ok result -> Console.WriteLine result; 0
                    | Error message -> Console.Error.WriteLine message; 4
                | Ok config ->
                    match Configuration.validateAdapter config (Adapters.list ()) with
                    | Error message -> invalid message
                    | Ok outcome when command = "validate" ->
                        match outcome with
                        | Ok address -> Console.WriteLine("Konfiguration gültig. Aktuelle IPv4-Adresse: " + string address)
                        | Error _ -> Console.WriteLine "Konfiguration gültig. Der gewählte Adapter ist zurzeit nicht verfügbar."
                        0
                    | Ok _ -> (run config).GetAwaiter().GetResult()
            | _ -> help (); 2
        with
        | :? NetworkInformationException -> Console.Error.WriteLine "adapter_enumeration_failed"; 5
        | _ -> Console.Error.WriteLine "worker_unexpected"; 5
