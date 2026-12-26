namespace Kenny.Core.Documents;

/// <summary>Raised when a filing tries to recreate a source whose document a garbage collection removed.</summary>
/// <remarks>
/// It is an <see cref="IOException"/> so that review acceptance reports a failed filing and keeps the job,
/// like any other filing input that is no longer available.
/// </remarks>
public sealed class DocumentSourcePermanentlyDeletedException : IOException
{
    public DocumentSourcePermanentlyDeletedException()
        : base("The document source was permanently removed.")
    {
    }
}
