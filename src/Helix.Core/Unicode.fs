namespace Helix

open System
open System.Text

/// Unicode utilities that accept any UTF-16 input.
module Unicode =
    /// Replaces unpaired surrogate code units with U+FFFD. Returns the original string when it is valid.
    let sanitize (text: string) : string =
        if isNull text then ""
        else
            let mutable builder : StringBuilder = null
            let mutable i = 0
            while i < text.Length do
                let c = text[i]
                let paired =
                    Char.IsHighSurrogate c && i + 1 < text.Length && Char.IsLowSurrogate text[i + 1]
                if paired then
                    if not (isNull builder) then
                        builder.Append(c).Append(text[i + 1]) |> ignore
                    i <- i + 2
                else
                    if Char.IsSurrogate c then
                        if isNull builder then
                            builder <- StringBuilder(text.Length)
                            builder.Append(text, 0, i) |> ignore
                        builder.Append('\uFFFD') |> ignore
                    elif not (isNull builder) then
                        builder.Append(c) |> ignore
                    i <- i + 1
            if isNull builder then text else builder.ToString()

    /// Normalizes text to NFC after replacing unpaired surrogates.
    let nfc (text: string) : string =
        let value = sanitize text
        if value.Length = 0 then value else value.Normalize(NormalizationForm.FormC)
