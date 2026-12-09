namespace SonosTrack.Tests

open System
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Xml.Linq
open SonosTrack
open Xunit

module TopologyTests =
    let parse xml = Topology.parse xml |> function Ok groups -> groups | Error e -> failwithf "%A" e
    let fixture () = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "topology-components.xml"))

    let lanFixture () = File.ReadAllText(Path.Combine(AppContext.BaseDirectory, "Fixtures", "lan-20261008-topology.xml"))

    [<Fact>]
    let ``anonymized LAN topology preserves four players in three groups`` () =
        let groups = lanFixture () |> parse
        Assert.Equal(3, groups.Length)
        Assert.Equal(4, (Topology.members groups).Length)
        let paired = groups |> List.find (fun g -> g.Members.Length = 2)
        Assert.Equal("RINCON_ANON01", paired.CoordinatorId)
        Assert.Contains(paired.Members, fun m -> m.Id = "RINCON_ANON04")
        Assert.All(Topology.members groups, fun m ->
            Assert.Equal(RegularPlayer, m.Role)
            Assert.StartsWith("192.0.2.", m.Location.Value.Host))

    [<Fact>]
    let ``stereo satellites bridge and vanished devices are distinguished`` () =
        let groups = fixture () |> parse
        let members = Topology.members groups |> List.map (fun m -> m.Id, m) |> Map.ofList
        Assert.Equal(3, groups.Length)
        Assert.Equal(7, members.Count)
        Assert.Equal(Some "RINCON_A", members["RINCON_B"].ParentPlayerId)
        Assert.Equal(BondedComponent(Some "RF,RF"), members["RINCON_B"].Role)
        Assert.Equal(Some "RINCON_D", members["RINCON_E"].ParentPlayerId)
        Assert.Equal(BondedComponent(Some "LR"), members["RINCON_E"].Role)
        Assert.Equal(NetworkOnly, members["RINCON_G"].Role)
        Assert.Equal(1500, members["RINCON_A"].Location.Value.Port)
        Assert.Equal(RegularPlayer, members["RINCON_C"].Role)

    [<Theory>]
    [<InlineData("ZoneGroups")>]
    [<InlineData("ZoneGroupState")>]
    let ``legacy roots and normalized identities are supported`` root =
        let groups = parse ($"<{root}><ZoneGroup ID='one' Coordinator='uuid:rincon_a'><ZoneGroupMember UUID='rincon_a' ZoneName='A &amp; B'/></ZoneGroup></{root}>")
        Assert.Equal("RINCON_A", groups.Head.CoordinatorId)
        Assert.Equal("RINCON_A", groups.Head.Members.Head.Id)
        Assert.Equal(Some "A & B", groups.Head.Members.Head.RoomName)
        Assert.Equal(None, groups.Head.Members.Head.Location)

    [<Theory>]
    [<InlineData("<wrong/>")>]
    [<InlineData("<ZoneGroupState><ZoneGroups/></ZoneGroupState>")>]
    [<InlineData("<ZoneGroups><ZoneGroup ID='x'><ZoneGroupMember UUID='A'/></ZoneGroup></ZoneGroups>")>]
    [<InlineData("<ZoneGroups><ZoneGroup ID='x' Coordinator='A'><ZoneGroupMember/></ZoneGroup></ZoneGroups>")>]
    [<InlineData("<ZoneGroups><ZoneGroup ID='x' Coordinator='A'><ZoneGroupMember UUID='A'/><ZoneGroupMember UUID='uuid:a'/></ZoneGroup></ZoneGroups>")>]
    [<InlineData("<!DOCTYPE x [<!ENTITY e SYSTEM 'file:///private'>]><ZoneGroups>&e;</ZoneGroups>")>]
    let ``malformed unsafe and ambiguous topology is rejected`` xml =
        Assert.True(Result.isError(Topology.parse xml))

    [<Fact>]
    let ``invisible member does not imply parent and unsafe location is not followed`` () =
        let groups = parse "<ZoneGroups><ZoneGroup ID='x' Coordinator='A'><ZoneGroupMember UUID='A' Invisible='1' Location='file:///secret'/></ZoneGroup></ZoneGroups>"
        let memberInfo = groups.Head.Members.Head
        Assert.Equal(InvisiblePlayer, memberInfo.Role)
        Assert.Equal(None, memberInfo.ParentPlayerId)
        Assert.Equal(None, memberInfo.Location)

    [<Fact>]
    let ``fingerprint ignores ordering but detects coordinator and bond changes`` () =
        let groups = fixture () |> parse
        let reordered = groups |> List.rev |> List.map (fun g -> { g with Members = List.rev g.Members })
        Assert.True(Topology.fingerprint groups = Topology.fingerprint reordered)
        let changed = { groups.Head with CoordinatorId = "RINCON_C" } :: groups.Tail
        Assert.False(Topology.fingerprint groups = Topology.fingerprint changed)

    [<Fact>]
    let ``topology SOAP has no arguments and inner XML is decoded exactly once`` () = task {
        let endpoint = { SoapTests.endpoint with ServiceType = "urn:schemas-upnp-org:service:ZoneGroupTopology:1" }
        use handler = new DeviceDescriptionTests.Handler(fun request ct -> task {
            Assert.Equal(endpoint.ControlUrl, request.RequestUri)
            Assert.Equal("\"" + endpoint.ServiceType + "#GetZoneGroupState\"", request.Headers.GetValues("SOAPACTION") |> Seq.exactlyOne)
            let! xml = request.Content.ReadAsStringAsync ct
            let action = XDocument.Parse(xml).Descendants(XName.Get("GetZoneGroupState", endpoint.ServiceType)) |> Seq.exactlyOne
            Assert.Empty(action.Elements())
            return SoapTests.http HttpStatusCode.OK (SoapClient.envelope endpoint "GetZoneGroupStateResponse" [ "ZoneGroupState", (fixture ()).Replace("Kueche", "A &amp; B") ])
        })
        use client = new HttpClient(handler)
        let player = { AvTransportTests.player with ZoneGroupTopology = Some endpoint }
        let! result = Topology.read client (TimeSpan.FromSeconds 1.0) player CancellationToken.None
        match result with
        | Ok groups -> Assert.Equal(Some "A & B", (Topology.members groups |> List.find (fun m -> m.Id = "RINCON_C")).RoomName)
        | Error e -> failwithf "%A" e
    }
