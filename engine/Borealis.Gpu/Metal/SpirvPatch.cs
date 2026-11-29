using System.Runtime.InteropServices;

namespace Borealis.Gpu.Metal;

/// <summary>
/// Word-level SPIR-V rewrite run before SPIRV-Cross. The engine's bindless arrays are unsized (runtime) arrays, which SPIRV-Cross
/// emits as overlapping views of one id, so each one becomes a sized array of its binding's <see cref="MetalAbi"/> count.
/// </summary>
internal static class SpirvPatch
{
	const uint OpTypeFirst = 19, OpTypeInt = 21, OpTypeArray = 28, OpTypeRuntimeArray = 29, OpTypePointer = 32, OpTypeLast = 39;
	const uint OpName = 5, OpMemberName = 6, OpConstant = 43, OpVariable = 59, OpDecorate = 71;
	const uint DecorationBinding = 33, DecorationDescriptorSet = 34, DecorationSpecId = 1, MaxSpecId = 65535;

	static readonly Dictionary<uint, uint> counts = BuildCounts();

	/// <summary>
	/// Returns the module as words, with every runtime array of a bindless binding (set <see cref="ShaderAbi.BindlessSet"/>)
	/// replaced by a sized array of that binding's count. Modules without such arrays come back unchanged.
	/// </summary>
	/// <param name="spirv">SPIR-V bytes, already checked for the magic word.</param>
	public static uint[] Rewrite( ReadOnlySpan<byte> spirv )
	{
		if ( spirv.Length < 20 || spirv.Length % 4 != 0 )
			throw new ArgumentException( "SPIR-V length isn't a whole number of words" );

		var words = new uint[spirv.Length / 4];
		spirv.CopyTo( MemoryMarshal.AsBytes( words.AsSpan() ) );

		var setOf = new Dictionary<uint, uint>();
		var bindingOf = new Dictionary<uint, uint>();
		var pointees = new Dictionary<uint, uint>();
		var runtimeArrays = new HashSet<uint>();
		var variables = new List<(uint Pointer, uint Id)>();
		var requests = new Dictionary<uint, uint>();
		var sizes = new SortedSet<uint>();

		var intId = 0u;
		var intAt = -1;
		var firstType = -1;
		var at = 5;

		while ( at < words.Length )
		{
			var op = words[at] & 0xFFFF;
			var count = (int)( words[at] >> 16 );

			if ( count < 1 || at + count > words.Length )
				throw new ArgumentException( $"Malformed SPIR-V at word {at}" );

			if ( firstType < 0 && op >= OpTypeFirst && op <= OpTypeLast )
				firstType = at;

			switch ( op )
			{
				case OpDecorate when count >= 4 && words[at + 2] == DecorationDescriptorSet:
					setOf[words[at + 1]] = words[at + 3];
					break;

				case OpDecorate when count >= 4 && words[at + 2] == DecorationBinding:
					bindingOf[words[at + 1]] = words[at + 3];
					break;

				case OpTypePointer:
					pointees[words[at + 1]] = words[at + 3];
					break;

				case OpTypeRuntimeArray:
					runtimeArrays.Add( words[at + 1] );
					break;

				case OpTypeInt when intAt < 0 && count == 4 && words[at + 2] == 32 && words[at + 3] == 0:
					intAt = at;
					intId = words[at + 1];
					break;

				case OpVariable:
					variables.Add( (words[at + 1], words[at + 2]) );
					break;
			}

			at += count;
		}

		foreach ( var (pointer, id) in variables )
		{
			if ( !setOf.TryGetValue( id, out var set ) || set != ShaderAbi.BindlessSet )
				continue;

			if ( !pointees.TryGetValue( pointer, out var pointee ) || !runtimeArrays.Contains( pointee ) )
				continue;

			if ( !bindingOf.TryGetValue( id, out var binding ) || !counts.TryGetValue( binding, out var count ) )
				throw new ArgumentException( $"Runtime array at set {set} binding {bindingOf.GetValueOrDefault( id )} isn't a bindless binding" );

			if ( requests.TryGetValue( pointee, out var prior ) && prior != count )
				throw new ArgumentException( $"Runtime array at set {set} binding {binding} has counts {prior} and {count}" );

			requests[pointee] = count;
			sizes.Add( count );
		}

		if ( requests.Count == 0 )
			return words;

		var bound = words[3];
		var intNew = intId != 0 ? intId : bound++;
		var lengths = new Dictionary<uint, uint>();

		foreach ( var size in sizes )
			lengths[size] = bound++;

		var output = new List<uint>( words.Length + 4 + 4 * lengths.Count );

		output.AddRange( words.AsSpan( 0, 5 ) );
		at = 5;

		while ( at < words.Length )
		{
			var op = words[at] & 0xFFFF;
			var count = (int)( words[at] >> 16 );

			if ( at == firstType )
			{
				output.Add( ( 4u << 16 ) | OpTypeInt );
				output.Add( intNew );
				output.Add( 32 );
				output.Add( 0 );

				foreach ( var (size, length) in lengths )
				{
					output.Add( ( 4u << 16 ) | OpConstant );
					output.Add( intNew );
					output.Add( length );
					output.Add( size );
				}
			}

			if ( at == intAt )
			{
				at += count;
				continue;
			}

			if ( op == OpTypeRuntimeArray && requests.TryGetValue( words[at + 1], out var rewritten ) )
			{
				output.Add( ( 4u << 16 ) | OpTypeArray );
				output.Add( words[at + 1] );
				output.Add( words[at + 2] );
				output.Add( lengths[rewritten] );
			}
			else
			{
				for ( var i = 0; i < count; i++ )
					output.Add( words[at + i] );
			}

			at += count;
		}

		output[3] = bound;
		return output.ToArray();
	}

	static readonly string[] MslKeywords = ["fragment", "vertex", "kernel"];

	/// <summary>
	/// Renames every <c>OpName</c> and <c>OpMemberName</c> that is an MSL qualifier SPIRV-Cross doesn't escape (a local called
	/// <c>fragment</c> doesn't compile) by turning its last letter into an underscore, in place: the word count is unchanged.
	/// </summary>
	/// <param name="words">Module words, as <see cref="Rewrite"/> returns them.</param>
	public static void RenameMslKeywords( uint[] words )
	{
		var at = 5;
		while ( at < words.Length )
		{
			var op = words[at] & 0xFFFF;
			var count = (int)( words[at] >> 16 );
			if ( count < 1 || at + count > words.Length ) return;

			// Debug names come before every type, so none follow the first OpTypeFirst..OpTypeLast
			if ( op >= OpTypeFirst && op <= OpTypeLast ) return;

			if ( op == OpName || op == OpMemberName )
			{
				var start = at + ( op == OpName ? 2 : 3 );
				var bytes = MemoryMarshal.AsBytes( words.AsSpan( start, count - ( start - at ) ) );
				var length = bytes.IndexOf( (byte)0 );
				if ( length < 0 ) length = bytes.Length;

				foreach ( var keyword in MslKeywords )
				{
					if ( length != keyword.Length ) continue;
					var match = true;
					for ( var i = 0; i < length && match; i++ ) match = bytes[i] == keyword[i];
					if ( match ) bytes[length - 1] = (byte)'_';
				}
			}

			at += count;
		}
	}

	/// <summary>
	/// Moves every SpecId above <see cref="MaxSpecId"/> to the lowest id below it that no other SpecId uses, in place: Metal's
	/// function constant index is 16 bits. Returns the moved ids, original to new; empty when nothing moved.
	/// </summary>
	/// <param name="words">Module words, as <see cref="Rewrite"/> returns them. The SpecId literals are rewritten.</param>
	public static Dictionary<uint, uint> RemapSpecIds( uint[] words )
	{
		var literals = new List<int>();
		var used = new HashSet<uint>();
		var at = 5;

		while ( at < words.Length )
		{
			var op = words[at] & 0xFFFF;
			var count = (int)( words[at] >> 16 );

			if ( count < 1 || at + count > words.Length )
				throw new ArgumentException( $"Malformed SPIR-V at word {at}" );

			if ( op == OpDecorate && count >= 4 && words[at + 2] == DecorationSpecId )
			{
				literals.Add( at + 3 );

				if ( words[at + 3] <= MaxSpecId )
					used.Add( words[at + 3] );
			}

			at += count;
		}

		var moved = new Dictionary<uint, uint>();
		var next = 0u;

		foreach ( var literal in literals )
		{
			var id = words[literal];

			if ( id <= MaxSpecId )
				continue;

			if ( !moved.TryGetValue( id, out var target ) )
			{
				while ( next <= MaxSpecId && used.Contains( next ) )
					next++;

				if ( next > MaxSpecId )
					throw new ArgumentException( "No SpecId below 65536 is free for the constants above it" );

				target = next++;
				moved[id] = target;
			}

			words[literal] = target;
		}

		return moved;
	}

	static Dictionary<uint, uint> BuildCounts()
	{
		var result = new Dictionary<uint, uint>();

		foreach ( var slot in MetalAbi.BindlessSlots )
			result[(uint)slot.Binding] = (uint)slot.Count;

		return result;
	}
}
