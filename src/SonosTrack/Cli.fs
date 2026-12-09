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

    let help = """sonos-track [--discovery-timeout SECONDS] [--interface IPv4] [--player ID] [--verbose] [--identity-report DIRECTORY]

Show a local Sonos playback snapshot with group membership.
--player queries one device directly and may report stale local playback.

  --discovery-timeout  Discovery window in seconds (default: 4)
  --interface          Local IPv4 address of an active multicast adapter
  --player             Device ID from the snapshot for a direct diagnostic query
  --verbose            Print additional diagnostics to stderr
  --identity-report    Write a pseudonymized identity report to this directory
                       (reuse the directory for comparisons, omit --player)
  --help               Show this help without accessing the network

Exit codes: 0 success, 1 partial result, 2 invalid arguments, 3 no players,
            4 query failed, 130 interrupted.
"""

    let parse (args: string array) =
        let rec loop options seen args =
            match args with
            | [] when options.IdentityReportDirectory.IsSome && options.PlayerId.IsSome ->
                Error "--identity-report cannot be combined with --player."
            | [] -> Ok(Run options)
            | "--identity-report" :: value :: rest when not (Set.contains "--identity-report" seen) ->
                if String.IsNullOrWhiteSpace value || value.StartsWith("--", StringComparison.Ordinal) then
                    Error "--identity-report requires a directory."
                else loop { options with IdentityReportDirectory = Some value } (Set.add "--identity-report" seen) rest
            | "--verbose" :: rest when not (Set.contains "--verbose" seen) ->
                loop { options with Verbose = true } (Set.add "--verbose" seen) rest
            | "--player" :: value :: rest when not (Set.contains "--player" seen) ->
                let id = Identity.normalize value
                if id = "" || id.StartsWith("--", StringComparison.Ordinal) then
                    Error "--player requires a device ID from the playback snapshot."
                else loop { options with PlayerId = Some id } (Set.add "--player" seen) rest
            | "--discovery-timeout" :: value :: rest when not (Set.contains "--discovery-timeout" seen) ->
                match Double.TryParse(value, NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture) with
                | true, seconds when Double.IsFinite seconds && seconds > 0.0
                                     && seconds < float (Int64.MaxValue / TimeSpan.TicksPerSecond)
                                     && TimeSpan.FromSeconds(seconds).Ticks > 0L ->
                    loop { options with DiscoveryTimeout = TimeSpan.FromSeconds seconds } (Set.add "--discovery-timeout" seen) rest
                | _ -> Error "--discovery-timeout requires a positive number of seconds in the supported range. Use a decimal point for fractions."
            | "--interface" :: value :: rest when not (Set.contains "--interface" seen) ->
                match IPAddress.TryParse value with
                | true, ip when ip.AddressFamily = AddressFamily.InterNetwork && value.Split('.').Length = 4 ->
                    loop { options with Interface = Some ip } (Set.add "--interface" seen) rest
                | _ -> Error "--interface requires a local IPv4 address."
            | arg :: _ -> Error("Unknown, duplicate, or incomplete argument: " + arg)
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
                stderr.WriteLine "--interface does not match a local IPv4 address on an active multicast adapter."
                return 2
            | _ ->
                let addresses = options.Interface |> Option.map List.singleton |> Option.defaultValue available
                if addresses.IsEmpty then
                    stderr.WriteLine "No active IPv4 adapter supports multicast."
                    return 4
                else
                    return! run options addresses ct
    }
