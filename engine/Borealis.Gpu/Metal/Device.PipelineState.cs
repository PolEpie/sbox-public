using Borealis.Gpu.Metal;

namespace Borealis.Gpu
{
	/// <summary>
	/// The render state a graphics pipeline sets while recording rather than bakes in (a Vulkan dynamic state), packed so a list
	/// compares it with what it last set in one step: cull mode, front face, depth bias enable, depth test, write and compare,
	/// stencil test, ops per face and masks. Metal bakes the depth and stencil parts into a <c>MTLDepthStencilState</c> found by
	/// this value (<see cref="Device.DepthStencilState"/>).
	/// </summary>
	internal static class RenderStateBits
	{
		public const int Cull = 0, FrontFace = 2, DepthBias = 3, DepthTest = 4, DepthWrite = 5, DepthCompare = 6, StencilTest = 9;
		public const int StencilFront = 10, StencilBack = 22, ReadMask = 34, WriteMask = 42;

		public const ulong CullMask = 3ul << Cull, FrontFaceMask = 1ul << FrontFace, DepthBiasMask = 1ul << DepthBias;
		public const ulong DepthTestMask = 1ul << DepthTest, DepthWriteMask = 1ul << DepthWrite, DepthCompareMask = 7ul << DepthCompare;
		public const ulong StencilTestMask = 1ul << StencilTest, StencilFrontMask = 0xFFFul << StencilFront, StencilBackMask = 0xFFFul << StencilBack;
		public const ulong ReadMaskMask = 0xFFul << ReadMask, WriteMaskMask = 0xFFul << WriteMask;

		/// <summary>The bits that make up the depth stencil state object.</summary>
		public const ulong DepthStencilMask = DepthTestMask | DepthWriteMask | DepthCompareMask | StencilTestMask | StencilFrontMask | StencilBackMask | ReadMaskMask | WriteMaskMask;

		public static ulong Pack( in GraphicsPipelineInfo info ) =>
			(ulong)info.CullMode << Cull
			| (ulong)info.FrontFace << FrontFace
			| (info.DepthBias ? DepthBiasMask : 0)
			| (info.DepthTest ? DepthTestMask : 0)
			| (info.DepthWrite ? DepthWriteMask : 0)
			| (ulong)info.DepthCompare << DepthCompare
			| (info.StencilTest ? StencilTestMask : 0)
			| Face( info.StencilFront ) << StencilFront
			| Face( info.StencilBack ) << StencilBack
			| (ulong)info.StencilReadMask << ReadMask
			| (ulong)info.StencilWriteMask << WriteMask;

		static ulong Face( StencilFace face ) => (ulong)face.Fail | (ulong)face.Pass << 3 | (ulong)face.DepthFail << 6 | (ulong)face.Compare << 9;

		public static int Field( ulong state, int shift, int bits ) => (int)(state >> shift) & ((1 << bits) - 1);
	}

	internal struct PipelineRecord
	{
		/// <summary>The <c>MTLRenderPipelineState</c> or <c>MTLComputePipelineState</c> (retained); 0 while a builder thread is still making it.</summary>
		public nint Pipeline;

		/// <summary><see cref="Device.BindPointGraphics"/> or <see cref="Device.BindPointCompute"/>.</summary>
		public int BindPoint;

		/// <summary>The packed render state (<see cref="RenderStateBits"/>), graphics only.</summary>
		public ulong RenderState;

		/// <summary>The <c>MTLPrimitiveType</c> draws assemble, graphics only.</summary>
		public nint Primitive;

		/// <summary>Whether the rasterizer draws lines or clamps depth instead of clipping it (state of the pipeline), graphics only.</summary>
		public bool Wireframe, DepthClamp;

		/// <summary>The compute threads per threadgroup the shader declares, compute only.</summary>
		public MTLSize Threads;

		/// <summary>Whether a shader asks for the buffer sizes buffer (<see cref="MetalAbi.BufferSizesIndex"/>).</summary>
		public bool NeedsBufferSizes;

		/// <summary>Dynamic uniform buffer slots across its sets, for the dynamic offsets buffer's size.</summary>
		public int DynamicOffsetCount;

		/// <summary>Made on a builder thread and not ready yet.</summary>
		public bool Pending;

		public string Name;
	}

	public sealed unsafe partial class Device
	{
		/// <summary>The bind point of graphics pipelines.</summary>
		internal const int BindPointGraphics = 0;

		/// <summary>The bind point of compute pipelines.</summary>
		internal const int BindPointCompute = 1;

		readonly object pipelineLock = new();

		// MTLDepthStencilStates by their packed render state, kept for the device's life
		readonly Dictionary<ulong, nint> depthStencilStates = new();

		/// <summary>
		/// The <c>MTLDepthStencilState</c> for a pipeline's packed render state: made once per distinct value and owned by the
		/// device (not retained by callers).
		/// </summary>
		internal nint DepthStencilState( ulong state )
		{
			state &= RenderStateBits.DepthStencilMask;
			lock ( depthStencilStates )
			{
				if ( depthStencilStates.TryGetValue( state, out var made ) ) return made;

				using var pool = new AutoreleasePool();
				static int Field( ulong state, int shift, int bits ) => RenderStateBits.Field( state, shift, bits );

				var descriptor = ObjC.New( ObjC.Class( "MTLDepthStencilDescriptor" ) );
				var depthTest = Field( state, RenderStateBits.DepthTest, 1 ) != 0;
				ObjC.Send( descriptor, Sel.setDepthCompareFunction_, depthTest ? (nint)Field( state, RenderStateBits.DepthCompare, 3 ) : MTLCompareFunction.Always );
				// With the test off the write stays as asked: the engine's passes (depth resolve) write depth without testing, as in D3D
				ObjC.Send( descriptor, Sel.setDepthWriteEnabled_, Field( state, RenderStateBits.DepthWrite, 1 ) );

				if ( Field( state, RenderStateBits.StencilTest, 1 ) != 0 )
				{
					var read = Field( state, RenderStateBits.ReadMask, 8 );
					var write = Field( state, RenderStateBits.WriteMask, 8 );
					foreach ( var (shift, setter) in new[] { (RenderStateBits.StencilFront, Sel.setFrontFaceStencil_), (RenderStateBits.StencilBack, Sel.setBackFaceStencil_) } )
					{
						var ops = Field( state, shift, 12 );
						var stencil = ObjC.New( ObjC.Class( "MTLStencilDescriptor" ) );
						ObjC.Send( stencil, Sel.setStencilFailureOperation_, MtlFormats.Stencil( (StencilOp)(ops & 7) ) );
						ObjC.Send( stencil, Sel.setDepthStencilPassOperation_, MtlFormats.Stencil( (StencilOp)((ops >> 3) & 7) ) );
						ObjC.Send( stencil, Sel.setDepthFailureOperation_, MtlFormats.Stencil( (StencilOp)((ops >> 6) & 7) ) );
						ObjC.Send( stencil, Sel.setStencilCompareFunction_, (nint)((ops >> 9) & 7) );
						ObjC.Send( stencil, Sel.setReadMask_, read );
						ObjC.Send( stencil, Sel.setWriteMask_, write );
						ObjC.Send( descriptor, setter, stencil );
						ObjC.Release( stencil );
					}
				}

				made = ObjC.Send( Mtl, Sel.newDepthStencilStateWithDescriptor_, descriptor );
				ObjC.Release( descriptor );
				if ( made == 0 ) throw new GpuException( "Metal couldn't make a depth stencil state" );
				depthStencilStates[state] = made;
				return made;
			}
		}

		void DestroyDepthStencilStates()
		{
			lock ( depthStencilStates )
			{
				foreach ( var state in depthStencilStates.Values ) ObjC.Release( state );
				depthStencilStates.Clear();
			}
		}
	}
}
