namespace Helix.Processing

open System
open System.Collections.Generic
open System.Text.RegularExpressions
open Helix

/// Separates chat turns and email messages by party.
module Conversation =
    let private headerPattern =
        Regex(
            @"^\s*(from|to|cc|bcc|subject|date|sent|de|à|a|objet|envoyé|von|an|betreff|datum|gesendet|da|oggetto|data|inviato|asunto|fecha|enviado|van|aan|onderwerp|verzonden|od|do|temat|wysłano|från|till|ämne|fra|til|emne|lähettäjä|aihe|saatja|teema|nuo|kam|tēma|expeditor|destinatar|subiect|odosielateľ|predmet|pošiljatelj|zadeva|feladó|tárgy|ó|chuig|ábhar)\s*:\s*(.+)$",
            RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant ||| RegexOptions.Compiled)

    let private fromNames =
        set [ "from"; "de"; "von"; "da"; "van"; "od"; "från"; "fra"; "lähettäjä"; "saatja"; "nuo"; "expeditor"; "odosielateľ"; "pošiljatelj"; "feladó"; "ó" ]

    let private subjectNames =
        set [ "subject"; "objet"; "betreff"; "oggetto"; "asunto"; "onderwerp"; "temat"; "ämne"; "emne"; "aihe"; "teema"; "tēma"; "subiect"; "predmet"; "zadeva"; "tárgy"; "ábhar" ]

    let private dateNames =
        set [ "date"; "sent"; "datum"; "fecha"; "data"; "gesendet"; "envoyé"; "inviato"; "enviado"; "verzonden"; "wysłano" ]

    let private quotePattern =
        Regex(
            @"^\s*(>|on .+ wrote:|le .+ a écrit\s*:|am .+ schrieb.+:|el .+ escribió\s*:|il .+ ha scritto\s*:)",
            RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant ||| RegexOptions.Compiled)

    let private forwardPattern =
        Regex(
            @"^\s*(-{2,}\s*(forwarded message|original message|begin forwarded message|message transféré|weitergeleitete nachricht|mensaje reenviado)\s*-{2,}|forwarded message|message transféré|weitergeleitete nachricht)",
            RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant ||| RegexOptions.Compiled)

    let private timePattern =
        Regex(@"^\s*(\d{1,2}:\d{2}(\s*[AP]M)?|\d{1,2}[./-]\d{1,2}([./-]\d{2,4})?)\s*$", RegexOptions.IgnoreCase ||| RegexOptions.CultureInvariant ||| RegexOptions.Compiled)

    let private textOf (block: Block) =
        if Geometry.isNull block || isNull block.Text then "" else block.Text.Trim()

    let private lineBlock (source: Block) (text: string) (bounds: BoundingBox) =
        { source with
            Type = ElementType.Paragraph
            Kind = "text"
            Text = text
            Bounds = bounds
            TextContent =
                { Level = 0
                  IndentLevel = 0
                  Language = if Geometry.isNull source.Provenance then "" else source.Provenance.Language
                  IsHandwritten = false
                  Lines = [||] }
            Message = Unchecked.defaultof<MessageContent> }

    let private expand (block: Block) : Block[] =
        if Geometry.isNull block then [||]
        elif block.Type <> ElementType.Paragraph && block.Type <> ElementType.Heading && block.Type <> ElementType.Header then
            [| block |]
        elif not (Geometry.isNull block.TextContent) && not (isNull block.TextContent.Lines) && block.TextContent.Lines.Length > 0 then
            block.TextContent.Lines
            |> Array.choose (fun line ->
                if Geometry.isNull line || String.IsNullOrWhiteSpace line.Text then None
                else Some(lineBlock block (line.Text.Trim()) line.Bounds))
        else
            let text = textOf block
            if text.Length = 0 then [||]
            else
                text.Split([| '\r'; '\n' |], StringSplitOptions.RemoveEmptyEntries)
                |> Array.map (fun line -> lineBlock block (line.Trim()) block.Bounds)

    let private message (party: string) (timestamp: string) (subject: string) (role: MessageRole) (body: string) (bounds: BoundingBox) (provenance: Provenance) =
        let label = if String.IsNullOrWhiteSpace party then "" else party.Trim()
        let stamp = if isNull timestamp then "" else timestamp.Trim()
        let text =
            if label.Length = 0 then body
            elif stamp.Length = 0 then label + ": " + body
            else label + " (" + stamp + "): " + body
        { Elements.create ElementType.Message text bounds 1.0 provenance with
            Message =
                { Party = label
                  Timestamp = stamp
                  Subject = if isNull subject then "" else subject.Trim()
                  Role = role
                  Body = body }
            TextContent =
                { Level = 0
                  IndentLevel = 0
                  Language = if Geometry.isNull provenance then "" else provenance.Language
                  IsHandwritten = false
                  Lines = [||] } }

    let private headerMatch (text: string) =
        let matched = headerPattern.Match text
        if matched.Success then Some(matched.Groups[1].Value.ToLowerInvariant(), matched.Groups[2].Value.Trim())
        else None

    let private isHeader (text: string) = headerPattern.IsMatch text
    let private isQuote (text: string) = quotePattern.IsMatch text || text.TrimStart().StartsWith(">", StringComparison.Ordinal)
    let private isForward (text: string) = forwardPattern.IsMatch text
    let private isTime (text: string) = timePattern.IsMatch text

    let private looksLikeEmail (blocks: Block[]) =
        blocks
        |> Array.exists (fun block ->
            match headerMatch (textOf block) with
            | Some (name, _) -> fromNames.Contains name
            | None -> false)

    let private headerBlock (block: Block) =
        { block with
            Type = ElementType.Header
            Kind = "text" }

    let private emailMessages (blocks: Block[]) =
        let output = ResizeArray<Block>()
        let mutable party = ""
        let mutable subject = ""
        let mutable timestamp = ""
        let mutable role = MessageRole.Email
        let body = ResizeArray<string>()
        let mutable bounds = BoundingBox.Empty
        let mutable provenance = Elements.source "conversation"
        let mutable openMessage = false

        let flush () =
            if openMessage && body.Count > 0 then
                output.Add(message party timestamp subject role (String.concat "\n" body) bounds provenance)
            body.Clear()
            openMessage <- false

        for block in blocks do
            let text = textOf block
            if text.Length = 0 then ()
            elif block.Type <> ElementType.Paragraph && block.Type <> ElementType.Heading && block.Type <> ElementType.Header then
                flush ()
                output.Add block
            elif isForward text then
                flush ()
                role <- MessageRole.Forwarded
                openMessage <- true
                bounds <- block.Bounds
                provenance <- block.Provenance
                body.Add text
            elif isQuote text then
                if role <> MessageRole.Quoted || not openMessage then
                    flush ()
                    role <- MessageRole.Quoted
                    party <- ""
                    openMessage <- true
                    bounds <- block.Bounds
                    provenance <- block.Provenance
                else
                    bounds <- bounds.Union block.Bounds
                body.Add text
            elif isHeader text then
                output.Add(headerBlock block)
                match headerMatch text with
                | Some (name, value) when fromNames.Contains name ->
                    flush ()
                    party <- value
                    role <- MessageRole.Email
                    openMessage <- true
                    bounds <- block.Bounds
                    provenance <- block.Provenance
                | Some (name, value) when subjectNames.Contains name -> subject <- value
                | Some (name, value) when dateNames.Contains name -> timestamp <- value
                | _ -> ()
            else
                if not openMessage then
                    openMessage <- true
                    bounds <- block.Bounds
                    provenance <- block.Provenance
                else
                    bounds <- bounds.Union block.Bounds
                body.Add text
        flush ()
        output.ToArray()

    let private senderLine (text: string) =
        let trimmed = text.Trim()
        trimmed.Length > 0
        && trimmed.Length <= 32
        && not (isTime trimmed)
        && not (isHeader trimmed)
        && not (trimmed.EndsWith(".", StringComparison.Ordinal) || trimmed.EndsWith("!", StringComparison.Ordinal) || trimmed.EndsWith("?", StringComparison.Ordinal))
        && trimmed.Split(' ', StringSplitOptions.RemoveEmptyEntries).Length <= 3

    let private chatMessages (lines: Block[]) (pageWidth: float) (original: Block[]) =
        if lines.Length < 2 then original
        else
            let centers = lines |> Array.map (fun block -> block.Bounds.X + block.Bounds.Width / 2.0)
            let mid = if pageWidth > 0.0 then pageWidth / 2.0 else 0.0
            let left = centers |> Array.filter (fun x -> x < mid) |> Array.length
            let right = centers |> Array.filter (fun x -> x >= mid) |> Array.length
            let clustered = left >= 1 && right >= 1 && float (min left right) / float lines.Length >= 0.2
            let senders = lines |> Array.filter (fun block -> senderLine (textOf block)) |> Array.length
            if not clustered && senders < 2 then original
            else
                let output = ResizeArray<Block>()
                let mutable party = ""
                let mutable timestamp = ""
                let body = ResizeArray<string>()
                let mutable bounds = BoundingBox.Empty
                let mutable provenance = Elements.source "conversation"
                let mutable openTurn = false

                let flush () =
                    if openTurn && body.Count > 0 then
                        output.Add(message party timestamp "" MessageRole.Chat (String.concat "\n" body) bounds provenance)
                    body.Clear()
                    openTurn <- false

                for block in lines do
                    let text = textOf block
                    if block.Type <> ElementType.Paragraph && block.Type <> ElementType.Heading then
                        flush ()
                        output.Add block
                    elif isTime text then
                        flush ()
                        timestamp <- text
                    elif senderLine text && (clustered || senders >= 2) then
                        flush ()
                        party <- text
                        openTurn <- true
                        bounds <- block.Bounds
                        provenance <- block.Provenance
                    else
                        let side = if block.Bounds.X + block.Bounds.Width / 2.0 < mid then "left" else "right"
                        let named = party.Length > 0 && not (party = "left" || party = "right")
                        let nextParty = if named || not clustered then (if party.Length = 0 then side else party) else side
                        if openTurn && clustered && not named && nextParty <> party then
                            flush ()
                        if not openTurn then
                            party <- nextParty
                            openTurn <- true
                            bounds <- block.Bounds
                            provenance <- block.Provenance
                        else
                            bounds <- bounds.Union block.Bounds
                        body.Add text
                flush ()
                if output |> Seq.filter (fun block -> block.Type = ElementType.Message) |> Seq.length >= 2 then
                    output.ToArray()
                else original

    /// Rewrites a page into party-separated messages when the page is a chat or email thread.
    let segment (blocks: Block[]) (pageWidth: float) : Block[] =
        if isNull blocks || blocks.Length = 0 then [||]
        elif blocks |> Array.exists (fun block -> not (Geometry.isNull block) && block.Type = ElementType.Message) then blocks
        else
            let lines = blocks |> Array.collect expand
            if looksLikeEmail lines then emailMessages lines
            else chatMessages lines pageWidth blocks
