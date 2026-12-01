using System.IO;
using System.Runtime.InteropServices;
using System.Threading;

namespace Borealis.Gpu.Metal;

/// <summary>
/// SPIRV-Cross's C API, loaded from <c>libspirv-cross-c-shared.dylib</c>: SPIR-V to Metal Shading Language. Built from
/// SPIRV-Cross tag <c>vulkan-sdk-1.4.363.0</c>, commit <c>f11ba9f0b21ba8fc15153d50a2a1ae31ab1cf8f7</c>. Every name, struct
/// layout and value is from <c>spirv_cross_c.h</c> and <c>spirv.h</c> of that tree, plus the one option SpirvCross.pad.patch adds
/// (argument buffer padding) and the ray query flags read back by SpirvCross.rayflags.patch (MSL has no accessor, the call
/// SPIRV-Cross emits for <c>OpRayQueryGetRayFlagsKHR</c> doesn't compile): the dylib must be built with both. Only the calls <see cref="MslTranslator"/> makes are bound.
/// </summary>
internal static unsafe class SpirvCross
{
	const string FileName = "libspirv-cross-c-shared.dylib";

	static readonly string[] folders = [ "", "osxarm64", "bin/osxarm64" ];
	static readonly Lazy<bool> available = new( Load, LazyThreadSafetyMode.ExecutionAndPublication );

	/// <summary>Set when the dylib was found and loaded.</summary>
	public static bool IsAvailable => available.Value;

	/// <summary><c>spvc_context_create</c>.</summary>
	internal static delegate* unmanaged<nint*, int> ContextCreate;

	/// <summary><c>spvc_context_destroy</c>.</summary>
	internal static delegate* unmanaged<nint, void> ContextDestroy;

	/// <summary><c>spvc_context_get_last_error_string</c>.</summary>
	internal static delegate* unmanaged<nint, byte*> ContextLastError;

	/// <summary><c>spvc_context_parse_spirv</c>.</summary>
	internal static delegate* unmanaged<nint, uint*, nuint, nint*, int> ContextParseSpirv;

	/// <summary><c>spvc_context_create_compiler</c>.</summary>
	internal static delegate* unmanaged<nint, int, nint, int, nint*, int> ContextCreateCompiler;

	/// <summary><c>spvc_compiler_create_compiler_options</c>.</summary>
	internal static delegate* unmanaged<nint, nint*, int> CompilerCreateOptions;

	/// <summary><c>spvc_compiler_options_set_bool</c>.</summary>
	internal static delegate* unmanaged<nint, int, byte, int> OptionsSetBool;

	/// <summary><c>spvc_compiler_options_set_uint</c>.</summary>
	internal static delegate* unmanaged<nint, int, uint, int> OptionsSetUint;

	/// <summary><c>spvc_compiler_install_compiler_options</c>.</summary>
	internal static delegate* unmanaged<nint, nint, int> CompilerInstallOptions;

	/// <summary><c>spvc_compiler_compile</c>.</summary>
	internal static delegate* unmanaged<nint, byte**, int> CompilerCompile;

	/// <summary><c>spvc_compiler_set_entry_point</c>.</summary>
	internal static delegate* unmanaged<nint, byte*, int, int> CompilerSetEntryPoint;

	/// <summary><c>spvc_compiler_get_cleansed_entry_point_name</c>.</summary>
	internal static delegate* unmanaged<nint, byte*, int, byte*> CompilerCleansedEntryName;

	/// <summary><c>spvc_compiler_get_execution_mode_argument_by_index</c>.</summary>
	internal static delegate* unmanaged<nint, int, uint, uint> CompilerExecutionModeArgument;

	/// <summary><c>spvc_compiler_get_specialization_constants</c>.</summary>
	internal static delegate* unmanaged<nint, SpecializationConstant**, nuint*, int> CompilerGetSpecializationConstants;

	/// <summary><c>spvc_compiler_get_constant_handle</c>.</summary>
	internal static delegate* unmanaged<nint, uint, nint> CompilerGetConstantHandle;

	/// <summary><c>spvc_constant_get_type</c>.</summary>
	internal static delegate* unmanaged<nint, uint> ConstantGetType;

	/// <summary><c>spvc_compiler_get_type_handle</c>.</summary>
	internal static delegate* unmanaged<nint, uint, nint> CompilerGetTypeHandle;

	/// <summary><c>spvc_type_get_basetype</c>.</summary>
	internal static delegate* unmanaged<nint, int> TypeGetBasetype;

	/// <summary><c>spvc_compiler_msl_add_resource_binding_2</c>.</summary>
	internal static delegate* unmanaged<nint, MslResourceBinding2*, int> MslAddResourceBinding2;

	/// <summary><c>spvc_compiler_msl_add_dynamic_buffer</c>.</summary>
	internal static delegate* unmanaged<nint, uint, uint, uint, int> MslAddDynamicBuffer;

	/// <summary><c>spvc_compiler_msl_set_argument_buffer_device_address_space</c>.</summary>
	internal static delegate* unmanaged<nint, uint, byte, int> MslSetArgumentBufferDeviceAddressSpace;

	/// <summary><c>spvc_compiler_msl_needs_buffer_size_buffer</c>.</summary>
	internal static delegate* unmanaged<nint, byte> MslNeedsBufferSizeBuffer;

	/// <summary><c>SPVC_SUCCESS</c>.</summary>
	internal const int ResultSuccess = 0;

	/// <summary><c>SPVC_BACKEND_MSL</c>.</summary>
	internal const int BackendMsl = 3;

	/// <summary><c>SPVC_CAPTURE_MODE_COPY</c>.</summary>
	internal const int CaptureModeCopy = 0;

	/// <summary><c>SPVC_MSL_PLATFORM_MACOS</c>.</summary>
	internal const uint MslPlatformMacos = 1;

	/// <summary><c>SPVC_MAKE_MSL_VERSION( 3, 2, 0 )</c>.</summary>
	internal const uint MslVersion32 = 30200;

	/// <summary><c>SPVC_MSL_ARGUMENT_BUFFER_BINDING</c>: the resource binding that places a set's argument buffer.</summary>
	internal const uint MslArgumentBufferBinding = ~3u;

	/// <summary><c>SPVC_MSL_BUFFER_SIZE_BUFFER_BINDING</c>: the binding of the buffer-size pointer SPIRV-Cross adds to a set that needs buffer sizes.</summary>
	internal const uint MslBufferSizeBufferBinding = ~2u;

	/// <summary><c>SPVC_MSL_PUSH_CONSTANT_DESC_SET</c>.</summary>
	internal const uint MslPushConstantDescSet = ~0u;

	/// <summary><c>SPVC_MSL_PUSH_CONSTANT_BINDING</c>.</summary>
	internal const uint MslPushConstantBinding = 0;

	/// <summary><c>SPVC_COMPILER_OPTION_FLIP_VERTEX_Y</c>.</summary>
	internal const int OptionFlipVertexY = 0x1000000 | 4;

	/// <summary><c>SPVC_COMPILER_OPTION_MSL_VERSION</c>.</summary>
	internal const int OptionMslVersion = 0x8000000 | 17;

	/// <summary><c>SPVC_COMPILER_OPTION_MSL_SWIZZLE_BUFFER_INDEX</c> (the aux buffer index is the same option).</summary>
	internal const int OptionMslSwizzleBufferIndex = 0x8000000 | 19;

	/// <summary><c>SPVC_COMPILER_OPTION_MSL_PLATFORM</c>.</summary>
	internal const int OptionMslPlatform = 0x8000000 | 31;

	/// <summary><c>SPVC_COMPILER_OPTION_MSL_ARGUMENT_BUFFERS</c>.</summary>
	internal const int OptionMslArgumentBuffers = 0x8000000 | 32;

	/// <summary><c>SPVC_COMPILER_OPTION_MSL_BUFFER_SIZE_BUFFER_INDEX</c>.</summary>
	internal const int OptionMslBufferSizeBufferIndex = 0x8000000 | 36;

	/// <summary><c>SPVC_COMPILER_OPTION_MSL_DYNAMIC_OFFSETS_BUFFER_INDEX</c>.</summary>
	internal const int OptionMslDynamicOffsetsBufferIndex = 0x8000000 | 43;

	/// <summary><c>SPVC_COMPILER_OPTION_MSL_FORCE_ACTIVE_ARGUMENT_BUFFER_RESOURCES</c>.</summary>
	internal const int OptionMslForceActiveArgumentBufferResources = 0x8000000 | 50;

	/// <summary>The option this build's SPIRV-Cross is patched to have (SpirvCross.pad.patch): <c>CompilerMSL::Options::pad_argument_buffer_resources</c>, which the C API leaves out. Without it Metal packs an argument buffer's members one after the other, ignoring their ids.</summary>
	internal const int OptionMslPadArgumentBufferResources = 0x8000000 | 90;

	/// <summary><c>SPVC_COMPILER_OPTION_MSL_ARGUMENT_BUFFERS_TIER</c>.</summary>
	internal const int OptionMslArgumentBuffersTier = 0x8000000 | 84;

	/// <summary>Argument buffers tier 2 (<c>ArgumentBuffersTier::Tier2</c>).</summary>
	internal const uint MslArgumentBuffersTier2 = 1;

	/// <summary><c>SpvExecutionModelVertex</c>.</summary>
	internal const int ExecutionModelVertex = 0;

	/// <summary><c>SpvExecutionModelFragment</c>.</summary>
	internal const int ExecutionModelFragment = 4;

	/// <summary><c>SpvExecutionModelGLCompute</c>.</summary>
	internal const int ExecutionModelGLCompute = 5;

	/// <summary><c>SpvExecutionModeLocalSize</c>.</summary>
	internal const int ExecutionModeLocalSize = 17;

	/// <summary><c>SPIRV_CROSS_BASETYPE_*</c>: the scalar kinds a specialization constant can have.</summary>
	internal const int BaseTypeBool = 2, BaseTypeInt8 = 3, BaseTypeUInt8 = 4, BaseTypeInt16 = 5, BaseTypeUInt16 = 6,
		BaseTypeInt32 = 7, BaseTypeUInt32 = 8, BaseTypeInt64 = 9, BaseTypeUInt64 = 10, BaseTypeFp16 = 12, BaseTypeFp32 = 13,
		BaseTypeFp64 = 14;

	/// <summary><c>SPIRType::BaseType::UInt</c>: what a buffer binding is padded as.</summary>
	internal const uint PadBaseTypeBuffer = 8;

	/// <summary><c>SPIRType::BaseType::Image</c>.</summary>
	internal const uint PadBaseTypeImage = 16;

	/// <summary><c>SPIRType::BaseType::Sampler</c>.</summary>
	internal const uint PadBaseTypeSampler = 18;

	/// <summary><c>spvc_msl_resource_binding_2</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct MslResourceBinding2
	{
		/// <summary>Execution model the binding applies to.</summary>
		public int Stage;

		/// <summary>Descriptor set, or <see cref="MslPushConstantDescSet"/>.</summary>
		public uint DescSet;

		/// <summary>Binding in the set.</summary>
		public uint Binding;

		/// <summary>Array length of the resource.</summary>
		public uint Count;

		/// <summary>Metal buffer index, or argument buffer id when inside an argument buffer.</summary>
		public uint MslBuffer;

		/// <summary>Metal texture index, or argument buffer id when inside an argument buffer.</summary>
		public uint MslTexture;

		/// <summary>Metal sampler index, or argument buffer id when inside an argument buffer.</summary>
		public uint MslSampler;

		/// <summary>The <c>SPIRType::BaseType</c> of the resource, for argument buffer padding (SpirvCross.pad.patch): <see cref="PadBaseTypeBuffer"/>, <see cref="PadBaseTypeImage"/> or <see cref="PadBaseTypeSampler"/>.</summary>
		public uint BaseType;
	}

	/// <summary><c>spvc_specialization_constant</c>.</summary>
	[StructLayout( LayoutKind.Sequential )]
	internal struct SpecializationConstant
	{
		/// <summary>SPIR-V id of the constant.</summary>
		public uint Id;

		/// <summary>SpecId, the index the function constant is declared with.</summary>
		public uint ConstantId;
	}

	/// <summary>
	/// Finds the dylib, first next to the app and then in each parent directory, and binds the function pointers.
	/// </summary>
	static bool Load()
	{
		var path = Find();

		if ( path == null )
			return false;

		var lib = NativeLibrary.Load( path );

		ContextCreate = (delegate* unmanaged<nint*, int>)NativeLibrary.GetExport( lib, "spvc_context_create" );
		ContextDestroy = (delegate* unmanaged<nint, void>)NativeLibrary.GetExport( lib, "spvc_context_destroy" );
		ContextLastError = (delegate* unmanaged<nint, byte*>)NativeLibrary.GetExport( lib, "spvc_context_get_last_error_string" );
		ContextParseSpirv = (delegate* unmanaged<nint, uint*, nuint, nint*, int>)NativeLibrary.GetExport( lib, "spvc_context_parse_spirv" );
		ContextCreateCompiler = (delegate* unmanaged<nint, int, nint, int, nint*, int>)NativeLibrary.GetExport( lib, "spvc_context_create_compiler" );
		CompilerCreateOptions = (delegate* unmanaged<nint, nint*, int>)NativeLibrary.GetExport( lib, "spvc_compiler_create_compiler_options" );
		OptionsSetBool = (delegate* unmanaged<nint, int, byte, int>)NativeLibrary.GetExport( lib, "spvc_compiler_options_set_bool" );
		OptionsSetUint = (delegate* unmanaged<nint, int, uint, int>)NativeLibrary.GetExport( lib, "spvc_compiler_options_set_uint" );
		CompilerInstallOptions = (delegate* unmanaged<nint, nint, int>)NativeLibrary.GetExport( lib, "spvc_compiler_install_compiler_options" );
		CompilerCompile = (delegate* unmanaged<nint, byte**, int>)NativeLibrary.GetExport( lib, "spvc_compiler_compile" );
		CompilerSetEntryPoint = (delegate* unmanaged<nint, byte*, int, int>)NativeLibrary.GetExport( lib, "spvc_compiler_set_entry_point" );
		CompilerCleansedEntryName = (delegate* unmanaged<nint, byte*, int, byte*>)NativeLibrary.GetExport( lib, "spvc_compiler_get_cleansed_entry_point_name" );
		CompilerExecutionModeArgument = (delegate* unmanaged<nint, int, uint, uint>)NativeLibrary.GetExport( lib, "spvc_compiler_get_execution_mode_argument_by_index" );
		CompilerGetSpecializationConstants = (delegate* unmanaged<nint, SpecializationConstant**, nuint*, int>)NativeLibrary.GetExport( lib, "spvc_compiler_get_specialization_constants" );
		CompilerGetConstantHandle = (delegate* unmanaged<nint, uint, nint>)NativeLibrary.GetExport( lib, "spvc_compiler_get_constant_handle" );
		ConstantGetType = (delegate* unmanaged<nint, uint>)NativeLibrary.GetExport( lib, "spvc_constant_get_type" );
		CompilerGetTypeHandle = (delegate* unmanaged<nint, uint, nint>)NativeLibrary.GetExport( lib, "spvc_compiler_get_type_handle" );
		TypeGetBasetype = (delegate* unmanaged<nint, int>)NativeLibrary.GetExport( lib, "spvc_type_get_basetype" );
		MslAddResourceBinding2 = (delegate* unmanaged<nint, MslResourceBinding2*, int>)NativeLibrary.GetExport( lib, "spvc_compiler_msl_add_resource_binding_2" );
		MslAddDynamicBuffer = (delegate* unmanaged<nint, uint, uint, uint, int>)NativeLibrary.GetExport( lib, "spvc_compiler_msl_add_dynamic_buffer" );
		MslSetArgumentBufferDeviceAddressSpace = (delegate* unmanaged<nint, uint, byte, int>)NativeLibrary.GetExport( lib, "spvc_compiler_msl_set_argument_buffer_device_address_space" );
		MslNeedsBufferSizeBuffer = (delegate* unmanaged<nint, byte>)NativeLibrary.GetExport( lib, "spvc_compiler_msl_needs_buffer_size_buffer" );

		return true;
	}

	/// <summary>
	/// Probes each directory from the app's base directory up to the root: the directory itself, <c>osxarm64</c>, <c>bin/osxarm64</c>.
	/// </summary>
	static string Find()
	{
		for ( var dir = AppContext.BaseDirectory; dir != null; dir = Path.GetDirectoryName( dir ) )
		{
			foreach ( var folder in folders )
			{
				var path = Path.Combine( dir, folder, FileName );

				if ( File.Exists( path ) )
					return path;
			}
		}

		return null;
	}
}
