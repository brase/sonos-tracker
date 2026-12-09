namespace SonosTrack.Tests

open System
open SonosTrack
open Xunit

module MetadataTests =
    let didl fields = """<DIDL-Lite xmlns="urn:schemas-upnp-org:metadata-1-0/DIDL-Lite/" xmlns:dc="http://purl.org/dc/elements/1.1/" xmlns:upnp="urn:schemas-upnp-org:metadata-1-0/upnp/"><item id="test" parentID="0" restricted="true">""" + fields + "</item></DIDL-Lite>"
    let metadata = didl "<dc:title>Die Tür &amp; das &amp;lt;Zeichen&amp;gt;</dc:title><upnp:album>Hörbuch</upnp:album><upnp:originalTrackNumber>7</upnp:originalTrackNumber><upnp:artist>Erste Stimme</upnp:artist><upnp:artist>Zweite Stimme</upnp:artist><dc:creator>Fallback</dc:creator>"
    let positionFields metadata = [ "Track", "17"; "TrackDuration", "01:02:03"; "TrackMetaData", metadata; "TrackURI", "x-test:track?token=secret"; "RelTime", "00:04:05" ]
    let position fields =
        SoapTests.response "GetPositionInfo" fields
        |> SoapClient.parseResponse SoapTests.endpoint "GetPositionInfo"
        |> Result.bind AvTransport.parsePosition
    let getTrack = function
        | Ok(Some track, warnings) -> track, warnings
        | value -> failwithf "Unexpected %A" value

    [<Fact>]
    let ``escaped DIDL preserves umlauts literal entities artists and separate track numbers`` () =
        let track, warnings = position (positionFields metadata) |> getTrack
        Assert.Equal(Some "Die Tür & das &lt;Zeichen&gt;", track.Title)
        Assert.Equal(Some "Hörbuch", track.Album)
        Assert.Equal<string list>([ "Erste Stimme"; "Zweite Stimme" ], track.Artists)
        Assert.Equal(Some 7, track.AlbumTrackNumber)
        Assert.Equal(Some 17, track.QueuePosition)
        Assert.Equal(Some(TimeSpan(0, 4, 5)), track.Position)
        Assert.Equal(Some(TimeSpan(1, 2, 3)), track.Duration)
        Assert.Equal("Unbekannt", track.Source.Kind)
        Assert.Empty warnings

    [<Theory>]
    [<InlineData("")>]
    [<InlineData(" ")>]
    [<InlineData("NOT_IMPLEMENTED")>]
    let ``missing metadata remains a valid partial track`` value =
        let track, warnings = position (positionFields value) |> getTrack
        Assert.Equal(None, track.Title)
        Assert.Equal(Some 17, track.QueuePosition)
        Assert.Empty warnings

    [<Fact>]
    let ``creator fallback ignores empty artists and fields`` () =
        let xml = didl "<dc:title>NOT_IMPLEMENTED</dc:title><upnp:album> </upnp:album><upnp:artist> </upnp:artist><dc:creator>A</dc:creator><dc:creator>B</dc:creator>"
        let track, _ = position (positionFields xml) |> getTrack
        Assert.Equal(None, track.Title)
        Assert.Equal(None, track.Album)
        Assert.Equal<string list>([ "A"; "B" ], track.Artists)

    [<Theory>]
    [<InlineData("0")>]
    [<InlineData("-1")>]
    [<InlineData("7/20")>]
    [<InlineData("999999999999999")>]
    [<InlineData("NOT_IMPLEMENTED")>]
    let ``invalid album and queue numbers are not invented`` value =
        let xml = didl ("<upnp:originalTrackNumber>" + value + "</upnp:originalTrackNumber>")
        let fields = positionFields xml |> List.map (fun (name, field) -> name, if name = "Track" then value else field)
        let track, _ = position fields |> getTrack
        Assert.Equal(None, track.AlbumTrackNumber)
        Assert.Equal(None, track.QueuePosition)

    [<Theory>]
    [<InlineData("<broken>")>]
    [<InlineData("<DIDL-Lite xmlns='wrong'><item /></DIDL-Lite>")>]
    [<InlineData("<!DOCTYPE root [<!ENTITY e SYSTEM 'file:///private'>]><root>&e;</root>")>]
    let ``bad metadata preserves queue URI and position with warning`` xml =
        let track, warnings = position (positionFields xml) |> getTrack
        Assert.Equal(Some 17, track.QueuePosition)
        Assert.True track.TrackUri.IsSome
        Assert.True track.Position.IsSome
        Assert.Single warnings |> ignore

    [<Fact>]
    let ``empty track and zero timestamps mean no media but empty response is an error`` () =
        Assert.Equal(Ok(None, []), position [ "Track", "0"; "TrackMetaData", "NOT_IMPLEMENTED"; "TrackURI", ""; "RelTime", "00:00:00"; "TrackDuration", "00:00:00" ])
        Assert.True(Result.isError(position []))

    [<Theory>]
    [<InlineData("NOT_IMPLEMENTED")>]
    [<InlineData("-01:00:00")>]
    [<InlineData("00:60:00")>]
    [<InlineData("999999999999999999:00:00")>]
    [<InlineData("9223372036854775807:00:00")>]
    let ``invalid times are optional`` value =
        let track, _ = position [ "Track", "1"; "RelTime", value; "TrackDuration", value ] |> getTrack
        Assert.Equal(None, track.Position)
        Assert.Equal(None, track.Duration)

    [<Fact>]
    let ``long audiobook durations can exceed 24 hours`` () =
        let track, _ = position [ "Track", "1"; "TrackDuration", "120:05:06" ] |> getTrack
        Assert.Equal(Some(TimeSpan.FromHours(120.0) + TimeSpan(0, 5, 6)), track.Duration)
