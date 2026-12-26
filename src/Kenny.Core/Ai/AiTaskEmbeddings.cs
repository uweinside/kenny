using Kenny.Core.Configuration;
using Microsoft.Extensions.AI;
using Microsoft.Extensions.Options;

namespace Kenny.Core.Ai;

/// <summary>Runs provider-neutral embedding requests through the shared daily spending budget.</summary>
public sealed class AiTaskEmbeddings(
    IEmbeddingGenerator<string, Embedding<float>> generator,
    Spending spending,
    IOptionsMonitor<KennyOptions> options)
{
    const string Mistral = "Mistral";

    /// <summary>The active generator's default model, used to keep stored and query embeddings compatible.</summary>
    public string Model =>
        generator.GetService<EmbeddingGeneratorMetadata>()?.DefaultModelId
        ?? options.CurrentValue.Mistral.EmbeddingModel;

    /// <summary>Returns vectors in input order, or the reason generation did not complete.</summary>
    public async Task<EmbeddingResult> GenerateAsync(
        IReadOnlyList<string> values,
        AiTaskSource source,
        CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(values);
        ArgumentNullException.ThrowIfNull(source);
        if (values.Count == 0)
            return new([], EmbeddingFailure.Unavailable);

        var metadata = generator.GetService<EmbeddingGeneratorMetadata>();
        var mistral = options.CurrentValue.Mistral;
        var model = metadata?.DefaultModelId ?? mistral.EmbeddingModel;
        var dimensions = metadata?.DefaultModelDimensions ?? mistral.EmbeddingDimensions;
        var provider = metadata?.ProviderName ?? "local";
        var units = Math.Max(1, values.Sum(value => value.Length) / 3);
        var estimated = provider == Mistral
            ? units * mistral.EmbeddingPricePerMillionUsd / 1_000_000m
            : 0;
        SpendingReservation? reservation = null;
        if (estimated > 0)
        {
            reservation = await spending.ReserveAsync(
                source, null, provider, model, CostKind.Embedding, units, estimated, cancellationToken).ConfigureAwait(false);
            if (reservation is null)
                return new([], EmbeddingFailure.Unavailable);
        }

        var generated = await generator.GenerateAsync(
            values,
            new EmbeddingGenerationOptions { ModelId = model, Dimensions = dimensions },
            cancellationToken).ConfigureAwait(false);
        var details = EmbeddingFailureDetails.FromBatch(generated);
        if (details is not null)
        {
            if (reservation is not null && details.NoPaidWork)
                await spending.SettleAsync(reservation, 0, 0, cancellationToken).ConfigureAwait(false);
            return new([], details.Failure);
        }
        if (generated.Count == 0)
            return new([], EmbeddingFailure.Unavailable);
        if (generated.Count != values.Count || generated.Any(embedding => !IsValid(embedding.Vector, mistral.EmbeddingDimensions)))
            return new([], EmbeddingFailure.Rejected);

        if (reservation is not null && generated.Usage?.InputTokenCount is > 0 and <= int.MaxValue)
        {
            var actualUnits = (int)generated.Usage.InputTokenCount.Value;
            var cost = actualUnits * mistral.EmbeddingPricePerMillionUsd / 1_000_000m;
            await spending.SettleAsync(reservation, actualUnits, cost, cancellationToken).ConfigureAwait(false);
        }
        return new(generated.Select(embedding => embedding.Vector).ToArray());
    }

    static bool IsValid(ReadOnlyMemory<float> vector, int dimensions)
    {
        if (vector.Length != dimensions)
            return false;
        foreach (var value in vector.Span)
            if (!float.IsFinite(value))
                return false;
        return true;
    }
}
