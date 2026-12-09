namespace SonosTrack.Tests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open SonosTrack
open Xunit

module AvTransportTests =
    let player = { (DeviceDescriptionTests.fixture () |> DeviceDescriptionTests.parse) with AvTransport = Some SoapTests.endpoint }
    let read client ct = AvTransport.readPlayer client (TimeSpan.FromSeconds 1.0) player ct

    [<Theory>]
    [<InlineData(1, "PLAYING", 20, 2, 93)>]
    [<InlineData(2, "STOPPED", 1, 0, 19)>]
    [<InlineData(3, "PAUSED_PLAYBACK", 718, 182, 189)>]
    let ``anonymized LAN fixtures preserve observed states and metadata structure`` index state queue position duration = task {
        use handler = new DeviceDescriptionTests.Handler(fun request _ ->
            let action = (request.Headers.GetValues("SOAPACTION") |> Seq.exactlyOne).Trim('"').Split('#')[1]
            let file = Path.Combine(AppContext.BaseDirectory, "Fixtures", sprintf "lan-20260920-player%d-%s.xml" index action)
            Task.FromResult(SoapTests.http HttpStatusCode.OK (File.ReadAllText file)))
        use client = new HttpClient(handler)
        let! result = read client CancellationToken.None
        Assert.Empty result.Warnings
        match result.Track with
        | Ok(Some track) ->
            Assert.Equal(Some queue, track.QueuePosition)
            Assert.Equal(None, track.AlbumTrackNumber)
            Assert.Equal(Some "Anonymisiert", track.Title)
            Assert.Equal(Some "Anonymisiert", track.Album)
            Assert.Equal<string list>([ "Anonymisiert" ], track.Artists)
            Assert.Equal(Some(TimeSpan.FromSeconds(float position)), track.Position)
            Assert.Equal(Some(TimeSpan.FromSeconds(float duration)), track.Duration)
        | value -> failwithf "Unexpected %A" value
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        Assert.Equal(0, Output.player stdout stderr result)
        Assert.Contains("Status:      " + state, stdout.ToString())
        Assert.Contains(sprintf "Tracknummer: %d (Queue-Position; Album-Tracknummer unbekannt)" queue, stdout.ToString())
        Assert.Equal("", stderr.ToString())
    }

    [<Fact>]
    let ``no media is displayed with placeholders and is a successful read`` () = task {
        use handler = new DeviceDescriptionTests.Handler(fun request _ ->
            let action = request.Headers.GetValues("SOAPACTION") |> Seq.exactlyOne
            let xml =
                if action.Contains("GetTransportInfo") then SoapTests.response "GetTransportInfo" [ "CurrentTransportState", "NO_MEDIA_PRESENT" ]
                else SoapTests.response "GetPositionInfo" [ "Track", "0"; "TrackMetaData", ""; "TrackURI", ""; "RelTime", "00:00:00"; "TrackDuration", "00:00:00" ]
            Task.FromResult(SoapTests.http HttpStatusCode.OK xml))
        use client = new HttpClient(handler)
        let! result = read client CancellationToken.None
        Assert.Equal(Ok None, result.Track)
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        Assert.Equal(0, Output.player stdout stderr result)
        for line in [ "Status:      NO_MEDIA_PRESENT"; "Album:       —"; "Tracknummer: —"; "Titel:       —"; "Artist:      —"; "Quelle:      —" ] do
            Assert.Contains(line, stdout.ToString())
    }

    [<Theory>]
    [<InlineData("PLAYING")>]
    [<InlineData("PAUSED_PLAYBACK")>]
    [<InlineData("STOPPED")>]
    [<InlineData("TRANSITIONING")>]
    [<InlineData("NO_MEDIA_PRESENT")>]
    [<InlineData("VENDOR_STATE")>]
    let ``status and position are queried once in order and displayed independently`` state = task {
        let calls = ResizeArray<string>()
        use handler = new DeviceDescriptionTests.Handler(fun request _ ->
            let action = request.Headers.GetValues("SOAPACTION") |> Seq.exactlyOne
            calls.Add action
            let xml =
                if action.Contains("GetTransportInfo") then SoapTests.response "GetTransportInfo" [ "CurrentTransportState", state ]
                else SoapTests.response "GetPositionInfo" (MetadataTests.positionFields MetadataTests.metadata)
            Task.FromResult(SoapTests.http HttpStatusCode.OK xml))
        use client = new HttpClient(handler)
        let! result = read client CancellationToken.None
        Assert.Equal(2, calls.Count)
        Assert.Contains("GetTransportInfo", calls[0])
        Assert.Contains("GetPositionInfo", calls[1])
        let expected =
            match state with
            | "PLAYING" -> Playing | "PAUSED_PLAYBACK" -> Paused | "STOPPED" -> Stopped
            | "TRANSITIONING" -> Transitioning | "NO_MEDIA_PRESENT" -> NoMedia | raw -> UnknownState raw
        Assert.Equal(Ok expected, result.State)
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        Assert.Equal(0, Output.player stdout stderr result)
        Assert.Contains("Status:      " + state, stdout.ToString())
        Assert.Contains("Tracknummer: 7", stdout.ToString())
        Assert.Contains("Gruppenzuordnung nicht geprueft", stdout.ToString())
        if state = "STOPPED" then Assert.Contains("keine laufende Wiedergabe", stdout.ToString())
        Assert.DoesNotContain("secret", stdout.ToString() + stderr.ToString())
    }

    [<Theory>]
    [<InlineData(true)>]
    [<InlineData(false)>]
    let ``failed status or position does not discard successful half`` failStatus = task {
        use handler = new DeviceDescriptionTests.Handler(fun request _ ->
            let isStatus = (request.Headers.GetValues("SOAPACTION") |> Seq.exactlyOne).Contains("GetTransportInfo")
            if isStatus = failStatus then Task.FromResult(SoapTests.http HttpStatusCode.InternalServerError SoapTests.fault)
            else
                let xml =
                    if isStatus then SoapTests.response "GetTransportInfo" [ "CurrentTransportState", "PLAYING" ]
                    else SoapTests.response "GetPositionInfo" (MetadataTests.positionFields MetadataTests.metadata)
                Task.FromResult(SoapTests.http HttpStatusCode.OK xml))
        use client = new HttpClient(handler)
        let! result = read client CancellationToken.None
        Assert.Equal(failStatus, Result.isError result.State)
        Assert.Equal(not failStatus, Result.isError result.Track)
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        Assert.Equal(1, Output.player stdout stderr result)
        Assert.Contains("SOAP-Fehler 701", stderr.ToString())
        if failStatus then Assert.Contains("NICHT ERMITTELBAR", stdout.ToString())
    }

    [<Fact>]
    let ``malformed metadata is partial success with status and queue preserved`` () = task {
        use handler = new DeviceDescriptionTests.Handler(fun request _ ->
            let action = request.Headers.GetValues("SOAPACTION") |> Seq.exactlyOne
            let xml =
                if action.Contains("GetTransportInfo") then SoapTests.response "GetTransportInfo" [ "CurrentTransportState", "PAUSED_PLAYBACK" ]
                else SoapTests.response "GetPositionInfo" (MetadataTests.positionFields "<broken>")
            Task.FromResult(SoapTests.http HttpStatusCode.OK xml))
        use client = new HttpClient(handler)
        let! result = read client CancellationToken.None
        Assert.Equal(Ok Paused, result.State)
        Assert.True(Result.isOk result.Track)
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        Assert.Equal(1, Output.player stdout stderr result)
        Assert.Contains("17 (Queue-Position; Album-Tracknummer unbekannt)", stdout.ToString())
        Assert.Contains("DIDL-Lite", stderr.ToString())
    }

    [<Fact>]
    let ``missing AVTransport yields unsupported without network`` () = task {
        use handler = new DeviceDescriptionTests.Handler(fun _ _ -> failwith "network")
        use client = new HttpClient(handler)
        let! result = AvTransport.readPlayer client (TimeSpan.FromSeconds 1.0) { player with AvTransport = None } CancellationToken.None
        Assert.Equal(Error(Unsupported "AVTransport"), result.State)
        Assert.Equal(Error(Unsupported "AVTransport"), result.Track)
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        Assert.Equal(4, Output.player stdout stderr result)
    }

    [<Fact>]
    let ``cancellation during position preserves earlier state`` () = task {
        use cancel = new CancellationTokenSource()
        let mutable calls = 0
        use handler = new DeviceDescriptionTests.Handler(fun _ ct -> task {
            calls <- calls + 1
            if calls = 1 then
                return SoapTests.http HttpStatusCode.OK (SoapTests.response "GetTransportInfo" [ "CurrentTransportState", "PLAYING" ])
            else
                cancel.Cancel()
                do! Task.Delay(Timeout.Infinite, ct)
                return SoapTests.http HttpStatusCode.OK ""
        })
        use client = new HttpClient(handler)
        let! result = read client cancel.Token
        Assert.Equal(Ok Playing, result.State)
        Assert.Equal(Error(ReadError.Timeout "GetPositionInfo"), result.Track)
        Assert.Equal(2, calls)
    }

    [<Fact>]
    let ``missing state is not stopped`` () =
        let result = SoapTests.response "GetTransportInfo" [] |> SoapClient.parseResponse SoapTests.endpoint "GetTransportInfo" |> Result.bind AvTransport.parseState
        Assert.True(Result.isError result)
