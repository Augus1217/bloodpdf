namespace BloodPdf;

/// <summary>
/// Where an element is printed and whether its content fits. Lengths are in CSS px, without CSS transforms.
/// Sizes are those before <see cref="RenderOptions.Scale"/>.
/// </summary>
public sealed record ElementMeasurement
{
    /// <summary>The value of the attribute named by <see cref="RenderOptions.MeasureAttr"/>.</summary>
    public string Value { get; init; } = "";

    /// <summary>
    /// The page the element starts on, from 1. <see langword="null"/>, with every length 0, for an element
    /// that has no box of its own or isn't placed in the text.
    /// </summary>
    public int? Page { get; init; }

    /// <summary>The left edge of the border box, from the left edge of the paper.</summary>
    public double X { get; init; }

    /// <summary>The top edge of the border box, from the top edge of the paper.</summary>
    public double Y { get; init; }

    /// <summary>The width of the border box.</summary>
    public double Width { get; init; }

    /// <summary>The height of the border box, also when the element continues on later pages.</summary>
    public double Height { get; init; }

    /// <summary>The width inside the borders.</summary>
    public double ClientWidth { get; init; }

    /// <summary>The height inside the borders.</summary>
    public double ClientHeight { get; init; }

    /// <summary>The width of the content, also what <c>overflow: hidden</c> cuts off.</summary>
    public double ScrollWidth { get; init; }

    /// <summary>The height of the content. It doesn't fit when this exceeds <see cref="ClientHeight"/>.</summary>
    public double ScrollHeight { get; init; }
}
