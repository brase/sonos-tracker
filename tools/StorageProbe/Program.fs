namespace SonosTrack.StorageProbe

open System
open System.IO
open System.Threading
open SonosTrack
open SonosTrack.Tracking
open SonosTrack.Storage

/// Offline verification only. Synthetic identities, no Sonos discovery or real listening evidence.
module Program =
    let private unwrap = function Ok value -> value | Error error -> failwithf "%A" error
    let private observation track seconds : PlaybackObservation =
        { CoordinatorId = "SYNTHETIC"; MemberIds = Set.singleton "SYNTHETIC"; Rooms = [ "Synthetic probe" ]
          ObservedAtUtc = DateTimeOffset.Parse("2026-11-04T12:00:00Z").AddSeconds seconds
          State = Some Playing
          Identity = Some(ContentIdentity.create "synthetic-probe" "book" track ExplicitAssignment "offline-probe-only" |> unwrap)
          Metadata = None; Quality = Ready }

    [<EntryPoint>]
    let main args =
        try
            match args with
            | [| "seed"; path |] ->
                if File.Exists path then failwith "Seed requires a new database path."
                use writer = Database.openWriter Database.defaultOptions path |> unwrap
                for track, seconds in [ "1", 0.0; "2", 5.0; "1", 10.0 ] do
                    writer.Apply([ observation track seconds ], CancellationToken.None) |> unwrap |> ignore
                Console.WriteLine "Synthetic sequence committed: 1 -> 2 -> 1; events=3"
                0
            | [| "resume"; path |] ->
                let previous = Database.readState path |> unwrap
                use writer = Database.openWriter Database.defaultOptions path |> unwrap
                let result = writer.Apply([ observation "1" 60.0 ], CancellationToken.None) |> unwrap
                let saved = Database.listProgress path |> unwrap |> List.exactlyOne
                let history = Database.history path saved.AlbumId 50 |> unwrap
                if previous.NextSequence <> 4L || result.State.NextSequence <> 4L || history.Length <> 3 || not result.Events.IsEmpty then
                    failwith "Restart invariant failed."
                Console.WriteLine "Restored state: track=1; events=3; new-events=0"
                0
            | [| "hold"; path |] ->
                use writer = Database.openWriter Database.defaultOptions path |> unwrap
                Console.WriteLine "ready"
                Console.Out.Flush()
                Console.ReadLine() |> ignore
                0
            | [| "backup"; source; destination |] ->
                Database.backup source destination |> unwrap
                Console.WriteLine "Backup completed and integrity checked."
                0
            | _ ->
                Console.Error.WriteLine "Offline storage probe: seed NEW_DB | resume DB | hold DB | backup DB NEW_BACKUP"
                2
        with _ ->
            // Never echo database payloads or SQL errors in the probe's normal output.
            Console.Error.WriteLine "Storage probe failed."
            4
