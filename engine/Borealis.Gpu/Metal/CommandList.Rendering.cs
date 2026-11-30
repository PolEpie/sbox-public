using System;
using System.Threading;
using Borealis.Gpu.Metal;

namespace Borealis.Gpu
{
	/// <summary>
	/// The rendering half of the Metal command list: rendering scopes (encoders made lazily, suspended and resumed across
	/// lists), pipelines and the dynamic state they set, vertex and index buffers, draws, dispatches and occlusion queries.
	/// </summary>
	public sealed unsafe partial class CommandList
	{
		/// <summary>Selectors the rendering encoders need that <see cref="Sel"/> doesn't name, plus the pass descriptor class.</summary>
		static class RenderSel
		{
			public static readonly nint RenderPassDescriptor = ObjC.Class( "MTL4RenderPassDescriptor" );

			public static readonly nint setRenderTargetWidth_ = ObjC.Selector( "setRenderTargetWidth:" );
			public static readonly nint setRenderTargetHeight_ = ObjC.Selector( "setRenderTargetHeight:" );
			public static readonly nint setDefaultRasterSampleCount_ = ObjC.Selector( "setDefaultRasterSampleCount:" );
			public static readonly nint setVisibilityResultBuffer_ = ObjC.Selector( "setVisibilityResultBuffer:" );
			public static readonly nint setVisibilityResultMode_offset_ = ObjC.Selector( "setVisibilityResultMode:offset:" );
			public static readonly nint setCullMode_ = ObjC.Selector( "setCullMode:" );
			public static readonly nint setFrontFacingWinding_ = ObjC.Selector( "setFrontFacingWinding:" );
			public static readonly nint setTriangleFillMode_ = ObjC.Selector( "setTriangleFillMode:" );
			public static readonly nint setDepthClipMode_ = ObjC.Selector( "setDepthClipMode:" );
			public static readonly nint setDepthBias_slopeScale_clamp_ = ObjC.Selector( "setDepthBias:slopeScale:clamp:" );
			public static readonly nint setStencilReferenceValue_ = ObjC.Selector( "setStencilReferenceValue:" );
			public static readonly nint setScissorRect_ = ObjC.Selector( "setScissorRect:" );
			public static readonly nint setComputePipelineState_ = ObjC.Selector( "setComputePipelineState:" );
			public static readonly nint drawPrimitives_vertexStart_vertexCount_instanceCount_baseInstance_ = ObjC.Selector( "drawPrimitives:vertexStart:vertexCount:instanceCount:baseInstance:" );
			public static readonly nint drawIndexedPrimitives_indexCount_indexType_indexBuffer_indexBufferLength_instanceCount_baseVertex_baseInstance_ =
				ObjC.Selector( "drawIndexedPrimitives:indexCount:indexType:indexBuffer:indexBufferLength:instanceCount:baseVertex:baseInstance:" );
			public static readonly nint drawPrimitives_indirectBuffer_ = ObjC.Selector( "drawPrimitives:indirectBuffer:" );
			public static readonly nint drawIndexedPrimitives_indexType_indexBuffer_indexBufferLength_indirectBuffer_ =
				ObjC.Selector( "drawIndexedPrimitives:indexType:indexBuffer:indexBufferLength:indirectBuffer:" );
			public static readonly nint dispatchThreadgroups_threadsPerThreadgroup_ = ObjC.Selector( "dispatchThreadgroups:threadsPerThreadgroup:" );
			public static readonly nint dispatchThreadgroupsWithIndirectBuffer_threadsPerThreadgroup_ =
				ObjC.Selector( "dispatchThreadgroupsWithIndirectBuffer:threadsPerThreadgroup:" );
			public static readonly nint writeTimestamp_afterStage_intoHeap_atIndex_ = ObjC.Selector( "writeTimestampWithGranularity:afterStage:intoHeap:atIndex:" );
		}

		// Rendering scope: the pass as the scope began it, and whether its encoder has been made
		readonly ColorTarget[] passColors = new ColorTarget[8];
		int passColorCount;
		DepthTarget passDepth;
		bool passHasDepth;
		bool passResume, passSuspend, passOpened;
		nint passVisibility;

		// Dynamic state as the next draw must see it, and what the current encoder already has
		nint curPipeline, curPrimitive;
		bool curWireframe, curClamp;
		ulong renderState;
		bool renderStateSet;
		MTLViewport viewport;
		MTLScissorRect scissor;
		float biasConstant, biasSlope, biasClamp;
		byte stencilRef;
		nint curCompute;
		MTLSize curThreads;
		bool pipelineDirty, fixedDirty, biasDirty, viewportDirty, scissorDirty, stencilDirty, computeDirty;

		// Vertex and index buffers, as where they are on the GPU: slot s binds at MetalAbi.VertexBufferBase - s
		readonly ulong[] vertexAddress = new ulong[8];
		int vertexDirty;
		ulong indexAddress;
		long indexLength;
		IndexFormat indexFormat;

		bool skippingDraws;
		int skippedDraws;

		/// <summary>Whether draws are skipped because the pipeline bound last is still being made.</summary>
		public bool SkippingDraws => skippingDraws;

		/// <summary>Draws skipped since the list began because their pipeline wasn't made yet.</summary>
		public int SkippedDraws => skippedDraws;

		/// <summary>The size of the open rendering scope's targets, in pixels.</summary>
		public (int Width, int Height) RenderSize { get; private set; }

		/// <summary>Begin a rendering scope over colour and depth targets. Targets stay as the scope began them until it ends.</summary>
		public void BeginRendering( ReadOnlySpan<ColorTarget> colors, in DepthTarget depth = default, RenderingFlags flags = RenderingFlags.None )
		{
			Recording();
			if ( rendering ) throw new InvalidOperationException( "BeginRendering isn't allowed while rendering: end rendering first" );
			if ( colors.Length > 8 ) throw new ArgumentException( "At most 8 colour targets", nameof( colors ) );

			int width, height;
			if ( colors.Length > 0 ) (width, height) = SizeOf( colors[0].Texture, colors[0].Mip );
			else if ( depth.Texture.IsValid ) (width, height) = SizeOf( depth.Texture, depth.Mip );
			else throw new ArgumentException( "Rendering needs a colour or depth target" );

			for ( int i = 0; i < colors.Length; i++ ) passColors[i] = colors[i];
			passColorCount = colors.Length;
			passDepth = depth;
			passHasDepth = depth.Texture.IsValid;
			BeginScope( flags, width, height );
		}

		/// <summary>Begin a rendering scope with no colour or depth targets, for draws whose only output is an occlusion query.</summary>
		public void BeginRenderingWithoutAttachments( int width, int height )
		{
			Recording();
			if ( rendering ) throw new InvalidOperationException( "BeginRendering isn't allowed while rendering: end rendering first" );
			passColorCount = 0;
			passHasDepth = false;
			BeginScope( RenderingFlags.None, width, height );
		}

		/// <summary>End the rendering scope: its encoder ends, and a scope that suspends leaves its pass for the next list to resume.</summary>
		public void EndRendering()
		{
			Recording();
			if ( !rendering ) throw new InvalidOperationException( "Not rendering" );

			EnsureRenderEncoder();
			EndEncoder();
			rendering = false;
			suspended = passSuspend;
			if ( passSuspend ) SuspendedKey = TargetsKey();
			passResume = passSuspend = passOpened = false;
			passVisibility = 0;
			passColorCount = 0;
			passHasDepth = false;
		}

		/// <summary>Set the viewport the draws that follow use.</summary>
		public void SetViewport( float x, float y, float width, float height, float minDepth = 0, float maxDepth = 1 )
		{
			Recording();
			viewport = new MTLViewport { OriginX = x, OriginY = y, Width = width, Height = height, ZNear = minDepth, ZFar = maxDepth };
			viewportDirty = true;
		}

		/// <summary>Set the scissor rectangle the draws that follow use.</summary>
		public void SetScissor( int x, int y, int width, int height )
		{
			Recording();
			scissor = new MTLScissorRect { X = x, Y = y, Width = width, Height = height };
			scissorDirty = true;
		}

		/// <summary>Set the depth bias the draws that follow use, where the pipeline enables it.</summary>
		public void SetDepthBias( float constant, float slope, float clamp = 0 )
		{
			Recording();
			(biasConstant, biasSlope, biasClamp) = (constant, slope, clamp);
			biasDirty = true;
		}

		/// <summary>Set the stencil reference value the draws that follow use.</summary>
		public void SetStencilReference( byte reference )
		{
			Recording();
			stencilRef = reference;
			stencilDirty = true;
		}

		/// <summary>Bind a graphics or compute pipeline. Compute pipelines end the rendering scope's work, so they can't be bound while rendering.</summary>
		public void SetPipeline( PipelineHandle pipeline )
		{
			Recording();
			ref var record = ref device.Get( pipeline );
			if ( record.BindPoint == Device.BindPointCompute ) OutsideRendering();
			lastBindPoint = record.BindPoint;

			// A graphics pipeline still being made skips its draws until another graphics pipeline is bound
			var made = System.Threading.Volatile.Read( ref record.Pipeline );
			if ( made == 0 )
			{
				if ( record.BindPoint == Device.BindPointCompute ) throw new InvalidOperationException( "Compute pipelines are always made whole" );
				skippingDraws = true;
				return;
			}

			if ( record.BindPoint == Device.BindPointCompute )
			{
				if ( curCompute != made ) pipelines++;
				curCompute = made;
				curThreads = record.Threads;
				computeDirty = true;
				return;
			}

			skippingDraws = false;
			if ( made != curPipeline )
			{
				curPipeline = made;
				curPrimitive = record.Primitive;
				curWireframe = record.Wireframe;
				curClamp = record.DepthClamp;
				pipelineDirty = true;
				pipelines++;
				fixedDirty = true;
			}

			if ( !renderStateSet || record.RenderState != renderState )
			{
				renderState = record.RenderState;
				renderStateSet = true;
				fixedDirty = true;
				biasDirty = true;
			}
		}

		/// <summary>Bind a vertex buffer to slot 0 to 7 at <paramref name="offset"/>.</summary>
		public void SetVertexBuffer( int slot, BufferHandle buffer, long offset = 0 )
		{
			Recording();
			if ( (uint)slot >= 8 ) throw new ArgumentOutOfRangeException( nameof( slot ), "Metal vertex slots are 0 to 7" );
			vertexAddress[slot] = device.Get( buffer ).GpuAddress + (ulong)offset;
			vertexDirty |= 1 << slot;
		}

		/// <summary>Bind the index buffer the indexed draws read.</summary>
		public void SetIndexBuffer( BufferHandle buffer, IndexFormat format, long offset = 0 )
		{
			Recording();
			ref var record = ref device.Get( buffer );
			indexAddress = record.GpuAddress + (ulong)offset;
			indexLength = record.Size - offset;
			indexFormat = format;
		}

		/// <summary>Draw non-indexed vertices.</summary>
		public void Draw( int vertexCount, int instanceCount = 1, int firstVertex = 0, int firstInstance = 0 )
		{
			var encoder = BeginDraw();
			if ( encoder == 0 || vertexCount <= 0 || instanceCount <= 0 ) return;
			ObjC.SendFast( encoder, RenderSel.drawPrimitives_vertexStart_vertexCount_instanceCount_baseInstance_, curPrimitive, firstVertex, vertexCount, instanceCount, firstInstance );
		}

		/// <summary>Draw indexed vertices from the bound index buffer.</summary>
		public void DrawIndexed( int indexCount, int instanceCount = 1, int firstIndex = 0, int vertexOffset = 0, int firstInstance = 0 )
		{
			var encoder = BeginDraw();
			if ( encoder == 0 || indexCount <= 0 || instanceCount <= 0 ) return;
			if ( indexAddress == 0 ) throw new InvalidOperationException( "Indexed draws need an index buffer: call SetIndexBuffer first" );
			var skipped = (long)firstIndex * IndexStride();
			ObjC.SendFast( encoder, RenderSel.drawIndexedPrimitives_indexCount_indexType_indexBuffer_indexBufferLength_instanceCount_baseVertex_baseInstance_,
				curPrimitive, indexCount, MtlFormats.Index( indexFormat ), (nint)(indexAddress + (ulong)skipped), (nint)(indexLength - skipped), instanceCount, vertexOffset, firstInstance );
		}

		/// <summary>Draw non-indexed vertices with arguments from a buffer: <paramref name="count"/> draws, <paramref name="stride"/> bytes apart.</summary>
		public void DrawIndirect( BufferHandle arguments, long offset, int count, int stride = 16 )
		{
			var encoder = BeginDraw();
			if ( encoder == 0 ) return;
			var address = device.Get( arguments ).GpuAddress + (ulong)offset;
			for ( int i = 0; i < count; i++ )
			{
				ObjC.SendFast( encoder, RenderSel.drawPrimitives_indirectBuffer_, curPrimitive, (nint)(address + (ulong)((long)i * stride)) );
			}
		}

		/// <summary>Draw indexed vertices with arguments from a buffer: <paramref name="count"/> draws, <paramref name="stride"/> bytes apart.</summary>
		public void DrawIndexedIndirect( BufferHandle arguments, long offset, int count, int stride = 20 )
		{
			var encoder = BeginDraw();
			if ( encoder == 0 ) return;
			if ( indexAddress == 0 ) throw new InvalidOperationException( "Indexed draws need an index buffer: call SetIndexBuffer first" );
			var address = device.Get( arguments ).GpuAddress + (ulong)offset;
			for ( int i = 0; i < count; i++ )
			{
				ObjC.SendFast( encoder, RenderSel.drawIndexedPrimitives_indexType_indexBuffer_indexBufferLength_indirectBuffer_,
					curPrimitive, MtlFormats.Index( indexFormat ), (nint)indexAddress, (nint)indexLength, (nint)(address + (ulong)((long)i * stride)) );
			}
		}

		/// <summary>Counted indexed draws aren't available on Metal; the caller draws without the count.</summary>
		public void DrawIndexedIndirectCount( BufferHandle arguments, long offset, BufferHandle countBuffer, long countOffset, int maxCount, int stride = 20 ) =>
			throw new NotSupportedException( "Counted indexed draws aren't supported by the Metal device" );

		/// <summary>Mesh tasks aren't available on Metal.</summary>
		public void DrawMeshTasksIndirect( BufferHandle arguments, long offset, int count = 1, int stride = 12 ) =>
			throw new NotSupportedException( "Mesh shaders aren't supported by the Metal device" );

		/// <summary>Counted mesh tasks aren't available on Metal.</summary>
		public void DrawMeshTasksIndirectCount( BufferHandle arguments, long offset, BufferHandle countBuffer, long countOffset, int maxCount, int stride = 12 ) =>
			throw new NotSupportedException( "Mesh shaders aren't supported by the Metal device" );

		/// <summary>Dispatch compute threadgroups for the compute pipeline bound last.</summary>
		public void Dispatch( int x, int y = 1, int z = 1 )
		{
			Recording();
			OutsideRendering();
			device.CheckGroupCounts( x, y, z );
			var encoder = PrepareCompute();
			ObjC.SendFast( encoder, RenderSel.dispatchThreadgroups_threadsPerThreadgroup_, new MTLSize { Width = x, Height = y, Depth = z }, curThreads );
		}

		/// <summary>Dispatch compute threadgroups with their counts read from a buffer (three 32-bit words).</summary>
		public void DispatchIndirect( BufferHandle arguments, long offset = 0 )
		{
			Recording();
			OutsideRendering();
			var encoder = PrepareCompute();
			var address = device.Get( arguments ).GpuAddress + (ulong)offset;
			ObjC.SendFast( encoder, RenderSel.dispatchThreadgroupsWithIndirectBuffer_threadsPerThreadgroup_, (nint)address, curThreads );
		}

		/// <summary>Clear a rectangle of the depth attachment to 0 by drawing a triangle that writes depth only.</summary>
		public void ClearDepthRegion( int x, int y, int width, int height )
		{
			Recording();
			if ( !rendering ) throw new InvalidOperationException( "ClearDepthRegion needs a rendering scope with a depth attachment" );
			if ( !passHasDepth ) throw new InvalidOperationException( "ClearDepthRegion needs a depth attachment" );

			var encoder = EnsureRenderEncoder();
			ref var depth = ref device.Get( passDepth.Texture );
			var format = depth.Info.Format;
			var depthFormat = MtlFormats.Pixel( format );
			var stencilFormat = format.HasStencil() ? depthFormat : 0;
			var pipeline = device.Builtin.ClearDepthPipeline( depthFormat, stencilFormat, depth.Info.Samples );
			ObjC.SendFast( encoder, Sel.setRenderPipelineState_, pipeline );
			ObjC.SendFast( encoder, Sel.setDepthStencilState_, device.Builtin.BuiltinDepthState );
			ObjC.SendFast( encoder, RenderSel.setScissorRect_, new MTLScissorRect { X = x, Y = y, Width = width, Height = height } );
			ObjC.SendFast( encoder, Sel.setViewport_, new MTLViewport { OriginX = 0, OriginY = 0, Width = RenderSize.Width, Height = RenderSize.Height, ZNear = 0, ZFar = 1 } );

			float zero = 0;
			BindBytes( 0, (nint)(&zero), sizeof( float ) );
			ObjC.SendFast( encoder, Sel.drawPrimitives_vertexStart_vertexCount_, MTLPrimitiveType.Triangle, 0, 3 );

			// The pipeline, state and slot 0 the caller set are replaced: they're re-applied before the next draw, and set 0, which
			// buffer 0 held, is bound again
			pipelineDirty = fixedDirty = biasDirty = viewportDirty = scissorDirty = stencilDirty = true;
			vertexDirty = 0xFF;
			dirty[0] |= 1;
			dirty[1] |= 1;
		}

		/// <summary>Count samples passing the depth and stencil tests into a query's result, between this and <see cref="EndQuery(OcclusionQueries, int)"/>.</summary>
		public void BeginQuery( OcclusionQueries queries, int index )
		{
			Recording();
			if ( !rendering ) throw new InvalidOperationException( "Occlusion queries count inside a rendering scope" );
			if ( (uint)index >= (uint)queries.Count ) throw new ArgumentOutOfRangeException( nameof( index ) );

			// The visibility buffer is set when the encoder is made, so a different one ends the encoder: its pass reopens
			var buffer = queries.Buffer;
			if ( passVisibility != buffer && RenderEncoderOpen ) EndEncoder();
			passVisibility = buffer;

			var encoder = EnsureRenderEncoder();
			ObjC.SendFast( encoder, RenderSel.setVisibilityResultMode_offset_, (nint)MTLRaster.VisibilityCounting, index * 8 );
			queries.Note( index, this );
		}

		/// <summary>Stop counting into the query begun with <see cref="BeginQuery(OcclusionQueries, int)"/>.</summary>
		public void EndQuery( OcclusionQueries queries, int index )
		{
			Recording();
			if ( !rendering ) throw new InvalidOperationException( "Occlusion queries count inside a rendering scope" );
			var encoder = EnsureRenderEncoder();
			ObjC.SendFast( encoder, RenderSel.setVisibilityResultMode_offset_, (nint)MTLRaster.VisibilityDisabled, 0 );
		}

		/// <summary>Reset occlusion queries before counting into them again (outside rendering).</summary>
		public void ResetQueries( OcclusionQueries queries, int first, int count ) => OutsideRendering();

		/// <summary>Forget the rendering scope and its dynamic state when a list begins.</summary>
		void ResetRendering()
		{
			rendering = false;
			passColorCount = 0;
			passHasDepth = false;
			passResume = passSuspend = passOpened = false;
			passVisibility = 0;
			skippingDraws = false;
			skippedDraws = 0;
			curPipeline = curPrimitive = curCompute = 0;
			curWireframe = curClamp = false;
			renderStateSet = false;
			renderState = 0;
			indexAddress = 0;
			indexLength = 0;
			Array.Clear( vertexAddress );
			RenderSize = (0, 0);
			ForgetRenderingState();
		}

		/// <summary>End the open encoder when a list is abandoned mid-scope.</summary>
		void AbandonRendering()
		{
			if ( RenderEncoderOpen ) EndEncoder();
			rendering = false;
		}

		/// <summary>A new encoder knows none of the state: everything is re-applied before the next draw or dispatch.</summary>
		void ForgetRenderingState()
		{
			pipelineDirty = fixedDirty = biasDirty = viewportDirty = scissorDirty = stencilDirty = computeDirty = true;
			vertexDirty = 0xFF;
		}

		/// <summary>What identifies the targets of the first scope that resumes one, and of the last that suspends: scopes pair when theirs match.</summary>
		internal ulong ResumedKey, SuspendedKey;

		// The open scope's targets and what it does with them, as one number
		ulong TargetsKey()
		{
			var hash = new HashCode();
			hash.Add( passColorCount );
			for ( int i = 0; i < passColorCount; i++ )
			{
				ref var c = ref passColors[i];
				hash.Add( c.Texture ); hash.Add( c.Mip ); hash.Add( c.Layer ); hash.Add( c.Srgb ); hash.Add( c.Store ); hash.Add( c.ResolveTarget );
			}

			hash.Add( passHasDepth );
			if ( passHasDepth ) { hash.Add( passDepth.Texture ); hash.Add( passDepth.Mip ); hash.Add( passDepth.Layer ); hash.Add( passDepth.Store ); hash.Add( passDepth.ReadOnly ); hash.Add( passDepth.ResolveTarget ); }
			return (ulong)hash.ToHashCode();
		}

		/// <summary>A suspended scope ends here: the next scope in this list is not a resume of it.</summary>
		void EndSuspended() => suspended = false;

		void BeginScope( RenderingFlags flags, int width, int height )
		{
			var resume = (flags & RenderingFlags.Resume) != 0 && !acted;
			if ( suspended ) EndSuspended();

			rendering = true;
			scopes++;
			if ( resume ) resumed++;
			if ( resume && !StartsResumed && scopes == 1 )
			{
				StartsResumed = true;
				ResumedKey = TargetsKey();
			}

			passResume = resume;
			passSuspend = (flags & RenderingFlags.Suspend) != 0;
			passOpened = false;
			passVisibility = 0;
			RenderSize = (width, height);

			SetViewport( 0, 0, width, height );
			SetScissor( 0, 0, width, height );
		}

		(int Width, int Height) SizeOf( TextureHandle texture, int mip )
		{
			var info = device.Get( texture ).Info;
			return (Math.Max( info.Width >> mip, 1 ), Math.Max( info.Height >> mip, 1 ));
		}

		int IndexStride() => indexFormat == IndexFormat.UInt16 ? 2 : 4;

		/// <summary>Get ready for a draw: its encoder, and the state it needs. The encoder is 0 when the draw is skipped.</summary>
		nint BeginDraw()
		{
			Recording();
			if ( !rendering ) throw new InvalidOperationException( "Draws happen while rendering: call BeginRendering first" );
			if ( skippingDraws )
			{
				skippedDraws++;
				device.CountSkippedDraw();
				return 0;
			}
			if ( curPipeline == 0 ) throw new InvalidOperationException( "Draws need a graphics pipeline: call SetPipeline first" );

			var encoder = EnsureRenderEncoder();
			ApplyRenderState( encoder );
			ApplyBindings( Device.BindPointGraphics );
			draws++;
			return encoder;
		}

		nint PrepareCompute()
		{
			if ( curCompute == 0 ) throw new InvalidOperationException( "Dispatches need a compute pipeline: call SetPipeline first" );
			var encoder = ComputeEncoder();
			if ( computeDirty )
			{
				ObjC.SendFast( encoder, RenderSel.setComputePipelineState_, curCompute );
				computeDirty = false;
			}
			ApplyBindings( Device.BindPointCompute );
			return encoder;
		}

		/// <summary>Make the encoder for the open scope if it isn't open: a scope reopened after a query loads what it drew.</summary>
		nint EnsureRenderEncoder()
		{
			if ( RenderEncoderOpen ) return encoder;

			var descriptor = ObjC.New( RenderSel.RenderPassDescriptor );
			using ( var pool = new AutoreleasePool() )
			{
				ConfigurePass( descriptor );
			}
			var made = RenderEncoder( descriptor );
			ObjC.Release( ref descriptor );
			passOpened = true;
			return made;
		}

		void ConfigurePass( nint descriptor )
		{
			if ( passColorCount == 0 && !passHasDepth )
			{
				ObjC.SendFast( descriptor, RenderSel.setRenderTargetWidth_, RenderSize.Width );
				ObjC.SendFast( descriptor, RenderSel.setRenderTargetHeight_, RenderSize.Height );
				ObjC.SendFast( descriptor, RenderSel.setDefaultRasterSampleCount_, 1 );
			}
			if ( passVisibility != 0 ) ObjC.SendFast( descriptor, RenderSel.setVisibilityResultBuffer_, passVisibility );

			var attachments = ObjC.Send( descriptor, Sel.colorAttachments );
			for ( int i = 0; i < passColorCount; i++ )
			{
				ref var target = ref passColors[i];
				ref var texture = ref device.Get( target.Texture );
				var attachment = ObjC.Send( attachments, Sel.objectAtIndexedSubscript_, i );
				var image = target.Srgb && texture.SrgbView != 0 ? texture.SrgbView : texture.Image;
				Attach( attachment, image, target.Mip, target.Layer, LoadAction( target.Load ), StoreAction( target.Store == StoreOp.Store, target.ResolveTarget.IsValid, false ) );
				if ( target.Load == LoadOp.Clear )
				{
					ObjC.Send( attachment, Sel.setClearColor_, new MTLClearColor { Red = target.ClearColor.X, Green = target.ClearColor.Y, Blue = target.ClearColor.Z, Alpha = target.ClearColor.W } );
				}
				if ( target.ResolveTarget.IsValid ) Resolve( attachment, target.ResolveTarget );
			}

			if ( !passHasDepth ) return;
			ref var depth = ref device.Get( passDepth.Texture );
			var depthAttachment = ObjC.Send( descriptor, Sel.depthAttachment );
			var store = StoreAction( passDepth.Store == StoreOp.Store, passDepth.ResolveTarget.IsValid, passDepth.ReadOnly );
			Attach( depthAttachment, depth.Image, passDepth.Mip, passDepth.Layer, LoadAction( passDepth.Load ), store );
			ObjC.Send( depthAttachment, Sel.setClearDepth_, (double)passDepth.ClearDepth );
			if ( passDepth.ResolveTarget.IsValid ) Resolve( depthAttachment, passDepth.ResolveTarget );

			if ( !depth.Info.Format.HasStencil() ) return;
			var stencilAttachment = ObjC.Send( descriptor, Sel.stencilAttachment );
			Attach( stencilAttachment, depth.Image, passDepth.Mip, passDepth.Layer, LoadAction( passDepth.Load ), store );
			ObjC.SendFast( stencilAttachment, Sel.setClearStencil_, passDepth.ClearStencil );
		}

		void Attach( nint attachment, nint texture, int level, int slice, nint load, nint store )
		{
			ObjC.SendFast( attachment, Sel.setTexture_, texture );
			ObjC.SendFast( attachment, Sel.setLevel_, level );
			ObjC.SendFast( attachment, Sel.setSlice_, slice );
			ObjC.SendFast( attachment, Sel.setLoadAction_, load );
			ObjC.SendFast( attachment, Sel.setStoreAction_, store );
		}

		void Resolve( nint attachment, TextureHandle target )
		{
			ObjC.SendFast( attachment, Sel.setResolveTexture_, device.Get( target ).Image );
			ObjC.SendFast( attachment, Sel.setResolveLevel_, 0 );
			ObjC.SendFast( attachment, Sel.setResolveSlice_, 0 );
		}

		// A segment after the first (resumed, or reopened after a query) loads what the pass drew; otherwise the scope's load op applies
		nint LoadAction( LoadOp op ) => passResume || passOpened ? (nint)MTLLoadAction.Load
			: op switch
			{
				LoadOp.Clear => (nint)MTLLoadAction.Clear,
				LoadOp.Load => (nint)MTLLoadAction.Load,
				_ => (nint)MTLLoadAction.DontCare,
			};

		// Suspending keeps what the pass drew for the next list. A read-only depth attachment is stored too: DontCare would leave
		// the depth it tested against undefined for whoever samples it next
		nint StoreAction( bool store, bool resolve, bool readOnly )
		{
			if ( resolve ) return (nint)(passSuspend ? MTLStoreAction.StoreAndMultisampleResolve : MTLStoreAction.MultisampleResolve);
			if ( readOnly ) return (nint)MTLStoreAction.Store;
			return passSuspend || store ? (nint)MTLStoreAction.Store : (nint)MTLStoreAction.DontCare;
		}

		void ApplyRenderState( nint encoder )
		{
			if ( pipelineDirty )
			{
				ObjC.SendFast( encoder, Sel.setRenderPipelineState_, curPipeline );
				pipelineDirty = false;
			}

			if ( fixedDirty )
			{
				var state = renderState;
				var frontFace = RenderStateBits.Field( state, RenderStateBits.FrontFace, 1 );
				ObjC.SendFast( encoder, RenderSel.setCullMode_, (nint)RenderStateBits.Field( state, RenderStateBits.Cull, 2 ) );
				ObjC.SendFast( encoder, RenderSel.setFrontFacingWinding_, frontFace == 0 ? (nint)MTLRaster.WindingCounterClockwise : (nint)MTLRaster.WindingClockwise );
				ObjC.SendFast( encoder, RenderSel.setTriangleFillMode_, curWireframe ? (nint)MTLRaster.FillLines : (nint)MTLRaster.FillFill );
				ObjC.SendFast( encoder, RenderSel.setDepthClipMode_, curClamp ? (nint)MTLRaster.DepthClipClamp : (nint)MTLRaster.DepthClipClip );
				ObjC.SendFast( encoder, Sel.setDepthStencilState_, device.DepthStencilState( state & RenderStateBits.DepthStencilMask ) );
				fixedDirty = false;
			}

			if ( biasDirty )
			{
				// Metal has no enable: a pipeline without depth bias gets zeros
				var enabled = RenderStateBits.Field( renderState, RenderStateBits.DepthBias, 1 ) != 0;
				ObjC.SendFast( encoder, RenderSel.setDepthBias_slopeScale_clamp_, enabled ? biasConstant : 0f, enabled ? biasSlope : 0f, enabled ? biasClamp : 0f );
				biasDirty = false;
			}

			if ( viewportDirty )
			{
				ObjC.SendFast( encoder, Sel.setViewport_, viewport );
				viewportDirty = false;
			}

			if ( scissorDirty )
			{
				ObjC.SendFast( encoder, RenderSel.setScissorRect_, scissor );
				scissorDirty = false;
			}

			if ( stencilDirty )
			{
				ObjC.SendFast( encoder, RenderSel.setStencilReferenceValue_, stencilRef );
				stencilDirty = false;
			}

			for ( int slot = 0; slot < 8; slot++ )
			{
				if ( (vertexDirty & (1 << slot)) == 0 ) continue;
				if ( vertexAddress[slot] != 0 ) BindAddress( MetalAbi.VertexBufferBase - slot, vertexAddress[slot] );
			}
			vertexDirty = 0;
		}
	}
}
