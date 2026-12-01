using Borealis.Gpu.Memory;
using Borealis.Gpu.Metal;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;

namespace Borealis.Gpu.Memory
{
	/// <summary>
	/// What a buffer or texture takes from the device: its size, and where a host-visible buffer is mapped.
	/// </summary>
	internal readonly record struct Allocation( ulong Size, nint Mapped );
}

namespace Borealis.Gpu
{
	internal struct BufferRecord
	{
		/// <summary>The <c>MTLBuffer</c>.</summary>
		public nint Buffer;
		public Allocation Memory;
		public long Size;

		/// <summary>Bytes of one element, as it was made with (<see cref="BufferInfo.Stride"/>); 0 where it didn't say.</summary>
		public int Stride;

		/// <summary>Where the buffer is on the GPU: draws and dispatches name it by this address.</summary>
		public ulong GpuAddress;
		public BufferUsage Usage;
		public MemoryLocation Location;
		public string Name;

		/// <summary>Its slot in the bindless raw buffer table plus one, 0 when it has none.</summary>
		public int BindlessSlot;

		/// <summary>A device-owned buffer (empty bindless slots point at it).</summary>
		public bool Pinned;
	}

	internal struct TextureRecord
	{
		/// <summary>The <c>MTLTexture</c>.</summary>
		public nint Image;
		public Allocation Memory;
		public TextureInfo Info;

		/// <summary>The <c>MTLPixelFormat</c> the texture was made as.</summary>
		public nint Format;
		public int ArrayLayers;

		/// <summary>The sampled view of every mip and layer, linear: the texture itself unless it has an sRGB pair.</summary>
		public nint View;

		/// <summary>The same as sRGB: <see cref="View"/> when the format has no pair.</summary>
		public nint SrgbView;

		/// <summary>The view a shader writes mip 0 through: the texture itself when it has one mip.</summary>
		public nint StorageView;
		public int BindlessIndex;
		public int StorageIndex;

		/// <summary>A swap chain image: the swap chain owns it.</summary>
		public bool External;

		/// <summary>Nothing here: attachments are the texture itself, at a level and slice. Kept so textures swap alike.</summary>
		public object Attachments;
		public SubresourceLayouts Layouts;

		/// <summary>A device-owned texture (empty bindless slots point at it).</summary>
		public bool Pinned;
	}

	internal struct ViewRecord
	{
		/// <summary>The <c>MTLTexture</c> view.</summary>
		public nint View;
		public TextureHandle Texture;
		public int BindlessIndex;
		public int StorageIndex;
		public TextureViewInfo Info;
	}

	internal struct SamplerRecord
	{
		/// <summary>The <c>MTLSamplerState</c>.</summary>
		public nint Sampler;
		public int Index;
		public SamplerInfo Info;
		public float Anisotropy;
		public float MipBias;
	}

	internal struct ShaderRecord
	{
		/// <summary>The SPIR-V, translated when a pipeline is made (the entry point and stage are the pipeline's).</summary>
		public byte[] Spirv;
		public UInt128 Hash;
		public bool Discards;
	}

	internal struct LayoutRecord
	{
		public BindingSlot[] Slots;

		/// <summary>Each slot's first argument buffer id (<see cref="MetalAbi.AssignIds"/>).</summary>
		public int[] FirstIds;

		/// <summary>Ids the set takes: its argument buffer is that many 8-byte words (one more than its slots: where SPIRV-Cross's buffer sizes pointer goes).</summary>
		public int IdCount;

		/// <summary>8-byte words a set's allocation takes: its argument buffer, then the buffer sizes SPIRV-Cross reads, one <c>uint</c> a id.</summary>
		public readonly int Words => IdCount + (IdCount + 1) / 2;
	}

	public sealed unsafe partial class Device
	{
		internal readonly HandlePool<BufferRecord> Buffers = new( "buffer" );
		internal readonly HandlePool<TextureRecord> Textures = new( "texture" );
		internal readonly HandlePool<ViewRecord> Views = new( "texture view" );
		internal readonly HandlePool<SamplerRecord> Samplers = new( "sampler" );
		internal readonly HandlePool<ShaderRecord> Shaders = new( "shader" );
		internal readonly HandlePool<LayoutRecord> Layouts = new( "binding layout" );
		internal readonly HandlePool<PipelineRecord> Pipelines = new( "pipeline" );

		internal BindlessTable Bindless { get; private set; }

		/// <summary>The view set's layout (<see cref="ShaderAbi.ViewSet"/>), set 5 of every pipeline.</summary>
		public BindingLayoutHandle ViewSetLayout { get; private set; }

		/// <summary>
		/// The view set command lists bind when none was given (<see cref="CommandList.SetViewSet"/>): zeroed buffers, which
		/// shaders read as no lights, no sun and no volumes.
		/// </summary>
		public BindingSetHandle DefaultViewSet { get; private set; }

		internal ref BufferRecord Get( BufferHandle handle ) => ref Buffers.Get( handle.Index, handle.Generation );
		internal ref TextureRecord Get( TextureHandle handle ) => ref Textures.Get( handle.Index, handle.Generation );
		internal ref ViewRecord Get( TextureViewHandle handle ) => ref Views.Get( handle.Index, handle.Generation );
		internal ref SamplerRecord Get( SamplerHandle handle ) => ref Samplers.Get( handle.Index, handle.Generation );
		internal ref PipelineRecord Get( PipelineHandle handle ) => ref Pipelines.Get( handle.Index, handle.Generation );
		internal ref LayoutRecord Get( BindingLayoutHandle handle ) => ref Layouts.Get( handle.Index, handle.Generation );

		static UInt128 SpirvHash( ReadOnlySpan<byte> spirv )
		{
			Span<byte> digest = stackalloc byte[32];
			System.Security.Cryptography.SHA256.HashData( spirv, digest );
			var hash = new UInt128( System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( digest ), System.Buffers.Binary.BinaryPrimitives.ReadUInt64LittleEndian( digest[8..] ) );
			return hash == 0 ? 1 : hash;
		}

		//
		// Residency: every buffer and texture is in one residency set on the queue
		//

		// What this device's buffers and textures hold: Metal's own figure covers every device the process made
		long allocatedBytes;

		bool residencyDirty;
		readonly object residencyLock = new();

		void MakeResident( nint resource )
		{
			lock ( residencyLock )
			{
				ObjC.Send( residencySet, Sel.addAllocation_, resource );
				residencyDirty = true;
			}
		}

		void MakeNonResident( nint resource )
		{
			lock ( residencyLock )
			{
				ObjC.Send( residencySet, Sel.removeAllocation_, resource );
				residencyDirty = true;
			}
		}

		/// <summary>Commit residency changes before a command buffer is committed: the queue's residency set only sees them then.</summary>
		internal void CommitResidency()
		{
			if ( !Volatile.Read( ref residencyDirty ) ) return;
			lock ( residencyLock )
			{
				if ( !residencyDirty ) return;
				ObjC.Send( residencySet, Sel.commit );
				residencyDirty = false;
			}
		}

		//
		// Buffers
		//

		/// <summary>
		/// Create a buffer. <see cref="MemoryLocation.Upload"/> and <see cref="MemoryLocation.Readback"/> buffers stay mapped
		/// (<see cref="Map"/>).
		/// </summary>
		public BufferHandle CreateBuffer( in BufferInfo info )
		{
			ArgumentOutOfRangeException.ThrowIfLessThan( info.Size, 1 );
			using var pool = new AutoreleasePool();

			var options = MTLResourceOptions.HazardTrackingUntracked | (info.Memory == MemoryLocation.Device ? MTLResourceOptions.StoragePrivate : MTLResourceOptions.StorageShared);
			var buffer = ObjC.Send( Mtl, Sel.newBufferWithLength_options_, (nint)info.Size, options );
			if ( buffer == 0 ) throw new GpuException( $"Metal couldn't make buffer {info.Name} of {info.Size} bytes" );

			SetLabel( buffer, info.Name );
			MakeResident( buffer );
			Interlocked.Add( ref allocatedBytes, info.Size );
			var mapped = info.Memory == MemoryLocation.Device ? 0 : ObjC.Send( buffer, Sel.contents );
			var (index, generation) = Buffers.Add( new BufferRecord { Buffer = buffer, Memory = new Allocation( (ulong)info.Size, mapped ), Size = info.Size, Stride = info.Stride, GpuAddress = (ulong)ObjC.Send( buffer, Sel.gpuAddress ), Usage = info.Usage, Location = info.Memory, Name = info.Name } );
			return new BufferHandle( index, generation );
		}

		/// <summary>
		/// A host-visible buffer's memory. Writes are seen by work submitted afterwards; reads see what finished work wrote.
		/// </summary>
		public Span<byte> Map( BufferHandle buffer )
		{
			ref var record = ref Get( buffer );
			if ( record.Memory.Mapped == 0 ) throw new InvalidOperationException( $"Buffer {record.Name} is in {record.Location} memory, which isn't mappable" );
			return new Span<byte>( (void*)record.Memory.Mapped, (int)record.Size );
		}

		/// <summary>A buffer's size in bytes.</summary>
		public long SizeOf( BufferHandle buffer ) => Get( buffer ).Size;

		/// <summary>Bytes of one of a buffer's elements, as it was made with (<see cref="BufferInfo.Stride"/>); 0 where it didn't say.</summary>
		public int StrideOf( BufferHandle buffer ) => Get( buffer ).Stride;

		/// <summary>A buffer's name, as it was made with.</summary>
		public string NameOf( BufferHandle buffer ) => Get( buffer ).Name;

		/// <summary>Whether a handle names a buffer that hasn't been destroyed.</summary>
		public bool IsAlive( BufferHandle buffer ) => Buffers.IsAlive( buffer.Index, buffer.Generation );

		//
		// Textures
		//

		static nint ViewDescriptorUsage( in TextureInfo info )
		{
			var usage = (nint)0;
			if ( (info.Usage & (TextureUsage.Sampled | TextureUsage.CopySource | TextureUsage.Storage)) != 0 ) usage |= MTLTextureUsage.ShaderRead;
			if ( (info.Usage & TextureUsage.Storage) != 0 ) usage |= MTLTextureUsage.ShaderWrite;
			if ( (info.Usage & (TextureUsage.ColorTarget | TextureUsage.DepthTarget)) != 0 ) usage |= MTLTextureUsage.RenderTarget;

			// A texture that's written (blitted to, cleared, written by shaders) can be drawn to: ClearTexture and Blit are render
			// passes, as Metal's copy commands can neither clear a texture of any format nor scale or convert
			else if ( (info.Usage & (TextureUsage.CopyDestination | TextureUsage.Storage)) != 0 && !info.Format.IsCompressed() ) usage |= MTLTextureUsage.RenderTarget;
			if ( info.Format.HasSrgb() || info.Format.HasStencil() ) usage |= MTLTextureUsage.PixelFormatView;
			return usage;
		}

		/// <summary>
		/// Create a texture. Its contents are undefined, and it's in <see cref="ImageLayout.Undefined"/>.
		/// </summary>
		public TextureHandle CreateTexture( in TextureInfo info )
		{
			ArgumentOutOfRangeException.ThrowIfLessThan( info.Width, 1 );
			ArgumentOutOfRangeException.ThrowIfLessThan( info.Height, 1 );

			var desc = info;
			desc.Depth = Math.Max( desc.Depth, 1 );
			desc.Layers = Math.Max( desc.Layers, 1 );
			desc.Mips = Math.Max( desc.Mips, 1 );
			desc.Samples = Math.Max( desc.Samples, 1 );

			var format = MtlFormats.Pixel( desc.Format );
			if ( format == MTLPixelFormat.Invalid ) throw new ArgumentException( $"Format {desc.Format} has no Metal form" );

			var cube = desc.Dimension is TextureDimension.TextureCube or TextureDimension.TextureCubeArray;
			var arrayLayers = desc.Dimension switch
			{
				TextureDimension.Texture3D => 1,
				TextureDimension.TextureCube or TextureDimension.TextureCubeArray => 6 * desc.Layers,
				_ => desc.Layers,
			};

			using var pool = new AutoreleasePool();
			var descriptor = ObjC.Send( ObjC.Class( "MTLTextureDescriptor" ), Sel.new_ );
			ObjC.Send( descriptor, Sel.setTextureType_, MtlFormats.TextureType( desc.Dimension, desc.Samples ) );
			ObjC.Send( descriptor, Sel.setPixelFormat_, format );
			ObjC.Send( descriptor, Sel.setWidth_, desc.Width );
			ObjC.Send( descriptor, Sel.setHeight_, desc.Height );
			ObjC.Send( descriptor, Sel.setDepth_, desc.Dimension == TextureDimension.Texture3D ? desc.Depth : 1 );
			ObjC.Send( descriptor, Sel.setMipmapLevelCount_, desc.Mips );
			ObjC.Send( descriptor, Sel.setSampleCount_, desc.Samples );
			ObjC.Send( descriptor, Sel.setArrayLength_, desc.Dimension == TextureDimension.Texture2DArray || desc.Dimension == TextureDimension.TextureCubeArray ? desc.Layers : 1 );
			ObjC.Send( descriptor, Sel.setUsage_, ViewDescriptorUsage( desc ) );
			ObjC.Send( descriptor, Sel.setStorageMode_, MTLStorageMode.Private );
			ObjC.Send( descriptor, Sel.setHazardTrackingMode_, MTLHazardTrackingMode.Untracked );

			var image = ObjC.Send( Mtl, Sel.newTextureWithDescriptor_, descriptor );
			ObjC.Release( descriptor );
			if ( image == 0 ) throw new GpuException( $"Metal couldn't make texture {desc.Name} ({desc.Format} {desc.Width}x{desc.Height}, {desc.Mips} mips, {desc.Layers} layers, {desc.Samples} samples)" );

			SetLabel( image, desc.Name );
			MakeResident( image );
			Interlocked.Add( ref allocatedBytes, (long)ObjC.Send( image, Sel.allocatedSize ) );

			var record = new TextureRecord
			{
				Image = image,
				Memory = new Allocation( (ulong)ObjC.Send( image, Sel.allocatedSize ), 0 ),
				Info = desc,
				Format = format,
				ArrayLayers = arrayLayers,
				BindlessIndex = -1,
				StorageIndex = -1,
			};

			try
			{
				var srgbPair = desc.Format.HasSrgb();
				var sampled = (desc.Usage & (TextureUsage.Sampled | TextureUsage.Storage)) != 0;
				if ( sampled )
				{
					// The texture itself is its linear view unless it was made as the sRGB half of a pair
					var linear = desc.Format.Linear();
					record.View = linear == desc.Format ? image : MakeFormatView( image, MtlFormats.Pixel( linear ), desc, arrayLayers );
					record.SrgbView = !srgbPair ? record.View : desc.Format.Srgb() == desc.Format ? image : MakeFormatView( image, MtlFormats.Pixel( desc.Format.Srgb() ), desc, arrayLayers );
				}

				if ( (desc.Usage & TextureUsage.Storage) != 0 )
				{
					record.StorageView = desc.Mips == 1 || cube ? record.View : MakeLevelView( image, format, desc, arrayLayers );
					if ( record.StorageView == 0 ) record.StorageView = image;
					record.StorageIndex = Bindless.AddStorage( record.StorageView );
				}

				if ( (desc.Usage & TextureUsage.Sampled) != 0 ) record.BindlessIndex = Bindless.AddTexture( record.View, record.SrgbView );
			}
			catch
			{
				FreeTexture( record );
				throw;
			}

			var (index, generation) = Textures.Add( record );
			return new TextureHandle( index, generation );
		}

		// A view of every mip and layer in another pixel format of the same family (retained)
		nint MakeFormatView( nint image, nint format, in TextureInfo info, int arrayLayers )
		{
			var type = MtlFormats.TextureType( info.Dimension, info.Samples );
			var view = ObjC.Send( image, Sel.newTextureViewWithPixelFormat_textureType_levels_slices_, format, type, new NSRange( 0, info.Mips ), new NSRange( 0, info.Dimension == TextureDimension.Texture3D ? 1 : arrayLayers ) );
			if ( view == 0 ) throw new GpuException( $"Metal couldn't make a {info.Format} view of {info.Name}" );
			return view;
		}

		// A view of mip 0 only, for the storage table
		nint MakeLevelView( nint image, nint format, in TextureInfo info, int arrayLayers )
		{
			var type = MtlFormats.TextureType( info.Dimension, info.Samples );
			return ObjC.Send( image, Sel.newTextureViewWithPixelFormat_textureType_levels_slices_, format, type, new NSRange( 0, 1 ), new NSRange( 0, info.Dimension == TextureDimension.Texture3D ? 1 : arrayLayers ) );
		}

		/// <summary>
		/// A swap chain image as a texture: the swap chain owns the image, the device only names it.
		/// </summary>
		internal TextureHandle AddExternalTexture( nint image, in TextureInfo info, nint format )
		{
			var (index, generation) = Textures.Add( new TextureRecord
			{
				Image = image,
				Info = info,
				Format = format,
				ArrayLayers = 1,
				BindlessIndex = -1,
				StorageIndex = -1,
				External = true,
			} );

			return new TextureHandle( index, generation );
		}

		/// <summary>Forget a swap chain image now: the swap chain waits for the GPU before it lets its images go.</summary>
		internal void RemoveExternalTexture( TextureHandle texture ) => Textures.Remove( texture.Index, texture.Generation );

		/// <summary>
		/// Whether textures in <paramref name="format"/> can be used as <paramref name="usage"/>.
		/// </summary>
		public bool Supports( Format format, TextureUsage usage ) => MtlFormats.Supports( format, usage, Capabilities.TextureCompressionBC );

		/// <summary>Another view of a texture: a mip or layer range, another dimension or format.</summary>
		nint MakeViewOf( in TextureRecord record, in TextureViewInfo info, out bool storage )
		{
			var baseFormat = record.Info.Format;
			var format = info.Format == Format.Unknown ? baseFormat.Linear() : info.Format;
			var pixel = baseFormat.IsDepth() ? record.Format : MtlFormats.Pixel( format );
			var mips = info.MipCount > 0 ? info.MipCount : record.Info.Mips - info.BaseMip;
			var layers = info.LayerCount > 0 ? info.LayerCount : record.ArrayLayers - info.BaseLayer;
			if ( record.Info.Dimension == TextureDimension.Texture3D ) layers = 1;

			// An sRGB view of a storage texture mustn't claim storage use
			var srgbView = baseFormat.HasSrgb() && info.Format != Format.Unknown && info.Format == info.Format.Srgb() && info.Format != info.Format.Linear();
			storage = (record.Info.Usage & TextureUsage.Storage) != 0 && mips == 1 && !srgbView && info.Dimension != TextureDimension.TextureCube;

			var view = ObjC.Send( record.Image, Sel.newTextureViewWithPixelFormat_textureType_levels_slices_, pixel, MtlFormats.TextureType( info.Dimension, record.Info.Samples ), new NSRange( info.BaseMip, mips ), new NSRange( info.BaseLayer, layers ) );
			if ( view == 0 ) throw new GpuException( $"Metal couldn't make a view of {record.Info.Name}" );
			return view;
		}

		/// <summary>
		/// Another view of a texture: a mip or layer range, another dimension or format. Add it to the bindless table with
		/// <paramref name="bindless"/>.
		/// </summary>
		public TextureViewHandle CreateView( TextureHandle texture, in TextureViewInfo info, bool bindless = false )
		{
			var gated = EnterGate();
			try
			{
				using var pool = new AutoreleasePool();
				ref var record = ref Get( texture );
				var view = MakeViewOf( record, info, out var storage );
				var viewRecord = new ViewRecord
				{
					View = view,
					Texture = texture,
					BindlessIndex = bindless && (record.Info.Usage & TextureUsage.Sampled) != 0 ? Bindless.AddTexture( view, view ) : -1,
					StorageIndex = bindless && storage ? Bindless.AddStorage( view ) : -1,
					Info = info,
				};

				var (index, generation) = Views.Add( viewRecord );
				return new TextureViewHandle( index, generation );
			}
			finally
			{
				if ( gated ) ExitGate();
			}
		}

		/// <summary>What a texture was created with.</summary>
		public TextureInfo InfoOf( TextureHandle texture ) => Get( texture ).Info;

		/// <summary>Whether a handle names a texture that hasn't been destroyed.</summary>
		public bool IsAlive( TextureHandle texture ) => Textures.IsAlive( texture.Index, texture.Generation );

		/// <summary>
		/// A sampled texture's index in the bindless table (<c>Bindless::GetTexture2D</c> and friends); its sRGB view is at
		/// the next index (<c>GetTexture2DSrgb</c>). -1 if it isn't sampled.
		/// </summary>
		public int BindlessIndex( TextureHandle texture ) => Get( texture ).BindlessIndex;

		/// <summary>A view's index in the bindless table, or -1 if it wasn't added.</summary>
		public int BindlessIndex( TextureViewHandle view ) => Get( view ).BindlessIndex;

		/// <summary>A storage texture's mip 0 in the bindless storage table (<c>Bindless::GetRWTexture2D</c>), or -1.</summary>
		public int StorageIndex( TextureHandle texture ) => Get( texture ).StorageIndex;

		/// <summary>A view's index in the bindless storage table, or -1.</summary>
		public int StorageIndex( TextureViewHandle view ) => Get( view ).StorageIndex;

		//
		// Samplers
		//

		/// <summary>
		/// Create a sampler and add it to the bindless sampler table (<see cref="SamplerIndex"/>). Its anisotropy is at most the
		/// device's and <see cref="AnisotropyLimit"/>; an anisotropic one also takes <see cref="GlobalMipBias"/>.
		/// </summary>
		public SamplerHandle CreateSampler( in SamplerInfo info )
		{
			var gated = EnterGate();
			try
			{
				using var pool = new AutoreleasePool();
				var sampler = MakeSampler( info, out var anisotropy, out var mipBias );
				var (index, generation) = Samplers.Add( new SamplerRecord { Sampler = sampler, Index = Bindless.AddSampler( sampler ), Info = info, Anisotropy = anisotropy, MipBias = mipBias } );
				var handle = new SamplerHandle( index, generation );
				if ( info.MaxAnisotropy > 1 )
				{
					lock ( anisotropicSamplers ) anisotropicSamplers.Add( handle );
				}

				return handle;
			}
			finally
			{
				if ( gated ) ExitGate();
			}
		}

		/// <summary>The anisotropy a sampler filters with, after the device's limit and <see cref="AnisotropyLimit"/>.</summary>
		internal float SamplerAnisotropy( SamplerHandle sampler ) => Get( sampler ).Anisotropy;

		/// <summary>The mip bias a sampler samples with: its own, and <see cref="GlobalMipBias"/> where that applies.</summary>
		internal float SamplerMipBias( SamplerHandle sampler ) => Get( sampler ).MipBias;

		// Samplers made anisotropic, remade when the limit or the global mip bias changes
		readonly HashSet<SamplerHandle> anisotropicSamplers = new();
		float requestedAnisotropyLimit = float.MaxValue;
		float requestedGlobalMipBias;

		/// <summary>
		/// The most anisotropy any sampler filters with: the player's setting (native's <c>r_max_anisotropy</c>), unlimited
		/// (the device's own maximum) until it's set. Change it with <see cref="SetAnisotropyLimit"/>.
		/// </summary>
		public float AnisotropyLimit { get; private set; } = float.MaxValue;

		/// <summary>
		/// Limit every sampler's anisotropy, as native clamps each anisotropic sampler to <c>r_max_anisotropy</c>. Samplers made
		/// anisotropic are remade in place: their handles and bindless slots stay, and the persistent sets that bind them are
		/// rewritten. Waits for the GPU to go idle; if the device gate is busy, retries at the next <see cref="BeginFrame"/>.
		/// </summary>
		public void SetAnisotropyLimit( float limit )
		{
			limit = Math.Max( limit, 1 );
			if ( limit.Equals( Volatile.Read( ref requestedAnisotropyLimit ) ) ) return;
			Volatile.Write( ref requestedAnisotropyLimit, limit );
			ApplySamplerSettings();
		}

		/// <summary>
		/// A mip bias added to each anisotropic sampler's own, as native's render device adds its global texture mip bias: not
		/// to comparison samplers, nor those made with <see cref="SamplerInfo.FixedMipBias"/>. 0 until it's set. The temporal
		/// upscalers set it while they run (<c>log2( scale ) - 1</c>), so textures keep the display size's detail. Change it with
		/// <see cref="SetGlobalMipBias"/>.
		/// </summary>
		public float GlobalMipBias { get; private set; }

		/// <summary>
		/// Set <see cref="GlobalMipBias"/>. The samplers it applies to are remade in place, as <see cref="SetAnisotropyLimit"/>
		/// remakes them. Waits for the GPU to go idle; if the device gate is busy, retries at the next <see cref="BeginFrame"/>.
		/// </summary>
		public void SetGlobalMipBias( float bias )
		{
			if ( !float.IsFinite( bias ) ) bias = 0;
			if ( bias == Volatile.Read( ref requestedGlobalMipBias ) ) return;
			Volatile.Write( ref requestedGlobalMipBias, bias );
			ApplySamplerSettings();
		}

		void ApplySamplerSettings()
		{
			if ( IsLost || (Volatile.Read( ref requestedAnisotropyLimit ).Equals( AnisotropyLimit ) &&
				Volatile.Read( ref requestedGlobalMipBias ) == GlobalMipBias) || !TryBeginMove() ) return;

			try
			{
				var limit = Volatile.Read( ref requestedAnisotropyLimit );
				var bias = Volatile.Read( ref requestedGlobalMipBias );
				var limitChanged = !limit.Equals( AnisotropyLimit );
				if ( !limitChanged && bias == GlobalMipBias ) return;

				AnisotropyLimit = limit;
				GlobalMipBias = bias;
				RemakeAnisotropicSamplers( biasedOnly: !limitChanged );
			}
			finally
			{
				EndMove();
			}
		}

		// Anisotropic samplers only, as native's: those are the material textures'
		static bool TakesGlobalMipBias( in SamplerInfo info ) => info.MaxAnisotropy > 1 && info.Compare == CompareFunction.Never && !info.FixedMipBias;

		void RemakeAnisotropicSamplers( bool biasedOnly )
		{
			if ( anisotropicSamplers.Count == 0 ) return;
			using var pool = new AutoreleasePool();

			var old = new List<nint>( anisotropicSamplers.Count );
			var remade = new HashSet<SamplerHandle>( anisotropicSamplers.Count );
			foreach ( var handle in anisotropicSamplers )
			{
				ref var record = ref Get( handle );
				if ( biasedOnly && !TakesGlobalMipBias( record.Info ) ) continue;
				if ( remade.Count == 0 ) WaitIdle();
				remade.Add( handle );
				old.Add( record.Sampler );
				record.Sampler = MakeSampler( record.Info, out record.Anisotropy, out record.MipBias );
				Bindless.SetSampler( record.Index, record.Sampler );
			}

			if ( remade.Count == 0 ) return;
			SamplerBindingsRewritten += RewriteSets( new SamplersIn( remade ) );
			foreach ( var sampler in old ) ObjC.Release( sampler );
		}

		readonly struct SamplersIn( HashSet<SamplerHandle> samplers ) : IBindingFilter
		{
			public bool Names( in Binding binding ) => binding.Type == BindingType.Sampler && samplers.Contains( binding.Sampler );
		}

		/// <summary>Sampler bindings of persistent sets <see cref="SetAnisotropyLimit"/> and <see cref="SetGlobalMipBias"/> have rewritten, for the tests.</summary>
		internal int SamplerBindingsRewritten { get; private set; }

		// Whether a sampler descriptor takes a LOD bias (macOS 26 and later)
		bool? samplerBias;

		nint MakeSampler( in SamplerInfo info, out float anisotropy, out float mipBias )
		{
			anisotropy = Math.Max( Math.Min( Math.Min( info.MaxAnisotropy, Capabilities.MaxAnisotropy ), AnisotropyLimit ), 1 );
			mipBias = info.MipBias + (TakesGlobalMipBias( info ) ? GlobalMipBias : 0);
			mipBias = Math.Clamp( mipBias, -16, 16 );

			var descriptor = ObjC.Send( ObjC.Class( "MTLSamplerDescriptor" ), Sel.new_ );
			ObjC.Send( descriptor, Sel.setMinFilter_, info.MinFilter == Filter.Linear ? MTLSampler.FilterLinear : MTLSampler.FilterNearest );
			ObjC.Send( descriptor, Sel.setMagFilter_, info.MagFilter == Filter.Linear ? MTLSampler.FilterLinear : MTLSampler.FilterNearest );
			ObjC.Send( descriptor, Sel.setMipFilter_, info.MipFilter == Filter.Linear ? MTLSampler.MipLinear : MTLSampler.MipNearest );
			ObjC.Send( descriptor, Sel.setSAddressMode_, MtlFormats.Address( info.AddressU ) );
			ObjC.Send( descriptor, Sel.setTAddressMode_, MtlFormats.Address( info.AddressV ) );
			ObjC.Send( descriptor, Sel.setRAddressMode_, MtlFormats.Address( info.AddressW ) );
			ObjC.Send( descriptor, Sel.setBorderColor_, MTLSampler.BorderTransparentBlack );
			ObjC.Send( descriptor, Sel.setMaxAnisotropy_, (nint)Math.Max( 1, (int)anisotropy ) );
			ObjC.Send( descriptor, Sel.setCompareFunction_, MtlFormats.Compare( info.Compare ) );
			ObjC.Send( descriptor, Sel.setLodMinClamp_, Math.Max( info.MinLod, 0 ) );
			ObjC.Send( descriptor, Sel.setLodMaxClamp_, Math.Max( info.MaxLod, info.MinLod ) );
			ObjC.Send( descriptor, Sel.setSupportArgumentBuffers_, 1 );

			samplerBias ??= ObjC.Responds( descriptor, Sel.setLodBias_ );
			if ( samplerBias == true && mipBias != 0 ) ObjC.Send( descriptor, Sel.setLodBias_, mipBias );

			var sampler = ObjC.Send( Mtl, Sel.newSamplerStateWithDescriptor_, descriptor );
			ObjC.Release( descriptor );
			if ( sampler == 0 ) throw new GpuException( "Metal couldn't make a sampler" );
			return sampler;
		}

		/// <summary>A sampler's index in the bindless sampler table (<c>Bindless::GetSampler</c>).</summary>
		public int SamplerIndex( SamplerHandle sampler ) => Get( sampler ).Index;

		//
		// Shaders, layouts
		//

		/// <summary>
		/// Make a shader from SPIR-V. It's translated to Metal Shading Language when a pipeline is made from it: the entry point
		/// and stage are the pipeline's.
		/// </summary>
		public ShaderHandle CreateShader( ReadOnlySpan<byte> spirv, string name = null )
		{
			if ( spirv.Length < 20 || spirv.Length % 4 != 0 || MemoryMarshal.Read<uint>( spirv ) != 0x07230203 )
				throw new ArgumentException( $"Shader {name} isn't SPIR-V" );

			var (index, generation) = Shaders.Add( new ShaderRecord { Spirv = spirv.ToArray(), Hash = SpirvHash( spirv ), Discards = Discards( spirv ) } );
			return new ShaderHandle( index, generation );
		}

		/// <summary>Whether SPIR-V has an instruction that discards: OpKill, OpTerminateInvocation or OpDemoteToHelperInvocation.</summary>
		internal static bool Discards( ReadOnlySpan<byte> spirv )
		{
			var words = MemoryMarshal.Cast<byte, uint>( spirv );
			for ( int i = 5; i < words.Length; )
			{
				var count = (int)(words[i] >> 16);
				if ( (words[i] & 0xFFFF) is 252 or 4416 or 5380 ) return true;
				i += Math.Max( count, 1 );
			}

			return false;
		}

		/// <summary>
		/// Describe a descriptor set that's filled per draw or dispatch (<see cref="CommandList.SetBindings"/>).
		/// </summary>
		public BindingLayoutHandle CreateBindingLayout( ReadOnlySpan<BindingSlot> slots )
		{
			var ids = MetalAbi.AssignIds( slots, out var idCount );
			var (index, generation) = Layouts.Add( new LayoutRecord { Slots = slots.ToArray(), FirstIds = ids, IdCount = idCount + 1 } );
			return new BindingLayoutHandle( index, generation );
		}

		//
		// Destruction: deferred until the queue has finished the frame it was destroyed in
		//

		// What to free: a callback, a persistent binding set back to its layout's free list, or a buffer, texture or view by its
		// record (sets are destroyed every frame, and resources while textures stream: a callback each would allocate)
		enum GarbageKind : byte { Callback, Set, Buffer, Texture, View, ImageView }

		readonly struct Garbage
		{
			public readonly ulong Tag;
			public readonly GarbageKind Kind;
			public readonly Action Free;
			public readonly BindingSetRecord Set;
			public readonly BufferRecord Buffer;
			public readonly TextureRecord Texture;
			public readonly ViewRecord View;

			public Garbage( Action free ) => (Kind, Free) = (GarbageKind.Callback, free);
			public Garbage( in BindingSetRecord set ) => (Kind, Set) = (GarbageKind.Set, set);
			public Garbage( in BufferRecord buffer ) => (Kind, Buffer) = (GarbageKind.Buffer, buffer);
			public Garbage( in TextureRecord texture ) => (Kind, Texture) = (GarbageKind.Texture, texture);
			public Garbage( in ViewRecord view, bool imageViewOnly ) => (Kind, View) = (imageViewOnly ? GarbageKind.ImageView : GarbageKind.View, view);

			Garbage( in Garbage item, ulong tag )
			{
				this = item;
				Tag = tag;
			}

			/// <summary>This, tagged with the queue value it waits for.</summary>
			public Garbage Tagged( ulong tag ) => new( this, tag );

			/// <summary>The video memory a buffer or texture holds (not mapped memory, which is the CPU's to write); 0 for anything else.</summary>
			public long MemoryBytes => Kind switch
			{
				GarbageKind.Buffer => Buffer.Memory.Mapped == 0 ? Buffer.Size : 0,
				GarbageKind.Texture => (long)Texture.Memory.Size,
				_ => 0,
			};
		}

		readonly List<Garbage> garbage = new();

		/// <summary>What was destroyed this frame, tagged when the frame closes.</summary>
		readonly List<Garbage> destroyedThisFrame = new();

		// What a collection frees, outside the lock
		readonly List<Garbage> due = new();

		/// <summary>
		/// Free something once the GPU has finished the frame it was destroyed in: every list of the frame, those still
		/// recording or held for a later submission as well as those submitted, since any of them may use it. A frame's lists
		/// all have their timeline values once <see cref="BeginFrame"/> has flushed them, so it's tagged then.
		/// </summary>
		internal void Defer( Action free )
		{
			lock ( garbage ) destroyedThisFrame.Add( new Garbage( free ) );
		}

		// As Defer, a resource by its record
		void Defer( in Garbage item )
		{
			var bytes = item.MemoryBytes;
			if ( bytes > 0 ) Interlocked.Add( ref retiringBytes, bytes );
			lock ( garbage ) destroyedThisFrame.Add( item );
		}

		long retiringBytes;

		/// <summary>
		/// Bytes of video memory (not mapped) held by buffers and textures destroyed and not freed yet: waiting for the GPU to
		/// finish the frames that may use them. Memory a load or a stream's swap has let go of but can't reuse yet.
		/// </summary>
		public long RetiringBytes => Interlocked.Read( ref retiringBytes );

		/// <summary>Return a persistent binding set to its layout's free list once the GPU is done with it.</summary>
		void DeferSet( in BindingSetRecord set )
		{
			lock ( garbage ) destroyedThisFrame.Add( new Garbage( set ) );
		}

		/// <summary>The queue values what was destroyed in the frame <see cref="BeginFrame"/> last closed waits for, for the tests.</summary>
		internal (ulong Graphics, ulong Compute) LastGarbageTag { get; private set; }

		/// <summary>Tag what was destroyed this frame with the queue's last value, once the frame's lists are all submitted.</summary>
		void TagDestroyed()
		{
			lock ( garbage )
			{
				if ( destroyedThisFrame.Count == 0 ) return;
				var tag = graphicsQueue.Submitted;
				foreach ( var item in destroyedThisFrame ) garbage.Add( item.Tagged( tag ) );
				destroyedThisFrame.Clear();
				LastGarbageTag = (tag, tag);
			}
		}

		void CollectGarbage( bool force = false )
		{
			if ( force ) TagDestroyed();
			var completed = graphicsQueue.Completed;

			lock ( due )
			{
				// One pass: what's due goes, what isn't moves down over it (a bulk unload frees tens of thousands at once)
				lock ( garbage )
				{
					var kept = 0;
					for ( int i = 0; i < garbage.Count; i++ )
					{
						var item = garbage[i];
						if ( !force && item.Tag > completed )
						{
							if ( kept != i ) garbage[kept] = item;
							kept++;
							continue;
						}

						due.Add( item );
					}

					garbage.RemoveRange( kept, garbage.Count - kept );
				}

				using var pool = new AutoreleasePool();
				long freed = 0;
				foreach ( ref readonly var item in CollectionsMarshal.AsSpan( due ) )
				{
					freed += item.MemoryBytes;
					switch ( item.Kind )
					{
						case GarbageKind.Callback: item.Free(); break;
						case GarbageKind.Set: FreeSet( item.Set ); break;
						case GarbageKind.Buffer: FreeBuffer( item.Buffer ); break;
						case GarbageKind.Texture: FreeTexture( item.Texture ); break;
						case GarbageKind.View: FreeView( item.View ); break;
						case GarbageKind.ImageView: ObjC.Release( item.View.View ); break;
					}
				}

				// What was removed from the residency set goes with its commit
				if ( due.Count > 0 ) CommitResidency();
				due.Clear();
				if ( freed > 0 ) Interlocked.Add( ref retiringBytes, -freed );
			}
		}

		/// <summary>Destroy a buffer once the GPU is done with it.</summary>
		public void Destroy( BufferHandle buffer )
		{
			BufferRecord record;
			var gated = EnterGate();
			try
			{
				record = Buffers.Remove( buffer.Index, buffer.Generation );
			}
			finally
			{
				if ( gated ) ExitGate();
			}

			Defer( new Garbage( record ) );
		}

		void FreeBuffer( in BufferRecord record )
		{
			if ( record.BindlessSlot > 0 ) Bindless.RemoveBuffer( record.BindlessSlot - 1 );
			MakeNonResident( record.Buffer );
			ObjC.Release( record.Buffer );
			Interlocked.Add( ref allocatedBytes, -record.Size );
		}

		/// <summary>Destroy a texture, its views and its bindless entries once the GPU is done with it.</summary>
		public void Destroy( TextureHandle texture )
		{
			TextureRecord record;
			var gated = EnterGate();
			try
			{
				if ( Get( texture ).External ) throw new InvalidOperationException( "Swap chain images belong to their swap chain" );
				record = Textures.Remove( texture.Index, texture.Generation );
			}
			finally
			{
				if ( gated ) ExitGate();
			}

			Defer( new Garbage( record ) );
		}

		void FreeTexture( in TextureRecord record )
		{
			if ( record.BindlessIndex >= 0 ) Bindless.RemoveTexture( record.BindlessIndex );
			if ( record.StorageIndex >= 0 ) Bindless.RemoveStorage( record.StorageIndex );

			// Each view that isn't the image itself, once
			var image = record.Image;
			var view = record.View;
			var srgb = record.SrgbView;
			var storage = record.StorageView;
			if ( srgb != 0 && srgb != image && srgb != view ) ObjC.Release( srgb );
			if ( storage != 0 && storage != image && storage != view && storage != srgb ) ObjC.Release( storage );
			if ( view != 0 && view != image ) ObjC.Release( view );
			if ( record.External ) return;
			MakeNonResident( image );
			ObjC.Release( image );
			Interlocked.Add( ref allocatedBytes, -(long)record.Memory.Size );
		}

		/// <summary>Destroy a view once the GPU is done with it.</summary>
		public void Destroy( TextureViewHandle view )
		{
			ViewRecord record;
			var gated = EnterGate();
			try
			{
				record = Views.Remove( view.Index, view.Generation );
			}
			finally
			{
				if ( gated ) ExitGate();
			}

			Defer( new Garbage( record, imageViewOnly: false ) );
		}

		void FreeView( in ViewRecord record )
		{
			if ( record.BindlessIndex >= 0 ) Bindless.RemoveTexture( record.BindlessIndex );
			if ( record.StorageIndex >= 0 ) Bindless.RemoveStorage( record.StorageIndex );
			ObjC.Release( record.View );
		}

		internal void DestroyViewLater( nint view ) => Defer( new Garbage( new ViewRecord { View = view }, imageViewOnly: true ) );

		/// <summary>Destroy a sampler once the GPU is done with it.</summary>
		public void Destroy( SamplerHandle sampler )
		{
			var gated = EnterGate();
			try
			{
				lock ( anisotropicSamplers ) anisotropicSamplers.Remove( sampler );
				var record = Samplers.Remove( sampler.Index, sampler.Generation );
				Defer( () =>
				{
					Bindless.RemoveSampler( record.Index );
					ObjC.Release( record.Sampler );
				} );
			}
			finally
			{
				if ( gated ) ExitGate();
			}
		}

		/// <summary>
		/// Destroy a shader. Pipelines made from it keep working; one still waiting to be made from it on the builder
		/// threads (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>) fails, reported once, unless it's destroyed first.
		/// </summary>
		public void Destroy( ShaderHandle shader )
		{
			// Not while a pipeline is being made from it on another thread
			lock ( shaderLock ) Shaders.Remove( shader.Index, shader.Generation );
		}

		readonly object shaderLock = new();

		/// <summary>Destroy a binding layout.</summary>
		public void Destroy( BindingLayoutHandle layout )
		{
			Layouts.Remove( layout.Index, layout.Generation );
		}

		/// <summary>Destroy a pipeline once the GPU is done with it.</summary>
		public void Destroy( PipelineHandle pipeline )
		{
			PipelineRecord record;
			lock ( pipelineLock ) record = Pipelines.Remove( pipeline.Index, pipeline.Generation );
			Defer( () => ReleasePipeline( record ) );
		}

		void DestroyAllResources()
		{
			DestroyBindingSetPools();
			foreach ( var record in Pipelines.All() ) ReleasePipeline( record );
			foreach ( var record in Samplers.All() ) ObjC.Release( record.Sampler );
			foreach ( var record in Views.All() ) ObjC.Release( record.View );
			foreach ( var record in Textures.All() )
			{
				if ( !record.External ) FreeTexture( record );
			}

			DestroyAccelerationStructures();
			foreach ( var record in Buffers.All() )
			{
				MakeNonResident( record.Buffer );
				ObjC.Release( record.Buffer );
				Interlocked.Add( ref allocatedBytes, -record.Size );
			}

			CommitResidency();
		}

		/// <summary>
		/// Every live texture's description and the device memory it holds (none for a swap chain's images), for resource
		/// viewers.
		/// </summary>
		public List<(TextureInfo Info, long Bytes)> ListTextures()
		{
			var all = Textures.All();
			var list = new List<(TextureInfo Info, long Bytes)>( all.Count );
			foreach ( var record in all ) list.Add( (record.Info, record.External ? 0 : (long)record.Memory.Size) );
			return list;
		}

		/// <summary>
		/// Every live texture's handle, description and the device memory it holds, and every live buffer's handle, name, size,
		/// use and memory, for profiling what lives how long.
		/// </summary>
		public (List<(TextureHandle Handle, TextureInfo Info, long Bytes)> Textures, List<(BufferHandle Handle, string Name, long Size, BufferUsage Usage, MemoryLocation Location, long Bytes)> Buffers) ListResources()
		{
			var textures = new List<(TextureHandle, TextureInfo, long)>();
			foreach ( var (index, generation, record) in Textures.AllWithHandles() )
				textures.Add( (new TextureHandle( index, generation ), record.Info, record.External ? 0 : (long)record.Memory.Size) );

			var buffers = new List<(BufferHandle, string, long, BufferUsage, MemoryLocation, long)>();
			foreach ( var (index, generation, record) in Buffers.AllWithHandles() )
				buffers.Add( (new BufferHandle( index, generation ), record.Name, record.Size, record.Usage, record.Location, (long)record.Memory.Size) );

			return (textures, buffers);
		}

		/// <summary>Describe what's alive, for leak checks: counts of each kind of resource.</summary>
		public string DescribeResources()
		{
			var (reserved, _) = MemoryUsage;
			var text = new StringBuilder();
			text.Append( $"{Buffers.Count} buffers, {Textures.Count} textures, {Views.Count} views, {Samplers.Count} samplers, " );
			text.Append( $"{Shaders.Count} shaders, {Layouts.Count} layouts, {Pipelines.Count} pipelines; " );
			text.Append( $"{reserved >> 20} MiB allocated" );
			return text.ToString();
		}
	}
}
