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
            | :? IOException as ex -> return failure HelixErrorKind.InternalFailure ex.Message
            | :? UnauthorizedAccessException as ex -> return failure HelixErrorKind.InternalFailure ex.Message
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

    member _.ExtractAsync(stream: Stream, config: HelixConfiguration) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.stream inference stream config null CancellationToken.None

    member _.ExtractAsync(stream: Stream, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.stream inference stream config null cancellationToken

    member _.ExtractAsync(path: string, config: HelixConfiguration) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.path inference path config null CancellationToken.None

    member _.ExtractAsync(path: string, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.path inference path config null cancellationToken

    member _.ExtractAsync(pages: PageImage[], config: HelixConfiguration) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.pages inference pages config null CancellationToken.None

    member _.ExtractAsync(pages: PageImage[], config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.pages inference pages config null cancellationToken

    member _.ExtractResumableAsync(stream: Stream, config: HelixConfiguration, checkpoint: byte[]) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.stream inference stream config checkpoint CancellationToken.None

    member _.ExtractResumableAsync(stream: Stream, config: HelixConfiguration, checkpoint: byte[], cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.stream inference stream config checkpoint cancellationToken

    member _.ExtractResumableAsync(path: string, config: HelixConfiguration, checkpoint: byte[], cancellationToken: CancellationToken) : Task<HelixResult> =
        throwIfDisposed ()
        ExtractorSupport.path inference path config checkpoint cancellationToken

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
