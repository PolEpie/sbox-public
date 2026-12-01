using Borealis.Gpu.Metal;
using System.Numerics;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// Copies, uploads, blits, resolves, clears and fills, recorded on the list's blit or render encoders.
/// </summary>
public sealed unsafe partial class CommandList
{
	const long PageSize = 4 << 20;
	internal static readonly long[] PageSizes = [256 << 10, 1 << 20, PageSize];

	UploadPage page;
	readonly List<UploadPage> pages = [];

	/// <summary>Bytes of upload memory reserved for this list in one allocation.</summary>
	/// <param name="size">Bytes needed.</param>
	/// <param name="alignment">Alignment of the returned data, at least 16.</param>
	public UploadAllocation AllocateUpload( int size, int alignment = 256 )
	{
		var align = (long)Math.Max( alignment, 16 );
		var offset = page is null ? 0 : (page.Used + align - 1) & ~(align - 1);
		if ( page is null || offset + size > page.Size )
		{
			NewPage( size );
			offset = (page.Used + align - 1) & ~(align - 1);
		}

		page.Used = offset + size;
		return new UploadAllocation
		{
			Buffer = page.Buffer,
			Offset = offset,
			Data = new Span<byte>( (void*)(page.Mapped + (nint)offset), size ),
			Address = page.Address + (ulong)offset,
		};
	}

	/// <summary>Copy one value into upload memory and return the buffer and offset it lives at.</summary>
	public (BufferHandle Buffer, long Offset) Upload<T>( in T value ) where T : unmanaged
	{
		var allocation = AllocateUpload( sizeof( T ), device.Capabilities.UniformAlignment );
		MemoryMarshal.Write( allocation.Data, in value );
		return (allocation.Buffer, allocation.Offset);
	}

	/// <summary>Make the page for an allocation of <paramref name="size"/> bytes current, reusing a free page of its class when one exists.</summary>
	void NewPage( int size )
	{
		var previous = page is null ? -1 : page.Class;
		var pageClass = -1;
		for ( int i = 0; i < PageSizes.Length; i++ )
		{
			if ( i <= previous || PageSizes[i] < size ) continue;
			pageClass = i;
			break;
		}

		var pageSize = pageClass < 0 ? size : PageSizes[pageClass];
		Interlocked.Increment( ref device.UploadPagesTaken );
		if ( pageClass >= 0 ) Interlocked.Increment( ref device.UploadPagesTakenBySize[pageClass] );

		if ( pageClass >= 0 && device.FreePages[pageClass].TryTake( out var reused ) )
		{
			reused.Used = 0;
			pages.Add( reused );
			page = reused;
			return;
		}

		Interlocked.Increment( ref device.UploadPageMisses );
		if ( pageClass >= 0 ) Interlocked.Increment( ref device.UploadPagesMadeBySize[pageClass] );

		var fresh = CreatePage( device, pageSize, pageClass );
		pages.Add( fresh );
		page = fresh;
	}

	/// <summary>A new shared-storage upload buffer, mapped for its whole life.</summary>
	static UploadPage CreatePage( Device device, long pageSize, int pageClass )
	{
		var buffer = device.CreateBuffer( new BufferInfo
		{
			Size = pageSize,
			Usage = BufferUsage.Uniform | BufferUsage.Storage | BufferUsage.Vertex | BufferUsage.Index | BufferUsage.Indirect,
			Memory = MemoryLocation.Upload,
			Name = "Upload page",
			Content = true,
		} );

		ref var record = ref device.Get( buffer );
		Interlocked.Add( ref device.UploadPageBytes, pageSize );
		return new UploadPage { Buffer = buffer, MtlBuffer = record.Buffer, Mapped = ObjC.Send( record.Buffer, Sel.contents ), Address = record.GpuAddress, Size = pageSize, Class = pageClass };
	}

	/// <summary>Return this list's upload pages to the device, after the list has completed on the GPU.</summary>
	void ReleasePages()
	{
		foreach ( var p in pages )
		{
			if ( p.Class >= 0 )
			{
				p.Used = 0;
				device.FreePages[p.Class].Add( p );
			}
			else device.DestroyPage( p );
		}

		pages.Clear();
		page = null;
	}

	/// <summary>Forget this list's upload pages before it is reused.</summary>
	void ResetCopies()
	{
		pages.Clear();
		page = null;
	}

	/// <summary>Destroy this list's upload pages.</summary>
	void DestroyPages()
	{
		foreach ( var p in pages ) device.DestroyPage( p );
		pages.Clear();
		page = null;
	}

	/// <summary>
	/// Copy data into a buffer, through upload memory, ordered with the rest of the list. Barrier the destination for
	/// whatever reads it next.
	/// </summary>
	public void UpdateBuffer( BufferHandle buffer, ReadOnlySpan<byte> data, long offset = 0 )
	{
		OutsideRendering();
		if ( data.IsEmpty ) return;

		using var pool = new AutoreleasePool();
		var allocation = AllocateUpload( data.Length, 16 );
		data.CopyTo( allocation.Data );
		CopyBufferRange( BlitEncoder(), allocation.Buffer, allocation.Offset, buffer, offset, data.Length );
	}

	/// <summary>
	/// Copy elements into a buffer, through upload memory, ordered with the rest of the list.
	/// </summary>
	public void UpdateBuffer<T>( BufferHandle buffer, ReadOnlySpan<T> data, long offset = 0 ) where T : unmanaged => UpdateBuffer( buffer, MemoryMarshal.AsBytes( data ), offset );

	/// <summary>
	/// Copy tightly packed rows into a region of one mip and layer of a texture, which must be in
	/// <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	public void UpdateTexture( TextureHandle texture, ReadOnlySpan<byte> data, int mip, int layer, int width, int height, int x = 0, int y = 0 )
	{
		OutsideRendering();

		// A volume larger than an upload page goes a page's worth of whole slices at a time, through recycled pages, rather
		// than through an upload buffer of its own made for it
		ref var record = ref device.Get( texture );
		var bytesPerBlock = record.Info.Format.BytesPerBlock();
		// The GCD with 16 is the smaller power of two dividing the two alignments.
		var alignment = 16 * (bytesPerBlock >> Math.Min( 4, BitOperations.TrailingZeroCount( (uint)bytesPerBlock ) ));
		var depth = VolumeDepth( in record.Info, mip );
		using var pool = new AutoreleasePool();
		if ( data.Length > PageSize && depth > 1 && data.Length % depth == 0 )
		{
			var slice = data.Length / depth;
			var perChunk = (int)Math.Max( PageSize / slice, 1 );
			for ( int z = 0; z < depth; z += perChunk )
			{
				var slices = Math.Min( perChunk, depth - z );
				var chunk = AllocateUpload( slice * slices, alignment );
				data.Slice( z * slice, slice * slices ).CopyTo( chunk.Data );
				CopyBufferToTextureRegion( BlitEncoder(), chunk.Buffer, chunk.Offset, texture, mip, layer, width, height, x, y, z, slices );
			}

			return;
		}

		var allocation = AllocateUpload( data.Length, alignment );
		data.CopyTo( allocation.Data );
		CopyBufferToTextureRegion( BlitEncoder(), allocation.Buffer, allocation.Offset, texture, mip, layer, width, height, x, y, 0, -1 );
	}

	/// <summary>Copy bytes between buffers.</summary>
	public void CopyBuffer( BufferHandle source, long sourceOffset, BufferHandle destination, long destinationOffset, long size )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		CopyBufferRange( BlitEncoder(), source, sourceOffset, destination, destinationOffset, size );
	}

	/// <summary>
	/// Copy tightly packed rows from a buffer into a region of one mip and layer of a texture in
	/// <see cref="ImageLayout.CopyDestination"/>: every slice of a volume's mip, one after another.
	/// </summary>
	public void CopyBufferToTexture( BufferHandle source, long offset, TextureHandle texture, int mip, int layer, int width, int height, int x = 0, int y = 0 ) =>
		CopyBufferToTexture( source, offset, texture, mip, layer, width, height, x, y, 0, -1 );

	/// <summary>
	/// <see cref="CopyBufferToTexture(BufferHandle, long, TextureHandle, int, int, int, int, int, int)"/> into
	/// <paramref name="slices"/> slices of a volume's mip from slice <paramref name="z"/> (-1: every slice).
	/// </summary>
	public void CopyBufferToTexture( BufferHandle source, long offset, TextureHandle texture, int mip, int layer, int width, int height, int x, int y, int z, int slices )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		CopyBufferToTextureRegion( BlitEncoder(), source, offset, texture, mip, layer, width, height, x, y, z, slices );
	}

	/// <summary>A row's bytes in a buffer copy: a depth stencil format copies its depth aspect alone, four bytes a texel, as Vulkan's depth copies do.</summary>
	static int DepthAwareRowPitch( Format format, int width ) => format.HasStencil() ? width * 4 : format.RowPitch( width );

	/// <summary>A mip's depth: its slices for a volume, else 1.</summary>
	static int VolumeDepth( in TextureInfo info, int mip ) => info.Dimension == TextureDimension.Texture3D ? Math.Max( info.Depth >> mip, 1 ) : 1;

	/// <summary>
	/// Copy one mip and layer of a texture in <see cref="ImageLayout.CopySource"/> into a buffer as tightly packed rows:
	/// every slice of a volume's mip, one after another.
	/// </summary>
	public void CopyTextureToBuffer( TextureHandle texture, int mip, int layer, BufferHandle destination, long offset = 0 )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var record = ref device.Get( texture );
		var width = Math.Max( record.Info.Width >> mip, 1 );
		var height = Math.Max( record.Info.Height >> mip, 1 );
		var depth = VolumeDepth( in record.Info, mip );
		var encoder = BlitEncoder();
		var buffer = device.Get( destination );
		var rowPitch = DepthAwareRowPitch( record.Info.Format, width );
		var options = record.Info.Format.HasStencil() ? MTLBlitOption.DepthFromDepthStencil : MTLBlitOption.None;
		ObjC.SendCopyTextureToBufferOptions( encoder, Sel.copyFromTexture_sourceSlice_sourceLevel_sourceOrigin_sourceSize_toBuffer_destinationOffset_destinationBytesPerRow_destinationBytesPerImage_options_,
			record.Image, layer, mip, new MTLOrigin(), new MTLSize { Width = width, Height = height, Depth = depth },
			buffer.Buffer, (nint)offset, rowPitch, rowPitch * height, (nint)options );
	}

	/// <summary>
	/// Copy <paramref name="layers"/> layers from <paramref name="layer"/> of one mip between textures made alike (every
	/// aspect, every slice of a volume), from <see cref="ImageLayout.CopySource"/> to <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	internal void CopyImage( TextureHandle source, TextureHandle destination, int mip, int layer, int layers )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var src = ref device.Get( source );
		ref var dst = ref device.Get( destination );
		var size = new MTLSize { Width = Math.Max( src.Info.Width >> mip, 1 ), Height = Math.Max( src.Info.Height >> mip, 1 ), Depth = VolumeDepth( in src.Info, mip ) };
		var encoder = BlitEncoder();
		for ( int l = 0; l < layers; l++ )
		{
			CopyTextureRegion( encoder, src.Image, layer + l, mip, new MTLOrigin(), size, dst.Image, layer + l, mip, new MTLOrigin() );
		}
	}

	/// <summary>
	/// Copy the first <paramref name="layers"/> layers of one mip between textures of the same size and format, from
	/// <see cref="ImageLayout.CopySource"/> to <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	public void CopyTexture( TextureHandle source, TextureHandle destination, int mip = 0, int layers = 1 )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var src = ref device.Get( source );
		ref var dst = ref device.Get( destination );
		var size = new MTLSize { Width = Math.Max( src.Info.Width >> mip, 1 ), Height = Math.Max( src.Info.Height >> mip, 1 ), Depth = 1 };
		var encoder = BlitEncoder();
		for ( int l = 0; l < layers; l++ )
		{
			CopyTextureRegion( encoder, src.Image, l, mip, new MTLOrigin(), size, dst.Image, l, mip, new MTLOrigin() );
		}
	}

	/// <summary>
	/// Copy one mip and layer of a texture into a mip and layer of another of the same format and size there, from
	/// <see cref="ImageLayout.CopySource"/> to <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	public void CopyTextureSubresource( TextureHandle source, int sourceMip, int sourceLayer, TextureHandle destination, int destinationMip, int destinationLayer )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var src = ref device.Get( source );
		ref var dst = ref device.Get( destination );
		var size = new MTLSize { Width = Math.Max( src.Info.Width >> sourceMip, 1 ), Height = Math.Max( src.Info.Height >> sourceMip, 1 ), Depth = 1 };
		CopyTextureRegion( BlitEncoder(), src.Image, sourceLayer, sourceMip, new MTLOrigin(), size, dst.Image, destinationLayer, destinationMip, new MTLOrigin() );
	}

	/// <summary>
	/// Copy a rectangle of mip 0, layer 0 between textures of the same format, from <see cref="ImageLayout.CopySource"/> to
	/// <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	public void CopyTextureRegion( TextureHandle source, TextureHandle destination, int sourceX, int sourceY, int destinationX, int destinationY, int width, int height )
	{
		if ( width <= 0 || height <= 0 ) return;
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var src = ref device.Get( source );
		ref var dst = ref device.Get( destination );
		CopyTextureRegion( BlitEncoder(), src.Image, 0, 0, new MTLOrigin { X = sourceX, Y = sourceY }, new MTLSize { Width = width, Height = height, Depth = 1 },
			dst.Image, 0, 0, new MTLOrigin { X = destinationX, Y = destinationY } );
	}

	/// <summary>
	/// Copy rectangles of mip 0, each of one array layer (a cube's face), to the same place in a texture of the same format,
	/// in one command, from <see cref="ImageLayout.CopySource"/> to <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	public void CopyTextureRegions( TextureHandle source, TextureHandle destination, ReadOnlySpan<(int Layer, int X, int Y, int Width, int Height)> rects )
	{
		if ( rects.IsEmpty ) return;
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var src = ref device.Get( source );
		ref var dst = ref device.Get( destination );
		var encoder = BlitEncoder();
		foreach ( var r in rects )
		{
			if ( r.Width <= 0 || r.Height <= 0 ) continue;
			CopyTextureRegion( encoder, src.Image, r.Layer, 0, new MTLOrigin { X = r.X, Y = r.Y }, new MTLSize { Width = r.Width, Height = r.Height, Depth = 1 },
				dst.Image, r.Layer, 0, new MTLOrigin { X = r.X, Y = r.Y } );
		}
	}

	/// <summary>
	/// Scale one texture region into another with filtering, converting formats, from <see cref="ImageLayout.CopySource"/>
	/// to <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	public void Blit( TextureHandle source, (int X, int Y, int Width, int Height) from, TextureHandle destination, (int X, int Y, int Width, int Height) to, Filter filter = Filter.Linear, int sourceMip = 0, int destinationMip = 0 ) =>
		Blit( source, from, destination, to, filter, sourceMip, destinationMip, 0, 0 );

	/// <summary>
	/// The blit above, between array layers (a cube's faces are six layers each). A volume's whole depth at each mip is
	/// blitted.
	/// </summary>
	public void Blit( TextureHandle source, (int X, int Y, int Width, int Height) from, TextureHandle destination, (int X, int Y, int Width, int Height) to, Filter filter, int sourceMip, int destinationMip, int sourceLayer, int destinationLayer )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var src = ref device.Get( source );
		ref var dst = ref device.Get( destination );
		var depth = dst.Info.Format.IsDepth();
		var srcWidth = Math.Max( src.Info.Width >> sourceMip, 1 );
		var srcHeight = Math.Max( src.Info.Height >> sourceMip, 1 );

		// The shader samples a single 2D level and slice of the source, through a view released once the list completes.
		var view = ObjC.Send( src.Image, Sel.newTextureViewWithPixelFormat_textureType_levels_slices_, src.Format, (nint)MTLTextureType.Type2D,
			new NSRange( sourceMip, 1 ), new NSRange( sourceLayer, 1 ) );
		device.DestroyViewLater( view );

		var samples = Math.Max( 1, dst.Info.Samples );
		var pipeline = depth
			? device.Builtin.BlitPipeline( 0, dst.Format, samples, true )
			: device.Builtin.BlitPipeline( dst.Format, 0, samples, false );

		var descriptor = ObjC.New( RenderSel.RenderPassDescriptor );
		if ( depth )
		{
			var attachment = ObjC.Send( descriptor, Sel.depthAttachment );
			CopyAttachment( attachment, dst.Image, destinationMip, destinationLayer, MTLLoadAction.Load, MTLStoreAction.Store );
		}
		else
		{
			var attachment = ObjC.Send( ObjC.Send( descriptor, Sel.colorAttachments ), Sel.objectAtIndexedSubscript_, 0 );
			CopyAttachment( attachment, dst.Image, destinationMip, destinationLayer, MTLLoadAction.Load, MTLStoreAction.Store );
		}

		var encoder = RenderEncoder( descriptor );
		ObjC.Release( ref descriptor );
		ObjC.SendFast( encoder, Sel.setRenderPipelineState_, pipeline );
		ObjC.SendFast( encoder, Sel.setViewport_, new MTLViewport
		{
			OriginX = to.X, OriginY = to.Y, Width = to.Width, Height = to.Height, ZNear = 0, ZFar = 1,
		} );

		// The vertex shader reads the source rectangle normalised to the source's mip size.
		var rect = stackalloc float[4];
		rect[0] = from.X / (float)srcWidth;
		rect[1] = from.Y / (float)srcHeight;
		rect[2] = from.Width / (float)srcWidth;
		rect[3] = from.Height / (float)srcHeight;
		BindBytes( 0, (nint)rect, 16 );

		ObjC.SendFast( argumentTable, Sel.setTexture_atIndex_, ObjC.Send( view, Sel.gpuResourceID ), 0 );
		ObjC.SendFast( argumentTable, Sel.setSamplerState_atIndex_, ObjC.Send( filter == Filter.Nearest ? device.Builtin.PointSampler : device.Builtin.LinearSampler, Sel.gpuResourceID ), 0 );
		if ( depth ) ObjC.SendFast( encoder, Sel.setDepthStencilState_, device.Builtin.BuiltinDepthState );

		ObjC.SendFast( encoder, Sel.drawPrimitives_vertexStart_vertexCount_, (nint)MTLPrimitiveType.Triangle, 0, 3 );
		EndEncoder();
	}

	/// <summary>
	/// Resolve a multisampled texture or source rectangle into a single-sampled texture at its origin, from
	/// <see cref="ImageLayout.CopySource"/> to <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	public void ResolveTexture( TextureHandle source, TextureHandle destination, (int X, int Y, int Width, int Height)? sourceRegion = null )
		=> Resolve( source, destination, sourceRegion, atSource: false );

	/// <summary>
	/// Resolve a rectangle of a multisampled colour texture into the same rectangle of a single-sampled one, from
	/// <see cref="ImageLayout.CopySource"/> to <see cref="ImageLayout.CopyDestination"/>: the rest of the destination is left as it is.
	/// </summary>
	public void ResolveTextureRegion( TextureHandle source, TextureHandle destination, (int X, int Y, int Width, int Height) region )
		=> Resolve( source, destination, region, atSource: true );

	void Resolve( TextureHandle source, TextureHandle destination, (int X, int Y, int Width, int Height)? sourceRegion, bool atSource )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var src = ref device.Get( source );
		ref var dst = ref device.Get( destination );
		var (x, y, width, height) = sourceRegion ?? (0, 0, src.Info.Width, src.Info.Height);
		var whole = x == 0 && y == 0 && width == src.Info.Width && height == src.Info.Height
			&& (!atSource || (dst.Info.Width == src.Info.Width && dst.Info.Height == src.Info.Height));

		// A resolve writes the whole attachment, so a part of one resolves into a scratch texture the size of the source
		// and copies the rectangle across.
		var scratch = whole ? default : device.CreateTexture( new TextureInfo
		{
			Width = src.Info.Width,
			Height = src.Info.Height,
			Depth = 1,
			Layers = 1,
			Mips = 1,
			Samples = 1,
			Dimension = TextureDimension.Texture2D,
			Format = src.Info.Format,
			Usage = TextureUsage.ColorTarget,
			Name = "Resolve scratch",
		} );

		var target = whole ? dst.Image : device.Get( scratch ).Image;
		var descriptor = ObjC.New( RenderSel.RenderPassDescriptor );
		var color = ObjC.Send( ObjC.Send( descriptor, Sel.colorAttachments ), Sel.objectAtIndexedSubscript_, 0 );
		CopyAttachment( color, src.Image, 0, 0, MTLLoadAction.Load, MTLStoreAction.MultisampleResolve );
		ObjC.SendFast( color, Sel.setResolveTexture_, target );
		ObjC.SendFast( color, Sel.setResolveLevel_, 0 );
		ObjC.SendFast( color, Sel.setResolveSlice_, 0 );
		RenderEncoder( descriptor );
		ObjC.Release( ref descriptor );
		EndEncoder();

		if ( whole ) return;
		CopyTextureRegion( source: scratch, destination: destination, sourceX: x, sourceY: y, destinationX: atSource ? x : 0, destinationY: atSource ? y : 0, width: width, height: height );
		device.Destroy( scratch );
	}

	/// <summary>
	/// Clear a whole colour texture, or depth and stencil, in <see cref="ImageLayout.CopyDestination"/>.
	/// </summary>
	public void ClearTexture( TextureHandle texture, Vector4 color = default, float depth = 0, byte stencil = 0 )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var record = ref device.Get( texture );
		var info = record.Info;
		var format = info.Format;
		var volume = info.Dimension == TextureDimension.Texture3D;

		for ( int mip = 0; mip < info.Mips; mip++ )
		{
			var planes = volume ? VolumeDepth( in info, mip ) : 1;
			var slices = volume ? 1 : info.Layers;
			for ( int layer = 0; layer < slices; layer++ )
			{
				for ( int plane = 0; plane < planes; plane++ )
				{
					var descriptor = ObjC.New( RenderSel.RenderPassDescriptor );
					if ( format.IsDepth() )
					{
						var attachment = ObjC.Send( descriptor, Sel.depthAttachment );
						CopyAttachment( attachment, record.Image, mip, layer, MTLLoadAction.Clear, MTLStoreAction.Store, plane );
						ObjC.Send( attachment, Sel.setClearDepth_, (double)depth );
						if ( format.HasStencil() )
						{
							var stencilAttachment = ObjC.Send( descriptor, Sel.stencilAttachment );
							CopyAttachment( stencilAttachment, record.Image, mip, layer, MTLLoadAction.Clear, MTLStoreAction.Store, plane );
							ObjC.Send( stencilAttachment, Sel.setClearStencil_, stencil );
						}
					}
					else
					{
						var attachment = ObjC.Send( ObjC.Send( descriptor, Sel.colorAttachments ), Sel.objectAtIndexedSubscript_, 0 );
						CopyAttachment( attachment, record.Image, mip, layer, MTLLoadAction.Clear, MTLStoreAction.Store, plane );
						ObjC.Send( attachment, Sel.setClearColor_, new MTLClearColor { Red = color.X, Green = color.Y, Blue = color.Z, Alpha = color.W } );
					}

					RenderEncoder( descriptor );
					ObjC.Release( ref descriptor );
					EndEncoder();
				}
			}
		}
	}

	/// <summary>Fill part of a buffer with a repeated 32-bit value.</summary>
	public void FillBuffer( BufferHandle buffer, uint value, long offset = 0, long size = 0 )
	{
		OutsideRendering();
		using var pool = new AutoreleasePool();
		ref var record = ref device.Get( buffer );
		var length = size > 0 ? size : record.Size - offset;
		if ( length <= 0 ) return;

		var encoder = BlitEncoder();
		var bytes = (byte)value;
		if ( (value & 0xFF) == bytes && ((value >> 8) & 0xFF) == bytes && ((value >> 16) & 0xFF) == bytes && (value >> 24) == bytes )
		{
			ObjC.SendFast( encoder, Sel.fillBuffer_range_value_, record.Buffer, new NSRange( (nint)offset, (nint)length ), bytes );
			return;
		}

		// Other patterns copy from an upload page holding the pattern, one page's worth at a time.
		var patternSize = (int)((Math.Min( length, 64 << 10 ) + 3) & ~3);
		var pattern = AllocateUpload( patternSize, 16 );
		MemoryMarshal.Cast<byte, uint>( pattern.Data ).Fill( value );
		var source = device.Get( pattern.Buffer ).Buffer;
		for ( long done = 0; done < length; done += patternSize )
		{
			var n = Math.Min( patternSize, length - done );
			CopyBufferRange( encoder, source, pattern.Offset, buffer, offset + done, n );
		}
	}

	/// <summary>Copy bytes between buffers on the copy encoder.</summary>
	void CopyBufferRange( nint encoder, BufferHandle source, long sourceOffset, BufferHandle destination, long destinationOffset, long size )
	{
		CopyBufferRange( encoder, device.Get( source ).Buffer, sourceOffset, destination, destinationOffset, size );
	}

	/// <summary>Copy bytes from a Metal buffer into a buffer on the copy encoder.</summary>
	void CopyBufferRange( nint encoder, nint source, long sourceOffset, BufferHandle destination, long destinationOffset, long size )
	{
		ObjC.Send( encoder, Sel.copyFromBuffer_sourceOffset_toBuffer_destinationOffset_size_, source, (nint)sourceOffset, device.Get( destination ).Buffer, (nint)destinationOffset, (nint)size );
	}

	/// <summary>Copy tightly packed rows from a buffer into a texture region on the copy encoder.</summary>
	void CopyBufferToTextureRegion( nint encoder, BufferHandle source, long offset, TextureHandle texture, int mip, int layer, int width, int height, int x, int y, int z, int slices )
	{
		ref var record = ref device.Get( texture );
		var depth = slices < 0 ? VolumeDepth( in record.Info, mip ) : slices;
		var rowPitch = DepthAwareRowPitch( record.Info.Format, width );
		var options = record.Info.Format.HasStencil() ? MTLBlitOption.DepthFromDepthStencil : MTLBlitOption.None;
		ObjC.SendCopyBufferToTextureOptions( encoder, Sel.copyFromBuffer_sourceOffset_sourceBytesPerRow_sourceBytesPerImage_sourceSize_toTexture_destinationSlice_destinationLevel_destinationOrigin_options_,
			device.Get( source ).Buffer, (nint)offset, rowPitch, rowPitch * height, new MTLSize { Width = width, Height = height, Depth = depth },
			record.Image, layer, mip, new MTLOrigin { X = x, Y = y, Z = z }, (nint)options );
	}

	/// <summary>Copy a region of one texture to another on the copy encoder.</summary>
	static void CopyTextureRegion( nint encoder, nint source, int sourceSlice, int sourceLevel, MTLOrigin sourceOrigin, MTLSize size, nint destination, int destinationSlice, int destinationLevel, MTLOrigin destinationOrigin )
	{
		ObjC.SendCopyTexture( encoder, Sel.copyFromTexture_sourceSlice_sourceLevel_sourceOrigin_sourceSize_toTexture_destinationSlice_destinationLevel_destinationOrigin_,
			source, sourceSlice, sourceLevel, sourceOrigin, size, destination, destinationSlice, destinationLevel, destinationOrigin );
	}

	/// <summary>Set one render pass attachment to a level and slice of a texture, with its load and store actions.</summary>
	static void CopyAttachment( nint attachment, nint texture, int level, int slice, nint load, nint store, int depthPlane = 0 )
	{
		ObjC.SendFast( attachment, Sel.setTexture_, texture );
		ObjC.SendFast( attachment, Sel.setLevel_, level );
		ObjC.SendFast( attachment, Sel.setSlice_, slice );
		ObjC.SendFast( attachment, Sel.setDepthPlane_, depthPlane );
		ObjC.SendFast( attachment, Sel.setLoadAction_, load );
		ObjC.SendFast( attachment, Sel.setStoreAction_, store );
	}
}
