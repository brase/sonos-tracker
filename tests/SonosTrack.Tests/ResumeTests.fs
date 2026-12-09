namespace SonosTrack.Tests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open SonosTrack
open SonosTrack.Storage
open SonosTrack.Tracking
open SonosTrack.Worker
open Xunit

module ResumeTests =
    let private target: ResumeTarget = { AlbumId = 61L; TrackId = 30L }
    let private uri track service = $"x-sonos-http:tr-flac:{track}.mp3?sid={service}&flags=0"
    let private entry position track = { Position = position; Resources = [uri track 2] }
    let private queue = { UpdateId = 4u; Entries = [entry 3 21; entry 12 30; entry 13 31] }
    let private snapshot state position track =
        let resource = uri track 2
        { Queue = queue; Services = Set.singleton "2"; State = state; Timestamp = 0L
          Track = { Metadata.emptyTrack with QueuePosition = Some position; TrackUri = Some resource
                                             Source = SourceResolver.resolve (Some resource); Position = Some TimeSpan.Zero } }

    let private chapter1 = snapshot Playing 3 21
    let private chapter10 = snapshot Playing 12 30
    let private ct = CancellationToken.None
    let private run = Resume.execute ignore TimeProvider.System false "A"

    let private fake (reads: Result<ResumeSnapshot, string> list) result =
        let reads = System.Collections.Generic.Queue<Result<ResumeSnapshot, string>>(reads)
        let sought = ResizeArray<int>()
        let plays = ResizeArray<unit>()
        { Read = fun _ -> Task.FromResult(reads.Dequeue())
          Seek = fun position _ -> sought.Add position; Task.FromResult result
          Play = fun _ -> plays.Add(); Task.FromResult(Ok ()) }, sought, plays

    let private verified chapter state seconds =
        let observation = TrackingTests.single chapter seconds
        let identity = ContentIdentity.create "deezer" "61" chapter VerifiedExternalId "catalog" |> StorageTests.unwrap
        { observation with Identity = Some identity; State = Some state
                           Quality = if state = Playing then Ready else Skipped [NotPlaying] }

    let private savedTrack path =
        let event = Database.albumProgress Database.defaultOptions path "deezer" "61" |> StorageTests.unwrap |> Option.get
        let _, track = event.Identity |> ContentIdentity.track |> ContentKey.parts
        { target with TrackId = Int64.Parse track }

    [<Fact>]
    let oneJumpAndManualChapterOneSurvivesPollsPauseAndRestart () = task {
        use db = new StorageTests.TestDatabase()
        let sources, seeks, plays =
            fake [Ok chapter1; Ok chapter1; Ok { chapter10 with State = Transitioning }; Ok chapter10] (Ok ())
        do!
            task {
                use writer = StorageTests.openWriter db.Path
                StorageTests.apply writer [verified "30" Playing 0] |> ignore
                let! result = run (savedTrack db.Path) sources ct
                Assert.Equal("resumed", result.Status)
                Assert.Equal<int list>([12], List.ofSeq seeks)
                Assert.Empty plays
                StorageTests.apply writer [verified "21" Playing 4] |> ignore
                Assert.Empty((StorageTests.apply writer [verified "21" Paused 5]).Events)
                Assert.Empty((StorageTests.apply writer [verified "21" Playing 6]).Events)
            }
        use reopened = StorageTests.openWriter db.Path
        for seconds in 7..10 do
            Assert.Empty((StorageTests.apply reopened [verified "21" Playing (float seconds)]).Events)
        Assert.Equal(21L, (savedTrack db.Path).TrackId)
        Assert.Equal<int list>([12], List.ofSeq seeks)

        let next, nextSeeks, nextPlays = fake [Ok chapter1; Ok chapter1] (Ok ())
        let! result = run (savedTrack db.Path) next ct
        Assert.Equal("already_selected", result.Status)
        Assert.Empty nextSeeks
        Assert.Empty nextPlays
    }

    [<Fact>]
    let readOnlyCheckResolvesPosition () = task {
        let sources, seeks, plays = fake [Ok chapter1; Ok chapter1] (Ok ())
        let trace = ResizeArray<string>()
        let! result = Resume.execute trace.Add TimeProvider.System true "A" target sources ct
        Assert.Equal("ready", result.Status)
        Assert.Equal(12, result.QueuePosition.Value)
        Assert.Contains(trace, fun line -> line.Contains("queue position 12"))
        Assert.Empty seeks
        Assert.Empty plays
    }

    [<Fact>]
    let timeoutEndsRequestWithoutRetry () = task {
        let sources, seeks, plays = fake [Ok chapter1; Ok chapter1] (Error(ReadError.Timeout "Seek"))
        let trace = ResizeArray<string>()
        let! result = Resume.execute trace.Add TimeProvider.System false "A" target sources ct
        Assert.Equal("uncertain", result.Status)
        Assert.Equal(1, result.SeekAttempts)
        Assert.Equal<int list>([12], List.ofSeq seeks)
        Assert.Empty plays
        Assert.Single(trace |> Seq.filter (fun line -> line.StartsWith("Sending Seek"))) |> ignore
        Assert.Contains(trace, fun line -> line.Contains("Timed out waiting for Seek"))
    }

    [<Theory>]
    [<InlineData(true, true, "resumed", 1)>]
    [<InlineData(true, false, "uncertain", 0)>]
    [<InlineData(false, true, "selected", 0)>]
    let playRequiresConfirmedTargetAndPreviouslyInactivePlayback wasPaused atTarget status expectedPlays = task {
        let before = if wasPaused then { chapter1 with State = Paused } else chapter1
        let after = { (if atTarget then chapter10 else chapter1) with State = Paused }
        let sources, seeks, plays = fake [Ok before; Ok before; Ok after] (Ok ())
        let! result = run target sources ct
        Assert.Equal<string>(status, result.Status)
        Assert.Single seeks |> ignore
        Assert.Equal<int>(expectedPlays, plays.Count)
    }

    [<Fact>]
    let missingDuplicateOrUnverifiedTargetStopsBeforeSeek () = task {
        for entries in [[entry 3 21; entry 12 99]
                        [entry 3 21; { Position = 12; Resources = [uri 30 3] }]
                        [entry 3 21; entry 12 30; entry 20 30]] do
            let sources, seeks, plays = fake [Ok { chapter1 with Queue = { queue with Entries = entries } }] (Ok ())
            let! result = run target sources ct
            Assert.Equal("rejected", result.Status)
            Assert.Empty seeks
            Assert.Empty plays
    }

    [<Fact>]
    let queueGroupAndPlaybackChangesStopBeforeSeek () = task {
        for verified in [Ok { chapter1 with Queue = { queue with UpdateId = 5u } }
                         Error "group changed"
                         Ok chapter10
                         Ok { chapter1 with Track = { chapter1.Track with Position = Some(TimeSpan.FromSeconds 15.) } }] do
            let sources, seeks, plays = fake [Ok chapter1; verified] (Ok ())
            let! result = run target sources ct
            Assert.Equal("rejected", result.Status)
            Assert.Empty seeks
            Assert.Empty plays
    }

    [<Fact>]
    let seekSendsTrackNumberOnceEvenOnRetryableHttpFailure () = task {
        let mutable calls = 0
        use handler = new DeviceDescriptionTests.Handler(fun request ct -> task {
            calls <- calls + 1
            let! body = request.Content.ReadAsStringAsync ct
            let action = XDocument.Parse(body).Descendants(XName.Get("Seek", SoapTests.endpoint.ServiceType)) |> Seq.exactlyOne
            Assert.Equal("0", action.Element(XName.Get "InstanceID").Value)
            Assert.Equal("TRACK_NR", action.Element(XName.Get "Unit").Value)
            Assert.Equal("12", action.Element(XName.Get "Target").Value)
            return SoapTests.http HttpStatusCode.ServiceUnavailable ""
        })
        use client = new HttpClient(handler)
        let! result = AvTransport.seekTrack client (TimeSpan.FromSeconds 1.) SoapTests.endpoint 12 ct
        Assert.True(Result.isError result)
        Assert.Equal(1, calls)
    }

    [<Theory>]
    [<InlineData("4", true, true)>]
    [<InlineData("5", true, false)>]
    [<InlineData("4", false, false)>]
    let browseRequiresConsistentPagesAndItemNumbers update validIndex expected = task {
        let endpoint = { SoapTests.endpoint with ServiceType = "urn:schemas-upnp-org:service:ContentDirectory:1" }
        let mutable calls = 0
        use handler = new DeviceDescriptionTests.Handler(fun request ct -> task {
            let! body = request.Content.ReadAsStringAsync ct
            calls <- calls + 1
            let start, count, revision = if calls = 1 then 0, 100, "4" else 100, 1, update
            Assert.Contains($"<StartingIndex>{start}</StartingIndex>", body)
            let ns = XNamespace.Get "urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/"
            let didl = XElement(ns + "DIDL-Lite")
            for position in start + 1 .. start + count do
                let index = if position = 101 && not validIndex then 100 else position
                didl.Add(XElement(ns + "item", XAttribute(XName.Get "id", $"Q:0/{index}"),
                                  XElement(ns + "res", uri position 2)))
            let response = SoapClient.envelope endpoint "BrowseResponse"
                               [ "Result", didl.ToString(); "NumberReturned", string count; "TotalMatches", "101"; "UpdateID", revision ]
            return SoapTests.http HttpStatusCode.OK response
        })
        use client = new HttpClient(handler)
        let! result = Queue.read client (TimeSpan.FromSeconds 1.) endpoint ct
        Assert.Equal<bool>(expected, Result.isOk result)
        Assert.Equal(2, calls)
        if expected then
            Assert.Equal<int list>([1..101], (StorageTests.unwrap result).Entries |> List.map _.Position)
    }
