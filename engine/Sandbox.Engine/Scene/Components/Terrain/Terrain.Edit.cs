using System.Buffers;

namespace Sandbox;

public partial class Terrain
{
	//
	// This stuff is mainly only useful for the editor, but people might want to do it at runtime.
	// Trying to make it as non-exposed as possible...
	//

	[Flags]
	public enum SyncFlags
	{
		Height = 1,
		Control = 2,
	}

	/// <summary>
	/// Called when the terrain has been modified (height, control, or holes)
	/// </summary>
	public event Action<SyncFlags, RectInt> OnTerrainModified;


	bool _hasHoles;
	int[] _rowHoleCounts;
	int _holeCount;

	RectInt ClampToResolution( RectInt region )
	{
		int max = Storage.Resolution;
		region.Left = Math.Clamp( region.Left, 0, max );
		region.Right = Math.Clamp( region.Right, region.Left, max );
		region.Top = Math.Clamp( region.Top, 0, max );
		region.Bottom = Math.Clamp( region.Bottom, region.Top, max );
		return region;
	}

	/// <summary>
	/// Reads a rectangle of the control map into <paramref name="destination"/>, row by row. The rectangle has to be inside the terrain.
	/// A big terrain keeps its control map as compressed tiles, and this reads only the ones the rectangle touches.
	/// </summary>
	public void ReadControl( RectInt region, uint[] destination )
	{
		Assert.NotNull( Storage );
		Assert.True( region.Left >= 0 && region.Top >= 0 && region.Right <= Storage.Resolution && region.Bottom <= Storage.Resolution, "Region is outside the terrain" );

		if ( region.Width > 0 && region.Height > 0 )
			Storage.ReadControlRegion( region.Left, region.Top, region.Width, region.Height, destination, 0, region.Width );
	}

	/// <summary>
	/// Writes a rectangle of the control map from <paramref name="data"/>, row by row, and brings everything that shows it up
	/// to date: the GPU (the resident tiles when the control map is streamed), holes, <see cref="OnTerrainModified"/> and,
	/// unless <paramref name="updateCollision"/> is off, collision. Unlike a GPU brush it works on a streamed terrain.
	/// </summary>
	public void WriteControl( RectInt region, uint[] data, bool updateCollision = true )
	{
		Assert.NotNull( Storage );
		Assert.True( region.Left >= 0 && region.Top >= 0 && region.Right <= Storage.Resolution && region.Bottom <= Storage.Resolution, "Region is outside the terrain" );

		int count = region.Width * region.Height;
		if ( count <= 0 ) return;

		// The holes the region had, to keep the terrain's count without counting every texel again
		var before = ArrayPool<uint>.Shared.Rent( count );
		try
		{
			Storage.ReadControlRegion( region.Left, region.Top, region.Width, region.Height, before, 0, region.Width );
			int holes = 0;
			for ( int i = 0; i < count; i++ )
			{
				if ( new CompactTerrainMaterial( before[i] ).IsHole ) holes--;
				if ( new CompactTerrainMaterial( data[i] ).IsHole ) holes++;
			}

			_holeCount += holes;
			_rowHoleCounts = null;
		}
		finally
		{
			ArrayPool<uint>.Shared.Return( before );
		}

		Storage.WriteControlRegion( region.Left, region.Top, region.Width, region.Height, data, 0, region.Width );

		bool hasHoles = _holeCount > 0;
		if ( hasHoles != _hasHoles )
		{
			_hasHoles = hasHoles;
			if ( _so.IsValid() )
				_so.Attributes.Set( "TerrainHasHoles", _hasHoles );
		}

		if ( Graphics.IsAvailable )
		{
			if ( ControlStreamed )
				RefreshControlStreamRegion( region );
			else if ( ControlMap is not null )
				ControlMap.Update( new ReadOnlySpan<UInt32>( Storage.ControlMap ) );
		}

		// Collision is the dear part of a write (the physics heightfield takes its surface ids by region), so a brush that
		// writes every frame asks for it once, at the end of its stroke, through UpdateCollision
		if ( updateCollision )
			UpdateColliderMaterials( region.Left, region.Top, region.Width, region.Height );

		OnTerrainModified?.Invoke( SyncFlags.Control, region );
	}

	/// <summary>
	/// Each material's share of the terrain (32 slots, by control map id): the base gets 1 - blend, the overlay blend, holes count
	/// for nothing. Reads a streamed terrain's compressed tiles without inflating them.
	/// </summary>
	public double[] GetMaterialCoverage()
	{
		Assert.NotNull( Storage );
		return Storage.ControlCoverage();
	}


	void UpdateHoleState( RectInt region )
	{
		int res = Storage.Resolution;

		// A terrain still held as tiles is counted without inflating its control map. It has no per row counts until
		// something edits it, and that is when they're made, from the array.
		if ( region.Width >= res && region.Height >= res && Storage.ControlMapIsTiled )
		{
			_rowHoleCounts = null;
			_holeCount = (int)Storage.CountControlHoles();
			_hasHoles = _holeCount > 0;

			if ( _so.IsValid() )
				_so.Attributes.Set( "TerrainHasHoles", _hasHoles );

			return;
		}

		if ( _rowHoleCounts?.Length != res )
		{
			_rowHoleCounts = new int[res];
			_holeCount = 0;
			region = new RectInt( 0, 0, res, res );
		}

		region = ClampToResolution( region );

		for ( int y = region.Top; y < region.Bottom; y++ )
		{
			int count = 0;
			foreach ( var packed in Storage.ControlMap.AsSpan( y * res, res ) )
			{
				if ( new CompactTerrainMaterial( packed ).IsHole )
					count++;
			}

			_holeCount += count - _rowHoleCounts[y];
			_rowHoleCounts[y] = count;
		}

		_hasHoles = _holeCount > 0;

		if ( _so.IsValid() )
			_so.Attributes.Set( "TerrainHasHoles", _hasHoles );
	}

	/// <summary>
	/// Downloads dirty regions from the GPU texture maps onto the CPU, updating collider data and making changes saveable.
	/// This is used from the editor after modifying.
	/// </summary>
	public void SyncCPUTexture( SyncFlags flags, RectInt region )
	{
		if ( !Graphics.IsAvailable ) return;

		Assert.NotNull( Storage );

		region = ClampToResolution( region );

		// Rect tuple for GetPixels API
		var regionTuple = (region.Left, region.Top, region.Width, region.Height);

		// Download anything from the GPU we need
		if ( flags.HasFlag( SyncFlags.Height ) )
			HeightMap.GetPixels( regionTuple, 0, 0, Storage.HeightMap.AsSpan(), ImageFormat.R16, regionTuple, HeightMap.Width );
		if ( flags.HasFlag( SyncFlags.Control ) && ControlMap is not null )
			ControlMap.GetPixels( regionTuple, 0, 0, Storage.ControlMap.AsSpan(), ImageFormat.R32_UINT, regionTuple, ControlMap.Width );

		// Update collider regions with the dirty data
		if ( flags.HasFlag( SyncFlags.Height ) )
		{
			UpdateColliderHeights( region.Left, region.Top, region.Width, region.Height );
			RebakeNormalMap();
		}
		if ( flags.HasFlag( SyncFlags.Control ) )
		{
			UpdateColliderMaterials( region.Left, region.Top, region.Width, region.Height );
			UpdateHoleState( region );
		}

		// The maps were written in place, so the setters didn't see it
		Storage.MapsChanged( flags.HasFlag( SyncFlags.Control ) );

		// Notify listeners that terrain was modified
		OnTerrainModified?.Invoke( flags, region );
	}

	/// <summary>
	/// Updates the GPU texture maps with the CPU data
	/// </summary>
	public void SyncGPUTexture()
	{
		if ( !Graphics.IsAvailable ) return;

		HeightMap.Update( new ReadOnlySpan<ushort>( Storage.HeightMap ) );
		if ( ControlStreamed )
			RefreshControlStream();
		else
			ControlMap.Update( new ReadOnlySpan<UInt32>( Storage.ControlMap ) );
	}

	/// <summary>
	/// Applies CPU-side storage changes to rendering and collision, then notifies terrain-dependent systems.
	/// </summary>
	public void ApplyStorageChanges( SyncFlags flags, RectInt region )
	{
		Assert.NotNull( Storage );

		region = ClampToResolution( region );

		Storage.MapsChanged( flags.HasFlag( SyncFlags.Control ) );

		SyncGPUTexture();
		UpdateCollision( flags, region );
		OnTerrainModified?.Invoke( flags, region );
	}

	/// <summary>
	/// Update the collider heights/materials from the current CPU data for a region.
	/// </summary>
	public void UpdateCollision( SyncFlags flags, RectInt region )
	{
		Assert.NotNull( Storage );

		region = ClampToResolution( region );

		if ( flags.HasFlag( SyncFlags.Height ) )
		{
			UpdateColliderHeights( region.Left, region.Top, region.Width, region.Height );
			RebakeNormalMap();
		}
		if ( flags.HasFlag( SyncFlags.Control ) )
		{
			UpdateColliderMaterials( region.Left, region.Top, region.Width, region.Height );
			UpdateHoleState( region );
		}
	}
}
