namespace SonosTrack.Tests

open System
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open SonosTrack
open Xunit

module SoapTests =
    let endpoint = { ServiceType = "urn:schemas-upnp-org:service:AVTransport:1"; ControlUrl = Uri "http://192.0.2.10:1500/custom/control" }
    let response action fields = SoapClient.envelope endpoint (action + "Response") fields
    let http status body = new HttpResponseMessage(status, Content = new StringContent(body))
    let invoke client ct = SoapClient.invoke client (TimeSpan.FromSeconds 1.0) endpoint "GetTransportInfo" [ "InstanceID", "0" ] ct
    let fault = """<s:Envelope xmlns:s="http://schemas.xmlsoap.org/soap/envelope/"><s:Body><s:Fault><faultcode>s:Client</faultcode><faultstring>UPnPError</faultstring><detail><UPnPError xmlns="urn:schemas-upnp-org:control-1-0"><errorCode>701</errorCode><errorDescription>Transition not available</errorDescription></UPnPError></detail></s:Fault></s:Body></s:Envelope>"""

    [<Fact>]
    let ``SOAP request uses discovered endpoint action namespace and InstanceID`` () = task {
        use handler = new DeviceDescriptionTests.Handler(fun request ct -> task {
            Assert.Equal(HttpMethod.Post, request.Method)
            Assert.Equal(endpoint.ControlUrl, request.RequestUri)
            Assert.Equal("\"" + endpoint.ServiceType + "#GetTransportInfo\"", request.Headers.GetValues("SOAPACTION") |> Seq.exactlyOne)
            Assert.Equal("text/xml", request.Content.Headers.ContentType.MediaType)
            Assert.Equal("utf-8", request.Content.Headers.ContentType.CharSet.Trim('"'))
            let! body = request.Content.ReadAsStringAsync ct
            let document = XDocument.Parse body
            let action = document.Descendants(XName.Get("GetTransportInfo", endpoint.ServiceType)) |> Seq.exactlyOne
            Assert.Equal("0", action.Element(XName.Get "InstanceID").Value)
            Assert.Single(action.Elements()) |> ignore
            return http HttpStatusCode.OK (response "GetTransportInfo" [ "CurrentTransportState", "PLAYING" ])
        })
        use client = new HttpClient(handler)
        let! result = invoke client CancellationToken.None
        Assert.True(Result.isOk result)
    }

    [<Theory>]
    [<InlineData(500)>]
    [<InlineData(503)>]
    [<InlineData(200)>]
    let ``UPnP faults preserve code and action and are never retried`` status = task {
        let mutable calls = 0
        use handler = new DeviceDescriptionTests.Handler(fun _ _ ->
            calls <- calls + 1
            Task.FromResult(http (enum<HttpStatusCode> status) fault))
        use client = new HttpClient(handler)
        let! result = invoke client CancellationToken.None
        match result with
        | Error(SoapFault(code, message)) ->
            Assert.Equal("701", code)
            Assert.Contains("GetTransportInfo", message)
            Assert.Contains("Transition not available", message)
        | _ -> failwithf "Unexpected %A" result
        Assert.Equal(1, calls)
    }

    [<Theory>]
    [<InlineData("<broken>")>]
    [<InlineData("<Envelope><Body /></Envelope>")>]
    [<InlineData("<!DOCTYPE root [<!ENTITY e SYSTEM 'file:///private'>]><root>&e;</root>")>]
    let ``invalid XML and SOAP envelopes are not retried`` xml = task {
        let mutable calls = 0
        use handler = new DeviceDescriptionTests.Handler(fun _ _ ->
            calls <- calls + 1
            Task.FromResult(http HttpStatusCode.OK xml))
        use client = new HttpClient(handler)
        let! result = invoke client CancellationToken.None
        Assert.True(Result.isError result)
        Assert.Equal(1, calls)
    }

    [<Fact>]
    let ``wrong action or service response is rejected`` () =
        let xml = response "GetPositionInfo" []
        Assert.True(Result.isError(SoapClient.parseResponse endpoint "GetTransportInfo" xml))
        let xml = (response "GetTransportInfo" []).Replace("AVTransport:1", "AVTransport:2")
        Assert.True(Result.isError(SoapClient.parseResponse endpoint "GetTransportInfo" xml))

    [<Theory>]
    [<InlineData(404, 1)>]
    [<InlineData(503, 2)>]
    let ``HTTP errors have bounded retry and no response body in diagnostics`` status expected = task {
        let mutable calls = 0
        use handler = new DeviceDescriptionTests.Handler(fun _ _ ->
            calls <- calls + 1
            Task.FromResult(http (enum<HttpStatusCode> status) "secret-token"))
        use client = new HttpClient(handler)
        let! result = invoke client CancellationToken.None
        Assert.Equal(expected, calls)
        match result with
        | Error(NetworkError message) -> Assert.DoesNotContain("secret-token", message)
        | _ -> failwithf "Unexpected %A" result
    }

    [<Fact>]
    let ``transient network failure retries once`` () = task {
        let mutable calls = 0
        use handler = new DeviceDescriptionTests.Handler(fun _ _ ->
            calls <- calls + 1
            if calls = 1 then Task.FromException<HttpResponseMessage>(HttpRequestException "token")
            else Task.FromResult(http HttpStatusCode.OK (response "GetTransportInfo" [ "CurrentTransportState", "STOPPED" ])))
        use client = new HttpClient(handler)
        let! result = invoke client CancellationToken.None
        Assert.True(Result.isOk result)
        Assert.Equal(2, calls)
    }

    [<Fact>]
    let ``timeouts retry once but caller cancellation never retries`` () = task {
        let mutable calls = 0
        use handler = new DeviceDescriptionTests.Handler(fun _ ct -> task {
            calls <- calls + 1
            do! Task.Delay(Timeout.Infinite, ct)
            return http HttpStatusCode.OK ""
        })
        use client = new HttpClient(handler, Timeout = Timeout.InfiniteTimeSpan)
        let! result = SoapClient.invoke client (TimeSpan.FromMilliseconds 25.0) endpoint "GetPositionInfo" [] CancellationToken.None
        Assert.Equal(Error(ReadError.Timeout "GetPositionInfo"), result)
        Assert.Equal(2, calls)
        use cancelled = new CancellationTokenSource()
        cancelled.Cancel()
        let! result = invoke client cancelled.Token
        Assert.Equal(Error(ReadError.Timeout "GetTransportInfo"), result)
        Assert.Equal(2, calls)
        use cancelInFlight = new CancellationTokenSource(TimeSpan.FromMilliseconds 25.0)
        let! result = invoke client cancelInFlight.Token
        Assert.Equal(Error(ReadError.Timeout "GetTransportInfo"), result)
        Assert.Equal(3, calls)
    }
