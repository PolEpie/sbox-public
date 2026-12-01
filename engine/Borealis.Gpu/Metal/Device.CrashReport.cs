using System.Threading;

namespace Borealis.Gpu;

/// <summary>
/// What a lost device's report found, the parts worth a crash tag: the call that saw the loss, the driver's fault type
/// (<c>unavailable</c> on Metal, which reports none), the shader blamed (empty: Metal blames none), and whether video memory
/// was over or within 5% of the budget. As native's <c>GpuCrashSummary_t</c>.
/// </summary>
public readonly record struct GpuCrashSummary( string FailingCall, string FaultType, string Shader, bool VramOverBudget, bool VramNearBudget );

/// <summary>
/// A lost device's report (<see cref="Device.ReportLoss"/>): the one-line verdict first (<see cref="Conclusion"/>), the whole
/// report (<see cref="Diagnostics"/>, the conclusion included), and what it found for the crash tags (<see cref="Summary"/>).
/// </summary>
public sealed class GpuCrashReport
{
	/// <summary>The whole report, the conclusion included.</summary>
	public string Diagnostics { get; init; }

	/// <summary>The verdict: what the evidence adds up to.</summary>
	public string Conclusion { get; init; }

	/// <summary>What the report found, for the crash tags and fingerprint.</summary>
	public GpuCrashSummary Summary { get; init; }
}

public sealed unsafe partial class Device
{
	readonly ICrashReporter crashReporter;

	/// <summary>Where the device's crash diagnostics go (<see cref="DeviceOptions.CrashReporter"/>), or null.</summary>
	public ICrashReporter CrashReporter => crashReporter;

	int lossReported;
	GpuCrashReport lossReport;
	readonly object lostLock = new();

	/// <summary>A lost device's report is in the crash reports at most once, however many times it's asked for.</summary>
	public bool LossReported => Volatile.Read( ref lossReported ) != 0;

	/// <summary>
	/// Build the device-loss report once the device is lost and, the first time, send it to the crash reporter: a
	/// <c>gpu_crash</c> breadcrumb, the tags <c>gpu_crash_call</c>, <c>gpu_crash_fault</c> and <c>gpu_vram_over_budget</c>, the
	/// fingerprint, then the report itself. Null while the device isn't lost.
	/// </summary>
	public GpuCrashReport ReportLoss( Func<string, string> shaderSource = null )
	{
		if ( !IsLost ) return null;
		lock ( lostLock )
		{
			lossReport ??= BuildCrashReport();
			if ( Interlocked.Exchange( ref lossReported, 1 ) == 0 ) SendCrashReport( lossReport );
			return lossReport;
		}
	}

	GpuCrashReport BuildCrashReport()
	{
		var (used, budget) = DeviceLocalMemory();
		var over = budget > 0 && used > budget;
		var near = !over && budget > 0 && used * 20 >= budget * 19;
		var verdict = IsHung ? "The Metal GPU stopped answering: the work submitted didn't finish in time." : "A Metal command buffer finished with an error.";
		var diagnostics = $"{verdict}\n"
			+ $"Adapter: {Adapter.Name}, {Adapter.ApiVersion}, {Adapter.DriverVersion}\n"
			+ $"Video memory: {used / 1048576.0:F0} MiB of {budget / 1048576.0:F0} MiB budget\n"
			+ LostReport;

		return new GpuCrashReport
		{
			Conclusion = verdict,
			Diagnostics = diagnostics,
			Summary = new GpuCrashSummary( IsHung ? "MTL4CommandQueue wait" : "MTL4CommandQueue commit", "unavailable", "", over, near ),
		};
	}

	void SendCrashReport( GpuCrashReport report )
	{
		if ( crashReporter is not { } reporter ) return;
		var summary = report.Summary;

		reporter.Breadcrumb( "gpu_crash", report.Diagnostics );
		reporter.SetTag( "gpu_crash_call", summary.FailingCall );
		reporter.SetTag( "gpu_crash_fault", summary.FaultType );
		reporter.SetTag( "gpu_vram_over_budget", summary.VramOverBudget ? "yes" : summary.VramNearBudget ? "near" : "no" );
		if ( summary.VramOverBudget ) reporter.SetFingerprint( "gpu_crash", "vram_over_budget" );
		else reporter.SetFingerprint( "gpu_crash", summary.FaultType, summary.FailingCall );
		reporter.Send( $"GPU crash: {summary.FailingCall} ({summary.FaultType})" );
	}

	/// <summary>Native's <c>gpu_vendor</c> tag for a PCI vendor ID.</summary>
	public static string VendorTag( uint vendorId ) => vendorId switch
	{
		0x10DE => "nvidia",
		0x1002 or 0x1022 => "amd",
		0x8086 => "intel",
		0x5143 => "qualcomm",
		0x106B => "apple",
		_ => "other",
	};

	/// <summary>
	/// Send a startup failure's report: the tags <c>gpu_startup_failure</c> (the stage), <c>gpu_vendor</c>, <c>gpu_device_id</c>
	/// and <c>gpu_driver</c> of the first GPU looked at, every GPU and what it lacked as a <c>gpu_startup</c> breadcrumb, and,
	/// unless <paramref name="send"/> is off, the fingerprint and the report itself.
	/// </summary>
	public static void ReportStartupFailure( string stage, string message, IReadOnlyList<GpuAdapterProblem> adapters, ICrashReporter reporter, bool send = true )
	{
		var first = adapters.Count > 0 ? adapters[0] : null;
		var text = new System.Text.StringBuilder( $"Borealis.Gpu couldn't start ({stage}): {message}\n" );
		foreach ( var a in adapters ) text.Append( $"Adapter: {a.Name} (vendor 0x{a.VendorId:X4} device 0x{a.DeviceId:X4}), driver {a.DriverVersion}, {a.ApiVersion}: {a.Missing}\n" );

		reporter.Breadcrumb( "gpu_startup", text.ToString() );
		reporter.SetTag( "gpu_startup_failure", stage );
		reporter.SetTag( "gpu_vendor", first is null ? null : VendorTag( first.VendorId ) );
		reporter.SetTag( "gpu_device_id", first is null ? null : $"0x{first.VendorId:X4}:0x{first.DeviceId:X4}" );
		reporter.SetTag( "gpu_driver", first?.DriverVersion );

		if ( !send ) return;
		reporter.SetFingerprint( "gpu_startup", stage, System.Text.RegularExpressions.Regex.Replace( first?.Missing ?? message ?? "", @"\b\d+\b", "N" ) );
		reporter.Send( $"Borealis.Gpu couldn't start ({stage}): {(first is null ? message : $"{first.Name}: {first.Missing}")}" );
	}

	/// <summary>
	/// Make the GPU fault on purpose, to check what a real fault reports. Metal has no way to: it needs a buffer address
	/// the device rejects, which Metal doesn't report.
	/// </summary>
	public SyncPoint ForceGpuFault( ulong address = 0 ) => throw new NotSupportedException( "Forcing a GPU fault isn't supported on Metal" );
}
