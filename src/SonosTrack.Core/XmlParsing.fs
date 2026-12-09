namespace SonosTrack

open System
open System.IO
open System.Xml
open System.Xml.Linq

module XmlParsing =
    let nonEmpty (value: string) =
        if String.IsNullOrWhiteSpace value || value.Trim() = "NOT_IMPLEMENTED" then None
        else Some(value.Trim())

    let parse (xml: string) =
        try
            let settings = XmlReaderSettings()
            settings.DtdProcessing <- DtdProcessing.Prohibit
            settings.XmlResolver <- null
            settings.MaxCharactersInDocument <- 2_000_000L
            use input = new StringReader(xml)
            use reader = XmlReader.Create(input, settings)
            Ok(XDocument.Load reader)
        with :? XmlException -> Error(InvalidResponse "Ungueltiges XML in der Geraeteantwort.")

    let value (name: XName) (element: XElement) =
        element.Element(name) |> Option.ofObj |> Option.bind (fun e -> nonEmpty e.Value)

    let httpUri (baseUri: Uri option) (value: string) =
        let parsed =
            match baseUri with
            | Some baseAddress -> Uri.TryCreate(baseAddress, value)
            | None -> Uri.TryCreate(value, UriKind.Absolute)
        match parsed with
        | true, uri when (uri.Scheme = "http" || uri.Scheme = "https") && uri.UserInfo = "" -> Some uri
        | _ -> None
