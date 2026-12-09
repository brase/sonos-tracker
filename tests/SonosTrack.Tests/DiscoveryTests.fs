namespace SonosTrack.Tests

open System
open System.Diagnostics
open System.Net
open System.Text
open System.Threading
open System.Threading.Tasks
open SonosTrack
open Xunit

module DiscoveryTests =
    let packet =
        "HTTP/1.1 200 OK\r\nlOcAtIoN: http://192.0.2.10:1500/device.xml\r\nst: "
        + Discovery.searchTarget + "\r\nusn: uuid:TEST::" + Discovery.searchTarget + "\r\n\r\n"

    [<Fact>]
    let ``mixed case headers and nonstandard ports are supported`` () =
        let found = Discovery.parseResponse packet |> Option.get
        Assert.Equal(1500, found.Location.Port)
        Assert.StartsWith("uuid:TEST", found.Usn.Value)

    [<Theory>]
    [<InlineData("")>]
    [<InlineData("NOTIFY * HTTP/1.1\r\n")>]
    [<InlineData("HTTP/1.1 200 OK\r\nLOCATION: file:///etc/passwd\r\n\r\n")>]
    [<InlineData("HTTP/1.1 500 ERROR\r\nLOCATION: http://192.0.2.10/\r\n\r\n")>]
    let ``malformed or unrelated responses are ignored`` packet =
        Assert.True((Discovery.parseResponse packet).IsNone)

    [<Fact>]
    let ``conflicting headers and non-http locations are rejected`` () =
        Assert.True((Discovery.parseResponse (packet.Replace("\r\nusn:", "\r\nLOCATION: http://192.0.2.20/\r\nusn:"))).IsNone)
        Assert.True((Discovery.parseResponse (packet.Replace("http://192.0.2.10:1500/device.xml", "file:///device.xml"))).IsNone)

    [<Fact>]
    let ``duplicates from multiple interfaces are removed`` () =
        let device = Discovery.parseResponse packet |> Option.get
        let sameId = { device with Location = Uri "http://192.0.2.11/device.xml" }
        let sameLocation = { device with Usn = None }
        Assert.Single(Discovery.deduplicate [ device; device; sameId; sameLocation ]) |> ignore

    [<Fact>]
    let ``search has required CRLF framing`` () =
        let text = Encoding.ASCII.GetString Discovery.searchPacket
        Assert.EndsWith("\r\n\r\n", text)
        Assert.Contains("MX: 2\r\n", text)
        Assert.DoesNotContain("\n", text.Replace("\r\n", ""))

    [<Fact>]
    let ``discovery sends twice closes socket and retains answers at deadline`` () = task {
        let mutable sent, received, closed = 0, 0, false
        let create _ : Discovery.Transport =
            { Send = fun _ _ -> sent <- sent + 1; Task.CompletedTask
              Receive = fun ct -> task {
                  received <- received + 1
                  if received <= 2 then return packet
                  else
                      do! Task.Delay(Timeout.Infinite, ct)
                      return ""
              }
              Close = fun () -> closed <- true }
        let watch = Stopwatch.StartNew()
        let! result = Discovery.discoverWith create [ IPAddress.Loopback ] (TimeSpan.FromMilliseconds 150.0) CancellationToken.None
        Assert.Single(result.Devices) |> ignore
        Assert.Equal(2, sent)
        Assert.True closed
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds 3.0)
        Assert.Empty result.Warnings
    }

    [<Fact>]
    let ``external cancellation closes transport promptly`` () = task {
        use cancellation = new CancellationTokenSource()
        let mutable closed = false
        let create _ : Discovery.Transport =
            { Send = fun _ _ -> cancellation.Cancel(); Task.CompletedTask
              Receive = fun ct -> task {
                  do! Task.Delay(Timeout.Infinite, ct)
                  return ""
              }
              Close = fun () -> closed <- true }
        let! result = Discovery.discoverWith create [ IPAddress.Loopback ] (TimeSpan.FromSeconds 20.0) cancellation.Token
        Assert.Empty result.Devices
        Assert.True closed
    }
