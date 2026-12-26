using Microsoft.Extensions.AI;

namespace Kenny.Core.Ai;

// Keep failure and billing information on the batch, without changing the registered generator interface.
internal sealed record EmbeddingFailureDetails(EmbeddingFailure Failure, bool NoPaidWork)
{
    const string Key = "Kenny.EmbeddingFailure";

    public GeneratedEmbeddings<Embedding<float>> ToBatch() =>
        new() { AdditionalProperties = new() { [Key] = this } };

    public static EmbeddingFailureDetails? FromBatch(GeneratedEmbeddings<Embedding<float>> batch) =>
        batch.AdditionalProperties?.TryGetValue(Key, out var value) == true ? value as EmbeddingFailureDetails : null;
}
