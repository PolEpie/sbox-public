using System;

namespace SceneTests.Components;

[TestClass]
public class TerrainComponentTest
{
	/// <summary>
	/// Builds a small TerrainStorage for component tests: 64x64 heightmap, 6400 world
	/// units across (100 units per cell) and 1000 units of height range, so a raw
	/// height of ushort.MaxValue maps to exactly 1000 world units.
	/// </summary>
	static TerrainStorage CreateSmallStorage()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 64 );
		storage.TerrainSize = 6400.0f;
		storage.TerrainHeight = 1000.0f;
		return storage;
	}

	/// <summary>
	/// Raises the square vertex region [16..47] on both axes of a 64x64 heightmap to the
	/// maximum raw height. The region is symmetric so the result is identical regardless
	/// of row/column transposition.
	/// </summary>
	static void RaiseCenterPlateau( TerrainStorage storage )
	{
		for ( int row = 16; row < 48; row++ )
		{
			for ( int col = 16; col < 48; col++ )
			{
				storage.HeightMap[row * 64 + col] = ushort.MaxValue;
			}
		}
	}

	/// <summary>
	/// CompactTerrainMaterial packs base texture id (5 bits), overlay texture id (5 bits),
	/// blend factor (8 bits) and the hole flag (1 bit) into one uint: the packed value is
	/// bit-exact, a value round trips through the packed constructor, field writes clip to
	/// their bit width without disturbing neighboring fields, and material 0 packs to zero.
	/// </summary>
	[TestMethod]
	public void CompactMaterialBitPacking()
	{
		var material = new CompactTerrainMaterial( baseTextureId: 3, overlayTextureId: 5, blendFactor: 200, isHole: true );

		Assert.AreEqual( (byte)3, material.BaseTextureId );
		Assert.AreEqual( (byte)5, material.OverlayTextureId );
		Assert.AreEqual( (byte)200, material.BlendFactor );
		Assert.IsTrue( material.IsHole );
		Assert.AreEqual( 3u | (5u << 5) | (200u << 10) | (1u << 18), material.Packed, "Packed layout is base|overlay<<5|blend<<10|hole<<18" );

		var unpacked = new CompactTerrainMaterial( material.Packed );
		Assert.AreEqual( (byte)3, unpacked.BaseTextureId, "Packed value should round trip" );
		Assert.AreEqual( (byte)5, unpacked.OverlayTextureId );
		Assert.AreEqual( (byte)200, unpacked.BlendFactor );
		Assert.IsTrue( unpacked.IsHole );

		unpacked.BaseTextureId = 255;
		Assert.AreEqual( (byte)31, unpacked.BaseTextureId, "Base texture id is 5 bits, writes clip to 31" );
		Assert.AreEqual( (byte)5, unpacked.OverlayTextureId, "Writing one field should not disturb the others" );
		Assert.IsTrue( unpacked.IsHole );

		Assert.AreEqual( 0u, new CompactTerrainMaterial( 0 ).Packed, "Material 0 packs to zero" );
	}

	/// <summary>
	/// A programmatically created TerrainStorage starts as a 512 resolution terrain that is
	/// 20000 units across and 10000 units tall, with full-size height and control maps -
	/// the control map filled with packed material 0 (zero) and no materials. SetResolution
	/// reallocates both maps to the new square size.
	/// </summary>
	[TestMethod]
	public void StorageDefaultsAndResolution()
	{
		var storage = new TerrainStorage();

		Assert.AreEqual( 512, storage.Resolution, "Default resolution is pinned" );
		Assert.AreEqual( 20000.0f, storage.TerrainSize );
		Assert.AreEqual( 10000.0f, storage.TerrainHeight );
		Assert.AreEqual( 512 * 512, storage.HeightMap.Length );
		Assert.AreEqual( 512 * 512, storage.ControlMap.Length );
		Assert.AreEqual( (ushort)0, storage.HeightMap[0], "Heights start flat at zero" );
		Assert.AreEqual( 0u, storage.ControlMap[0], "Control map starts as packed material 0" );
		Assert.AreEqual( 0, storage.Materials.Count, "No materials by default" );
		Assert.IsNotNull( storage.MaterialSettings );
		Assert.IsTrue( storage.MaterialSettings.HeightBlendEnabled, "Height blending defaults on" );
		Assert.AreEqual( 0.87f, storage.MaterialSettings.HeightBlendSharpness, 0.001f );

		storage.SetResolution( 64 );

		Assert.AreEqual( 64, storage.Resolution );
		Assert.AreEqual( 64 * 64, storage.HeightMap.Length, "SetResolution reallocates the height map" );
		Assert.AreEqual( 64 * 64, storage.ControlMap.Length, "SetResolution reallocates the control map" );
	}

	/// <summary>
	/// TerrainMaterialSettings raises OnChanged only when a property actually changes
	/// value - writing the current value back is silent for the bool, the float and
	/// the sampler state.
	/// </summary>
	[TestMethod]
	public void StorageMaterialSettingsChangeEvents()
	{
		var storage = new TerrainStorage();
		var changes = 0;
		storage.MaterialSettings.OnChanged += () => changes++;

		storage.MaterialSettings.HeightBlendEnabled = true;
		Assert.AreEqual( 0, changes, "Writing the same bool value should not notify" );

		storage.MaterialSettings.HeightBlendEnabled = false;
		Assert.AreEqual( 1, changes, "Changing the bool should notify" );

		storage.MaterialSettings.HeightBlendSharpness = 0.87f;
		Assert.AreEqual( 1, changes, "Writing the same float value should not notify" );

		storage.MaterialSettings.HeightBlendSharpness = 0.25f;
		Assert.AreEqual( 2, changes, "Changing the float should notify" );
	}

	/// <summary>
	/// A programmatic TerrainMaterial has pinned defaults - the default source images, unit
	/// scales and no surface. NoTiling is the only flag source, HasHeightTexture flips once
	/// the height image differs from the default, and the materials list on the storage is
	/// plain in-memory state.
	/// </summary>
	[TestMethod]
	public void StorageMaterialsListState()
	{
		var storage = new TerrainStorage();
		var material = new TerrainMaterial();

		Assert.AreEqual( "materials/default/default_color.tga", material.AlbedoImage, "Default albedo image is pinned" );
		Assert.AreEqual( 1.0f, material.UVScale );
		Assert.AreEqual( 0.0f, material.Metalness );
		Assert.AreEqual( 1.0f, material.NormalStrength );
		Assert.AreEqual( 1.0f, material.HeightBlendStrength );
		Assert.AreEqual( 0.0f, material.DisplacementScale );
		Assert.IsFalse( material.NoTiling );
		Assert.AreEqual( TerrainFlags.None, material.Flags );
		Assert.IsFalse( material.HasHeightTexture, "The default height image does not count as a height texture" );
		Assert.IsNull( material.Surface );
		Assert.IsNull( material.BCRTexture, "Generated textures only exist for materials loaded from disk" );
		Assert.IsNull( material.NHOTexture );

		material.NoTiling = true;
		Assert.AreEqual( TerrainFlags.NoTile, material.Flags, "NoTiling maps onto the NoTile flag" );

		material.HeightImage = "materials/custom/height.tga";
		Assert.IsTrue( material.HasHeightTexture, "A non-default height image enables displacement" );

		storage.Materials.Add( material );
		Assert.AreEqual( 1, storage.Materials.Count );
		Assert.AreSame( material, storage.Materials[0] );
	}

	/// <summary>
	/// TerrainStorage uses its own save format: the height and control maps serialize into
	/// a binary blob sidecar (BinaryData) referenced from the JSON by a $blob guid, while
	/// the scalar settings live in the JSON. Serialize + LoadFromJson with the captured
	/// blob bytes reproduces resolution, sizes, settings and bit-exact map contents.
	/// </summary>
	[TestMethod]
	public void StorageBlobSerializationRoundTrip()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 32 );
		storage.TerrainSize = 4321.0f;
		storage.TerrainHeight = 765.0f;
		storage.MaterialSettings.HeightBlendEnabled = false;
		storage.MaterialSettings.HeightBlendSharpness = 0.25f;

		for ( int i = 0; i < storage.HeightMap.Length; i++ )
		{
			storage.HeightMap[i] = (ushort)((i * 7) % 65536);
			storage.ControlMap[i] = (uint)(i * 13);
		}

		var json = storage.Serialize().ToJsonString();
		var blob = storage.BinaryData;

		Assert.IsNotNull( blob, "Serializing should capture the maps into binary blob data" );
		Assert.IsTrue( blob.Length > 0 );
		Assert.IsTrue( json.Contains( "$blob" ), "The JSON should reference the maps by blob guid" );

		var loaded = new TerrainStorage();
		loaded.BinaryData = blob;
		loaded.LoadFromJson( json );

		Assert.AreEqual( 32, loaded.Resolution );
		Assert.AreEqual( 4321.0f, loaded.TerrainSize );
		Assert.AreEqual( 765.0f, loaded.TerrainHeight );
		Assert.IsFalse( loaded.MaterialSettings.HeightBlendEnabled );
		Assert.AreEqual( 0.25f, loaded.MaterialSettings.HeightBlendSharpness, 0.001f );
		Assert.AreEqual( 0, loaded.Materials.Count );
		Assert.IsTrue( loaded.HeightMap.SequenceEqual( storage.HeightMap ), "Height map should round trip bit-exact through the blob" );
		Assert.IsTrue( loaded.ControlMap.SequenceEqual( storage.ControlMap ), "Control map should round trip bit-exact through the blob" );
	}

	/// <summary>
	/// Loaded maps stay compressed until first read, and an untouched storage saves the bytes it was
	/// loaded from. Reading and editing a map after load must still be what gets saved.
	/// </summary>
	[TestMethod]
	public void LoadedStorageSavesUntouchedMapsAsIsAndEditedMapsAsEdited()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 32 );
		for ( int i = 0; i < storage.HeightMap.Length; i++ )
		{
			storage.HeightMap[i] = (ushort)((i * 7) % 65536);
			storage.ControlMap[i] = (uint)(i * 13);
		}

		var json = storage.Serialize().ToJsonString();
		var blob = storage.BinaryData;

		static TerrainStorage Load( string j, byte[] b )
		{
			var loaded = new TerrainStorage();
			loaded.BinaryData = b;
			loaded.LoadFromJson( j );
			return loaded;
		}

		var untouched = Load( json, blob );
		Assert.AreEqual( 32, untouched.Resolution, "Loading keeps the stored resolution" );
		var untouchedJson = untouched.Serialize().ToJsonString();
		CollectionAssert.AreEqual( blob, untouched.BinaryData, "An untouched storage saves the same blob" );

		var edited = Load( json, blob );
		edited.HeightMap[5] = 12345;
		edited.ControlMap[6] = 54321;
		var editedJson = edited.Serialize().ToJsonString();
		var reloaded = Load( editedJson, edited.BinaryData );

		Assert.AreEqual( 12345, reloaded.HeightMap[5], "A height edit after load is saved" );
		Assert.AreEqual( 54321u, reloaded.ControlMap[6], "A control edit after load is saved" );
		Assert.AreEqual( storage.HeightMap[4], reloaded.HeightMap[4] );
		Assert.AreEqual( untouchedJson, json, "Untouched settings serialize the same" );
	}

	/// <summary>
	/// Version 2 terrains stored their maps as base64 deflate data in the json. Upgrading keeps that
	/// data compressed instead of inflating it on every load; the maps must still read and save exactly.
	/// </summary>
	[TestMethod]
	public void LegacyBase64TerrainLoadsAndResavesExactly()
	{
		const int resolution = 16;
		var heights = Enumerable.Range( 0, resolution * resolution ).Select( i => (ushort)(i * 31) ).ToArray();
		var controls = Enumerable.Range( 0, resolution * resolution ).Select( i => (uint)(i * 977) ).ToArray();

		static string Deflate<T>( T[] data ) where T : unmanaged
		{
			using var output = new System.IO.MemoryStream();
			using ( var deflate = new System.IO.Compression.DeflateStream( output, System.IO.Compression.CompressionMode.Compress ) )
				deflate.Write( System.Runtime.InteropServices.MemoryMarshal.AsBytes( data.AsSpan() ) );
			return System.Convert.ToBase64String( output.ToArray() );
		}

		var legacyJson = new System.Text.Json.Nodes.JsonObject
		{
			["__version"] = 2,
			["Maps"] = new System.Text.Json.Nodes.JsonObject { ["heightmap"] = Deflate( heights ), ["splatmap"] = Deflate( controls ) },
			["Resolution"] = resolution,
			["TerrainSize"] = 1000.0f,
			["TerrainHeight"] = 100.0f,
		}.ToJsonString();

		var legacy = new TerrainStorage();
		legacy.LoadFromJson( legacyJson );

		Assert.AreEqual( resolution, legacy.Resolution );

		// Save before anything reads the maps, so the still-compressed legacy data is what gets written
		var json = legacy.Serialize().ToJsonString();
		var reloaded = new TerrainStorage();
		reloaded.BinaryData = legacy.BinaryData;
		reloaded.LoadFromJson( json );

		CollectionAssert.AreEqual( heights, legacy.HeightMap );
		CollectionAssert.AreEqual( controls, legacy.ControlMap );

		CollectionAssert.AreEqual( heights, reloaded.HeightMap, "Saving an upgraded terrain keeps its heights" );
		CollectionAssert.AreEqual( controls, reloaded.ControlMap, "Saving an upgraded terrain keeps its control map" );
	}

	/// <summary>
	/// A tiled map decodes to what was encoded, tile by tile and as a rectangle across tile borders, and a tile of one value
	/// is stored as that value alone. The resolution isn't a multiple of the tile size, so the last tiles are partial.
	/// </summary>
	[TestMethod]
	public void TiledMapRoundTripsWholeAndByRegion()
	{
		const int res = 1100;
		var source = new uint[res * res];
		for ( int y = 0; y < res; y++ )
			for ( int x = 0; x < res; x++ )
				source[y * res + x] = x < 512 && y < 512 ? 7u : (uint)(x * 31 + y * 17);

		var map = TerrainTiledMap.Encode( source );
		Assert.AreEqual( 9, map.TileCount );
		Assert.IsTrue( map.IsUniform( 0 ), "The first tile is one value" );
		Assert.AreEqual( 7u, map.UniformValue( 0 ) );
		Assert.IsFalse( map.IsUniform( 1 ) );

		var stream = ByteStream.Create( map.SerializedLength );
		map.Write( ref stream );
		Assert.AreEqual( map.SerializedLength, stream.ToArray().Length, "SerializedLength is what Write adds" );

		var reader = ByteStream.CreateReader( stream.ToArray() );
		var read = TerrainTiledMap.Read( ref reader );
		stream.Dispose();
		reader.Dispose();

		CollectionAssert.AreEqual( source, read.Inflate<uint>() );

		// Spans four tiles, ending inside the partial ones
		var region = new uint[200 * 150];
		read.ReadRegion( 450, 480, 200, 150, region, 0, 200 );
		for ( int y = 0; y < 150; y++ )
			for ( int x = 0; x < 200; x++ )
				Assert.AreEqual( source[(480 + y) * res + 450 + x], region[y * 200 + x] );

		var corner = new uint[60 * 60];
		read.ReadRegion( res - 60, res - 60, 60, 60, corner, 0, 60 );
		Assert.AreEqual( source[(res - 1) * res + res - 1], corner[60 * 60 - 1] );
	}

	/// <summary>
	/// A flat, single-material terrain is a few uniform tiles: saving it costs next to nothing however big it is.
	/// </summary>
	[TestMethod]
	public void UntouchedTerrainSavesAlmostNothing()
	{
		var storage = new TerrainStorage();
		storage.SetResolution( 2048 );
		storage.Serialize();

		Assert.IsTrue( storage.BinaryData.Length < 20000, $"A uniform 2048² terrain saved as {storage.BinaryData.Length} bytes" );
	}

	/// <summary>
	/// A block of the overview keeps the two materials covering most of it, mixed by their share, where picking one texel
	/// would show whichever one that texel happened to be. It's saved with the terrain and read back without the control map.
	/// </summary>
	[TestMethod]
	public void ControlOverviewKeepsTheMajorityMaterials()
	{
		const int res = 64, d = 16;
		var control = new uint[res * res];
		control.AsSpan().Fill( new CompactTerrainMaterial( 9 ).Packed );

		// Block (0, 0): three quarters material 3, a quarter material 5
		for ( int y = 0; y < d; y++ )
			for ( int x = 0; x < d; x++ )
				control[y * res + x] = new CompactTerrainMaterial( (byte)(x < d / 4 ? 5 : 3) ).Packed;

		var overview = TerrainControlOverview.Build( control, res, d );
		Assert.AreEqual( 16, overview.Length );

		var mixed = new CompactTerrainMaterial( overview[0] );
		Assert.AreEqual( 3, mixed.BaseTextureId );
		Assert.AreEqual( 5, mixed.OverlayTextureId );
		Assert.AreEqual( 64.0, (double)mixed.BlendFactor, 1.0 );

		var plain = new CompactTerrainMaterial( overview[1] );
		Assert.AreEqual( 9, plain.BaseTextureId );
		Assert.AreEqual( 0, plain.BlendFactor );

		var storage = new TerrainStorage();
		storage.SetResolution( res );
		storage.ControlMap = control;
		var json = storage.Serialize().ToJsonString();

		var loaded = new TerrainStorage();
		loaded.BinaryData = storage.BinaryData;
		loaded.LoadFromJson( json );
		CollectionAssert.AreEqual( overview, loaded.GetControlOverview( d ) );
	}

	/// <summary>
	/// Terrain component defaults and property clamps, exercised on a disabled component so
	/// no scene object or GPU resources are touched: it is always a concave static collider,
	/// shadows default to Off (unlike ModelRenderer), the clipmap properties clamp to their
	/// documented ranges except SubdivisionLodCount which is unclamped, and the size
	/// properties read zero / ignore writes until a storage is assigned, after which they
	/// write through to the storage.
	/// </summary>
	[TestMethod]
	public void ComponentDefaultsAndClampsWhileDisabled()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );

		Assert.IsTrue( terrain.IsConcave, "Terrain is always concave" );
		Assert.IsTrue( terrain.Static, "Concave colliders are forced static" );
		terrain.Static = false;
		Assert.IsTrue( terrain.Static, "The static flag cannot be turned off on a concave collider" );

		Assert.IsNull( terrain.Storage );
		Assert.IsTrue( terrain.EnableCollision );
		Assert.AreEqual( ModelRenderer.ShadowRenderType.Off, terrain.RenderType, "Terrain defaults to not casting shadows" );
		Assert.AreEqual( 6, terrain.ClipMapLodLevels );
		Assert.AreEqual( 256, terrain.ClipMapLodExtentTexels );
		Assert.AreEqual( 1, terrain.SubdivisionFactor );

		Assert.AreEqual( 0.0f, terrain.TerrainSize, "Size reads zero with no storage" );
		Assert.AreEqual( 0.0f, terrain.TerrainHeight );
		terrain.TerrainSize = 5000.0f;
		Assert.AreEqual( 0.0f, terrain.TerrainSize, "Size writes are ignored with no storage" );

		terrain.ClipMapLodLevels = 0;
		Assert.AreEqual( 1, terrain.ClipMapLodLevels, "LOD levels clamp to a minimum of 1" );
		terrain.ClipMapLodLevels = 12;
		Assert.AreEqual( 8, terrain.ClipMapLodLevels, "LOD levels clamp to a maximum of 8" );

		terrain.ClipMapLodExtentTexels = 8;
		Assert.AreEqual( 16, terrain.ClipMapLodExtentTexels, "Extent texels clamp to a minimum of 16" );
		terrain.ClipMapLodExtentTexels = 4096;
		Assert.AreEqual( 2048, terrain.ClipMapLodExtentTexels, "Extent texels clamp to a maximum of 2048" );

		terrain.SubdivisionFactor = 0;
		Assert.AreEqual( 1, terrain.SubdivisionFactor, "Subdivision factor clamps to 1..4" );
		terrain.SubdivisionFactor = 9;
		Assert.AreEqual( 4, terrain.SubdivisionFactor );

		var storage = CreateSmallStorage();
		terrain.Storage = storage;

		Assert.AreEqual( 6400.0f, terrain.TerrainSize, "Size reads through to the storage" );
		Assert.AreEqual( 1000.0f, terrain.TerrainHeight );
		terrain.TerrainSize = 1234.0f;
		terrain.TerrainHeight = 777.0f;
		Assert.AreEqual( 1234.0f, storage.TerrainSize, "Size writes through to the storage" );
		Assert.AreEqual( 777.0f, storage.TerrainHeight );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Clipmap settings written to an enabled terrain that has no storage yet - as a scene's terrain deserializes, its
	/// clipmap settings before its storage - are kept without making a clipmap (which threw reading the missing storage).
	/// Once it has storage, a setting rebuilds the clipmap it made.
	/// </summary>
	[TestMethod]
	public void ClipmapSettingsBeforeStorageMakeNoClipmap()
	{
		TestGraphics.Require();

		var scene = new Scene();
		using var sceneScope = scene.Push();

		var baseline = scene.SceneWorld.SceneObjects.Count();
		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>();
		Assert.IsTrue( terrain.Active );
		Assert.IsNull( terrain.Storage );

		terrain.ClipMapLodLevels = 4;
		terrain.ClipMapLodExtentTexels = 128;
		terrain.SubdivisionFactor = 2;

		Assert.AreEqual( 4, terrain.ClipMapLodLevels );
		Assert.AreEqual( 128, terrain.ClipMapLodExtentTexels );
		Assert.AreEqual( 2, terrain.SubdivisionFactor );
		Assert.AreEqual( baseline, scene.SceneWorld.SceneObjects.Count(), "no clipmap without storage" );

		terrain.Storage = CreateSmallStorage();
		Assert.AreEqual( baseline + 1, scene.SceneWorld.SceneObjects.Count(), "the clipmap, once there's storage" );

		terrain.ClipMapLodLevels = 5;
		Assert.AreEqual( baseline + 1, scene.SceneWorld.SceneObjects.Count(), "a setting rebuilds the one clipmap" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Terrain component configuration - collision switch, clipmap settings, shadow mode,
	/// material override and inherited collider surface overrides - survives a GameObject
	/// serialize/deserialize round trip, including the disabled state. The storage was
	/// created in code so it has no resource path: it serializes as a null reference and
	/// the deserialized component comes back with no storage.
	/// </summary>
	[TestMethod]
	public void ComponentSerializationRoundTrip()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var mat = Material.Load( "materials/default/white.vmat" );

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = CreateSmallStorage();
		terrain.EnableCollision = false;
		terrain.ClipMapLodLevels = 4;
		terrain.ClipMapLodExtentTexels = 128;
		terrain.SubdivisionFactor = 2;
		terrain.RenderType = ModelRenderer.ShadowRenderType.ShadowsOnly;
		terrain.MaterialOverride = mat;
		terrain.Friction = 0.25f;

		var clone = RenderTestUtility.SerializeRoundTrip( scene, go );
		var loaded = clone.Components.Get<Terrain>( true );

		Assert.IsNotNull( loaded, "Deserialized GameObject should have a Terrain" );
		Assert.IsFalse( loaded.Enabled, "The disabled state should round trip" );
		Assert.IsNull( loaded.Storage, "A pathless programmatic storage serializes as null and does not survive" );
		Assert.IsFalse( loaded.EnableCollision );
		Assert.AreEqual( 4, loaded.ClipMapLodLevels );
		Assert.AreEqual( 128, loaded.ClipMapLodExtentTexels );
		Assert.AreEqual( 2, loaded.SubdivisionFactor );
		Assert.AreEqual( ModelRenderer.ShadowRenderType.ShadowsOnly, loaded.RenderType );
		Assert.AreEqual( mat.Name, loaded.MaterialOverride?.Name, "Material override should round trip by path" );
		Assert.AreEqual( 0.25f, loaded.Friction );

		clone.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Enabling a Terrain with a storage builds a heightfield physics shape on a static
	/// keyframe body. The collider's local bounds come from the heightfield content: the
	/// ground plane spans (resolution-1) x cell size on the two ground axes and the raised
	/// plateau reaches the full terrain height on the up axis. In the test host the render
	/// system is the empty device, so the clipmap scene object is never created - GpuBuffer
	/// handles are invalid and the buffer upload inside OnEnabled throws, which the enable
	/// callback batch swallows after the collider was already built - but the CPU-side
	/// height and control map textures do get created. Disabling tears down the shapes,
	/// the keyframe body and the texture maps.
	/// </summary>
	[TestMethod]
	public void EnableWithStorageBuildsHeightfieldCollider()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		RaiseCenterPlateau( storage );

		var sceneObjectBaseline = scene.SceneWorld.SceneObjects.Count();

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;

		Assert.AreEqual( 0, terrain.Shapes.Count, "No shapes while disabled" );

		terrain.Enabled = true;

		Assert.IsTrue( terrain.Active );
		Assert.AreEqual( 1, terrain.Shapes.Count, "Enabling should build one heightfield shape" );

		var shape = terrain.Shapes[0];
		Assert.IsTrue( shape.IsValid() );
		Assert.AreSame( terrain, shape.Collider, "The shape should link back to the terrain collider" );
		Assert.IsFalse( shape.IsTrigger );

		Assert.IsTrue( terrain.KeyBody.IsValid(), "Terrain collides through a keyframe body" );
		Assert.AreEqual( PhysicsBodyType.Static, terrain.KeyBody.BodyType, "A concave collider is a static body" );

		// Body-space heightfield bounds: 63 cells x 100 units on the ground axes, plateau
		// height of exactly TerrainHeight on the up axis (raw 65535 * 1000 / 65535).
		Assert.AreEqual( 0.0f, terrain.LocalBounds.Mins.x, 1.0f );
		Assert.AreEqual( 0.0f, terrain.LocalBounds.Mins.y, 1.0f );
		Assert.AreEqual( 0.0f, terrain.LocalBounds.Mins.z, 1.0f );
		Assert.AreEqual( 6300.0f, terrain.LocalBounds.Maxs.x, 1.0f, "Ground axis spans (resolution-1) * cell size" );
		Assert.AreEqual( 1000.0f, terrain.LocalBounds.Maxs.y, 1.0f, "The plateau reaches the full terrain height" );
		Assert.AreEqual( 6300.0f, terrain.LocalBounds.Maxs.z, 1.0f );

		Assert.AreEqual( sceneObjectBaseline + (Graphics.IsAvailable ? 1 : 0), scene.SceneWorld.SceneObjects.Count() );

		if ( Graphics.IsAvailable )
		{
			Assert.IsNotNull( terrain.HeightMap );
			Assert.AreEqual( 64, terrain.HeightMap.Width );
			Assert.AreEqual( 64, terrain.HeightMap.Height );
			Assert.IsNotNull( terrain.ControlMap );
		}
		else
		{
			Assert.IsNull( terrain.HeightMap );
			Assert.IsNull( terrain.ControlMap );
		}

		scene.GameTick();

		Assert.IsTrue( shape.IsValid(), "The shape survives ticking" );

		terrain.Enabled = false;

		Assert.AreEqual( 0, terrain.Shapes.Count, "Disabling should destroy the shapes" );
		Assert.IsNull( terrain.KeyBody, "Disabling should destroy the keyframe body" );
		Assert.IsNull( terrain.HeightMap, "Disabling should dispose the heightmap texture" );
		Assert.IsNull( terrain.ControlMap );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// The heightfield collider follows the terrain's lifetime, and is solid to physics traces
	/// rather than just present: enabling builds exactly one shape that a trace dropped onto the
	/// plateau hits, disabling removes it, enabling again builds it again, and destroying the
	/// terrain - the component or its GameObject - removes it for good. Enabling builds the shape
	/// once, from the collider's own enable, so this pins that nothing relied on the second build
	/// Terrain.OnEnabled used to do.
	/// </summary>
	[TestMethod]
	[DataRow( false )]
	[DataRow( true )]
	public void ColliderFollowsEnableDisableAndDestroy( bool destroyGameObject )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		RaiseCenterPlateau( storage );

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;

		// Straight down onto the middle of the plateau, which is at the full terrain height
		SceneTraceResult Drop() => scene.Trace.Ray( new Vector3( 3200, 3200, 2000 ), new Vector3( 3200, 3200, -500 ) ).Run();

		Assert.IsFalse( Drop().Hit, "A disabled terrain has nothing to hit" );

		terrain.Enabled = true;

		Assert.AreEqual( 1, terrain.Shapes.Count, "Enabling builds one heightfield shape" );
		var hit = Drop();
		Assert.IsTrue( hit.Hit, "An enabled terrain is solid" );
		Assert.AreEqual( 1000.0f, hit.HitPosition.z, 5.0f, "The trace lands on the plateau" );
		Assert.AreSame( go, hit.GameObject );

		var firstShape = terrain.Shapes[0];
		terrain.Enabled = false;

		Assert.AreEqual( 0, terrain.Shapes.Count, "Disabling removes the shape" );
		Assert.IsFalse( firstShape.IsValid(), "The removed shape is gone from physics" );
		Assert.IsFalse( Drop().Hit, "A disabled terrain isn't solid" );

		terrain.Enabled = true;

		Assert.AreEqual( 1, terrain.Shapes.Count, "Enabling again builds the shape again" );
		Assert.IsTrue( Drop().Hit, "A re-enabled terrain is solid again" );
		Assert.AreEqual( 1000.0f, Drop().HitPosition.z, 5.0f );

		var lastShape = terrain.Shapes[0];
		if ( destroyGameObject )
			go.Destroy();
		else
			terrain.Destroy();

		scene.ProcessDeletes();

		Assert.IsFalse( lastShape.IsValid(), "Destroying the terrain removes its shape from physics" );
		Assert.IsFalse( Drop().Hit, "A destroyed terrain isn't solid" );
	}

	/// <summary>
	/// CPU height edits reach the collider in place: UpdateCollision pushes the new heights
	/// into the live heightfield shape and expands its cached local AABB so raised terrain is
	/// no longer culled by the broadphase or the height field's narrowphase early-out. The
	/// expansion is one-directional, so lowering does not retighten the bounds until the shape
	/// is rebuilt from storage by toggling EnableCollision.
	/// </summary>
	[TestMethod]
	public void HeightEditsReachColliderOnRebuild()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		Assert.AreEqual( 1, terrain.Shapes.Count );
		Assert.AreEqual( 0.0f, terrain.Shapes[0].LocalBounds.Maxs.y, 1.0f, "A flat terrain has no height extent" );
		Assert.AreEqual( 6300.0f, terrain.Shapes[0].LocalBounds.Maxs.x, 1.0f );

		// Raise the entire terrain to maximum height and push it into the live shape.
		for ( int i = 0; i < storage.HeightMap.Length; i++ )
		{
			storage.HeightMap[i] = ushort.MaxValue;
		}

		terrain.UpdateCollision( Terrain.SyncFlags.Height, new RectInt( 0, 0, 64, 64 ) );

		Assert.AreEqual( 1, terrain.Shapes.Count, "In-place updates keep the same shape" );
		Assert.AreEqual( 1000.0f, terrain.Shapes[0].LocalBounds.Maxs.y, 1.0f, "In-place height edits expand the shape's cached bounds to the raised heights" );

		terrain.EnableCollision = false;

		Assert.AreEqual( 0, terrain.Shapes.Count, "Turning collision off destroys the shapes" );

		terrain.EnableCollision = true;

		Assert.AreEqual( 1, terrain.Shapes.Count, "Turning collision back on rebuilds from storage" );
		Assert.AreEqual( 1000.0f, terrain.LocalBounds.Maxs.y, 1.0f, "The rebuilt shape sees the raised heights" );
		Assert.AreEqual( 1000.0f, terrain.LocalBounds.Mins.y, 1.0f, "A uniformly raised terrain has its floor at full height too" );
		Assert.AreEqual( 6300.0f, terrain.LocalBounds.Maxs.x, 1.0f );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Applying CPU storage changes updates terrain dependencies and emits one notification.
	/// Collision-only refreshes remain side-effect free for modification listeners.
	/// </summary>
	[TestMethod]
	public void StorageChangesSynchronizeAndNotify()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		var notificationCount = 0;
		var notifiedFlags = default( Terrain.SyncFlags );
		var notifiedRegion = default( RectInt );
		var colliderHeightAtNotification = 0.0f;
		terrain.OnTerrainModified += ( flags, region ) =>
		{
			notificationCount++;
			notifiedFlags = flags;
			notifiedRegion = region;
			colliderHeightAtNotification = terrain.Shapes[0].LocalBounds.Maxs.y;
		};

		var dirtyRegion = new RectInt( -16, -16, 96, 96 );
		terrain.UpdateCollision( Terrain.SyncFlags.Height, dirtyRegion );
		Assert.AreEqual( 0, notificationCount, "Updating collision alone is not a terrain modification" );

		storage.HeightMap[^1] = ushort.MaxValue;
		terrain.ApplyStorageChanges( Terrain.SyncFlags.Height, dirtyRegion );

		Assert.AreEqual( 1, notificationCount );
		Assert.AreEqual( Terrain.SyncFlags.Height, notifiedFlags );
		Assert.AreEqual( 0, notifiedRegion.Left );
		Assert.AreEqual( 64, notifiedRegion.Right );
		Assert.AreEqual( 0, notifiedRegion.Top );
		Assert.AreEqual( 64, notifiedRegion.Bottom );
		Assert.AreEqual( 1000.0f, colliderHeightAtNotification, 1.0f, "Storage changes reach the live collider before notification" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// RayIntersects casts against the CPU heightmap without needing the component enabled.
	/// The heightfield occupies half a cell to (resolution - 0.5) cells on the local X and Y
	/// axes with height along local Z: a downward ray over the raised plateau hits at the
	/// full terrain height, a ray over the untouched base hits at zero, and the reported
	/// position stays in terrain-local space even when the GameObject is moved.
	/// </summary>
	[TestMethod]
	public void RayIntersectsReportsLocalHeightfieldHits()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		RaiseCenterPlateau( storage );

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;

		// Straight down onto the middle of the plateau.
		var hitPlateau = terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 1500 ), Vector3.Down ), 4000.0f, out var plateauPosition );

		Assert.IsTrue( hitPlateau, "A downward ray over the plateau should hit" );
		Assert.AreEqual( 3200.0f, plateauPosition.x, 1.0f, "A vertical ray keeps its horizontal position" );
		Assert.AreEqual( 3200.0f, plateauPosition.y, 1.0f );
		Assert.AreEqual( 1000.0f, plateauPosition.z, 1.0f, "The plateau surface sits at the full terrain height" );

		// Straight down onto the flat base region away from the plateau.
		var hitBase = terrain.RayIntersects( new Ray( new Vector3( 800, 800, 1500 ), Vector3.Down ), 4000.0f, out var basePosition );

		Assert.IsTrue( hitBase, "A downward ray over the base should hit" );
		Assert.AreEqual( 800.0f, basePosition.x, 1.0f );
		Assert.AreEqual( 800.0f, basePosition.y, 1.0f );
		Assert.AreEqual( 0.0f, basePosition.z, 1.0f, "The untouched base sits at height zero" );

		// Moving the GameObject up moves the surface in world space, but the reported
		// position stays local to the terrain.
		go.WorldPosition = new Vector3( 0, 0, 500 );

		var hitElevated = terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 2500 ), Vector3.Down ), 4000.0f, out var elevatedPosition );

		Assert.IsTrue( hitElevated, "The ray accounts for the GameObject transform" );
		Assert.AreEqual( 1000.0f, elevatedPosition.z, 1.0f, "The hit position is local to the terrain, not world space" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// RayIntersects guard rails: no storage means a quiet miss, a ray cast away from the
	/// terrain misses, a non-positive resolution throws, and a heightmap whose length does
	/// not match resolution squared is rejected as invalid terrain data.
	/// </summary>
	[TestMethod]
	public void RayIntersectsGuardsAgainstBadStorage()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );

		Assert.IsFalse( terrain.RayIntersects( new Ray( new Vector3( 100, 100, 1000 ), Vector3.Down ), 2000.0f, out _ ), "No storage should be a quiet miss" );

		var storage = CreateSmallStorage();
		terrain.Storage = storage;

		Assert.IsFalse( terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 1500 ), Vector3.Up ), 4000.0f, out _ ), "A ray cast away from the terrain should miss" );

		storage.HeightMap = new ushort[16];

		Assert.ThrowsException<InvalidOperationException>( () =>
		{
			terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 1500 ), Vector3.Down ), 4000.0f, out _ );
		}, "A heightmap that does not match resolution squared is invalid" );

		storage.SetResolution( 0 );

		Assert.ThrowsException<InvalidOperationException>( () =>
		{
			terrain.RayIntersects( new Ray( new Vector3( 3200, 3200, 1500 ), Vector3.Down ), 4000.0f, out _ );
		}, "A non-positive resolution is rejected" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// Closest-point queries agree with the Z-up heightmap before and after collider rebuilds.
	/// </summary>
	[TestMethod]
	[DataRow( 0.0f )]
	[DataRow( 300.0f )]
	public void FindClosestPointSnapsToHeightfieldSurface( float elevation )
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();
		var storage = CreateSmallStorage();
		RaiseCenterPlateau( storage );
		var go = scene.CreateObject();
		go.WorldPosition = Vector3.Up * elevation;
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		for ( int stage = 0; stage < 3; stage++ )
		{
			if ( stage == 1 )
			{
				terrain.EnableCollision = false;
				terrain.EnableCollision = true;
			}
			else if ( stage == 2 )
			{
				elevation += 200;
				go.WorldPosition = Vector3.Up * elevation;
				scene.GameTick();
			}

			Assert.IsTrue( terrain.KeyBody.IsValid() );
			Assert.IsTrue( go.WorldPosition.AlmostEqual( Vector3.Up * elevation ), "Rebuilding must not move the terrain object" );
			Assert.IsTrue( go.WorldRotation.AlmostEqual( Rotation.Identity ), "The heightfield's internal rotation must not rotate the terrain object" );
			var plateauQuery = new Vector3( 3150, 3150, elevation + 5000 );
			var overPlateau = terrain.FindClosestPoint( plateauQuery );
			Assert.AreEqual( 3150.0f, overPlateau.x, 75.0f );
			Assert.AreEqual( 3150.0f, overPlateau.y, 75.0f );
			Assert.AreEqual( elevation + 1000, overPlateau.z, 25.0f, "The plateau height is measured along world Z" );
			Assert.IsTrue( terrain.RayIntersects( new Ray( plateauQuery, Vector3.Down ), 6000, out var plateauHit ) );
			Assert.IsTrue( overPlateau.AlmostEqual( go.WorldTransform.PointToWorld( plateauHit ), 75 ), "Physics and heightmap queries must agree" );

			var overBase = terrain.FindClosestPoint( new Vector3( 800, 800, elevation + 300 ) );
			Assert.AreEqual( 800.0f, overBase.x, 75.0f );
			Assert.AreEqual( 800.0f, overBase.y, 75.0f );
			Assert.AreEqual( elevation, overBase.z, 25.0f, "The flat base follows the terrain object's elevation" );
			Assert.AreNotEqual( overPlateau, overBase );
		}

		go.Destroy();
		scene.ProcessDeletes();
	}

	static readonly Transform[] CullTransforms =
	[
		Transform.Zero,
		new( new Vector3( 100, -200, 300 ), Rotation.Identity, new Vector3( 2, 2, 4 ) ),
		new( new Vector3( 100, -200, 300 ), Rotation.From( 45, 30, 60 ), new Vector3( 2, 3, 4 ) ),
		new( new Vector3( -500, 250, 10 ), Rotation.From( -70, 140, 15 ), new Vector3( -2, 0.5f, -4 ) ),
		new( new Vector3( 300, 100, -50 ), Rotation.From( 20, -110, 35 ), new Vector3( -1.5f, 2, 3 ) ),
		new( new Vector3( 4, 8, 16 ), Rotation.From( 0, 90, 0 ), new Vector3( 0.25f, 3, 0 ) ),
	];

	static Frustum CreateCullFrustum( string view )
	{
		var camera = new Vector3( 0, 0, 100 );
		var perspective = Frustum.FromCorners( new Ray( camera, new Vector3( 1, 0.6f, 0.4f ) ), new Ray( camera, new Vector3( 1, -0.6f, 0.4f ) ),
			new Ray( camera, new Vector3( 1, -0.6f, -0.4f ) ), new Ray( camera, new Vector3( 1, 0.6f, -0.4f ) ), 1, 2000 );
		var ortho = Frustum.FromOrtho( Vector2.Zero, Vector2.One, Vector3.One, camera, Rotation.From( 10, 20, 0 ), 1500, 1, 2000 );

		// The terrain culls against a frustum scaled by r_terrain_meshlet_frustum_scale
		return view switch
		{
			"perspective" => perspective,
			"perspective scaled" => perspective.Scaled( 0.5f, camera, true ),
			"ortho" => ortho,
			"ortho scaled" => ortho.Scaled( 0.5f, camera, false ),
			_ => throw new ArgumentException( view ),
		};
	}

	/// <summary>
	/// The local cull planes should classify a box the same way the world planes classify its eight world-space corners.
	/// </summary>
	[TestMethod]
	[DataRow( "perspective" )]
	[DataRow( "perspective scaled" )]
	[DataRow( "ortho" )]
	[DataRow( "ortho scaled" )]
	public void LocalCullFrustumTestsTheTransformedBox( string view )
	{
		var random = new Random( 1234 );
		var frustum = CreateCullFrustum( view );
		Plane[] planes = [frustum.RightPlane, frustum.LeftPlane, frustum.TopPlane, frustum.BottomPlane, frustum.NearPlane, frustum.FarPlane];

		int visible = 0, hidden = 0;
		var localPlanes = new Plane[6];
		foreach ( var transform in CullTransforms )
		{
			TerrainClipmapCuller.ToLocalPlanes( frustum, transform, localPlanes );
			var local = new Frustum( localPlanes[1], localPlanes[0], localPlanes[2], localPlanes[3], localPlanes[4], localPlanes[5] );

			for ( int i = 0; i < 4000; i++ )
			{
				var mins = new Vector3( random.Float( -1500, 1500 ), random.Float( -1500, 1500 ), random.Float( -300, 300 ) );
				var box = new BBox( mins, mins + new Vector3( random.Float( 1, 200 ), random.Float( 1, 200 ), random.Float( 1, 200 ) ) );

				bool expected = true;
				float closest = float.MaxValue;
				foreach ( var plane in planes )
				{
					float furthest = float.MinValue;
					foreach ( var corner in box.Corners )
						furthest = MathF.Max( furthest, plane.GetDistance( transform.PointToWorld( corner ) ) );

					expected &= furthest > 0;
					closest = MathF.Min( closest, MathF.Abs( furthest ) );
				}

				// Skip boxes right on a plane, float rounding differs there
				if ( closest < 0.01f ) continue;

				Assert.AreEqual( expected, local.IsInside( box, partially: true ), $"{transform} {box}" );
				if ( expected ) visible++; else hidden++;
			}
		}

		Assert.IsTrue( visible > 1000 && hidden > 1000, $"visible {visible}, hidden {hidden}" );
	}

	/// <summary>
	/// The editor writes a terrain only when its maps changed, so every way they change has to move MapsRevision:
	/// an edit in place, a map replaced (import), a resolution change. Reading must not.
	/// </summary>
	[TestMethod]
	public void MapChangesMoveMapsRevision()
	{
		var scene = new Scene();
		using var sceneScope = scene.Push();

		var storage = CreateSmallStorage();
		var go = scene.CreateObject();
		var terrain = go.Components.Create<Terrain>( false );
		terrain.Storage = storage;
		terrain.Enabled = true;

		var region = new RectInt( 0, 0, 64, 64 );

		var unchanged = storage.MapsRevision;
		terrain.UpdateCollision( Terrain.SyncFlags.Height, region );
		Assert.AreEqual( unchanged, storage.MapsRevision, "Updating collision doesn't change the maps" );

		storage.HeightMap[^1] = ushort.MaxValue;
		terrain.ApplyStorageChanges( Terrain.SyncFlags.Height, region );
		Assert.AreNotEqual( unchanged, storage.MapsRevision, "An edit applied in place has to move the revision" );

		var edited = storage.MapsRevision;
		storage.HeightMap = new ushort[storage.Resolution * storage.Resolution];
		Assert.AreNotEqual( edited, storage.MapsRevision, "Replacing the heightmap (import) has to move the revision" );

		var imported = storage.MapsRevision;
		storage.ControlMap = new uint[storage.Resolution * storage.Resolution];
		Assert.AreNotEqual( imported, storage.MapsRevision, "Replacing the control map has to move the revision" );

		var painted = storage.MapsRevision;
		storage.SetResolution( 128 );
		Assert.AreNotEqual( painted, storage.MapsRevision, "A resolution change reallocates the maps" );

		// Reading the maps is not a change
		var read = storage.MapsRevision;
		_ = storage.HeightMap[0];
		_ = storage.ControlMap[0];
		Assert.AreEqual( read, storage.MapsRevision, "Reading the maps doesn't count as changing them" );

		go.Destroy();
		scene.ProcessDeletes();
	}

	/// <summary>
	/// A streamed control map tile carries a one texel border from its neighbours so a bilinear gather never leaves it.
	/// At the terrain's edge the border repeats the edge texel, as clamping the whole texture did, and the last tile is
	/// partial when the resolution isn't a multiple of the tile size.
	/// </summary>
	[TestMethod]
	public void ControlTileKeepsItsNeighboursBorder()
	{
		const int res = 1024;
		const int tile = Terrain.ControlTileSize;
		const int side = tile + 2;

		var source = new uint[res * res];
		for ( int i = 0; i < source.Length; i++ ) source[i] = (uint)i;

		uint At( int x, int y ) => source[Math.Clamp( y, 0, res - 1 ) * res + Math.Clamp( x, 0, res - 1 )];

		var array = new TerrainStorage();
		array.SetResolution( res );
		array.ControlMap = source;

		// The same terrain as saved and loaded, whose control map stays stored tiles
		var json = array.Serialize().ToJsonString();
		var tiled = new TerrainStorage { BinaryData = array.BinaryData };
		tiled.LoadFromJson( json );
		Assert.IsTrue( tiled.ControlMapIsTiled );

		var destination = new uint[side * side];

		// 1024 texels are 4.03 tiles: the fifth is nearly all border
		var tilesPerSide = Terrain.ControlTilesPerSide( res );
		Assert.AreEqual( 5, tilesPerSide );

		// Every texel of a corner tile, an edge tile, an interior tile and the partial ones is the clamped texel at its place in the control map
		foreach ( var storage in new[] { array, tiled } )
		{
			foreach ( var (tileX, tileY) in new[] { (0, 0), (4, 4), (1, 0), (2, 2), (4, 1), (3, 4) } )
			{
				Terrain.ReadControlTile( storage, tileY * tilesPerSide + tileX, destination );

				for ( int y = 0; y < side; y++ )
				{
					for ( int x = 0; x < side; x++ )
						Assert.AreEqual( At( tileX * tile + x - 1, tileY * tile + y - 1 ), destination[y * side + x], $"tile ({tileX}, {tileY}) texel ({x}, {y})" );
				}
			}
		}

		Assert.IsTrue( tiled.ControlMapIsTiled, "Reading tiles doesn't inflate the control map" );
		Assert.AreEqual( (long)source.Count( packed => new CompactTerrainMaterial( packed ).IsHole ), tiled.CountControlHoles(), "Holes are counted tile by tile" );
	}

	static uint[] PaintedControl( int res )
	{
		var control = new uint[res * res];
		for ( int y = 0; y < res; y++ )
			for ( int x = 0; x < res; x++ )
				control[y * res + x] = new CompactTerrainMaterial( (byte)(((x / 40) + (y / 56)) % 6), (byte)(((x / 30) + 3) % 7), (byte)((x * 3 + y) % 256), (x + y) % 97 == 0 ).Packed;

		return control;
	}

	/// <summary>
	/// Writes into a tiled map land in the tiles they touch whatever the tile boundaries, stay readable before they're stored,
	/// and survive more edited tiles than the map keeps inflated (the oldest are stored back mid edit).
	/// </summary>
	[TestMethod]
	public void TiledMapEditsReadBackAndStore()
	{
		const int res = 1024;
		var expected = PaintedControl( res );
		var map = TerrainTiledMap.Encode( expected, 64 );
		Assert.AreEqual( 256, map.TileCount );

		// Ninety random rectangles over 256 tiles: more than the 32 tiles the map keeps edited
		var random = new Random( 7 );
		for ( int i = 0; i < 90; i++ )
		{
			int w = random.Next( 1, 200 ), h = random.Next( 1, 200 );
			int x = random.Next( 0, res - w + 1 ), y = random.Next( 0, res - h + 1 );
			var patch = new uint[w * h];
			for ( int j = 0; j < patch.Length; j++ ) patch[j] = (uint)random.Next();

			map.WriteRegion( x, y, w, h, patch, 0, w );
			for ( int row = 0; row < h; row++ )
				Array.Copy( patch, row * w, expected, (y + row) * res + x, w );
		}

		var seen = new uint[res * res];
		map.ReadRegion( 0, 0, res, res, seen, 0, res );
		CollectionAssert.AreEqual( expected, seen, "Edited tiles read back before they are stored" );

		var stream = ByteStream.Create( map.SerializedLength );
		map.Write( ref stream );
		var reader = ByteStream.CreateReader( stream.ToArray() );
		var stored = TerrainTiledMap.Read( ref reader );
		stream.Dispose();
		reader.Dispose();

		CollectionAssert.AreEqual( expected, stored.Inflate<uint>(), "Saved tiles hold the edits" );

		var (weights, texels) = stored.Coverage();
		double expectedTexels = expected.Count( p => !new CompactTerrainMaterial( p ).IsHole );
		Assert.AreEqual( expectedTexels, texels );
		Assert.AreEqual( texels, weights.Sum(), texels * 1e-9, "Every texel's weights add up to one" );
	}

	/// <summary>
	/// A terrain loaded from a tiled file takes control map writes without inflating its control map, keeps its overview in step
	/// with them and saves them: reloaded, it holds what was written.
	/// </summary>
	[TestMethod]
	public void TiledTerrainTakesControlWritesWithoutInflating()
	{
		const int res = 1024;
		var expected = PaintedControl( res );

		var array = new TerrainStorage();
		array.SetResolution( res );
		array.ControlMap = (uint[])expected.Clone();
		var json = array.Serialize().ToJsonString();

		var tiled = new TerrainStorage { BinaryData = array.BinaryData };
		tiled.LoadFromJson( json );
		Assert.IsTrue( tiled.ControlMapIsTiled );
		_ = tiled.GetControlOverview( Terrain.ControlOverviewDecimation );

		// A rectangle over four 512 tiles and the overview blocks along its edge
		var patch = new uint[300 * 200];
		for ( int i = 0; i < patch.Length; i++ ) patch[i] = new CompactTerrainMaterial( (byte)(i % 9), 4, (byte)(i % 200) ).Packed;

		var revision = tiled.MapsRevision;
		tiled.WriteControlRegion( 400, 450, 300, 200, patch, 0, 300 );
		for ( int row = 0; row < 200; row++ )
			Array.Copy( patch, row * 300, expected, (450 + row) * res + 400, 300 );

		Assert.IsTrue( tiled.ControlMapIsTiled, "A control write doesn't inflate the control map" );
		Assert.AreNotEqual( revision, tiled.MapsRevision, "A write counts as a change, so the editor saves it" );
		CollectionAssert.AreEqual( TerrainControlOverview.Build( expected, res, Terrain.ControlOverviewDecimation ), tiled.GetControlOverview( Terrain.ControlOverviewDecimation ), "The overview follows the write" );

		var tile = new uint[(Terrain.ControlTileSize + 2) * (Terrain.ControlTileSize + 2)];
		Terrain.ReadControlTile( tiled, 1 * Terrain.ControlTilesPerSide( res ) + 1, tile );
		Assert.AreEqual( expected[(Terrain.ControlTileSize - 1) * res + Terrain.ControlTileSize - 1], tile[0], "A streamed tile reads the written data" );

		var resaved = tiled.Serialize().ToJsonString();
		var reloaded = new TerrainStorage { BinaryData = tiled.BinaryData };
		reloaded.LoadFromJson( resaved );
		Assert.IsTrue( reloaded.ControlMapIsTiled );
		CollectionAssert.AreEqual( expected, reloaded.ControlMap, "Saved terrain holds the written texels" );
		CollectionAssert.AreEqual( TerrainControlOverview.Build( expected, res, Terrain.ControlOverviewDecimation ), reloaded.GetControlOverview( Terrain.ControlOverviewDecimation ), "The saved overview follows the write" );

		// Coverage of a tiled map and of the array agree
		var fresh = new TerrainStorage { BinaryData = tiled.BinaryData };
		fresh.LoadFromJson( resaved );
		var tiledCoverage = fresh.ControlCoverage();
		Assert.IsTrue( fresh.ControlMapIsTiled );
		var arrayCoverage = reloaded.ControlCoverage();
		for ( int i = 0; i < 32; i++ )
			Assert.AreEqual( arrayCoverage[i], tiledCoverage[i], 1e-9 );
	}
}
