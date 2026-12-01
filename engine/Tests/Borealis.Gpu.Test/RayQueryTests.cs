#if BOREALIS_METAL
using Borealis.Gpu;
using System.Runtime.InteropServices;

namespace BorealisGpuTests;

/// <summary>
/// Acceleration structures and ray queries: a bottom level structure of one triangle, a top level structure of two instances of
/// it, bound to a compute shader (<see cref="RayQuerySpirv"/>) that traces eight rays along z at x = -1, -0.5 ... 2.5 and writes what
/// each hits. The triangle's corners are (-1,0,0), (1,0,0), (0,1,0), the first instance moves it to z = 3, the second 10 along x.
/// </summary>
[TestClass]
public class RayQueryTests : GpuTest
{
	const int Rays = 8;

	// The compute shader, GLSL compiled with `glslangValidator --target-env vulkan1.3 -V`:
	// #version 460
	// #extension GL_EXT_ray_query : require
	// layout(local_size_x = 8) in;
	// layout(set = 0, binding = 0) uniform accelerationStructureEXT tlas;
	// layout(set = 0, binding = 1) buffer Out { vec4 results[]; } out_;
	// void main() {
	//    uint i = gl_GlobalInvocationID.x;
	//    vec3 origin = vec3(float(i) * 0.5 - 1.0, 0.25, -5.0);
	//    rayQueryEXT rq;
	//    rayQueryInitializeEXT(rq, tlas, gl_RayFlagsNoneEXT, 0xFF, origin, 0.001, vec3(0, 0, 1), 100.0);
	//    while (rayQueryProceedEXT(rq)) { }
	//    uint t = rayQueryGetIntersectionTypeEXT(rq, true);
	//    vec4 a = vec4(float(t), -1.0, 0.0, 0.0);
	//    vec4 b = vec4(0.0);
	//    vec4 c = vec4(0.0);
	//    if (t != 0) {
	//       a.y = rayQueryGetIntersectionTEXT(rq, true);
	//       a.zw = rayQueryGetIntersectionBarycentricsEXT(rq, true);
	//       b = vec4(float(rayQueryGetIntersectionInstanceCustomIndexEXT(rq, true)),
	//                float(rayQueryGetIntersectionInstanceIdEXT(rq, true)),
	//                float(rayQueryGetIntersectionPrimitiveIndexEXT(rq, true)),
	//                float(rayQueryGetIntersectionGeometryIndexEXT(rq, true)));
	//       mat4x3 m = rayQueryGetIntersectionObjectToWorldEXT(rq, true);
	//       c = vec4(rayQueryGetIntersectionFrontFaceEXT(rq, true) ? 1.0 : 0.0, m[3]);
	//    }
	//    out_.results[i * 3 + 0] = a;
	//    out_.results[i * 3 + 1] = b;
	//    out_.results[i * 3 + 2] = c;
	// }
	const string RayQuerySpirv =
		"AwIjBwAGAQALAAgAfQAAAAAAAAARAAIAAQAAABEAAgB4EQAACgAGAFNQVl9LSFJfcmF5X3F1ZXJ5AAAACwAGAAEAAABHTFNMLnN0" +
		"ZC40NTAAAAAADgADAAAAAAABAAAADwAJAAUAAAAEAAAAbWFpbgAAAAALAAAAHwAAACIAAABpAAAAEAAGAAQAAAARAAAACAAAAAEA" +
		"AAABAAAAAwADAAIAAADMAQAABAAGAEdMX0VYVF9yYXlfcXVlcnkAAAAABQAEAAQAAABtYWluAAAAAAUAAwAIAAAAaQAAAAUACAAL" +
		"AAAAZ2xfR2xvYmFsSW52b2NhdGlvbklEAAAABQAEABMAAABvcmlnaW4AAAUAAwAfAAAAcnEAAAUABAAiAAAAdGxhcwAAAAAFAAMA" +
		"MQAAAHQAAAAFAAMAOAAAAGEAAAAFAAMAPQAAAGIAAAAFAAMAPwAAAGMAAAAFAAMAWwAAAG0AAAAFAAMAZwAAAE91dAAGAAUAZwAA" +
		"AAAAAAByZXN1bHRzAAUABABpAAAAb3V0XwAAAABHAAQACwAAAAsAAAAcAAAARwAEACIAAAAhAAAAAAAAAEcABAAiAAAAIgAAAAAA" +
		"AABHAAQAZgAAAAYAAAAQAAAARwADAGcAAAACAAAASAAFAGcAAAAAAAAAIwAAAAAAAABHAAQAaQAAACEAAAABAAAARwAEAGkAAAAi" +
		"AAAAAAAAABMAAgACAAAAIQADAAMAAAACAAAAFQAEAAYAAAAgAAAAAAAAACAABAAHAAAABwAAAAYAAAAXAAQACQAAAAYAAAADAAAA" +
		"IAAEAAoAAAABAAAACQAAADsABAAKAAAACwAAAAEAAAArAAQABgAAAAwAAAAAAAAAIAAEAA0AAAABAAAABgAAABYAAwAQAAAAIAAA" +
		"ABcABAARAAAAEAAAAAMAAAAgAAQAEgAAAAcAAAARAAAAKwAEABAAAAAWAAAAAAAAPysABAAQAAAAGAAAAAAAgD8rAAQAEAAAABoA" +
		"AAAAAIA+KwAEABAAAAAbAAAAAACgwHgRAgAdAAAAIAAEAB4AAAAGAAAAHQAAADsABAAeAAAAHwAAAAYAAADdFAIAIAAAACAABAAh" +
		"AAAAAAAAACAAAAA7AAQAIQAAACIAAAAAAAAAKwAEAAYAAAAkAAAA/wAAACsABAAQAAAAJgAAAG8SgzorAAQAEAAAACcAAAAAAAAA" +
		"LAAGABEAAAAoAAAAJwAAACcAAAAYAAAAKwAEABAAAAApAAAAAADIQhQAAgAvAAAAKQADAC8AAAAyAAAAFQAEADMAAAAgAAAAAQAA" +
		"ACsABAAzAAAANAAAAAEAAAAXAAQANgAAABAAAAAEAAAAIAAEADcAAAAHAAAANgAAACsABAAQAAAAOwAAAAAAgL8sAAcANgAAAD4A" +
		"AAAnAAAAJwAAACcAAAAnAAAAKwAEAAYAAABFAAAAAQAAACAABABGAAAABwAAABAAAAAXAAQASAAAABAAAAACAAAAKwAEAAYAAABK" +
		"AAAAAgAAACsABAAGAAAATQAAAAMAAAAYAAQAWQAAABEAAAAEAAAAIAAEAFoAAAAHAAAAWQAAACsABAAzAAAAXwAAAAMAAAAdAAMA" +
		"ZgAAADYAAAAeAAMAZwAAAGYAAAAgAAQAaAAAAAwAAABnAAAAOwAEAGgAAABpAAAADAAAACsABAAzAAAAagAAAAAAAAAgAAQAbwAA" +
		"AAwAAAA2AAAAKwAEAAYAAAB7AAAACAAAACwABgAJAAAAfAAAAHsAAABFAAAARQAAADYABQACAAAABAAAAAAAAAADAAAA+AACAAUA" +
		"AAA7AAQABwAAAAgAAAAHAAAAOwAEABIAAAATAAAABwAAADsABAAHAAAAMQAAAAcAAAA7AAQANwAAADgAAAAHAAAAOwAEADcAAAA9" +
		"AAAABwAAADsABAA3AAAAPwAAAAcAAAA7AAQAWgAAAFsAAAAHAAAAQQAFAA0AAAAOAAAACwAAAAwAAAA9AAQABgAAAA8AAAAOAAAA" +
		"PgADAAgAAAAPAAAAPQAEAAYAAAAUAAAACAAAAHAABAAQAAAAFQAAABQAAACFAAUAEAAAABcAAAAVAAAAFgAAAIMABQAQAAAAGQAA" +
		"ABcAAAAYAAAAUAAGABEAAAAcAAAAGQAAABoAAAAbAAAAPgADABMAAAAcAAAAPQAEACAAAAAjAAAAIgAAAD0ABAARAAAAJQAAABMA" +
		"AAB5EQkAHwAAACMAAAAMAAAAJAAAACUAAAAmAAAAKAAAACkAAAD5AAIAKgAAAPgAAgAqAAAA9gAEACwAAAAtAAAAAAAAAPkAAgAu" +
		"AAAA+AACAC4AAAB9EQQALwAAADAAAAAfAAAA+gAEADAAAAArAAAALAAAAPgAAgArAAAA+QACAC0AAAD4AAIALQAAAPkAAgAqAAAA" +
		"+AACACwAAAB/EQUABgAAADUAAAAfAAAANAAAAD4AAwAxAAAANQAAAD0ABAAGAAAAOQAAADEAAABwAAQAEAAAADoAAAA5AAAAUAAH" +
		"ADYAAAA8AAAAOgAAADsAAAAnAAAAJwAAAD4AAwA4AAAAPAAAAD4AAwA9AAAAPgAAAD4AAwA/AAAAPgAAAD0ABAAGAAAAQAAAADEA" +
		"AACrAAUALwAAAEEAAABAAAAADAAAAPcAAwBDAAAAAAAAAPoABABBAAAAQgAAAEMAAAD4AAIAQgAAAIIXBQAQAAAARAAAAB8AAAA0" +
		"AAAAQQAFAEYAAABHAAAAOAAAAEUAAAA+AAMARwAAAEQAAACIFwUASAAAAEkAAAAfAAAANAAAAEEABQBGAAAASwAAADgAAABKAAAA" +
		"UQAFABAAAABMAAAASQAAAAAAAAA+AAMASwAAAEwAAABBAAUARgAAAE4AAAA4AAAATQAAAFEABQAQAAAATwAAAEkAAAABAAAAPgAD" +
		"AE4AAABPAAAAgxcFADMAAABQAAAAHwAAADQAAABvAAQAEAAAAFEAAABQAAAAhBcFADMAAABSAAAAHwAAADQAAABvAAQAEAAAAFMA" +
		"AABSAAAAhxcFADMAAABUAAAAHwAAADQAAABvAAQAEAAAAFUAAABUAAAAhhcFADMAAABWAAAAHwAAADQAAABvAAQAEAAAAFcAAABW" +
		"AAAAUAAHADYAAABYAAAAUQAAAFMAAABVAAAAVwAAAD4AAwA9AAAAWAAAAI8XBQBZAAAAXAAAAB8AAAA0AAAAPgADAFsAAABcAAAA" +
		"iRcFAC8AAABdAAAAHwAAADQAAACpAAYAEAAAAF4AAABdAAAAGAAAACcAAABBAAUAEgAAAGAAAABbAAAAXwAAAD0ABAARAAAAYQAA" +
		"AGAAAABRAAUAEAAAAGIAAABhAAAAAAAAAFEABQAQAAAAYwAAAGEAAAABAAAAUQAFABAAAABkAAAAYQAAAAIAAABQAAcANgAAAGUA" +
		"AABeAAAAYgAAAGMAAABkAAAAPgADAD8AAABlAAAA+QACAEMAAAD4AAIAQwAAAD0ABAAGAAAAawAAAAgAAACEAAUABgAAAGwAAABr" +
		"AAAATQAAAIAABQAGAAAAbQAAAGwAAAAMAAAAPQAEADYAAABuAAAAOAAAAEEABgBvAAAAcAAAAGkAAABqAAAAbQAAAD4AAwBwAAAA" +
		"bgAAAD0ABAAGAAAAcQAAAAgAAACEAAUABgAAAHIAAABxAAAATQAAAIAABQAGAAAAcwAAAHIAAABFAAAAPQAEADYAAAB0AAAAPQAA" +
		"AEEABgBvAAAAdQAAAGkAAABqAAAAcwAAAD4AAwB1AAAAdAAAAD0ABAAGAAAAdgAAAAgAAACEAAUABgAAAHcAAAB2AAAATQAAAIAA" +
		"BQAGAAAAeAAAAHcAAABKAAAAPQAEADYAAAB5AAAAPwAAAEEABgBvAAAAegAAAGkAAABqAAAAeAAAAD4AAwB6AAAAeQAAAP0AAQA4" +
		"AAEA";

	// A second compute shader that starts a query with a different set of ray flags per invocation and writes back the flags it reads:
	// #version 460
	// #extension GL_EXT_ray_query : require
	// #extension GL_EXT_ray_flags_primitive_culling : require
	// layout(local_size_x = 8) in;
	// layout(set = 0, binding = 0) uniform accelerationStructureEXT tlas;
	// layout(set = 0, binding = 1) buffer Out { uint flags[]; } out_;
	// void main() {
	//    uint i = gl_GlobalInvocationID.x;
	//    uint f = (i & 1u) == 0u ? (gl_RayFlagsTerminateOnFirstHitEXT | gl_RayFlagsCullBackFacingTrianglesEXT | gl_RayFlagsCullNoOpaqueEXT)
	//                            : (gl_RayFlagsOpaqueEXT | gl_RayFlagsSkipAABBEXT | gl_RayFlagsCullFrontFacingTrianglesEXT);
	//    if (i >= 6u) f = gl_RayFlagsNoneEXT;
	//    rayQueryEXT rq;
	//    rayQueryInitializeEXT(rq, tlas, f, 0xFF, vec3(0.0, 0.25, -5.0), 0.001, vec3(0, 0, 1), 100.0);
	//    while (rayQueryProceedEXT(rq)) { }
	//    out_.flags[i] = rayQueryGetRayFlagsEXT(rq);
	// }
	const string RayFlagsSpirv =
		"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";

	// Per ray three float4s: (hit type, t, barycentric uv), (custom index, instance, primitive, geometry), (front, translation)
	const int Floats = Rays * 12;

	BindingLayoutHandle layout;
	PipelineHandle pipeline;
	BufferHandle results, readback;

	[TestInitialize]
	public void Prepare()
	{
		if ( !Device.Capabilities.RayQuery ) Assert.Inconclusive( "This GPU can't ray trace from every stage" );

		layout = Device.CreateBindingLayout( [
			new BindingSlot( 0, BindingType.AccelerationStructure, ShaderStages.Compute ),
			new BindingSlot( 1, BindingType.StorageBuffer, ShaderStages.Compute ),
		] );

		pipeline = Device.CreateComputePipeline( new ComputePipelineInfo { Shader = Device.CreateShader( Convert.FromBase64String( RayQuerySpirv ), "ray query" ), Sets = [layout], Name = "Ray query" } );

		results = Device.CreateBuffer( new BufferInfo { Size = Floats * sizeof( float ), Usage = BufferUsage.Storage, Name = "Ray results" } );
		readback = Device.CreateBuffer( new BufferInfo { Size = Floats * sizeof( float ), Memory = MemoryLocation.Readback, Name = "Ray readback" } );
	}

	BufferHandle Upload( ReadOnlySpan<float> values, string name ) => Upload( MemoryMarshal.AsBytes( values ), name );

	BufferHandle Upload( ReadOnlySpan<byte> bytes, string name )
	{
		var buffer = Device.CreateBuffer( new BufferInfo { Size = bytes.Length, Usage = BufferUsage.Storage, Memory = MemoryLocation.Upload, Name = name } );
		bytes.CopyTo( Device.Map( buffer ) );
		return buffer;
	}

	BufferHandle Scratch( long size ) => Device.CreateBuffer( new BufferInfo { Size = size, Usage = BufferUsage.Storage, Name = "Acceleration scratch" } );

	static void Built( CommandList list ) => list.Barrier( PipelineStage.AccelerationStructureBuild, MemoryAccess.AccelerationStructureWrite, PipelineStage.AccelerationStructureBuild | PipelineStage.ComputeShader, MemoryAccess.AccelerationStructureRead );

	AccelerationGeometry Triangle( BufferHandle vertices, BufferHandle indices ) => new()
	{
		Type = AccelerationGeometryType.Triangles,
		Opaque = true,
		PrimitiveCount = 1,
		Vertices = vertices,
		VertexStride = 12,
		VertexCount = 4,
		VertexFormat = AccelerationVertexFormat.Float3,
		Indices = indices,
		IndexType = AccelerationIndexType.UInt32,
	};

	AccelerationInstance[] Instances( AccelerationStructureHandle blas ) =>
	[
		AccelerationInstance.Of( blas, new AccelerationTransform { M11 = 1, M22 = 1, M33 = 1, M34 = 3 }, customIndex: 7 ),
		AccelerationInstance.Of( blas, new AccelerationTransform { M11 = 1, M22 = 1, M33 = 1, M14 = 10, M34 = 3 }, customIndex: 9 ),
	];

	AccelerationStructureHandle Make( AccelerationStructureType type, AccelerationStructureSizes sizes, string name ) =>
		Device.CreateAccelerationStructure( new AccelerationStructureInfo { Type = type, Size = sizes.Size, Name = name } );

	/// <summary>Trace the rays through <paramref name="tlas"/>, in a list that has already built what it needs.</summary>
	float[] Trace( AccelerationStructureHandle tlas, Action<CommandList> before = null, PipelineHandle? shader = null )
	{
		var list = Device.BeginCommandList( QueueType.Graphics, "Trace" );
		before?.Invoke( list );
		list.SetPipeline( shader ?? pipeline );
		list.SetBindings( 0, layout, [Binding.TopLevel( 0, tlas ), Binding.Storage( 1, results )] );
		list.Dispatch( 1 );
		list.Barrier( PipelineStage.ComputeShader, MemoryAccess.ShaderWrite, PipelineStage.Transfer, MemoryAccess.TransferRead );
		list.CopyBuffer( results, 0, readback, 0, Floats * sizeof( float ) );
		list.Barrier( PipelineStage.Transfer, MemoryAccess.TransferWrite, PipelineStage.Host, MemoryAccess.HostRead );
		Device.Wait( Device.Submit( list ) );
		return MemoryMarshal.Cast<byte, float>( Device.Map( readback ) ).ToArray();
	}

	/// <summary>Whether ray <paramref name="ray"/> hit at the right depth, from the first instance.</summary>
	static void ExpectHits( float[] values, params int[] hits )
	{
		for ( int ray = 0; ray < Rays; ray++ )
		{
			var type = values[ray * 12];
			if ( !hits.Contains( ray ) )
			{
				Assert.AreEqual( 0f, type, $"ray {ray} (x = {ray * 0.5f - 1}) should miss" );
				continue;
			}

			Assert.AreEqual( 1f, type, $"ray {ray} (x = {ray * 0.5f - 1}) should hit a triangle" );
			Assert.AreEqual( 8f, values[ray * 12 + 1], 0.001f, $"ray {ray}'s distance: from z = -5 to the triangle at z = 3" );
			Assert.AreEqual( 7f, values[ray * 12 + 4], $"ray {ray}'s instance custom index" );
			Assert.AreEqual( 0f, values[ray * 12 + 5], $"ray {ray}'s instance" );
			Assert.AreEqual( 3f, values[ray * 12 + 11], 0.001f, $"ray {ray}'s instance translation in z" );
		}
	}

	[TestMethod]
	public void RaysHitTrianglesThroughATopLevelStructure()
	{
		var vertices = Upload( [0f, 0, 0, -1, 0, 0, 1, 0, 0, 0, 1, 0], "Triangle vertices" );
		var indices = Upload( MemoryMarshal.AsBytes<uint>( [1, 2, 3] ), "Triangle indices" );
		AccelerationGeometry[] geometry = [Triangle( vertices, indices )];

		var blasSizes = Device.GetAccelerationStructureSizes( geometry );
		var blas = Make( AccelerationStructureType.BottomLevel, blasSizes, "Triangle" );
		var instances = Instances( blas );
		var tlasSizes = Device.GetAccelerationStructureSizes( instances.Length );
		var tlas = Make( AccelerationStructureType.TopLevel, tlasSizes, "Scene" );
		Assert.IsTrue( blasSizes.Size > 0 && tlasSizes.Size > 0 );

		var blasScratch = Scratch( blasSizes.BuildScratchSize );
		var tlasScratch = Scratch( tlasSizes.BuildScratchSize );
		var values = Trace( tlas, list =>
		{
			list.BuildAccelerationStructure( blas, geometry, AccelerationBuildFlags.None, blasScratch );
			Built( list );
			list.BuildAccelerationStructure( tlas, instances, AccelerationBuildFlags.None, tlasScratch );
			Built( list );
		} );

		// The rays at x = -0.5, 0 and 0.5 are inside the triangle at y = 0.25, those at -1, 1 and beyond aren't
		ExpectHits( values, 1, 2, 3 );
	}

	[TestMethod]
	public void CompactedAndUpdatedStructuresStillTraceRight()
	{
		var vertexData = new float[] { 0, 0, 0, -1, 0, 0, 1, 0, 0, 0, 1, 0 };
		var vertices = Upload( vertexData, "Triangle vertices" );
		var indices = Upload( MemoryMarshal.AsBytes<uint>( [1, 2, 3] ), "Triangle indices" );
		AccelerationGeometry[] geometry = [Triangle( vertices, indices )];
		const AccelerationBuildFlags flags = AccelerationBuildFlags.AllowUpdate | AccelerationBuildFlags.AllowCompaction;

		var blasSizes = Device.GetAccelerationStructureSizes( geometry, flags );
		var blas = Make( AccelerationStructureType.BottomLevel, blasSizes, "Triangle" );
		var blasScratch = Scratch( Math.Max( blasSizes.BuildScratchSize, blasSizes.UpdateScratchSize ) );
		var sizeBuffer = Device.CreateBuffer( new BufferInfo { Size = 8, Memory = MemoryLocation.Readback, Name = "Compacted size" } );

		var list = Device.BeginCommandList( QueueType.Graphics, "Build and measure" );
		list.BuildAccelerationStructure( blas, geometry, flags, blasScratch );
		Built( list );
		list.WriteCompactedSize( blas, sizeBuffer );
		list.Barrier( PipelineStage.AccelerationStructureBuild, MemoryAccess.AccelerationStructureWrite, PipelineStage.Host, MemoryAccess.HostRead );
		Device.Wait( Device.Submit( list ) );

		var compactedSize = (long)MemoryMarshal.Read<ulong>( Device.Map( sizeBuffer ) );
		Assert.IsTrue( compactedSize > 0 && compactedSize <= blasSizes.Size, $"{compactedSize} bytes compacted of {blasSizes.Size}" );
		var compacted = Device.CreateAccelerationStructure( new AccelerationStructureInfo { Type = AccelerationStructureType.BottomLevel, Size = compactedSize, Name = "Compacted triangle" } );

		var instances = Instances( compacted );
		var tlasSizes = Device.GetAccelerationStructureSizes( instances.Length, AccelerationBuildFlags.AllowUpdate );
		var tlas = Make( AccelerationStructureType.TopLevel, tlasSizes, "Scene" );
		var tlasScratch = Scratch( Math.Max( tlasSizes.BuildScratchSize, tlasSizes.UpdateScratchSize ) );

		var values = Trace( tlas, l =>
		{
			l.CopyAccelerationStructure( blas, compacted, compact: true );
			Built( l );
			l.BuildAccelerationStructure( tlas, instances, AccelerationBuildFlags.AllowUpdate, tlasScratch );
			Built( l );
		} );
		ExpectHits( values, 1, 2, 3 );

		// Move the triangle one along x, in the original structure, and the instances of it in a new top level structure
		for ( int i = 0; i < 4; i++ ) vertexData[i * 3] += 1;
		vertexData.CopyTo( MemoryMarshal.Cast<byte, float>( Device.Map( vertices ) ) );
		var updated = Make( AccelerationStructureType.TopLevel, tlasSizes, "Updated scene" );
		var original = Instances( blas );
		values = Trace( updated, l =>
		{
			l.BuildAccelerationStructure( blas, geometry, flags, blasScratch, updateSource: blas );
			Built( l );
			l.BuildAccelerationStructure( updated, original, AccelerationBuildFlags.AllowUpdate, tlasScratch );
			Built( l );
		} );

		// Now the triangle spans x from 0.25 to 1.75 at y = 0.25: the rays at 0.5, 1 and 1.5
		ExpectHits( values, 3, 4, 5 );
	}

	/// <summary>
	/// The flags a ray query was started with read back as they went in. Metal keeps them only as the intersection parameters
	/// they became, so SPIRV-Cross (patched, SpirvCross.rayflags.patch) turns those back into flags.
	/// </summary>
	[TestMethod]
	public void RayQueryReadsBackTheFlagsItStartedWith()
	{
		var vertices = Upload( [0f, 0, 0, -1, 0, 0, 1, 0, 0, 0, 1, 0], "Triangle vertices" );
		var indices = Upload( MemoryMarshal.AsBytes<uint>( [1, 2, 3] ), "Triangle indices" );
		AccelerationGeometry[] geometry = [Triangle( vertices, indices )];
		var blasSizes = Device.GetAccelerationStructureSizes( geometry );
		var blas = Make( AccelerationStructureType.BottomLevel, blasSizes, "Triangle" );
		var instances = Instances( blas );
		var tlasSizes = Device.GetAccelerationStructureSizes( instances.Length );
		var tlas = Make( AccelerationStructureType.TopLevel, tlasSizes, "Scene" );
		var blasScratch = Scratch( blasSizes.BuildScratchSize );
		var tlasScratch = Scratch( tlasSizes.BuildScratchSize );
		var flags = Device.CreateComputePipeline( new ComputePipelineInfo { Shader = Device.CreateShader( Convert.FromBase64String( RayFlagsSpirv ), "ray flags" ), Sets = [layout], Name = "Ray flags" } );

		var values = Trace( tlas, list =>
		{
			list.BuildAccelerationStructure( blas, geometry, AccelerationBuildFlags.None, blasScratch );
			Built( list );
			list.BuildAccelerationStructure( tlas, instances, AccelerationBuildFlags.None, tlasScratch );
			Built( list );
		}, flags );

		// Even rays: terminate on first hit (4), cull back faces (16), cull non-opaque (128). Odd: opaque (1), cull front faces (32), skip AABBs (512).
		// The last two: none.
		var read = MemoryMarshal.Cast<float, uint>( values.AsSpan( 0, Rays ) ).ToArray();
		CollectionAssert.AreEqual( new uint[] { 148, 545, 148, 545, 148, 545, 0, 0 }, read );
	}

	[TestMethod]
	public void InstancesWithoutAStructureAreNeverHit()
	{
		var tlas = Make( AccelerationStructureType.TopLevel, Device.GetAccelerationStructureSizes( 2 ), "Empty scene" );
		var scratch = Scratch( Device.GetAccelerationStructureSizes( 2 ).BuildScratchSize );
		var values = Trace( tlas, list =>
		{
			list.BuildAccelerationStructure( tlas, new AccelerationInstance[2], AccelerationBuildFlags.None, scratch );
			Built( list );
		} );

		ExpectHits( values );
	}

	[TestMethod]
	public void ABottomLevelStructureCantBeBound()
	{
		var blas = Make( AccelerationStructureType.BottomLevel, new AccelerationStructureSizes( 256, 16, 16 ), "Triangle" );
		Assert.ThrowsException<ArgumentException>( () => Device.CreateBindingSet( layout, [Binding.TopLevel( 0, blas ), Binding.Storage( 1, results )] ) );
	}
}
#endif
