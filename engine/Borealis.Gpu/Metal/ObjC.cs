using System.Runtime.InteropServices;
using System.Text;

namespace Borealis.Gpu.Metal;

/// <summary>
/// The Objective-C runtime and the Metal and QuartzCore frameworks, called through <c>objc_msgSend</c> casts to function
/// pointers (one per signature shape, as <c>Vulkan/VkApi.cs</c> calls Vulkan): nothing native is built for this backend. Calls
/// return their result as a <see cref="nint"/>; a call that returns nothing ignores it. <c>nint</c> carries pointers, object
/// ids, integers and <c>BOOL</c>s alike, as they share arm64's integer registers. The <c>Fast</c> overloads skip the managed to
/// native transition for the calls a command encoder makes per draw: they must not block.
/// </summary>
internal static unsafe class ObjC
{
	const string Runtime = "/usr/lib/libobjc.A.dylib";
	const string MetalFramework = "/System/Library/Frameworks/Metal.framework/Metal";
	const string QuartzCoreFramework = "/System/Library/Frameworks/QuartzCore.framework/QuartzCore";

	static readonly nint objc = NativeLibrary.Load( Runtime );
	static readonly nint send = NativeLibrary.GetExport( objc, "objc_msgSend" );
	static readonly delegate* unmanaged<byte*, nint> getClass = (delegate* unmanaged<byte*, nint>)NativeLibrary.GetExport( objc, "objc_getClass" );
	static readonly delegate* unmanaged<byte*, nint> registerName = (delegate* unmanaged<byte*, nint>)NativeLibrary.GetExport( objc, "sel_registerName" );
	static readonly delegate* unmanaged<nint> poolPush = (delegate* unmanaged<nint>)NativeLibrary.GetExport( objc, "objc_autoreleasePoolPush" );
	static readonly delegate* unmanaged<nint, void> poolPop = (delegate* unmanaged<nint, void>)NativeLibrary.GetExport( objc, "objc_autoreleasePoolPop" );
	static readonly delegate* unmanaged<nint, nint> retain = (delegate* unmanaged<nint, nint>)NativeLibrary.GetExport( objc, "objc_retain" );
	static readonly delegate* unmanaged<nint, void> release = (delegate* unmanaged<nint, void>)NativeLibrary.GetExport( objc, "objc_release" );

	/// <summary>The Metal framework, loaded (the classes it registers are found by <see cref="Class"/> after).</summary>
	static readonly nint metal = TryLoad( MetalFramework );

	static readonly nint quartzCore = TryLoad( QuartzCoreFramework );

	// Foundation is linked by Metal; its classes (NSString, NSDictionary...) register with it
	static readonly delegate* unmanaged<nint> createSystemDefaultDevice = metal != 0 && NativeLibrary.TryGetExport( metal, "MTLCreateSystemDefaultDevice", out var export ) ? (delegate* unmanaged<nint>)export : null;

	static nint TryLoad( string path ) => NativeLibrary.TryLoad( path, out var handle ) ? handle : 0;

	/// <summary>Whether Metal and QuartzCore loaded.</summary>
	public static bool Available => metal != 0 && quartzCore != 0 && createSystemDefaultDevice != null;

	/// <summary>The system's default <c>MTLDevice</c>, retained, or 0 where there's no Metal device.</summary>
	public static nint CreateSystemDefaultDevice()
	{
		if ( createSystemDefaultDevice == null ) return 0;

		// MTLCreateSystemDefaultDevice returns a +1 object
		return createSystemDefaultDevice();
	}

	/// <summary>An Objective-C class by name, 0 when it isn't registered.</summary>
	public static nint Class( string name )
	{
		var bytes = Encoding.UTF8.GetBytes( name + '\0' );
		fixed ( byte* p = bytes ) return getClass( p );
	}

	/// <summary>A selector by name (registered once; keep the result in <see cref="Sel"/>).</summary>
	public static nint Selector( string name )
	{
		var bytes = Encoding.UTF8.GetBytes( name + '\0' );
		fixed ( byte* p = bytes ) return registerName( p );
	}

	/// <summary>Retain an object and return it (0 stays 0).</summary>
	public static nint Retain( nint obj ) => obj == 0 ? 0 : retain( obj );

	/// <summary>Release an object (0 is ignored).</summary>
	public static void Release( nint obj )
	{
		if ( obj != 0 ) release( obj );
	}

	/// <summary>Release an object and forget it.</summary>
	public static void Release( ref nint obj )
	{
		var value = obj;
		obj = 0;
		if ( value != 0 ) release( value );
	}

	/// <summary>An object of a class made with <c>alloc</c> and <c>init</c>: retained (+1).</summary>
	public static nint New( nint cls ) => Send( Send( cls, Sel.alloc ), Sel.init );

	/// <summary>Whether an object answers a selector.</summary>
	public static bool Responds( nint obj, nint selector ) => Send( obj, Sel.respondsToSelector_, selector ) != 0;

	internal static nint PoolPush() => poolPush();

	internal static void PoolPop( nint token ) => poolPop( token );

	//
	// Strings
	//

	/// <summary>An autoreleased <c>NSString</c>: call under an <see cref="AutoreleasePool"/>.</summary>
	public static nint NSString( string text )
	{
		if ( text is null ) return 0;
		var bytes = Encoding.UTF8.GetBytes( text + '\0' );
		fixed ( byte* p = bytes ) return Send( Class( "NSString" ), Sel.stringWithUTF8String_, (nint)p );
	}

	/// <summary>The text of an <c>NSString</c>, null for nil.</summary>
	public static string String( nint nsString )
	{
		if ( nsString == 0 ) return null;
		return Marshal.PtrToStringUTF8( Send( nsString, Sel.UTF8String ) );
	}

	/// <summary>An <c>NSError</c>'s <c>localizedDescription</c>, "(no error)" for nil.</summary>
	public static string Describe( nint error ) => error == 0 ? "(no error)" : String( Send( error, Sel.localizedDescription ) ) ?? "(unknown error)";

	//
	// objc_msgSend, one cast per shape
	//

	public static nint Send( nint o, nint s ) => ((delegate* unmanaged<nint, nint, nint>)send)( o, s );
	public static nint Send( nint o, nint s, nint a ) => ((delegate* unmanaged<nint, nint, nint, nint>)send)( o, s, a );
	public static nint Send( nint o, nint s, nint a, nint b ) => ((delegate* unmanaged<nint, nint, nint, nint, nint>)send)( o, s, a, b );
	public static nint Send( nint o, nint s, nint a, nint b, nint c ) => ((delegate* unmanaged<nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c );
	public static nint Send( nint o, nint s, nint a, nint b, nint c, nint d ) => ((delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c, d );
	public static nint Send( nint o, nint s, nint a, nint b, nint c, nint d, nint e ) => ((delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c, d, e );
	public static nint Send( nint o, nint s, nint a, nint b, nint c, nint d, nint e, nint f ) => ((delegate* unmanaged<nint, nint, nint, nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c, d, e, f );

	public static nint Send( nint o, nint s, double a ) => ((delegate* unmanaged<nint, nint, double, nint>)send)( o, s, a );
	public static nint Send( nint o, nint s, float a ) => ((delegate* unmanaged<nint, nint, float, nint>)send)( o, s, a );
	public static nint Send( nint o, nint s, float a, float b, float c ) => ((delegate* unmanaged<nint, nint, float, float, float, nint>)send)( o, s, a, b, c );
	public static nint Send( nint o, nint s, float a, float b, float c, float d ) => ((delegate* unmanaged<nint, nint, float, float, float, float, nint>)send)( o, s, a, b, c, d );
	public static nint Send( nint o, nint s, MTLViewport a ) => ((delegate* unmanaged<nint, nint, MTLViewport, nint>)send)( o, s, a );
	public static nint Send( nint o, nint s, MTLScissorRect a ) => ((delegate* unmanaged<nint, nint, MTLScissorRect, nint>)send)( o, s, a );
	public static nint Send( nint o, nint s, MTLClearColor a ) => ((delegate* unmanaged<nint, nint, MTLClearColor, nint>)send)( o, s, a );
	public static nint Send( nint o, nint s, CGSize a ) => ((delegate* unmanaged<nint, nint, CGSize, nint>)send)( o, s, a );
	public static nint Send( nint o, nint s, NSRange a ) => ((delegate* unmanaged<nint, nint, NSRange, nint>)send)( o, s, a );
	public static nint Send( nint o, nint s, NSRange a, nint b ) => ((delegate* unmanaged<nint, nint, NSRange, nint, nint>)send)( o, s, a, b );

	public static nint Send( nint o, nint s, MTL4BufferRange a ) => ((delegate* unmanaged<nint, nint, MTL4BufferRange, nint>)send)( o, s, a );

	/// <summary><c>accelerationStructureSizesWithDescriptor:</c>.</summary>
	public static MTLAccelerationStructureSizes SendSizes( nint o, nint s, nint descriptor ) => ((delegate* unmanaged<nint, nint, nint, MTLAccelerationStructureSizes>)send)( o, s, descriptor );

	/// <summary><c>buildAccelerationStructure:descriptor:scratchBuffer:</c>, on a compute encoder.</summary>
	public static void SendBuild( nint o, nint s, nint structure, nint descriptor, MTL4BufferRange scratch ) => ((delegate* unmanaged<nint, nint, nint, nint, MTL4BufferRange, nint>)send)( o, s, structure, descriptor, scratch );

	/// <summary><c>refitAccelerationStructure:descriptor:destination:scratchBuffer:</c>.</summary>
	public static void SendRefit( nint o, nint s, nint source, nint descriptor, nint destination, MTL4BufferRange scratch ) => ((delegate* unmanaged<nint, nint, nint, nint, nint, MTL4BufferRange, nint>)send)( o, s, source, descriptor, destination, scratch );

	/// <summary><c>writeCompactedAccelerationStructureSize:toBuffer:</c>.</summary>
	public static void SendWriteCompactedSize( nint o, nint s, nint structure, MTL4BufferRange buffer ) => ((delegate* unmanaged<nint, nint, nint, MTL4BufferRange, nint>)send)( o, s, structure, buffer );

	/// <summary>The Y of a call returning a <c>CGSize</c> (<c>drawableSize</c>).</summary>
	public static CGSize SendSize( nint o, nint s ) => ((delegate* unmanaged<nint, nint, CGSize>)send)( o, s );

	/// <summary>A call returning a <c>CGRect</c>.</summary>
	public static CGRect SendRect( nint o, nint s ) => ((delegate* unmanaged<nint, nint, CGRect>)send)( o, s );

	/// <summary>A call returning an <c>NSOperatingSystemVersion</c>.</summary>
	public static NSOperatingSystemVersion SendVersion( nint o, nint s ) => ((delegate* unmanaged<nint, nint, NSOperatingSystemVersion>)send)( o, s );

	/// <summary>A call returning a <c>double</c>.</summary>
	public static double SendDouble( nint o, nint s ) => ((delegate* unmanaged<nint, nint, double>)send)( o, s );

	/// <summary>A call returning a <c>float</c>.</summary>
	public static float SendFloat( nint o, nint s ) => ((delegate* unmanaged<nint, nint, float>)send)( o, s );

	public static nint Send( nint o, nint s, MTLRegion region, nint a, nint b, nint c, nint d ) => ((delegate* unmanaged<nint, nint, MTLRegion, nint, nint, nint, nint, nint>)send)( o, s, region, a, b, c, d );

	/// <summary><c>newTextureViewWithPixelFormat:textureType:levels:slices:</c>.</summary>
	public static nint Send( nint o, nint s, nint format, nint type, NSRange levels, NSRange slices ) => ((delegate* unmanaged<nint, nint, nint, nint, NSRange, NSRange, nint>)send)( o, s, format, type, levels, slices );

	// Copies, on the compute encoder
	public static nint SendCopyTexture( nint o, nint s, nint source, nint sourceSlice, nint sourceLevel, MTLOrigin sourceOrigin, MTLSize sourceSize, nint destination, nint destinationSlice, nint destinationLevel, MTLOrigin destinationOrigin )
		=> ((delegate* unmanaged<nint, nint, nint, nint, nint, MTLOrigin, MTLSize, nint, nint, nint, MTLOrigin, nint>)send)( o, s, source, sourceSlice, sourceLevel, sourceOrigin, sourceSize, destination, destinationSlice, destinationLevel, destinationOrigin );

	public static nint SendCopyBufferToTexture( nint o, nint s, nint buffer, nint offset, nint bytesPerRow, nint bytesPerImage, MTLSize size, nint texture, nint slice, nint level, MTLOrigin origin )
		=> ((delegate* unmanaged<nint, nint, nint, nint, nint, nint, MTLSize, nint, nint, nint, MTLOrigin, nint>)send)( o, s, buffer, offset, bytesPerRow, bytesPerImage, size, texture, slice, level, origin );

	public static nint SendCopyTextureToBuffer( nint o, nint s, nint texture, nint slice, nint level, MTLOrigin origin, MTLSize size, nint buffer, nint offset, nint bytesPerRow, nint bytesPerImage )
		=> ((delegate* unmanaged<nint, nint, nint, nint, nint, MTLOrigin, MTLSize, nint, nint, nint, nint, nint>)send)( o, s, texture, slice, level, origin, size, buffer, offset, bytesPerRow, bytesPerImage );

	/// <summary><c>copyFromBuffer:…toTexture:…destinationOrigin:options:</c>.</summary>
	public static void SendCopyBufferToTextureOptions( nint o, nint s, nint buffer, nint offset, nint bytesPerRow, nint bytesPerImage, MTLSize size, nint texture, nint slice, nint level, MTLOrigin origin, nint options )
		=> ((delegate* unmanaged<nint, nint, nint, nint, nint, nint, MTLSize, nint, nint, nint, MTLOrigin, nint, void>)send)( o, s, buffer, offset, bytesPerRow, bytesPerImage, size, texture, slice, level, origin, options );

	/// <summary><c>copyFromTexture:…toBuffer:…options:</c>.</summary>
	public static void SendCopyTextureToBufferOptions( nint o, nint s, nint texture, nint slice, nint level, MTLOrigin origin, MTLSize size, nint buffer, nint offset, nint bytesPerRow, nint bytesPerImage, nint options )
		=> ((delegate* unmanaged<nint, nint, nint, nint, nint, MTLOrigin, MTLSize, nint, nint, nint, nint, nint, void>)send)( o, s, texture, slice, level, origin, size, buffer, offset, bytesPerRow, bytesPerImage, options );

	//
	// Fast shapes: no managed to native transition. For a command encoder's state and draw calls, which never block.
	//

	public static void SendFast( nint o, nint s ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint>)send)( o, s );
	public static void SendFast( nint o, nint s, nint a ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, nint>)send)( o, s, a );
	public static void SendFast( nint o, nint s, nint a, nint b ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, nint, nint>)send)( o, s, a, b );
	public static void SendFast( nint o, nint s, nint a, nint b, nint c ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c );
	public static void SendFast( nint o, nint s, nint a, nint b, nint c, nint d ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c, d );
	public static void SendFast( nint o, nint s, nint a, nint b, nint c, nint d, nint e ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c, d, e );
	public static void SendFast( nint o, nint s, nint a, nint b, nint c, nint d, nint e, nint f ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c, d, e, f );
	public static void SendFast( nint o, nint s, nint a, nint b, nint c, nint d, nint e, nint f, nint g, nint h ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, nint, nint, nint, nint, nint, nint, nint, nint>)send)( o, s, a, b, c, d, e, f, g, h );
	public static void SendFast( nint o, nint s, MTLSize a, MTLSize b ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, MTLSize, MTLSize, nint>)send)( o, s, a, b );
	public static void SendFast( nint o, nint s, nint a, MTLSize b ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, MTLSize, nint>)send)( o, s, a, b );
	public static void SendFast( nint o, nint s, nint a, NSRange b, nint c ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, nint, NSRange, nint, nint>)send)( o, s, a, b, c );
	public static void SendFast( nint o, nint s, float a, float b, float c ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, float, float, float, nint>)send)( o, s, a, b, c );
	public static void SendFast( nint o, nint s, MTLViewport a ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, MTLViewport, nint>)send)( o, s, a );
	public static void SendFast( nint o, nint s, MTLScissorRect a ) => ((delegate* unmanaged[SuppressGCTransition]<nint, nint, MTLScissorRect, nint>)send)( o, s, a );
}

/// <summary>
/// <c>objc_autoreleasePoolPush</c> and <c>Pop</c> around a scope: Metal calls that return autoreleased objects (encoders,
/// descriptors, command buffers, drawables, strings) leave them on the thread's pool, and the threads that call into the device
/// have none of their own.
/// </summary>
internal readonly struct AutoreleasePool : IDisposable
{
	readonly nint token;

	/// <summary>Push a pool; <c>using var pool = new AutoreleasePool();</c>.</summary>
	public AutoreleasePool() => token = ObjC.PoolPush();

	/// <summary>Pop it, releasing what was autoreleased inside.</summary>
	public void Dispose() => ObjC.PoolPop( token );
}
