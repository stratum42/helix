namespace Helix

open System
open System.IO
open System.Threading
open System.Threading.Tasks
open Helix.Adapters.Contracts
open Helix.Adapters.Inference
open Helix.Adapters.Runtime
open Helix.Adapters.Storage
open Helix.Processing

/// Result of a stored extraction. On success, Extraction reads committed records from disk. Succeeded is true only when Error is null and Extraction is present.
[<CLIMutable>]
type HelixStoredResult =
    { Extraction: HelixExtraction
      Format: string
      PageCount: int
      Error: HelixError }

    member this.Succeeded = isNull (box this.Error) && not (isNull this.Extraction)

module private ExtractorSupport =
    let failure kind message : HelixResult =
        { Document = Unchecked.defaultof<HelixDocument>
          Error = { Kind = kind; Message = message; Checkpoint = [||]; RecoveryId = "" } }

    let guard (action: unit -> Task<HelixResult>) : Task<HelixResult> =
        task {
            try
                return! action ()
            with
            | :? HelixException as ex -> return failure ex.Kind ex.Message
            | :? OperationCanceledException -> return failure HelixErrorKind.Canceled "The extraction was canceled."
            | :? ArgumentException as ex -> return failure HelixErrorKind.InvalidConfiguration ex.Message
            | :? IOException as ex -> return failure HelixErrorKind.StorageFailure ex.Message
            | :? UnauthorizedAccessException as ex -> return failure HelixErrorKind.StorageFailure ex.Message
            | :? System.Xml.XmlException as ex -> return failure HelixErrorKind.ContentDisarmRejection ex.Message
            | :? InvalidOperationException as ex -> return failure HelixErrorKind.ContentDisarmRejection ex.Message
            | :? IndexOutOfRangeException as ex -> return failure HelixErrorKind.ContentDisarmRejection ex.Message
            | :? FormatException as ex -> return failure HelixErrorKind.ContentDisarmRejection ex.Message
        }

    let stream (inference: InferenceRuntime) (input: Stream) config checkpoint (ct: CancellationToken) =
        guard (fun () ->
            task {
                if isNull input then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "Input stream is required."))
                let cfg = Validation.snapshot config
                let budget = SecurityBudget(cfg)
                let! bytes = budget.ReadBoundedAsync(input, ct)
                return! Pipeline.run inference bytes null cfg checkpoint ct
            })

    let path (inference: InferenceRuntime) (file: string) config checkpoint (ct: CancellationToken) =
        guard (fun () ->
            task {
                if String.IsNullOrWhiteSpace file then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "Input path is required."))
                use input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true)
                return! stream inference input config checkpoint ct
            })

    let pages (inference: InferenceRuntime) (images: PageImage[]) config checkpoint (ct: CancellationToken) =
        guard (fun () ->
            task {
                if isNull images || images.Length = 0 then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "At least one page image is required."))
                let cfg = Validation.snapshot config
                let budget = SecurityBudget(cfg)
                budget.CheckPages images.Length
                let mutable total = 0L
                for image in images do
                    if Geometry.isNull image || isNull image.Bytes then
                        raise (HelixException(HelixErrorKind.InvalidConfiguration, "Page images cannot contain null data."))
                    total <- total + image.Bytes.LongLength
                    budget.CheckInput total
                let snapshot = images |> Array.map (fun image -> { image with Bytes = Array.copy image.Bytes })
                return! Pipeline.run inference [||] snapshot cfg checkpoint ct
            })

    let storedFailure (error: HelixError) : HelixStoredResult =
        { Extraction = Unchecked.defaultof<HelixExtraction>
          Format = ""
          PageCount = 0
          Error = error }

    let stored (inference: InferenceRuntime) (input: byte[]) (images: PageImage[]) config (ct: CancellationToken) =
        task {
            try
                let cfg = Validation.snapshot config
                let context = ExtractionContext(KeepStoreOpen = true, Materialize = false)
                let! result = Pipeline.runWith inference context input images cfg null ct
                if result.Succeeded && not (isNull context.Extraction) then
                    return
                        { Extraction = context.Extraction
                          Format = context.Format
                          PageCount = context.PageCount
                          Error = Unchecked.defaultof<HelixError> }
                else
                    return storedFailure result.Error
            with
            | :? HelixException as ex ->
                return storedFailure { Kind = ex.Kind; Message = ex.Message; Checkpoint = [||]; RecoveryId = "" }
            | :? OperationCanceledException ->
                return storedFailure { Kind = HelixErrorKind.Canceled; Message = "The extraction was canceled."; Checkpoint = [||]; RecoveryId = "" }
            | :? ArgumentException as ex ->
                return storedFailure { Kind = HelixErrorKind.InvalidConfiguration; Message = ex.Message; Checkpoint = [||]; RecoveryId = "" }
            | :? IOException as ex ->
                return storedFailure { Kind = HelixErrorKind.StorageFailure; Message = ex.Message; Checkpoint = [||]; RecoveryId = "" }
            | :? UnauthorizedAccessException as ex ->
                return storedFailure { Kind = HelixErrorKind.StorageFailure; Message = ex.Message; Checkpoint = [||]; RecoveryId = "" }
        }

    let storedGuard (action: unit -> Task<HelixStoredResult>) : Task<HelixStoredResult> =
        task {
            try
                return! action ()
            with
            | :? HelixException as ex ->
                return storedFailure { Kind = ex.Kind; Message = ex.Message; Checkpoint = [||]; RecoveryId = "" }
            | :? OperationCanceledException ->
                return storedFailure { Kind = HelixErrorKind.Canceled; Message = "The extraction was canceled."; Checkpoint = [||]; RecoveryId = "" }
            | :? ArgumentException as ex ->
                return storedFailure { Kind = HelixErrorKind.InvalidConfiguration; Message = ex.Message; Checkpoint = [||]; RecoveryId = "" }
            | :? IOException as ex ->
                return storedFailure { Kind = HelixErrorKind.StorageFailure; Message = ex.Message; Checkpoint = [||]; RecoveryId = "" }
            | :? UnauthorizedAccessException as ex ->
                return storedFailure { Kind = HelixErrorKind.StorageFailure; Message = ex.Message; Checkpoint = [||]; RecoveryId = "" }
        }

    let storedStream (inference: InferenceRuntime) (input: Stream) config (ct: CancellationToken) =
        storedGuard (fun () ->
            task {
                if isNull input then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "Input stream is required."))
                let cfg = Validation.snapshot config
                let budget = SecurityBudget(cfg)
                let! bytes = budget.ReadBoundedAsync(input, ct)
                return! stored inference bytes null cfg ct
            })

    let storedPath (inference: InferenceRuntime) (file: string) config (ct: CancellationToken) =
        storedGuard (fun () ->
            task {
                if String.IsNullOrWhiteSpace file then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "Input path is required."))
                use input = new FileStream(file, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, true)
                return! storedStream inference input config ct
            })

    let storedPages (inference: InferenceRuntime) (images: PageImage[]) config (ct: CancellationToken) =
        storedGuard (fun () ->
            task {
                if isNull images || images.Length = 0 then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "At least one page image is required."))
                let cfg = Validation.snapshot config
                let budget = SecurityBudget(cfg)
                budget.CheckPages images.Length
                let mutable total = 0L
                for image in images do
                    if Geometry.isNull image || isNull image.Bytes then
                        raise (HelixException(HelixErrorKind.InvalidConfiguration, "Page images cannot contain null data."))
                    total <- total + image.Bytes.LongLength
                    budget.CheckInput total
                let snapshot = images |> Array.map (fun image -> { image with Bytes = Array.copy image.Bytes })
                return! stored inference [||] snapshot cfg ct
            })

    let resume (inference: InferenceRuntime) (recoveryId: string) config (ct: CancellationToken) =
        guard (fun () ->
            task {
                if String.IsNullOrWhiteSpace recoveryId then
                    raise (HelixException(HelixErrorKind.InvalidConfiguration, "Recovery identifier is required."))
                let cfg = Validation.snapshot config
                let! document, images = RecoveryInput.LoadAsync(cfg.Storage, recoveryId, ct)
                let context = ExtractionContext(RecoveryId = recoveryId)
                if isNull images then
                    return! Pipeline.runWith inference context document null cfg null ct
                else
                    return! Pipeline.runWith inference context document images cfg null ct
            })

/// Public entry point. Each call is isolated and returns a complete document or one typed error.
/// HTTP clients and circuit breakers are owned by the extractor and reused across calls.
type HelixExtractor() =
    let inference = new InferenceRuntime()
    let mutable disposed = 0

    let throwIfDisposed () =
        if disposed <> 0 then
            raise (ObjectDisposedException(nameof HelixExtractor))

    /// Read-only circuit states and recent failure counts for endpoints used by this extractor.
    member _.GetHealth() : InferenceHealthSnapshot =
        throwIfDisposed ()
        inference.GetHealth()

    /// Extracts a document from a stream and returns the assembled result.
    member _.ExtractAsync(stream: Stream, config: HelixConfiguration) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.stream inference stream config null CancellationToken.None

    /// Extracts a document from a stream and returns the assembled result.
    member _.ExtractAsync(stream: Stream, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.stream inference stream config null cancellationToken

    /// Extracts a document from a file path and returns the assembled result.
    member _.ExtractAsync(path: string, config: HelixConfiguration) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.path inference path config null CancellationToken.None

    /// Extracts a document from a file path and returns the assembled result.
    member _.ExtractAsync(path: string, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.path inference path config null cancellationToken

    /// Extracts a document from caller-supplied page images and returns the assembled result.
    member _.ExtractAsync(pages: PageImage[], config: HelixConfiguration) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.pages inference pages config null CancellationToken.None

    /// Extracts a document from caller-supplied page images and returns the assembled result.
    member _.ExtractAsync(pages: PageImage[], config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.pages inference pages config null cancellationToken

    /// Extracts a document and leaves pages, units, lexemes, and trigrams in the invocation store.
    member _.ExtractStoredAsync(stream: Stream, config: HelixConfiguration) : Task<HelixStoredResult> =
        throwIfDisposed ()
        ExtractorSupport.storedStream inference stream config CancellationToken.None

    member _.ExtractStoredAsync(stream: Stream, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixStoredResult> =
        throwIfDisposed ()
        ExtractorSupport.storedStream inference stream config cancellationToken

    /// Extracts a document from a file path and leaves the records in the invocation store.
    member _.ExtractStoredAsync(path: string, config: HelixConfiguration) : Task<HelixStoredResult> =
        throwIfDisposed ()
        ExtractorSupport.storedPath inference path config CancellationToken.None

    /// Extracts a document from a file path and leaves the records in the invocation store.
    member _.ExtractStoredAsync(path: string, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixStoredResult> =
        throwIfDisposed ()
        ExtractorSupport.storedPath inference path config cancellationToken

    /// Extracts a document from caller-supplied page images and leaves the records in the invocation store.
    member _.ExtractStoredAsync(pages: PageImage[], config: HelixConfiguration) : Task<HelixStoredResult> =
        throwIfDisposed ()
        ExtractorSupport.storedPages inference pages config CancellationToken.None

    /// Extracts a document from caller-supplied page images and leaves the records in the invocation store.
    member _.ExtractStoredAsync(pages: PageImage[], config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixStoredResult> =
        throwIfDisposed ()
        ExtractorSupport.storedPages inference pages config cancellationToken

    /// Continues an extraction from a caller-held checkpoint. Completed pages are reused.
    member _.ExtractResumableAsync(stream: Stream, config: HelixConfiguration, checkpoint: byte[]) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.stream inference stream config checkpoint CancellationToken.None

    /// Continues an extraction from a caller-held checkpoint. Completed pages are reused.
    member _.ExtractResumableAsync(stream: Stream, config: HelixConfiguration, checkpoint: byte[], cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.stream inference stream config checkpoint cancellationToken

    /// Continues an extraction from a caller-held checkpoint. Completed pages are reused.
    member _.ExtractResumableAsync(path: string, config: HelixConfiguration, checkpoint: byte[]) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.path inference path config checkpoint CancellationToken.None

    /// Continues an extraction from a caller-held checkpoint. Completed pages are reused.
    member _.ExtractResumableAsync(path: string, config: HelixConfiguration, checkpoint: byte[], cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.path inference path config checkpoint cancellationToken

    /// Continues an extraction from a caller-held checkpoint. Completed pages are reused.
    member _.ExtractResumableAsync(pages: PageImage[], config: HelixConfiguration, checkpoint: byte[]) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.pages inference pages config checkpoint CancellationToken.None

    /// Continues an extraction from a caller-held checkpoint. Completed pages are reused.
    member _.ExtractResumableAsync(pages: PageImage[], config: HelixConfiguration, checkpoint: byte[], cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.pages inference pages config checkpoint cancellationToken

    /// Continues a retained extraction from its recovery identifier and the original input stored with it.
    member _.ResumeAsync(recoveryId: string, config: HelixConfiguration) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.resume inference recoveryId config CancellationToken.None

    member _.ResumeAsync(recoveryId: string, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.resume inference recoveryId config cancellationToken

    interface IDisposable with
        member _.Dispose() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                inference.Dispose()

    interface IAsyncDisposable with
        member _.DisposeAsync() =
            if Interlocked.Exchange(&disposed, 1) = 0 then
                inference.DisposeAsync()
            else
                ValueTask.CompletedTask
