namespace SonosTrack.Tracking

open System
open SonosTrack

/// Keys are opaque, scoped identifiers, never queue positions or guessed album titles.
type ContentKey = private ContentKey of scope: string * value: string

module ContentKey =
    /// Lossless, scoped representation for persistence; construction remains identity-validated.
    let parts (ContentKey(scope, value)) = scope, value

type IdentityQuality = VerifiedExternalId | ExplicitAssignment | UniqueMetadataFallback

type ContentIdentity = private {
    AlbumKey: ContentKey
    TrackKey: ContentKey
    Quality: IdentityQuality
    Evidence: string
}

type IdentityIssue = MissingIdentity | AmbiguousIdentity | ConflictingIdentity | InvalidIdentity

module ContentIdentity =
    /// The resolver must establish stability/uniqueness first, including for a metadata fallback.
    /// Evidence names the verified rule or explicit mapping; it must contain no credentials/URIs.
    let create scope album track quality evidence =
        let values = [ scope; album; track; evidence ]
        if values |> List.exists String.IsNullOrWhiteSpace then Error InvalidIdentity
        else
            Ok { AlbumKey = ContentKey(scope.Trim(), album.Trim())
                 TrackKey = ContentKey(scope.Trim(), track.Trim())
                 Quality = quality; Evidence = evidence.Trim() }

    let album identity = identity.AlbumKey
    let track identity = identity.TrackKey
    let quality identity = identity.Quality
    let evidence identity = identity.Evidence
    let sameTrack left right = left.AlbumKey = right.AlbumKey && left.TrackKey = right.TrackKey

/// Allowlisted metadata: no raw URI, DIDL identifier or error payload crosses this boundary.
type TrackMetadata = {
    Album: string option
    Title: string option
    Artists: string list
    AlbumTrackNumber: int option
    QueuePosition: int option
    Source: PlaybackSource
}

type ObservationIssue =
    | DirectRead
    | UnconfirmedGrouping
    | MissingCoordinator
    | ConflictingGroupData
    | StateUnavailable
    | NotPlaying
    | TrackUnavailable
    | MissingTrack
    | ExcludedSource
    | UnresolvedIdentity of IdentityIssue

type ObservationQuality = Ready | Skipped of ObservationIssue list

type PlaybackObservation = {
    CoordinatorId: string
    MemberIds: Set<string>
    Rooms: string list
    ObservedAtUtc: DateTimeOffset
    State: PlaybackState option
    Identity: ContentIdentity option
    Metadata: TrackMetadata option
    Quality: ObservationQuality
}

type EventReason = InitialObservation | TrackChanged
type StreamContinuity = Established | AmbiguousBaseline

type StreamState = {
    /// Stable across an unambiguous coordinator handover.
    StreamId: string
    CoordinatorId: string
    MemberIds: Set<string>
    LastIdentity: ContentIdentity
    LastSeenUtc: DateTimeOffset
    Continuity: StreamContinuity
}

type PlaybackEvent = {
    /// State-owned sequence, to persist atomically with stream state in M3.
    Sequence: int64
    StreamId: string
    CoordinatorId: string
    Identity: ContentIdentity
    ObservedAtUtc: DateTimeOffset
    Rooms: string list
    Metadata: TrackMetadata option
    Reason: EventReason
}

type TrackingState = {
    Streams: Map<string, StreamState>
    Progress: Map<ContentKey, PlaybackEvent>
    NextSequence: int64
    NextStreamSequence: int64
}

type TrackingDiagnostic =
    | ObservationSkipped of coordinatorId: string * issues: ObservationIssue list
    | DuplicateCoordinator of coordinatorId: string
    | StaleObservation of coordinatorId: string
    | AmbiguousStreamAssignment of coordinatorId: string * previousCoordinators: string list
    | StreamReassigned of previousCoordinator: string * coordinatorId: string

type TrackingResult = {
    State: TrackingState
    Events: PlaybackEvent list
    Diagnostics: TrackingDiagnostic list
}
