namespace Borealis.Gpu.Metal;

/// <summary>
/// The Metal binding ABI shared by every translated shader: buffer indices, argument buffer ids and the bindless id ranges.
/// </summary>
internal static class MetalAbi
{
	/// <summary>Metal buffer index of the push constants (128 bytes).</summary>
	public const int PushConstantsIndex = 6;

	/// <summary>Metal buffer index of the dynamic offsets, <c>uint[]</c>.</summary>
	public const int DynamicOffsetsIndex = 7;

	/// <summary>Metal buffer index of the buffer sizes used by <c>OpArrayLength</c>.</summary>
	public const int BufferSizesIndex = 8;

	/// <summary>Metal buffer index of SPIRV-Cross's swizzle and aux buffer. Moved off the vertex buffers, which start at 30.</summary>
	public const int SwizzleBufferIndex = 9;

	/// <summary>Metal buffer index of vertex buffer slot 0. Slot <c>s</c> is at <c>VertexBufferBase - s</c>.</summary>
	public const int VertexBufferBase = 30;

	/// <summary>Bindless id of the sampler array, binding <see cref="ShaderAbi.BindlessSamplers"/>.</summary>
	public const int BindlessSamplerBase = 0;

	/// <summary>Number of sampler ids in the bindless table.</summary>
	public const int BindlessSamplerCount = 2048;

	/// <summary>Bindless id of the vertex cache, binding <see cref="ShaderAbi.BindlessVertexCache"/>.</summary>
	public const int BindlessVertexCacheId = 2048;

	/// <summary>Bindless id of the pipeline textures, binding <see cref="ShaderAbi.BindlessPipelineTextures"/>.</summary>
	public const int BindlessPipelineTexturesId = 2049;

	/// <summary>First id of the sampled textures, binding <see cref="ShaderAbi.BindlessTextures"/>.</summary>
	public const int BindlessTextureBase = 2050;

	/// <summary>Number of sampled texture ids in the bindless table.</summary>
	public const int BindlessTextureCount = 65536;

	/// <summary>First id of the raw buffers, binding <see cref="ShaderAbi.BindlessBuffers"/>.</summary>
	public const int BindlessBufferBase = BindlessTextureBase + BindlessTextureCount;

	/// <summary>Number of raw buffer elements in the bindless table.</summary>
	public const int BindlessBufferCount = 1024;

	/// <summary>Ids one raw buffer element takes: a sized array of device pointers, one 8-byte id each.</summary>
	public const int BindlessBufferIdStride = 1;

	/// <summary>First id of the storage textures, binding <see cref="ShaderAbi.BindlessStorageTextures"/>.</summary>
	public const int BindlessStorageBase = BindlessBufferBase + BindlessBufferCount * BindlessBufferIdStride;

	/// <summary>Number of storage texture ids in the bindless table.</summary>
	public const int BindlessStorageCount = 4096;

	/// <summary>Total argument buffer ids of the bindless set (descriptor set <see cref="ShaderAbi.BindlessSet"/>).</summary>
	public const int BindlessIdCount = BindlessStorageBase + BindlessStorageCount;

	/// <summary>Bytes one argument buffer id takes (a Metal 3 resource ID or buffer address).</summary>
	public const int IdSize = 8;

	static readonly BindingSlot[] bindlessSlots =
	[
		new( ShaderAbi.BindlessSamplers, BindingType.Sampler, ShaderStages.All, BindlessSamplerCount ),
		new( ShaderAbi.BindlessVertexCache, BindingType.StorageBuffer, ShaderStages.All, 1 ),
		new( ShaderAbi.BindlessPipelineTextures, BindingType.StorageBuffer, ShaderStages.All, 1 ),
		new( ShaderAbi.BindlessTextures, BindingType.SampledTexture, ShaderStages.All, BindlessTextureCount ),
		new( ShaderAbi.BindlessBuffers, BindingType.StorageBuffer, ShaderStages.All, BindlessBufferCount ),
		new( ShaderAbi.BindlessStorageTextures, BindingType.StorageTexture, ShaderStages.All, BindlessStorageCount ),
	];

	static readonly BindingSlot[] viewSlots = BuildViewSlots();

	/// <summary>The bindless set (descriptor set 4) layout, one slot per bindless binding in binding order.</summary>
	public static BindingSlot[] BindlessSlots => (BindingSlot[])bindlessSlots.Clone();

	/// <summary>The view set (descriptor set 5) layout, from <see cref="ShaderAbi.ViewSetBindings"/>.</summary>
	public static BindingSlot[] ViewSetSlots => (BindingSlot[])viewSlots.Clone();

	/// <summary>Metal buffer index of vertex buffer <paramref name="slot"/>.</summary>
	/// <param name="slot">Vertex buffer slot.</param>
	public static int VertexBufferIndex( int slot ) => VertexBufferBase - slot;

	/// <summary>
	/// Argument buffer ids for a caller layout. Slots sorted by binding take consecutive ids; a slot with count n takes n ids.
	/// </summary>
	/// <param name="slots">The layout's slots, in any order.</param>
	/// <param name="idCount">Total ids the layout takes.</param>
	/// <returns>The first id of each slot, in the order the slots were given.</returns>
	public static int[] AssignIds( ReadOnlySpan<BindingSlot> slots, out int idCount )
	{
		var copy = slots.ToArray();
		var order = new int[copy.Length];

		for ( var i = 0; i < order.Length; i++ )
			order[i] = i;

		Array.Sort( order, ( a, b ) => copy[a].Binding.CompareTo( copy[b].Binding ) );

		var ids = new int[copy.Length];
		var next = 0;

		for ( var i = 0; i < order.Length; i++ )
		{
			var slot = copy[order[i]];

			if ( slot.Count < 1 )
				throw new ArgumentException( $"Binding {slot.Binding} has count {slot.Count}" );

			if ( i > 0 && copy[order[i - 1]].Binding == slot.Binding )
				throw new ArgumentException( $"Binding {slot.Binding} appears twice" );

			ids[order[i]] = next;
			next += slot.Count;
		}

		idCount = next;
		return ids;
	}

	/// <summary>
	/// Fixed first ids of the bindless set: each bindless binding has its own id range (see the constants above).
	/// </summary>
	/// <param name="slots">The bindless set's slots, as <see cref="BindlessSlots"/>.</param>
	/// <param name="idCount">Total ids of the bindless set.</param>
	/// <returns>The first id of each slot, in the order the slots were given.</returns>
	public static int[] BindlessFirstIds( ReadOnlySpan<BindingSlot> slots, out int idCount )
	{
		var ids = new int[slots.Length];

		for ( var i = 0; i < slots.Length; i++ )
		{
			var slot = slots[i];

			(ids[i], var count) = slot.Binding switch
			{
				ShaderAbi.BindlessSamplers => (BindlessSamplerBase, BindlessSamplerCount),
				ShaderAbi.BindlessVertexCache => (BindlessVertexCacheId, 1),
				ShaderAbi.BindlessPipelineTextures => (BindlessPipelineTexturesId, 1),
				ShaderAbi.BindlessTextures => (BindlessTextureBase, BindlessTextureCount),
				ShaderAbi.BindlessBuffers => (BindlessBufferBase, BindlessBufferCount * BindlessBufferIdStride),
				ShaderAbi.BindlessStorageTextures => (BindlessStorageBase, BindlessStorageCount),
				_ => throw new ArgumentException( $"Binding {slot.Binding} isn't in the bindless set" ),
			};

			if ( slot.Count != count / BindlessBufferIdStride && slot.Count != count )
				throw new ArgumentException( $"Binding {slot.Binding} has count {slot.Count}, expected {count}" );
		}

		idCount = BindlessIdCount;
		return ids;
	}

	static BindingSlot[] BuildViewSlots()
	{
		var result = new BindingSlot[ShaderAbi.ViewSetBindings.Length];

		for ( var i = 0; i < result.Length; i++ )
		{
			var binding = ShaderAbi.ViewSetBindings[i];
			result[i] = new BindingSlot( binding.Binding, binding.Type, ShaderStages.AllGraphics | ShaderStages.Compute, 1 );
		}

		return result;
	}
}
