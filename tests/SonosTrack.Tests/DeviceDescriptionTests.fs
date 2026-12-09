namespace SonosTrack.Tests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open SonosTrack
open Xunit

module DeviceDescriptionTests =
    let fixture () = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "device.xml"))
    let location = Uri "http://192.0.2.10:1400/xml/device.xml"
    let device = { Location = location; Usn = Some "uuid:RINCON_TEST01" }
    let parse xml =
        match DeviceDescription.parse location xml with
        | Ok player -> player
        | Error error -> failwithf "%A" error

    [<Fact>]
    let ``description uses root UDN room namespace and embedded services`` () =
        let player = fixture () |> parse
        Assert.Equal("RINCON_TEST01", player.Id)
        Assert.Equal("K\u00fcche", player.RoomName)
        Assert.Equal(RoomName, player.RoomNameOrigin)
        Assert.Equal("http://192.0.2.10:1500/base/transport/control", player.AvTransport.Value.ControlUrl.AbsoluteUri)
        Assert.Equal("http://192.0.2.10:1500/ZoneGroupTopology/Control", player.ZoneGroupTopology.Value.ControlUrl.AbsoluteUri)

    [<Fact>]
    let ``relative endpoints without URLBase use description location`` () =
        let player = (fixture ()).Replace("<URLBase>http://192.0.2.10:1500/base/</URLBase>", "") |> parse
        Assert.Equal("http://192.0.2.10:1400/xml/transport/control", player.AvTransport.Value.ControlUrl.AbsoluteUri)

    [<Fact>]
    let ``absolute service URL is preserved`` () =
        let player = (fixture ()).Replace("transport/control", "http://192.0.2.12:1234/control") |> parse
        Assert.Equal("http://192.0.2.12:1234/control", player.AvTransport.Value.ControlUrl.AbsoluteUri)

    [<Fact>]
    let ``missing room and friendlyName have explicit fallback origins`` () =
        let noRoom = (fixture ()).Replace("<roomName>K&#252;che</roomName>", "")
        let friendly = parse noRoom
        Assert.Equal(FriendlyName, friendly.RoomNameOrigin)
        Assert.Equal("Sonos Test", friendly.RoomName)
        let id = parse (noRoom.Replace("<friendlyName>Sonos Test</friendlyName>", ""))
        Assert.Equal(DeviceId, id.RoomNameOrigin)
        Assert.Equal(id.Id, id.RoomName)

    [<Fact>]
    let ``missing services remain explicit`` () =
        let player = (fixture ()).Replace("AVTransport:1", "Other:1") |> parse
        Assert.True player.AvTransport.IsNone
        Assert.True player.ZoneGroupTopology.IsSome

    [<Theory>]
    [<InlineData("<root>")>]
    [<InlineData("<root xmlns='wrong'><device /></root>")>]
    [<InlineData("<!DOCTYPE root [<!ENTITY test SYSTEM 'file:///private'>]><root>&test;</root>")>]
    let ``invalid XML namespaces and DTDs are rejected`` xml =
        Assert.True(Result.isError (DeviceDescription.parse location xml))

    type Handler(send: HttpRequestMessage -> CancellationToken -> Task<HttpResponseMessage>) =
        inherit HttpMessageHandler()
        override _.SendAsync(request, ct) = send request ct

    [<Fact>]
    let ``description HTTP transport retries transient failure once`` () = task {
        let mutable calls = 0
        use handler = new Handler(fun request _ ->
            calls <- calls + 1
            Assert.Equal(location, request.RequestUri)
            if calls = 1 then Task.FromException<HttpResponseMessage>(HttpRequestException "temporary")
            else Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent(fixture ()))))
        use client = new HttpClient(handler)
        let! result = DeviceDescription.load client (TimeSpan.FromSeconds 1.0) device CancellationToken.None
        Assert.True(Result.isOk result)
        Assert.Equal(2, calls)
    }

    [<Fact>]
    let ``bad XML is not retried`` () = task {
        let mutable calls = 0
        use handler = new Handler(fun _ _ ->
            calls <- calls + 1
            Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK, Content = new StringContent("<broken>"))))
        use client = new HttpClient(handler)
        let! result = DeviceDescription.load client (TimeSpan.FromSeconds 1.0) device CancellationToken.None
        Assert.True(Result.isError result)
        Assert.Equal(1, calls)
    }

    [<Theory>]
    [<InlineData(404, 1)>]
    [<InlineData(401, 1)>]
    [<InlineData(503, 2)>]
    let ``only transient HTTP statuses are retried`` status expectedCalls = task {
        let mutable calls = 0
        use handler = new Handler(fun _ _ ->
            calls <- calls + 1
            Task.FromResult(new HttpResponseMessage(enum<HttpStatusCode> status)))
        use client = new HttpClient(handler)
        let! result = DeviceDescription.load client (TimeSpan.FromSeconds 1.0) device CancellationToken.None
        Assert.True(Result.isError result)
        Assert.Equal(expectedCalls, calls)
    }

    [<Fact>]
    let ``per request timeout and cancellation are bounded`` () = task {
        let mutable calls = 0
        use handler = new Handler(fun _ ct -> task {
            calls <- calls + 1
            do! Task.Delay(Timeout.Infinite, ct)
            return new HttpResponseMessage(HttpStatusCode.OK)
        })
        use client = new HttpClient(handler)
        let! result = DeviceDescription.load client (TimeSpan.FromMilliseconds 30.0) device CancellationToken.None
        Assert.Equal(Error(ReadError.Timeout "Device Description"), result)
        Assert.Equal(2, calls)
        use cancelled = new CancellationTokenSource()
        cancelled.Cancel()
        let! cancelledResult = DeviceDescription.load client (TimeSpan.FromSeconds 3.0) device cancelled.Token
        Assert.True(Result.isError cancelledResult)
        Assert.InRange(calls, 2, 3)
    }
