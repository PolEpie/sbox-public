using System.Runtime.InteropServices;
using System.Text.Json.Serialization;

namespace Sandbox;

public sealed partial class MeshComponent
{
	[Flags]
	public enum MeshRenderFlags
	{
		None = 0,
		Wireframe = 1,
		Vertices = 2
	}

	[Hide, JsonIgnore]
	public MeshRenderFlags EditorRenderFlags
	{
		get;
		set
		{
			if ( field == value )
				return;

			field = value;
			UpdateEditorRenderData();
		}
	}

	public event Action EditorRenderDataChanged;

	ToolRenderable _editorWireframe;
	ToolRenderable _editorEdges;
	ToolRenderable _editorVertices;
	PolygonMesh _editorMesh;
	Model _editorModel;
	int _editorTopologyVersion;
	readonly List<Vector3> _editorPositions = [];
	readonly List<Vector3> _editorVisiblePositions = [];
	readonly List<int> _editorEdgeIndices = [];
	Color _editorWireframeColor;
	bool _editorHidden;

	void DeleteEditorRenderData()
	{
		_editorWireframe?.Dispose();
		_editorEdges?.Dispose();
		_editorVertices?.Dispose();
		_editorWireframe = null;
		_editorEdges = null;
		_editorVertices = null;
		_editorMesh = null;
		_editorModel = null;
		_editorPositions.Clear();
		_editorVisiblePositions.Clear();
		_editorEdgeIndices.Clear();
		EditorRenderDataChanged?.Invoke();
	}

	void UpdateEditorRenderData()
	{
		if ( Scene?.IsEditor != true || !Active || Mesh is null || Model is null )
			return;

		var topologyChanged = _editorMesh != Mesh || _editorTopologyVersion != Mesh.TopologyVersion;
		var geometryChanged = topologyChanged || _editorModel != Model;
		if ( topologyChanged )
		{
			// Position slot of each vertex, in VertexHandles order
			var slots = new int[Mesh.Topology.VertexCount];
			var count = 0;
			foreach ( var vertex in Mesh.VertexHandles )
				slots[vertex.Index] = count++;

			CollectionsMarshal.SetCount( _editorPositions, count );
			_editorEdgeIndices.Clear();
			foreach ( var edge in Mesh.GetVisibleEdgeHandles() )
			{
				Mesh.GetEdgeVertices( edge, out var a, out var b );
				_editorEdgeIndices.Add( slots[a.Index] );
				_editorEdgeIndices.Add( slots[b.Index] );
			}
			_editorEdgeIndices.TrimExcess();
		}

		// The vertex dots are only drawn in vertex mode: most meshes never need their positions
		var showVertices = EditorRenderFlags.HasFlag( MeshRenderFlags.Vertices );
		var visibleChanged = showVertices ? geometryChanged || _editorVertices is null : _editorVisiblePositions.Count > 0;

		if ( geometryChanged || visibleChanged )
		{
			var positions = CollectionsMarshal.AsSpan( _editorPositions );
			_editorVisiblePositions.Clear();
			var slot = 0;
			foreach ( var vertex in Mesh.VertexHandles )
			{
				var position = Mesh.GetVertexPosition( vertex );
				positions[slot++] = position;
				if ( showVertices && !Mesh.IsVertexHidden( vertex ) )
					_editorVisiblePositions.Add( position );
			}
			if ( !showVertices )
				_editorVisiblePositions.TrimExcess();
		}

		if ( geometryChanged )
		{
			_editorWireframe?.MarkDirty();
			_editorEdges?.MarkDirty();
			_editorVertices?.MarkDirty();
			_editorMesh = Mesh;
			_editorModel = Model;
			_editorTopologyVersion = Mesh.TopologyVersion;
		}

		_editorWireframe ??= new ToolRenderable( RenderEditorWireframe );
		if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Wireframe ) )
			_editorEdges ??= new ToolRenderable( RenderEditorEdges );
		else
		{
			_editorEdges?.Dispose();
			_editorEdges = null;
		}
		if ( EditorRenderFlags.HasFlag( MeshRenderFlags.Vertices ) )
			_editorVertices ??= new ToolRenderable( RenderEditorVertices );
		else
		{
			_editorVertices?.Dispose();
			_editorVertices = null;
		}

		UpdateEditorRenderState();
		if ( geometryChanged )
			EditorRenderDataChanged?.Invoke();
	}

	void UpdateEditorRenderState()
	{
		var color = GameObject.IsPrefabInstance ? (Color)"#6FB7C9" : Color.White;
		if ( _editorWireframeColor != color )
		{
			_editorWireframeColor = color;
			_editorWireframe?.MarkDirty();
		}
		var hidden = GameObject.Tags.Has( "hidden" );
		var visibilityChanged = _editorHidden != hidden;
		_editorHidden = hidden;
		Update( _editorWireframe );
		Update( _editorEdges );
		Update( _editorVertices );
		if ( visibilityChanged )
			EditorRenderDataChanged?.Invoke();

		void Update( ToolRenderable renderable )
		{
			if ( renderable is null )
				return;
			renderable.Transform = WorldTransform;
			renderable.Enabled = !hidden;
			renderable.Update( Scene.DebugSceneWorld );
		}
	}

	void RenderEditorWireframe( ToolRenderContext context )
	{
		context.Component = this;
		context.Tag = "editor_wireframe";
		context.Color = _editorWireframeColor;
		context.DrawIndexedLines( CollectionsMarshal.AsSpan( _editorPositions ), CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
	}

	void RenderEditorEdges( ToolRenderContext context )
	{
		context.Component = this;
		context.Tag = "editor_overlay";
		context.Color = new Color( 0.3137f, 0.7843f, 1, 1 );
		context.IgnoreDepth = false;
		context.RenderOrder = 1;
		context.LineThickness = 2;
		context.DrawIndexedLines( CollectionsMarshal.AsSpan( _editorPositions ), CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
		context.Color = context.Color.Darken( 0.3f ).WithAlpha( 0.2f );
		context.IgnoreDepth = true;
		context.RenderOrder = 2;
		context.LineThickness = 1;
		context.DrawIndexedLines( CollectionsMarshal.AsSpan( _editorPositions ), CollectionsMarshal.AsSpan( _editorEdgeIndices ) );
	}

	void RenderEditorVertices( ToolRenderContext context )
	{
		context.Component = this;
		context.Tag = "editor_overlay";
		context.Color = new Color( 1, 1, 0.3f, 1 );
		context.IgnoreDepth = false;
		context.RenderOrder = 3;
		context.DrawPoints( CollectionsMarshal.AsSpan( _editorVisiblePositions ) );
		context.Color = context.Color.Darken( 0.3f ).WithAlpha( 0.4f );
		context.IgnoreDepth = true;
		context.RenderOrder = 4;
		context.DrawPoints( CollectionsMarshal.AsSpan( _editorVisiblePositions ) );
	}
}
