namespace Kenny.Web.Components.Review;

/// <summary>One read-only document page served by an access-controlled endpoint.</summary>
public sealed record PreviewPage(
    int Number,
    int? SourceNumber,
    string Url,
    bool Blank = false,
    bool Deskewed = false,
    double SkewAngle = 0);
