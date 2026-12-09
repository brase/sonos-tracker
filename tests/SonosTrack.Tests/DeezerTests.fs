namespace SonosTrack.Tests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Xunit
open SonosTrack
open SonosTrack.Identity
open SonosTrack.Tracking
open SonosTrack.Capture

module DeezerTests =
    let private ids = Set.singleton "2"
    let private record : CatalogTrack =
        { TrackId = 123L; AlbumId = 45L; Title = "Chapter"; ShortTitle = None; TitleVersion = None
          Album = "Book"; Artists = [|"Author"|] }
    let private track = { Metadata.emptyTrack with
                            Album = Some "Book"; Title = Some "Chapter"; Artists = ["Author"]
                            TrackUri = Some "x-sonos-http:tr-flac%3a123.mp3?sid=2&flags=32&sn=7"
                            Source = { Kind = "Streaming"; ServiceName = None } }
    let private json = """{"id":123,"title":"Chapter","album":{"id":45,"title":"Book"},"artist":{"name":"Author"}}"""
    let private episodeJson =
        """{"id":123,"title":"Kapitel 04: Meister des Lichts Folge 241","title_short":"Kapitel 04: Meister des Lichts","title_version":"Folge 241","album":{"id":45,"title":"Folge 241: Meister des Lichts"},"artist":{"name":"Die drei ???"}}"""
    let private episodeTrack =
        { track with Album = Some "Folge 241: Meister des Lichts"; Title = Some "Kapitel 04: Meister des Lichts"; Artists = ["Die drei ???"] }
    let private resolve current = Deezer.resolve ids (fun _ -> Some record) current
    let private unwrap = function Ok value -> value | Error error -> failwithf "%A" error

    [<Theory>]
    [<InlineData("x-sonos-http:tr-flac%3a123.mp3?sid=2&sn=0")>]
    [<InlineData("x-sonos-http:tr-flac:123.flac?flags=1&sid=2&sn=99")>]
    let ``observed candidate ignores account and playback flags`` uri =
        Assert.Equal(Some 123L, Deezer.candidate ids {track with TrackUri = Some uri})

    [<Theory>]
    [<InlineData("x-sonos-http:tr-flac:123.mp3?sid=3")>]
    [<InlineData("x-sonos-http:tr-flac:123.mp3?sid=2&sid=2")>]
    [<InlineData("x-sonos-http:tr-flac:123.mp3?sid=2&flags=1&flags=2")>]
    [<InlineData("x-sonos-http:tr-flac:123.mp3?sn=0")>]
    [<InlineData("x-sonos-http:tr-flac:123.mp3?sid=2#0")>]
    [<InlineData("x-sonos-http:tr-flac%253a123.mp3?sid=2")>]
    [<InlineData("x-sonos-http:tr-flac:0.mp3?sid=2")>]
    [<InlineData("x-sonos-http:tr-flac:0123.mp3?sid=2")>]
    [<InlineData("x-sonos-http:tr-flac:9999999999999999999.mp3?sid=2")>]
    [<InlineData("https://api.deezer.com/track/123?sid=2")>]
    [<InlineData("x-sonos-http:other:123.mp3?sid=2")>]
    [<InlineData("x-sonos-http:tr-flac:123.mp3?sid=2&broken")>]
    let ``unknown ambiguous and malformed candidates are rejected`` uri =
        Assert.True (Deezer.candidate ids {track with TrackUri = Some uri}).IsNone

    [<Fact>]
    let ``unverified service and excluded source never resolve`` () =
        Assert.True (Deezer.candidate Set.empty track).IsNone
        Assert.True (Deezer.candidate ids {track with Source = {Kind="Radio"; ServiceName=None}}).IsNone
        Assert.Equal(Error MissingIdentity, Deezer.resolve Set.empty (fun _ -> failwith "must not lookup") track)

    [<Fact>]
    let ``service number comes from advertised Deezer descriptor`` () =
        let xml = XElement.Parse """<ListAvailableServicesResponse><AvailableServiceDescriptorList>&lt;Services&gt;&lt;Service Id="7" Name="Deezer"/&gt;&lt;Service Id="2" Name="Other"/&gt;&lt;/Services&gt;</AvailableServiceDescriptorList></ListAvailableServicesResponse>"""
        Assert.Equal<Set<string>>(Set.singleton "7", Deezer.serviceIds xml)
        Assert.Empty (Deezer.serviceIds (XElement.Parse "<response/>"))

    [<Fact>]
    let ``API album ID and track ID define identity independently of queue and placeholders`` () =
        let first = resolve {track with QueuePosition = Some 1; DidlItemId = Some "-1"; DidlParentId = Some "-1"} |> unwrap
        let second = resolve {track with QueuePosition = Some 28; DidlItemId = Some "0"; DidlParentId = Some "0"} |> unwrap
        Assert.Equal(("deezer", "45"), ContentIdentity.album first |> ContentKey.parts)
        Assert.Equal(("deezer", "123"), ContentIdentity.track first |> ContentKey.parts)
        Assert.True (ContentIdentity.sameTrack first second)
        Assert.Equal(VerifiedExternalId, ContentIdentity.quality first)

    [<Fact>]
    let ``two editions with same metadata remain separate by API album ID`` () =
        let first = resolve track |> unwrap
        let other = Deezer.resolve ids (fun _ -> Some {record with AlbumId=46L}) track |> unwrap
        Assert.NotEqual(ContentIdentity.album first, ContentIdentity.album other)

    [<Theory>]
    [<InlineData("album")>]
    [<InlineData("title")>]
    [<InlineData("artist")>]
    let ``metadata disagreement fails closed`` field =
        let changed = match field with "album" -> {track with Album=Some "Other"} | "title" -> {track with Title=Some "Other"} | _ -> {track with Artists=["Other"]}
        Assert.Equal(Error ConflictingIdentity, resolve changed)

    [<Fact>]
    let ``missing metadata and missing cache do not invent identity`` () =
        Assert.Equal(Error MissingIdentity, resolve {track with Album=None})
        Assert.Equal(Error MissingIdentity, resolve {track with Artists=[]})
        Assert.Equal(Error MissingIdentity, Deezer.resolve ids (fun _ -> None) track)
        Assert.Equal(Error InvalidIdentity, Deezer.resolve ids (fun _ -> Some {record with TrackId=999L}) track)

    [<Fact>]
    let ``strict API parsing checks returned numeric IDs and completeness`` () =
        Assert.Equal(record, Deezer.parseTrack 123L json |> unwrap)
        Assert.True (Deezer.parseTrack 124L json |> Result.isError)
        for invalid in ["{}"; "null"; "{\"error\":{\"message\":\"secret\"}}"; json.Replace("\"id\":45", "\"id\":0"); json.Replace("\"Chapter\"", "\"\"")] do
            Assert.True (Deezer.parseTrack 123L invalid |> Result.isError)

    [<Fact>]
    let exactEpisodeShortTitleIdentifiesTheSameTrackAsTheFullTitle () =
        let entry = Deezer.parseTrack 123L episodeJson |> unwrap
        let resolveEpisode = Deezer.resolve ids (fun _ -> Some entry)
        let short = resolveEpisode episodeTrack |> unwrap
        let full = resolveEpisode { episodeTrack with Title = Some entry.Title } |> unwrap
        Assert.True(ContentIdentity.sameTrack short full)
        Assert.Equal(("deezer", "45"), ContentIdentity.album short |> ContentKey.parts)
        Assert.Equal(("deezer", "123"), ContentIdentity.track short |> ContentKey.parts)
        Assert.Contains("episode-short-title-match", ContentIdentity.evidence short)

    [<Theory>]
    [<InlineData("Folge 242: Meister des Lichts", "Kapitel 04: Meister des Lichts", "Folge 241", "Kapitel 04: Meister des Lichts Folge 241")>]
    [<InlineData("Folge 241: Meister des Lichts", "Kapitel 05: Meister des Lichts", "Folge 241", "Kapitel 04: Meister des Lichts Folge 241")>]
    [<InlineData("Folge 241: Meister des Lichts", "Kapitel 04: Meister des Lichts", "Folge 242", "Kapitel 04: Meister des Lichts Folge 242")>]
    [<InlineData("Folge 241: Meister des Lichts", "Kapitel 04: Meister des Lichts", "Folge 241", "Kapitel 04: Meister des Lichts Folge 241 Bonus")>]
    let episodeShortTitleRequiresExactSupportingFields album sonosTitle version fullTitle =
        let original = Deezer.parseTrack 123L episodeJson |> unwrap
        let entry = { original with Album = album; TitleVersion = Some version; Title = fullTitle }
        let observation = { episodeTrack with Album = Some album; Title = Some sonosTitle }
        Assert.Equal(Error ConflictingIdentity, Deezer.resolve ids (fun _ -> Some entry) observation)

    [<Fact>]
    let episodeShortTitleStillRequiresAValidIdAndMatchingAlbumAndArtist () =
        let entry = Deezer.parseTrack 123L episodeJson |> unwrap
        let resolveEpisode = Deezer.resolve ids (fun _ -> Some entry)
        Assert.Equal(Error ConflictingIdentity, resolveEpisode { episodeTrack with Album = Some "Folge 241: Anderer Titel" })
        Assert.Equal(Error ConflictingIdentity, resolveEpisode { episodeTrack with Artists = ["Other"] })
        Assert.Equal(Error InvalidIdentity, Deezer.resolve ids (fun _ -> Some { entry with TrackId = 124L }) episodeTrack)
        Assert.Equal(Error ConflictingIdentity, Deezer.resolve ids (fun _ -> Some { entry with ShortTitle = None }) episodeTrack)
        Assert.Equal(Error ConflictingIdentity, Deezer.resolve ids (fun _ -> Some { entry with TitleVersion = None }) episodeTrack)

    [<Fact>]
    let malformedOptionalFieldsLeaveExactFullTitleMatchingAvailable () =
        let entry = Deezer.parseTrack 123L (json.Replace("\"title\":\"Chapter\"", "\"title\":\"Chapter\",\"title_short\":[],\"title_version\":null")) |> unwrap
        Assert.Equal(record, entry)
        Assert.True(Deezer.resolve ids (fun _ -> Some entry) track |> Result.isOk)

    type private FakeHandler(work: HttpRequestMessage -> CancellationToken -> Task<HttpResponseMessage>) =
        inherit HttpMessageHandler()
        override _.SendAsync(request, ct) = work request ct

    [<Fact>]
    let ``only numeric ID is sent to fixed Deezer host with no query or credentials`` () = task {
        use handler = new FakeHandler(fun request _ ->
            Assert.Equal(HttpMethod.Get, request.Method)
            Assert.Equal("https://api.deezer.com/track/123", request.RequestUri.AbsoluteUri)
            Assert.Null request.Headers.Authorization
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(json))))
        use client = new HttpClient(handler)
        let! result = Deezer.fetchTrack client 123L CancellationToken.None
        Assert.Equal(record, result |> unwrap)
    }

    [<Theory>]
    [<InlineData(302)>]
    [<InlineData(429)>]
    [<InlineData(503)>]
    let ``HTTP failure never becomes identity`` status = task {
        use handler = new FakeHandler(fun _ _ -> Task.FromResult(new HttpResponseMessage(enum<HttpStatusCode> status)))
        use client = new HttpClient(handler)
        let! result = Deezer.fetchTrack client 123L CancellationToken.None
        Assert.Equal(Error(HttpFailure(status, None)), result)
    }

    [<Fact>]
    let responseReportsRetryAfterSecondsAndHttpDate() = task {
        let now = DateTimeOffset(2026, 12, 8, 12, 0, 0, TimeSpan.Zero)
        let clock = { new TimeProvider() with override _.GetUtcNow() = now }
        for header, expected in [ "120", Some(TimeSpan.FromSeconds 120.)
                                  now.AddSeconds(90.).ToString("R"), Some(TimeSpan.FromSeconds 90.)
                                  "invalid", None ] do
            use handler = new FakeHandler(fun _ _ ->
                let response = new HttpResponseMessage(HttpStatusCode.TooManyRequests)
                response.Headers.TryAddWithoutValidation("Retry-After", header) |> ignore
                Task.FromResult response)
            use client = new HttpClient(handler)
            let! result = Deezer.fetchTrackWith clock client 123L CancellationToken.None
            Assert.Equal(Error(HttpFailure(429, expected)), result)
    }

    [<Fact>]
    let ``oversized body and cancellation are controlled`` () = task {
        use handler = new FakeHandler(fun _ _ -> Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(String('x',262145)))))
        use client = new HttpClient(handler)
        let! result = Deezer.fetchTrack client 123L CancellationToken.None
        Assert.Equal(Error InvalidCatalogResponse, result)
        use cancellation = new CancellationTokenSource()
        cancellation.Cancel()
        let! cancelled = Deezer.fetchTrack client 123L cancellation.Token
        Assert.Equal(Error LookupCancelled, cancelled)
    }

    [<Fact>]
    let ``catalog survives disk reload without URI or query payloads`` () =
        let directory = Path.Combine(Path.GetTempPath(), "sonos-catalog-" + Guid.NewGuid().ToString("N"))
        Directory.CreateDirectory directory |> ignore
        let path = Path.Combine(directory,"catalog.json")
        try
            let cache = CatalogCache.load path
            cache.Add(record.TrackId, record)
            CatalogCache.save path cache
            let restored = CatalogCache.load path
            Assert.Equal(record, restored[123L])
            let persisted = File.ReadAllText path
            Assert.DoesNotContain("x-sonos", persisted)
            Assert.DoesNotContain("sn=", persisted)
            File.WriteAllText(path, "{\"SchemaVersion\":99,\"Tracks\":[]}")
            Assert.Throws<InvalidOperationException>(fun () -> CatalogCache.load path |> ignore) |> ignore
        finally Directory.Delete(directory, true)
