namespace Helix.Processing

open System
open Helix
open Helix.Adapters.Language

/// Resolves the token counter for one extraction.
module TokenCount =
    let private estimate (text: string) = StructuralUnits.estimateTokens text

    /// Caller counter, then tokenizer file, then the scalar estimate.
    let resolve (config: HelixConfiguration) : Func<string, int> =
        if not (Geometry.isNull config)
           && not (Geometry.isNull config.Embeddings)
           && not (isNull config.Embeddings.TokenCounter) then
            config.Embeddings.TokenCounter
        elif not (Geometry.isNull config)
             && not (Geometry.isNull config.Embeddings)
             && not (String.IsNullOrWhiteSpace config.Embeddings.TokenizerPath) then
            TokenizerFile.Load config.Embeddings.TokenizerPath
        else
            Func<string, int>(estimate)
