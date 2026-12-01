using Borealis.Gpu.Metal;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu
{
	/// <summary>
	/// A persistent descriptor set (<see cref="Device.CreateBindingSet"/>).
	/// </summary>
	public readonly record struct BindingSetHandle( uint Index, uint Generation )
	{
		/// <summary>Whether it names something.</summary>
		public bool IsValid => Generation != 0;
	}

	internal struct BindingSetRecord
	{
		/// <summary>Where its argument buffer is.</summary>
		public SetSlice Slice;
		public BindingLayoutHandle Layout;

		/// <summary>What it holds, so it can be written again when a resource it names is remade.</summary>
		public List<Binding> Bindings;
	}

	public sealed unsafe partial class Device
	{

		internal readonly HandlePool<BindingSetRecord> BindingSets = new( "binding set" );
		internal ref BindingSetRecord Get( BindingSetHandle handle ) => ref BindingSets.Get( handle.Index, handle.Generation );

		// Persistent sets' argument buffers come from the arena; a destroyed set's slice goes back to its size's free list once
		// the GPU is done with it
		SetArena setArena;
		readonly object bindingSetPools = new();

		SetArena Arena => setArena ??= new SetArena( this );

		/// <summary>A shared-storage buffer the device keeps resident, mapped for its life: set arenas, the bindless table.</summary>
		internal (nint Buffer, nint Mapped) MakeSharedBuffer( long size, string name )
		{
			using var pool = new AutoreleasePool();
			var buffer = ObjC.Send( Mtl, Sel.newBufferWithLength_options_, (nint)size, MTLResourceOptions.StorageShared | MTLResourceOptions.HazardTrackingUntracked );
			if ( buffer == 0 ) throw new GpuException( $"Metal couldn't make buffer {name} of {size} bytes" );
			SetLabel( buffer, name );
			MakeResident( buffer );
			Interlocked.Add( ref allocatedBytes, size );
			return (buffer, ObjC.Send( buffer, Sel.contents ));
		}

		/// <summary>Release a buffer <see cref="MakeSharedBuffer"/> made.</summary>
		internal void FreeSharedBuffer( nint buffer )
		{
			MakeNonResident( buffer );
			Interlocked.Add( ref allocatedBytes, -(long)ObjC.Send( buffer, Sel.length ) );
			ObjC.Release( buffer );
		}

		/// <summary>
		/// Make a persistent descriptor set of <paramref name="layout"/> holding <paramref name="bindings"/>. Its contents stay
		/// until <see cref="WriteBindingSet"/> or <see cref="Destroy(BindingSetHandle)"/>.
		/// </summary>
		public BindingSetHandle CreateBindingSet( BindingLayoutHandle layout, ReadOnlySpan<Binding> bindings )
		{
			var layoutRecord = Get( layout );
			var slice = Arena.Allocate( layoutRecord.Words );
			List<Binding> held;
			lock ( bindingSetPools ) held = freeBindingLists.TryPop( out var list ) ? list : new List<Binding>( bindings.Length );

			var record = new BindingSetRecord { Slice = slice, Layout = layout, Bindings = held };
			var gated = EnterGate();
			try
			{
				WriteDescriptors( slice, layoutRecord, bindings );
				Track( held, bindings );
				var (index, generation) = BindingSets.Add( record );
				return new BindingSetHandle( index, generation );
			}
			catch
			{
				FreeSet( record );
				throw;
			}
			finally
			{
				if ( gated ) ExitGate();
			}
		}

		/// <summary>
		/// Rewrite some of a persistent set's bindings. The caller makes sure no submitted work that hasn't finished uses it.
		/// </summary>
		public void WriteBindingSet( BindingSetHandle bindingSet, ReadOnlySpan<Binding> bindings )
		{
			var gated = EnterGate();
			try
			{
				ref var record = ref Get( bindingSet );
				WriteDescriptors( record.Slice, Get( record.Layout ), bindings );
				Track( record.Bindings, bindings );
			}
			finally
			{
				if ( gated ) ExitGate();
			}
		}

		// Lists of what persistent sets hold, kept for the next set: view sets are made and destroyed every frame
		readonly Stack<List<Binding>> freeBindingLists = new();

		/// <summary>What a persistent set holds after <paramref name="bindings"/> are written to it; allocates nothing once the list has room.</summary>
		static void Track( List<Binding> held, ReadOnlySpan<Binding> bindings )
		{
			foreach ( ref readonly var binding in bindings )
			{
				var i = held.Count - 1;
				while ( i >= 0 && (held[i].Slot != binding.Slot || held[i].ArrayElement != binding.ArrayElement) ) i--;
				if ( i >= 0 ) held[i] = binding;
				else held.Add( binding );
			}
		}

		readonly List<Binding> rewrites = new();

		/// <summary>
		/// Write again every binding of every persistent set that names a resource <paramref name="names"/> picks: one remade
		/// or moved in place, whose Metal object changed under the same handle. Only while no work that uses the sets is
		/// pending. Allocates nothing once its scratch has room. Returns the bindings written.
		/// </summary>
		int RewriteSets<T>( T names ) where T : IBindingFilter
		{
			var written = 0;
			var limit = BindingSets.Limit;
			for ( uint index = 1; index < limit; index++ )
			{
				ref var record = ref BindingSets.At( index, out _ );
				if ( !record.Slice.IsValid || record.Bindings is not { } held ) continue;

				rewrites.Clear();
				foreach ( var binding in held )
				{
					if ( names.Names( binding ) ) rewrites.Add( binding );
				}

				if ( rewrites.Count == 0 ) continue;
				WriteDescriptors( record.Slice, Get( record.Layout ), CollectionsMarshal.AsSpan( rewrites ) );
				written += rewrites.Count;
			}

			rewrites.Clear();
			return written;
		}

		/// <summary>Which bindings <see cref="RewriteSets"/> writes again.</summary>
		internal interface IBindingFilter
		{
			bool Names( in Binding binding );
		}

		readonly struct TexturesIn( HashSet<TextureHandle> textures, HashSet<TextureViewHandle> views ) : IBindingFilter
		{
			public bool Names( in Binding binding ) => (binding.Type is BindingType.SampledTexture or BindingType.StorageTexture) && (binding.View.IsValid ? views.Contains( binding.View ) : textures.Contains( binding.Texture ));
		}

		/// <summary>Destroy a persistent set once the GPU is done with it.</summary>
		public void Destroy( BindingSetHandle bindingSet )
		{
			var gated = EnterGate();
			try
			{
				DeferSet( BindingSets.Remove( bindingSet.Index, bindingSet.Generation ) );
			}
			finally
			{
				if ( gated ) ExitGate();
			}
		}

		void FreeSet( in BindingSetRecord record )
		{
			lock ( bindingSetPools )
			{
				if ( record.Bindings is { } held )
				{
					held.Clear();
					freeBindingLists.Push( held );
				}
			}

			Arena.Free( record.Slice );
		}

		void DestroyBindingSetPools()
		{
			lock ( bindingSetPools ) freeBindingLists.Clear();
			setArena?.Dispose();
			setArena = null;
		}

		/// <summary>
		/// <see cref="DefaultViewSet"/> over zeroed buffers of its own, so a pipeline whose shaders read the view set can draw
		/// on any list.
		/// </summary>
		void CreateDefaultViewSet()
		{
			Span<BindingSlot> viewSlots = stackalloc BindingSlot[ShaderAbi.ViewSetBindings.Length];
			for ( int i = 0; i < viewSlots.Length; i++ )
			{
				var (binding, type, _) = ShaderAbi.ViewSetBindings[i];
				viewSlots[i] = new BindingSlot( binding, type, ShaderStages.AllGraphics | ShaderStages.Compute );
			}

			ViewSetLayout = CreateBindingLayout( viewSlots );

			const int uniformSize = 16 * 1024, storageSize = 64 * 1024;
			var uniform = CreateBuffer( new BufferInfo { Size = uniformSize, Usage = BufferUsage.Uniform, Name = "View set placeholder constants" } );
			var storage = CreateBuffer( new BufferInfo { Size = storageSize, Usage = BufferUsage.Storage, Name = "View set placeholder buffer" } );
			var zeros = new byte[storageSize];
			WriteBuffer( uniform, zeros.AsSpan( 0, uniformSize ) );
			WriteBuffer( storage, zeros );

			var bindings = new Binding[ShaderAbi.ViewSetBindings.Length];
			for ( int i = 0; i < bindings.Length; i++ )
			{
				var (binding, type, _) = ShaderAbi.ViewSetBindings[i];
				bindings[i] = type == BindingType.UniformBuffer ? Binding.Uniform( binding, uniform, 0, uniformSize ) : Binding.Storage( binding, storage );
			}

			DefaultViewSet = CreateBindingSet( ViewSetLayout, bindings );
		}

		/// <summary>
		/// The resources bindless slots that hold nothing point at (<see cref="BindlessTable.SetDefaults"/>): a transparent black
		/// 1x1 texture and storage texture, a point sampler and a zeroed buffer of the device's own.
		/// </summary>
		void CreateBindlessDefaults()
		{
			const int bufferSize = 256;
			var texture = CreateTexture( TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: "Bindless default texture" ) );
			WriteTexture( texture, stackalloc byte[4] );

			var storageInfo = TextureInfo.Texture2D( 1, 1, Format.RGBA8Unorm, name: "Bindless default storage texture" );
			storageInfo.Usage = TextureUsage.Storage | TextureUsage.CopyDestination;
			var storage = CreateTexture( storageInfo );
			var list = BeginCommandList( QueueType.Graphics, "Bindless defaults" );
			list.Barrier( new TextureBarrier { Texture = storage, OldLayout = ImageLayout.Undefined, NewLayout = ImageLayout.CopyDestination, SourceStage = PipelineStage.AllCommands, SourceAccess = MemoryAccess.None, DestinationStage = PipelineStage.Transfer, DestinationAccess = MemoryAccess.TransferWrite, MipCount = 1, LayerCount = 1 } );
			list.ClearTexture( storage );
			list.Barrier( new TextureBarrier { Texture = storage, OldLayout = ImageLayout.CopyDestination, NewLayout = ImageLayout.General, SourceStage = PipelineStage.Transfer, SourceAccess = MemoryAccess.TransferWrite, DestinationStage = PipelineStage.AllCommands, DestinationAccess = MemoryAccess.ShaderRead, MipCount = 1, LayerCount = 1 } );
			SubmitAndRecycle( list );

			var sampler = CreateSampler( SamplerInfo.Point() );
			var buffer = CreateBuffer( new BufferInfo { Size = bufferSize, Usage = BufferUsage.Storage, Name = "Bindless default buffer" } );
			WriteBuffer( buffer, new byte[bufferSize] );

			Get( buffer ).Pinned = true;
			Get( texture ).Pinned = true;
			Get( storage ).Pinned = true;
			Bindless.SetDefaults( Get( texture ).View, Get( storage ).StorageView, Get( sampler ).Sampler, Get( buffer ).Buffer, bufferSize );
		}

		/// <summary>
		/// Write <paramref name="bindings"/> into an argument buffer of <paramref name="layout"/>: each resource's 8-byte word at
		/// its slot's first id plus the array element (<see cref="MetalAbi.AssignIds"/>). A buffer is its GPU address plus the
		/// binding's offset, a texture or sampler its <c>gpuResourceID</c>.
		/// </summary>
		internal void WriteDescriptors( in SetSlice slice, in LayoutRecord layout, ReadOnlySpan<Binding> bindings )
			=> WriteDescriptors( slice.Words, (ulong)ObjC.Send( slice.Buffer, Sel.gpuAddress ) + (ulong)slice.Offset, layout, bindings );

		/// <param name="words">The set's words: its ids, then the buffer sizes.</param>
		/// <param name="layout">The set's layout.</param>
		/// <param name="bindings">What to write.</param>
		/// <param name="gpuAddress">Where <paramref name="words"/> is on the GPU: the buffer sizes pointer in the set's last id points past the ids.</param>
		internal void WriteDescriptors( ulong* words, ulong gpuAddress, in LayoutRecord layout, ReadOnlySpan<Binding> bindings )
		{
			var sizes = (uint*)(words + layout.IdCount);
			words[layout.IdCount - 1] = gpuAddress + (ulong)layout.IdCount * 8;

			foreach ( ref readonly var binding in bindings )
			{
				var at = -1;
				for ( int s = 0; s < layout.Slots.Length; s++ )
				{
					if ( layout.Slots[s].Binding != binding.Slot ) continue;
					at = s;
					break;
				}

				if ( at < 0 ) throw new ArgumentException( $"Binding {binding.Slot} isn't in the binding layout" );
				var id = layout.FirstIds[at] + binding.ArrayElement;

				switch ( binding.Type )
				{
					case BindingType.UniformBuffer:
					case BindingType.UniformBufferDynamic:
					case BindingType.StorageBuffer:
						{
							ref var buffer = ref Get( binding.Buffer );
							words[id] = (ulong)ObjC.Send( buffer.Buffer, Sel.gpuAddress ) + (ulong)binding.Offset;
							sizes[id] = (uint)(binding.Size != 0 ? binding.Size : buffer.Size - binding.Offset);
							break;
						}

					case BindingType.SampledTexture:
						{
							var view = binding.View.IsValid ? Get( binding.View ).View : binding.Srgb ? Get( binding.Texture ).SrgbView : Get( binding.Texture ).View;
							if ( view == 0 ) throw NoView( binding, "sampled" );
							words[id] = (ulong)ObjC.Send( view, Sel.gpuResourceID );
							break;
						}

					case BindingType.StorageTexture:
						{
							var view = binding.View.IsValid ? Get( binding.View ).View : Get( binding.Texture ).StorageView;
							if ( view == 0 ) throw NoView( binding, "storage" );
							words[id] = (ulong)ObjC.Send( view, Sel.gpuResourceID );
							break;
						}

					case BindingType.AccelerationStructure:
						{
							ref var structure = ref Get( binding.AccelerationStructure );
							if ( structure.Type != AccelerationStructureType.TopLevel ) throw new ArgumentException( $"Binding {binding.Slot}: {structure.Name ?? "an acceleration structure"} isn't a top level structure" );
							words[id] = structure.ResourceId;
							break;
						}

					default:
						words[id] = (ulong)ObjC.Send( Get( binding.Sampler ).Sampler, Sel.gpuResourceID );
						break;
				}
			}
		}

		// An empty view is undefined behaviour on the GPU (a write through one can fault): the binding is refused on the CPU
		ArgumentException NoView( in Binding binding, string kind ) => new( $"Binding {binding.Slot}: {Get( binding.Texture ).Info.Name ?? "a texture"} has no {kind} view (made without {(kind == "storage" ? "TextureUsage.Storage" : "TextureUsage.Sampled")})" );
	}
}
