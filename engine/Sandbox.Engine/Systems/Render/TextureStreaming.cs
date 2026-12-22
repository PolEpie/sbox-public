namespace Sandbox.Rendering;

/// <summary>
/// Gives global access to the texture streaming system.
/// </summary>
public static class TextureStreaming
{
	/// <summary>
	/// Run a block of code with texture streaming disabled: the textures it loads have every mip from the start, so what it
	/// renders right away isn't blurry. Ones loaded before it keep the mips they have.
	/// </summary>
	public static void ExecuteWithDisabled( Action action )
	{
		if ( Borealis.RenderHost.Current?.Device is not Borealis.Backend.BackendDevice device )
		{
			action();
			return;
		}

		var before = device.LoadTexturesWhole;
		device.LoadTexturesWhole = true;
		try
		{
			action();
		}
		finally
		{
			device.LoadTexturesWhole = before;
		}
	}
}
