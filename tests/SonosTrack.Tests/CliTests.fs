namespace SonosTrack.Tests

open System
open System.IO
open System.Net
open System.Threading
open SonosTrack
open Xunit

module CliTests =
    [<Fact>]
    let ``player ID is normalized and default selects all players`` () =
        match Cli.parse [| "--player"; "uuid:rincon_test01" |], Cli.parse [||] with
        | Ok(Cli.Run selected), Ok(Cli.Run defaults) ->
            Assert.Equal(Some "RINCON_TEST01", selected.PlayerId)
            Assert.Equal(None, defaults.PlayerId)
        | value -> failwithf "Unexpected %A" value

    [<Fact>]
    let ``player selection rejects missing empty and duplicate IDs`` () =
        for args in [ [| "--player" |]; [| "--player"; "uuid:" |]; [| "--player"; "--verbose" |]; [| "--player"; "A"; "--player"; "B" |] ] do
            Assert.True(Result.isError(Cli.parse args))

    [<Fact>]
    let ``help never enumerates interfaces or touches network`` () = task {
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let! code = Cli.executeWith (fun () -> failwith "interface access") (fun _ _ _ -> failwith "network")
                        stdout stderr [| "--help" |] CancellationToken.None
        Assert.Equal(0, code)
        Assert.Contains("--interface", stdout.ToString())
        Assert.Equal("", stderr.ToString())
    }

    [<Theory>]
    [<InlineData("0")>]
    [<InlineData("-1")>]
    [<InlineData("NaN")>]
    [<InlineData("Infinity")>]
    [<InlineData("1,5")>]
    [<InlineData("word")>]
    let ``invalid discovery windows are rejected before network access`` value = task {
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let! code = Cli.executeWith (fun () -> failwith "interface access") (fun _ _ _ -> failwith "network")
                        stdout stderr [| "--discovery-timeout"; value |] CancellationToken.None
        Assert.Equal(2, code)
        Assert.Equal("", stdout.ToString())
        Assert.NotEmpty(stderr.ToString())
    }

    [<Theory>]
    [<InlineData("::1")>]
    [<InlineData("127.1")>]
    [<InlineData("example.com")>]
    let ``interface requires dotted IPv4 address`` value =
        Assert.True(Result.isError(Cli.parse [| "--interface"; value |]))

    [<Fact>]
    let ``nonlocal interface is rejected before discovery`` () = task {
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let! code = Cli.executeWith (fun () -> [ IPAddress.Parse "192.0.2.1" ]) (fun _ _ _ -> failwith "network")
                        stdout stderr [| "--interface"; "192.0.2.2" |] CancellationToken.None
        Assert.Equal(2, code)
    }

    let inventory devices warnings deadline =
        { ObservedAt = DateTimeOffset.Now; Devices = devices; Warnings = warnings; DeadlineExceeded = deadline }
    let result player = { Discovered = DeviceDescriptionTests.device; Player = player }

    [<Fact>]
    let ``inventory sorting is stable and diagnostics go to stderr`` () =
        let first = { SnapshotTests.player with RoomName = "A"; Id = "ONE" }
        let last = { first with RoomName = "Z"; Id = "TWO" }
        use stdout = new StringWriter()
        use stderr = new StringWriter()
        let code = Output.inventory stdout stderr true (inventory [ result(Ok last); result(Ok first) ] [] false)
        Assert.Equal(0, code)
        Assert.True(stdout.ToString().IndexOf("ONE") < stdout.ToString().IndexOf("TWO"))
        Assert.DoesNotContain("erfolgreich gelesen", stdout.ToString())
        Assert.Contains("erfolgreich gelesen", stderr.ToString())

    [<Fact>]
    let ``inventory reports no devices partial success and total failure`` () =
        let code devices warnings deadline =
            use stdout = new StringWriter()
            use stderr = new StringWriter()
            Output.inventory stdout stderr false (inventory devices warnings deadline)
        let success = result(Ok SnapshotTests.player)
        let failure = result(Error(InvalidResponse "broken"))
        Assert.Equal(3, code [] [] false)
        Assert.Equal(4, code [] [ "socket failed" ] false)
        Assert.Equal(4, code [ failure ] [] false)
        Assert.Equal(1, code [ success; failure ] [] false)
        Assert.Equal(1, code [ success ] [] true)
        Assert.Equal(1, code [ result(Ok { SnapshotTests.player with AvTransport = None }) ] [] false)
