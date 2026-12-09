namespace SonosTrack.Storage

open System
open SonosTrack.Tracking

type StorageError =
    | InvalidPath
    | DatabaseMissing
    | WriterAlreadyRunning
    | UnsupportedSchema of version: int64
    | InvalidDatabase
    | DatabaseBusy
    | DatabaseFailure of code: int * extendedCode: int
    | IoFailure
    | Cancelled
    | InvalidInput
    | DestinationExists

type StorageOptions = { CommandTimeoutSeconds: int }

type ProgressEntry = { AlbumId: int64; TrackId: int64; Event: PlaybackEvent }

type AssignmentDiagnostic = {
    Id: int64
    CoordinatorId: string
    ObservedAtUtc: DateTimeOffset
    Code: string
    PreviousCoordinators: string list
}

exception internal StorageException of StorageError
