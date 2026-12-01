using System;
using System.Runtime.InteropServices;

namespace Editor;

/// <summary>
/// Keeps the seamless title bar of the editor's windows on macOS. When one is shown, the native window runs its content
/// under the title bar (<c>NSWindowStyleMaskFullSizeContentView</c>) and makes the title bar transparent, but Qt's cocoa
/// plugin takes both back while the window stays up: every QTabBar or QToolBar that shows, hides or moves has it apply
/// its content border, which makes the title bar opaque again when the window has no unified toolbar, and a change of
/// window flags or leaving full screen rebuilds the style mask without the full size content view. The system title
/// bar then covers the header until the window is next shown.
///
/// Qt's window classes get setters that keep both for windows with the full size content view. Only the seamless
/// windows have it, so the rest are left as Qt has them. Main thread only.
/// </summary>
internal static unsafe class CocoaTitleBar
{
	const string ObjC = "/usr/lib/libobjc.A.dylib";

	const nuint FullSizeContentView = 1 << 15;

	[DllImport( ObjC )] static extern nint objc_getClass( string name );
	[DllImport( ObjC )] static extern nint object_getClass( nint obj );
	[DllImport( ObjC )] static extern nint class_getSuperclass( nint cls );
	[DllImport( ObjC )] static extern nint class_getInstanceMethod( nint cls, nint selector );
	[DllImport( ObjC )] static extern nint class_replaceMethod( nint cls, nint selector, nint imp, string types );
	[DllImport( ObjC )] static extern nint method_getImplementation( nint method );
	[DllImport( ObjC )] static extern nint sel_registerName( string name );
	[DllImport( ObjC, EntryPoint = "objc_msgSend" )] static extern nuint SendUInt( nint target, nint selector );

	/// <summary>
	/// A Qt window class and the setters it had before ours.
	/// </summary>
	record struct Hooked( nint Class, nint SetStyleMask, nint SetTitlebarAppearsTransparent );

	static Hooked[] hooked;
	static nint styleMaskSelector;

	/// <summary>
	/// Hook Qt's window classes, once. The cocoa platform plugin, which defines them, has to be loaded.
	/// </summary>
	internal static void Install()
	{
		if ( hooked is not null ) return;

		styleMaskSelector = sel_registerName( "styleMask" );
		var setStyleMask = sel_registerName( "setStyleMask:" );
		var setTransparent = sel_registerName( "setTitlebarAppearsTransparent:" );

		// QNSPanel isn't a QNSWindow: dialogs and popups get one
		hooked = new[] { "QNSWindow", "QNSPanel" }
			.Select( objc_getClass )
			.Where( c => c != 0 )
			.Select( c => new Hooked( c, method_getImplementation( class_getInstanceMethod( c, setStyleMask ) ), method_getImplementation( class_getInstanceMethod( c, setTransparent ) ) ) )
			.ToArray();

		foreach ( var h in hooked )
		{
			class_replaceMethod( h.Class, setStyleMask, (nint)(delegate* unmanaged<nint, nint, nuint, void>)&SetStyleMask, "v@:Q" );
			class_replaceMethod( h.Class, setTransparent, (nint)(delegate* unmanaged<nint, nint, byte, void>)&SetTitlebarAppearsTransparent, "v@:B" );
		}
	}

	/// <summary>
	/// The hooked class <paramref name="window"/> is an instance of. Its class can be one AppKit derived from it, for
	/// key-value observing.
	/// </summary>
	static Hooked Find( nint window )
	{
		for ( var c = object_getClass( window ); c != 0; c = class_getSuperclass( c ) )
		{
			foreach ( var h in hooked )
			{
				if ( h.Class == c ) return h;
			}
		}

		throw new InvalidOperationException( "Not an instance of a hooked Qt window class" );
	}

	static bool IsSeamless( nint window ) => (SendUInt( window, styleMaskSelector ) & FullSizeContentView) != 0;

	[UnmanagedCallersOnly]
	static void SetStyleMask( nint self, nint selector, nuint mask )
	{
		if ( IsSeamless( self ) ) mask |= FullSizeContentView;

		((delegate* unmanaged<nint, nint, nuint, void>)Find( self ).SetStyleMask)( self, selector, mask );
	}

	[UnmanagedCallersOnly]
	static void SetTitlebarAppearsTransparent( nint self, nint selector, byte transparent )
	{
		if ( IsSeamless( self ) ) transparent = 1;

		((delegate* unmanaged<nint, nint, byte, void>)Find( self ).SetTitlebarAppearsTransparent)( self, selector, transparent );
	}
}
