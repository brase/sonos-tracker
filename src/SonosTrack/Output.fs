namespace SonosTrack

open System
open System.IO
open System.Text.RegularExpressions

module Output =
    // Diagnostics may contain URLs echoed in SOAP faults. Never print their paths, query tokens or user info.
    let private urls = Regex(@"\b(?:[a-z][a-z0-9+.-]*://|(?:x-[a-z0-9+.-]+|aac|hls-radio):)[^\s<>""']*", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant)
    let private text (value: string) =
        if isNull value then ""
        else
            urls.Replace(value, "[URL ausgeblendet]")
            |> Seq.map (fun c -> if Char.IsControl c || c = '\u2028' || c = '\u2029' then ' ' else c)
            |> Seq.toArray |> String

    let private deviceIdentity (device: DiscoveredDevice) =
        match device.Usn |> Option.bind XmlParsing.nonEmpty with
        | Some _ -> Identity.provisional device |> text
        | None -> "Geraet an " + device.Location.Host + ":" + string device.Location.Port

    let private stateText = function
        | Playing -> "PLAYING"
        | Paused -> "PAUSED_PLAYBACK"
        | Stopped -> "STOPPED"
        | Transitioning -> "TRANSITIONING"
        | NoMedia -> "NO_MEDIA_PRESENT"
        | UnknownState raw -> raw

    let errorText error =
        (match error with
         | Timeout operation -> operation + ": Zeitlimit ueberschritten."
         | NetworkError message | InvalidResponse message | TopologyUnavailable message -> message
         | Unsupported feature -> feature + ": nicht unterstuetzt."
         | SoapFault(code, message) -> "SOAP-Fehler " + code + ": " + message) |> text

    let private playerDetails (stdout: TextWriter) (stderr: TextWriter) room context (result: PlayerSnapshot) =
        stdout.WriteLine("Raum:        " + text room)
        stdout.WriteLine("Geraete-ID:  " + text result.Player.Id)
        for label, value in context do stdout.WriteLine(label + text value)
        match result.Player.RoomNameOrigin with
        | RoomName | TopologyName -> ()
        | FriendlyName -> stdout.WriteLine("Hinweis:     Raumname fehlt; friendlyName als Ersatz.")
        | DeviceId -> stdout.WriteLine("Hinweis:     Raumname fehlt; Geraete-ID als Ersatz.")
        stdout.WriteLine("Status:      " + (result.State |> Result.map (stateText >> text) |> Result.defaultValue "NICHT ERMITTELBAR"))
        let track = result.Track |> Result.toOption |> Option.flatten
        let value selector = track |> Option.bind selector |> Option.bind XmlParsing.nonEmpty |> Option.map text |> Option.defaultValue "—"
        let number =
            match track with
            | Some { AlbumTrackNumber = Some number } -> string number
            | Some { QueuePosition = Some number } -> sprintf "%d (Queue-Position; Album-Tracknummer unbekannt)" number
            | _ -> "—"
        stdout.WriteLine("Album:       " + value _.Album)
        stdout.WriteLine("Tracknummer: " + number)
        stdout.WriteLine("Titel:       " + value _.Title)
        stdout.WriteLine("Artist:      " + value (fun t -> if t.Artists.IsEmpty then None else Some(String.concat "; " t.Artists)))
        stdout.WriteLine("Quelle:      " + value (fun t -> Some(SourceResolver.display t.Source)))
        if result.State = Ok Stopped && track.IsSome then
            stdout.WriteLine("Hinweis:     Geladener/zuletzt gemeldeter Track; keine laufende Wiedergabe.")
        elif result.State <> Ok Playing && result.State <> Ok Paused && track.IsSome then
            stdout.WriteLine("Hinweis:     Gemeldete Trackdaten belegen keine laufende Wiedergabe.")
        let diagnostics =
            [ result.State |> Result.map ignore; result.Track |> Result.map ignore ]
            |> List.choose (function Error error -> Some(errorText error) | _ -> None)
        for message in diagnostics @ (result.Warnings |> List.map text) |> List.distinct do
            stderr.WriteLine(text result.Player.Id + ": " + message)
        if Result.isError result.State && Result.isError result.Track then 4
        elif Result.isError result.State || Result.isError result.Track || not result.Warnings.IsEmpty then 1
        else 0

    let player (stdout: TextWriter) (stderr: TextWriter) (result: PlayerSnapshot) =
        stdout.WriteLine("Sonos - Einzelplayer-Direktabfrage, {0:dd.MM.yyyy HH:mm:ss}", result.ObservedAt)
        stdout.WriteLine("Hinweis:     Gruppenzuordnung nicht geprueft; Gruppenmitglieder koennen alte eigene Trackdaten melden.")
        playerDetails stdout stderr result.Player.RoomName [] result

    let private roomLabels (players: SonosPlayer list) =
        players |> List.groupBy (fun p -> text p.RoomName) |> List.collect (fun (room, sameRoom) ->
            sameRoom |> List.map (fun player ->
                let suffix (id: string) count = id.Substring(max 0 (id.Length - count))
                let shortId =
                    [ min 6 player.Id.Length .. player.Id.Length ]
                    |> List.tryFind (fun count ->
                        sameRoom |> List.forall (fun other -> other.Id = player.Id || suffix other.Id count <> suffix player.Id count))
                    |> Option.map (suffix player.Id) |> Option.defaultValue player.Id
                player.Id, if sameRoom.Length > 1 then room + " [" + shortId + "]" else room))
        |> Map.ofList

    let groups (stdout: TextWriter) (stderr: TextWriter) verbose (result: GroupSnapshot) =
        stdout.WriteLine("Sonos - Momentaufnahme, {0:dd.MM.yyyy HH:mm:ss}", result.Inventory.ObservedAt)
        let players = result.Players |> List.sortBy (fun s -> s.Player.RoomName, s.Player.Id)
        let names = players |> List.map _.Player |> roomLabels
        let label id = Map.tryFind id names |> Option.defaultValue id
        let codes =
            players |> List.map (fun snapshot ->
                stdout.WriteLine()
                let context = [
                    match snapshot.Player.Role with
                    | NetworkOnly -> "Rolle:       ", "Netzwerkgeraet ohne Wiedergabefunktion"
                    | InvisiblePlayer -> "Rolle:       ", "Unsichtbare Komponente; Bindung unbekannt"
                    | BondedComponent channel ->
                        "Rolle:       ", "Gebundene Komponente" + (channel |> Option.map (fun c -> " (" + c + ")") |> Option.defaultValue "")
                    | RegularPlayer -> ()
                    match snapshot.Player.ParentPlayerId with
                    | Some id -> "Hauptplayer: ", label id
                    | None -> ()
                    match snapshot.CoordinatorId with
                    | Some id when id <> snapshot.Player.Id -> "Gruppe:      ", "Wiedergabe ueber " + label id
                    | _ -> () ]
                playerDetails stdout stderr (label snapshot.Player.Id) context snapshot)
        let mutable incomplete = codes |> List.exists ((<>) 0)
        for id, error in result.Unresolved do
            stderr.WriteLine(text id + ": " + errorText error)
            incomplete <- true
        for device in result.Inventory.Devices do
            match device.Player with
            | Ok p when verbose -> stderr.WriteLine("Device Description " + text p.Id + ": erfolgreich gelesen.")
            | Error error ->
                let recovered = players |> List.exists (fun s -> s.Player.Id = Identity.provisional device.Discovered
                                                                || s.Player.DescriptionUrl = device.Discovered.Location)
                if not recovered then
                    stderr.WriteLine(deviceIdentity device.Discovered + ": " + errorText error)
                    incomplete <- true
            | _ -> ()
        for warning in result.Inventory.Warnings @ result.Warnings do
            stderr.WriteLine(text warning)
            incomplete <- true
        if result.DeadlineExceeded then
            stderr.WriteLine "Gesamtlaufzeit von 30 Sekunden ueberschritten; Ergebnis unvollstaendig."
            incomplete <- true
        if players.IsEmpty && result.Inventory.Devices.IsEmpty && result.Unresolved.IsEmpty then
            stderr.WriteLine "Keine Player gefunden. LAN-Verbindung, lokales Interface, Multicast und Firewall pruefen."
            if incomplete then 4 else 3
        elif codes |> List.forall ((=) 4) then 4
        elif incomplete then 1
        else 0

    let inventory (stdout: TextWriter) (stderr: TextWriter) verbose (result: Inventory) =
        stdout.WriteLine("Sonos - Geraeteuebersicht (M0-M2), {0:dd.MM.yyyy HH:mm:ss}", result.ObservedAt)
        let players =
            result.Devices |> List.choose (fun result -> match result.Player with Ok player -> Some player | _ -> None)
            |> List.sortBy (fun player -> player.RoomName, player.Id)
        let duplicateRooms = players |> List.countBy _.RoomName |> Map.ofList
        for player in players do
            stdout.WriteLine()
            let room =
                if duplicateRooms[player.RoomName] > 1 then player.RoomName + " [" + player.Id + "]"
                else player.RoomName
            stdout.WriteLine("Raum:              " + text room)
            stdout.WriteLine("Geraete-ID:        " + text player.Id)
            match player.RoomNameOrigin with
            | RoomName | TopologyName -> ()
            | FriendlyName -> stdout.WriteLine("Hinweis:           Raumname fehlt; friendlyName als Ersatz.")
            | DeviceId -> stdout.WriteLine("Hinweis:           Raumname fehlt; Geraete-ID als Ersatz.")
            let service value = if Option.isSome value then "verfuegbar" else "nicht unterstuetzt / fehlt"
            stdout.WriteLine("AVTransport:       " + service player.AvTransport)
            stdout.WriteLine("ZoneGroupTopology: " + service player.ZoneGroupTopology)
        for device in result.Devices do
            match device.Player with
            | Error error -> stderr.WriteLine(deviceIdentity device.Discovered + ": " + errorText error)
            | Ok player when verbose -> stderr.WriteLine("Device Description " + text player.Id + ": erfolgreich gelesen.")
            | _ -> ()
        for warning in result.Warnings do stderr.WriteLine(text warning)
        if result.DeadlineExceeded then stderr.WriteLine "Gesamtlaufzeit von 30 Sekunden ueberschritten; Ergebnis unvollstaendig."
        if result.Devices.IsEmpty then
            stderr.WriteLine "Keine Player gefunden. LAN-Verbindung, lokales Interface, Multicast und Firewall pruefen."
        let incomplete =
            players.Length <> result.Devices.Length || not result.Warnings.IsEmpty || result.DeadlineExceeded
            || (players |> List.exists (fun player -> player.AvTransport.IsNone || player.ZoneGroupTopology.IsNone))
        if result.Devices.IsEmpty then
            if result.Warnings.IsEmpty && not result.DeadlineExceeded then 3 else 4
        elif players.IsEmpty then 4
        elif incomplete then 1
        else 0
