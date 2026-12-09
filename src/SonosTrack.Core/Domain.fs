namespace SonosTrack

open System

type ServiceEndpoint = {
    ServiceType: string
    ControlUrl: Uri
}

type RoomNameOrigin = RoomName | TopologyName | FriendlyName | DeviceId

type PlayerRole =
    | RegularPlayer
    | BondedComponent of channels: string option
    | InvisiblePlayer
    | NetworkOnly

type SonosPlayer = {
    Id: string
    RoomName: string
    RoomNameOrigin: RoomNameOrigin
    DescriptionUrl: Uri
    AvTransport: ServiceEndpoint option
    ZoneGroupTopology: ServiceEndpoint option
    ParentPlayerId: string option
    Role: PlayerRole
}

type TopologyMember = {
    Id: string
    RoomName: string option
    Location: Uri option
    ParentPlayerId: string option
    Role: PlayerRole
}

type PlaybackGroup = {
    Id: string
    CoordinatorId: string
    Members: TopologyMember list
}

type ReadError =
    | Timeout of operation: string
    | NetworkError of message: string
    | SoapFault of code: string * message: string
    | InvalidResponse of message: string
    | Unsupported of feature: string
    | TopologyUnavailable of message: string

type PlaybackState =
    | Playing
    | Paused
    | Stopped
    | Transitioning
    | NoMedia
    | UnknownState of raw: string

type PlaybackSource = {
    Kind: string
    ServiceName: string option
}

type TrackInfo = {
    Album: string option
    AlbumTrackNumber: int option
    QueuePosition: int option
    Title: string option
    Artists: string list
    Source: PlaybackSource
    TrackUri: string option
    /// Raw DIDL identifiers: candidates only, not verified track/album identities.
    DidlItemId: string option
    DidlParentId: string option
    Position: TimeSpan option
    Duration: TimeSpan option
}

/// Independent of display warnings. Direct reads are never a tracking source.
type GroupingStatus = DirectDiagnostic | GroupingUnconfirmed | GroupingConfirmed | GroupingUnavailable | NotApplicable

type PlayerSnapshot = {
    Player: SonosPlayer
    CoordinatorId: string option
    Grouping: GroupingStatus
    ObservedAt: DateTimeOffset
    State: Result<PlaybackState, ReadError>
    Track: Result<TrackInfo option, ReadError>
    Warnings: string list
}

type DiscoveredDevice = {
    Location: Uri
    Usn: string option
}

type DiscoveryResult = {
    Devices: DiscoveredDevice list
    Warnings: string list
}

type DeviceResult = {
    Discovered: DiscoveredDevice
    Player: Result<SonosPlayer, ReadError>
}

type Inventory = {
    ObservedAt: DateTimeOffset
    Devices: DeviceResult list
    Warnings: string list
    DeadlineExceeded: bool
}

type GroupSnapshot = {
    Inventory: Inventory
    Players: PlayerSnapshot list
    Unresolved: (string * ReadError) list
    Warnings: string list
    DeadlineExceeded: bool
}

module Identity =
    let normalize (value: string) =
        let trimmed = value.Trim()
        let id =
            if trimmed.StartsWith("uuid:", StringComparison.OrdinalIgnoreCase) then trimmed.Substring(5)
            else trimmed
        id.ToUpperInvariant()

    let provisional (device: DiscoveredDevice) =
        device.Usn
        |> Option.map (fun usn -> normalize (usn.Split("::")[0]))
        |> Option.defaultWith (fun () -> device.Location.GetLeftPart(UriPartial.Path))
