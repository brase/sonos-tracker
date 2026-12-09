namespace SonosTrack

open System
open System.Globalization
open System.IO
open System.Net
open System.Net.Sockets
open System.Threading
open System.Threading.Tasks

module Cli =
    type Options = {
        DiscoveryTimeout: TimeSpan
        Interface: IPAddress option
        Verbose: bool
        PlayerId: string option
        IdentityReportDirectory: string option
    }

    type Command = Help | Run of Options

    let help = """sonos-track [--discovery-timeout SEKUNDEN] [--interface IPv4] [--player ID] [--verbose] [--identity-report VERZEICHNIS]

Lokale Sonos-Momentaufnahme aller Player mit Gruppenaufloesung.
--player ist eine Direktdiagnose ohne Gruppenaufloesung und kann alte Daten melden.

  --discovery-timeout  Suchfenster in Sekunden (Standard: 4)
  --interface          Lokale IPv4-Adresse eines aktiven Multicast-Interfaces
  --player             Geraete-ID aus der Momentaufnahme; direkte Diagnoseabfrage
  --verbose            Zusaetzliche Diagnosen auf stderr
  --identity-report    Verzeichnis fuer pseudonymisierte Identitaetsaufnahme
                       (gleiches Verzeichnis fuer Vergleichsaufnahmen; kein --player)
  --help               Diese Hilfe ohne Netzwerkzugriff anzeigen

Exitcodes: 0 Erfolg, 1 Teilerfolg, 2 Argumentfehler, 3 keine Player,
           4 Abfragefehler, 130 Benutzerabbruch.
"""

    let parse (args: string array) =
        let rec loop options seen args =
            match args with
            | [] when options.IdentityReportDirectory.IsSome && options.PlayerId.IsSome ->
                Error "--identity-report kann nicht mit --player kombiniert werden."
            | [] -> Ok(Run options)
            | "--identity-report" :: value :: rest when not (Set.contains "--identity-report" seen) ->
                if String.IsNullOrWhiteSpace value || value.StartsWith("--", StringComparison.Ordinal) then
                    Error "--identity-report erwartet ein Verzeichnis."
                else loop { options with IdentityReportDirectory = Some value } (Set.add "--identity-report" seen) rest
            | "--verbose" :: rest when not (Set.contains "--verbose" seen) ->
                loop { options with Verbose = true } (Set.add "--verbose" seen) rest
            | "--player" :: value :: rest when not (Set.contains "--player" seen) ->
                let id = Identity.normalize value
                if id = "" || id.StartsWith("--", StringComparison.Ordinal) then
                    Error "--player erwartet eine Geraete-ID aus der Momentaufnahme."
                else loop { options with PlayerId = Some id } (Set.add "--player" seen) rest
            | "--discovery-timeout" :: value :: rest when not (Set.contains "--discovery-timeout" seen) ->
                match Double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) with
                | true, seconds when Double.IsFinite seconds && seconds > 0.0
                                     && seconds < float (Int64.MaxValue / TimeSpan.TicksPerSecond)
                                     && TimeSpan.FromSeconds(seconds).Ticks > 0L ->
                    loop { options with DiscoveryTimeout = TimeSpan.FromSeconds seconds } (Set.add "--discovery-timeout" seen) rest
                | _ -> Error "--discovery-timeout erwartet eine darstellbare positive Sekundenzahl (Dezimalpunkt)."
            | "--interface" :: value :: rest when not (Set.contains "--interface" seen) ->
                match IPAddress.TryParse value with
                | true, ip when ip.AddressFamily = AddressFamily.InterNetwork && value.Split('.').Length = 4 ->
                    loop { options with Interface = Some ip } (Set.add "--interface" seen) rest
                | _ -> Error "--interface erwartet eine lokale IPv4-Adresse."
            | arg :: _ -> Error("Unbekanntes, doppeltes oder unvollstaendiges Argument: " + arg)
        if args = [| "--help" |] then Ok Help
        else loop { DiscoveryTimeout = TimeSpan.FromSeconds 4.0; Interface = None; Verbose = false; PlayerId = None; IdentityReportDirectory = None } Set.empty (List.ofArray args)

    let executeWith getInterfaces run (stdout: TextWriter) (stderr: TextWriter) args (ct: CancellationToken) = task {
        match parse args with
        | Error message ->
            stderr.WriteLine message
            return 2
        | Ok Help ->
            stdout.Write help
            return 0
        | Ok(Run options) ->
            let available = getInterfaces ()
            match options.Interface with
            | Some address when not (List.contains address available) ->
                stderr.WriteLine "--interface ist keine lokale IPv4-Adresse eines aktiven Multicast-Interfaces."
                return 2
            | _ ->
                let addresses = options.Interface |> Option.map List.singleton |> Option.defaultValue available
                if addresses.IsEmpty then
                    stderr.WriteLine "Kein aktives multicastfaehiges IPv4-Interface vorhanden."
                    return 4
                else
                    return! run options addresses ct
    }
