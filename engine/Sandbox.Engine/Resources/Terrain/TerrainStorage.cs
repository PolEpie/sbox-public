using System.IO;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace Sandbox;

/// <summary>
/// Compact terrain material encoding with base/overlay texture blending.
/// Packed format (32-bit uint)
/// </summary>
public record struct CompactTerrainMaterial
{
	/// <summary>
	/// Helper struct for cleaner bit field manipulation
	/// </summary>
	private readonly record struct BitField( int shift, int bits )
	{
		private readonly uint _mask = (1u << bits) - 1;

		/// <summary>
		/// Extract value from packed data
		/// </summary>
		public uint Extract( uint packed ) => (packed >> shift) & _mask;

		/// <summary>
		/// Insert value into packed data
		/// </summary>
		public uint Insert( uint packed, uint value )
		{
			packed &= ~(_mask << shift);
			packed |= (value & _mask) << shift;
			return packed;
		}
	}

	private uint _packed;

	// Bit offset definitions
	private static readonly BitField BaseTexture = new( shift: 0, bits: 5 );
	private static readonly BitField OverlayTexture = new( shift: 5, bits: 5 );
	private static readonly BitField Blend = new( shift: 10, bits: 8 );
	private static readonly BitField Hole = new( shift: 18, bits: 1 );
	private static readonly BitField Reserved = new( shift: 19, bits: 13 );

	public CompactTerrainMaterial( uint packed )
	{
		_packed = packed;
	}

	public CompactTerrainMaterial(
		byte baseTextureId,
		byte overlayTextureId = 0,
		byte blendFactor = 0,
		bool isHole = false )
	{
		_packed = 0;
		BaseTextureId = baseTextureId;
		OverlayTextureId = overlayTextureId;
		BlendFactor = blendFactor;
		IsHole = isHole;
		ReservedValue = 0;
	}

	/// <summary>
	/// Base texture ID (0-31)
	/// </summary>
	public byte BaseTextureId
	{
		get => (byte)BaseTexture.Extract( _packed );
		set => _packed = BaseTexture.Insert( _packed, value );
	}

	/// <summary>
	/// Overlay texture ID (0-31)
	/// </summary>
	public byte OverlayTextureId
	{
		get => (byte)OverlayTexture.Extract( _packed );
		set => _packed = OverlayTexture.Insert( _packed, value );
	}

	/// <summary>
	/// Blend factor between base and overlay (0-255).
	/// </summary>
	public byte BlendFactor
	{
		get => (byte)Blend.Extract( _packed );
		set => _packed = Blend.Insert( _packed, value );
	}

	/// <summary>
	/// Whether this pixel is marked as a hole
	/// </summary>
	public bool IsHole
	{
		get => Hole.Extract( _packed ) != 0;
		set => _packed = Hole.Insert( _packed, value ? 1u : 0u );
	}

	/// <summary>
	/// Reserved bits for future use (13 bits)
	/// </summary>
	internal ushort ReservedValue
	{
		get => (ushort)Reserved.Extract( _packed );
		set => _packed = Reserved.Insert( _packed, value );
	}

	/// <summary>
	/// Raw packed value
	/// </summary>
	public uint Packed => _packed;
}

/// <summary>
/// Stores heightmaps, control maps and materials.
/// </summary>
[Expose]
[AssetType( Name = "Terrain", Extension = "terrain", Category = "World" )]
public partial class TerrainStorage : GameResource
{
	[JsonInclude, JsonPropertyName( "Maps" )] private TerrainMapBlob Maps { get; set; } = new();

	/// <summary>
	/// Bumped whenever the maps change. The editor writes a terrain only when this moved.
	/// </summary>
	[JsonIgnore, Hide]
	public int MapsRevision { get; private set; }

	/// <summary>
	/// Records a change made in place, which the setters below don't see.
	/// </summary>
	public void MapsChanged() => MapsChanged( true );

	/// <summary>
	/// <paramref name="control"/> is whether the control map changed: only then does the overview have to be made again.
	/// </summary>
	internal void MapsChanged( bool control )
	{
		if ( control ) Maps.InvalidateOverview();
		MapsRevision++;
	}

	/// <summary>
	/// Reads a rectangle of the control map, which has to be inside it, into <paramref name="destination"/>. A terrain loaded
	/// from a tiled file reads only the tiles the rectangle touches: nothing here inflates the whole control map.
	/// </summary>
	internal void ReadControlRegion( int x, int y, int width, int height, uint[] destination, int destinationOffset, int destinationStride )
		=> Maps.ReadSplatRegion( x, y, width, height, destination, destinationOffset, destinationStride );

	/// <summary>One texel of the control map, without inflating it.</summary>
	internal uint ReadControlTexel( int x, int y )
	{
		var texel = new uint[1];
		Maps.ReadSplatRegion( x, y, 1, 1, texel, 0, 1 );
		return texel[0];
	}

	/// <summary>True while the control map is held only as stored tiles, not as an array.</summary>
	internal bool ControlMapIsTiled => Maps.SplatIsTiled;

	/// <summary>True when there is a control map to read, which doesn't inflate it.</summary>
	internal bool HasControlMap => Maps.SplatMapLength > 0;

	internal long CountControlHoles() => Maps.CountSplatHoles();

	/// <summary>
	/// Writes a rectangle of the control map, inside it. A terrain still stored as tiles keeps only the tiles it touches
	/// inflated. The overview follows, and the maps count as changed so the editor saves them.
	/// </summary>
	internal void WriteControlRegion( int x, int y, int width, int height, uint[] source, int sourceOffset, int sourceStride )
	{
		Maps.WriteSplatRegion( x, y, width, height, source, sourceOffset, sourceStride );
		Maps.PatchControlOverview( Resolution, Terrain.ControlOverviewDecimation, x, y, width, height );
		MapsRevision++;
	}

	/// <summary>Each material's share of the control map, 32 slots, holes counting for nothing.</summary>
	internal double[] ControlCoverage() => Maps.SplatCoverage();

	/// <summary>
	/// The control map reduced to one texel per <paramref name="decimation"/>² block, for drawing ground whose tiles aren't loaded.
	/// Read from the file when it was saved with one, so the control map itself isn't inflated for it.
	/// </summary>
	internal uint[] GetControlOverview( int decimation ) => Maps.GetControlOverview( Resolution, decimation );

	[JsonIgnore, Hide]
	public ushort[] HeightMap
	{
		get => Maps.HeightMap;
		set { Maps.HeightMap = value; MapsChanged(); }
	}

	[JsonIgnore, Hide]
	public UInt32[] ControlMap
	{
		get => Maps.SplatMap;
		set { Maps.SplatMap = value; MapsChanged(); }
	}

	[JsonInclude]
	public int Resolution { get; private set; }

	/// <summary>
	/// Uniform world size of the width and length of the terrain.
	/// </summary>
	public float TerrainSize { get; set; }

	/// <summary>
	/// World size of the maximum height of the terrain.
	/// </summary>
	public float TerrainHeight { get; set; }

	public List<TerrainMaterial> Materials { get; set; } = new();

	public class TerrainMaterialSettings
	{
		public event Action OnChanged;

		[Group( "Height Blend" ), Property]
		public bool HeightBlendEnabled
		{
			get => field;
			set
			{
				if ( field == value ) return;
				field = value;
				OnChanged?.Invoke();
			}
		} = true;

		[Group( "Height Blend" ), Property, Range( 0, 1 )]
		public float HeightBlendSharpness
		{
			get => field;
			set
			{
				if ( field == value ) return;
				field = value;
				OnChanged?.Invoke();
			}
		} = 0.87f;

		/// <summary>
		/// Texture sampling state used for rendering the terrain.
		/// </summary>
		[Property, Advanced]
		public Rendering.SamplerState Sampler
		{
			get => field;
			set
			{
				if ( field == value ) return;
				field = value;
				OnChanged?.Invoke();
			}
		} = new() { Filter = Rendering.FilterMode.Anisotropic, MaxAnisotropy = 8 };
	}

	public TerrainMaterialSettings MaterialSettings { get; set; } = new();

	public TerrainStorage()
	{
		SetResolution( 512 );
		TerrainSize = 20000;
		TerrainHeight = 10000;
	}

	protected override void PostLoad()
	{
		if ( Maps.HeightMapLength == 0 || Maps.SplatMapLength == 0 )
		{
			SetResolution( Resolution > 0 ? Resolution : 512 );
		}
	}

	public void SetResolution( int resolution )
	{
		Resolution = resolution;

		HeightMap = new ushort[Resolution * Resolution];
		ControlMap = new UInt32[Resolution * Resolution];

		// Initialize compact control map with material 0
		var compactMaterial = new CompactTerrainMaterial( 0 );
		ControlMap.AsSpan().Fill( compactMaterial.Packed );
	}

	/// <summary>
	/// Stores heightmaps and control maps. Serializes as a binary blob for efficiency,
	/// with fallback reading of the legacy base64+deflate JSON format for existing files.
	/// </summary>
	private class TerrainMapBlob : BlobData
	{
		// 1: each map one deflated array. 2: each map in tiles, uniform ones as a value, and the control map's overview.
		public override int Version => 2;

		// Every terrain asset loads at startup, but only the ones a scene uses need their maps:
		// inflated, each costs Resolution² elements. Keep the stored data until first access.
		protected override bool LoadOnDemand => true;

		// Terrains saved before tiling wait for first use too, and are upgraded then
		protected override bool CanDefer( int dataVersion ) => dataVersion is 1 or 2;

		ushort[] _heightMap = Array.Empty<ushort>();
		uint[] _splatMap = Array.Empty<uint>();
		int _storedHeightMapLength, _storedSplatMapLength;

		// A map as stored, until its array is asked for. Saving writes it back as it is and tiles can be read out of it
		// without inflating the rest. Asking for the array drops it: the array is what gets edited from then on.
		TerrainTiledMap _heightTiles, _splatTiles;

		uint[] _overview;
		int _overviewDecimation;
		bool _overviewStale;

		readonly object _arrayLock = new();

		// Deserialize assigns the fields directly - it runs inside EnsureLoaded
		public ushort[] HeightMap
		{
			get { EnsureLoaded(); return Materialize( ref _heightMap, ref _heightTiles ); }
			set { EnsureLoaded(); lock ( _arrayLock ) { _heightMap = value; _heightTiles = null; } }
		}

		public uint[] SplatMap
		{
			get { EnsureLoaded(); return Materialize( ref _splatMap, ref _splatTiles ); }
			set { EnsureLoaded(); lock ( _arrayLock ) { _splatMap = value; _splatTiles = null; _overviewStale = true; } }
		}

		T[] Materialize<T>( ref T[] array, ref TerrainTiledMap tiles ) where T : unmanaged
		{
			lock ( _arrayLock )
			{
				if ( tiles is not null )
				{
					array = tiles.Inflate<T>();
					tiles = null;
				}

				return array ??= Array.Empty<T>();
			}
		}

		/// <summary>Element counts, without loading the maps.</summary>
		public int HeightMapLength => IsLoaded ? _heightTiles?.Length ?? _heightMap?.Length ?? 0 : _storedHeightMapLength;
		public int SplatMapLength => IsLoaded ? _splatTiles?.Length ?? _splatMap?.Length ?? 0 : _storedSplatMapLength;

		/// <summary>The control map changed, or may have: the overview has to be made again before it's used.</summary>
		public void InvalidateOverview() => _overviewStale = true;

		/// <summary>
		/// The control map at one texel per <paramref name="decimation"/>² block (<see cref="TerrainControlOverview"/>). A stored
		/// one is used as is, so a terrain that hasn't been edited doesn't have its control map inflated for it.
		/// </summary>
		public uint[] GetControlOverview( int resolution, int decimation )
		{
			EnsureLoaded();

			lock ( _arrayLock )
			{
				if ( _overview is not null && !_overviewStale && _overviewDecimation == decimation )
					return _overview;

				_overview = TerrainControlOverview.Build( Materialize( ref _splatMap, ref _splatTiles ), resolution, decimation );
				_overviewDecimation = decimation;
				_overviewStale = false;
				return _overview;
			}
		}

		/// <summary>
		/// Reads a rectangle of the control map, which has to be inside it, without inflating the whole map when it's still
		/// stored in tiles.
		/// </summary>
		public void ReadSplatRegion( int x, int y, int width, int height, uint[] destination, int destinationOffset, int destinationStride )
		{
			EnsureLoaded();

			TerrainTiledMap tiles;
			uint[] array;
			lock ( _arrayLock ) { tiles = _splatTiles; array = _splatMap; }

			if ( tiles is not null )
			{
				tiles.ReadRegion( x, y, width, height, destination, destinationOffset, destinationStride );
				return;
			}

			int res = (int)MathF.Round( MathF.Sqrt( array.Length ) );
			for ( int row = 0; row < height; row++ )
				Array.Copy( array, (y + row) * res + x, destination, destinationOffset + row * destinationStride, width );
		}

		/// <summary>
		/// Writes a rectangle of the control map, inside it, which a map still stored as tiles takes into the tiles it touches
		/// and nothing else.
		/// </summary>
		public void WriteSplatRegion( int x, int y, int width, int height, uint[] source, int sourceOffset, int sourceStride )
		{
			EnsureLoaded();

			TerrainTiledMap tiles;
			uint[] array;
			lock ( _arrayLock ) { tiles = _splatTiles; array = _splatMap; }

			if ( tiles is not null )
			{
				tiles.WriteRegion( x, y, width, height, source, sourceOffset, sourceStride );
				return;
			}

			int res = (int)MathF.Round( MathF.Sqrt( array.Length ) );
			for ( int row = 0; row < height; row++ )
				Array.Copy( source, sourceOffset + row * sourceStride, array, (y + row) * res + x, width );
		}

		/// <summary>
		/// Brings the overview up to date with a rectangle of the control map that changed, block by block, instead of
		/// making it again from the whole control map.
		/// </summary>
		public void PatchControlOverview( int resolution, int decimation, int x, int y, int width, int height )
		{
			var overview = GetControlOverview( resolution, decimation );
			int n = resolution / decimation;
			var block = new uint[decimation * decimation];

			int lastX = Math.Min( n - 1, (x + width - 1) / decimation );
			int lastY = Math.Min( n - 1, (y + height - 1) / decimation );
			for ( int by = y / decimation; by <= lastY; by++ )
			{
				for ( int bx = x / decimation; bx <= lastX; bx++ )
				{
					ReadSplatRegion( bx * decimation, by * decimation, decimation, decimation, block, 0, decimation );
					overview[by * n + bx] = TerrainControlOverview.Block( block, 0, decimation, decimation );
				}
			}
		}

		/// <summary>Each material's share of the control map, without inflating it when it's still stored as tiles.</summary>
		public double[] SplatCoverage()
		{
			EnsureLoaded();

			TerrainTiledMap tiles;
			uint[] array;
			lock ( _arrayLock ) { tiles = _splatTiles; array = _splatMap; }

			double[] weights;
			long texels;
			if ( tiles is not null )
			{
				(weights, texels) = tiles.Coverage();
			}
			else
			{
				weights = new double[32];
				texels = 0;
				foreach ( var packed in array )
				{
					var m = new CompactTerrainMaterial( packed );
					if ( m.IsHole ) continue;
					texels++;
					double blend = m.BlendFactor / 255.0;
					weights[m.BaseTextureId] += 1 - blend;
					weights[m.OverlayTextureId] += blend;
				}
			}

			for ( int i = 0; i < weights.Length; i++ )
				weights[i] = texels > 0 ? weights[i] / texels : 0;

			return weights;
		}

		/// <summary>True while the control map is only the stored tiles, with no array inflated.</summary>
		public bool SplatIsTiled
		{
			get { EnsureLoaded(); lock ( _arrayLock ) return _splatTiles is not null; }
		}

		/// <summary>How many control texels are holes, counted tile by tile when the map is still stored as tiles.</summary>
		public long CountSplatHoles()
		{
			EnsureLoaded();

			TerrainTiledMap tiles;
			uint[] array;
			lock ( _arrayLock ) { tiles = _splatTiles; array = _splatMap; }

			if ( tiles is not null )
				return tiles.CountWhere( packed => new CompactTerrainMaterial( packed ).IsHole );

			long count = 0;
			foreach ( var packed in array )
				if ( new CompactTerrainMaterial( packed ).IsHole ) count++;

			return count;
		}

		/// <summary>
		/// A blob holding already deflate-compressed maps, each <paramref name="length"/> elements once
		/// inflated - stored as is and only inflated when first used.
		/// </summary>
		public static TerrainMapBlob FromCompressed( byte[] heightMap, byte[] splatMap, int length )
		{
			var stream = ByteStream.Create( heightMap.Length + splatMap.Length + 64 );
			try
			{
				var blob = new TerrainMapBlob();
				stream.Write( 1 ); // the flat format, upgraded when it's used
				stream.Write( 2 ); // map_count
				WriteFlatMap( ref stream, "heightmap", sizeof( ushort ), length, heightMap );
				WriteFlatMap( ref stream, "splatmap", sizeof( uint ), length, splatMap );

				if ( !blob.TryDeferLoad( stream.ToArray() ) )
					throw new InvalidOperationException( "TerrainMapBlob always loads on demand" );

				return blob;
			}
			finally
			{
				stream.Dispose();
			}
		}

		static void WriteFlatMap( ref ByteStream stream, string name, byte elementSize, int length, byte[] compressed )
		{
			stream.Write( name );
			stream.Write( elementSize );
			stream.Write( length );
			stream.Write( compressed.Length );
			stream.Write( compressed );
		}

		// Each entry of a tiled blob: name, element size, the payload's length, the payload. A name nobody here knows is skipped
		static void WriteEntry( ref ByteStream stream, string name, byte elementSize, int payloadLength )
		{
			stream.Write( name );
			stream.Write( elementSize );
			stream.Write( payloadLength );
		}

		// BlobData — binary serialization into the _d sidecar / scene_d file
		public override void Serialize( ref Writer writer )
		{
			TerrainTiledMap height, splat;
			uint[] overview = null;
			int overviewDecimation = Terrain.ControlOverviewDecimation;

			lock ( _arrayLock )
			{
				height = _heightTiles ?? TerrainTiledMap.Encode( _heightMap );
				splat = _splatTiles ?? TerrainTiledMap.Encode( _splatMap );

				if ( splat.Resolution % overviewDecimation == 0 )
					overview = GetControlOverview( splat.Resolution, overviewDecimation );
			}

			writer.Stream.Write( overview is null ? 2 : 3 ); // map_count

			WriteEntry( ref writer.Stream, "heightmap", sizeof( ushort ), height.SerializedLength );
			height.Write( ref writer.Stream );

			WriteEntry( ref writer.Stream, "splatmap", sizeof( uint ), splat.SerializedLength );
			splat.Write( ref writer.Stream );

			if ( overview is not null )
			{
				var compressed = Compress<uint>( overview );
				WriteEntry( ref writer.Stream, "splatoverview", sizeof( uint ), 12 + compressed.Length );
				writer.Stream.Write( overviewDecimation );
				writer.Stream.Write( overview.Length );
				writer.Stream.Write( compressed.Length );
				writer.Stream.Write( compressed );
			}
		}

		protected override void ReadSummary( ref Reader reader )
		{
			int mapCount = reader.Stream.Read<int>();

			for ( int i = 0; i < mapCount; i++ )
			{
				var name = reader.Stream.Read<string>();
				reader.Stream.Read<byte>(); // elementSize

				if ( reader.DataVersion == 1 )
				{
					int length = reader.Stream.Read<int>();
					int compressedLength = reader.Stream.Read<int>();
					reader.Stream.Position += compressedLength;

					if ( name == "heightmap" ) _storedHeightMapLength = length;
					else if ( name == "splatmap" ) _storedSplatMapLength = length;
				}
				else
				{
					int payloadLength = reader.Stream.Read<int>();
					int payloadStart = reader.Stream.Position;

					if ( name is "heightmap" or "splatmap" )
					{
						int resolution = reader.Stream.Read<int>();
						if ( name == "heightmap" ) _storedHeightMapLength = resolution * resolution;
						else _storedSplatMapLength = resolution * resolution;
					}

					reader.Stream.Position = payloadStart + payloadLength;
				}
			}
		}

		public override void Upgrade( ref Reader reader, int fromVersion )
		{
			if ( fromVersion == 1 ) DeserializeFlat( ref reader );
			else Deserialize( ref reader );
		}

		// The flat format: each map one deflated array
		void DeserializeFlat( ref Reader reader )
		{
			int mapCount = reader.Stream.Read<int>();

			for ( int i = 0; i < mapCount; i++ )
			{
				var name = reader.Stream.Read<string>();
				reader.Stream.Read<byte>(); // elementSize (informational)
				reader.Stream.Read<int>(); // elementCount (informational)
				int compressedLength = reader.Stream.Read<int>();
				var compressed = new byte[compressedLength];
				reader.Stream.Read( compressed, 0, compressedLength );

				switch ( name )
				{
					case "heightmap":
						_heightMap = Decompress<ushort>( compressed ).ToArray();
						break;
					case "splatmap":
						_splatMap = Decompress<uint>( compressed ).ToArray();
						break;
						// Unknown map type: skip (forward compatibility)
				}
			}
		}

		public override void Deserialize( ref Reader reader )
		{
			int mapCount = reader.Stream.Read<int>();

			for ( int i = 0; i < mapCount; i++ )
			{
				var name = reader.Stream.Read<string>();
				reader.Stream.Read<byte>(); // elementSize (informational)
				int payloadLength = reader.Stream.Read<int>();
				int payloadStart = reader.Stream.Position;

				switch ( name )
				{
					case "heightmap":
						_heightTiles = TerrainTiledMap.Read( ref reader.Stream );
						_heightMap = null;
						break;
					case "splatmap":
						_splatTiles = TerrainTiledMap.Read( ref reader.Stream );
						_splatMap = null;
						break;
					case "splatoverview":
						_overviewDecimation = reader.Stream.Read<int>();
						int length = reader.Stream.Read<int>();
						int compressedLength = reader.Stream.Read<int>();
						var compressed = new byte[compressedLength];
						reader.Stream.Read( compressed, 0, compressedLength );
						_overview = Decompress<uint>( compressed ).ToArray();
						_overviewStale = _overview.Length != length;
						break;
				}

				// Whatever was read, the next entry starts after this one's payload: a name nobody here knows is skipped
				reader.Stream.Position = payloadStart + payloadLength;
			}
		}

		// Compression helpers — also used by JsonUpgrader methods in TerrainStorage.Upgrade.cs
		internal static Span<T> Decompress<T>( byte[] compressedData ) where T : unmanaged
		{
			using var compressedStream = new MemoryStream( compressedData );
			using var decompressedStream = new MemoryStream();
			using ( var deflateStream = new DeflateStream( compressedStream, CompressionMode.Decompress ) )
			{
				deflateStream.CopyTo( decompressedStream );
			}

			return MemoryMarshal.Cast<byte, T>( decompressedStream.ToArray().AsSpan() );
		}

		internal static byte[] Compress<T>( Span<T> data ) where T : struct
		{
			using var memoryStream = new MemoryStream();
			using ( var deflateStream = new DeflateStream( memoryStream, CompressionMode.Compress ) )
			{
				deflateStream.Write( MemoryMarshal.AsBytes( data ) );
			}

			return memoryStream.ToArray();
		}
	}
}
