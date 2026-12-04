namespace Sandbox;

/// <summary>
/// The streamed control map's tile grid on screen (r_terrain_control_debug): one coloured quad a tile over a dark backing.
/// </summary>
internal sealed class TerrainControlDebugSceneObject : SceneCustomObject
{
	Rect _rect;
	int _tiles;
	Color[] _colors = [];

	public TerrainControlDebugSceneObject( SceneWorld world ) : base( world )
	{
		RenderLayer = SceneRenderLayer.OverlayWithoutDepth;
		Flags.CastShadows = false;
		Flags.IncludeInCubemap = false;
		Tags.Add( "debugoverlay" );
	}

	/// <summary>Where on screen, how many tiles a side, and each tile's colour, row by row.</summary>
	public void Set( Rect rect, int tiles, Color[] colors )
	{
		_rect = rect;
		_tiles = tiles;
		_colors = colors;
	}

	public override void RenderSceneObject()
	{
		if ( _tiles == 0 ) return;

		// The UI material multiplies its colour by a texture
		Attributes.Set( "Texture", Texture.White );

		float step = _rect.Width / _tiles;
		Graphics.DrawQuad( _rect.Grow( 2 ), Material.UI.Basic, Color.Black.WithAlpha( 0.8f ), Attributes );

		for ( int y = 0; y < _tiles; y++ )
		{
			for ( int x = 0; x < _tiles; x++ )
				Graphics.DrawQuad( new Rect( _rect.Left + x * step + 0.5f, _rect.Top + y * step + 0.5f, step - 1, step - 1 ), Material.UI.Basic, _colors[y * _tiles + x], Attributes );
		}
	}
}
