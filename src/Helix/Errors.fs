namespace Helix.Processing

open System
open System.IO
open Helix

/// Maps extraction exceptions onto typed Helix errors.
module Errors =
    let classify (error: exn) : (HelixErrorKind * string) option =
        match error with
        | :? HelixException as failure -> Some(failure.Kind, failure.Message)
        | :? OperationCanceledException -> Some(HelixErrorKind.Canceled, "The extraction was canceled.")
        | :? ArgumentException as failure -> Some(HelixErrorKind.InvalidConfiguration, failure.Message)
        | :? System.Xml.XmlException as failure -> Some(HelixErrorKind.ContentDisarmRejection, failure.Message)
        | :? InvalidOperationException as failure -> Some(HelixErrorKind.ContentDisarmRejection, failure.Message)
        | :? IndexOutOfRangeException as failure -> Some(HelixErrorKind.ContentDisarmRejection, failure.Message)
        | :? FormatException as failure -> Some(HelixErrorKind.ContentDisarmRejection, failure.Message)
        | :? IOException as failure -> Some(HelixErrorKind.StorageFailure, failure.Message)
        | :? UnauthorizedAccessException as failure -> Some(HelixErrorKind.StorageFailure, failure.Message)
        | _ -> None

    let classifyOrInternal (error: exn) : HelixErrorKind * string =
        match classify error with
        | Some mapped -> mapped
        | None -> HelixErrorKind.InternalFailure, error.Message
