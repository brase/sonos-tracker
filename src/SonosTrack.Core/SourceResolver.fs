namespace SonosTrack

open System

/// Local, deliberately limited classification. URI payloads, service IDs and titles never identify a provider.
module SourceResolver =
    let unknown = { Kind = "Unknown"; ServiceName = None }

    // Earlier SQLite databases used German display labels as source kinds.
    let normalizeKind = function
        | "Unbekannt" -> "Unknown"
        | "Lokale Bibliothek" -> "Local library"
        | kind -> kind

    let resolve (trackUri: string option) =
        match trackUri |> Option.bind XmlParsing.nonEmpty with
        | None -> unknown
        | Some value ->
            let colon = value.IndexOf ':'
            if colon <= 0 || colon = value.Length - 1
               || (value |> Seq.exists (fun c -> Char.IsWhiteSpace c || Char.IsControl c)) then unknown
            else
                let kind =
                    match value.Substring(0, colon).ToLowerInvariant() with
                    // Real LAN fixtures preserve this scheme; radio and provider cannot be inferred from it alone.
                    | "x-sonos-http" -> "Streaming"
                    // Reference fixtures follow SoCo's URI documentation; these have not been verified on our hardware.
                    | "x-rincon-mp3radio" | "x-sonosapi-stream" | "x-sonosapi-radio" | "hls-radio" -> "Radio"
                    | "x-file-cifs" -> "Local library"
                    | "x-rincon-stream" -> "Line-in"
                    | "x-sonos-htastream" -> "TV"
                    // HTTP(S), queue/group URIs and unknown schemes are intentionally ambiguous.
                    | _ -> unknown.Kind
                { Kind = kind; ServiceName = None }

    let display (source: PlaybackSource) =
        let kind = normalizeKind source.Kind
        match source.ServiceName |> Option.bind XmlParsing.nonEmpty with
        | Some name -> kind + " (" + name + ")"
        | None when kind = "Streaming" || kind = "Radio" -> kind + " (unknown service)"
        | None -> kind
