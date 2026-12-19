using Sandbox.Hashing;
using System.IO;
using System.IO.Compression;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;

namespace Sandbox;

public partial class PolygonMesh
{
	MeshBlob _blob;
	internal byte[] PendingData => _blob?.PendingData;

	Geometry LoadGeometry()
	{
		_geometry = new Geometry();
		if ( _blob is { } blob )
		{
			_blob = null;
			blob.ApplyTo( this );
			ComputeFaceTextureParametersFromCoordinates();
		}

		return _geometry;
	}

	object ICloneable.Clone()
	{
		// Only the immutable snapshot is shared. Live meshes need a copy with the original slot indices.
		var blob = _blob;
		if ( PendingData is null )
		{
			using var capture = BlobDataSerializer.IsPersistent ? BlobDataSerializer.Capture() : null;
			blob = MeshBlob.FromBytes( MeshBlob.FromMesh( this ).ToBytes() );
		}

		var clone = new PolygonMesh();
		for ( int i = 0; i < _materialId; i++ )
			clone.AddMaterial( _materialsById[i] );

		if ( PendingData is not null )
			clone._blob = blob;
		else
			clone.ReadGeometry( blob, false );

		return clone;
	}

	void ReadGeometry( MeshBlob blob, bool hasTextureCoords )
	{
		if ( blob is not null )
		{
			if ( blob.CanReuse( _materialId ) )
			{
				_blob = blob;
				return;
			}

			blob.ApplyTo( this );
			hasTextureCoords = blob.TextureCoord.Length > 0;
		}

		if ( !hasTextureCoords )
		{
			// Legacy files stored texture axes and offsets in units of the material's first texture.
			var sizes = Materials.Select( MaterialTextureSize ).ToArray();
			ComputeFaceTextureCoordinatesFromParameters( FaceHandles, Transform, sizes, 0.25f, MaterialTextureSize( DefaultMaterial ) );
		}
		else
		{
			ComputeFaceTextureParametersFromCoordinates();
		}
	}

	public static object JsonRead( ref Utf8JsonReader reader, Type typeToConvert )
	{
		if ( reader.TokenType != JsonTokenType.StartObject )
			throw new JsonException();

		var mesh = new PolygonMesh();
		MeshBlob pending = null;
		var hasTextureCoords = false;
		var legacy = false;

		while ( reader.Read() )
		{
			if ( reader.TokenType == JsonTokenType.EndObject )
			{
				mesh.ReadGeometry( pending, hasTextureCoords );
				mesh.IsDirty = true;
				return mesh;
			}

			if ( reader.TokenType == JsonTokenType.PropertyName )
			{
				var propertyName = reader.GetString();
				reader.Read();

				// Extra fields can override the blob in either order. Apply those in file order as before.
				if ( propertyName != "Materials" && (propertyName != "Data" || pending is not null) )
				{
					legacy = true;
					if ( pending is not null )
					{
						pending.ApplyTo( mesh );
						hasTextureCoords = pending.TextureCoord.Length > 0;
						pending = null;
					}
				}

				if ( propertyName == "Data" )
				{
					var blob = reader.TokenType == JsonTokenType.String
						? MeshBlob.FromBytes( reader.GetBytesFromBase64() )
						: Json.Deserialize<MeshBlob>( ref reader );

					if ( !legacy )
					{
						pending = blob;
					}
					else if ( blob is not null )
					{
						blob.ApplyTo( mesh );
						hasTextureCoords = blob.TextureCoord.Length > 0;
					}
				}

				// Earlier VMAP imports wrote these settings outside the mesh blob.
				else if ( propertyName == "HammerCollisionError" )
					mesh.CollisionTolerance = reader.GetSingle();

				else if ( propertyName == "HammerTriangulationTransform" )
					mesh.TriangulationTransform = Json.Deserialize<Transform>( ref reader );

				// Legacy: Position/Rotation are no longer written. They were world-space values
				// that got overwritten by MeshComponent on enable. Kept for backward compat with
				// old data that may not have TextureCoord and needs these to reconstruct UVs.
				else if ( propertyName == "Position" )
					mesh._transform = mesh.Transform.WithPosition( JsonSerializer.Deserialize<Vector3>( ref reader ) );

				else if ( propertyName == "Rotation" )
					mesh._transform = mesh.Transform.WithRotation( JsonSerializer.Deserialize<Rotation>( ref reader ) );

				else if ( propertyName == nameof( Positions ) )
					mesh.Positions.CopyFrom( JsonSerializer.Deserialize<Vector3[]>( ref reader ) );

				else if ( propertyName == nameof( Blends ) )
					mesh.Blends.CopyFrom( JsonSerializer.Deserialize<Color32[]>( ref reader ) );

				else if ( propertyName == nameof( Colors ) )
					mesh.Colors.CopyFrom( JsonSerializer.Deserialize<Color32[]>( ref reader ) );

				else if ( propertyName == nameof( TextureCoord ) )
				{
					mesh.TextureCoord.CopyFrom( JsonSerializer.Deserialize<Vector2[]>( ref reader ) );
					hasTextureCoords = true;
				}

				// Legacy: Texture parameters are no longer written. They are world-space derived
				// values recomputed at runtime from TextureCoord via ComputeFaceTextureParametersFromCoordinates().
				// Kept for backward compat with old data that lacks TextureCoord.
				else if ( propertyName == nameof( TextureUAxis ) )
					mesh.TextureUAxis.CopyFrom( JsonSerializer.Deserialize<Vector3[]>( ref reader ) );

				else if ( propertyName == nameof( TextureVAxis ) )
					mesh.TextureVAxis.CopyFrom( JsonSerializer.Deserialize<Vector3[]>( ref reader ) );

				else if ( propertyName == nameof( TextureScale ) )
					mesh.TextureScale.CopyFrom( JsonSerializer.Deserialize<Vector2[]>( ref reader ) );

				else if ( propertyName == nameof( TextureOffset ) )
					mesh.TextureOffset.CopyFrom( JsonSerializer.Deserialize<Vector2[]>( ref reader ) );

				else if ( propertyName == nameof( MaterialIndex ) )
					mesh.MaterialIndex.CopyFrom( JsonSerializer.Deserialize<int[]>( ref reader ) );

				else if ( propertyName == nameof( EdgeSmoothing ) )
					mesh.EdgeSmoothing.CopyFrom( JsonSerializer.Deserialize<bool[]>( ref reader ) );

				else if ( propertyName == nameof( EdgeFlags ) )
					mesh.EdgeFlags.CopyFrom( JsonSerializer.Deserialize<int[]>( ref reader ) );

				else if ( propertyName == "Materials" )
				{
					var materials = JsonSerializer.Deserialize<string[]>( ref reader );

					mesh._materialsById.Clear();
					mesh._materialIdsByName.Clear();
					mesh._materialId = 0;

					foreach ( var material in materials )
						mesh.AddMaterial( Material.Load( material ) );
				}

				else if ( propertyName == nameof( mesh.Topology ) )
				{
					if ( reader.TokenType != JsonTokenType.String )
						throw new JsonException( $"Expected a string for the '{nameof( mesh.Topology )}' property." );

					try
					{
						using var ms = new MemoryStream( Convert.FromBase64String( reader.GetString() ) );
						using var zs = new GZipStream( ms, CompressionMode.Decompress );
						using var outStream = new MemoryStream();
						zs.CopyTo( outStream );
						outStream.Position = 0;

						using var br = new BinaryReader( outStream );
						mesh.Topology.Deserialize( br );
					}
					catch
					{
						throw new JsonException( $"Failed to deserialize the '{nameof( mesh.Topology )}' property." );
					}
				}
				else
				{
					reader.Skip();
				}
			}
		}

		throw new JsonException( "JSON object did not end correctly." );
	}

	public static void JsonWrite( object value, Utf8JsonWriter writer )
	{
		if ( value is not PolygonMesh mesh )
			throw new NotImplementedException();

		writer.WriteStartObject();

		// Position, Rotation, TextureUAxis, TextureVAxis, TextureScale, TextureOffset are not
		// serialized because they are world-space dependent and derived at runtime.
		// MeshComponent sets Mesh.Transform = WorldTransform on enable/transform change, which
		// triggers ComputeFaceTextureParametersFromCoordinates() to recompute them from TextureCoord.
		writer.WritePropertyName( "Data" );

		var blob = mesh._blob ?? MeshBlob.FromMesh( mesh );
		if ( BlobDataSerializer.IsActive )
			Json.Serialize( writer, blob );
		else
			writer.WriteBase64StringValue( blob.PendingData ?? blob.ToBytes() );

		if ( mesh._materialsById.Count > 0 )
		{
			writer.WritePropertyName( "Materials" );
			writer.WriteStartArray();
			for ( int i = 0; i < mesh._materialsById.Count; i++ )
				writer.WriteStringValue( SavedName( mesh._materialsById[i] ) );
			writer.WriteEndArray();
		}

		writer.WriteEndObject();
	}

	/// <summary>
	/// A material as a mesh saves it: its resource path, which doesn't depend on the casing it was first loaded with
	/// (its name does, so a prefab and its instance could save the same mesh differently).
	/// </summary>
	static string SavedName( Material material ) => material.ResourcePath is { Length: > 0 } path ? path : material.Name;

	/// <summary>
	/// Heavy <see cref="PolygonMesh"/> data (topology + per-element streams) serialized as a
	/// single binary blob instead of verbose JSON arrays. The payload is a self describing list
	/// of named sections, so individual streams can be added or removed in future versions
	/// without breaking existing files: unknown sections are skipped on read and missing ones
	/// keep their default (empty) value.
	/// </summary>
	private sealed class MeshBlob : BlobData
	{
		public override int Version => 1;

		// Keep the bytes for unchanged saves. Index the sections once; only ApplyTo builds editable streams.
		protected override bool LoadOnDemand => true;
		protected override void ReadSummary( ref Reader reader ) => Deserialize( ref reader );

		// Nested prefabs can load the same mesh from different files. Share only the bytes,
		// before indexing sections, so each blob keeps its own mounted id.
		internal override bool TryDeferLoad( byte[] data ) => base.TryDeferLoad( ShareBytes( data ) );

		static readonly Dictionary<ulong, WeakReference<byte[]>> _payloads = new();
		static int _nextSweep = 1024;

		static byte[] ShareBytes( byte[] data )
		{
			var hash = XxHash3.HashToUInt64( data );
			byte[] existing;
			lock ( _payloads )
			{
				if ( !_payloads.TryGetValue( hash, out var weak ) || !weak.TryGetTarget( out existing ) )
				{
					if ( _payloads.Count >= _nextSweep )
					{
						foreach ( var entry in _payloads )
							if ( !entry.Value.TryGetTarget( out _ ) )
								_payloads.Remove( entry.Key );

						_nextSweep = Math.Max( 1024, _payloads.Count * 2 );
					}

					_payloads[hash] = new( data );
					return data;
				}
			}

			return data.AsSpan().SequenceEqual( existing ) ? existing : data;
		}

		float CollisionTolerance;
		Transform? TriangulationTransform;

		ArraySegment<byte> Topology;
		ReadOnlyMemory<byte> Positions, CornerNormals, SecondaryBlends, Blends, Colors, MaterialIndex, EdgeFlags;
		public ReadOnlyMemory<byte> TextureCoord { get; private set; }
		bool _currentLayout;

		const string SectionTopology = "topology";
		const string SectionPositions = "positions";
		const string SectionBlends = "blends";
		const string SectionColors = "colors";
		const string SectionTextureCoord = "texcoord";
		const string SectionMaterialIndex = "materialindex";
		const string SectionEdgeFlags = "edgeflags";

		const int SectionCount = 7;

		// Set for writing: Serialize reads the mesh's streams in place instead of copies.
		PolygonMesh _source;

		public static MeshBlob FromMesh( PolygonMesh mesh ) => new() { _source = mesh };

		// Older layouts need the normal reader to restore missing streams. Deleted slots and unused
		// materials change the saved indices, so they must also take the normal serialization path.
		public bool CanReuse( int materialCount )
		{
			if ( !_currentLayout || PendingData is null ||
				!HalfEdgeMesh.Mesh.IsCompact( Topology, out var vertices, out var edges, out var faces ) )
				return false;

			if ( Positions.Length != vertices * Unsafe.SizeOf<Vector3>() || TextureCoord.Length != edges * Unsafe.SizeOf<Vector2>() ||
				Colors.Length != edges * Unsafe.SizeOf<Color32>() || Blends.Length != Colors.Length || EdgeFlags.Length != edges * sizeof( int ) ||
				(!CornerNormals.IsEmpty && CornerNormals.Length != edges * Unsafe.SizeOf<Vector3>()) ||
				(!SecondaryBlends.IsEmpty && SecondaryBlends.Length != Colors.Length) ||
				MaterialIndex.Length != faces * sizeof( int ) || materialCount > faces )
				return false;

			Span<bool> used = materialCount <= 128 ? stackalloc bool[materialCount] : new bool[materialCount];
			used.Clear();
			foreach ( var id in MemoryMarshal.Cast<byte, int>( MaterialIndex.Span ) )
			{
				if ( id < 0 ) continue;
				if ( id >= materialCount ) return false;
				used[id] = true;
			}

			return !used.Contains( false );
		}

		internal override bool ReferenceOnly => true;
		private protected override bool HashesContent => true;

		// IsDirty is cleared by rendering and some edits only touch individual streams.
		// Cover every stream written by Serialize, including the optional sections.
		private protected override ulong HashContent()
		{
			static ulong Add<T>( ulong hash, ReadOnlySpan<T> data ) where T : unmanaged =>
				XxHash3.HashToUInt64( MemoryMarshal.AsBytes( data ), (long)hash );

			var mesh = _source;
			var hash = mesh.Topology.HashTopology();
			hash = Add<float>( hash, [mesh.CollisionTolerance] );
			if ( mesh.TriangulationTransform is { } t )
			{
				hash = Add<Vector3>( hash, [t.Position, t.Scale] );
				hash = Add<Rotation>( hash, [t.Rotation] );
			}
			hash = Add<Vector3>( hash, mesh.CornerNormals is null ? default : mesh.CornerNormals.AsSpan() );
			hash = Add<Color32>( hash, mesh.SecondaryBlends is null ? default : mesh.SecondaryBlends.AsSpan() );
			hash = Add( hash, mesh.Positions.AsSpan() );
			hash = Add( hash, mesh.Blends.AsSpan() );
			hash = Add( hash, mesh.Colors.AsSpan() );
			hash = Add( hash, mesh.TextureCoord.AsSpan() );
			hash = Add( hash, mesh.MaterialIndex.AsSpan() );
			return Add( hash, mesh.EdgeFlags.AsSpan() );
		}

		public void ApplyTo( PolygonMesh mesh )
		{
			// Earlier VMAP imports can supply these settings outside Data, in either order.
			bool hasOverrides = mesh.CollisionTolerance != 0 || mesh.TriangulationTransform.HasValue;

			using ( var ms = new MemoryStream( Topology.Array, Topology.Offset, Topology.Count, writable: false ) )
			using ( var br = new BinaryReader( ms ) )
			{
				mesh.Topology.Deserialize( br );
			}

			mesh.Positions.CopyFrom( MemoryMarshal.Cast<byte, Vector3>( Positions.Span ) );
			if ( CollisionTolerance > 0 ) mesh.CollisionTolerance = CollisionTolerance;
			if ( TriangulationTransform.HasValue ) mesh.TriangulationTransform = TriangulationTransform;
			mesh.Blends.CopyFrom( MemoryMarshal.Cast<byte, Color32>( Blends.Span ) );
			if ( !CornerNormals.IsEmpty ) mesh.EnsureCornerNormals().CopyFrom( MemoryMarshal.Cast<byte, Vector3>( CornerNormals.Span ) );
			if ( !SecondaryBlends.IsEmpty ) mesh.EnsureSecondaryBlends().CopyFrom( MemoryMarshal.Cast<byte, Color32>( SecondaryBlends.Span ) );
			mesh.Colors.CopyFrom( MemoryMarshal.Cast<byte, Color32>( Colors.Span ) );
			mesh.TextureCoord.CopyFrom( MemoryMarshal.Cast<byte, Vector2>( TextureCoord.Span ) );
			mesh.MaterialIndex.CopyFrom( MemoryMarshal.Cast<byte, int>( MaterialIndex.Span ) );
			mesh.EdgeFlags.CopyFrom( MemoryMarshal.Cast<byte, int>( EdgeFlags.Span ) );

			// Bind a fresh writer to the live mesh without retaining the original bytes.
			if ( !hasOverrides && StoredId is { } id )
			{
				mesh._blob = FromMesh( mesh );
				mesh._blob.Keep( id, null );
			}
		}

		public override void Serialize( ref Writer writer )
		{
			ref var stream = ref writer.Stream;
			var mesh = _source ?? throw new InvalidOperationException( "Mesh blobs are only written from a mesh" );
			mesh.CleanupUnusedMaterials();
			// Undo and tool copies must keep the original indices held by selections.
			var (vertices, edges, faces) = mesh.Topology.GetSlots( BlobDataSerializer.IsPersistent );
			var cornerNormals = edges.Count == 0 || mesh.CornerNormals is null ? default : mesh.CornerNormals.AsSpan();
			var secondaryBlends = edges.Count == 0 || mesh.SecondaryBlends is null ? default : mesh.SecondaryBlends.AsSpan();

			stream.Write( SectionCount + (secondaryBlends.Length > 0 ? 1 : 0) + (cornerNormals.Length > 0 ? 1 : 0)
				+ (mesh.CollisionTolerance > 0 ? 1 : 0) + (mesh.TriangulationTransform.HasValue ? 1 : 0) );
			if ( mesh.CollisionTolerance > 0 )
			{
				stream.Write( "collisiontolerance" );
				stream.Write( sizeof( float ) );
				stream.Write( mesh.CollisionTolerance );
			}
			if ( mesh.TriangulationTransform is { } t )
			{
				stream.Write( "triangulationtransform" );
				stream.Write( 10 * sizeof( float ) );
				stream.Write( t.Position );
				stream.Write( t.Rotation );
				stream.Write( t.Scale );
			}
			if ( cornerNormals.Length > 0 ) WriteSection( ref stream, "cornernormals", cornerNormals, edges );
			if ( secondaryBlends.Length > 0 ) WriteSection( ref stream, "secondaryblends", secondaryBlends, edges );

			stream.Write( SectionTopology );
			mesh.Topology.Serialize( ref stream, vertices, edges, faces );

			WriteSection( ref stream, SectionPositions, mesh.Positions.AsSpan(), vertices );
			WriteSection( ref stream, SectionBlends, mesh.Blends.AsSpan(), edges );
			WriteSection( ref stream, SectionColors, mesh.Colors.AsSpan(), edges );
			WriteSection( ref stream, SectionTextureCoord, mesh.TextureCoord.AsSpan(), edges );
			WriteSection( ref stream, SectionMaterialIndex, mesh.MaterialIndex.AsSpan(), faces );
			WriteSection( ref stream, SectionEdgeFlags, mesh.EdgeFlags.AsSpan(), edges );
		}

		public override void Deserialize( ref Reader reader )
		{
			ref var stream = ref reader.Stream;

			int sectionCount = stream.Read<int>();
			_currentLayout = true;
			int previous = -1, required = 0;
			for ( int i = 0; i < sectionCount; i++ )
			{
				var name = stream.Read<string>();
				int length = stream.Read<int>();
				if ( (uint)length > stream.ReadRemaining )
					throw new JsonException( $"Invalid mesh section length for {name}" );

				var section = new ArraySegment<byte>( reader.Data, stream.Position, length );
				int order;
				switch ( name )
				{
					case "collisiontolerance" or "hammercollisionerror" when length == sizeof( float ):
						CollisionTolerance = stream.Read<float>();
						_currentLayout &= name == "collisiontolerance" && CollisionTolerance > 0;
						order = 0;
						break;
					case "triangulationtransform" or "hammertriangulationtransform" when length == 10 * sizeof( float ):
						TriangulationTransform = new Transform( stream.Read<Vector3>(), stream.Read<Rotation>(), stream.Read<Vector3>() );
						_currentLayout &= name == "triangulationtransform";
						order = 1;
						break;
					case "cornernormals": CornerNormals = ReadSection<Vector3>( section ); order = 2; break;
					case "secondaryblends": SecondaryBlends = ReadSection<Color32>( section ); order = 3; break;
					case SectionTopology: Topology = section; order = 4; break;
					case SectionPositions: Positions = ReadSection<Vector3>( section ); order = 5; break;
					case SectionBlends: Blends = ReadSection<Color32>( section ); order = 6; break;
					case SectionColors: Colors = ReadSection<Color32>( section ); order = 7; break;
					case SectionTextureCoord: TextureCoord = ReadSection<Vector2>( section ); order = 8; break;
					case SectionMaterialIndex: MaterialIndex = ReadSection<int>( section ); order = 9; break;
					case SectionEdgeFlags: EdgeFlags = ReadSection<int>( section ); order = 10; break;
					default: _currentLayout = false; order = -1; break;
				}

				// Byte reuse requires the writer's section order and every mandatory stream.
				_currentLayout &= order > previous;
				if ( order >= 4 ) required++;
				else if ( length == 0 ) _currentLayout = false;
				previous = order;
				stream.Position = section.Offset + length;
			}

			_currentLayout &= required == SectionCount && stream.ReadRemaining == 0;
		}

		static void WriteSection<T>( ref ByteStream stream, string name, ReadOnlySpan<T> data, HalfEdgeMesh.Mesh.Slots slots ) where T : unmanaged
		{
			stream.Write( name );
			stream.Write( slots.Count * Unsafe.SizeOf<T>() );
			if ( slots.Map is null )
			{
				stream.Write( data );
				return;
			}

			for ( int i = 0; i < data.Length; i++ )
				if ( slots.Map[i] >= 0 ) stream.Write( data[i] );
		}

		static ReadOnlyMemory<byte> ReadSection<T>( ArraySegment<byte> section ) where T : unmanaged
		{
			if ( section.Count % Unsafe.SizeOf<T>() != 0 )
				throw new JsonException( $"Mesh blob section is {section.Count} bytes, not a multiple of {typeof( T ).Name} ({Unsafe.SizeOf<T>()} bytes)" );

			return section;
		}

		public byte[] ToBytes()
		{
			var stream = ByteStream.Create( 4096 );
			try
			{
				stream.Write( Version );
				var writer = new Writer { Stream = stream };
				Serialize( ref writer );
				stream = writer.Stream;
				return stream.ToArray();
			}
			finally
			{
				stream.Dispose();
			}
		}

		public static MeshBlob FromBytes( byte[] data )
		{
			var blob = new MeshBlob();
			if ( !blob.TryDeferLoad( data ) )
				BlobDataSerializer.LoadInto( blob, data );
			return blob;
		}
	}
}
