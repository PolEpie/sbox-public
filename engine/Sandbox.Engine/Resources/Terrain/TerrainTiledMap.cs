using System.Buffers;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Threading;

namespace Sandbox;

/// <summary>
/// A square map of res² elements (the heightmap's ushorts or the control map's uints) held as square tiles, each deflated on
/// its own, a tile of one repeated value as just that value. Any tile can be read without inflating the others, which is
/// what lets a big terrain stream: only the ground near the camera is ever in memory as plain arrays.
/// The tiles on the right and bottom edges are smaller when the resolution isn't a multiple of the tile size.
/// </summary>
internal sealed class TerrainTiledMap
{
	/// <summary>
	/// Texels per tile side when a terrain is saved. Small enough that a flat or uniformly painted area is cheap, big
	/// enough that the directory stays small and deflate has something to work with.
	/// </summary>
	public const int DefaultTileSize = 512;

	public int Resolution { get; }
	public int TileSize { get; }
	public int TilesPerSide => (Resolution + TileSize - 1) / TileSize;
	public int TileCount => _data.Length;
	public int Length => Resolution * Resolution;

	// The deflated tile, null when it's one repeated value
	readonly byte[][] _data;
	readonly uint[] _value;

	// The last tiles ReadRegion inflated, the most recent last. A tile is one deflate stream, so a read costs a whole tile.
	const int CachedTiles = 8;
	readonly object _cacheLock = new();
	readonly List<(int Tile, Array Texels)> _cache = new();

	TerrainTiledMap( int resolution, int tileSize )
	{
		Resolution = resolution;
		TileSize = tileSize;

		int tiles = TilesPerSide * TilesPerSide;
		_data = new byte[tiles][];
		_value = new uint[tiles];
	}

	public bool IsUniform( int tile ) => _data[tile] is null;

	/// <summary>The repeated value of a uniform tile.</summary>
	public uint UniformValue( int tile ) => _value[tile];

	/// <summary>Where a tile starts and how big it is, in texels.</summary>
	public (int X, int Y, int Width, int Height) TileRect( int tile )
	{
		int x = tile % TilesPerSide * TileSize;
		int y = tile / TilesPerSide * TileSize;
		return (x, y, Math.Min( TileSize, Resolution - x ), Math.Min( TileSize, Resolution - y ));
	}

	static uint ToUInt<T>( T value ) where T : unmanaged
		=> Unsafe.SizeOf<T>() == 2 ? Unsafe.As<T, ushort>( ref value ) : Unsafe.As<T, uint>( ref value );

	static T FromUInt<T>( uint value ) where T : unmanaged
	{
		if ( Unsafe.SizeOf<T>() == 2 )
		{
			var narrow = (ushort)value;
			return Unsafe.As<ushort, T>( ref narrow );
		}

		return Unsafe.As<uint, T>( ref value );
	}

	/// <summary>
	/// Tiles <paramref name="source"/>, a res² array. Tiles are deflated in parallel.
	/// </summary>
	public static TerrainTiledMap Encode<T>( T[] source, int tileSize = DefaultTileSize ) where T : unmanaged
	{
		int res = (int)MathF.Round( MathF.Sqrt( source.Length ) );
		if ( res * res != source.Length )
			throw new InvalidOperationException( "Terrain maps are square" );

		var map = new TerrainTiledMap( res, tileSize );

		Parallel.For( 0, map.TileCount, tile =>
		{
			var (x, y, width, height) = map.TileRect( tile );
			var texels = new T[width * height];
			for ( int row = 0; row < height; row++ )
				Array.Copy( source, (y + row) * res + x, texels, row * width, width );

			var first = texels[0];
			bool uniform = true;
			for ( int i = 1; i < texels.Length && uniform; i++ )
				uniform = EqualityComparer<T>.Default.Equals( texels[i], first );

			if ( uniform )
			{
				map._value[tile] = ToUInt( first );
				return;
			}

			map._data[tile] = Deflate( MemoryMarshal.AsBytes( texels.AsSpan() ) );
		} );

		return map;
	}

	/// <summary>
	/// Decodes tile <paramref name="tile"/> into <paramref name="destination"/>, its width × height texels row by row.
	/// </summary>
	public void ReadTile<T>( int tile, Span<T> destination ) where T : unmanaged
	{
		var (_, _, width, height) = TileRect( tile );
		var texels = destination[..(width * height)];

		if ( _data[tile] is null )
		{
			texels.Fill( FromUInt<T>( _value[tile] ) );
			return;
		}

		using var compressed = new MemoryStream( _data[tile] );
		using var deflate = new DeflateStream( compressed, CompressionMode.Decompress );

		var bytes = MemoryMarshal.AsBytes( texels );
		int read = 0;
		while ( read < bytes.Length )
		{
			int n = deflate.Read( bytes[read..] );
			if ( n <= 0 ) throw new InvalidDataException( "A terrain tile ended early" );
			read += n;
		}
	}

	/// <summary>
	/// Inflates the whole map. Tiles are decoded in parallel, each into its own rows of the result.
	/// </summary>
	public T[] Inflate<T>() where T : unmanaged
	{
		Flush();

		var result = new T[Length];

		Parallel.For( 0, TileCount, tile =>
		{
			var (x, y, width, height) = TileRect( tile );
			var texels = ArrayPool<T>.Shared.Rent( width * height );
			try
			{
				ReadTile<T>( tile, texels );
				for ( int row = 0; row < height; row++ )
					Array.Copy( texels, row * width, result, (y + row) * Resolution + x, width );
			}
			finally
			{
				ArrayPool<T>.Shared.Return( texels );
			}
		} );

		return result;
	}

	/// <summary>
	/// Reads a rectangle of texels without inflating more than the tiles it touches, keeping the last few inflated tiles
	/// because neighbouring reads (a streamed tile and its border, a row of collider blocks) land in the same ones. The
	/// rectangle has to be inside the map; the destination holds it row by row, <paramref name="destinationStride"/> texels
	/// a row, from <paramref name="destinationOffset"/>.
	/// </summary>
	public void ReadRegion<T>( int x, int y, int width, int height, T[] destination, int destinationOffset, int destinationStride ) where T : unmanaged
	{
		int tileSize = TileSize;

		lock ( _cacheLock )
		{
			for ( int tileY = y / tileSize; tileY <= (y + height - 1) / tileSize; tileY++ )
			{
				for ( int tileX = x / tileSize; tileX <= (x + width - 1) / tileSize; tileX++ )
				{
					int tile = tileY * TilesPerSide + tileX;
					var (tx, ty, tw, th) = TileRect( tile );

					int left = Math.Max( x, tx ), right = Math.Min( x + width, tx + tw );
					int top = Math.Max( y, ty ), bottom = Math.Min( y + height, ty + th );

					uint[] edited = null;
					if ( _edits.Count > 0 ) _edits.TryGetValue( tile, out edited );

					T[] texels = (object)edited as T[];
					if ( texels is null )
					{
						if ( IsUniform( tile ) )
						{
							var value = FromUInt<T>( _value[tile] );
							for ( int row = top; row < bottom; row++ )
								destination.AsSpan( destinationOffset + (row - y) * destinationStride + (left - x), right - left ).Fill( value );

							continue;
						}

						texels = CachedTile<T>( tile );
					}

					for ( int row = top; row < bottom; row++ )
						Array.Copy( texels, (row - ty) * tw + (left - tx), destination, destinationOffset + (row - y) * destinationStride + (left - x), right - left );
				}
			}
		}
	}

	// Called with _cacheLock held
	T[] CachedTile<T>( int tile ) where T : unmanaged
	{
		for ( int i = _cache.Count - 1; i >= 0; i-- )
		{
			if ( _cache[i].Tile != tile ) continue;

			var hit = _cache[i];
			_cache.RemoveAt( i );
			_cache.Add( hit );
			return (T[])hit.Texels;
		}

		var (_, _, width, height) = TileRect( tile );
		T[] texels = null;

		if ( _cache.Count == CachedTiles )
		{
			// Reuse the oldest one's array when it fits: a tile is a megabyte, too big to leave for the GC every miss
			if ( _cache[0].Texels is T[] oldest && oldest.Length == width * height )
				texels = oldest;

			_cache.RemoveAt( 0 );
		}

		texels ??= new T[width * height];
		ReadTile<T>( tile, texels );
		_cache.Add( (tile, texels) );
		return texels;
	}

	// Tiles of a uint map being edited, inflated, oldest first. Reads see them before the stored data; Flush stores them back.
	// Only a handful stay: an editor stroke touches few tiles and each is a megabyte inflated.
	const int MaxEditedTiles = 32;
	readonly Dictionary<int, uint[]> _edits = new();
	readonly List<int> _editOrder = new();

	/// <summary>
	/// Writes a rectangle of a uint map, which has to be inside it: <paramref name="source"/> holds it row by row,
	/// <paramref name="sourceStride"/> texels a row, from <paramref name="sourceOffset"/>. The tiles it touches are inflated
	/// and kept as edited until <see cref="Flush"/>, so nothing else is.
	/// </summary>
	public void WriteRegion( int x, int y, int width, int height, uint[] source, int sourceOffset, int sourceStride )
	{
		int tileSize = TileSize;

		lock ( _cacheLock )
		{
			for ( int tileY = y / tileSize; tileY <= (y + height - 1) / tileSize; tileY++ )
			{
				for ( int tileX = x / tileSize; tileX <= (x + width - 1) / tileSize; tileX++ )
				{
					int tile = tileY * TilesPerSide + tileX;
					var (tx, ty, tw, th) = TileRect( tile );
					var texels = EditableTile( tile );

					int left = Math.Max( x, tx ), right = Math.Min( x + width, tx + tw );
					int top = Math.Max( y, ty ), bottom = Math.Min( y + height, ty + th );
					for ( int row = top; row < bottom; row++ )
						Array.Copy( source, sourceOffset + (row - y) * sourceStride + (left - x), texels, (row - ty) * tw + (left - tx), right - left );
				}
			}
		}
	}

	// Called with _cacheLock held
	uint[] EditableTile( int tile )
	{
		if ( _edits.TryGetValue( tile, out var edited ) )
		{
			_editOrder.Remove( tile );
			_editOrder.Add( tile );
			return edited;
		}

		var (_, _, width, height) = TileRect( tile );
		edited = new uint[width * height];
		ReadTile<uint>( tile, edited );
		_edits[tile] = edited;
		_editOrder.Add( tile );

		// The oldest goes back to being stored, quickly: this is mid stroke
		if ( _editOrder.Count > MaxEditedTiles )
			StoreEdited( _editOrder[0], CompressionLevel.Fastest );

		return edited;
	}

	// Called with _cacheLock held
	void StoreEdited( int tile, CompressionLevel level )
	{
		var texels = _edits[tile];
		_edits.Remove( tile );
		_editOrder.Remove( tile );

		for ( int i = _cache.Count - 1; i >= 0; i-- )
			if ( _cache[i].Tile == tile ) _cache.RemoveAt( i );

		bool uniform = true;
		for ( int i = 1; i < texels.Length && uniform; i++ )
			uniform = texels[i] == texels[0];

		if ( uniform )
		{
			_data[tile] = null;
			_value[tile] = texels[0];
			return;
		}

		_data[tile] = Deflate( MemoryMarshal.AsBytes( texels.AsSpan() ), level );
	}

	/// <summary>Stores every edited tile back, deflated, so the stored tiles are the whole map again.</summary>
	public void Flush()
	{
		lock ( _cacheLock )
		{
			while ( _editOrder.Count > 0 )
				StoreEdited( _editOrder[0], CompressionLevel.Optimal );
		}
	}

	/// <summary>
	/// Each material's share of a uint control map (the base gets 1 - blend, the overlay blend, holes nothing) and the texels
	/// that aren't holes. Uniform tiles are settled without inflating them, the others one at a time in parallel.
	/// </summary>
	public (double[] Weights, long Texels) Coverage()
	{
		var weights = new double[32];
		long texels = 0;
		var gate = new object();

		Parallel.For( 0, TileCount, () => (new double[32], 0L), ( tile, _, local ) =>
		{
			var (_, _, width, height) = TileRect( tile );
			uint[] edited;
			lock ( _cacheLock ) _edits.TryGetValue( tile, out edited );

			void Add( uint packed, long count )
			{
				var m = new CompactTerrainMaterial( packed );
				if ( m.IsHole ) return;

				local.Item2 += count;
				double blend = m.BlendFactor / 255.0;
				local.Item1[m.BaseTextureId] += (1 - blend) * count;
				local.Item1[m.OverlayTextureId] += blend * count;
			}

			if ( edited is null && IsUniform( tile ) )
			{
				Add( _value[tile], (long)width * height );
				return local;
			}

			var buffer = edited is null ? ArrayPool<uint>.Shared.Rent( width * height ) : null;
			try
			{
				if ( edited is null ) ReadTile<uint>( tile, buffer );
				var source = edited ?? buffer;
				for ( int i = 0; i < width * height; i++ )
					Add( source[i], 1 );
			}
			finally
			{
				if ( buffer is not null ) ArrayPool<uint>.Shared.Return( buffer );
			}

			return local;
		}, local =>
		{
			lock ( gate )
			{
				for ( int i = 0; i < 32; i++ ) weights[i] += local.Item1[i];
				texels += local.Item2;
			}
		} );

		return (weights, texels);
	}

	/// <summary>
	/// How many texels of a map of uints satisfy <paramref name="predicate"/>, uniform tiles settled without inflating them
	/// and the others inflated one at a time, in parallel.
	/// </summary>
	public long CountWhere( Func<uint, bool> predicate )
	{
		Flush();

		long total = 0;

		Parallel.For( 0, TileCount, tile =>
		{
			var (_, _, width, height) = TileRect( tile );
			long count = 0;

			if ( IsUniform( tile ) )
			{
				count = predicate( _value[tile] ) ? (long)width * height : 0;
			}
			else
			{
				var texels = ArrayPool<uint>.Shared.Rent( width * height );
				try
				{
					ReadTile<uint>( tile, texels );
					for ( int i = 0; i < width * height; i++ )
						if ( predicate( texels[i] ) ) count++;
				}
				finally
				{
					ArrayPool<uint>.Shared.Return( texels );
				}
			}

			Interlocked.Add( ref total, count );
		} );

		return total;
	}

	const int DirectoryEntryBytes = 5;

	/// <summary>Bytes <see cref="Write"/> adds.</summary>
	public int SerializedLength
	{
		get
		{
			Flush();

			int length = 8 + TileCount * DirectoryEntryBytes;
			foreach ( var data in _data )
				length += data?.Length ?? 0;

			return length;
		}
	}

	/// <summary>
	/// Resolution, tile size, a directory of (kind, value or length) per tile, then the deflated tiles in order.
	/// </summary>
	public void Write( ref ByteStream stream )
	{
		Flush();

		stream.Write( Resolution );
		stream.Write( TileSize );

		for ( int tile = 0; tile < TileCount; tile++ )
		{
			if ( _data[tile] is null )
			{
				stream.Write( (byte)1 );
				stream.Write( (int)_value[tile] );
			}
			else
			{
				stream.Write( (byte)0 );
				stream.Write( _data[tile].Length );
			}
		}

		foreach ( var data in _data )
		{
			if ( data is not null )
				stream.Write( data );
		}
	}

	public static TerrainTiledMap Read( ref ByteStream stream )
	{
		int resolution = stream.Read<int>();
		int tileSize = stream.Read<int>();
		var map = new TerrainTiledMap( resolution, tileSize );

		var lengths = new int[map.TileCount];
		for ( int tile = 0; tile < map.TileCount; tile++ )
		{
			byte kind = stream.Read<byte>();
			int value = stream.Read<int>();
			if ( kind == 1 ) map._value[tile] = (uint)value;
			else lengths[tile] = value;
		}

		for ( int tile = 0; tile < map.TileCount; tile++ )
		{
			if ( lengths[tile] == 0 ) continue;

			var data = new byte[lengths[tile]];
			stream.Read( data, 0, data.Length );
			map._data[tile] = data;
		}

		return map;
	}

	static byte[] Deflate( ReadOnlySpan<byte> bytes, CompressionLevel level = CompressionLevel.Optimal )
	{
		using var memory = new MemoryStream();
		using ( var deflate = new DeflateStream( memory, level, leaveOpen: true ) )
			deflate.Write( bytes );

		return memory.ToArray();
	}
}

/// <summary>
/// A control map reduced to one texel per block, for showing ground whose real tiles aren't loaded.
/// </summary>
internal static class TerrainControlOverview
{
	/// <summary>
	/// A control texel isn't a color: it names a base and an overlay material and a mix of them, so neighbours can't be
	/// averaged. Each block instead gets the two materials covering most of it, mixed in their share, and is a hole if
	/// most of its texels are.
	/// </summary>
	public static uint[] Build( uint[] control, int resolution, int decimation )
	{
		int n = resolution / decimation;
		var overview = new uint[n * n];

		Parallel.For( 0, n, by =>
		{
			for ( int bx = 0; bx < n; bx++ )
				overview[by * n + bx] = Block( control, by * decimation * resolution + bx * decimation, resolution, decimation );
		} );

		return overview;
	}

	/// <summary>One overview texel: the block of decimation² texels at <paramref name="offset"/> in a map <paramref name="stride"/> wide.</summary>
	public static uint Block( uint[] control, int offset, int stride, int decimation )
	{
		Span<float> weights = stackalloc float[32];
		int holes = 0;

		for ( int y = 0; y < decimation; y++ )
		{
			int row = offset + y * stride;
			for ( int x = 0; x < decimation; x++ )
			{
				var texel = new CompactTerrainMaterial( control[row + x] );
				if ( texel.IsHole ) holes++;

				float blend = texel.BlendFactor / 255.0f;
				weights[texel.BaseTextureId] += 1.0f - blend;
				weights[texel.OverlayTextureId] += blend;
			}
		}

		int first = 0;
		for ( int i = 1; i < 32; i++ )
			if ( weights[i] > weights[first] ) first = i;

		int second = first == 0 ? 1 : 0;
		for ( int i = 0; i < 32; i++ )
			if ( i != first && weights[i] > weights[second] ) second = i;

		byte blendFactor = 0;
		if ( weights[second] > 0 )
			blendFactor = (byte)MathF.Round( weights[second] / (weights[first] + weights[second]) * 255.0f );
		else
			second = first;

		return new CompactTerrainMaterial( (byte)first, (byte)second, blendFactor, holes * 2 > decimation * decimation ).Packed;
	}
}
