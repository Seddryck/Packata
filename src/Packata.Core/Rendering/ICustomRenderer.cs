using Packata.Core.Contracts;

namespace Packata.Core.Rendering;

/// <summary>Renders a canonical data asset using project-defined logic.</summary>
public interface ICustomRenderer
{
    string Render(DataAsset asset, RenderOptions options);
}

/// <summary>Options supplied by the caller to a custom renderer.</summary>
/// <param name="Dialect">The dialect identifier selected by the caller.</param>
public sealed record RenderOptions(string Dialect);
