namespace SonosTrack

open System
open System.Net.Http
open System.Text
open System.Threading
open System.Xml.Linq

module SoapClient =
    let private soap = XNamespace.Get "http://schemas.xmlsoap.org/soap/envelope/"
    let private control = XNamespace.Get "urn:schemas-upnp-org:control-1-0"

    let envelope (endpoint: ServiceEndpoint) action (arguments: (string * string) list) =
        let service = XNamespace.Get endpoint.ServiceType
        let invocation = XElement(service + action, XAttribute(XNamespace.Xmlns + "u", service.NamespaceName))
        for name, value in arguments do invocation.Add(XElement(XName.Get name, value))
        XElement(soap + "Envelope",
            XAttribute(XNamespace.Xmlns + "s", soap.NamespaceName),
            XAttribute(soap + "encodingStyle", "http://schemas.xmlsoap.org/soap/encoding/"),
            XElement(soap + "Body", invocation)).ToString(SaveOptions.DisableFormatting)

    let parseResponse (endpoint: ServiceEndpoint) action xml =
        XmlParsing.parse xml
        |> Result.mapError (fun _ -> InvalidResponse(action + ": ungueltiges XML in der SOAP-Antwort."))
        |> Result.bind (fun document ->
            let root = document.Root
            let body =
                if not (isNull root) && root.Name = soap + "Envelope" then
                    root.Element(soap + "Body") |> Option.ofObj
                else None
            match body with
            | None -> Error(InvalidResponse(action + ": SOAP-Envelope/Body fehlt."))
            | Some body ->
                match body.Element(soap + "Fault") |> Option.ofObj with
                | Some fault ->
                    let upnp = fault.Descendants(control + "UPnPError") |> Seq.tryHead
                    let detail name = upnp |> Option.bind (XmlParsing.value (control + name))
                    let code = detail "errorCode" |> Option.orElseWith (fun () -> XmlParsing.value (XName.Get "faultcode") fault)
                    let message = detail "errorDescription" |> Option.orElseWith (fun () -> XmlParsing.value (XName.Get "faultstring") fault)
                    Error(SoapFault(Option.defaultValue "Unbekannt" code,
                                    action + ": " + Option.defaultValue "Aktion fehlgeschlagen." message))
                | None ->
                    let service = XNamespace.Get endpoint.ServiceType
                    match body.Element(service + (action + "Response")) |> Option.ofObj with
                    | Some response -> Ok response
                    | None -> Error(InvalidResponse(action + ": passende SOAP-Antwort fehlt.")))

    let private invokeWithRetries retries (client: HttpClient) (timeout: TimeSpan) endpoint action arguments (ct: CancellationToken) =
        let rec attempt remaining = task {
            if ct.IsCancellationRequested then return Error(ReadError.Timeout action)
            else
                use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
                deadline.CancelAfter timeout
                let! result, retryable = task {
                    try
                        use request = new HttpRequestMessage(HttpMethod.Post, endpoint.ControlUrl)
                        request.Headers.Add("SOAPACTION", "\"" + endpoint.ServiceType + "#" + action + "\"")
                        request.Content <- new StringContent(envelope endpoint action arguments, Encoding.UTF8, "text/xml")
                        use! response = client.SendAsync(request, deadline.Token)
                        let! xml = response.Content.ReadAsStringAsync deadline.Token
                        let parsed = parseResponse endpoint action xml
                        match parsed with
                        | Error(SoapFault _) -> return parsed, false
                        | _ when not response.IsSuccessStatusCode ->
                            let status = int response.StatusCode
                            return Error(NetworkError(sprintf "%s: HTTP %d." action status)),
                                   List.contains status [ 408; 429; 502; 503; 504 ]
                        | _ -> return parsed, false
                    with
                    | :? OperationCanceledException -> return Error(ReadError.Timeout action), true
                    | :? HttpRequestException -> return Error(NetworkError(action + ": HTTP-Verbindung fehlgeschlagen.")), true
                }
                if retryable && remaining > 0 && not ct.IsCancellationRequested then return! attempt (remaining - 1)
                else return result
        }
        attempt retries

    /// Read-only callers share one HttpClient; every attempt owns its request and timeout.
    let invoke client timeout endpoint action arguments ct =
        invokeWithRetries 1 client timeout endpoint action arguments ct

    /// A lost response to a playback command does not justify resending it.
    let invokeOnce client timeout endpoint action arguments ct =
        invokeWithRetries 0 client timeout endpoint action arguments ct
