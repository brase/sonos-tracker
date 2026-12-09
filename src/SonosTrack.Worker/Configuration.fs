namespace SonosTrack.Worker

open System
open System.IO
open System.Net
open System.Net.NetworkInformation
open System.Net.Sockets
open System.Text.Json
open System.Text.Json.Serialization
open SonosTrack.Capture

type Adapter = { Id: string; Name: string; Active: bool; Addresses: IPAddress array }

module Adapters =
    let list () =
        NetworkInterface.GetAllNetworkInterfaces()
        |> Array.filter (fun nic -> nic.NetworkInterfaceType <> NetworkInterfaceType.Loopback && nic.SupportsMulticast)
        |> Array.map (fun nic ->
            let addresses =
                nic.GetIPProperties().UnicastAddresses
                |> Seq.map _.Address
                |> Seq.filter (fun ip -> ip.AddressFamily = AddressFamily.InterNetwork && not (IPAddress.IsLoopback ip))
                |> Seq.distinct |> Seq.toArray
            { Id = nic.Id; Name = nic.Name; Active = nic.OperationalStatus = OperationalStatus.Up; Addresses = addresses })

    let find id adapters = adapters |> Array.tryFind (fun adapter -> adapter.Id = id)

    let address = function
        | Some { Active = true; Addresses = [|address|] } -> Ok address
        | Some { Active = true; Addresses = addresses } when addresses.Length > 1 -> Error "adapter_ambiguous"
        | _ -> Error "adapter_unavailable"

type WorkerSettings() =
    [<JsonRequired>]
    member val Database = "" with get, set
    [<JsonRequired>]
    member val Catalog = "" with get, set
    [<JsonRequired>]
    member val Status = "" with get, set
    [<JsonRequired>]
    member val LogDirectory = "" with get, set
    [<JsonRequired>]
    member val AdapterId = "" with get, set
    member val PollSeconds = 5 with get, set
    member val DiscoverySeconds = 60 with get, set
    member val DiscoveryWindowSeconds = 6 with get, set
    member val LanTimeoutSeconds = 3 with get, set
    member val CaptureBudgetSeconds = 30 with get, set
    member val BackoffInitialSeconds = 5 with get, set
    member val BackoffMaxSeconds = 60 with get, set
    member val CandidateDelaySeconds = 300 with get, set
    member val SqliteTimeoutSeconds = 2 with get, set
    member val StorageBudgetSeconds = 15 with get, set
    member val ShutdownSeconds = 20 with get, set
    member val HeartbeatSeconds = 60 with get, set
    member val LogSizeBytes = 10L * 1024L * 1024L with get, set
    member val LogFiles = 5 with get, set
    member val LogLevel = "Information" with get, set
    member val AutoResumePlayers : string array = [||] with get, set

type Configuration = {
    Database: string; Catalog: string; Status: string; LogDirectory: string; AdapterId: string
    Poll: TimeSpan; Discovery: TimeSpan; DiscoveryWindow: TimeSpan; LanTimeout: TimeSpan; CaptureBudget: TimeSpan
    Backoff: CatalogPolicy; SqliteTimeout: int; StorageBudget: TimeSpan; Shutdown: TimeSpan; Heartbeat: TimeSpan
    LogSizeBytes: int64; LogFiles: int; Debug: bool; AutoResumePlayers: Set<string>
}

module Configuration =
    let json = JsonSerializerOptions(PropertyNamingPolicy = JsonNamingPolicy.CamelCase)
    let private strictJson =
        JsonSerializerOptions(json, UnmappedMemberHandling = JsonUnmappedMemberHandling.Disallow)
    let seconds (value: int) = TimeSpan.FromSeconds(float value)

    let private normalizePaths (configPath: string) (settings: WorkerSettings) =
        let invalid () = invalidArg "paths" "Die Datei- und Verzeichnispfade müssen lokal, gültig und getrennt sein."
        let resolve (value: string) =
            if String.IsNullOrWhiteSpace value || value = ":memory:" || value.StartsWith("file:", StringComparison.OrdinalIgnoreCase)
               || value.StartsWith(@"\\", StringComparison.Ordinal) || value.StartsWith("//", StringComparison.Ordinal)
               || (Path.IsPathRooted value && not (Path.IsPathFullyQualified value)) then invalid ()
            let path = Path.TrimEndingDirectorySeparator(Path.GetFullPath(value, Path.GetDirectoryName configPath))
            if path = Path.GetPathRoot path then invalid ()
            path
        let database, cache, status, logs = resolve settings.Database, resolve settings.Catalog, resolve settings.Status, resolve settings.LogDirectory
        let files = [ configPath; database; database + ".writer.lock"; database + "-wal"; database + "-shm"; database + "-journal"
                      cache; cache + ".writer.lock"; status; status + ".writer.lock" ]
        let comparison = if OperatingSystem.IsWindows() then StringComparison.OrdinalIgnoreCase else StringComparison.Ordinal
        let below directory (path: string) = path.StartsWith(directory + string Path.DirectorySeparatorChar, comparison)
        let conflict a (b: string) = b.Equals(a, comparison) || below a b || below b a
        for i, path in List.indexed files do
            if Directory.Exists path || files |> List.skip (i + 1) |> List.exists (conflict path)
               || below logs path || path.Equals(logs, comparison) || below path logs then invalid ()
        let rec checkParents path =
            if not (isNull path) then
                if File.Exists path then invalid ()
                checkParents (Path.GetDirectoryName path)
        for path in logs :: (files |> List.map Path.GetDirectoryName) do checkParents path
        database, cache, status, logs

    let load (path: string) =
        try
            let fullPath = Path.GetFullPath path
            use stream = File.OpenRead fullPath
            let config = JsonSerializer.Deserialize<WorkerSettings>(stream, strictJson)
            if isNull (box config) then invalidArg "config" "Ein JSON-Objekt mit Einstellungen wird benötigt."
            let range label minimum maximum value =
                if value < minimum || value > maximum then invalidArg label "Wert außerhalb des zulässigen Bereichs."
            [ "pollSeconds", 1, 3600, config.PollSeconds; "discoverySeconds", 1, 3600, config.DiscoverySeconds
              "discoveryWindowSeconds", 1, 60, config.DiscoveryWindowSeconds; "lanTimeoutSeconds", 1, 30, config.LanTimeoutSeconds
              "captureBudgetSeconds", 1, 180, config.CaptureBudgetSeconds; "backoffInitialSeconds", 1, 60, config.BackoffInitialSeconds
              "backoffMaxSeconds", 1, 3600, config.BackoffMaxSeconds; "candidateDelaySeconds", 1, 3600, config.CandidateDelaySeconds
              "sqliteTimeoutSeconds", 1, 30, config.SqliteTimeoutSeconds; "storageBudgetSeconds", 1, 120, config.StorageBudgetSeconds
              "shutdownSeconds", 1, 120, config.ShutdownSeconds; "heartbeatSeconds", 1, 300, config.HeartbeatSeconds
              "logFiles", 1, 5, config.LogFiles ]
            |> List.iter (fun (key, minimum, maximum, value) -> range key minimum maximum value)
            if config.LogSizeBytes < 1024L || config.LogSizeBytes > 10L * 1024L * 1024L then
                invalidArg "logSizeBytes" "Erlaubt sind 1024 Bytes bis 10 MiB."
            if config.LogLevel <> "Debug" && config.LogLevel <> "Information" then
                invalidArg "logLevel" "Erlaubt sind Debug und Information."
            if config.DiscoverySeconds < config.PollSeconds || config.BackoffMaxSeconds < config.BackoffInitialSeconds
               || config.CaptureBudgetSeconds <= max config.DiscoveryWindowSeconds config.LanTimeoutSeconds
               || config.StorageBudgetSeconds < 3 * config.SqliteTimeoutSeconds + 3
               || config.ShutdownSeconds <= config.StorageBudgetSeconds then
                invalidArg "intervals" "Intervalle, Wiederholungen und Zeitbudgets passen nicht zusammen."
            if String.IsNullOrWhiteSpace config.AdapterId then invalidArg "adapterId" "Eine Adapterkennung wird benötigt."
            if isNull config.AutoResumePlayers || config.AutoResumePlayers.Length > 16 ||
               (config.AutoResumePlayers |> Array.exists (fun id ->
                   String.IsNullOrWhiteSpace id || not (Text.RegularExpressions.Regex.IsMatch(SonosTrack.Identity.normalize id, @"\ARINCON_[A-Z0-9]+\z")))) then
                invalidArg "autoResumePlayers" "Geräte-IDs der gewünschten Sonos-Räume werden als Liste benötigt."
            let database, cache, status, logs = normalizePaths fullPath config
            Ok { Database = database; Catalog = cache; Status = status; LogDirectory = logs; AdapterId = config.AdapterId
                 Poll = seconds config.PollSeconds; Discovery = seconds config.DiscoverySeconds
                 DiscoveryWindow = seconds config.DiscoveryWindowSeconds; LanTimeout = seconds config.LanTimeoutSeconds
                 CaptureBudget = seconds config.CaptureBudgetSeconds; SqliteTimeout = config.SqliteTimeoutSeconds
                 StorageBudget = seconds config.StorageBudgetSeconds; Shutdown = seconds config.ShutdownSeconds
                 Heartbeat = seconds config.HeartbeatSeconds; LogSizeBytes = config.LogSizeBytes; LogFiles = config.LogFiles
                 Debug = config.LogLevel = "Debug"
                 AutoResumePlayers = config.AutoResumePlayers |> Array.map SonosTrack.Identity.normalize |> Set.ofArray
                 Backoff = { InitialDelay = seconds config.BackoffInitialSeconds; MaxDelay = seconds config.BackoffMaxSeconds
                             CandidateDelay = seconds config.CandidateDelaySeconds } }
        with
        | :? JsonException -> Error "Die Konfigurationsdatei enthält ungültiges JSON oder unbekannte bzw. fehlende Felder."
        | :? ArgumentException as error -> Error (if isNull error.ParamName then "Ungültiger Konfigurationswert." else error.Message)
        | :? IOException | :? UnauthorizedAccessException | :? NotSupportedException -> Error "Die Konfigurationsdatei oder ein Pfad ist nicht lesbar."

    let validateAdapter config adapters =
        match Adapters.find config.AdapterId adapters with
        | None -> Error "Die ausgewählte Adapterkennung ist auf diesem PC unbekannt."
        | Some adapter ->
            match Adapters.address (Some adapter) with
            | Error "adapter_ambiguous" -> Error "Der gewählte Adapter besitzt mehrere IPv4-Adressen."
            | state -> Ok state
