namespace SonosTrack.Tests

open System
open System.Threading
open System.Threading.Tasks
open SonosTrack
open Xunit

module SnapshotTests =
    let player = DeviceDescriptionTests.fixture () |> DeviceDescriptionTests.parse
    let devices = [ 1..8 ] |> List.map (fun i -> { Location = Uri(sprintf "http://192.0.2.%d/device.xml" i); Usn = Some(string i) })
    let discover _ _ _ = Task.FromResult { Devices = devices; Warnings = [] }

    [<Fact>]
    let ``inventory deduplicates final UDN and retains unresolved discoveries`` () = task {
        let load device _ =
            if device = devices.Head then Task.FromResult(Error(InvalidResponse "broken"))
            else Task.FromResult(Ok player)
        let! result = Snapshot.inventoryWith discover load [] (TimeSpan.FromSeconds 4.0) CancellationToken.None
        Assert.Equal(2, result.Devices.Length)
        Assert.Single(result.Devices |> List.filter (fun d -> Result.isError d.Player)) |> ignore
    }

    [<Fact>]
    let ``at most four descriptions are loaded concurrently`` () = task {
        let gate = obj()
        let mutable active, highest = 0, 0
        let load device ct = task {
            lock gate (fun () -> active <- active + 1; highest <- max highest active)
            do! Task.Delay(30, ct)
            lock gate (fun () -> active <- active - 1)
            return Ok { player with Id = device.Usn.Value }
        }
        let! result = Snapshot.inventoryWith discover load [] (TimeSpan.FromSeconds 4.0) CancellationToken.None
        Assert.Equal(8, result.Devices.Length)
        Assert.InRange(highest, 2, 4)
    }

    [<Fact>]
    let ``overall cancellation preserves completed devices and marks pending ones`` () = task {
        use deadline = new CancellationTokenSource()
        let load device ct = task {
            if device = devices.Head then return Ok player
            else
                deadline.Cancel()
                do! Task.Delay(Timeout.Infinite, ct)
                return Ok player
        }
        let! result = Snapshot.inventoryWith discover load [] (TimeSpan.FromSeconds 4.0) deadline.Token
        Assert.True result.DeadlineExceeded
        Assert.Equal(8, result.Devices.Length)
        Assert.Single(result.Devices |> List.filter (fun d -> Result.isOk d.Player)) |> ignore
    }
