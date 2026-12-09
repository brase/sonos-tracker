namespace SonosTrack.Identity

open System
open System.Globalization
open System.IO
open System.Net.Http
open System.Text
open System.Text.Json
open System.Text.RegularExpressions
open System.Threading
open System.Xml.Linq
open SonosTrack
open SonosTrack.Tracking

type CatalogTrack = {
    TrackId: int64
    AlbumId: int64
    Title: string
    ShortTitle: string option
    TitleVersion: string option
    Album: string
    Artists: string array
}

type CatalogError =
    | Unavailable
    | HttpFailure of status: int * retryAfter: TimeSpan option
    | InvalidCatalogResponse
    | LookupCancelled

/// Supported, observed Sonos URI form only. No credentials, URI or query value is persisted.
module Deezer =
    let private positive (value: string) =
        match Int64.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture) with
        | true, number when number > 0L && number.ToString(CultureInfo.InvariantCulture) = value -> Some number
        | _ -> None

    /// Read the actual player's advertised MusicServices response, never assume a service number.
    let serviceIds (response: XElement) =
        response.Elements()
        |> Seq.tryFind (fun element -> element.Name.LocalName = "AvailableServiceDescriptorList")
        |> Option.bind (fun element -> XmlParsing.parse element.Value |> Result.toOption)
        |> Option.map (fun document ->
            document.Descendants()
            |> Seq.choose (fun element ->
                let name, id = element.Attribute(XName.Get "Name"), element.Attribute(XName.Get "Id")
                if element.Name.LocalName = "Service" && not (isNull name) && not (isNull id)
                   && name.Value = "Deezer" then positive id.Value |> Option.map (fun _ -> id.Value)
                else None)
            |> Set.ofSeq)
        |> Option.defaultValue Set.empty

    /// Query values are used only for the verified service binding, never sent to Deezer.
    let candidate (verifiedServiceIds: Set<string>) (track: TrackInfo) =
        match track.TrackUri with
        | Some raw when not (String.IsNullOrWhiteSpace raw) && raw.Length <= 4096
                        && not (raw |> Seq.exists Char.IsControl) && not (raw.Contains '#') ->
            let parts = raw.Split('?', 2)
            if track.Source.Kind <> "Streaming" || parts.Length <> 2 then None
            else
                let pairs = parts[1].Split('&') |> Array.map (fun pair -> pair.Split('=', 2))
                let validPairs = pairs |> Array.forall (fun pair -> pair.Length = 2 && not (String.IsNullOrEmpty pair[0]))
                let names = pairs |> Array.map (fun pair -> pair[0])
                let uniqueNames = names |> Array.distinct |> Array.length = names.Length
                let sid = pairs |> Array.tryFind (fun pair -> pair.Length = 2 && pair[0] = "sid")
                if not validPairs || not uniqueNames || not (sid |> Option.exists (fun pair -> Set.contains pair[1] verifiedServiceIds)) then None
                else
                    // Decode only once, and only accept the observed resource form.
                    let decoded = Uri.UnescapeDataString parts[0]
                    let matched = Regex.Match(decoded, @"\Ax-sonos-http:tr-flac:(?<id>[1-9][0-9]{0,18})\.(?:mp3|flac)\z", RegexOptions.CultureInvariant)
                    if matched.Success then positive matched.Groups["id"].Value else None
        | _ -> None

    let private validText (value: string) =
        not (String.IsNullOrWhiteSpace value) && value.Length <= 4096

    let private text (element: JsonElement) (name: string) =
        let value = element.GetProperty(name).GetString()
        if not (validText value) then raise (FormatException())
        value

    let private optionalText (element: JsonElement) (name: string) =
        match element.TryGetProperty name with
        | true, property when property.ValueKind = JsonValueKind.String ->
            let value = property.GetString()
            if validText value then Some value else None
        | _ -> None

    let validRecord record =
        record.TrackId > 0L && record.AlbumId > 0L
        && validText record.Title && validText record.Album
        && Option.forall validText record.ShortTitle && Option.forall validText record.TitleVersion
        && not (isNull record.Artists) && record.Artists.Length > 0 && record.Artists.Length <= 100
        && Array.forall validText record.Artists

    let parseTrack expectedId json =
        try
            use document = JsonDocument.Parse(json: string)
            let root = document.RootElement
            let artist = text (root.GetProperty "artist") "name"
            let mutable contributors = Unchecked.defaultof<JsonElement>
            let artists =
                if root.TryGetProperty("contributors", &contributors) && contributors.ValueKind = JsonValueKind.Array then
                    Array.append [|artist|] (contributors.EnumerateArray() |> Seq.map (fun item -> text item "name") |> Seq.toArray)
                else [|artist|]
            let record = {
                TrackId = root.GetProperty("id").GetInt64()
                AlbumId = root.GetProperty("album").GetProperty("id").GetInt64()
                Title = text root "title"
                ShortTitle = optionalText root "title_short"
                TitleVersion = optionalText root "title_version"
                Album = text (root.GetProperty "album") "title"
                Artists = Array.distinct artists }
            if expectedId <= 0L || record.TrackId <> expectedId || not (validRecord record) then Error InvalidCatalogResponse
            else Ok record
        with
        | :? JsonException | :? InvalidOperationException | :? Collections.Generic.KeyNotFoundException
        | :? FormatException | :? OverflowException | :? ArgumentException -> Error InvalidCatalogResponse

    /// Public numeric catalog IDs only. Never send the Sonos URI or follow a returned URL.
    let fetchTrackWith (clock: TimeProvider) (client: HttpClient) trackId (ct: CancellationToken) = task {
        if trackId <= 0L then return Error InvalidCatalogResponse
        else
            try
                ct.ThrowIfCancellationRequested()
                use deadline = CancellationTokenSource.CreateLinkedTokenSource ct
                deadline.CancelAfter(TimeSpan.FromSeconds 5.)
                use request = new HttpRequestMessage(HttpMethod.Get, "https://api.deezer.com/track/" + trackId.ToString(CultureInfo.InvariantCulture))
                use! response = client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, deadline.Token)
                if not response.IsSuccessStatusCode then
                    let header = response.Headers.RetryAfter
                    let retryAfter =
                        if isNull header then None
                        elif header.Delta.HasValue && header.Delta.Value >= TimeSpan.Zero then Some header.Delta.Value
                        elif header.Date.HasValue then Some(max TimeSpan.Zero (header.Date.Value - clock.GetUtcNow()))
                        else None
                    return Error(HttpFailure(int response.StatusCode, retryAfter))
                elif response.Content.Headers.ContentLength.HasValue && response.Content.Headers.ContentLength.Value > 262144L then
                    return Error InvalidCatalogResponse
                else
                    use! stream = response.Content.ReadAsStreamAsync deadline.Token
                    use buffer = new MemoryStream()
                    let bytes = Array.zeroCreate<byte> 8192
                    let mutable finished, oversized = false, false
                    while not finished && not oversized do
                        let! count = stream.ReadAsync(bytes.AsMemory(), deadline.Token)
                        if count = 0 then finished <- true
                        elif buffer.Length + int64 count > 262144L then oversized <- true
                        else buffer.Write(bytes, 0, count)
                    if oversized then return Error InvalidCatalogResponse
                    else return parseTrack trackId (Encoding.UTF8.GetString(buffer.ToArray()))
            with
            | :? OperationCanceledException -> return Error(if ct.IsCancellationRequested then LookupCancelled else Unavailable)
            | :? HttpRequestException | :? IOException -> return Error Unavailable
    }

    let fetchTrack client trackId ct = fetchTrackWith TimeProvider.System client trackId ct

    let private normalized (value: string) = value.Trim().Normalize(NormalizationForm.FormC)

    let private episodeVersion = Regex(@"\A(?<version>Folge [1-9][0-9]*):", RegexOptions.CultureInvariant)

    let private episodeSuffix album =
        let matched = episodeVersion.Match album
        if matched.Success then Some matched.Groups["version"].Value else None

    let private metadataMatches record album (artists: string list) =
        let knownArtists = record.Artists |> Array.map normalized |> Set.ofArray
        album = normalized record.Album
        && not artists.IsEmpty
        && List.forall (fun artist -> not (String.IsNullOrWhiteSpace artist) && knownArtists.Contains(normalized artist)) artists

    /// Ask for current Deezer fields when a legacy cache entry has only the full episode title.
    let needsEpisodeMetadata (track: TrackInfo) record =
        match track.Album, track.Title with
        | Some album, Some title when validText album && validText title
                                    && (record.ShortTitle.IsNone || record.TitleVersion.IsNone) ->
            let album = normalized album
            metadataMatches record album track.Artists
            && (episodeSuffix album |> Option.exists (fun version -> normalized record.Title = normalized title + " " + version))
        | _ -> false

    /// External album ID comes from Deezer, not the Sonos parentID or album title.
    let resolve verifiedServiceIds (lookup: int64 -> CatalogTrack option) (track: TrackInfo) =
        match candidate verifiedServiceIds track with
        | None -> Error MissingIdentity
        | Some id ->
            match lookup id with
            | None -> Error MissingIdentity
            | Some record when isNull (box record) || record.TrackId <> id || not (validRecord record) -> Error InvalidIdentity
            | Some record ->
                match track.Album, track.Title, track.Artists with
                | Some album, Some title, artists when not (String.IsNullOrWhiteSpace album) && not (String.IsNullOrWhiteSpace title)
                                                     && not artists.IsEmpty && not (List.exists String.IsNullOrWhiteSpace artists) ->
                    let album, title = normalized album, normalized title
                    let fullTitle = normalized record.Title
                    let evidence =
                        if title = fullTitle then Some "metadata-match"
                        else
                            match record.ShortTitle, record.TitleVersion, episodeSuffix album with
                            | Some shortTitle, Some version, Some episode
                                when normalized shortTitle = title && normalized version = episode
                                     && fullTitle = title + " " + episode ->
                                Some "episode-short-title-match"
                            | _ -> None
                    if not (metadataMatches record album artists) then
                        Error ConflictingIdentity
                    else
                        match evidence with
                        | Some proof ->
                            ContentIdentity.create "deezer" (record.AlbumId.ToString(CultureInfo.InvariantCulture))
                                (id.ToString(CultureInfo.InvariantCulture)) VerifiedExternalId
                                ("deezer-track-api-v1;sonos-tr-flac;advertised-service;" + proof)
                        | None -> Error ConflictingIdentity
                | _ -> Error MissingIdentity
