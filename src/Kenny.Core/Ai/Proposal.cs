using Kenny.Core.Rules;

namespace Kenny.Core.Ai;

/// <summary>The model's reply and what the local checks made of it; <see cref="Review"/> is null without a context file.</summary>
public sealed record Proposal(ModelReply Reply, ReviewResult? Review, bool TagsChecked = false);
