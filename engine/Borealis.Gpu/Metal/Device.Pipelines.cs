using System.IO;
using Borealis.Gpu.Metal;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Security.Cryptography;
using System.Threading;

namespace Borealis.Gpu
{
	/// <summary>Which parts of a graphics pipeline to make ahead: Metal has no pipeline libraries, so these only select what is warmed.</summary>
	[Flags]
	public enum PipelineParts
	{
		/// <summary>Nothing.</summary>
		None = 0,

		/// <summary>The vertex input.</summary>
		VertexInput = 1,

		/// <summary>Pre-rasterization shaders.</summary>
		PreRasterization = 2,

		/// <summary>The fragment shader.</summary>
		FragmentShader = 4,

		/// <summary>The fragment output.</summary>
		FragmentOutput = 8,

		/// <summary>Every part.</summary>
		All = 15,
	}

	/// <summary>The part manifest's progress: always zero here, there are no pipeline parts.</summary>
	public readonly record struct PartManifestStats( int Loaded, int Queued, int Dropped, int Recorded );

	/// <summary>Pipelines made on the builder threads (<see cref="Device.DeferredPipelines"/>).</summary>
	public readonly record struct DeferredPipelineStats( int Made, int Pending, int Failed, double AverageMs, double MaxMs, double AverageFrames, long SkippedDraws, long FramesWithSkips );

	/// <summary>Pipeline library figures: always zero here.</summary>
	public readonly record struct PipelineLibraryStats( int Parts, double PartMs, int Links, double LinkMs, int Optimised, double OptimiseMs, int Pending );

	/// <summary>Guessed parts made and used: always zero here.</summary>
	public readonly record struct PartGuessStats( int Made, int Used )
	{
		/// <summary>Guesses made and never used.</summary>
		public int Wasted => Made - Used;
	}

	public sealed unsafe partial class Device
	{
		// A pipeline state made for a key (every field of the info that is baked into it), kept for the device's life so a pipeline
		// made again, or warmed ahead, is a lookup. The cache owns one reference; each record takes another
		sealed class MadeState
		{
			public nint Pipeline;
			public nint Primitive;
			public bool NeedsBufferSizes;
			public int DynamicOffsets;
			public MTLSize Threads;
			public Exception Failed;
			public bool Ready;
		}

		readonly Dictionary<UInt128, MadeState> madeStates = new();

		// Libraries by what they were made from (MSL key, constants, math mode), and functions' libraries kept for the device's life
		readonly ConcurrentDictionary<(UInt128 Shader, string Entry, int Stage, UInt128 Map, UInt128 Constants), nint> libraries = new();
		readonly object libraryLock = new();

		int pipelinesMade, computeMade;
		long pipelineTicks, computeTicks;

		/// <summary>Whether the device started from saved pipeline cache data: Metal keeps its own, so never.</summary>
		public bool PipelineCacheLoaded => false;

		/// <summary>The pipeline cache's file: none, the shaders' translations are kept beside <see cref="DeviceOptions.PipelineCacheFolder"/> instead.</summary>
		public string PipelineCachePath => null;

		/// <summary>Pipelines made so far and the milliseconds spent making them.</summary>
		public (int Made, double Ms) PipelineCreation => (Volatile.Read( ref pipelinesMade ), Volatile.Read( ref pipelineTicks ) * 1000.0 / Stopwatch.Frequency);

		/// <summary>The compute pipelines among <see cref="PipelineCreation"/>, and the milliseconds spent making them.</summary>
		public (int Made, double Ms) ComputePipelineCreation => (Volatile.Read( ref computeMade ), Volatile.Read( ref computeTicks ) * 1000.0 / Stopwatch.Frequency);

		/// <summary>Pipelines made whole instead of linked: there are no links.</summary>
		public (int Made, double Ms) WholeAtOnceCreation => (0, 0);

		/// <summary>Pipeline library figures: none.</summary>
		public PipelineLibraryStats PipelineLibraryCreation => default;

		/// <summary>Guessed parts: none.</summary>
		public PartGuessStats PartGuesses => default;

		/// <summary>Nothing to save: Metal's own cache is the system's.</summary>
		public bool SavePipelineCache() => false;

		/// <summary>The pipeline cache's contents: none.</summary>
		public byte[] GetPipelineCacheData() => [];

		/// <summary>Whether optimised links are all made: there are none.</summary>
		public bool WaitForOptimisedPipelines( TimeSpan timeout ) => true;

		/// <summary>Make pipeline parts ahead: there are no parts, so nothing.</summary>
		public void QueuePipelineParts( in GraphicsPipelineInfo info, PipelineParts parts = PipelineParts.All, bool speculative = false, int order = int.MaxValue ) { }

		/// <summary>Make pipeline parts now: there are no parts, so nothing.</summary>
		public void PreparePipelineParts( in GraphicsPipelineInfo info, PipelineParts parts = PipelineParts.All ) { }

		/// <summary>The part manifest's progress: none kept.</summary>
		public PartManifestStats PartManifest => default;

		/// <summary>Whether the device keeps a part manifest: never.</summary>
		public bool PartManifestEnabled => false;

		/// <summary>Whether a shader's parts were recorded by an earlier run: never.</summary>
		public bool PartsRecorded( ShaderHandle shader ) => false;

		//
		// Making pipelines
		//

		/// <summary>
		/// Whether a graphics pipeline's draws are skipped while builder threads make it (<see cref="GraphicsPipelineInfo.SkipUntilReady"/>).
		/// </summary>
		public bool SkipDrawsUntilReady { get; set; } = !Environment.GetCommandLineArgs().Contains( "-no-skip-draws", StringComparer.OrdinalIgnoreCase )
			&& Environment.GetEnvironmentVariable( "BOREALIS_SKIP_DRAWS" ) != "0";

		/// <summary>Whether a pipeline is made: false while a builder thread still is making it.</summary>
		public bool IsReady( PipelineHandle pipeline ) => Volatile.Read( ref Get( pipeline ).Pipeline ) != 0;

		int deferredMade, deferredFailed;
		long deferredTicks, deferredMaxTicks, deferredFrames;
		long skippedDraws, framesWithSkips;
		long lastSkipFrame = -1;

		/// <summary>Pipelines made on the builder threads, how many wait, how long they took and the draws skipped for them.</summary>
		public DeferredPipelineStats DeferredPipelines
		{
			get
			{
				int pending;
				lock ( buildQueue ) pending = buildQueue.Count + buildingDeferred;
				var made = Volatile.Read( ref deferredMade );
				var ms = Interlocked.Read( ref deferredTicks ) * 1000.0 / Stopwatch.Frequency;
				return new DeferredPipelineStats( made, pending, Volatile.Read( ref deferredFailed ), made > 0 ? ms / made : 0,
					Interlocked.Read( ref deferredMaxTicks ) * 1000.0 / Stopwatch.Frequency,
					made > 0 ? Interlocked.Read( ref deferredFrames ) / (double)made : 0,
					Interlocked.Read( ref skippedDraws ), Interlocked.Read( ref framesWithSkips ) );
			}
		}

		internal void CountSkippedDraw()
		{
			Interlocked.Increment( ref skippedDraws );
			var frame = (long)FrameNumber;
			if ( Interlocked.Exchange( ref lastSkipFrame, frame ) != frame ) Interlocked.Increment( ref framesWithSkips );
		}

		/// <summary>
		/// Create a graphics pipeline. With <see cref="GraphicsPipelineInfo.SkipUntilReady"/> (and <see cref="SkipDrawsUntilReady"/>)
		/// it comes back at once and a builder thread makes it: draws with it are skipped until <see cref="IsReady"/>.
		/// </summary>
		public PipelineHandle CreateGraphicsPipeline( in GraphicsPipelineInfo info )
		{
			CheckSets( info.Sets );
			if ( info.MeshShader.IsValid && !Capabilities.MeshShaders ) throw new InvalidOperationException( $"{info.Name}: the device has no mesh shaders" );
			if ( info.SkipUntilReady && SkipDrawsUntilReady )
			{
				var key = GraphicsKey( info );
				lock ( madeStates )
				{
					if ( !(madeStates.TryGetValue( key, out var existing ) && existing.Ready && existing.Failed is null) ) return Defer( info );
				}
			}

			var started = Stopwatch.GetTimestamp();
			var made = MakeGraphics( info );
			Interlocked.Add( ref pipelineTicks, Stopwatch.GetTimestamp() - started );
			Interlocked.Increment( ref pipelinesMade );
			return AddGraphics( info, made, pending: false );
		}

		PipelineHandle AddGraphics( in GraphicsPipelineInfo info, MadeState made, bool pending )
		{
			var (index, generation) = Pipelines.Add( new PipelineRecord
			{
				Pipeline = pending ? 0 : ObjC.Retain( made.Pipeline ),
				BindPoint = BindPointGraphics,
				RenderState = RenderStateBits.Pack( info ),
				Primitive = MtlFormats.Primitive( info.Topology ),
				Wireframe = info.Wireframe,
				DepthClamp = info.DepthClamp,
				NeedsBufferSizes = made?.NeedsBufferSizes ?? false,
				DynamicOffsetCount = made?.DynamicOffsets ?? 0,
				Pending = pending,
				Name = info.Name,
			} );

			return new PipelineHandle( index, generation );
		}

		/// <summary>
		/// Create a compute pipeline.
		/// </summary>
		public PipelineHandle CreateComputePipeline( in ComputePipelineInfo info )
		{
			CheckSets( info.Sets );
			var started = Stopwatch.GetTimestamp();
			var made = MakeCompute( info );
			Interlocked.Add( ref computeTicks, Stopwatch.GetTimestamp() - started );
			Interlocked.Increment( ref computeMade );
			Interlocked.Add( ref pipelineTicks, Stopwatch.GetTimestamp() - started );
			Interlocked.Increment( ref pipelinesMade );

			var (index, generation) = Pipelines.Add( new PipelineRecord
			{
				Pipeline = ObjC.Retain( made.Pipeline ),
				BindPoint = BindPointCompute,
				Threads = made.Threads,
				NeedsBufferSizes = made.NeedsBufferSizes,
				DynamicOffsetCount = made.DynamicOffsets,
				Name = info.Name,
			} );

			return new PipelineHandle( index, generation );
		}

		void ReleasePipeline( in PipelineRecord record ) => ObjC.Release( record.Pipeline );

		static void CheckSets( BindingLayoutHandle[] sets )
		{
			if ( sets is { Length: > ShaderAbi.BindlessSet } ) throw new ArgumentException( $"Sets 0 to {ShaderAbi.BindlessSet - 1} are the pipeline's; set {ShaderAbi.BindlessSet} is the bindless table" );
		}

		// The slots of a pipeline's caller sets, a missing set as an empty one
		BindingSlot[][] SlotsOf( BindingLayoutHandle[] sets )
		{
			var slots = new BindingSlot[ShaderAbi.BindlessSet][];
			for ( int s = 0; s < slots.Length; s++ )
			{
				if ( sets is null || s >= sets.Length || !sets[s].IsValid ) slots[s] = [];
				else
				{
					var record = Get( sets[s] );
					if ( record.Slots is null ) throw new ArgumentException( $"binding layout {sets[s].Index} was destroyed" );
					slots[s] = record.Slots;
				}
			}

			return slots;
		}

		//
		// Keys: a pipeline state is found by everything that is baked into it
		//

		UInt128 ShaderHash( ShaderHandle shader ) => shader.IsValid ? Shaders.Get( shader.Index, shader.Generation ).Hash : 0;

		static void Add( BinaryWriter w, SpecializationConstant[] constants )
		{
			w.Write( constants?.Length ?? 0 );
			if ( constants is null ) return;
			foreach ( var c in constants )
			{
				w.Write( c.Id );
				w.Write( c.Value );
			}
		}

		static UInt128 Finish( MemoryStream stream )
		{
			Span<byte> digest = stackalloc byte[32];
			SHA256.HashData( stream.GetBuffer().AsSpan( 0, (int)stream.Length ), digest );
			return new UInt128( BinaryPrimitives.ReadUInt64LittleEndian( digest ), BinaryPrimitives.ReadUInt64LittleEndian( digest[8..] ) );
		}

		UInt128 GraphicsKey( in GraphicsPipelineInfo info )
		{
			using var stream = new MemoryStream();
			using var w = new BinaryWriter( stream );
			w.Write( 1 );
			var hash = ShaderHash( info.VertexShader );
			w.Write( (ulong)hash ); w.Write( (ulong)(hash >> 64) );
			w.Write( info.VertexEntry ?? "" );
			Add( w, info.VertexConstants );
			hash = ShaderHash( info.FragmentShader );
			w.Write( (ulong)hash ); w.Write( (ulong)(hash >> 64) );
			w.Write( info.FragmentEntry ?? "" );
			Add( w, info.FragmentConstants );
			var map = MslBindingMap.Create( SlotsOf( info.Sets ) );
			w.Write( (ulong)map.Signature ); w.Write( (ulong)(map.Signature >> 64) );
			w.Write( info.VertexBuffers?.Length ?? 0 );
			foreach ( var b in info.VertexBuffers ?? [] ) { w.Write( b.Stride ); w.Write( (int)b.StepRate ); }
			w.Write( info.Attributes?.Length ?? 0 );
			foreach ( var a in info.Attributes ?? [] ) { w.Write( a.Location ); w.Write( a.Buffer ); w.Write( (int)a.Format ); w.Write( a.Offset ); }
			w.Write( (int)MtlFormats.TopologyClass( info.Topology ) );
			w.Write( info.Blend?.Length ?? 0 );
			foreach ( var b in info.Blend ?? [] ) { w.Write( b.Enable ); w.Write( (int)b.SourceColor ); w.Write( (int)b.DestinationColor ); w.Write( (int)b.ColorOp ); w.Write( (int)b.SourceAlpha ); w.Write( (int)b.DestinationAlpha ); w.Write( (int)b.AlphaOp ); w.Write( b.WriteMask ); }
			w.Write( info.AlphaToCoverage );
			w.Write( info.ColorFormats?.Length ?? 0 );
			foreach ( var f in info.ColorFormats ?? [] ) w.Write( (int)f );
			w.Write( (int)info.DepthFormat );
			w.Write( Math.Max( info.Samples, 1 ) );
			w.Flush();
			return Finish( stream );
		}

		UInt128 ComputeKey( in ComputePipelineInfo info )
		{
			using var stream = new MemoryStream();
			using var w = new BinaryWriter( stream );
			w.Write( 2 );
			var hash = ShaderHash( info.Shader );
			w.Write( (ulong)hash ); w.Write( (ulong)(hash >> 64) );
			w.Write( info.Entry ?? "" );
			Add( w, info.Constants );
			var map = MslBindingMap.Create( SlotsOf( info.Sets ) );
			w.Write( (ulong)map.Signature ); w.Write( (ulong)(map.Signature >> 64) );
			w.Flush();
			return Finish( stream );
		}

		//
		// Translation and compilation
		//

		// The function a stage runs: its SPIR-V translated, the MSL compiled into a library (cached), the entry point taken with
		// the stage's specialization constants as function constants. Retained.
		nint MakeFunction( ShaderHandle shader, string entry, MslStage stage, SpecializationConstant[] constants, MslBindingMap map, string pipeline, out MslUnit unit, bool dropDepth = false )
		{
			byte[] spirv;
			UInt128 hash;
			lock ( shaderLock )
			{
				if ( !Shaders.IsAlive( shader.Index, shader.Generation ) ) throw new InvalidOperationException( $"its shader module {shader.Index} was destroyed before the pipeline was made; destroy a pipeline before its shaders" );
				ref var record = ref Shaders.Get( shader.Index, shader.Generation );
				spirv = record.Spirv;
				hash = record.Hash;
			}

			unit = translator.Translate( spirv, hash, entry, stage, map );

			// Metal wants a depth attachment format for a shader that writes depth; Vulkan lets a pass without one discard the write
			if ( dropDepth && stage == MslStage.Fragment && unit.Source.Contains( "[[depth(", StringComparison.Ordinal ) )
				unit = new MslUnit { Source = DropDepthWrites( unit.Source ), EntryName = unit.EntryName, LocalSize = unit.LocalSize, NeedsBufferSizes = unit.NeedsBufferSizes, Constants = unit.Constants };
			else dropDepth = false;

			var library = LibraryOf( hash, entry ?? "main", stage, map.Signature, unit, pipeline, dropDepth );

			using var pool = new AutoreleasePool();
			var name = ObjC.NSString( unit.EntryName );
			nint function;
			nint error = 0;
			if ( unit.Constants is { Length: > 0 } declared )
			{
				var values = ObjC.New( ObjC.Class( "MTLFunctionConstantValues" ) );
				foreach ( var (id, index, type) in declared )
				{
					// One the pipeline gives no value keeps the shader's own default
					var value = 0u;
					var given = false;
					foreach ( var c in constants ?? [] )
					{
						if ( c.Id != id ) continue;
						value = c.Value;
						given = true;
						break;
					}

					if ( !given ) continue;

					var data = value;
					var dataType = type switch { MslConstantType.Bool => MTLDataType.Bool, MslConstantType.Int => MTLDataType.Int, MslConstantType.UInt => MTLDataType.UInt, _ => MTLDataType.Float };
					if ( type == MslConstantType.Bool ) data = value != 0 ? 1u : 0u;
					ObjC.Send( values, Sel.setConstantValue_type_atIndex_, (nint)(&data), dataType, (nint)index );
				}

				function = ObjC.Send( library, Sel.newFunctionWithName_constantValues_error_, name, values, (nint)(&error) );
				ObjC.Release( values );
			}
			else function = ObjC.Send( library, Sel.newFunctionWithName_, name );

			if ( function == 0 ) throw new GpuException( $"{pipeline}: Metal has no function {unit.EntryName} in the translated {stage} shader: {ObjC.Describe( error )}" );
			return function;
		}

		// The library of a translated shader: made once per translation, kept for the device's life (a library holds what its
		// functions were compiled from)
		nint LibraryOf( UInt128 shader, string entry, MslStage stage, UInt128 map, MslUnit unit, string pipeline, bool dropDepth )
		{
			var key = (shader, entry, (int)stage, map, (fastMath ? (UInt128)1 : 0) | (dropDepth ? (UInt128)2 : 0));
			if ( libraries.TryGetValue( key, out var made ) ) return made;

			lock ( libraryLock )
			{
				if ( libraries.TryGetValue( key, out made ) ) return made;
				using var pool = new AutoreleasePool();

				var options = ObjC.New( ObjC.Class( "MTLCompileOptions" ) );
				ObjC.Send( options, Sel.setLanguageVersion_, MTLLibrary.LanguageVersion3_2 );
				ObjC.Send( options, Sel.setMathMode_, fastMath ? MTLLibrary.MathFast : MTLLibrary.MathSafe );
				nint error = 0;
				var library = ObjC.Send( Mtl, Sel.newLibraryWithSource_options_error_, ObjC.NSString( unit.Source ), options, (nint)(&error) );
				ObjC.Release( options );
				if ( library == 0 ) throw new GpuException( $"{pipeline}: Metal couldn't compile the translated {stage} shader: {ObjC.Describe( error )}" );
				libraries[key] = library;
				return library;
			}
		}

		// The output member and the stores to it, as SPIRV-Cross writes them: one statement a line
		static string DropDepthWrites( string source )
		{
			var kept = new List<string>();
			foreach ( var line in source.Split( '\n' ) )
			{
				if ( line.Contains( "[[depth(", StringComparison.Ordinal ) || line.Contains( ".gl_FragDepth =", StringComparison.Ordinal ) ) continue;
				kept.Add( line );
			}

			return string.Join( '\n', kept );
		}

		MadeState MakeGraphics( in GraphicsPipelineInfo info )
		{
			var key = GraphicsKey( info );
			MadeState state;
			lock ( madeStates )
			{
				if ( madeStates.TryGetValue( key, out state ) )
				{
					if ( state.Ready )
					{
						if ( state.Failed is not null ) throw state.Failed;
						return state;
					}
				}
				else madeStates[key] = state = new MadeState();
			}

			// Whoever finds it unmade makes it; another thread asking for the same meanwhile makes it too, and the first to finish keeps it
			try
			{
				var made = BuildGraphics( info );
				lock ( madeStates )
				{
					if ( state.Ready ) ObjC.Release( made.Pipeline );
					else
					{
						state.Pipeline = made.Pipeline;
						state.Primitive = made.Primitive;
						state.NeedsBufferSizes = made.NeedsBufferSizes;
						state.DynamicOffsets = made.DynamicOffsets;
						state.Ready = true;
					}
				}

				return state;
			}
			catch ( Exception e ) when ( e is GpuException or ArgumentException )
			{
				lock ( madeStates )
				{
					if ( !state.Ready ) state.Failed = e;
					state.Ready = true;
				}

				throw;
			}
		}

		MadeState BuildGraphics( in GraphicsPipelineInfo info )
		{
			if ( !info.VertexShader.IsValid && !info.MeshShader.IsValid ) throw new ArgumentException( $"{info.Name}: a graphics pipeline needs a vertex shader" );
			var name = info.Name ?? "pipeline";
			var map = MslBindingMap.Create( SlotsOf( info.Sets ) );
			var vertex = MakeFunction( info.VertexShader, info.VertexEntry, MslStage.Vertex, info.VertexConstants, map, name, out var vertexUnit );
			nint fragment = 0;
			var needsSizes = vertexUnit.NeedsBufferSizes;
			try
			{
				if ( info.FragmentShader.IsValid )
				{
					fragment = MakeFunction( info.FragmentShader, info.FragmentEntry, MslStage.Fragment, info.FragmentConstants, map, name, out var fragmentUnit, info.DepthFormat == Format.Unknown );
					needsSizes |= fragmentUnit.NeedsBufferSizes;
				}

				using var pool = new AutoreleasePool();
				var descriptor = ObjC.New( ObjC.Class( "MTLRenderPipelineDescriptor" ) );
				try
				{
					SetLabel( descriptor, name );
					ObjC.Send( descriptor, Sel.setVertexFunction_, vertex );
					ObjC.Send( descriptor, Sel.setFragmentFunction_, fragment );
					ObjC.Send( descriptor, Sel.setRasterSampleCount_, Math.Max( info.Samples, 1 ) );
					ObjC.Send( descriptor, Sel.setAlphaToCoverageEnabled_, info.AlphaToCoverage ? 1 : 0 );
					ObjC.Send( descriptor, Sel.setInputPrimitiveTopology_, MtlFormats.TopologyClass( info.Topology ) );

					var colors = ObjC.Send( descriptor, Sel.colorAttachments );
					for ( int i = 0; i < (info.ColorFormats?.Length ?? 0); i++ )
					{
						var attachment = ObjC.Send( colors, Sel.objectAtIndexedSubscript_, i );
						ObjC.Send( attachment, Sel.setPixelFormat_, MtlFormats.Pixel( info.ColorFormats[i] ) );
						var blend = info.Blend is not null && i < info.Blend.Length ? info.Blend[i] : default;
						ObjC.Send( attachment, Sel.setWriteMask_, MtlFormats.WriteMask( blend ) );
						if ( !blend.Enable ) continue;
						ObjC.Send( attachment, Sel.setBlendingEnabled_, 1 );
						ObjC.Send( attachment, Sel.setSourceRGBBlendFactor_, MtlFormats.Blend( blend.SourceColor ) );
						ObjC.Send( attachment, Sel.setDestinationRGBBlendFactor_, MtlFormats.Blend( blend.DestinationColor ) );
						ObjC.Send( attachment, Sel.setRgbBlendOperation_, MtlFormats.BlendOperation( blend.ColorOp ) );
						ObjC.Send( attachment, Sel.setSourceAlphaBlendFactor_, MtlFormats.Blend( blend.SourceAlpha ) );
						ObjC.Send( attachment, Sel.setDestinationAlphaBlendFactor_, MtlFormats.Blend( blend.DestinationAlpha ) );
						ObjC.Send( attachment, Sel.setAlphaBlendOperation_, MtlFormats.BlendOperation( blend.AlphaOp ) );
					}

					if ( info.DepthFormat != Format.Unknown )
					{
						var depth = MtlFormats.Pixel( info.DepthFormat );
						ObjC.Send( descriptor, Sel.setDepthAttachmentPixelFormat_, depth );
						if ( info.DepthFormat.HasStencil() ) ObjC.Send( descriptor, Sel.setStencilAttachmentPixelFormat_, depth );
					}

					if ( info.Attributes is { Length: > 0 } )
					{
						var vertexDescriptor = ObjC.Send( descriptor, Sel.vertexDescriptor );
						var attributes = ObjC.Send( vertexDescriptor, Sel.attributes );
						var layouts = ObjC.Send( vertexDescriptor, Sel.layouts );
						foreach ( var a in info.Attributes )
						{
							var attribute = ObjC.Send( attributes, Sel.objectAtIndexedSubscript_, a.Location );
							ObjC.Send( attribute, Sel.setFormat_, MtlFormats.Vertex( a.Format ) );
							ObjC.Send( attribute, Sel.setOffset_, a.Offset );
							ObjC.Send( attribute, Sel.setBufferIndex_, MetalAbi.VertexBufferIndex( a.Buffer ) );
						}

						for ( int b = 0; b < (info.VertexBuffers?.Length ?? 0); b++ )
						{
							// Metal refuses a buffer layout no attribute reads
							var read = false;
							foreach ( var a in info.Attributes ) read |= a.Buffer == b;
							if ( !read ) continue;
							var layout = ObjC.Send( layouts, Sel.objectAtIndexedSubscript_, MetalAbi.VertexBufferIndex( b ) );
							var buffer = info.VertexBuffers[b];

							// A stream of stride 0 is one value for every vertex or instance, which Metal calls a constant step
							ObjC.Send( layout, Sel.setStride_, Math.Max( buffer.Stride, 1 ) );
							ObjC.Send( layout, Sel.setStepFunction_, buffer.Stride == 0 ? MTLVertex.StepConstant : buffer.StepRate == VertexStepRate.Instance ? MTLVertex.StepPerInstance : MTLVertex.StepPerVertex );
							ObjC.Send( layout, Sel.setStepRate_, buffer.Stride == 0 ? 0 : 1 );
						}
					}

					nint error = 0;
					var pipeline = ObjC.Send( Mtl, Sel.newRenderPipelineStateWithDescriptor_error_, descriptor, (nint)(&error) );
					if ( pipeline == 0 ) throw new GpuException( $"{name}: Metal couldn't make the render pipeline: {ObjC.Describe( error )}" );
					return new MadeState { Pipeline = pipeline, Primitive = MtlFormats.Primitive( info.Topology ), NeedsBufferSizes = needsSizes, DynamicOffsets = map.DynamicBufferCount };
				}
				finally
				{
					ObjC.Release( descriptor );
				}
			}
			finally
			{
				ObjC.Release( vertex );
				ObjC.Release( fragment );
			}
		}

		MadeState MakeCompute( in ComputePipelineInfo info )
		{
			var key = ComputeKey( info );
			lock ( madeStates )
			{
				if ( madeStates.TryGetValue( key, out var existing ) && existing.Ready )
				{
					if ( existing.Failed is not null ) throw existing.Failed;
					return existing;
				}
			}

			var name = info.Name ?? "compute pipeline";
			MadeState state;
			try
			{
				var map = MslBindingMap.Create( SlotsOf( info.Sets ) );
				var function = MakeFunction( info.Shader, info.Entry, MslStage.Compute, info.Constants, map, name, out var unit );
				try
				{
					using var pool = new AutoreleasePool();
					nint error = 0;
					var pipeline = ObjC.Send( Mtl, Sel.newComputePipelineStateWithFunction_error_, function, (nint)(&error) );
					if ( pipeline == 0 ) throw new GpuException( $"{name}: Metal couldn't make the compute pipeline: {ObjC.Describe( error )}" );
					state = new MadeState
					{
						Pipeline = pipeline,
						NeedsBufferSizes = unit.NeedsBufferSizes,
						DynamicOffsets = map.DynamicBufferCount,
						Threads = new MTLSize { Width = (nint)Math.Max( unit.LocalSize.X, 1 ), Height = (nint)Math.Max( unit.LocalSize.Y, 1 ), Depth = (nint)Math.Max( unit.LocalSize.Z, 1 ) },
						Ready = true,
					};
				}
				finally
				{
					ObjC.Release( function );
				}
			}
			catch ( Exception e ) when ( e is GpuException or ArgumentException )
			{
				lock ( madeStates ) madeStates[key] = new MadeState { Failed = e, Ready = true };
				throw;
			}

			lock ( madeStates )
			{
				if ( madeStates.TryGetValue( key, out var existing ) && existing.Ready && existing.Failed is null )
				{
					ObjC.Release( state.Pipeline );
					return existing;
				}

				madeStates[key] = state;
				return state;
			}
		}

		void DestroyCaches()
		{
			lock ( madeStates )
			{
				foreach ( var state in madeStates.Values ) ObjC.Release( state.Pipeline );
				madeStates.Clear();
			}

			foreach ( var library in libraries.Values ) ObjC.Release( library );
			libraries.Clear();
			DestroyDepthStencilStates();
			builtin?.Dispose();
			builtin = null;
		}

		BuiltinPipelines builtin;
		readonly object builtinLock = new();

		/// <summary>The device's built-in pipelines (blits, the depth region clear), made on first use.</summary>
		internal BuiltinPipelines Builtin
		{
			get
			{
				if ( builtin is { } made ) return made;
				lock ( builtinLock ) return builtin ??= new BuiltinPipelines( this );
			}
		}

		//
		// Builder threads: pipelines draws wait for, and pipelines made ahead
		//

		readonly Queue<(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Frame, long Requested)> buildQueue = new();
		readonly Queue<(GraphicsPipelineInfo Graphics, ComputePipelineInfo Compute, bool IsCompute, string Line)> prepareQueue = new();
		readonly HashSet<UInt128> computeQueued = new();
		Thread[] builders;
		int building, buildingDeferred, buildingAhead;
		bool stopBuilding;
		bool holdBuilders;
		bool buildersYield;

		internal bool HoldBuilders
		{
			get => holdBuilders;
			set
			{
				lock ( buildQueue )
				{
					holdBuilders = value;
					Monitor.PulseAll( buildQueue );
				}
			}
		}

		internal Action<bool> BuilderTook { get; set; }

		/// <summary>Whether the builder threads run at below normal priority, while frames are being watched.</summary>
		public bool BuildersYield
		{
			get => Volatile.Read( ref buildersYield );
			set
			{
				if ( Volatile.Read( ref buildersYield ) == value ) return;
				lock ( buildQueue )
				{
					if ( buildersYield == value ) return;
					buildersYield = value;
					if ( builders is null || stopBuilding ) return;
					foreach ( var builder in builders ) builder.Priority = BuilderPriority;
					Monitor.PulseAll( buildQueue );
				}
			}
		}

		ThreadPriority BuilderPriority => buildersYield ? ThreadPriority.BelowNormal : ThreadPriority.Normal;

		internal ThreadPriority[] BuilderPriorities
		{
			get
			{
				lock ( buildQueue ) return builders is null ? [] : Array.ConvertAll( builders, b => b.Priority );
			}
		}

		internal void StartBuildersNow()
		{
			lock ( buildQueue ) StartBuilders();
		}

		// Under the build queue's lock
		void StartBuilders()
		{
			if ( builders is not null ) return;
			builders = new Thread[int.TryParse( Environment.GetEnvironmentVariable( "BOREALIS_BUILDERS" ), out var count ) && count > 0 ? count : Math.Clamp( Environment.ProcessorCount - 2, 2, 12 )];
			for ( int i = 0; i < builders.Length; i++ )
			{
				builders[i] = new Thread( Build ) { IsBackground = true, Name = $"Borealis.Gpu pipeline builder {i}", Priority = BuilderPriority };
				builders[i].Start();
			}
		}

		PipelineHandle Defer( in GraphicsPipelineInfo info )
		{
			var handle = AddGraphics( info, null, pending: true );
			lock ( buildQueue )
			{
				buildQueue.Enqueue( (handle, info, FrameNumber, Stopwatch.GetTimestamp()) );
				StartBuilders();
				Monitor.Pulse( buildQueue );
			}

			return handle;
		}

		void Build()
		{
			while ( true )
			{
				(PipelineHandle Handle, GraphicsPipelineInfo Info, ulong Frame, long Requested) job = default;
				(GraphicsPipelineInfo Graphics, ComputePipelineInfo Compute, bool IsCompute, string Line) prepare = default;
				bool isJob;
				lock ( buildQueue )
				{
					// What is made ahead never takes the last builders: a draw's pipeline asked for meanwhile starts at once
					while ( (holdBuilders || buildQueue.Count == 0 && (prepareQueue.Count == 0 || buildingAhead >= Math.Max( builders.Length - 2, 1 ))) && !stopBuilding ) Monitor.Wait( buildQueue );
					if ( stopBuilding ) return;
					isJob = buildQueue.TryDequeue( out job );
					BuilderTook?.Invoke( isJob );
					if ( !isJob ) prepare = prepareQueue.Dequeue();
					building++;
					if ( isJob ) buildingDeferred++;
					else buildingAhead++;
				}

				try
				{
					if ( isJob ) MakeDeferred( job.Handle, job.Info, job.Frame, job.Requested );
					else if ( prepare.IsCompute ) MakeCompute( prepare.Compute );
					else MakeGraphics( prepare.Graphics );
				}
				catch ( Exception e ) when ( e is GpuException or InvalidOperationException or ArgumentException )
				{
					// A pipeline that fails stays unready and its draws skipped, so it's reported here, once. A pipeline destroyed
					// while it was made (its shaders with it, at shutdown) is no failure: nothing draws it
					if ( isJob && Pipelines.IsAlive( job.Handle.Index, job.Handle.Generation ) )
					{
						Interlocked.Increment( ref deferredFailed );
						message?.Invoke( new DeviceMessage( MessageSeverity.Error, "Borealis.Gpu.PipelineFailed", $"{job.Info.Name}: {e.Message}; its draws are skipped" ) );
					}
				}
				finally
				{
					lock ( buildQueue )
					{
						building--;
						if ( isJob ) buildingDeferred--;
						else
						{
							buildingAhead--;
							if ( prepare.IsCompute && prepare.Line is not null ) computeQueuedPending--;
						}

						Monitor.PulseAll( buildQueue );
					}
				}
			}
		}

		int computeQueuedPending;

		void MakeDeferred( PipelineHandle handle, in GraphicsPipelineInfo info, ulong frame, long requested )
		{
			if ( !Pipelines.IsAlive( handle.Index, handle.Generation ) ) return;
			var started = Stopwatch.GetTimestamp();
			var made = MakeGraphics( info );
			var elapsed = Stopwatch.GetTimestamp();
			Interlocked.Add( ref pipelineTicks, elapsed - started );
			Interlocked.Increment( ref pipelinesMade );

			bool alive;
			lock ( pipelineLock )
			{
				alive = Pipelines.IsAlive( handle.Index, handle.Generation );
				if ( alive )
				{
					ref var record = ref Pipelines.Get( handle.Index, handle.Generation );
					record.Primitive = MtlFormats.Primitive( info.Topology );
					record.NeedsBufferSizes = made.NeedsBufferSizes;
					record.DynamicOffsetCount = made.DynamicOffsets;
					record.Pending = false;
					Volatile.Write( ref record.Pipeline, ObjC.Retain( made.Pipeline ) );
				}
			}

			if ( !alive ) return;
			var ticks = elapsed - requested;
			Interlocked.Increment( ref deferredMade );
			Interlocked.Add( ref deferredTicks, ticks );
			Interlocked.Add( ref deferredFrames, (long)(FrameNumber - frame) );
			long max;
			while ( ticks > (max = Interlocked.Read( ref deferredMaxTicks )) && Interlocked.CompareExchange( ref deferredMaxTicks, ticks, max ) != max ) { }
		}

		/// <summary>
		/// Make a compute pipeline ahead on the builder threads, so a later <see cref="CreateComputePipeline"/> with the same
		/// info is a lookup. False when it was queued or made already.
		/// </summary>
		public bool QueueComputePipeline( in ComputePipelineInfo info )
		{
			var key = ComputeKey( info );
			lock ( madeStates )
			{
				if ( madeStates.ContainsKey( key ) ) return false;
			}

			lock ( buildQueue )
			{
				if ( stopBuilding || !computeQueued.Add( key ) ) return false;
				computeQueuedPending++;
				prepareQueue.Enqueue( (default, info, true, "compute") );
				StartBuilders();
				Monitor.Pulse( buildQueue );
			}

			return true;
		}

		/// <summary>Compute pipelines queued ahead that aren't made yet.</summary>
		public int ComputePipelinesQueued
		{
			get
			{
				lock ( buildQueue ) return computeQueuedPending;
			}
		}

		/// <summary>
		/// Make a graphics pipeline ahead on the builder threads, so a later <see cref="CreateGraphicsPipeline"/> with the same
		/// info is a lookup.
		/// </summary>
		public void WarmGraphicsPipeline( in GraphicsPipelineInfo info )
		{
			lock ( buildQueue )
			{
				if ( stopBuilding ) return;
				prepareQueue.Enqueue( (info, default, false, null) );
				StartBuilders();
				Monitor.Pulse( buildQueue );
			}
		}

		/// <summary>Wait until the builder threads have made everything queued, or <paramref name="timeout"/> passes: false then.</summary>
		public bool WaitForPendingPipelines( TimeSpan timeout )
		{
			var deadline = Environment.TickCount64 + (long)timeout.TotalMilliseconds;
			lock ( buildQueue )
			{
				while ( buildQueue.Count + prepareQueue.Count + building > 0 )
				{
					var left = deadline - Environment.TickCount64;
					if ( left <= 0 ) return false;
					Monitor.Wait( buildQueue, (int)Math.Min( left, int.MaxValue ) );
				}
			}

			return true;
		}

		void StopBuilding()
		{
			Thread[] stopping;
			lock ( buildQueue )
			{
				stopBuilding = true;
				stopping = builders;
				Monitor.PulseAll( buildQueue );
			}

			if ( stopping is null ) return;
			foreach ( var builder in stopping ) builder.Join();
		}
	}
}
