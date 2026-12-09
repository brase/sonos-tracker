# Fixture provenance

`device.xml` is synthetic. Tests also build synthetic SOAP and DIDL
examples from short XML strings or XML APIs.

## Playback responses

The six `lan-20260920-player*-*.xml` fixtures came from read-only
`GetTransportInfo` and `GetPositionInfo` calls with `InstanceID=0` on
September 20, 2026. All responses returned HTTP 200 and parsed without
warnings.

| Fixture prefix | Model | Firmware | Reported state | Queue position |
| --- | --- | --- | --- | --- |
| lan-20260920-player1 | Sonos Play:3 | 86.10-80260 | PLAYING | 20 |
| lan-20260920-player2 | Sonos Play:1 | 86.10-80260 | STOPPED | 1 |
| lan-20260920-player3 | Sonos Play:1 | 86.10-80260 | PAUSED_PLAYBACK | 718 |

The player numbers are fixture labels. The capture covered direct reads.
Group assignment and comparisons with the Sonos app were outside its scope.

Before saving, the capture replaced item ID, parent ID, and other
identifying attributes. Titles, albums, and creators were replaced with
the placeholder `Anonymisiert`. URI paths, IDs, and query parameters were
removed. The fixtures retain URI schemes, XML namespaces, element
structure, empty values, `protocolInfo`, states, numbers, and times.
The XML was reserialized and only the sanitized responses were saved.

The three position responses omit `upnp:originalTrackNumber`. `Track`
contains the queue position. Artist comes from `dc:creator`. DIDL-Lite is
escaped once in `TrackMetaData`. Timestamps use one-digit hours such as
`0:03:09`. Stopped playback can still return loaded track metadata.
The `x-sonos-http` scheme alone leaves the service unknown.

## Group topology

`topology-components.xml` is synthetic. It covers stereo bonds with
`ChannelMapSet`, surround components with `Satellite` and `HTSatChanMapSet`,
a bridge, and unavailable devices. Its structural reference is
[SoCo's group topology parser](https://github.com/SoCo/SoCo/blob/master/soco/zonegroupstate.py).

`lan-20261008-topology.xml` came from a read-only `GetZoneGroupState` query
on October 8, 2026. It contains four players in three groups. The
two-player group has coordinator `RINCON_ANON01` and member
`RINCON_ANON04`. The user confirmed the grouping. The capture covered
group topology without track changes or regrouping.

`tools/CaptureTopology.fsx` assigns consistent aliases and documentation
addresses to device IDs, group IDs, room names, and device URLs. It keeps
the structure and attributes needed for routing and roles, including
aliased channel maps. It discards firmware, boot, network, and other
attributes. The alias numbers are independent of the playback fixtures.

## Playback source classification

`source-reference-cases.xml` is synthetic. Its radio, local library,
line-in, and TV examples follow the URI documentation and source mappings
in [SoCo's core module](https://github.com/SoCo/SoCo/blob/master/soco/core.py).
Addresses, paths, and IDs are examples. These source types are covered by
reference and regression tests.

Ordinary HTTP(S) URLs, queue and group URIs, unknown schemes, and invalid
or blank values have an unknown source. The `x-sonos-http` scheme is
classified as streaming. Provider identity requires separate evidence.
