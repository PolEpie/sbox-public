namespace Borealis.Gpu;

/// <summary>
/// A hardware counter a device can sample (<see cref="GpuCounters.Available"/>). Metal has none: no <see cref="GpuCounters"/>
/// is ever made here, the types stay so code that reads them builds.
/// </summary>
/// <param name="Index">Its index among the device's.</param>
/// <param name="Name">Its name.</param>
/// <param name="Group">Its group.</param>
/// <param name="Description">Its description.</param>
/// <param name="Unit">What its value counts.</param>
/// <param name="Discrete">Whether it gives one value per sample.</param>
public readonly record struct GpuCounterInfo( int Index, string Name, string Group, string Description, GpuCounterUnit Unit, bool Discrete )
{
	/// <summary>Whether adding counts of it across scopes means something.</summary>
	public bool Additive => Unit is not (GpuCounterUnit.Percentage or GpuCounterUnit.Ratio);
}

/// <summary>What a counter's value counts.</summary>
public enum GpuCounterUnit
{
	/// <summary>A fraction.</summary>
	Ratio,

	/// <summary>A percentage.</summary>
	Percentage,

	/// <summary>GPU clock cycles.</summary>
	Cycles,

	/// <summary>Milliseconds.</summary>
	Milliseconds,

	/// <summary>Bytes.</summary>
	Bytes,

	/// <summary>Items.</summary>
	Items,

	/// <summary>Kilobytes.</summary>
	Kilobytes,

	/// <summary>Nanoseconds.</summary>
	Nanoseconds,
}

/// <summary>
/// Hardware performance counters per GPU scope (<see cref="Device.Counters"/>): on Metal there are none, and the device's
/// <see cref="Device.Counters"/> is null.
/// </summary>
public sealed class GpuCounters
{
	/// <summary>Named sets of counters to sample: none here.</summary>
	public static readonly IReadOnlyDictionary<string, string[]> Presets = new Dictionary<string, string[]>();

	/// <summary>Every counter the device has.</summary>
	public IReadOnlyList<GpuCounterInfo> Available => [];

	/// <summary>The counters being sampled.</summary>
	public IReadOnlyList<GpuCounterInfo> Counters => [];

	/// <summary>Counters asked for the device doesn't have.</summary>
	public IReadOnlyList<string> Missing => [];

	/// <summary>Frames a full sample takes.</summary>
	public int PassCount => 0;

	/// <summary>The GPU's name, generation, wave slots, VGPRs and LDS bytes.</summary>
	public (string Name, string Generation, int WaveSlots, int Vgprs, int LdsBytes) Hardware => default;

	/// <summary>Where the counter library was loaded from.</summary>
	public string Library => null;

	/// <summary>Whether the list of counters was asked for.</summary>
	public bool ListRequested => false;

	/// <summary>Samples done and given up.</summary>
	public (int Done, int Failed) Sessions => default;

	/// <summary>Whether a capture is running.</summary>
	public bool Capturing => false;

	/// <summary>The last capture's results.</summary>
	public GpuCounterResults Results => null;

	/// <summary>Start a capture of <paramref name="samples"/> samples.</summary>
	public void Capture( int samples ) { }

	/// <summary>Stop the capture.</summary>
	public void Stop() { }

	/// <summary>A frame begins.</summary>
	public void BeginFrame() { }

	/// <summary>A scope of a list begins: never sampled.</summary>
	public bool BeginScope( CommandList list, string name ) => false;

	/// <summary>A scope of a list ends.</summary>
	public void EndScope( CommandList list ) { }
}
