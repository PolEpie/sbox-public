using System.Threading;
using System.Collections.Concurrent;

namespace Borealis.Gpu.Metal;

/// <summary>
/// The MSL pipelines the device draws with where Metal's copy commands can't: a scaled or converted blit, and the constant-depth
/// clear of a region. The shader library compiles on first use; render pipeline states cache by their attachment formats and
/// sample count; the point and linear samplers and the depth state that clears use live as long as the device.
/// </summary>
internal sealed unsafe class BuiltinPipelines : IDisposable
{
	const int KindBlit = 0, KindBlitDepth = 1, KindClearDepth = 2;

	readonly Device device;
	readonly object gate = new();
	readonly ConcurrentDictionary<Key, nint> pipelines = new();
	readonly Lazy<nint> library;
	readonly nint pointSampler, linearSampler, depthState;
	bool disposed;

	/// <summary>The sampler a blit reads with point filtering: nearest texel, clamped to edge. Owned by the device.</summary>
	public nint PointSampler => pointSampler;

	/// <summary>The sampler a blit reads with linear filtering: clamped to edge. Owned by the device.</summary>
	public nint LinearSampler => linearSampler;

	/// <summary>The depth state for <see cref="ClearDepthPipeline"/>: compare always, depth write on, no stencil. Owned by the device.</summary>
	public nint BuiltinDepthState => depthState;

	/// <summary>Makes the samplers and the depth state; the shader library compiles when a pipeline first needs it.</summary>
	public BuiltinPipelines( Device device )
	{
		this.device = device;
		library = new Lazy<nint>( Compile, LazyThreadSafetyMode.ExecutionAndPublication );

		using var pool = new AutoreleasePool();
		pointSampler = Sampler( MTLSampler.FilterNearest );
		linearSampler = Sampler( MTLSampler.FilterLinear );
		depthState = DepthState();
	}

	/// <summary>
	/// A render pipeline state for the full-screen blit: samples the source (texture 0, sampler 0) at the rect (<c>rect.xy</c>
	/// origin, <c>rect.zw</c> size, normalised) into colour attachment 0, or with <paramref name="depth"/> writes the source's red
	/// as depth. <paramref name="depthFormat"/> is the depth attachment (0 for none). Owned by the device.
	/// </summary>
	public nint BlitPipeline( nint colorFormat, nint depthFormat, int samples, bool depth )
	{
		var key = new Key( depth ? KindBlitDepth : KindBlit, depth ? MTLPixelFormat.Invalid : colorFormat, depthFormat, StencilOf( depthFormat ), samples );
		return pipelines.TryGetValue( key, out var state ) ? state : Create( key );
	}

	/// <summary>
	/// A render pipeline state with no colour attachments that writes the constant depth (vertex buffer 0, a <c>float</c>) over a
	/// viewport-clipped triangle, for depth-compare-always and depth-write-on state (<see cref="BuiltinDepthState"/>). Owned by the device.
	/// </summary>
	public nint ClearDepthPipeline( nint depthFormat, nint stencilFormat, int samples )
	{
		var key = new Key( KindClearDepth, MTLPixelFormat.Invalid, depthFormat, stencilFormat, samples );
		return pipelines.TryGetValue( key, out var state ) ? state : Create( key );
	}

	/// <summary>Releases the samplers, the depth state, the library and every pipeline state. Call once the GPU is idle.</summary>
	public void Dispose()
	{
		lock ( gate )
		{
			if ( disposed ) return;
			disposed = true;

			foreach ( var state in pipelines.Values ) ObjC.Release( state );
			pipelines.Clear();

			if ( library.IsValueCreated ) ObjC.Release( library.Value );
			ObjC.Release( pointSampler );
			ObjC.Release( linearSampler );
			ObjC.Release( depthState );
		}
	}

	nint Create( Key key )
	{
		lock ( gate )
		{
			if ( disposed ) throw new ObjectDisposedException( nameof( BuiltinPipelines ) );
			if ( pipelines.TryGetValue( key, out var made ) ) return made;

			using var pool = new AutoreleasePool();

			var (vertex, fragment, name) = key.Kind switch
			{
				KindBlit => ("blit_vertex", "blit_fragment", "blit"),
				KindBlitDepth => ("blit_vertex", "blit_depth_fragment", "depth blit"),
				_ => ("clear_depth_vertex", null, "depth clear"),
			};

			var lib = library.Value;
			var vertexFunction = ObjC.Send( lib, Sel.newFunctionWithName_, ObjC.NSString( vertex ) );
			var fragmentFunction = fragment is null ? 0 : ObjC.Send( lib, Sel.newFunctionWithName_, ObjC.NSString( fragment ) );

			var descriptor = ObjC.New( ObjC.Class( "MTLRenderPipelineDescriptor" ) );
			try
			{
				if ( vertexFunction == 0 ) throw new GpuException( $"Metal has no {vertex} function in the built-in shaders" );

				ObjC.Send( descriptor, Sel.setVertexFunction_, vertexFunction );
				if ( fragmentFunction != 0 ) ObjC.Send( descriptor, Sel.setFragmentFunction_, fragmentFunction );
				ObjC.Send( descriptor, Sel.setRasterSampleCount_, (nint)key.Samples );

				if ( key.Color != MTLPixelFormat.Invalid )
				{
					var attachments = ObjC.Send( descriptor, Sel.colorAttachments );
					var attachment = ObjC.Send( attachments, Sel.objectAtIndexedSubscript_, (nint)0 );
					ObjC.Send( attachment, Sel.setPixelFormat_, key.Color );
					ObjC.Send( attachment, Sel.setWriteMask_, MTLBlend.MaskAll );
				}

				if ( key.Depth != MTLPixelFormat.Invalid ) ObjC.Send( descriptor, Sel.setDepthAttachmentPixelFormat_, key.Depth );
				if ( key.Stencil != MTLPixelFormat.Invalid ) ObjC.Send( descriptor, Sel.setStencilAttachmentPixelFormat_, key.Stencil );

				nint error = 0;
				var state = ObjC.Send( device.Mtl, Sel.newRenderPipelineStateWithDescriptor_error_, descriptor, (nint)(&error) );
				if ( state == 0 ) throw new GpuException( $"Metal couldn't make the {name} pipeline: {ObjC.Describe( error )}" );

				pipelines[key] = state;
				return state;
			}
			finally
			{
				ObjC.Release( ref descriptor );
				ObjC.Release( vertexFunction );
				ObjC.Release( fragmentFunction );
			}
		}
	}

	/// <summary>Compiles the built-in shaders at language 3.2, math mode safe.</summary>
	nint Compile()
	{
		using var pool = new AutoreleasePool();

		var options = ObjC.New( ObjC.Class( "MTLCompileOptions" ) );
		try
		{
			ObjC.Send( options, Sel.setLanguageVersion_, MTLLibrary.LanguageVersion3_2 );
			ObjC.Send( options, Sel.setMathMode_, MTLLibrary.MathSafe );

			nint error = 0;
			var made = ObjC.Send( device.Mtl, Sel.newLibraryWithSource_options_error_, ObjC.NSString( Shaders.Source ), options, (nint)(&error) );
			if ( made == 0 ) throw new GpuException( $"Metal couldn't compile the built-in shaders: {ObjC.Describe( error )}" );

			return made;
		}
		finally
		{
			ObjC.Release( ref options );
		}
	}

	nint Sampler( nint filter )
	{
		var descriptor = ObjC.New( ObjC.Class( "MTLSamplerDescriptor" ) );
		try
		{
			ObjC.Send( descriptor, Sel.setMinFilter_, filter );
			ObjC.Send( descriptor, Sel.setMagFilter_, filter );
			ObjC.Send( descriptor, Sel.setMipFilter_, MTLSampler.MipNotMipmapped );
			ObjC.Send( descriptor, Sel.setSAddressMode_, MTLSampler.AddressClampToEdge );
			ObjC.Send( descriptor, Sel.setTAddressMode_, MTLSampler.AddressClampToEdge );
			ObjC.Send( descriptor, Sel.setSupportArgumentBuffers_, 1 );

			var sampler = ObjC.Send( device.Mtl, Sel.newSamplerStateWithDescriptor_, descriptor );
			if ( sampler == 0 ) throw new GpuException( "Metal couldn't make a built-in sampler" );

			return sampler;
		}
		finally
		{
			ObjC.Release( ref descriptor );
		}
	}

	nint DepthState()
	{
		var descriptor = ObjC.New( ObjC.Class( "MTLDepthStencilDescriptor" ) );
		try
		{
			ObjC.Send( descriptor, Sel.setDepthCompareFunction_, MTLCompareFunction.Always );
			ObjC.Send( descriptor, Sel.setDepthWriteEnabled_, (nint)1 );

			var state = ObjC.Send( device.Mtl, Sel.newDepthStencilStateWithDescriptor_, descriptor );
			if ( state == 0 ) throw new GpuException( "Metal couldn't make the clear depth state" );

			return state;
		}
		finally
		{
			ObjC.Release( ref descriptor );
		}
	}

	/// <summary>The stencil attachment a depth format brings with it: the depth-stencil format's own, else none.</summary>
	static nint StencilOf( nint depthFormat ) => depthFormat == MTLPixelFormat.Depth32FloatStencil8 ? depthFormat : MTLPixelFormat.Invalid;

	readonly record struct Key( int Kind, nint Color, nint Depth, nint Stencil, int Samples );

	/// <summary>
	/// The MSL of the built-in pipelines. The blit maps the destination's top-left to the source rect's top-left, the Metal way
	/// (texture and framebuffer origins are both top-left); the clear draws the same triangle at the constant depth.
	/// </summary>
	static class Shaders
	{
		public const string Source = """
	#include <metal_stdlib>
	using namespace metal;

	struct BlitOut
	{
		float4 position [[position]];
		float2 uv;
	};

	struct BlitDepthOut
	{
		float depth [[depth( any )]];
	};

	// One triangle covering the target: t runs 0..1 over the target from its top-left, and uv walks the source rect
	vertex BlitOut blit_vertex( uint vid [[vertex_id]], constant float4 &rect [[buffer( 0 )]] )
	{
		float2 t = float2( float( ( vid << 1 ) & 2 ), float( vid & 2 ) );

		BlitOut o;
		o.position = float4( t.x * 2.0 - 1.0, 1.0 - t.y * 2.0, 0.0, 1.0 );
		o.uv = rect.xy + rect.zw * t;
		return o;
	}

	fragment float4 blit_fragment( BlitOut in [[stage_in]], texture2d<float> source [[texture( 0 )]], sampler s [[sampler( 0 )]] )
	{
		return source.sample( s, in.uv );
	}

	fragment BlitDepthOut blit_depth_fragment( BlitOut in [[stage_in]], texture2d<float> source [[texture( 0 )]], sampler s [[sampler( 0 )]] )
	{
		BlitDepthOut o;
		o.depth = source.sample( s, in.uv ).r;
		return o;
	}

	struct ClearOut
	{
		float4 position [[position]];
	};

	vertex ClearOut clear_depth_vertex( uint vid [[vertex_id]], constant float &depth [[buffer( 0 )]] )
	{
		float2 t = float2( float( ( vid << 1 ) & 2 ), float( vid & 2 ) );

		ClearOut o;
		o.position = float4( t.x * 2.0 - 1.0, 1.0 - t.y * 2.0, depth, 1.0 );
		return o;
	}
	""";
	}
}
