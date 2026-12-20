namespace LaraNet.Core.Views;

/// <summary>
/// Raised when a Blade template or Inertia page is rendered (supporting Telescope's <c>ViewWatcher</c>).
/// </summary>
public sealed record ViewRendered(string Name, string? Path, IReadOnlyList<string> DataKeys);
