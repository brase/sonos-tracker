namespace SonosTrack.Tests

open System
open System.IO
open System.Xml.Linq
open SonosTrack
open Xunit

module SourceResolverTests =
    [<Fact>]
    let ``reference URI fixtures distinguish kinds without assuming providers`` () =
        let xml = XDocument.Load(Path.Combine(AppContext.BaseDirectory, "Fixtures", "source-reference-cases.xml"))
        for case in xml.Root.Elements(XName.Get "Case") do
            let source = SourceResolver.resolve (Some(case.Attribute(XName.Get "uri").Value))
            Assert.Equal(case.Attribute(XName.Get "kind").Value, source.Kind)
            Assert.Equal(None, source.ServiceName)

    [<Theory>]
    [<InlineData(1)>]
    [<InlineData(2)>]
    [<InlineData(3)>]
    let ``real LAN responses prove streaming but not Deezer or another provider`` index =
        let path = Path.Combine(AppContext.BaseDirectory, "Fixtures", sprintf "lan-20260920-player%d-GetPositionInfo.xml" index)
        let track, warnings = File.ReadAllText path |> SoapClient.parseResponse SoapTests.endpoint "GetPositionInfo"
                              |> Result.bind AvTransport.parsePosition |> MetadataTests.getTrack
        Assert.Equal("Streaming", track.Source.Kind)
        Assert.Equal(None, track.Source.ServiceName)
        Assert.Equal("Streaming (Dienst unbekannt)", SourceResolver.display track.Source)
        Assert.Empty warnings

    [<Theory>]
    [<InlineData(null)>]
    [<InlineData("")>]
    [<InlineData("NOT_IMPLEMENTED")>]
    [<InlineData("x-sonos-http:")>]
    [<InlineData("x-sonos-http:bad value")>]
    [<InlineData("x-sonos-http:bad\u0001value")>]
    [<InlineData("x-sonos-http-fake:value")>]
    [<InlineData("https://example.invalid/x-rincon-stream:fake")>]
    [<InlineData("x-rincon-queue:RINCON_FAKE?url=x-sonos-http:fake")>]
    let ``missing malformed and misleading URIs stay unknown`` uri =
        Assert.Equal(SourceResolver.unknown, SourceResolver.resolve (Some uri))
        Assert.Equal(SourceResolver.unknown, SourceResolver.resolve None)

    [<Fact>]
    let ``scheme matching is case insensitive but payload service IDs never select provider`` () =
        let source = SourceResolver.resolve (Some " X-SONOS-HTTP:ANONYMIZED?sid=2&provider=Deezer ")
        Assert.Equal("Streaming", source.Kind)
        Assert.Equal(None, source.ServiceName)

    [<Fact>]
    let ``metadata does not claim a provider and broken metadata does not prevent URI classification`` () =
        let fields xml = [ "Track", "1"; "TrackURI", "x-sonos-http:ANONYMIZED"; "TrackMetaData", xml ]
        let track, _ = MetadataTests.position (fields (MetadataTests.didl "<dc:title>Deezer</dc:title><upnp:album>Spotify</upnp:album>")) |> MetadataTests.getTrack
        Assert.Equal(None, track.Source.ServiceName)
        let track, warnings = MetadataTests.position (fields "<broken>") |> MetadataTests.getTrack
        Assert.Equal("Streaming", track.Source.Kind)
        Assert.Single warnings |> ignore

    [<Fact>]
    let ``display keeps source kind and optional service separate`` () =
        Assert.Equal("Streaming (Beispieldienst)", SourceResolver.display { Kind = "Streaming"; ServiceName = Some "Beispieldienst" })
        Assert.Equal("Radio (Dienst unbekannt)", SourceResolver.display { Kind = "Radio"; ServiceName = None })
        Assert.Equal("Unbekannt", SourceResolver.display SourceResolver.unknown)
