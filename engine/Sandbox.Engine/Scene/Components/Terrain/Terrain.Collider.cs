using System.Buffers;

namespace Sandbox;

public partial class Terrain
{
	private bool _enableCollision = true;

	[Property, Category( "Physics" )]
	public bool EnableCollision
	{
		get => _enableCollision;
		set
		{
			_enableCollision = value;
			Rebuild();
		}
	}

	private PhysicsShape _shape;
	private int _shapeResolution;

	// A tiled terrain file's tile size, so a block is read out of a single tile
	const int SurfaceBlockSize = TerrainTiledMap.DefaultTileSize;

	internal override Transform GetTargetTransform()
	{
		var transform = WorldTransform;
		if ( Storage is null )
			return transform;

		var scale = Storage.TerrainSize / Storage.Resolution;
		var offset = new Transform( new Vector3( 0.5f, 0.5f ) * scale, Rotation.From( 0, 90, 90 ) );
		return transform.ToWorld( offset );
	}

	protected override IEnumerable<PhysicsShape> CreatePhysicsShapes( PhysicsBody targetBody, Transform local )
	{
		_shape = null;

		if ( !Enabled )
			yield break;

		if ( !EnableCollision )
			yield break;

		if ( Storage is null )
			yield break;

		var sizeScale = Storage.TerrainSize / Storage.Resolution;
		var heightScale = Storage.TerrainHeight / ushort.MaxValue;

		// Extract base texture IDs from the compact format
		int resolution = Storage.Resolution;
		var surfaceMap = ArrayPool<byte>.Shared.Rent( resolution * resolution );
		var block = ArrayPool<uint>.Shared.Rent( SurfaceBlockSize * SurfaceBlockSize );
		try
		{
			// The pool can return extra capacity; only initialized entries belong to the heightfield.
			var materials = surfaceMap.AsSpan( 0, resolution * resolution );

			// A block at a time, which is a tile of a terrain loaded from a tiled file, so the control map is never inflated whole
			for ( int top = 0; top < resolution; top += SurfaceBlockSize )
			{
				for ( int left = 0; left < resolution; left += SurfaceBlockSize )
				{
					int width = Math.Min( SurfaceBlockSize, resolution - left );
					int height = Math.Min( SurfaceBlockSize, resolution - top );
					Storage.ReadControlRegion( left, top, width, height, block, 0, width );

					for ( int y = 0; y < height; y++ )
					{
						for ( int x = 0; x < width; x++ )
						{
							var material = new CompactTerrainMaterial( block[y * width + x] );

							// If marked as a hole, use 255, otherwise the base texture ID
							materials[(top + y) * resolution + left + x] = material.IsHole ? (byte)255 : material.BaseTextureId;
						}
					}
				}
			}

			Span<int> surfaceIndices = stackalloc int[4];
			surfaceIndices.Fill( Surface?.Index ?? -1 );
			int index = 0;
			foreach ( var material in Storage.Materials )
			{
				if ( index == surfaceIndices.Length ) break;
				surfaceIndices[index++] = (material.Surface ?? Surface)?.Index ?? -1;
			}

			_shape = targetBody.AddHeightFieldShape( Storage.HeightMap, materials, Storage.Resolution, Storage.Resolution, sizeScale, heightScale, 4, surfaceIndices );
			_shapeResolution = Storage.Resolution;
		}
		finally
		{
			ArrayPool<byte>.Shared.Return( surfaceMap );
			ArrayPool<uint>.Shared.Return( block );
		}

		yield return _shape;
	}

	private unsafe void UpdateColliderHeights( int x, int y, int w, int h )
	{
		if ( !_shape.IsValid() )
			return;

		if ( _shape?._shape is not PhysicsShape3d shape3d )
			return;

		if ( !CanUpdateCollider() )
			return;

		fixed ( ushort* heights = &Storage.HeightMap[0] )
		{
			var sizeScale = Storage.TerrainSize / Storage.Resolution;
			var heightScale = Storage.TerrainHeight / ushort.MaxValue;

			shape3d.native.UpdateHeightShape( (IntPtr)heights, IntPtr.Zero, x, y, w, h, sizeScale, heightScale );
		}
	}

	internal bool CanUpdateCollider()
	{
		return Storage?.HeightMap is { } heights && Storage.Resolution == _shapeResolution && heights.Length >= (long)_shapeResolution * _shapeResolution;
	}

	private unsafe void UpdateColliderMaterials( int x, int y, int w, int h )
	{
		if ( !_shape.IsValid() )
			return;

		if ( _shape?._shape is not PhysicsShape3d shape3d )
			return;

		// Extract base texture IDs from the compact format for the specified region
		var materials = new byte[w * h];

		for ( int offsetY = 0; offsetY < h; offsetY++ )
		{
			for ( int offsetX = 0; offsetX < w; offsetX++ )
			{
				int sourceIndex = (x + offsetX) + (y + offsetY) * Storage.Resolution;
				int destIndex = offsetX + offsetY * w;

				var material = new CompactTerrainMaterial( Storage.ControlMap[sourceIndex] );

				// If marked as a hole, use 255
				if ( material.IsHole )
				{
					materials[destIndex] = 255;
				}
				else
				{
					// Use the base texture ID
					materials[destIndex] = material.BaseTextureId;
				}
			}
		}

		fixed ( byte* pMaterials = materials )
		{
			var sizeScale = Storage.TerrainSize / Storage.Resolution;
			var heightScale = Storage.TerrainHeight / ushort.MaxValue;

			shape3d.native.UpdateHeightShape( IntPtr.Zero, (IntPtr)pMaterials, x, y, w, h, sizeScale, heightScale );
		}
	}
}
