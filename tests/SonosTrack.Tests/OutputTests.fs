namespace SonosTrack.Tests

open System
open System.IO
open SonosTrack
open Xunit

module OutputTests =
    let observedAt = DateTimeOffset(2026, 10, 12, 12, 0, 0, TimeSpan.FromHours 2.)
    let snapshot id room : PlayerSnapshot =
        { Player = { GroupSnapshotTests.player id with RoomName = room }
          CoordinatorId = Some id; Grouping = GroupingConfirmed; ObservedAt = observedAt
          State = Ok Playing; Track = Ok None; Warnings = [] }
    let group players : GroupSnapshot =
        { Inventory = { ObservedAt = observedAt; Devices = []; Warnings = []; DeadlineExceeded = false }
          Players = players; Unresolved = []; Warnings = []; DeadlineExceeded = false }
    let render verbose result =
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let code = Output.groups stdout stderr verbose result
        code, stdout.ToString(), stderr.ToString()
    let failed = { snapshot "A" "Raum" with State = Error(ReadError.Timeout "GetTransportInfo"); Track = Error(ReadError.Timeout "GetPositionInfo") }

    [<Fact>]
    let ``complete text contract has every field even with no media`` () =
        let value = { snapshot "A" "Wohnzimmer" with State = Ok NoMedia }
        let code, output, errors = render false (group [ value ])
        let expected = String.concat Environment.NewLine [
            "Sonos - Momentaufnahme, 12.10.2026 12:00:00"; ""
            "Raum:        Wohnzimmer"; "Geraete-ID:  A"; "Status:      NO_MEDIA_PRESENT"
            "Album:       —"; "Tracknummer: —"; "Titel:       —"; "Artist:      —"; "Quelle:      —"; "" ]
        Assert.Equal(expected, output)
        Assert.Equal("", errors)
        Assert.Equal(0, code)

    [<Fact>]
    let ``partial metadata and unknown source are successful optional values`` () =
        let value = { snapshot "A" "Wohnzimmer" with Track = Ok(Some Metadata.emptyTrack) }
        let code, output, errors = render false (group [ value ])
        Assert.Equal(0, code)
        Assert.Equal("", errors)
        Assert.Contains("Quelle:      Unbekannt", output)
        Assert.Contains("Tracknummer: —", output)

    [<Fact>]
    let ``source name is displayed separately and raw URI is never printed even verbose`` () =
        let track = { Metadata.emptyTrack with Source = { Kind = "Streaming"; ServiceName = Some "Beispieldienst" };
                                              TrackUri = Some "https://user:password@example.invalid/audio?token=secret" }
        for verbose in [ false; true ] do
            let _, output, errors = render verbose (group [ { snapshot "A" "Raum" with Track = Ok(Some track) } ])
            Assert.Contains("Quelle:      Streaming (Beispieldienst)", output)
            Assert.DoesNotContain("secret", output + errors)
            Assert.DoesNotContain("password", output + errors)

    [<Fact>]
    let ``same room names get short unique ID suffixes and references use those labels`` () =
        let first = snapshot "RINCON_A001400" "Raum"
        let second = { snapshot "RINCON_B001400" "Raum" with CoordinatorId = Some first.Player.Id }
        let _, output, _ = render false (group [ second; first ])
        Assert.Contains("Raum:        Raum [A001400]", output)
        Assert.Contains("Raum:        Raum [B001400]", output)
        Assert.Contains("Gruppe:      Wiedergabe ueber Raum [A001400]", output)
        Assert.True(output.IndexOf("Geraete-ID:  RINCON_A001400") < output.IndexOf("Geraete-ID:  RINCON_B001400"))
        Assert.True(output.IndexOf("Raum:        Raum [B001400]") < output.IndexOf("Gruppe:"))

    [<Fact>]
    let ``sorting is by room then ID and duplicate suffix expands when needed`` () =
        let values = [ snapshot "Z" "Zebra"; snapshot "PRE_A123456" "Raum"; snapshot "OTHER_A123456" "Raum"; snapshot "A" "Alpha" ]
        let _, output, _ = render false (group values)
        Assert.True(output.IndexOf("Raum:        Alpha") < output.IndexOf("Raum:        Raum"))
        Assert.True(output.IndexOf("Raum:        Raum") < output.IndexOf("Raum:        Zebra"))
        Assert.Contains("Raum:        Raum [E_A123456]", output)
        Assert.Contains("Raum:        Raum [R_A123456]", output)

    [<Fact>]
    let ``album track wins and queue fallback is always explicitly labelled`` () =
        for album, expected in [ Some 7, "7"; None, "17 (Queue-Position; Album-Tracknummer unbekannt)" ] do
            let track = { Metadata.emptyTrack with AlbumTrackNumber = album; QueuePosition = Some 17 }
            let _, output, _ = render false (group [ { snapshot "A" "Raum" with Track = Ok(Some track) } ])
            Assert.Contains("Tracknummer: " + expected + Environment.NewLine, output)

    [<Fact>]
    let ``stopped data is qualified and read failure is not stopped`` () =
        let value = { snapshot "A" "Raum" with State = Ok Stopped; Track = Ok(Some Metadata.emptyTrack) }
        let _, stopped, _ = render false (group [ value ])
        Assert.Contains("Geladener/zuletzt gemeldeter Track; keine laufende Wiedergabe.", stopped)
        let code, output, errors = render false (group [ failed ])
        Assert.Equal(4, code)
        Assert.Contains("Status:      NICHT ERMITTELBAR", output)
        Assert.DoesNotContain("STOPPED", output)
        Assert.DoesNotContain("Zeitlimit", output)
        Assert.Contains("A: GetTransportInfo: Zeitlimit", errors)

    [<Fact>]
    let ``identical faults and warnings appear once per player with action and code`` () =
        let fault = SoapFault("701", "GetPositionInfo: failure")
        let value = { snapshot "A" "Raum" with State = Error fault; Track = Error fault; Warnings = [ "Warnung"; "Warnung" ] }
        let _, _, errors = render false (group [ value ])
        Assert.Equal<string array>([| "A: SOAP-Fehler 701: GetPositionInfo: failure"; "A: Warnung" |],
                                   errors.Split(Environment.NewLine, StringSplitOptions.RemoveEmptyEntries))

    [<Fact>]
    let ``diagnostic URI echoes redact secrets and fields cannot create extra output lines`` () =
        let value = { failed with
                        Player = { failed.Player with RoomName = "Raum\nStatus: fake" }
                        State = Error(SoapFault("701", "GetTransportInfo: https://user:secret@example.invalid/a?token=private"))
                        Warnings = [ "Track x-sonos-http:secret?token=private" ] }
        for verbose in [ false; true ] do
            let _, output, errors = render verbose (group [ value ])
            Assert.Contains("Raum:        Raum Status: fake", output)
            Assert.DoesNotContain(Environment.NewLine + "Status: fake", output)
            Assert.Contains("[URL ausgeblendet]", errors)
            Assert.DoesNotContain("secret", errors + output)
            Assert.DoesNotContain("private", errors + output)
            Assert.Contains("SOAP-Fehler 701: GetTransportInfo:", errors)

    [<Fact>]
    let ``aggregate exit codes distinguish empty partial total failure and warnings`` () =
        let ok = snapshot "B" "Raum B"
        let partial = { failed with State = Ok Paused }
        let cases = [
            group [], 3
            { group [] with Warnings = [ "Discovery failed" ] }, 4
            group [ ok ], 0
            group [ failed ], 4
            group [ failed; ok ], 1
            group [ partial ], 1
            group [ { ok with Warnings = [ "Bad DIDL" ] } ], 1
            { group [ ok ] with DeadlineExceeded = true }, 1
            { group [ ok ] with Unresolved = [ "C", InvalidResponse "description failed" ] }, 1
            { group [] with Unresolved = [ "C", InvalidResponse "description failed" ] }, 4 ]
        for input, expected in cases do
            let code, _, _ = render false input
            Assert.Equal(expected, code)

    [<Fact>]
    let ``failed description without USN retains address without query token`` () =
        let device = { Discovered = { Location = Uri "http://192.0.2.9:1500/device.xml?token=secret"; Usn = None }
                       Player = Error(InvalidResponse "Device Description: invalid") }
        let value = group []
        let code, _, errors = render false { value with Inventory = { value.Inventory with Devices = [ device ] } }
        Assert.Equal(4, code)
        Assert.Contains("Geraet an 192.0.2.9:1500", errors)
        Assert.DoesNotContain("secret", errors)

    [<Fact>]
    let ``network-only device is successful without playback and bonded member names parent`` () =
        let main = snapshot "A" "Wohnzimmer"
        let satellite = { snapshot "B" "Surround" with Player = { (snapshot "B" "Surround").Player with Role = BondedComponent(Some "LR"); ParentPlayerId = Some "A" }; CoordinatorId = Some "A" }
        let bridge = { snapshot "C" "Bridge" with Player = { (snapshot "C" "Bridge").Player with Role = NetworkOnly }; State = Ok(UnknownState "NICHT ANWENDBAR") }
        let code, output, _ = render false (group [ satellite; main; bridge ])
        Assert.Equal(0, code)
        Assert.Contains("Hauptplayer: Wohnzimmer", output)
        Assert.Contains("Rolle:       Gebundene Komponente (LR)", output)
        Assert.Contains("Rolle:       Netzwerkgeraet ohne Wiedergabefunktion", output)
