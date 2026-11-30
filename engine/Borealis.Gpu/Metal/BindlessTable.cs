using Borealis.Gpu.Metal;

namespace Borealis.Gpu;

/// <summary>
/// The global bindless set (<see cref="ShaderAbi.BindlessSet"/>): one shared-storage buffer holding the argument buffer of
/// descriptor set 4, 8 bytes per id (<see cref="MetalAbi"/> lays the ids out). Samplers, textures, storage textures and raw
/// buffers are written into it directly: a texture or sampler as its <c>gpuResourceID</c>, a buffer as its <c>gpuAddress</c> and
/// size. The same slot rules as the Vulkan table: texture slots 0 and 1 are never handed out, a texture takes a linear and an
/// sRGB slot, and every slot holds a default until something is put in it.
/// </summary>
internal sealed unsafe class BindlessTable : IDisposable
{
	readonly Device device;
	readonly nint buffer;
	readonly ulong* words;

	readonly SlotAllocator textures;
	readonly SlotAllocator samplers;
	readonly SlotAllocator storage;
	readonly SlotAllocator buffers;

	/// <summary>How many raw buffers binding 63 holds.</summary>
	public const int BufferCount = MetalAbi.BindlessBufferCount;

	// What a slot that holds nothing points at (SetDefaults), or 0 before it's run
	ulong defaultTexture, defaultStorage, defaultSampler, defaultBuffer, defaultBufferSize;

	/// <summary>The <c>MTLBuffer</c> of the table.</summary>
	public nint Buffer => buffer;

	/// <summary>Where the table is on the GPU: every draw and dispatch binds it at index <see cref="ShaderAbi.BindlessSet"/>.</summary>
	public ulong TableAddress { get; }

	/// <summary>Hands out slots from <paramref name="first"/>: never-used ones first, then freed ones.</summary>
	sealed class SlotAllocator( int capacity, int stride, string kind, int first = 0 )
	{
		readonly Stack<int> free = new();
		int next = first;

		/// <summary>How many slots the array has.</summary>
		public int Capacity => capacity;

		/// <summary>The first slot never handed out: it and every slot after it hold nothing.</summary>
		public int Next
		{
			get { lock ( free ) return next; }
		}

		public int Allocate() => TryAllocate( out var slot ) ? slot : throw new GpuException( $"The bindless table is out of {kind} slots ({capacity})" );

		/// <summary>A slot, or false when no more than <paramref name="reserve"/> are left.</summary>
		public bool TryAllocate( out int slot, int reserve = 0 )
		{
			lock ( free )
			{
				slot = -1;
				if ( free.Count + (capacity - next) / stride <= reserve ) return false;
				if ( free.TryPop( out slot ) ) return true;
				slot = next;
				next += stride;
				return true;
			}
		}

		public void Release( int slot )
		{
			lock ( free ) free.Push( slot );
		}
	}

	public BindlessTable( Device device )
	{
		this.device = device;
		textures = new SlotAllocator( MetalAbi.BindlessTextureCount, 2, "texture", first: 2 );
		samplers = new SlotAllocator( MetalAbi.BindlessSamplerCount, 1, "sampler" );
		storage = new SlotAllocator( MetalAbi.BindlessStorageCount, 1, "storage texture" );
		buffers = new SlotAllocator( BufferCount, 1, "raw buffer" );

		(buffer, var mapped) = device.MakeSharedBuffer( (MetalAbi.BindlessIdCount + 1L) * 8, "Bindless" );
		TableAddress = (ulong)ObjC.Send( buffer, Sel.gpuAddress );
		words = (ulong*)mapped;
	}

	static ulong ResourceId( nint texture ) => texture == 0 ? 0 : (ulong)ObjC.Send( texture, Sel.gpuResourceID );

	static ulong Address( nint resource ) => resource == 0 ? 0 : (ulong)ObjC.Send( resource, Sel.gpuAddress );

	/// <summary>Add a texture's linear and sRGB views (the same view for formats without sRGB) and return the linear one's slot.</summary>
	public int AddTexture( nint linear, nint srgb )
	{
		var slot = textures.Allocate();
		SetTexture( slot, linear, srgb );
		return slot;
	}

	/// <summary>Point a texture slot pair at other views: the same texture moved in place. Only while no work that uses the table is pending.</summary>
	public void SetTexture( int slot, nint linear, nint srgb )
	{
		words[MetalAbi.BindlessTextureBase + slot] = ResourceId( linear );
		words[MetalAbi.BindlessTextureBase + slot + 1] = ResourceId( srgb );
	}

	public void RemoveTexture( int slot )
	{
		if ( defaultTexture != 0 )
		{
			words[MetalAbi.BindlessTextureBase + slot] = defaultTexture;
			words[MetalAbi.BindlessTextureBase + slot + 1] = defaultTexture;
		}

		textures.Release( slot );
	}

	public int AddStorage( nint view )
	{
		var slot = storage.Allocate();
		SetStorage( slot, view );
		return slot;
	}

	/// <summary>Point a storage slot at another view, as <see cref="SetTexture"/>.</summary>
	public void SetStorage( int slot, nint view ) => words[MetalAbi.BindlessStorageBase + slot] = ResourceId( view );

	public void RemoveStorage( int slot )
	{
		if ( defaultStorage != 0 ) words[MetalAbi.BindlessStorageBase + slot] = defaultStorage;
		storage.Release( slot );
	}

	public int AddSampler( nint sampler )
	{
		var slot = samplers.Allocate();
		SetSampler( slot, sampler );
		return slot;
	}

	/// <summary>Point a sampler slot at another sampler (the same sampler remade with new state).</summary>
	public void SetSampler( int slot, nint sampler ) => words[MetalAbi.BindlessSamplerBase + slot] = ResourceId( sampler );

	public void RemoveSampler( int slot )
	{
		if ( defaultSampler != 0 ) words[MetalAbi.BindlessSamplerBase + slot] = defaultSampler;
		samplers.Release( slot );
	}

	// A raw buffer element: its address (the length isn't kept: elements are one id)
	void WriteBufferElement( int slot, ulong address, ulong size ) => words[MetalAbi.BindlessBufferBase + slot * MetalAbi.BindlessBufferIdStride] = address;

	/// <summary>Add a range of a storage buffer to the raw buffer array (binding 63) and return its slot.</summary>
	public int AddBuffer( nint buffer, ulong offset, ulong size ) => TryAddBuffer( buffer, offset, size, out var slot ) ? slot : throw new GpuException( $"The bindless table is out of raw buffer slots ({BufferCount})" );

	/// <summary>As <see cref="AddBuffer"/>, or false when no more than <paramref name="reserve"/> raw buffer slots are left.</summary>
	public bool TryAddBuffer( nint buffer, ulong offset, ulong size, out int slot, int reserve = 0 )
	{
		if ( !buffers.TryAllocate( out slot, reserve ) ) return false;
		WriteBufferElement( slot, Address( buffer ) + offset, size );
		return true;
	}

	/// <summary>Point a raw buffer slot at another buffer: the same one moved in place.</summary>
	public void SetBufferSlot( int slot, nint buffer, ulong size ) => WriteBufferElement( slot, Address( buffer ), size );

	public void RemoveBuffer( int slot )
	{
		if ( defaultBuffer != 0 ) WriteBufferElement( slot, defaultBuffer, defaultBufferSize );
		buffers.Release( slot );
	}

	/// <summary>
	/// What slots that hold nothing point at from now on: a sampled texture, a storage texture, a sampler and a storage buffer.
	/// Texture slots 0 and 1, every slot of each array not yet handed out, and the vertex cache and pipeline texture buffers are
	/// pointed at them now. Before any work that uses the table is submitted.
	/// </summary>
	public void SetDefaults( nint texture, nint storageView, nint sampler, nint buffer, ulong bufferSize )
	{
		defaultTexture = ResourceId( texture );
		defaultStorage = ResourceId( storageView );
		defaultSampler = ResourceId( sampler );
		defaultBuffer = Address( buffer );
		defaultBufferSize = bufferSize;

		words[MetalAbi.BindlessTextureBase] = defaultTexture;
		words[MetalAbi.BindlessTextureBase + 1] = defaultTexture;
		for ( int slot = textures.Next; slot < textures.Capacity; slot++ ) words[MetalAbi.BindlessTextureBase + slot] = defaultTexture;
		for ( int slot = storage.Next; slot < storage.Capacity; slot++ ) words[MetalAbi.BindlessStorageBase + slot] = defaultStorage;
		for ( int slot = samplers.Next; slot < samplers.Capacity; slot++ ) words[MetalAbi.BindlessSamplerBase + slot] = defaultSampler;
		for ( int slot = buffers.Next; slot < buffers.Capacity; slot++ ) WriteBufferElement( slot, defaultBuffer, bufferSize );

		SetBuffer( ShaderAbi.BindlessVertexCache, buffer, bufferSize );
		SetBuffer( ShaderAbi.BindlessPipelineTextures, buffer, bufferSize );
	}

	/// <summary>
	/// Point binding 49 (vertex cache) or 60 (pipeline texture indices) at a buffer. Only between frames: these aren't
	/// safe to change while work that reads them is in flight.
	/// </summary>
	public void SetBuffer( int binding, nint buffer, ulong size )
	{
		var id = binding == ShaderAbi.BindlessVertexCache ? MetalAbi.BindlessVertexCacheId : MetalAbi.BindlessPipelineTexturesId;
		words[id] = Address( buffer );
	}

	/// <summary>Stop pointing freed slots at the defaults: the device is going, and they go with it.</summary>
	public void ForgetDefaults() => defaultTexture = defaultStorage = defaultSampler = defaultBuffer = 0;

	public void Dispose() => device.FreeSharedBuffer( buffer );
}
