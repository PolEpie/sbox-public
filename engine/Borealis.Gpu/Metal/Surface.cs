namespace Borealis.Gpu;

/// <summary>
/// Where a swap chain presents to. The Metal device presents through a <c>CAMetalLayer</c> (<see cref="Metal"/>): the other
/// sources exist so code that names them builds, and a swap chain made from one throws.
/// </summary>
public readonly struct SurfaceSource
{
	internal enum Kind
	{
		None,
		Win32,
		Xlib,
		Wayland,
		Custom,
		Metal,
	}

	internal Kind Type { get; init; }
	internal nint Window { get; init; }

	/// <summary>A Win32 window: not presentable here.</summary>
	public static SurfaceSource Win32( nint hinstance, nint hwnd ) => new() { Type = Kind.Win32, Window = hwnd };

	/// <summary>An Xlib window: not presentable here.</summary>
	public static SurfaceSource Xlib( nint display, nint window ) => new() { Type = Kind.Xlib, Window = window };

	/// <summary>A Wayland surface: not presentable here.</summary>
	public static SurfaceSource Wayland( nint display, nint surface ) => new() { Type = Kind.Wayland, Window = surface };

	/// <summary>A <c>CAMetalLayer*</c> to present to (macOS).</summary>
	public static SurfaceSource Metal( nint layer ) => new() { Type = Kind.Metal, Window = layer };

	/// <summary>A surface the window system makes from the Vulkan instance: not presentable here.</summary>
	public static SurfaceSource Custom( Func<nint, ulong> createSurface ) => new() { Type = Kind.Custom };
}
