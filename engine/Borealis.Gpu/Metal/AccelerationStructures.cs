using Borealis.Gpu.Metal;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu
{
	/// <summary>An acceleration structure's Metal object and what's known of it.</summary>
	internal struct AccelerationStructureRecord
	{
		/// <summary>The <c>MTLAccelerationStructure</c>.</summary>
		public nint Structure;

		/// <summary>Its <c>gpuResourceID</c>: what descriptor sets and top level builds name it by.</summary>
		public ulong ResourceId;

		public long Size;
		public AccelerationStructureType Type;
		public string Name;
	}

	/// <summary>
	/// Acceleration structures on the Metal device. Metal's own objects, not memory of a buffer's: a structure is opaque, and
	/// Metal makes one only from private storage, which the shared heaps buffers are placed in aren't. Builds, updates, copies and
	/// compaction are recorded on a command list's compute encoder (<see cref="CommandList.BuildAccelerationStructure(AccelerationStructureHandle, ReadOnlySpan{AccelerationGeometry}, AccelerationBuildFlags, BufferHandle, long, AccelerationStructureHandle)"/>),
	/// and a top level structure is bound to shaders as a descriptor (<see cref="BindingType.AccelerationStructure"/>) their ray
	/// queries trace through.
	/// </summary>
	public sealed unsafe partial class Device
	{
		internal readonly HandlePool<AccelerationStructureRecord> AccelerationStructures = new( "acceleration structure" );

		internal ref AccelerationStructureRecord Get( AccelerationStructureHandle handle ) => ref AccelerationStructures.Get( handle.Index, handle.Generation );

		/// <summary>The smallest structure made, so a size is never zero.</summary>
		const long MinimumStructureSize = 256;

		/// <summary>
		/// A built bottom level structure of one degenerate triangle: top level instances that name no structure point at it and
		/// are masked out, since Metal has no instance that refers to nothing.
		/// </summary>
		AccelerationStructureHandle fillerStructure;

		/// <summary>Whether a handle names an acceleration structure that hasn't been destroyed.</summary>
		public bool IsAlive( AccelerationStructureHandle structure ) => AccelerationStructures.IsAlive( structure.Index, structure.Generation );

		/// <summary>A structure's size in bytes.</summary>
		public long SizeOf( AccelerationStructureHandle structure ) => Get( structure ).Size;

		/// <summary>
		/// How big a structure holding <paramref name="geometries"/> is, and how much scratch memory building it and updating it
		/// take. Only the counts, formats and strides of the geometries matter: no buffer is read.
		/// </summary>
		public AccelerationStructureSizes GetAccelerationStructureSizes( ReadOnlySpan<AccelerationGeometry> geometries, AccelerationBuildFlags flags = AccelerationBuildFlags.None )
		{
			RequireRayQuery();
			using var pool = new AutoreleasePool();
			var descriptor = MakeBottomLevelDescriptor( geometries, flags, withBuffers: false );
			try { return SizesOf( descriptor ); }
			finally { ObjC.Release( descriptor ); }
		}

		/// <summary>
		/// How big a structure of <paramref name="instanceCount"/> instances is, and how much scratch memory building it and
		/// updating it take.
		/// </summary>
		public AccelerationStructureSizes GetAccelerationStructureSizes( int instanceCount, AccelerationBuildFlags flags = AccelerationBuildFlags.None )
		{
			RequireRayQuery();
			ArgumentOutOfRangeException.ThrowIfLessThan( instanceCount, 0 );
			using var pool = new AutoreleasePool();
			var descriptor = MakeTopLevelDescriptor( Math.Max( instanceCount, 1 ), 0, flags );
			try { return SizesOf( descriptor ); }
			finally { ObjC.Release( descriptor ); }
		}

		AccelerationStructureSizes SizesOf( nint descriptor )
		{
			var sizes = ObjC.SendSizes( Mtl, Sel.accelerationStructureSizesWithDescriptor_, descriptor );
			var size = (sizes.AccelerationStructureSize + 255) & ~255L;
			return new AccelerationStructureSizes( Math.Max( size, MinimumStructureSize ), Math.Max( sizes.BuildScratchBufferSize, 16 ), Math.Max( sizes.RefitScratchBufferSize, 16 ) );
		}

		/// <summary>
		/// Make an acceleration structure of <see cref="AccelerationStructureInfo.Size"/> bytes (at least what
		/// <see cref="GetAccelerationStructureSizes(ReadOnlySpan{AccelerationGeometry}, AccelerationBuildFlags)"/> said of what's
		/// built into it). It holds nothing until it's built.
		/// </summary>
		public AccelerationStructureHandle CreateAccelerationStructure( in AccelerationStructureInfo info )
		{
			RequireRayQuery();
			ArgumentOutOfRangeException.ThrowIfLessThan( info.Size, 1 );
			using var pool = new AutoreleasePool();

			var size = Math.Max( info.Size, MinimumStructureSize );
			var structure = ObjC.Send( Mtl, Sel.newAccelerationStructureWithSize_, (nint)size );
			if ( structure == 0 ) throw new GpuException( $"Metal couldn't make acceleration structure {info.Name} of {size} bytes" );

			SetLabel( structure, info.Name );
			MakeResident( structure );
			Interlocked.Add( ref allocatedBytes, size );
			var record = new AccelerationStructureRecord
			{
				Structure = structure,
				ResourceId = (ulong)ObjC.Send( structure, Sel.gpuResourceID ),
				Size = size,
				Type = info.Type,
				Name = info.Name,
			};

			var (index, generation) = AccelerationStructures.Add( record );
			return new AccelerationStructureHandle( index, generation );
		}

		/// <summary>Destroy an acceleration structure once the GPU is done with it.</summary>
		public void Destroy( AccelerationStructureHandle structure )
		{
			AccelerationStructureRecord record;
			var gated = EnterGate();
			try
			{
				record = AccelerationStructures.Remove( structure.Index, structure.Generation );
			}
			finally
			{
				if ( gated ) ExitGate();
			}

			Defer( () => FreeAccelerationStructure( record ) );
		}

		void FreeAccelerationStructure( in AccelerationStructureRecord record )
		{
			MakeNonResident( record.Structure );
			ObjC.Release( record.Structure );
			Interlocked.Add( ref allocatedBytes, -record.Size );
		}

		void DestroyAccelerationStructures()
		{
			foreach ( var record in AccelerationStructures.All() ) FreeAccelerationStructure( record );
			CommitResidency();
		}

		void RequireRayQuery()
		{
			if ( !Capabilities.RayQuery ) throw new NotSupportedException( "This device can't make acceleration structures" );
		}

		/// <summary>The Metal stages a compute encoder's barriers order: what dispatches and copies are, and with ray tracing the builds.</summary>
		internal nint ComputeStages => MTLBarrier.StageDispatch | MTLBarrier.StageBlit | (Capabilities.RayQuery ? MTLBarrier.StageAccelerationStructure : 0);

		/// <summary>
		/// Whether this device can ray trace from every stage: ray tracing, and ray tracing from render pipelines, both of which
		/// the GPU must do for ray queries to work in pixel shaders as well as compute.
		/// </summary>
		bool SupportsRayQuery() => (ObjC.Send( Mtl, Sel.supportsRaytracing ) & 0xFF) != 0 && (ObjC.Send( Mtl, Sel.supportsRaytracingFromRender ) & 0xFF) != 0;

		/// <summary>The structure top level instances without one point at.</summary>
		internal AccelerationStructureHandle FillerStructure => fillerStructure;

		/// <summary>Build <see cref="FillerStructure"/>: a degenerate triangle, built once with the device.</summary>
		void CreateAccelerationDefaults()
		{
			var vertices = CreateBuffer( new BufferInfo { Size = 36, Usage = BufferUsage.Storage | BufferUsage.CopyDestination, Name = "Acceleration filler vertices" } );
			WriteBuffer( vertices, new byte[36] );

			var geometry = new AccelerationGeometry { Type = AccelerationGeometryType.Triangles, Opaque = true, PrimitiveCount = 1, Vertices = vertices, VertexStride = 12, VertexFormat = AccelerationVertexFormat.Float3 };
			ReadOnlySpan<AccelerationGeometry> geometries = [geometry];
			var sizes = GetAccelerationStructureSizes( geometries );
			fillerStructure = CreateAccelerationStructure( new AccelerationStructureInfo { Type = AccelerationStructureType.BottomLevel, Size = sizes.Size, Name = "Acceleration filler" } );
			var scratch = CreateBuffer( new BufferInfo { Size = sizes.BuildScratchSize, Usage = BufferUsage.Storage, Memory = MemoryLocation.Device, Name = "Acceleration filler scratch" } );

			var list = BeginCommandList( QueueType.Graphics, "Acceleration defaults" );
			list.BuildAccelerationStructure( fillerStructure, geometries, AccelerationBuildFlags.None, scratch );
			SubmitAndRecycle( list );

			Destroy( vertices );
			Destroy( scratch );
		}

		//
		// Descriptors: the MTL4 objects a build or a size query reads
		//

		const nint AttributeFloat2 = 29, AttributeFloat3 = 30, AttributeHalf2 = 25, AttributeHalf4 = 27, AttributeShort2Normalized = 22, AttributeShort4Normalized = 24;

		static nint Usage( AccelerationBuildFlags flags )
		{
			var usage = (nint)0;
			if ( (flags & AccelerationBuildFlags.AllowUpdate) != 0 ) usage |= MTLAccelerationStructure.UsageRefit;
			if ( (flags & AccelerationBuildFlags.PreferFastBuild) != 0 ) usage |= MTLAccelerationStructure.UsagePreferFastBuild;
			if ( (flags & AccelerationBuildFlags.PreferFastTrace) != 0 ) usage |= MTLAccelerationStructure.UsagePreferFastIntersection;
			return usage;
		}

		static nint AttributeFormat( AccelerationVertexFormat format ) => format switch
		{
			AccelerationVertexFormat.Float3 => AttributeFloat3,
			AccelerationVertexFormat.Float2 => AttributeFloat2,
			AccelerationVertexFormat.Half4 => AttributeHalf4,
			AccelerationVertexFormat.Half2 => AttributeHalf2,
			AccelerationVertexFormat.SNorm16x4 => AttributeShort4Normalized,
			AccelerationVertexFormat.SNorm16x2 => AttributeShort2Normalized,
			_ => throw new ArgumentOutOfRangeException( nameof( format ) ),
		};

		/// <summary>The range of a buffer from <paramref name="offset"/>: <paramref name="length"/> bytes, or what's left of it when that's 0 or more than is.</summary>
		MTL4BufferRange RangeOf( BufferHandle buffer, long offset, long length )
		{
			ref var record = ref Get( buffer );
			var left = record.Size - offset;
			if ( offset < 0 || left <= 0 ) throw new ArgumentOutOfRangeException( nameof( offset ), $"Offset {offset} is outside buffer {record.Name} of {record.Size} bytes" );
			return new MTL4BufferRange( record.GpuAddress + (ulong)offset, (ulong)(length <= 0 || length > left ? left : length) );
		}

		/// <summary>A retained <c>MTL4AccelerationStructureGeometryDescriptor</c> of <paramref name="geometry"/>, its buffers set when <paramref name="withBuffers"/>.</summary>
		nint MakeGeometryDescriptor( in AccelerationGeometry geometry, bool withBuffers )
		{
			ArgumentOutOfRangeException.ThrowIfLessThan( geometry.PrimitiveCount, 0 );
			nint descriptor;

			if ( geometry.Type == AccelerationGeometryType.Triangles )
			{
				descriptor = ObjC.New( ObjC.Class( "MTL4AccelerationStructureTriangleGeometryDescriptor" ) );
				ObjC.Send( descriptor, Sel.setVertexFormat_, AttributeFormat( geometry.VertexFormat ) );
				ObjC.Send( descriptor, Sel.setVertexStride_, geometry.VertexStride );
				ObjC.Send( descriptor, Sel.setTriangleCount_, geometry.PrimitiveCount );

				var indexed = geometry.IndexType != AccelerationIndexType.None;
				if ( indexed )
				{
					ObjC.Send( descriptor, Sel.setIndexType_, geometry.IndexType == AccelerationIndexType.UInt16 ? MTLIndexType.UInt16 : MTLIndexType.UInt32 );
				}

				if ( withBuffers )
				{
					// Without indices three vertices a triangle; with them as many as the indices name, or what the buffer has
					var vertexLength = geometry.VertexCount > 0 ? (long)geometry.VertexCount * geometry.VertexStride : indexed ? 0 : 3L * geometry.PrimitiveCount * geometry.VertexStride;
					ObjC.Send( descriptor, Sel.setVertexBuffer_, RangeOf( geometry.Vertices, geometry.VertexOffset, vertexLength ) );

					if ( indexed )
					{
						var indexLength = 3L * geometry.PrimitiveCount * (geometry.IndexType == AccelerationIndexType.UInt16 ? 2 : 4);
						ObjC.Send( descriptor, Sel.setIndexBuffer_, RangeOf( geometry.Indices, geometry.IndexOffset, indexLength ) );
					}

					if ( geometry.Transform.IsValid )
					{
						ObjC.Send( descriptor, Sel.setTransformationMatrixBuffer_, RangeOf( geometry.Transform, geometry.TransformOffset, 12 * sizeof( float ) ) );
						ObjC.Send( descriptor, Sel.setTransformationMatrixLayout_, MTLAccelerationStructure.MatrixRowMajor );
					}
				}
			}
			else
			{
				descriptor = ObjC.New( ObjC.Class( "MTL4AccelerationStructureBoundingBoxGeometryDescriptor" ) );
				var stride = Math.Max( geometry.BoxStride, 24 );
				ObjC.Send( descriptor, Sel.setBoundingBoxStride_, stride );
				ObjC.Send( descriptor, Sel.setBoundingBoxCount_, geometry.PrimitiveCount );
				if ( withBuffers ) ObjC.Send( descriptor, Sel.setBoundingBoxBuffer_, RangeOf( geometry.Boxes, geometry.BoxOffset, (long)geometry.PrimitiveCount * stride ) );
			}

			ObjC.Send( descriptor, Sel.setOpaque_, geometry.Opaque ? 1 : 0 );
			return descriptor;
		}

		/// <summary>A retained <c>MTL4PrimitiveAccelerationStructureDescriptor</c> of <paramref name="geometries"/>.</summary>
		internal nint MakeBottomLevelDescriptor( ReadOnlySpan<AccelerationGeometry> geometries, AccelerationBuildFlags flags, bool withBuffers )
		{
			if ( geometries.IsEmpty ) throw new ArgumentException( "A bottom level structure needs at least one geometry", nameof( geometries ) );

			Span<nint> made = geometries.Length <= 16 ? stackalloc nint[geometries.Length] : new nint[geometries.Length];
			var count = 0;
			var descriptor = ObjC.New( ObjC.Class( "MTL4PrimitiveAccelerationStructureDescriptor" ) );
			try
			{
				for ( ; count < geometries.Length; count++ ) made[count] = MakeGeometryDescriptor( geometries[count], withBuffers );

				fixed ( nint* items = made )
				{
					var array = ObjC.Send( ObjC.Class( "NSArray" ), Sel.arrayWithObjects_count_, (nint)items, made.Length );
					ObjC.Send( descriptor, Sel.setGeometryDescriptors_, array );
				}

				ObjC.Send( descriptor, Sel.setUsage_, Usage( flags ) );
				return descriptor;
			}
			catch
			{
				ObjC.Release( descriptor );
				throw;
			}
			finally
			{
				// The array holds them now
				for ( int i = 0; i < count; i++ ) ObjC.Release( made[i] );
			}
		}

		/// <summary>A retained <c>MTL4InstanceAccelerationStructureDescriptor</c> of <paramref name="count"/> instances at <paramref name="address"/>.</summary>
		internal nint MakeTopLevelDescriptor( int count, ulong address, AccelerationBuildFlags flags )
		{
			var descriptor = ObjC.New( ObjC.Class( "MTL4InstanceAccelerationStructureDescriptor" ) );
			var stride = sizeof( MTLIndirectInstanceDescriptor );
			ObjC.Send( descriptor, Sel.setInstanceDescriptorBuffer_, new MTL4BufferRange( address, address == 0 ? 0 : (ulong)count * (ulong)stride ) );
			ObjC.Send( descriptor, Sel.setInstanceDescriptorStride_, stride );
			ObjC.Send( descriptor, Sel.setInstanceCount_, count );
			ObjC.Send( descriptor, Sel.setInstanceDescriptorType_, MTLAccelerationStructure.InstanceDescriptorTypeIndirect );
			ObjC.Send( descriptor, Sel.setInstanceTransformationMatrixLayout_, MTLAccelerationStructure.MatrixColumnMajor );
			ObjC.Send( descriptor, Sel.setUsage_, Usage( flags ) );
			return descriptor;
		}
	}

	public sealed unsafe partial class CommandList
	{
		/// <summary>
		/// Build the bottom level structure <paramref name="destination"/> from <paramref name="geometries"/>, or, with
		/// <paramref name="updateSource"/>, update that structure (built with <see cref="AccelerationBuildFlags.AllowUpdate"/>)
		/// into it after the geometry's vertices moved: <paramref name="destination"/> itself for in place. The geometry's
		/// buffers are read when the GPU gets to the build, so a barrier from whatever wrote them
		/// (<see cref="PipelineStage.AccelerationStructureBuild"/> as the destination stage) comes first. <paramref name="scratch"/>
		/// is memory of at least the build's (or update's) scratch size
		/// (<see cref="Device.GetAccelerationStructureSizes(ReadOnlySpan{AccelerationGeometry}, AccelerationBuildFlags)"/>) from
		/// <paramref name="scratchOffset"/>; nothing else uses it until the build is done.
		/// </summary>
		public void BuildAccelerationStructure( AccelerationStructureHandle destination, ReadOnlySpan<AccelerationGeometry> geometries, AccelerationBuildFlags flags, BufferHandle scratch, long scratchOffset = 0, AccelerationStructureHandle updateSource = default )
		{
			OutsideRendering();
			if ( device.Get( destination ).Type != AccelerationStructureType.BottomLevel ) throw new ArgumentException( "Geometry is built into a bottom level structure", nameof( destination ) );

			using var pool = new AutoreleasePool();
			var descriptor = device.MakeBottomLevelDescriptor( geometries, flags, withBuffers: true );
			try { EncodeAccelerationBuild( destination, descriptor, scratch, scratchOffset, updateSource ); }
			finally { ObjC.Release( descriptor ); }
		}

		/// <summary>
		/// Build the top level structure <paramref name="destination"/> from <paramref name="instances"/>, which are copied into
		/// the list's upload memory as it records, or update it (<paramref name="updateSource"/>, as
		/// <see cref="BuildAccelerationStructure(AccelerationStructureHandle, ReadOnlySpan{AccelerationGeometry}, AccelerationBuildFlags, BufferHandle, long, AccelerationStructureHandle)"/>)
		/// after instances moved: the same count of instances of the same structures, new transforms. The bottom level structures
		/// instanced must be built before, with a barrier between.
		/// </summary>
		public void BuildAccelerationStructure( AccelerationStructureHandle destination, ReadOnlySpan<AccelerationInstance> instances, AccelerationBuildFlags flags, BufferHandle scratch, long scratchOffset = 0, AccelerationStructureHandle updateSource = default )
		{
			OutsideRendering();
			if ( device.Get( destination ).Type != AccelerationStructureType.TopLevel ) throw new ArgumentException( "Instances are built into a top level structure", nameof( destination ) );

			// Metal's instances can't name nothing: an instance without a structure, or none at all, is one of the filler's that nothing hits
			var count = Math.Max( instances.Length, 1 );
			var stride = sizeof( MTLIndirectInstanceDescriptor );
			var allocation = AllocateUpload( count * stride, 16 );
			var written = MemoryMarshal.Cast<byte, MTLIndirectInstanceDescriptor>( allocation.Data );

			var filler = device.Get( device.FillerStructure ).ResourceId;
			for ( int i = 0; i < count; i++ )
			{
				if ( i >= instances.Length || !instances[i].Blas.IsValid )
				{
					written[i] = new MTLIndirectInstanceDescriptor { C0X = 1, C1Y = 1, C2Z = 1, AccelerationStructureId = filler };
					continue;
				}

				ref readonly var instance = ref instances[i];
				ref readonly var t = ref instance.Transform;
				if ( device.Get( instance.Blas ).Type != AccelerationStructureType.BottomLevel ) throw new ArgumentException( $"Instance {i} names a top level structure", nameof( instances ) );

				// Rows of three by four to the four columns of three Metal reads
				written[i] = new MTLIndirectInstanceDescriptor
				{
					C0X = t.M11, C0Y = t.M21, C0Z = t.M31,
					C1X = t.M12, C1Y = t.M22, C1Z = t.M32,
					C2X = t.M13, C2Y = t.M23, C2Z = t.M33,
					C3X = t.M14, C3Y = t.M24, C3Z = t.M34,
					Options = (uint)instance.Flags & 0xF,
					Mask = instance.Mask,
					UserId = instance.CustomIndex & 0xFFFFFF,
					AccelerationStructureId = device.Get( instance.Blas ).ResourceId,
				};
			}

			using var pool = new AutoreleasePool();
			var descriptor = device.MakeTopLevelDescriptor( count, allocation.Address, flags );
			try { EncodeAccelerationBuild( destination, descriptor, scratch, scratchOffset, updateSource ); }
			finally { ObjC.Release( descriptor ); }
		}

		void EncodeAccelerationBuild( AccelerationStructureHandle destination, nint descriptor, BufferHandle scratch, long scratchOffset, AccelerationStructureHandle updateSource )
		{
			ref var scratchRecord = ref device.Get( scratch );
			var left = scratchRecord.Size - scratchOffset;
			if ( scratchOffset < 0 || left <= 0 ) throw new ArgumentOutOfRangeException( nameof( scratchOffset ), $"Offset {scratchOffset} is outside buffer {scratchRecord.Name} of {scratchRecord.Size} bytes" );
			var range = new MTL4BufferRange( scratchRecord.GpuAddress + (ulong)scratchOffset, (ulong)left );

			// What wrote the geometry, and the structures instanced, before; what reads the result after
			var structure = ComputeEncoder();
			EncoderBarrier();

			if ( updateSource.IsValid )
			{
				var source = device.Get( updateSource ).Structure;
				ObjC.SendRefit( structure, Sel.refitAccelerationStructure_descriptor_destination_scratchBuffer_, source, descriptor, updateSource == destination ? 0 : device.Get( destination ).Structure, range );
			}
			else
			{
				ObjC.SendBuild( structure, Sel.buildAccelerationStructure_descriptor_scratchBuffer_, device.Get( destination ).Structure, descriptor, range );
			}

			EncoderBarrier();
		}

		/// <summary>
		/// Copy <paramref name="source"/> into <paramref name="destination"/>, a structure of at least its size, or with
		/// <paramref name="compact"/> as a structure of the size <see cref="WriteCompactedSize"/> measured. Compacting needs
		/// <see cref="AccelerationBuildFlags.AllowCompaction"/> on the build.
		/// </summary>
		public void CopyAccelerationStructure( AccelerationStructureHandle source, AccelerationStructureHandle destination, bool compact = false )
		{
			OutsideRendering();
			var from = device.Get( source ).Structure;
			var to = device.Get( destination ).Structure;

			var encoder = ComputeEncoder();
			EncoderBarrier();
			ObjC.Send( encoder, compact ? Sel.copyAndCompactAccelerationStructure_toAccelerationStructure_ : Sel.copyAccelerationStructure_toAccelerationStructure_, from, to );
			EncoderBarrier();
		}

		/// <summary>
		/// Write the size a built structure takes compacted, as a 64 bit integer, to <paramref name="destination"/> at
		/// <paramref name="offset"/>, for the CPU to read once the list is done and make a destination for
		/// <see cref="CopyAccelerationStructure"/> from.
		/// </summary>
		public void WriteCompactedSize( AccelerationStructureHandle source, BufferHandle destination, long offset = 0 )
		{
			OutsideRendering();
			var structure = device.Get( source ).Structure;
			ref var record = ref device.Get( destination );
			if ( offset < 0 || offset + sizeof( ulong ) > record.Size ) throw new ArgumentOutOfRangeException( nameof( offset ), $"Eight bytes at {offset} don't fit buffer {record.Name} of {record.Size} bytes" );

			var encoder = ComputeEncoder();
			EncoderBarrier();
			ObjC.SendWriteCompactedSize( encoder, Sel.writeCompactedAccelerationStructureSize_toBuffer_, structure, new MTL4BufferRange( record.GpuAddress + (ulong)offset, sizeof( ulong ) ) );
			EncoderBarrier();
		}
	}
}
