namespace Helix

open System
open System.Collections.Generic
open System.IO
open System.Text.Json
open System.Threading
open System.Threading.Tasks

/// JSON helpers for helix.json. Messages never include property values.
module internal ConfigurationJson =
    let maxFileBytes = 1_048_576

    let invalid message =
        raise (HelixException(HelixErrorKind.InvalidConfiguration, message))

    let require condition message =
        if not condition then invalid message

    let isBlank (value: string) = String.IsNullOrWhiteSpace value

    let private kindName (kind: JsonValueKind) =
        match kind with
        | JsonValueKind.Object -> "object"
        | JsonValueKind.Array -> "array"
        | JsonValueKind.String -> "string"
        | JsonValueKind.Number -> "number"
        | JsonValueKind.True
        | JsonValueKind.False -> "boolean"
        | JsonValueKind.Null -> "null"
        | _ -> "value"

    let expect (path: string) (expected: string) (element: JsonElement) =
        invalid ("Configuration property '" + path + "' must be a " + expected + ", not a " + kindName element.ValueKind + ".")

    let readObject (path: string) (element: JsonElement) =
        require (element.ValueKind = JsonValueKind.Object) ("Configuration property '" + path + "' must be an object.")
        element

    let readString (path: string) (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.String then expect path "string" element
        element.GetString()

    let readOptionalString (path: string) (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then null
        else readString path element

    let readBoolean (path: string) (element: JsonElement) =
        match element.ValueKind with
        | JsonValueKind.True -> true
        | JsonValueKind.False -> false
        | _ -> expect path "boolean" element

    let readInt32 (path: string) (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Number then expect path "integer" element
        let mutable value = 0
        if not (element.TryGetInt32 &value) then
            invalid ("Configuration property '" + path + "' must be a 32-bit integer.")
        value

    let readInt64 (path: string) (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Number then expect path "integer" element
        let mutable value = 0L
        if not (element.TryGetInt64 &value) then
            invalid ("Configuration property '" + path + "' must be a 64-bit integer.")
        value

    let readByte (path: string) (element: JsonElement) =
        let value = readInt32 path element
        require (value >= 0 && value <= 255) ("Configuration property '" + path + "' must be between 0 and 255.")
        byte value

    let readDouble (path: string) (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Number then expect path "number" element
        let mutable value = 0.0
        if not (element.TryGetDouble &value) || not (Double.IsFinite value) then
            invalid ("Configuration property '" + path + "' must be a finite number.")
        value

    let readTimeSpan (path: string) (element: JsonElement) =
        let text = readString path element
        let mutable value = TimeSpan.Zero
        if not (TimeSpan.TryParse(text, Globalization.CultureInfo.InvariantCulture, &value)) then
            invalid ("Configuration property '" + path + "' must be a TimeSpan such as '00:01:00' or '7.00:00:00'.")
        value

    let readNullableInt32 (path: string) (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then Nullable()
        else Nullable(readInt32 path element)

    let readNullableBoolean (path: string) (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then Nullable()
        else Nullable(readBoolean path element)

    let readNullableTimeSpan (path: string) (element: JsonElement) =
        if element.ValueKind = JsonValueKind.Null then Nullable()
        else Nullable(readTimeSpan path element)

    let readStringArray (path: string) (element: JsonElement) =
        if element.ValueKind <> JsonValueKind.Array then expect path "array" element
        let values = ResizeArray<string>()
        let mutable index = 0
        for item in element.EnumerateArray() do
            values.Add(readString (path + "[" + string index + "]") item)
            index <- index + 1
        values.ToArray()

    let readEnum (path: string) (names: IReadOnlyDictionary<string, 'T>) (element: JsonElement) =
        let text = readString path element
        match names.TryGetValue text with
        | true, value -> value
        | _ -> invalid ("Configuration property '" + path + "' has an unknown value.")

    /// Applies known properties from a JSON object. Unknown and duplicate names are rejected.
    let applyObject (path: string) (element: JsonElement) (fields: IReadOnlyDictionary<string, JsonElement -> unit>) =
        let element = readObject path element
        let seen = HashSet<string> StringComparer.OrdinalIgnoreCase
        for property in element.EnumerateObject() do
            let child = if path = "" then property.Name else path + "." + property.Name
            require (seen.Add property.Name) ("Configuration contains duplicate property '" + child + "'.")
            match fields.TryGetValue property.Name with
            | true, apply -> apply property.Value
            | _ -> invalid ("Configuration contains unknown property '" + child + "'.")

    let checkSize (length: int64) =
        require (length >= 0L && length <= int64 maxFileBytes) "Configuration file exceeds the 1 MiB size limit."

    let ensurePath (path: string) =
        require (not (isBlank path)) "Configuration path is required."

    let ensureStream (stream: Stream) =
        require (not (isNull stream)) "Configuration stream is required."
        require stream.CanRead "Configuration stream must be readable."

    let readStream (stream: Stream) =
        ensureStream stream
        use output = new MemoryStream()
        let buffer = Array.zeroCreate 8192
        let mutable total = 0
        let mutable n = stream.Read(buffer, 0, buffer.Length)
        while n > 0 do
            total <- total + n
            checkSize (int64 total)
            output.Write(buffer, 0, n)
            n <- stream.Read(buffer, 0, buffer.Length)
        output.ToArray()

    let readStreamAsync (stream: Stream) (cancellationToken: CancellationToken) =
        task {
            ensureStream stream
            cancellationToken.ThrowIfCancellationRequested()
            use output = new MemoryStream()
            let buffer = Array.zeroCreate 8192
            let mutable total = 0
            let mutable n = 1
            while n > 0 do
                let! read = stream.ReadAsync(Memory<byte>(buffer), cancellationToken)
                n <- read
                if n > 0 then
                    total <- total + n
                    checkSize (int64 total)
                    output.Write(buffer, 0, n)
            return output.ToArray()
        }

    let readFile (path: string) =
        ensurePath path
        try
            let info = FileInfo path
            require info.Exists "Configuration file was not found."
            checkSize info.Length
            use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, false)
            readStream stream
        with ex ->
            match ex with
            | :? HelixException
            | :? OperationCanceledException -> reraise ()
            | _ -> invalid "Configuration file could not be read."

    let readFileAsync (path: string) (cancellationToken: CancellationToken) =
        task {
            ensurePath path
            cancellationToken.ThrowIfCancellationRequested()
            try
                let info = FileInfo path
                require info.Exists "Configuration file was not found."
                checkSize info.Length
                use stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true)
                return! readStreamAsync stream cancellationToken
            with ex ->
                match ex with
                | :? HelixException
                | :? OperationCanceledException -> return raise ex
                | _ -> return invalid "Configuration file could not be read."
        }

    let parse (bytes: byte[]) =
        require (not (isNull bytes)) "Configuration content is required."
        checkSize (int64 bytes.Length)
        require (bytes.Length > 0) "Configuration file is empty."
        try
            JsonDocument.Parse(ReadOnlyMemory<byte> bytes)
        with
        | :? JsonException -> invalid "Configuration JSON is invalid."
        | :? ArgumentException -> invalid "Configuration JSON is invalid."
