using System.Runtime.InteropServices;

namespace Borealis.Gpu.Metal;

// Metal's enums and structs, from the SDK's headers (Metal.framework/Headers, QuartzCore.framework/Headers/CAMetalLayer.h), a
// constant per enumerator as an nint: they travel as call arguments, which nint carries. The header each group comes from is
// named beside it.

/// <summary>A <c>MTLViewport</c> (MTLRenderCommandEncoder.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTLViewport
{
	public double OriginX, OriginY, Width, Height, ZNear, ZFar;
}

/// <summary>A <c>MTLScissorRect</c> (MTLRenderCommandEncoder.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTLScissorRect
{
	public nint X, Y, Width, Height;
}

/// <summary>A <c>MTLOrigin</c> (MTLTypes.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTLOrigin
{
	public nint X, Y, Z;
}

/// <summary>A <c>MTLSize</c> (MTLTypes.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTLSize
{
	public nint Width, Height, Depth;
}

/// <summary>A <c>MTLRegion</c> (MTLTypes.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTLRegion
{
	public MTLOrigin Origin;
	public MTLSize Size;
}

/// <summary>A <c>MTLClearColor</c> (MTLRenderPass.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTLClearColor
{
	public double Red, Green, Blue, Alpha;
}

/// <summary>An <c>NSRange</c> (NSRange.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct NSRange( nint location, nint length )
{
	public nint Location = location, Length = length;
}

/// <summary>A <c>CGSize</c> (CGGeometry.h): what <c>CAMetalLayer.drawableSize</c> is.</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct CGSize( double width, double height )
{
	public double Width = width, Height = height;
}

/// <summary>A <c>CGRect</c>.</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct CGRect
{
	public double X, Y, Width, Height;
}

/// <summary>An <c>MTL4BufferRange</c> (MTL4BufferRange.h): a GPU address and the bytes from there.</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTL4BufferRange( ulong address, ulong length )
{
	public ulong Address = address, Length = length;
}

/// <summary>An <c>MTLAccelerationStructureSizes</c> (MTLDevice.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTLAccelerationStructureSizes
{
	public nint AccelerationStructureSize, BuildScratchBufferSize, RefitScratchBufferSize;
}

/// <summary>
/// An <c>MTLIndirectAccelerationStructureInstanceDescriptor</c> (MTLAccelerationStructure.h): what a top level build reads for each
/// instance, the structure it instances named by its resource ID.
/// </summary>
[StructLayout( LayoutKind.Sequential )]
internal struct MTLIndirectInstanceDescriptor
{
	/// <summary>The transform as an <c>MTLPackedFloat4x3</c>: four columns of three floats.</summary>
	public float C0X, C0Y, C0Z, C1X, C1Y, C1Z, C2X, C2Y, C2Z, C3X, C3Y, C3Z;
	public uint Options, Mask, IntersectionFunctionTableOffset, UserId;
	public ulong AccelerationStructureId;
}

/// <summary>An <c>NSOperatingSystemVersion</c> (NSProcessInfo.h).</summary>
[StructLayout( LayoutKind.Sequential )]
internal struct NSOperatingSystemVersion
{
	public nint Major, Minor, Patch;
}

/// <summary>MTLResource.h: <c>MTLStorageMode</c>, <c>MTLCPUCacheMode</c>, <c>MTLHazardTrackingMode</c> and <c>MTLResourceOptions</c>.</summary>
internal static class MTLResourceOptions
{
	public const nint StorageShared = 0 << 4, StoragePrivate = 2 << 4, StorageMemoryless = 3 << 4;
	public const nint CpuCacheWriteCombined = 1;
	public const nint HazardTrackingUntracked = 1 << 8, HazardTrackingTracked = 2 << 8;
}

/// <summary>MTLResource.h: <c>MTLStorageMode</c>, for descriptors' <c>storageMode</c>.</summary>
internal static class MTLStorageMode
{
	public const nint Shared = 0, Private = 2, Memoryless = 3;
}

/// <summary>MTLResource.h: <c>MTLHazardTrackingMode</c>, for descriptors' <c>hazardTrackingMode</c>.</summary>
internal static class MTLHazardTrackingMode
{
	public const nint Default = 0, Untracked = 1, Tracked = 2;
}

/// <summary>MTLTexture.h: <c>MTLTextureType</c>.</summary>
internal static class MTLTextureType
{
	public const nint Type1D = 0, Type1DArray = 1, Type2D = 2, Type2DArray = 3, Type2DMultisample = 4, TypeCube = 5, TypeCubeArray = 6, Type3D = 7, Type2DMultisampleArray = 8;
}

/// <summary>MTLTexture.h: <c>MTLTextureUsage</c>.</summary>
internal static class MTLTextureUsage
{
	public const nint ShaderRead = 0x1, ShaderWrite = 0x2, RenderTarget = 0x4, PixelFormatView = 0x10, ShaderAtomic = 0x20;
}

/// <summary>MTLRenderPass.h: <c>MTLLoadAction</c>.</summary>
internal static class MTLLoadAction
{
	public const nint DontCare = 0, Load = 1, Clear = 2;
}

/// <summary>MTLRenderPass.h: <c>MTLStoreAction</c>.</summary>
internal static class MTLStoreAction
{
	public const nint DontCare = 0, Store = 1, MultisampleResolve = 2, StoreAndMultisampleResolve = 3;
}

/// <summary>MTLRenderCommandEncoder.h: <c>MTLPrimitiveType</c>.</summary>
internal static class MTLPrimitiveType
{
	public const nint Point = 0, Line = 1, LineStrip = 2, Triangle = 3, TriangleStrip = 4;
}

/// <summary>MTLArgument.h: <c>MTLIndexType</c>.</summary>
internal static class MTLIndexType
{
	public const nint UInt16 = 0, UInt32 = 1;
}

/// <summary>MTLRenderCommandEncoder.h: <c>MTLCullMode</c>, <c>MTLWinding</c>, <c>MTLTriangleFillMode</c>, <c>MTLDepthClipMode</c>, <c>MTLVisibilityResultMode</c>.</summary>
internal static class MTLRaster
{
	public const nint CullNone = 0, CullFront = 1, CullBack = 2;
	public const nint WindingClockwise = 0, WindingCounterClockwise = 1;
	public const nint FillFill = 0, FillLines = 1;
	public const nint DepthClipClip = 0, DepthClipClamp = 1;
	public const nint VisibilityDisabled = 0, VisibilityBoolean = 1, VisibilityCounting = 2;
}

/// <summary>MTLDepthStencil.h: <c>MTLCompareFunction</c>.</summary>
internal static class MTLCompareFunction
{
	public const nint Never = 0, Less = 1, Equal = 2, LessEqual = 3, Greater = 4, NotEqual = 5, GreaterEqual = 6, Always = 7;
}

/// <summary>MTLDepthStencil.h: <c>MTLStencilOperation</c>.</summary>
internal static class MTLStencilOperation
{
	public const nint Keep = 0, Zero = 1, Replace = 2, IncrementClamp = 3, DecrementClamp = 4, Invert = 5, IncrementWrap = 6, DecrementWrap = 7;
}

/// <summary>MTLRenderPipeline.h: <c>MTLBlendFactor</c>, <c>MTLBlendOperation</c>, <c>MTLColorWriteMask</c>, <c>MTLPrimitiveTopologyClass</c>.</summary>
internal static class MTLBlend
{
	public const nint Zero = 0, One = 1, SourceColor = 2, OneMinusSourceColor = 3, SourceAlpha = 4, OneMinusSourceAlpha = 5;
	public const nint DestinationColor = 6, OneMinusDestinationColor = 7, DestinationAlpha = 8, OneMinusDestinationAlpha = 9;
	public const nint OpAdd = 0, OpSubtract = 1, OpReverseSubtract = 2, OpMin = 3, OpMax = 4;
	public const nint MaskNone = 0, MaskRed = 0x8, MaskGreen = 0x4, MaskBlue = 0x2, MaskAlpha = 0x1, MaskAll = 0xF;
	public const nint TopologyUnspecified = 0, TopologyPoint = 1, TopologyLine = 2, TopologyTriangle = 3;
}

/// <summary>MTLSampler.h: <c>MTLSamplerMinMagFilter</c>, <c>MTLSamplerMipFilter</c>, <c>MTLSamplerAddressMode</c>, <c>MTLSamplerBorderColor</c>.</summary>
internal static class MTLSampler
{
	public const nint FilterNearest = 0, FilterLinear = 1;
	public const nint MipNotMipmapped = 0, MipNearest = 1, MipLinear = 2;
	public const nint AddressClampToEdge = 0, AddressMirrorClampToEdge = 1, AddressRepeat = 2, AddressMirrorRepeat = 3, AddressClampToZero = 4, AddressClampToBorderColor = 5;
	public const nint BorderTransparentBlack = 0, BorderOpaqueBlack = 1, BorderOpaqueWhite = 2;
}

/// <summary>MTLVertexDescriptor.h: <c>MTLVertexFormat</c> and <c>MTLVertexStepFunction</c>.</summary>
internal static class MTLVertex
{
	public const nint Invalid = 0, UChar4Normalized = 9, Char4Normalized = 12, UChar4 = 3, UShort2Normalized = 19, Half2 = 25, Half4 = 27;
	public const nint Float = 28, Float2 = 29, Float3 = 30, Float4 = 31, Int = 32, UInt = 36, UInt2 = 37, UInt3 = 38, UInt4 = 39, UInt1010102Normalized = 41;
	public const nint UChar = 45, Char = 46;
	public const nint StepConstant = 0, StepPerVertex = 1, StepPerInstance = 2;
}

/// <summary>MTLDevice.h: <c>MTLGPUFamily</c>, for the one the Metal 4 command API needs.</summary>
internal static class MTLGPUFamily
{
	public const nint Metal4 = 5002;
}

/// <summary>MTLLibrary.h: <c>MTLLanguageVersion</c> and <c>MTLMathMode</c>.</summary>
internal static class MTLLibrary
{
	public const nint LanguageVersion3_2 = (3 << 16) + 2;
	public const nint MathSafe = 0, MathRelaxed = 1, MathFast = 2;
}

/// <summary>
/// MTLCommandEncoder.h: <c>MTLStages</c>; MTL4CommandEncoder.h: <c>MTL4VisibilityOptions</c>; MTLRenderCommandEncoder.h:
/// <c>MTLRenderStages</c>. What Metal 4's barriers and argument tables name.
/// </summary>
internal static class MTLBarrier
{
	public const nint StageVertex = 1, StageFragment = 2, StageDispatch = 1 << 27, StageBlit = 1 << 28, StageAccelerationStructure = 1 << 29;
	public static readonly nint StageAll = nint.MaxValue;
	public const nint VisibilityDevice = 1;

	/// <summary><c>MTLRenderStages</c> the argument table of a render encoder binds at.</summary>
	public const nint RenderStagesVertexFragment = 3;
}

/// <summary>MTLPixelFormat.h: <c>MTLPixelFormat</c>, the values the formats here map to.</summary>
internal static class MTLPixelFormat
{
	public const nint Invalid = 0;
	public const nint R8Unorm = 10, R8Snorm = 12, R8Uint = 13, R8Sint = 14;
	public const nint R16Unorm = 20, R16Snorm = 22, R16Uint = 23, R16Sint = 24, R16Float = 25;
	public const nint RG8Unorm = 30, RG8Snorm = 32, RG8Uint = 33, RG8Sint = 34;
	public const nint R32Uint = 53, R32Sint = 54, R32Float = 55;
	public const nint RG16Unorm = 60, RG16Snorm = 62, RG16Uint = 63, RG16Sint = 64, RG16Float = 65;
	public const nint RGBA8Unorm = 70, RGBA8UnormSrgb = 71, RGBA8Snorm = 72, RGBA8Uint = 73, RGBA8Sint = 74;
	public const nint BGRA8Unorm = 80, BGRA8UnormSrgb = 81;
	public const nint RGB10A2Unorm = 90, RGB10A2Uint = 91, RG11B10Float = 92, RGB9E5Float = 93, BGR10A2Unorm = 94;
	public const nint RG32Uint = 103, RG32Sint = 104, RG32Float = 105;
	public const nint RGBA16Unorm = 110, RGBA16Snorm = 112, RGBA16Uint = 113, RGBA16Sint = 114, RGBA16Float = 115;
	public const nint RGBA32Uint = 123, RGBA32Sint = 124, RGBA32Float = 125;
	public const nint BC1RGBA = 130, BC1RGBASrgb = 131, BC2RGBA = 132, BC2RGBASrgb = 133, BC3RGBA = 134, BC3RGBASrgb = 135;
	public const nint BC4RUnorm = 140, BC4RSnorm = 141, BC5RGUnorm = 142, BC5RGSnorm = 143, BC6HRGBFloat = 150, BC6HRGBUfloat = 151, BC7RGBAUnorm = 152, BC7RGBAUnormSrgb = 153;
	public const nint Depth16Unorm = 250, Depth32Float = 252, Stencil8 = 253, Depth24UnormStencil8 = 255, Depth32FloatStencil8 = 260, X32Stencil8 = 261;
}

/// <summary>MTLDataType.h: <c>MTLDataType</c>, for function constants.</summary>
internal static class MTLDataType
{
	public const nint Float = 3, Int = 29, UInt = 33, Bool = 53;
}

/// <summary>MTLBlitCommandEncoder.h: <c>MTLBlitOption</c>.</summary>
internal static class MTLBlitOption
{
	public const nint None = 0, DepthFromDepthStencil = 1 << 0, StencilFromDepthStencil = 1 << 1;
}

/// <summary>
/// MTLAccelerationStructure.h: <c>MTLAccelerationStructureUsage</c>, <c>MTLMatrixLayout</c> and
/// <c>MTLAccelerationStructureInstanceDescriptorType</c>; MTLAccelerationStructureInstanceOptions are the bits
/// <see cref="AccelerationInstanceFlags"/> already has.
/// </summary>
internal static class MTLAccelerationStructure
{
	public const nint UsageRefit = 1, UsagePreferFastBuild = 2, UsagePreferFastIntersection = 16;
	public const nint MatrixColumnMajor = 0, MatrixRowMajor = 1;
	public const nint InstanceDescriptorTypeIndirect = 3;
}
