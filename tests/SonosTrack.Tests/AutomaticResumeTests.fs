namespace SonosTrack.Tests

open System
open System.Net
open System.Threading
open System.Xml.Linq
open SonosTrack
open SonosTrack.Worker
open Xunit

module AutomaticResumeTests =
    let private now = DateTimeOffset(2026, 12, 9, 20, 0, 0, TimeSpan.Zero)
    let private room = "RINCON_TEST"
    let private group =
        { Id = "group"; CoordinatorId = room
          Members = [{ Id = room; RoomName = None; Location = None; ParentPlayerId = None; Role = RegularPlayer }] }
    let private field value seq stamp =
        { Value = value; Sequence = seq; ChangedAt = now.AddSeconds(stamp) }
    let private resource = "x-sonos-http:tr-flac:40.mp3?sid=2"
    let private previous =
        { AlbumId = 1L; Group = group; ObservedAt = now.AddSeconds(-3.)
          Frame = { QueueVersion = 6u; QueueChange = field "6" 0u -20.; Source = field "old" 0u -20.
                    TrackUri = "old"; Position = 17; State = "PLAYING" } }
    let private started =
        { AlbumId = 2L; Group = group; ObservedAt = now
          Frame = { QueueVersion = 7u; QueueChange = field "7" 1u -1.; Source = field "new" 1u -1.
                    TrackUri = resource; Position = 1; State = "PLAYING" } }

    [<Fact>]
    let newAlbumRequiresQueueAndSourceChangeToAnInitialTrack () =
        Assert.Equal(None, AlbumStart.rejectionReason now previous started)
        let invalid =
            [ "same_album", { started with AlbumId = previous.AlbumId }
              "group_changed", { started with Group = { group with Id = "new-group" } }
              "not_playing", { started with Frame = { started.Frame with State = "PAUSED_PLAYBACK" } }
              "not_first_track", { started with Frame = { started.Frame with Position = 3 } }
              "queue_unchanged", { started with Frame = { started.Frame with QueueVersion = previous.Frame.QueueVersion } }
              "source_unchanged", { started with Frame = { started.Frame with Source = previous.Frame.Source } }
              "initial_event", { started with Frame = { started.Frame with QueueChange = field "7" 0u -1. } }
              "event_before_baseline", { started with Frame = { started.Frame with Source = field "new" 1u -5. } }
              "events_out_of_sync", { started with Frame = { started.Frame with Source = field "new" 1u 0.; QueueChange = field "7" 1u -3. } } ]
        for reason, sample in invalid do Assert.Equal(Some reason, AlbumStart.rejectionReason now previous sample)
        Assert.Equal(Some "event_outside_start_window", AlbumStart.rejectionReason (now.AddSeconds 30.) previous started)

    [<Fact>]
    let checksBothTheCurrentEventAndTheRealQueueBeforeSeek () =
        let snapshot =
            { Queue = { UpdateId = 7u; Entries = [] }
              Services = Set.singleton "2"; State = Playing; Timestamp = 0L
              Track = { Metadata.emptyTrack with QueuePosition = Some 1; TrackUri = Some resource } }
        Assert.True(AlbumStart.stillSelected now started started.Frame snapshot)
        Assert.False(AlbumStart.stillSelected now started { started.Frame with Position = 3 } snapshot)
        Assert.False(AlbumStart.stillSelected now started { started.Frame with Source = field "newer" 2u 0. } snapshot)
        Assert.False(AlbumStart.stillSelected now started started.Frame { snapshot with Queue = { snapshot.Queue with UpdateId = 8u } })
        Assert.False(AlbumStart.stillSelected (now.AddSeconds 30.) started started.Frame snapshot)

    let private notification (contents: string) =
        let e = XNamespace.Get "urn:schemas-upnp-org:event-1-0"
        XElement(e + "propertyset", XElement(e + "property", XElement(XName.Get "LastChange", contents))).ToString()

    [<Fact>]
    let queueNotificationsIgnoreOtherQueuesAndRejectSequenceGaps () =
        let stream = EventStream(IPAddress.Loopback, "QueueID", TimeProvider.System)
        let body = notification """<Event><QueueID val="0"><UpdateID val="6"/></QueueID><QueueID val="1"><UpdateID val="40"/></QueueID></Event>"""
        let unrelated = notification """<Event><QueueID val="1"><UpdateID val="41"/></QueueID></Event>"""
        Assert.True(stream.Bind("uuid:queue"))
        Assert.True(stream.Receive("uuid:queue", 0u, body))
        Assert.True(stream.Receive("uuid:queue", 1u, unrelated))
        Assert.True(stream.Receive("uuid:queue", 1u, unrelated))
        let version = (stream.Read() |> Option.get)["UpdateID"]
        Assert.Equal("6", version.Value)
        Assert.Equal(0u, version.Sequence)
        Assert.False(stream.Receive("uuid:queue", 3u, body))
        Assert.True(stream.Read().IsNone)
        Assert.False(stream.Healthy)

    [<Fact>]
    let subscriptionsCannotReclassifyTheirInitialPlaybackAsANewStart () =
        let stream = EventStream(IPAddress.Loopback, "InstanceID", TimeProvider.System)
        let body = notification $"""<Event><InstanceID val="0"><CurrentTrack val="1"/><TransportState val="PLAYING"/><AVTransportURI val="x-rincon-queue:{room}#0"/><EnqueuedTransportURI val="x-rincon-cpcontainer:album"/><CurrentTrackURI val="{resource}"/></InstanceID></Event>"""
        Assert.True(stream.Receive("uuid:transport", 0u, body))
        Assert.True(stream.Bind("uuid:transport"))
        let transport = stream.Read() |> Option.get
        let value = AlbumStart.tryFrame room transport (Map.ofList ["UpdateID", field "7" 0u -1.]) |> Option.get
        Assert.Equal(Some "initial_event", AlbumStart.rejectionReason now previous { started with Frame = value })
        Assert.False(stream.Bind("uuid:other"))
        Assert.True(stream.Read().IsNone)

    [<Fact>]
    let consumedStartPersistsAcrossWriterRestart () =
        use db = new StorageTests.TestDatabase()
        let start = Guid.NewGuid()
        let ct = CancellationToken.None
        do
            use writer = StorageTests.openWriter db.Path
            Assert.Equal(Ok true, writer.ConsumeAlbumStart(start, room, started.AlbumId, now, ct))
        use reopened = StorageTests.openWriter db.Path
        Assert.Equal(Ok false, reopened.ConsumeAlbumStart(start, room, started.AlbumId, now, ct))
        Assert.Equal(Ok true, reopened.ConsumeAlbumStart(Guid.NewGuid(), room, started.AlbumId, now, ct))
        Assert.Empty(SonosTrack.Storage.Database.listProgress db.Path |> StorageTests.unwrap)
