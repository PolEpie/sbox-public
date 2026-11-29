using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.IO;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Threading;

namespace Borealis.Gpu.Metal;

/// <summary>Shader stage a translation is made for.</summary>
internal enum MslStage { Vertex, Fragment, Compute }

/// <summary>Scalar type of a specialization constant, as the Metal function constant is declared.</summary>
internal enum MslConstantType { Bool, Int, UInt, Float }

/// <summary>One translated stage: its MSL and what a pipeline needs to use it.</summary>
internal sealed class MslUnit
{
	/// <summary>MSL source text.</summary>
	public string Source;

	/// <summary>Cleansed entry point name, the name <c>newFunctionWithName:</c> takes.</summary>
	public string EntryName;

	/// <summary>Compute local size; zero for other stages.</summary>
	public (uint X, uint Y, uint Z) LocalSize;

	/// <summary>True when the shader reads buffer sizes (<c>OpArrayLength</c>); bind them at <see cref="MetalAbi.BufferSizesIndex"/>.</summary>
	public bool NeedsBufferSizes;

	/// <summary>
	/// Specialization constants. <c>Id</c> is the SpecId the app names; <c>Index</c> is the <c>[[function_constant(Index)]]</c>
	/// in the MSL, which differs from <c>Id</c> when the SpecId is above 65535.
	/// </summary>
	public (uint Id, uint Index, MslConstantType Type)[] Constants;
}

/// <summary>
/// A pipeline's descriptor sets as the translator sees them: sets 0..3 from the caller, 4 and 5 fixed (<see cref="MetalAbi"/>).
/// </summary>
internal sealed class MslBindingMap
{
	readonly BindingSlot[][] slots = new BindingSlot[6][];
	readonly int[][] firstIds = new int[6][];
	readonly int[] idCounts = new int[6];
	readonly int[][] dynamicIndices = new int[6][];

	MslBindingMap() { }

	/// <summary>Offsets a set can have: its dynamic slots take indices from this multiple of the set's number.</summary>
	public const int MaxDynamicPerSet = 16; // CommandList.MaxDynamicOffsets

	/// <summary>Count of <see cref="BindingType.UniformBufferDynamic"/> slots over all sets.</summary>
	public int DynamicBufferCount { get; private set; }

	/// <summary>Hash of every slot of every set, part of the translation key.</summary>
	public UInt128 Signature { get; private set; }

	/// <summary>Builds the map. Missing caller sets are empty; more than four caller sets throws.</summary>
	/// <param name="callerSets">Layouts of sets 0..3, each slot list in binding order or any order.</param>
	public static MslBindingMap Create( BindingSlot[][] callerSets )
	{
		callerSets ??= [];

		if ( callerSets.Length > 4 )
			throw new ArgumentException( "A pipeline takes at most four caller sets" );

		var map = new MslBindingMap();

		for ( var set = 0; set < 4; set++ )
		{
			var caller = set < callerSets.Length && callerSets[set] != null ? callerSets[set] : [];
			map.slots[set] = (BindingSlot[])caller.Clone();
			map.firstIds[set] = MetalAbi.AssignIds( map.slots[set], out map.idCounts[set] );
		}

		map.slots[4] = MetalAbi.BindlessSlots;
		map.firstIds[4] = MetalAbi.BindlessFirstIds( map.slots[4], out map.idCounts[4] );

		map.slots[5] = MetalAbi.ViewSetSlots;
		map.firstIds[5] = MetalAbi.AssignIds( map.slots[5], out map.idCounts[5] );

		// SPIRV-Cross adds a buffer-size pointer to a set that needs buffer sizes; it takes the id after the slots
		for ( var set = 0; set < 6; set++ )
			map.idCounts[set]++;

		var dynamicBase = 0;

		for ( var set = 0; set < 6; set++ )
		{
			var setSlots = map.slots[set];
			var indices = new int[setSlots.Length];

			for ( var i = 0; i < setSlots.Length; i++ )
			{
				if ( setSlots[i].Type != BindingType.UniformBufferDynamic )
				{
					indices[i] = -1;
					continue;
				}

				var ordinal = 0;

				for ( var j = 0; j < setSlots.Length; j++ )
				{
					if ( setSlots[j].Type == BindingType.UniformBufferDynamic && setSlots[j].Binding < setSlots[i].Binding )
						ordinal++;
				}

				// Each set has a range of its own, so what the caller bound in the other sets never moves it
				indices[i] = set * MaxDynamicPerSet + ordinal;
			}

			map.dynamicIndices[set] = indices;
			dynamicBase += indices.Count( index => index >= 0 );
		}

		map.DynamicBufferCount = dynamicBase;
		map.Signature = map.HashSlots();
		return map;
	}

	/// <summary>Slots of descriptor set <paramref name="set"/>.</summary>
	/// <param name="set">Descriptor set, 0..5.</param>
	public BindingSlot[] SlotsOf( int set ) => slots[set];

	/// <summary>First argument buffer id of each slot of <paramref name="set"/>, in slot order.</summary>
	/// <param name="set">Descriptor set, 0..5.</param>
	public int[] FirstIdsOf( int set ) => firstIds[set];

	/// <summary>Argument buffer ids <paramref name="set"/> takes.</summary>
	/// <param name="set">Descriptor set, 0..5.</param>
	public int IdCountOf( int set ) => idCounts[set];

	/// <summary>Argument buffer id of the buffer-size pointer of <paramref name="set"/>; the caller writes the address of the buffer-size buffer there.</summary>
	/// <param name="set">Descriptor set, 0..5.</param>
	public int BufferSizesIdOf( int set ) => idCounts[set] - 1;

	/// <summary>Offsets index of a dynamic slot, or -1 when the slot isn't dynamic.</summary>
	/// <param name="set">Descriptor set, 0..5.</param>
	/// <param name="slot">Index into <see cref="SlotsOf"/>.</param>
	internal int DynamicIndexOf( int set, int slot ) => dynamicIndices[set][slot];

	UInt128 HashSlots()
	{
		var values = new List<int>();

		for ( var set = 0; set < 6; set++ )
		{
			values.Add( set );
			values.Add( slots[set].Length );

			foreach ( var slot in slots[set] )
			{
				values.Add( slot.Binding );
				values.Add( (int)slot.Type );
				values.Add( (int)slot.Stages );
				values.Add( slot.Count );
			}
		}

		var digest = SHA256.HashData( MemoryMarshal.AsBytes( values.ToArray().AsSpan() ) );
		return BinaryPrimitives.ReadUInt128LittleEndian( digest.AsSpan( 0, 16 ) );
	}
}

/// <summary>
/// Translates SPIR-V to MSL with SPIRV-Cross, caching the results in memory and, when given a folder, on disk.
/// </summary>
internal sealed class MslTranslator
{
	/// <summary>Translation version: bump when the options, binding rules or output format change. Part of the key.</summary>
	public const int Version = 7;

	readonly string diskFolder;
	readonly ConcurrentDictionary<Key, MslUnit> units = new();
	int translations;

	/// <summary>Translator with the given cache folder; null keeps the cache in memory only.</summary>
	/// <param name="cacheFolder">Folder whose <c>msl</c> subfolder holds translations on disk.</param>
	public MslTranslator( string cacheFolder )
	{
		diskFolder = string.IsNullOrEmpty( cacheFolder ) ? null : Path.Combine( cacheFolder, "msl" );
	}

	/// <summary>Translations actually run, not cache hits.</summary>
	public int Translations => Volatile.Read( ref translations );

	/// <summary>Translates one stage of a module. Thread-safe.</summary>
	/// <param name="spirv">SPIR-V bytes.</param>
	/// <param name="spirvHash">Hash of <paramref name="spirv"/>; 0 computes one here.</param>
	/// <param name="entry">Entry point name; null or empty means <c>main</c>.</param>
	/// <param name="stage">Stage to translate for.</param>
	/// <param name="map">Descriptor sets the pipeline uses.</param>
	public MslUnit Translate( ReadOnlySpan<byte> spirv, UInt128 spirvHash, string entry, MslStage stage, MslBindingMap map )
	{
		ArgumentNullException.ThrowIfNull( map );

		if ( !SpirvCross.IsAvailable )
			throw new GpuException( "SPIRV-Cross (libspirv-cross-c-shared.dylib) wasn't found; the Metal device needs it to translate shaders" );

		entry = string.IsNullOrEmpty( entry ) ? "main" : entry;

		if ( spirvHash == UInt128.Zero )
			spirvHash = HashOf( spirv );

		var key = new Key( spirvHash, entry, stage, map.Signature, Version );

		if ( units.TryGetValue( key, out var known ) )
			return known;

		var path = diskFolder == null ? null : Path.Combine( diskFolder, $"{DiskKey( key ):x32}.metal" );
		var unit = path == null ? null : ReadDisk( path );

		if ( unit == null )
		{
			unit = Run( spirv, entry, stage, map );

			if ( path != null )
				WriteDisk( path, unit );
		}

		return units.GetOrAdd( key, unit );
	}

	/// <summary>Hash of a module: SHA256 truncated to 128 bits, read little-endian, 0 mapped to 1 (as the Vulkan shader hash).</summary>
	/// <param name="spirv">SPIR-V bytes.</param>
	public static UInt128 HashOf( ReadOnlySpan<byte> spirv )
	{
		var hash = BinaryPrimitives.ReadUInt128LittleEndian( SHA256.HashData( spirv ).AsSpan( 0, 16 ) );
		return hash == UInt128.Zero ? UInt128.One : hash;
	}

	unsafe MslUnit Run( ReadOnlySpan<byte> spirv, string entry, MslStage stage, MslBindingMap map )
	{
		Interlocked.Increment( ref translations );

		uint[] words;
		Dictionary<uint, uint> moved;

		try
		{
			words = SpirvPatch.Rewrite( spirv );
			SpirvPatch.RenameMslKeywords( words );
			moved = SpirvPatch.RemapSpecIds( words );
		}
		catch ( ArgumentException e )
		{
			throw new GpuException( $"{entry} ({stage}): {e.Message}" );
		}

		var session = new Session( entry, stage );
		var model = ModelOf( stage );
		var name = Encoding.UTF8.GetBytes( entry + "\0" );
		var unit = new MslUnit();

		nint ctx = 0, parsed = 0, compiler = 0, options = 0;

		try
		{
			if ( SpirvCross.ContextCreate( &ctx ) != SpirvCross.ResultSuccess )
				throw new GpuException( $"{entry} ({stage}): couldn't create a SPIRV-Cross context" );

			session.Context = ctx;

			fixed ( uint* p = words )
				session.Check( SpirvCross.ContextParseSpirv( ctx, p, (nuint)words.Length, &parsed ), "parse SPIR-V" );

			session.Check( SpirvCross.ContextCreateCompiler( ctx, SpirvCross.BackendMsl, parsed, SpirvCross.CaptureModeCopy, &compiler ), "create the MSL compiler" );

			fixed ( byte* n = name )
			{
				session.Check( SpirvCross.CompilerSetEntryPoint( compiler, n, model ), "set the entry point" );
				session.Check( SpirvCross.CompilerCreateOptions( compiler, &options ), "create the options" );

				session.Check( SpirvCross.OptionsSetUint( options, SpirvCross.OptionMslVersion, SpirvCross.MslVersion32 ), "set the MSL version" );
				session.Check( SpirvCross.OptionsSetUint( options, SpirvCross.OptionMslPlatform, SpirvCross.MslPlatformMacos ), "set the platform" );
				session.Check( SpirvCross.OptionsSetBool( options, SpirvCross.OptionMslArgumentBuffers, 1 ), "set argument buffers" );
				session.Check( SpirvCross.OptionsSetUint( options, SpirvCross.OptionMslArgumentBuffersTier, SpirvCross.MslArgumentBuffersTier2 ), "set the argument buffer tier" );
				session.Check( SpirvCross.OptionsSetBool( options, SpirvCross.OptionMslForceActiveArgumentBufferResources, 1 ), "set force-active resources" );
				session.Check( SpirvCross.OptionsSetBool( options, SpirvCross.OptionMslPadArgumentBufferResources, 1 ), "set argument buffer padding" );
				session.Check( SpirvCross.OptionsSetBool( options, SpirvCross.OptionFlipVertexY, 1 ), "set flip vertex Y" );
				session.Check( SpirvCross.OptionsSetUint( options, SpirvCross.OptionMslDynamicOffsetsBufferIndex, MetalAbi.DynamicOffsetsIndex ), "set the dynamic offsets index" );
				session.Check( SpirvCross.OptionsSetUint( options, SpirvCross.OptionMslBufferSizeBufferIndex, MetalAbi.BufferSizesIndex ), "set the buffer size index" );
				session.Check( SpirvCross.OptionsSetUint( options, SpirvCross.OptionMslSwizzleBufferIndex, MetalAbi.SwizzleBufferIndex ), "set the swizzle index" );
				session.Check( SpirvCross.CompilerInstallOptions( compiler, options ), "install the options" );

				for ( var set = 0; set < 6; set++ )
				{
					session.Check( SpirvCross.MslSetArgumentBufferDeviceAddressSpace( compiler, (uint)set, 1 ), "set device address space" );

					var argumentBuffer = new SpirvCross.MslResourceBinding2
					{
						Stage = model,
						DescSet = (uint)set,
						Binding = SpirvCross.MslArgumentBufferBinding,
						Count = 1,
						MslBuffer = (uint)set,
						BaseType = SpirvCross.PadBaseTypeBuffer,
					};

					session.Check( SpirvCross.MslAddResourceBinding2( compiler, &argumentBuffer ), $"bind argument buffer {set}" );

					var sizes = new SpirvCross.MslResourceBinding2
					{
						Stage = model,
						DescSet = (uint)set,
						Binding = SpirvCross.MslBufferSizeBufferBinding,
						Count = 1,
						MslBuffer = (uint)map.BufferSizesIdOf( set ),
						BaseType = SpirvCross.PadBaseTypeBuffer,
					};

					session.Check( SpirvCross.MslAddResourceBinding2( compiler, &sizes ), $"bind buffer sizes {set}" );

					var setSlots = map.SlotsOf( set );
					var firstIds = map.FirstIdsOf( set );

					for ( var i = 0; i < setSlots.Length; i++ )
					{
						var binding = new SpirvCross.MslResourceBinding2
						{
							Stage = model,
							DescSet = (uint)set,
							Binding = (uint)setSlots[i].Binding,
							Count = (uint)setSlots[i].Count,
							MslBuffer = (uint)firstIds[i],
							MslTexture = (uint)firstIds[i],
							MslSampler = (uint)firstIds[i],
							BaseType = setSlots[i].Type switch
							{
								BindingType.SampledTexture or BindingType.StorageTexture => SpirvCross.PadBaseTypeImage,
								BindingType.Sampler => SpirvCross.PadBaseTypeSampler,
								_ => SpirvCross.PadBaseTypeBuffer,
							},
						};

						session.Check( SpirvCross.MslAddResourceBinding2( compiler, &binding ), $"bind set {set} binding {setSlots[i].Binding}" );

						if ( setSlots[i].Type == BindingType.UniformBufferDynamic )
							session.Check( SpirvCross.MslAddDynamicBuffer( compiler, (uint)set, (uint)setSlots[i].Binding, (uint)map.DynamicIndexOf( set, i ) ), $"bind dynamic set {set} binding {setSlots[i].Binding}" );
					}
				}

				var push = new SpirvCross.MslResourceBinding2
				{
					Stage = model,
					DescSet = SpirvCross.MslPushConstantDescSet,
					Binding = SpirvCross.MslPushConstantBinding,
					Count = 1,
					MslBuffer = MetalAbi.PushConstantsIndex,
					BaseType = SpirvCross.PadBaseTypeBuffer,
				};

				session.Check( SpirvCross.MslAddResourceBinding2( compiler, &push ), "bind push constants" );

				byte* source = null;
				session.Check( SpirvCross.CompilerCompile( compiler, &source ), "compile to MSL" );

				if ( source == null )
					throw session.Fail( "compile to MSL (no source)" );

				var cleansed = SpirvCross.CompilerCleansedEntryName( compiler, n, model );

				if ( cleansed == null )
					throw session.Fail( "read the cleansed entry point name" );

				unit.Source = Marshal.PtrToStringUTF8( (nint)source ) ?? "";
				unit.EntryName = Marshal.PtrToStringUTF8( (nint)cleansed ) ?? "";
			}

			if ( stage == MslStage.Compute )
			{
				unit.LocalSize = (
					SpirvCross.CompilerExecutionModeArgument( compiler, SpirvCross.ExecutionModeLocalSize, 0 ),
					SpirvCross.CompilerExecutionModeArgument( compiler, SpirvCross.ExecutionModeLocalSize, 1 ),
					SpirvCross.CompilerExecutionModeArgument( compiler, SpirvCross.ExecutionModeLocalSize, 2 ) );
			}

			unit.NeedsBufferSizes = SpirvCross.MslNeedsBufferSizeBuffer( compiler ) != 0;
			unit.Constants = ReadConstants( session, compiler, moved );

			return unit;
		}
		finally
		{
			if ( ctx != 0 )
				SpirvCross.ContextDestroy( ctx );
		}
	}

	static unsafe (uint Id, uint Index, MslConstantType Type)[] ReadConstants( Session session, nint compiler, Dictionary<uint, uint> moved )
	{
		SpirvCross.SpecializationConstant* list = null;
		nuint count = 0;

		session.Check( SpirvCross.CompilerGetSpecializationConstants( compiler, &list, &count ), "list specialization constants" );

		var original = moved.ToDictionary( pair => pair.Value, pair => pair.Key );
		var result = new (uint Id, uint Index, MslConstantType Type)[(int)count];

		for ( var i = 0; i < result.Length; i++ )
		{
			var constant = SpirvCross.CompilerGetConstantHandle( compiler, list[i].Id );
			var type = SpirvCross.CompilerGetTypeHandle( compiler, SpirvCross.ConstantGetType( constant ) );
			var basetype = SpirvCross.TypeGetBasetype( type );

			var kind = basetype switch
			{
				SpirvCross.BaseTypeBool => MslConstantType.Bool,
				SpirvCross.BaseTypeInt8 or SpirvCross.BaseTypeInt16 or SpirvCross.BaseTypeInt32 or SpirvCross.BaseTypeInt64 => MslConstantType.Int,
				SpirvCross.BaseTypeUInt8 or SpirvCross.BaseTypeUInt16 or SpirvCross.BaseTypeUInt32 or SpirvCross.BaseTypeUInt64 => MslConstantType.UInt,
				SpirvCross.BaseTypeFp16 or SpirvCross.BaseTypeFp32 or SpirvCross.BaseTypeFp64 => MslConstantType.Float,
				_ => throw session.Fail( $"specialization constant {list[i].ConstantId} has an unsupported type ({basetype})" ),
			};

			result[i] = (original.GetValueOrDefault( list[i].ConstantId, list[i].ConstantId ), list[i].ConstantId, kind);
		}

		return result;
	}

	static int ModelOf( MslStage stage ) => stage switch
	{
		MslStage.Vertex => SpirvCross.ExecutionModelVertex,
		MslStage.Fragment => SpirvCross.ExecutionModelFragment,
		_ => SpirvCross.ExecutionModelGLCompute,
	};

	static UInt128 DiskKey( Key key )
	{
		var text = $"{key.Hash:x32}|{key.Entry}|{key.Stage}|{key.Signature:x32}|{key.Version}";
		return BinaryPrimitives.ReadUInt128LittleEndian( SHA256.HashData( Encoding.UTF8.GetBytes( text ) ).AsSpan( 0, 16 ) );
	}

	static MslUnit ReadDisk( string path )
	{
		try
		{
			if ( !File.Exists( path ) )
				return null;

			var text = File.ReadAllText( path );
			var line = text.IndexOf( '\n' );

			if ( line < 0 )
				return null;

			var parts = text[..line].TrimEnd( '\r' ).Split( ' ' );

			if ( parts.Length != 8 || parts[0] != "//" || parts[1] != "borealis-msl" || parts[2].Length == 0 )
				return null;

			if ( !uint.TryParse( parts[3], out var x ) || !uint.TryParse( parts[4], out var y ) || !uint.TryParse( parts[5], out var z ) )
				return null;

			if ( parts[6] != "0" && parts[6] != "1" )
				return null;

			var constants = ParseConstants( parts[7] );

			if ( constants == null )
				return null;

			return new MslUnit
			{
				EntryName = parts[2],
				LocalSize = (x, y, z),
				NeedsBufferSizes = parts[6] == "1",
				Constants = constants,
				Source = text[( line + 1 )..],
			};
		}
		catch ( IOException )
		{
			return null;
		}
		catch ( UnauthorizedAccessException )
		{
			return null;
		}
	}

	static (uint Id, uint Index, MslConstantType Type)[] ParseConstants( string text )
	{
		if ( text == "-" )
			return [];

		var items = text.Split( ',' );
		var result = new (uint Id, uint Index, MslConstantType Type)[items.Length];

		for ( var i = 0; i < items.Length; i++ )
		{
			var pair = items[i].Split( ':' );

			if ( pair.Length != 3 || !uint.TryParse( pair[0], out var id ) || !uint.TryParse( pair[1], out var index ) || !Enum.TryParse( pair[2], out MslConstantType type ) || !Enum.IsDefined( type ) )
				return null;

			result[i] = (id, index, type);
		}

		return result;
	}

	static void WriteDisk( string path, MslUnit unit )
	{
		var constants = unit.Constants.Length == 0 ? "-" : string.Join( ',', unit.Constants.Select( c => $"{c.Id}:{c.Index}:{c.Type}" ) );
		var header = $"// borealis-msl {unit.EntryName} {unit.LocalSize.X} {unit.LocalSize.Y} {unit.LocalSize.Z} {( unit.NeedsBufferSizes ? 1 : 0 )} {constants}";
		var temp = path + "." + Guid.NewGuid().ToString( "N" ) + ".tmp";

		try
		{
			Directory.CreateDirectory( Path.GetDirectoryName( path ) );
			File.WriteAllText( temp, header + "\n" + unit.Source );
			File.Move( temp, path, true );
		}
		catch ( IOException )
		{
		}
		catch ( UnauthorizedAccessException )
		{
		}
		finally
		{
			try
			{
				if ( File.Exists( temp ) )
					File.Delete( temp );
			}
			catch ( IOException )
			{
			}
			catch ( UnauthorizedAccessException )
			{
			}
		}
	}

	readonly record struct Key( UInt128 Hash, string Entry, MslStage Stage, UInt128 Signature, int Version );

	/// <summary>Error reporting for one translation: names the entry and stage and carries SPIRV-Cross's last error.</summary>
	sealed class Session
	{
		public nint Context;

		readonly string entry;
		readonly MslStage stage;

		public Session( string entry, MslStage stage )
		{
			this.entry = entry;
			this.stage = stage;
		}

		public void Check( int result, string step )
		{
			if ( result != SpirvCross.ResultSuccess )
				throw Fail( step );
		}

		public unsafe GpuException Fail( string step )
		{
			var error = Context != 0 ? SpirvCross.ContextLastError( Context ) : null;
			var text = error == null ? null : Marshal.PtrToStringUTF8( (nint)error );
			return new GpuException( $"{entry} ({stage}): {step} failed: {text ?? "no error text"}" );
		}
	}
}
