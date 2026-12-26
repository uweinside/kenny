namespace Kenny.Core.Paperless;

/// <summary>The answer of a Paperless request: a value, or the problem and the HTTP status (0 without an answer).</summary>
public sealed record PaperlessResult<T>(T? Value, PaperlessProblem? Problem, int Status)
{
    public bool Succeeded => Problem is null;

    /// <summary>The same failure for another value type.</summary>
    public PaperlessResult<TOther> As<TOther>() => new(default, Problem, Status);
}

/// <summary>Creates <see cref="PaperlessResult{T}"/> values.</summary>
public static class PaperlessResult
{
    public static PaperlessResult<T> Ok<T>(T value, int status = 200) => new(value, null, status);

    public static PaperlessResult<T> Fail<T>(PaperlessProblem problem, int status = 0) => new(default, problem, status);
}
