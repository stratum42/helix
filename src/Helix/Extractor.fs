namespace Helix

open System.IO
open System.Threading
open System.Threading.Tasks
open Helix.Adapters.Security

module private ExtractorSupport =
    let normalize config =
        if obj.ReferenceEquals(config, null) then HelixConfiguration.Default else config

    let extractStream stream config checkpoint cancellationToken =
        task {
            try
                let cfg = normalize config
                let bytes = LimitInspector.ReadBounded(stream, Pipeline.limitsFor cfg)
                return! Pipeline.extractBytes bytes null cfg checkpoint cancellationToken
            with ex ->
                return Pipeline.failure ex
        }

    let extractPath path config cancellationToken =
        task {
            try
                use stream = File.OpenRead path
                return! extractStream stream config null cancellationToken
            with ex ->
                return Pipeline.failure ex
        }

/// Public entry point. Each call is isolated and returns a complete document or one typed error.
type HelixExtractor() =

    member _.ExtractAsync(stream: Stream, config: HelixConfiguration) : Task<HelixResult> =
        ExtractorSupport.extractStream stream config null CancellationToken.None

    member _.ExtractAsync(stream: Stream, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        ExtractorSupport.extractStream stream config null cancellationToken

    member _.ExtractAsync(path: string, config: HelixConfiguration) : Task<HelixResult> =
        ExtractorSupport.extractPath path config CancellationToken.None

    member _.ExtractAsync(path: string, config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        ExtractorSupport.extractPath path config cancellationToken

    member _.ExtractAsync(pages: PageImage[], config: HelixConfiguration) : Task<HelixResult> =
        Pipeline.extractBytes [||] pages (ExtractorSupport.normalize config) null CancellationToken.None

    member _.ExtractAsync(pages: PageImage[], config: HelixConfiguration, cancellationToken: CancellationToken) : Task<HelixResult> =
        Pipeline.extractBytes [||] pages (ExtractorSupport.normalize config) null cancellationToken

    member _.ExtractResumableAsync(stream: Stream, config: HelixConfiguration, checkpoint: byte[]) : Task<HelixResult> =
        ExtractorSupport.extractStream stream config checkpoint CancellationToken.None

    member _.ExtractResumableAsync(stream: Stream, config: HelixConfiguration, checkpoint: byte[], cancellationToken: CancellationToken) : Task<HelixResult> =
        ExtractorSupport.extractStream stream config checkpoint cancellationToken
