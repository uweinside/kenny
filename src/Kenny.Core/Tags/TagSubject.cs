namespace Kenny.Core.Tags;

/// <summary>
/// A person, family, property or vehicle a tag covers. <see cref="Terms"/> are the ways it appears in a document:
/// spellings, addresses, customer, contract and policy numbers, plates. They are private data and never logged.
/// </summary>
public sealed record TagSubject(string Name, IReadOnlyList<string> Terms);
