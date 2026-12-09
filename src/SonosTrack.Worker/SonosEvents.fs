namespace SonosTrack.Worker

open System
open System.Collections.Concurrent
open System.Globalization
open System.IO
open System.Net
open System.Net.Http
open System.Threading
open System.Threading.Tasks
open System.Xml.Linq
open Microsoft.AspNetCore.Builder
open Microsoft.AspNetCore.Hosting
open Microsoft.AspNetCore.Http
open Microsoft.Extensions.Logging
open SonosTrack

type EventField = { Value: string; Sequence: uint32; ChangedAt: DateTimeOffset }

module SonosEvents =
    let transport = "urn:schemas-upnp-org:service:AVTransport:1"
    let queue = "urn:schemas-sonos-com:service:Queue:1"
    let private eventNs = XNamespace.Get "urn:schemas-upnp-org:event-1-0"

    let parse (item: string) (text: string) =
        let attribute name (node: XElement) =
            node.Attribute(XName.Get name) |> Option.ofObj |> Option.map _.Value
        let number name (node: XElement) = attribute "val" node = Some name
        XmlParsing.parse text |> Result.toOption
        |> Option.bind (fun envelope ->
            if envelope.Root.Name <> eventNs + "propertyset" then None
            else
                envelope.Root.Elements(eventNs + "property") |> Seq.collect _.Elements()
                |> Seq.filter (fun element -> element.Name.LocalName = "LastChange")
                |> Seq.tryExactlyOne |> Option.bind (fun element -> XmlParsing.parse element.Value |> Result.toOption))
        |> Option.bind (fun payload ->
            let nodes = payload.Root.Elements() |> Seq.filter (fun node -> node.Name.LocalName = item && number "0" node) |> Seq.toList
            match nodes with
            | [node] ->
                let expected =
                    if item = "QueueID" then ["UpdateID"]
                    else ["AVTransportURI"; "EnqueuedTransportURI"; "CurrentTrackURI"; "CurrentTrack"; "TransportState"]
                node.Elements() |> Seq.choose (fun field ->
                    let name = field.Name.LocalName
                    if List.contains name expected then attribute "val" field |> Option.map (fun value -> name, value) else None)
                |> Map.ofSeq |> Some
            | [] -> Some Map.empty // An event for another queue or instance still advances the subscription sequence.
            | _ -> None)

type EventStream(address: IPAddress, item: string, clock: TimeProvider) =
    let gate = obj()
    let mutable sid = None
    let mutable lastSequence = None
    let mutable valid = true
    let mutable fields = Map.empty

    member _.Address = address
    member _.Healthy = lock gate (fun () -> valid)
    member _.Read() =
        lock gate (fun () -> if valid && lastSequence.IsSome then Some fields else None)

    member _.Bind(id: string) =
        lock gate (fun () ->
            if sid |> Option.exists ((<>) id) then valid <- false
            sid <- Some id
            valid)

    member _.Receive(id: string, sequence: uint32, body: string) =
        lock gate (fun () ->
            if sid |> Option.exists ((<>) id) then false
            elif not valid then false
            elif lastSequence = Some sequence then true
            else
                let expected = lastSequence |> Option.map (fun seq -> if seq = UInt32.MaxValue then 1u else seq + 1u) |> Option.defaultValue 0u
                match SonosEvents.parse item body with
                | Some updates when sequence = expected ->
                    lastSequence <- Some sequence
                    sid <- Some id
                    let now = clock.GetUtcNow()
                    for KeyValue(name, value) in updates do
                        if fields |> Map.tryFind name |> Option.forall (fun old -> old.Value <> value) then
                            fields <- Map.add name { Value = value; Sequence = sequence; ChangedAt = now } fields
                    true
                | _ -> valid <- false; false)

type GenaSubscription = { Path: string; Endpoint: Uri; Sid: string; ExpiresAt: DateTimeOffset; Stream: EventStream }

type SonosEventListener private (app: WebApplication, client: HttpClient, clock: TimeProvider, callbacks: ConcurrentDictionary<string, EventStream>) =
    static member Start(address: IPAddress, clock: TimeProvider, ct: CancellationToken) = task {
        let builder = WebApplication.CreateSlimBuilder()
        builder.Logging.ClearProviders() |> ignore
        builder.WebHost.ConfigureKestrel(fun server ->
            server.Listen(address, 0)
            server.Limits.MaxRequestBodySize <- Nullable (512L * 1024L)
            server.Limits.RequestHeadersTimeout <- TimeSpan.FromSeconds 3.
            server.Limits.KeepAliveTimeout <- TimeSpan.FromSeconds 5.) |> ignore
        let app = builder.Build()
        let callbacks = ConcurrentDictionary<string, EventStream>()
        let notify (context: HttpContext) = task {
            let header name = context.Request.Headers[name].ToString()
            match callbacks.TryGetValue(context.Request.Path.Value) with
            | true, stream when context.Request.Method = "NOTIFY" && context.Connection.RemoteIpAddress = stream.Address
                                && header "NT" = "upnp:event" && header "NTS" = "upnp:propchange" ->
                match UInt32.TryParse(header "SEQ", NumberStyles.None, CultureInfo.InvariantCulture), header "SID" with
                | (true, seq), sid when sid.StartsWith("uuid:", StringComparison.Ordinal) && sid.Length <= 128 ->
                    try
                        use deadline = CancellationTokenSource.CreateLinkedTokenSource context.RequestAborted
                        deadline.CancelAfter(TimeSpan.FromSeconds 2.)
                        use reader = new StreamReader(context.Request.Body)
                        let! body = reader.ReadToEndAsync deadline.Token
                        context.Response.StatusCode <- if stream.Receive(sid, seq, body) then 200 else 412
                    with :? IOException | :? OperationCanceledException ->
                        context.Response.StatusCode <- 400
                | _ -> context.Response.StatusCode <- 400
            | _ -> context.Response.StatusCode <- 404
        }
        app.Run(RequestDelegate(fun context -> notify context :> Task))
        try
            do! app.StartAsync ct
            let client = new HttpClient(new HttpClientHandler(UseProxy = false, AllowAutoRedirect = false), Timeout = Timeout.InfiniteTimeSpan)
            return new SonosEventListener(app, client, clock, callbacks)
        with error ->
            do! app.DisposeAsync().AsTask()
            return raise error
    }

    member _.Subscribe(endpoint: Uri, item, ct: CancellationToken) = task {
        match IPAddress.TryParse endpoint.Host with
        | true, address when endpoint.Scheme = Uri.UriSchemeHttp && endpoint.UserInfo = "" ->
            let path = "/sonos/" + Guid.NewGuid().ToString("N")
            let stream = EventStream(address, item, clock)
            callbacks[path] <- stream
            let mutable subscribed = false
            try
                try
                    use request = new HttpRequestMessage(HttpMethod("SUBSCRIBE"), endpoint)
                    request.Headers.Add("CALLBACK", "<" + Uri(Uri(Seq.exactlyOne app.Urls), path).AbsoluteUri + ">")
                    request.Headers.Add("NT", "upnp:event")
                    request.Headers.Add("TIMEOUT", "Second-900")
                    let requestedAt = clock.GetUtcNow()
                    use! response = client.SendAsync(request, ct)
                    match response.IsSuccessStatusCode, response.Headers.TryGetValues("SID"), response.Headers.TryGetValues("TIMEOUT") with
                    | true, (true, ids), (true, timeouts) ->
                        match Seq.tryExactlyOne ids, Seq.tryExactlyOne timeouts with
                        | Some sid, Some timeout when sid.StartsWith("uuid:", StringComparison.Ordinal) && sid.Length <= 128
                                                       && timeout.StartsWith("Second-", StringComparison.OrdinalIgnoreCase) ->
                            match Int32.TryParse(timeout.Substring(7), NumberStyles.None, CultureInfo.InvariantCulture) with
                            | true, seconds when seconds > 0 && stream.Bind sid ->
                                subscribed <- true
                                return Some { Path = path; Endpoint = endpoint; Sid = sid; Stream = stream
                                              ExpiresAt = requestedAt.AddSeconds(float (min seconds 900)) }
                            | _ -> return None
                        | _ -> return None
                    | _ -> return None
                with :? HttpRequestException | :? OperationCanceledException -> return None
            finally
                if not subscribed then callbacks.TryRemove path |> ignore
        | _ -> return None
    }

    member _.Unsubscribe(subscription: GenaSubscription) = task {
        callbacks.TryRemove subscription.Path |> ignore
        try
            use deadline = new CancellationTokenSource(TimeSpan.FromSeconds 1.)
            use request = new HttpRequestMessage(HttpMethod("UNSUBSCRIBE"), subscription.Endpoint)
            request.Headers.Add("SID", subscription.Sid)
            use! response = client.SendAsync(request, deadline.Token)
            ()
        with :? HttpRequestException | :? OperationCanceledException -> ()
    }

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            client.Dispose()
            app.DisposeAsync()
