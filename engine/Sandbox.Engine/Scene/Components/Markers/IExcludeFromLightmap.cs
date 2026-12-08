namespace Sandbox;

public partial class Component
{
	/// <summary>
	/// Keeps the renderers on this GameObject and the ones under it out of the lightmap. They keep their realtime lighting and take
	/// no room in it, but still cast shadows into the bake.
	/// </summary>
	public interface IExcludeFromLightmap
	{
		/// <summary>
		/// Whether a component on <paramref name="go"/> or one of its ancestors keeps it out of the lightmap.
		/// </summary>
		internal static bool Excludes( GameObject go ) => go.Components.GetInAncestorsOrSelf<IExcludeFromLightmap>() is not null;
	}
}
