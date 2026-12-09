namespace SonosTrack.Tests

open System
open System.IO
open System.Text.Json
open System.Threading
open SonosTrack
open Xunit

module IdentityDiagnosticsTests =
    let private key = Array.init 32 byte
    let private player = {
        Id = "private-player"; RoomName = "Private room"; RoomNameOrigin = RoomName
        DescriptionUrl = Uri "http://192.0.2.1:1400/private"
        AvTransport = None; ZoneGroupTopology = None
        ParentPlayerId = None; Role = RegularPlayer
    }
    let private track = {
        Metadata.emptyTrack with
            DidlItemId = Some "private-item"
            DidlParentId = Some "private-parent"
            TrackUri = Some "x-sonos-http:private-track?token=private-token"
            Album = Some "Private album"; Title = Some "Private title"
            Artists = [ "Private artist" ]; QueuePosition = Some 17
    }
    let private observed = {
        Player = player; CoordinatorId = Some player.Id; Grouping = GroupingConfirmed
        ObservedAt = DateTimeOffset(2026, 11, 3, 20, 0, 0, TimeSpan.FromHours 1)
        State = Ok Playing; Track = Ok(Some track); Warnings = []
    }
    let private snapshot players = {
        Inventory = { ObservedAt = observed.ObservedAt; Devices = []; Warnings = []; DeadlineExceeded = false }
        Players = players; Unresolved = []; Warnings = []; DeadlineExceeded = false
    }
    let private report = snapshot [ observed ]
    let private capture source = IdentityDiagnostics.create key source
    let private withDirectory action =
        let directory = Path.Combine(Path.GetTempPath(), "sonos-identity-test-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory directory |> ignore
        try action directory
        finally Directory.Delete(directory, true)

    [<Fact>]
    let didlAttributesAreCandidatesAndParentZeroIsPreserved () =
        let parsed = MetadataTests.position (MetadataTests.positionFields MetadataTests.metadata) |> MetadataTests.getTrack |> fst
        Assert.Equal(Some "test", parsed.DidlItemId)
        Assert.Equal(Some "0", parsed.DidlParentId)
        Assert.Equal(Some 7, parsed.AlbumTrackNumber)
        Assert.Equal(Some 17, parsed.QueuePosition)

    [<Fact>]
    let missingIdsNeverFallBackToQueuePosition () =
        for attributes in [ ""; " id=' ' parentID='NOT_IMPLEMENTED'" ] do
            let xml = "<DIDL-Lite xmlns='urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/'><item" + attributes + " /></DIDL-Lite>"
            let parsed = MetadataTests.position (MetadataTests.positionFields xml) |> MetadataTests.getTrack |> fst
            Assert.Equal(None, parsed.DidlItemId)
            Assert.Equal(None, parsed.DidlParentId)
            Assert.Equal(Some 17, parsed.QueuePosition)

    [<Fact>]
    let fingerprintsSurviveRoomAndQueueChangesButDistinguishTracks () =
        let first = (capture report).Observations[0].Track
        let moved = { observed with Player = { player with Id = "second-player" }; CoordinatorId = Some "second-player"
                                    Track = Ok(Some { track with QueuePosition = Some 1 }) }
        let second = (capture (snapshot [ moved ])).Observations[0].Track
        Assert.Equal(first.ItemIdFingerprint, second.ItemIdFingerprint)
        Assert.Equal(first.ParentIdFingerprint, second.ParentIdFingerprint)
        Assert.Equal(first.UriFingerprint, second.UriFingerprint)
        Assert.False(second.AlbumTrackNumber.HasValue)
        let next = { observed with Track = Ok(Some { track with DidlItemId = Some "next"; Title = Some "next-title" }) }
        let third = (capture (snapshot [ next ])).Observations[0].Track
        Assert.NotEqual<string>(first.ItemIdFingerprint, third.ItemIdFingerprint)
        Assert.Equal(first.ParentIdFingerprint, third.ParentIdFingerprint)
        Assert.Equal("unverified-candidates", (capture report).IdentityAssessment)

    [<Fact>]
    let differentSessionsHaveDifferentPseudonyms () =
        let first = capture report
        let second = IdentityDiagnostics.create (Array.create 32 99uy) report
        Assert.NotEqual<string>(first.SessionFingerprint, second.SessionFingerprint)
        Assert.NotEqual<string>(first.Observations[0].Track.AlbumFingerprint, second.Observations[0].Track.AlbumFingerprint)

    [<Fact>]
    let equalIdentifierValuesRemainEqualAcrossFields () =
        let equal = { track with DidlItemId = Some "same"; DidlParentId = Some "same" }
        let row = (capture (snapshot [ { observed with Track = Ok(Some equal) } ])).Observations[0].Track
        Assert.Equal(row.ItemIdFingerprint, row.ParentIdFingerprint)

    [<Fact>]
    let jsonNeverContainsRawMetadataLocationsOrFaultPayloads () =
        let fault = SoapFault("private-fault", "private-error-token")
        let bad = { observed with Player = { player with Id = "bad-player" }; CoordinatorId = None
                                  State = Error fault; Track = Error fault; Warnings = [ "private-warning-token" ] }
        let data = { snapshot [ observed; bad ] with
                        Unresolved = [ "private-unresolved-id", fault ]
                        Warnings = [ "private-global-warning" ] }
        let json = capture data |> IdentityDiagnostics.serialize
        for secret in [ "private-player"; "Private room"; "192.0.2.1"; "private-item"; "private-parent"
                        "private-track"; "private-token"; "Private album"; "Private title"; "Private artist"
                        "bad-player"; "private-fault"; "private-error-token"; "private-warning-token"
                        "private-unresolved-id"; "private-global-warning" ] do
            Assert.DoesNotContain(secret, json)
        use doc = JsonDocument.Parse json
        Assert.Equal(1, doc.RootElement.GetProperty("schemaVersion").GetInt32())
        Assert.Equal(2, doc.RootElement.GetProperty("observations").GetArrayLength())
        Assert.Contains("\"track\": null", json)
        Assert.Contains("\"stateError\": \"soap\"", json)
        Assert.Contains("\"albumTrackNumber\": null", json)

    [<Fact>]
    let groupsProduceOneObservationAndRetainMembership () =
        let memberSnapshot = { observed with Player = { player with Id = "member" } }
        let bridge = { observed with Player = { player with Id = "bridge"; Role = NetworkOnly }; CoordinatorId = None }
        let data = capture (snapshot [ memberSnapshot; bridge; observed ])
        Assert.Single(data.Observations) |> ignore
        Assert.Equal(2, data.Observations[0].MemberFingerprints.Length)
        Assert.Equal(TimeSpan.Zero, data.Observations[0].ObservedAtUtc.Offset)

    [<Fact>]
    let unknownStatusAndWarningsDoNotImplyVerifiedPlayback () =
        let row = (capture (snapshot [ { observed with State = Ok(UnknownState "secret-status"); Warnings = [ "secret-warning" ] } ])).Observations[0]
        Assert.Equal("UNKNOWN", row.State)
        Assert.Equal(1, row.WarningCount)

    [<Fact>]
    let emptyCapturePreservesFailures () =
        let data = capture { snapshot [] with DeadlineExceeded = true; Warnings = [ "failure" ] }
        Assert.Empty data.Observations
        Assert.True data.DeadlineExceeded
        Assert.Equal(1, data.WarningCount)

    [<Fact>]
    let separateSavesRetainKeyAndNeverOverwriteReports () =
        withDirectory (fun directory ->
            let first = IdentityDiagnostics.save directory report
            let second = IdentityDiagnostics.save directory report
            Assert.NotEqual<string>(first, second)
            Assert.Equal(File.ReadAllText first, File.ReadAllText second)
            Assert.Equal(32, File.ReadAllBytes(Path.Combine(directory, ".capture.key")).Length)
            Assert.Equal(2, Directory.GetFiles(directory, "identity-*.json").Length))

    [<Fact>]
    let lostOrDamagedKeyCannotSilentlyChangeComparisonSession () =
        withDirectory (fun directory ->
            IdentityDiagnostics.save directory report |> ignore
            let keyPath = Path.Combine(directory, ".capture.key")
            File.WriteAllBytes(keyPath, [| 1uy |])
            Assert.Throws<ArgumentException>(fun () -> IdentityDiagnostics.save directory report |> ignore) |> ignore
            File.Delete keyPath
            Assert.Throws<InvalidOperationException>(fun () -> IdentityDiagnostics.save directory report |> ignore) |> ignore
            Assert.Single(Directory.GetFiles(directory, "identity-*.json")) |> ignore)

    [<Fact>]
    let captureArgumentsExcludeDirectPlayerAndMissingOrDuplicateDirectory () =
        for args in [ [| "--identity-report" |]; [| "--identity-report"; " " |]
                      [| "--identity-report"; "--verbose" |]
                      [| "--identity-report"; "one"; "--identity-report"; "two" |]
                      [| "--identity-report"; "one"; "--player"; "a" |] ] do
            Assert.True(Result.isError(Cli.parse args))
        match Cli.parse [| "--identity-report"; "identity-captures"; "--verbose" |] with
        | Ok(Cli.Run options) -> Assert.Equal(Some "identity-captures", options.IdentityReportDirectory)
        | _ -> failwith "Expected capture option."

    [<Fact>]
    let invalidCaptureArgumentsNeverEnumerateInterfaces () = task {
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let! code = Cli.executeWith (fun () -> failwith "interface access") (fun _ _ _ -> failwith "network")
                        stdout stderr [| "--identity-report"; "one"; "--player"; "a" |] CancellationToken.None
        Assert.Equal(2, code)
    }
